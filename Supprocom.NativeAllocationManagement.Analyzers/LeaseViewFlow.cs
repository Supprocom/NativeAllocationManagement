// Follows one C# rule: a call, constructor or indexer that takes a span or a reference and returns one may return the
// same storage, unless the parameter is `scoped` (the language calls this the ref-safe and safe contexts). A view
// therefore carries the storage of every input it can point into.
// A fact (SpanFact) says "this view may point into the storage of this lease, or of this owner (arena or region)".
// The state maps each carrier (ref-like local or parameter, ref local, flow capture, one field of a ref struct) to a
// set of facts. A fact is ended when its lease is disposed or moved, or its owner is reset, disposed, recycled
// (scoped leases) or leaves its region; every use of a carrier whose set holds an ended fact is reported.
// Joins are unions and facts are only ever added or replaced by a write, so each fixpoint ends: there is no budget.
// Where to add a case: Carry for a new way to derive a view, VisitAssignment and VisitCall for a new way to store
// one, ApplyEnd for a new way storage ends.
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Supprocom.NativeAllocationManagement.Analyzers;

internal static class LeaseViewFlow
{
    private static IOperation Unwrap(IOperation operation)
    {
        while (operation is IConversionOperation conversion)
        {
            operation = conversion.Operand;
        }

        return operation;
    }

    internal static void Run(ControlFlowGraph graph, Symbols symbols, Action<SyntaxNode, string, string> report) =>
        new Flow(graph, symbols, report).Run();

    // One fixpoint per control flow graph. Facts only grow at joins, so the loop ends; there is no budget.
    internal sealed class Flow
    {
        private readonly ControlFlowGraph _graph;
        private readonly Dictionary<CaptureId, ImmutableArray<IOperation>> _captures = [];
        private readonly HashSet<CaptureId> _targets = [];
        private readonly Dictionary<ISymbol, HashSet<ISymbol>> _groups = new(SymbolEqualityComparer.Default);
        private readonly Dictionary<ISymbol, ImmutableArray<SpanFact>> _origins = new(SymbolEqualityComparer.Default);
        private readonly HashSet<CaptureId> _aliases = [];
        private readonly HashSet<CaptureId> _copies = [];
        private readonly List<ControlFlowRegion> _tries = [];
        private ImmutableArray<ControlFlowRegion> _tryRegions;
        private readonly List<Scope> _active = [];

        internal Flow(ControlFlowGraph graph, Symbols symbols, Action<SyntaxNode, string, string> report)
        {
            _graph = graph;
            Symbols = symbols;
            Report = report;
            CollectTries(graph.Root);
            _tryRegions = [.. _tries];
            ImmutableArray<IOperation> operations = graph.Blocks
                .SelectMany(block => block.BranchValue is null ? block.Operations : block.Operations.Add(block.BranchValue))
                .SelectMany(operation => operation.DescendantsAndSelf())
                .ToImmutableArray();
            foreach (IFlowCaptureOperation capture in operations.OfType<IFlowCaptureOperation>())
            {
                _captures[capture.Id] = CapturedValues(capture.Id).Add(capture.Value);
            }

            foreach (IOperation operation in operations)
            {
                if (operation is ISimpleAssignmentOperation assignment)
                {
                    CollectAssignment(assignment);
                }
                else if (operation is IInvocationOperation invocation)
                {
                    CollectCall(invocation.Instance, invocation.Arguments, invocation.TargetMethod);
                    foreach (IArgumentOperation argument in invocation.Arguments)
                    {
                        if (argument.Parameter?.RefKind == RefKind.Out
                            && Unwrap(argument.Value) is ILocalReferenceOperation outLease
                            && symbols.IsLease(outLease.Local.Type))
                        {
                            _origins[outLease.Local] = [.. OriginOfLocal(outLease.Local).Union(OriginOf(invocation))];
                        }
                    }
                }
                else if (operation is IObjectCreationOperation creation)
                {
                    CollectCall(null, creation.Arguments, creation.Constructor);
                }
            }
        }

        internal Symbols Symbols { get; }

        internal Action<SyntaxNode, string, string> Report { get; }

        internal bool IsTarget(CaptureId id) => _targets.Contains(id);

        internal ImmutableArray<IOperation> CapturedValues(CaptureId id) =>
            _captures.TryGetValue(id, out ImmutableArray<IOperation> values) ? values : [];

        internal ImmutableArray<SpanFact> OriginOfLocal(ISymbol lease) => _origins.TryGetValue(lease, out ImmutableArray<SpanFact> origin) ? origin : [];

        // Locals joined by `ref Span<int> r = ref s;` are one variable: a write to any adds to all.
        internal HashSet<ISymbol>? GroupOf(ISymbol symbol) => _groups.TryGetValue(symbol, out HashSet<ISymbol>? group) ? group : null;

        // A capture that is also read as a value is a copy (`t with { F = v }` assigns into one): it stands for itself.
        // A capture of an assignment target or `out` argument (capturing is no use), or of a `ref` argument or mutable
        // ref struct receiver (capturing is a use), stands for the variable it captured.
        internal IOperation? Substitute(CaptureId id) =>
            (_targets.Contains(id) || _aliases.Contains(id)) && !_copies.Contains(id) && CapturedValues(id).Length == 1
            && Unwrap(CapturedValues(id)[0]) is ILocalReferenceOperation or IParameterReferenceOperation or IDeclarationExpressionOperation
                or IFlowCaptureReferenceOperation or IFieldReferenceOperation
                ? Unwrap(CapturedValues(id)[0])
                : null;

        internal IOperation Resolved(IOperation operation)
        {
            IOperation op = Unwrap(operation);
            while (true)
            {
                if (op is IDeclarationExpressionOperation declaration)
                {
                    op = declaration.Expression;
                }
                else if (op is IFlowCaptureReferenceOperation capture && Substitute(capture.Id) is { } stands)
                {
                    op = stands;
                }
                else
                {
                    return op;
                }
            }
        }

        internal ImmutableArray<ISymbol> ResolveSymbols(IOperation? operation, HashSet<CaptureId>? seen = null)
        {
            switch (operation is null ? null : Unwrap(operation))
            {
                case ILocalReferenceOperation local:
                    return [local.Local];
                case IParameterReferenceOperation parameter:
                    return [parameter.Parameter];
                case IFieldReferenceOperation field:
                    return [field.Field];
                case IPropertyReferenceOperation property:
                    return [property.Property];
                case IFlowCaptureReferenceOperation capture when (seen ??= []).Add(capture.Id):
                    return [.. CapturedValues(capture.Id).SelectMany(value => ResolveSymbols(value, seen))];
                default:
                    return [];
            }
        }

        // Which arenas or regions own the lease an expression produces (one template fact per owner); empty when it is no acquisition.
        internal ImmutableArray<SpanFact> OriginOf(IOperation? value, HashSet<CaptureId>? seen = null)
        {
            switch (value is null ? null : Unwrap(value))
            {
                case IInvocationOperation invocation:
                    bool acquisition = Symbols.IsAcquisition(invocation.TargetMethod);
                    bool scoped = invocation.TargetMethod.Name.IndexOf("Scoped", StringComparison.Ordinal) >= 0;
                    ImmutableArray<ISymbol> owners =
                    [
                        .. acquisition ? ResolveSymbols(invocation.Instance) : [],
                        .. invocation.Arguments.Where(argument => Symbols.IsBumpOwner(Unwrap(argument.Value).Type)).SelectMany(argument => ResolveSymbols(argument.Value))
                    ];
                    return !acquisition && owners.IsEmpty ? []
                        : owners.IsEmpty ? [new SpanFact(null, null, scoped, null)]
                        : [.. owners.Select(owner => new SpanFact(null, owner, scoped, null))];
                case IFlowCaptureReferenceOperation capture when (seen ??= []).Add(capture.Id):
                    return [.. CapturedValues(capture.Id).SelectMany(captured => OriginOf(captured, seen))];
                default:
                    return [];
            }
        }

        internal void Run()
        {
            Scope main = new(0, _graph.Blocks.Length - 1);
            main.Add(0, new FlowState());
            Drain(main);
        }

        // Before every operation of a try region: the state a catch block or an exceptional finally can start from.
        internal void NoteTry(int ordinal, FlowState state)
        {
            foreach (ControlFlowRegion tryRegion in _tryRegions)
            {
                if (ordinal < tryRegion.FirstBlockOrdinal || ordinal > tryRegion.LastBlockOrdinal)
                {
                    continue;
                }

                Scope owner = _active.Last(scope => scope.Contains(tryRegion.FirstBlockOrdinal) && scope.Contains(tryRegion.LastBlockOrdinal));
                if (!owner.Tries.TryGetValue(tryRegion, out FlowState? before))
                {
                    owner.Tries[tryRegion] = before = new FlowState();
                }

                if (!before.MergeFrom(state))
                {
                    continue;
                }

                foreach (ControlFlowRegion handler in tryRegion.EnclosingRegion!.NestedRegions)
                {
                    if (handler.Kind == ControlFlowRegionKind.Finally)
                    {
                        // What the finally leaves behind is also what an outer catch can start from.
                        if (RunFinally(handler, before) is { } result)
                        {
                            NoteTry(handler.LastBlockOrdinal, result);
                        }
                    }
                    else if (handler != tryRegion)
                    {
                        Seed(owner, handler, before);
                    }
                }
            }
        }

        private static void Seed(Scope owner, ControlFlowRegion handler, FlowState state)
        {
            if (handler.Kind == ControlFlowRegionKind.FilterAndHandler)
            {
                foreach (ControlFlowRegion part in handler.NestedRegions)
                {
                    Seed(owner, part, state);
                }
            }
            else
            {
                owner.Add(handler.FirstBlockOrdinal, state);
            }
        }

        private void CollectTries(ControlFlowRegion region)
        {
            if (region.Kind == ControlFlowRegionKind.Try)
            {
                _tries.Add(region);
            }

            foreach (ControlFlowRegion nested in region.NestedRegions)
            {
                CollectTries(nested);
            }
        }

        private void CollectCall(IOperation? instance, ImmutableArray<IArgumentOperation> arguments, IMethodSymbol? method)
        {
            foreach (IArgumentOperation argument in arguments)
            {
                if (Unwrap(argument.Value) is IFlowCaptureReferenceOperation capture)
                {
                    RefKind kind = argument.Parameter?.RefKind ?? RefKind.None;
                    (kind switch { RefKind.Out => _targets, RefKind.Ref => _aliases, _ => _copies }).Add(capture.Id);
                }
            }

            if (instance is not null && Unwrap(instance) is IFlowCaptureReferenceOperation receiver
                && method is { IsReadOnly: false, ContainingType.IsReadOnly: false } && Symbols.IsRefLike(receiver.Type))
            {
                _aliases.Add(receiver.Id);
            }
        }

        private void CollectAssignment(ISimpleAssignmentOperation assignment)
        {
            if (Unwrap(assignment.Value) is IFlowCaptureReferenceOperation read)
            {
                _copies.Add(read.Id);
            }

            IOperation target = Unwrap(assignment.Target);
            IOperation? holder = target is IFieldReferenceOperation field ? field.Instance
                : target is IPropertyReferenceOperation property ? property.Instance : null;
            if (target is IFlowCaptureReferenceOperation targetCapture)
            {
                _targets.Add(targetCapture.Id);
            }
            else if (holder is not null && Unwrap(holder) is IFlowCaptureReferenceOperation holderCapture)
            {
                _targets.Add(holderCapture.Id);
            }

            if (target is ILocalReferenceOperation local && Symbols.IsLease(local.Local.Type))
            {
                // Every assignment to a lease local adds its owners.
                _origins[local.Local] = [.. OriginOfLocal(local.Local).Union(OriginOf(assignment.Value))];
            }
            else if (assignment.IsRef
                && target is ILocalReferenceOperation { Local.Type.IsRefLikeType: true } alias
                && Unwrap(assignment.Value) is ILocalReferenceOperation or IParameterReferenceOperation)
            {
                ISymbol source = ResolveSymbols(assignment.Value)[0];
                HashSet<ISymbol> group = GroupOf(alias.Local) ?? new(SymbolEqualityComparer.Default) { alias.Local };
                group.UnionWith(GroupOf(source) ?? [source]);
                foreach (ISymbol member in group)
                {
                    _groups[member] = group;
                }
            }
        }

        private FlowState? Drain(Scope scope)
        {
            _active.Add(scope);
            while (scope.Work.Count != 0)
            {
                ProcessBlock(scope, scope.Work.Dequeue());
            }

            _active.RemoveAt(_active.Count - 1);
            return scope.Result;
        }

        // Each finally runs as its own fixpoint from the state of the branch that enters it.
        private FlowState? RunFinally(ControlFlowRegion region, FlowState entry)
        {
            Scope scope = new(region.FirstBlockOrdinal, region.LastBlockOrdinal);
            scope.Add(region.FirstBlockOrdinal, entry);
            return Drain(scope);
        }

        private void ProcessBlock(Scope scope, int ordinal)
        {
            BasicBlock block = _graph.Blocks[ordinal];
            FlowState state = scope.Entry[ordinal - scope.First]!.Clone();
            new Walker(this, state).VisitBlock(block);
            foreach (ControlFlowBranch? branch in new[] { block.FallThroughSuccessor, block.ConditionalSuccessor })
            {
                if (branch is null)
                {
                    continue;
                }

                FlowState? outgoing = state;
                foreach (ControlFlowRegion finallyRegion in branch.FinallyRegions)
                {
                    outgoing = outgoing is null ? null : RunFinally(finallyRegion, outgoing);
                }

                if (outgoing is null)
                {
                    continue;
                }

                if (branch.Destination is { } destination && scope.Contains(destination.Ordinal))
                {
                    scope.Add(destination.Ordinal, outgoing);
                }
                else if (branch.Destination is null && branch.Semantics == ControlFlowBranchSemantics.StructuredExceptionHandling)
                {
                    (scope.Result ??= new FlowState()).MergeFrom(outgoing);
                }
            }
        }
    }

    internal sealed class Scope
    {
        internal Scope(int first, int last)
        {
            First = first;
            Last = last;
            Entry = new FlowState?[last - first + 1];
        }

        internal int First { get; }

        internal int Last { get; }

        internal FlowState?[] Entry { get; }

        internal Queue<int> Work { get; } = new();

        internal Dictionary<ControlFlowRegion, FlowState> Tries { get; } = [];

        // The state at the end of a finally region.
        internal FlowState? Result { get; set; }

        internal bool Contains(int ordinal) => ordinal >= First && ordinal <= Last;

        internal void Add(int ordinal, FlowState incoming)
        {
            FlowState? current = Entry[ordinal - First];
            if (current is null)
            {
                Entry[ordinal - First] = incoming.Clone();
                Work.Enqueue(ordinal);
            }
            else if (current.MergeFrom(incoming))
            {
                Work.Enqueue(ordinal);
            }
        }
    }

    internal sealed class Walker
    {
        private static readonly ImmutableHashSet<SpanFact> None = ImmutableHashSet<SpanFact>.Empty;
        private readonly Flow _flow;
        private readonly FlowState _state;

        internal Walker(Flow flow, FlowState state)
        {
            _flow = flow;
            _state = state;
        }

        private Symbols Symbols => _flow.Symbols;

        internal void VisitBlock(BasicBlock block)
        {
            foreach (IOperation operation in block.Operations)
            {
                _flow.NoteTry(block.Ordinal, _state);
                Visit(operation);
            }

            if (block.BranchValue is not null)
            {
                _flow.NoteTry(block.Ordinal, _state);
                Visit(block.BranchValue);
            }
        }

        // Which storage does this expression point into? byRef: the expression is used as a reference to a location.
        private ImmutableHashSet<SpanFact> Carry(IOperation? operation, bool byRef)
        {
            if (operation is null)
            {
                return None;
            }

            IOperation op = Unwrap(operation);
            if (Symbols.IsLease(op.Type))
            {
                return LeaseFacts(op);
            }

            if (!byRef && !Symbols.IsRefLike(op.Type))
            {
                return None;
            }

            switch (op)
            {
                case ILocalReferenceOperation or IParameterReferenceOperation:
                    return VariableOf(op) is { } variable && (!byRef || IsRefVariable(variable)) ? Read(variable) : None;
                case IFlowCaptureReferenceOperation capture:
                    return Read(capture.Id);
                case IFieldReferenceOperation or IPropertyReferenceOperation when FieldOf(op) is { } field:
                    return CarryField(field, InstanceOf(op));
                case IArrayElementReferenceOperation or ILiteralOperation or IDefaultValueOperation
                    or ICollectionExpressionOperation or IInstanceReferenceOperation:
                    return None;
                case IInvocationOperation or IPropertyReferenceOperation or IObjectCreationOperation:
                    return Symbols.IsRefLike(op.Type) || (byRef && ReturnsRef(op)) ? Inputs(op) : None;
                case IWithOperation with:
                    return Carry(with.Operand, false).Union(CarryInitializer(with.Initializer));
                case IImplicitIndexerReferenceOperation indexer:
                    return Carry(indexer.Instance, byRef && !Symbols.IsRefLike(indexer.Instance.Type));
                case IInlineArrayAccessOperation inlineArray:
                    return Carry(inlineArray.Instance, byRef);
                case ISimpleAssignmentOperation assignment:
                    return Carry(assignment.Value, byRef);
                default:
                    return Union(op.ChildOperations.Where(child => byRef || Symbols.IsRefLike(child.Type)).Select(child => Carry(child, byRef)));
            }
        }

        // The compiler's rule: what can a call's result point into?
        private ImmutableHashSet<SpanFact> Inputs(IOperation call)
        {
            IOperation? instance = null;
            ImmutableArray<IArgumentOperation> arguments = [];
            ISymbol? member = null;
            switch (call)
            {
                case IInvocationOperation invocation:
                    (instance, arguments, member) = (invocation.Instance, invocation.Arguments, invocation.TargetMethod);
                    break;
                case IPropertyReferenceOperation property:
                    (instance, arguments, member) = (property.Instance, property.Arguments, property.Property);
                    break;
                case IObjectCreationOperation creation:
                    (arguments, member) = (creation.Arguments, creation.Constructor);
                    break;
            }

            ImmutableHashSet<SpanFact> result = None;
            if (call is IObjectCreationOperation { Initializer: { } initializer })
            {
                result = result.Union(CarryInitializer(initializer));
            }

            if (member is null)
            {
                return result;
            }

            if (instance is not null && Unwrap(instance) is { Type: { } instanceType } receiver)
            {
                if (instanceType.IsRefLikeType)
                {
                    result = result.Union(Carry(receiver, false));
                }
                else if (instanceType.IsValueType && HasUnscopedRef(member))
                {
                    result = result.Union(Carry(receiver, true));
                }
            }

            // Unsafe and MemoryMarshal declare `scoped` on purpose to launder a reference: ignore it for them.
            bool launders = member.ContainingType?.ToDisplayString() is "System.Runtime.CompilerServices.Unsafe" or "System.Runtime.InteropServices.MemoryMarshal";
            foreach (IArgumentOperation argument in arguments)
            {
                if (argument.Parameter is not { RefKind: not RefKind.Out } parameter)
                {
                    continue;
                }

                ScopedKind scope = launders ? ScopedKind.None : parameter.ScopedKind;
                if (Symbols.IsRefLike(parameter.Type) && scope != ScopedKind.ScopedValue)
                {
                    result = result.Union(Carry(argument.Value, false));
                }

                if (parameter.RefKind is RefKind.Ref or RefKind.In or RefKind.RefReadOnlyParameter && scope == ScopedKind.None)
                {
                    result = result.Union(Carry(argument.Value, true));
                }
            }

            return result;
        }

        // `new T { View = s }` and `t with { View = s }` store what the initializer assigns.
        private ImmutableHashSet<SpanFact> CarryInitializer(IObjectOrCollectionInitializerOperation? initializer) =>
            initializer is null
                ? None
                : Union(initializer.Initializers.OfType<ISimpleAssignmentOperation>().Select(assigned => Carry(assigned.Value, assigned.IsRef)));

        private ImmutableHashSet<SpanFact> CarryField(IFieldSymbol field, IOperation? instance)
        {
            if (field.IsStatic || instance is not { Type.IsValueType: true })
            {
                return None;
            }

            return Carries(field)
                ? (VariableOf(instance) is { } holder ? ReadField(holder, field) : Carry(instance, false))
                : Carry(instance, true);
        }

        // A field reference, or an auto-property reference, which behaves like its backing field.
        private static IFieldSymbol? FieldOf(IOperation op) => op switch
        {
            IFieldReferenceOperation field => field.Field,
            IPropertyReferenceOperation { Instance: not null, Arguments.IsEmpty: true } property =>
                property.Property.ContainingType.GetMembers().OfType<IFieldSymbol>()
                    .FirstOrDefault(candidate => SymbolEqualityComparer.Default.Equals(candidate.AssociatedSymbol, property.Property)),
            _ => null
        };

        private static IOperation? InstanceOf(IOperation op) => op switch
        {
            IFieldReferenceOperation field => field.Instance,
            IPropertyReferenceOperation property => property.Instance,
            _ => null
        };

        private ImmutableHashSet<SpanFact> LeaseFacts(IOperation op)
        {
            switch (op)
            {
                case IFlowCaptureReferenceOperation capture:
                    return Union(_flow.CapturedValues(capture.Id).Select(value => Carry(value, false)));
                case IInvocationOperation invocation:
                    return FactsOf(null, _flow.OriginOf(invocation), emptyIsNone: true);
                default:
                    ImmutableArray<ISymbol> leases = _flow.ResolveSymbols(op);
                    return leases.IsEmpty ? None : FactsOf(leases[0], leases[0] is ILocalSymbol ? _flow.OriginOfLocal(leases[0]) : []);
            }
        }

        private static ImmutableHashSet<SpanFact> FactsOf(ISymbol? lease, ImmutableArray<SpanFact> origin, bool emptyIsNone = false) =>
            origin.IsEmpty
                ? emptyIsNone ? None : ImmutableHashSet.Create(new SpanFact(lease, null, false, null))
                : origin.Select(template => new SpanFact(lease, template.Owner, template.Scoped, null)).ToImmutableHashSet();

        private static ImmutableHashSet<SpanFact> Union(IEnumerable<ImmutableHashSet<SpanFact>> sets) =>
            sets.Aggregate(None, (all, next) => all.Union(next));

        private static bool Carries(IFieldSymbol field) => field.Type.IsRefLikeType || field.RefKind != RefKind.None;

        private static bool ReturnsRef(IOperation op) => op switch
        {
            IInvocationOperation invocation => invocation.TargetMethod.RefKind != RefKind.None,
            IPropertyReferenceOperation property => property.Property.RefKind != RefKind.None,
            _ => false
        };

        private static bool HasUnscopedRef(ISymbol member) =>
            member.GetAttributes().Concat((member as IPropertySymbol)?.GetMethod?.GetAttributes() ?? [])
                .Any(attribute => string.Equals(attribute.AttributeClass?.Name, "UnscopedRefAttribute", StringComparison.Ordinal));

        private static bool IsRefVariable(object variable) =>
            variable is ILocalSymbol { RefKind: not RefKind.None } or IParameterSymbol { RefKind: not RefKind.None };

        // The variable (local, parameter or flow capture) an expression names; leases are not carriers.
        private object? VariableOf(IOperation? operation) => operation is null ? null : _flow.Resolved(operation) switch
        {
            ILocalReferenceOperation local when !Symbols.IsLease(local.Local.Type) => local.Local,
            IParameterReferenceOperation parameter when !Symbols.IsLease(parameter.Parameter.Type) => parameter.Parameter,
            IFlowCaptureReferenceOperation capture when !Symbols.IsLease(capture.Type) => capture.Id,
            _ => null
        };

        private ImmutableHashSet<SpanFact> Read(object variable) =>
            Union(_state.Map.Where(pair => Key.SameVariable(pair.Key.Variable, variable)).Select(pair => pair.Value));

        // A field's own entry and the whole-variable entry can both exist (after a join or a mutating call).
        private ImmutableHashSet<SpanFact> ReadField(object variable, IFieldSymbol field) =>
            Entry(variable, field).Union(Entry(variable, null));

        private ImmutableHashSet<SpanFact> Entry(object variable, IFieldSymbol? field) =>
            _state.Map.TryGetValue(new Key(variable, field), out ImmutableHashSet<SpanFact>? facts) ? facts : None;

        private void Put(object variable, IFieldSymbol? field, ImmutableHashSet<SpanFact> facts)
        {
            if (facts.IsEmpty)
            {
                _state.Map.Remove(new Key(variable, field));
            }
            else
            {
                _state.Map[new Key(variable, field)] = facts;
            }
        }

        private IEnumerable<object> Members(object variable) =>
            variable is ISymbol symbol && _flow.GroupOf(symbol) is { } group ? group.Cast<object>() : [variable];

        private bool IsGrouped(object variable) => variable is ISymbol symbol && _flow.GroupOf(symbol) is not null;

        // A plain write replaces what the variable held (also its field entries); `add` and grouped variables only add.
        private void Assign(object variable, ImmutableHashSet<SpanFact> facts, bool add = false)
        {
            foreach (object member in Members(variable))
            {
                if (!add && !IsGrouped(variable))
                {
                    foreach (Key key in _state.Map.Keys.Where(key => Key.SameVariable(key.Variable, member)).ToArray())
                    {
                        _state.Map.Remove(key);
                    }
                }

                Put(member, null, Entry(member, null).Union(facts));
            }
        }

        private void AssignField(object variable, ITypeSymbol holder, IFieldSymbol field, ImmutableHashSet<SpanFact> facts)
        {
            foreach (object member in Members(variable))
            {
                ImmutableHashSet<SpanFact> whole = Entry(member, null);
                if (!whole.IsEmpty)
                {
                    foreach (IFieldSymbol other in holder.GetMembers().OfType<IFieldSymbol>()
                        .Where(candidate => !candidate.IsStatic && Carries(candidate) && !SymbolEqualityComparer.Default.Equals(candidate, field)))
                    {
                        Put(member, other, Entry(member, other).Union(whole));
                    }

                    Put(member, null, None);
                }

                Put(member, field, IsGrouped(variable) ? Entry(member, field).Union(facts) : facts);
            }
        }

        private void Visit(IOperation? operation)
        {
            switch (operation)
            {
                case null:
                    return;
                case ISimpleAssignmentOperation assignment:
                    VisitAssignment(assignment);
                    return;
                case IFlowCaptureOperation capture:
                    VisitCapture(capture);
                    return;
                case ILocalReferenceOperation or IParameterReferenceOperation or IFlowCaptureReferenceOperation:
                    Use(operation, VariableOf(operation), null);
                    return;
                case IFieldReferenceOperation or IPropertyReferenceOperation when FieldOf(operation) is { IsStatic: false } field && VariableOf(InstanceOf(operation)) is { } holder:
                    // Reading a field that cannot carry a view (h.Count) is not a use of the view.
                    if (Carries(field))
                    {
                        Use(operation, holder, field);
                    }

                    return;
                case IIsPatternOperation isPattern:
                    // Every ref-like local a pattern declares may hold what was matched.
                    Visit(isPattern.Value);
                    foreach (IDeclarationPatternOperation declared in isPattern.Pattern.DescendantsAndSelf().OfType<IDeclarationPatternOperation>())
                    {
                        if (declared.DeclaredSymbol is ILocalSymbol { Type.IsRefLikeType: true } local)
                        {
                            Assign(local, Carry(isPattern.Value, false));
                        }
                    }

                    return;
                case IDeconstructionAssignmentOperation deconstruction:
                    Visit(deconstruction.Value);
                    foreach (IOperation part in deconstruction.Target.DescendantsAndSelf())
                    {
                        if (Symbols.IsRefLike(part.Type) && VariableOf(part) is { } deconstructed)
                        {
                            Assign(deconstructed, Carry(deconstruction.Value, false));
                        }
                    }

                    return;
                case IInvocationOperation invocation:
                    VisitCall(invocation, invocation.Instance, invocation.Arguments, invocation.TargetMethod);
                    ApplyEnd(invocation);
                    return;
                case IObjectCreationOperation creation:
                    VisitCall(creation, null, creation.Arguments, null);
                    Visit(creation.Initializer);
                    return;
            }

            foreach (IOperation child in operation.ChildOperations)
            {
                Visit(child);
            }
        }

        private void Use(IOperation reference, object? variable, IFieldSymbol? field)
        {
            if (variable is null || (reference is IFlowCaptureReferenceOperation capture && (_flow.IsTarget(capture.Id) || !Symbols.IsRefLike(capture.Type))))
            {
                return;
            }

            SpanFact? ended = (field is null ? Read(variable) : ReadField(variable, field))
                .Where(fact => fact.EndedBy is not null)
                .OrderBy(fact => fact.EndedBy, StringComparer.Ordinal)
                .FirstOrDefault();
            if (ended is not null)
            {
                ImmutableArray<ISymbol> captured = variable is CaptureId id && _flow.CapturedValues(id).Length == 1
                    ? _flow.ResolveSymbols(_flow.CapturedValues(id)[0])
                    : [];
                string name = variable is ISymbol symbol ? symbol.Name
                    : captured.IsEmpty ? reference.Syntax.ToString() : captured[0].Name;
                _flow.Report(reference.Syntax, name, ended.EndedBy!);
            }
        }

        private void VisitAssignment(ISimpleAssignmentOperation assignment)
        {
            IOperation target = _flow.Resolved(assignment.Target);
            Visit(assignment.Value);
            switch (target)
            {
                case ILocalReferenceOperation { Local: var local } when !Symbols.IsLease(local.Type):
                    Write(local, local.RefKind, local.Type, assignment, target);
                    break;
                case IParameterReferenceOperation { Parameter: var parameter } when !Symbols.IsLease(parameter.Type):
                    Write(parameter, parameter.RefKind, parameter.Type, assignment, target);
                    break;
                case IFieldReferenceOperation or IPropertyReferenceOperation when FieldOf(target) is { IsStatic: false } field && VariableOf(InstanceOf(target)) is { } holder:
                    if (field.RefKind != RefKind.None && !assignment.IsRef)
                    {
                        // `h.R = 5` writes through the ref field: a use of h.R.
                        Use(target, holder, field);
                    }
                    else if (Carries(field) && InstanceOf(target)!.Type is { IsRefLikeType: true } holderType)
                    {
                        AssignField(holder, holderType, field, Carry(assignment.Value, assignment.IsRef).Union(Carry(assignment.Value, false)));
                    }

                    break;
                case IPropertyReferenceOperation property:
                    Visit(property.Instance);
                    foreach (IArgumentOperation argument in property.Arguments)
                    {
                        Visit(argument.Value);
                    }

                    // A setter on a mutable ref struct may store the value.
                    if (VariableOf(property.Instance) is { } receiver
                        && property.Instance!.Type is { IsRefLikeType: true }
                        && property.Property.SetMethod is { IsReadOnly: false })
                    {
                        Assign(receiver, Carry(assignment.Value, false), add: true);
                    }

                    break;
                default:
                    Visit(target);
                    break;
            }
        }

        private void Write(ISymbol variable, RefKind refKind, ITypeSymbol type, ISimpleAssignmentOperation assignment, IOperation target)
        {
            if (assignment.IsRef)
            {
                Assign(variable, Carry(assignment.Value, true).Union(Symbols.IsRefLike(type) ? Carry(assignment.Value, false) : None));
            }
            else if (refKind != RefKind.None)
            {
                // `r = 5` writes through the reference: a use of r.
                Use(target, variable, null);
                if (Symbols.IsRefLike(type))
                {
                    Assign(variable, Carry(assignment.Value, false), add: true);
                }
            }
            else
            {
                Assign(variable, Carry(assignment.Value, false));
            }
        }

        private void VisitCapture(IFlowCaptureOperation capture)
        {
            // Capturing an assignment target is not a use of it.
            bool stands = _flow.Substitute(capture.Id) is not null;
            if (!stands || !_flow.IsTarget(capture.Id))
            {
                Visit(capture.Value);
            }

            if (!stands && !Symbols.IsLease(capture.Value.Type))
            {
                Assign(capture.Id, Carry(capture.Value, false).Union(Carry(capture.Value, true)));
            }
        }

        private void VisitCall(IOperation call, IOperation? instance, ImmutableArray<IArgumentOperation> arguments, IMethodSymbol? method)
        {
            Visit(instance);
            foreach (IArgumentOperation argument in arguments)
            {
                if (argument.Parameter?.RefKind != RefKind.Out || VariableOf(argument.Value) is null)
                {
                    Visit(argument.Value);
                }
            }

            // After a call, ref and out arguments and a mutable ref struct receiver may hold any of its inputs.
            ImmutableHashSet<SpanFact> inputs = Inputs(call);
            foreach (IArgumentOperation argument in arguments)
            {
                if (argument.Parameter?.RefKind is RefKind.Out or RefKind.Ref
                    && Symbols.IsRefLike(argument.Value.Type)
                    && VariableOf(argument.Value) is { } written)
                {
                    Assign(written, inputs, add: argument.Parameter.RefKind == RefKind.Ref);
                }
            }

            if (instance is not null && method is { IsReadOnly: false, ContainingType.IsReadOnly: false }
                && Symbols.IsRefLike(instance.Type) && VariableOf(instance) is { } receiver)
            {
                Assign(receiver, inputs, add: true);
            }
        }

        private void ApplyEnd(IInvocationOperation invocation)
        {
            string name = invocation.TargetMethod.Name;
            if (string.Equals(name, "Move", StringComparison.Ordinal)
                && invocation.Instance is null
                && Symbols.IsLease(invocation.TargetMethod.ContainingType))
            {
                foreach (IArgumentOperation argument in invocation.Arguments.Where(argument => argument.Parameter?.RefKind == RefKind.Ref))
                {
                    foreach (ISymbol moved in _flow.ResolveSymbols(argument.Value))
                    {
                        End(fact => SymbolEqualityComparer.Default.Equals(fact.Lease, moved), moved.Name + " was moved");
                    }
                }

                return;
            }

            if (invocation.Instance is null)
            {
                return;
            }

            // A conversion on the receiver does not change which storage it ends: use the operand's type.
            ITypeSymbol? type = Unwrap(invocation.Instance).Type;
            foreach (ISymbol receiver in _flow.ResolveSymbols(invocation.Instance))
            {
                if (string.Equals(name, "Dispose", StringComparison.Ordinal) && Symbols.IsLease(type))
                {
                    End(fact => SymbolEqualityComparer.Default.Equals(fact.Lease, receiver), receiver.Name + ".Dispose()");
                }
                else if (Symbols.IsBumpOwner(type))
                {
                    if (name is "Reset" or "Dispose")
                    {
                        End(fact => SymbolEqualityComparer.Default.Equals(fact.Owner, receiver), receiver.Name + "." + name + "()");
                    }
                    else if (string.Equals(name, "RecycleScoped", StringComparison.Ordinal))
                    {
                        End(fact => fact.Scoped && SymbolEqualityComparer.Default.Equals(fact.Owner, receiver), receiver.Name + ".RecycleScoped()");
                    }
                }
            }
        }

        private void End(Func<SpanFact, bool> affected, string reason)
        {
            foreach (KeyValuePair<Key, ImmutableHashSet<SpanFact>> pair in _state.Map.ToArray())
            {
                ImmutableHashSet<SpanFact> ended = pair.Value
                    .Select(fact => fact.EndedBy is null && affected(fact) ? fact.WithEnd(reason) : fact)
                    .ToImmutableHashSet();
                if (!ended.SetEquals(pair.Value))
                {
                    _state.Map[pair.Key] = ended;
                }
            }
        }
    }

    internal sealed class SpanFact : IEquatable<SpanFact>
    {
        internal SpanFact(ISymbol? lease, ISymbol? owner, bool scoped, string? endedBy)
        {
            Lease = lease;
            Owner = owner;
            Scoped = scoped;
            EndedBy = endedBy;
        }

        internal ISymbol? Lease { get; }

        internal ISymbol? Owner { get; }

        internal bool Scoped { get; }

        internal string? EndedBy { get; }

        internal SpanFact WithEnd(string reason) => new(Lease, Owner, Scoped, reason);

        public bool Equals(SpanFact? other) =>
            other is not null
            && SymbolEqualityComparer.Default.Equals(Lease, other.Lease)
            && SymbolEqualityComparer.Default.Equals(Owner, other.Owner)
            && Scoped == other.Scoped
            && string.Equals(EndedBy, other.EndedBy, StringComparison.Ordinal);

        public override bool Equals(object? obj) => Equals(obj as SpanFact);

        public override int GetHashCode() =>
            (SymbolEqualityComparer.Default.GetHashCode(Lease) * 397)
            ^ SymbolEqualityComparer.Default.GetHashCode(Owner)
            ^ (Scoped ? 1 : 0);
    }

    // A variable (local, parameter or flow capture) or one field of a ref struct variable.
    internal sealed class Key : IEquatable<Key>
    {
        internal Key(object variable, IFieldSymbol? field)
        {
            Variable = variable;
            Field = field;
        }

        internal object Variable { get; }

        internal IFieldSymbol? Field { get; }

        internal static bool SameVariable(object a, object b) =>
            a is ISymbol x && b is ISymbol y ? SymbolEqualityComparer.Default.Equals(x, y) : a.Equals(b);

        public bool Equals(Key? other) =>
            other is not null && SameVariable(Variable, other.Variable) && SymbolEqualityComparer.Default.Equals(Field, other.Field);

        public override bool Equals(object? obj) => Equals(obj as Key);

        public override int GetHashCode() =>
            ((Variable is ISymbol symbol ? SymbolEqualityComparer.Default.GetHashCode(symbol) : Variable.GetHashCode()) * 31)
            ^ SymbolEqualityComparer.Default.GetHashCode(Field);
    }

    // The set of facts per key. A view may point into several leases, so a join is a union.
    internal sealed class FlowState
    {
        internal Dictionary<Key, ImmutableHashSet<SpanFact>> Map { get; } = [];

        internal FlowState Clone()
        {
            FlowState copy = new();
            foreach (KeyValuePair<Key, ImmutableHashSet<SpanFact>> pair in Map)
            {
                copy.Map[pair.Key] = pair.Value;
            }

            return copy;
        }

        // Returns whether this state grew.
        internal bool MergeFrom(FlowState other)
        {
            bool changed = false;
            foreach (KeyValuePair<Key, ImmutableHashSet<SpanFact>> pair in other.Map)
            {
                ImmutableHashSet<SpanFact> merged = Map.TryGetValue(pair.Key, out ImmutableHashSet<SpanFact>? existing)
                    ? existing.Union(pair.Value)
                    : pair.Value;
                if (existing is null || merged.Count != existing.Count)
                {
                    Map[pair.Key] = merged;
                    changed = true;
                }
            }

            return changed;
        }
    }

    internal sealed class Symbols
    {
        private const string Namespace = "Supprocom.NativeAllocationManagement.";
        private readonly INamedTypeSymbol? _pooled;
        private readonly INamedTypeSymbol? _preparedPooled;
        private readonly INamedTypeSymbol? _arenaLease;
        private readonly INamedTypeSymbol? _local;
        private readonly INamedTypeSymbol? _arena;
        private readonly INamedTypeSymbol? _region;

        internal Symbols(Compilation compilation)
        {
            _pooled = compilation.GetTypeByMetadataName(Namespace + "Pooled`1");
            IAssemblySymbol? runtime = _pooled?.ContainingAssembly;
            if (runtime is null)
            {
                return;
            }

            _preparedPooled = runtime.GetTypeByMetadataName(Namespace + "PreparedPooled`1");
            _arenaLease = runtime.GetTypeByMetadataName(Namespace + "ArenaLease`1");
            _local = runtime.GetTypeByMetadataName(Namespace + "Local`1");
            _arena = runtime.GetTypeByMetadataName(Namespace + "NativeArena");
            _region = runtime.GetTypeByMetadataName(Namespace + "NativeRegion");
        }

        internal bool IsAvailable => _pooled is not null;

        internal bool IsLease(ITypeSymbol? type) =>
            Is(type, _pooled) || Is(type, _preparedPooled) || Is(type, _arenaLease) || Is(type, _local);

        internal bool IsBumpOwner(ITypeSymbol? type) => Is(type, _arena) || Is(type, _region);

        internal static bool IsRefLike(ITypeSymbol? type) => type is { IsRefLikeType: true };

        internal bool IsAcquisition(IMethodSymbol method) =>
            method.Name is "Rent" or "TryRent" or "Scratch" or "ScratchScoped" or "TryScratch" or "TryScratchScoped" or "Lease"
                or "RentUninitialized" or "LeaseUninitialized" or "ScratchUninitialized" or "ScratchScopedUninitialized"
            && IsLease(method.ReturnType is INamedTypeSymbol { SpecialType: SpecialType.System_Boolean }
                ? method.Parameters.LastOrDefault(parameter => parameter.RefKind == RefKind.Out && IsLease(parameter.Type))?.Type
                : method.ReturnType);

        private static bool Is(ITypeSymbol? candidate, INamedTypeSymbol? expected) =>
            expected is not null
            && candidate is INamedTypeSymbol named
            && SymbolEqualityComparer.Default.Equals(named.OriginalDefinition, expected);
    }
}
