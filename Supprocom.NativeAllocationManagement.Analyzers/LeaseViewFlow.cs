// Follows one C# rule: a call, constructor or indexer that takes a span or a reference and returns one may return the
// same storage, unless the parameter is `scoped` (the language calls this the ref-safe and safe contexts). A view
// therefore carries the storage of every input it can point into.
// A fact (SpanFact) says "this view may point into the storage of this lease, or of this owner (arena or region)".
// The state maps each carrier (ref-like local or parameter, ref local, flow capture, one field of a ref struct) to a
// set of facts. A fact is ended when its lease is disposed or moved, or its owner is reset, disposed, recycled
// (scoped leases) or leaves its region; every use of a carrier whose set holds an ended fact is reported.
// Owners are places (OwnerPlaces.cs): a call also ends what its method's summary ends.
// Joins are unions and facts are only ever added or replaced by a write, so each fixpoint ends: there is no budget.
// Where to add a case: Carry for a new way to derive a view, VisitAssignment and VisitCall for a new way to store
// one, ApplyEnd for a new way storage ends.
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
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

    internal static void Run(ControlFlowGraph graph, Symbols symbols, Action<SyntaxNode, string, string> report, CancellationToken cancellation) =>
        new Flow(graph, symbols, report, call => symbols.Flows.Of(call, cancellation), cancellation).Run();

    // Which inputs of a method can reach its result, its `this` and its `ref` and `out` parameters (see
    // ParameterFlows); null when its body does something this analysis does not follow.
    internal static ImmutableHashSet<(int Output, int Source)>? Trace(
        ControlFlowGraph graph,
        IMethodSymbol method,
        Symbols symbols,
        Func<Call, ImmutableHashSet<(int Output, int Source)>?> flows,
        CancellationToken cancellation)
    {
        Flow flow = new(graph, symbols, (_, _, _) => { }, flows, cancellation) { Traced = method };
        flow.Run();
        return flow.Lost ? null : flow.Outputs.ToImmutableHashSet();
    }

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
        // A pattern local that binds the matched lease itself ("is { } b") names the same lease: ends and views of
        // either name are one. When either variable is written, the two stay apart.
        private readonly Dictionary<ISymbol, ISymbol> _leaseNames = new(SymbolEqualityComparer.Default);
        private readonly List<ControlFlowRegion> _tries = [];
        private ImmutableArray<ControlFlowRegion> _tryRegions;
        private readonly List<Scope> _active = [];

        internal PlaceResolver Places { get; }

        // Set while tracing a method's body: its inputs carry a fact each, and `this` is a variable.
        internal IMethodSymbol? Traced { get; set; }

        internal static readonly object This = new();

        internal HashSet<(int Output, int Source)> Outputs { get; } = [];

        // The traced body stored something where this analysis cannot follow it.
        internal bool Lost { get; set; }

        internal Func<Call, ImmutableHashSet<(int Output, int Source)>?> Flows { get; }

        internal CancellationToken Cancellation { get; }

        internal Flow(
            ControlFlowGraph graph,
            Symbols symbols,
            Action<SyntaxNode, string, string> report,
            Func<Call, ImmutableHashSet<(int Output, int Source)>?> flows,
            CancellationToken cancellation)
        {
            Flows = flows;
            Cancellation = cancellation;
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

            Places = new PlaceResolver(
                symbols.Owners,
                PlaceResolver.LocalValues(graph.OriginalOperation),
                CapturedValues,
                method => symbols.Owners.SummaryOf(method, cancellation),
                cancellation);
            CollectPatternNames(operations);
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

        // UGG override: UGG7001
        // Why: A capture is replaced only when exactly one value was captured; with more there is no single variable to stand for it.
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
                    ISymbol symbol = local.Local;
                    HashSet<ISymbol>? visited = null;
                    while (_leaseNames.TryGetValue(symbol, out ISymbol? named)
                        && (visited ??= new(SymbolEqualityComparer.Default)).Add(symbol))
                    {
                        symbol = named;
                    }

                    return [symbol];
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

        private void CollectPatternNames(ImmutableArray<IOperation> operations)
        {
            IEnumerable<IOperation> written = operations.OfType<IAssignmentOperation>()
                // The graph writes a declaration's initial value as an assignment; that one parts no names.
                .Where(assignment => assignment is not { IsImplicit: true, Syntax: VariableDeclaratorSyntax })
                .SelectMany(assignment => assignment.Target is ITupleOperation tuple
                    ? tuple.DescendantsAndSelf()
                    : [assignment.Target])
                .Concat(operations.OfType<IArgumentOperation>()
                    .Where(argument => argument.Parameter?.RefKind is RefKind.Ref or RefKind.Out)
                    .Select(argument => argument.Value));
            HashSet<ISymbol> assigned = new(written.SelectMany(target => ResolveSymbols(target)), SymbolEqualityComparer.Default);
            foreach (IIsPatternOperation test in operations.OfType<IIsPatternOperation>())
            {
                IPatternOperation pattern = test.Pattern;
                ISymbol? declared = pattern switch
                {
                    IDeclarationPatternOperation declaration => declaration.DeclaredSymbol,
                    IRecursivePatternOperation recursive => recursive.DeclaredSymbol,
                    _ => null
                };
                // UGG override: UGG1003, UGG7001
                // Why: Other patterns declare no symbol, so they arrive as null and the type test skips them. Only a single resolved source symbol identifies one variable to alias.
                if (declared is ILocalSymbol local && Symbols.IsLease(local.Type) && !assigned.Contains(local)
                    && ResolveSymbols(test.Value) is { Length: 1 } sources
                    && sources[0] is ILocalSymbol or IParameterSymbol or IFieldSymbol && !assigned.Contains(sources[0]))
                {
                    _leaseNames[local] = sources[0];
                }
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
                    ImmutableArray<Place> found =
                    [
                        .. acquisition ? Places.Of(invocation.Instance) : [],
                        .. invocation.Arguments.Where(argument => Symbols.IsBumpOwner(Unwrap(argument.Value).Type)).SelectMany(argument => Places.Of(argument.Value))
                    ];
                    ImmutableArray<Place> owners = [.. found.Distinct()];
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
            FlowState entry = new();
            if (Traced is { } method)
            {
                foreach (IParameterSymbol parameter in method.Parameters.Where(parameter => parameter.RefKind != RefKind.Out))
                {
                    entry.Map[new Key(parameter, default)] = ImmutableHashSet.Create(new SpanFact(parameter, null, false, null));
                }

                if (!method.IsStatic && method.ContainingType.IsValueType)
                {
                    entry.Map[new Key(This, default)] = ImmutableHashSet.Create(new SpanFact(method.ContainingType, null, false, null));
                }
            }

            main.Add(0, entry);
            Drain(main);
        }

        internal void AddOutputs(int output, ImmutableHashSet<SpanFact> facts)
        {
            foreach (SpanFact fact in facts)
            {
                if (fact.Lease is IParameterSymbol source && SymbolEqualityComparer.Default.Equals(source.ContainingSymbol, Traced))
                {
                    Outputs.Add((output, source.Ordinal));
                }
                else if (fact.Lease is INamedTypeSymbol)
                {
                    Outputs.Add((output, ParameterFlows.This));
                }
            }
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

                // UGG override: UGG4003
                // Why: A try region is always nested in a try-and-catch or try-and-finally region, which is its enclosing region.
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

        // The variable at the bottom of `o.I.V`: a ref local bound to a field path is grouped with it.
        private static IOperation Root(IOperation value)
        {
            IOperation op = Unwrap(value);
            while (op is IFieldReferenceOperation { Instance: { Type.IsValueType: true } owner, Field.IsStatic: false })
            {
                op = Unwrap(owner);
            }

            return op;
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
            else if (assignment.IsRef && target is ILocalReferenceOperation { Local.Type.IsRefLikeType: true } alias)
            {
                foreach (ISymbol source in RefSources(assignment.Value))
                {
                    HashSet<ISymbol> group = GroupOf(alias.Local) ?? new(SymbolEqualityComparer.Default) { alias.Local };
                    group.UnionWith(GroupOf(source) ?? [source]);
                    foreach (ISymbol member in group)
                    {
                        _groups[member] = group;
                    }
                }

                Lost |= RefSources(assignment.Value).IsEmpty && Symbols.IsRefLike(alias.Local.Type);
            }
        }

        // The variables a reference can lead to: the one it names, or for a ref-returning call every one it was
        // passed by a reference that is not `scoped`.
        internal ImmutableArray<ISymbol> RefSources(IOperation value)
        {
            switch (Root(value))
            {
                case ILocalReferenceOperation or IParameterReferenceOperation:
                    return ResolveSymbols(Root(value));
                case IInvocationOperation { TargetMethod.RefKind: not RefKind.None } invocation:
                    return
                    [
                        .. invocation.Arguments
                            .Where(argument => argument.Parameter is { RefKind: not (RefKind.None or RefKind.Out), ScopedKind: ScopedKind.None })
                            .SelectMany(argument => RefSources(argument.Value))
                    ];
                default:
                    return [];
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
            // UGG override: UGG4003
            // Why: A block is queued only after its entry state is stored, and a stored entry state is never cleared.
            FlowState state = scope.Entry[ordinal - scope.First]!.Clone();
            Walker walker = new(this, state);
            walker.VisitBlock(block);
            if (Traced is not null && block.BranchValue is { } returned
                && (block.FallThroughSuccessor?.Semantics == ControlFlowBranchSemantics.Return
                    || block.ConditionalSuccessor?.Semantics == ControlFlowBranchSemantics.Return))
            {
                AddOutputs(ParameterFlows.Result, walker.Returned(returned, Traced.RefKind != RefKind.None));
            }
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
            // UGG override: UGG7001
            // Why: The range includes both ends.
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

        internal ImmutableHashSet<SpanFact> Returned(IOperation value, bool byRef) =>
            Carry(value, false).Union(byRef ? Carry(value, true) : None);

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

            // A reference follows only a location; a computed value (a conversion, an operator result) goes into a
            // temporary and points nowhere.
            byRef &= IsLocation(operation);

            // A user-defined conversion is a call: its `scoped` parameters are not carried.
            if (operation is IConversionOperation { OperatorMethod: { } conversion } converted)
            {
                return Symbols.IsRefLike(converted.Type) ? OperatorCarry(conversion, converted.Operand) : None;
            }

            if (operation is IConversionOperation { OperatorMethod: null, Type.TypeKind: TypeKind.Pointer } pointerCast
                && pointerCast.Operand.Type?.TypeKind != TypeKind.Pointer)
            {
                return Carry(pointerCast.Operand, byRef: IsLocation(pointerCast.Operand));
            }

            IOperation op = Unwrap(operation);
            if (Symbols.IsLease(op.Type))
            {
                return LeaseFacts(op);
            }

            if (!byRef && !Symbols.IsTracked(op.Type))
            {
                return None;
            }

            switch (op)
            {
                case ILocalReferenceOperation or IParameterReferenceOperation or IInstanceReferenceOperation:
                    // UGG override: UGG4002
                    // Why: VariableOf gives null for a lease or for anything that names no variable, and then nothing is read.
                    return VariableOf(op) is { } variable && (!byRef || IsRefVariable(variable)) ? Read(variable) : None;
                case IFlowCaptureReferenceOperation capture:
                    return Read(capture.Id);
                case IFieldReferenceOperation or IPropertyReferenceOperation when FieldOf(op) is { } field:
                    return CarryField(op, field);
                case IAddressOfOperation addressOf:
                    return Carry(addressOf.Reference, true);
                case IArrayElementReferenceOperation or ILiteralOperation or IDefaultValueOperation
                    or ICollectionExpressionOperation:
                    return None;
                case IInvocationOperation or IPropertyReferenceOperation or IObjectCreationOperation:
                    return Symbols.IsTracked(op.Type) || (byRef && ReturnsRef(op)) ? Inputs(op, ParameterFlows.Result) : None;
                case IBinaryOperation { OperatorMethod: { } binary } binaryOperation:
                    return OperatorCarry(binary, binaryOperation.LeftOperand, binaryOperation.RightOperand);
                case IUnaryOperation { OperatorMethod: { } unary } unaryOperation:
                    return OperatorCarry(unary, unaryOperation.Operand);
                case IWithOperation with:
                    return Carry(with.Operand, false).Union(CarryInitializer(with.Initializer));
                case IImplicitIndexerReferenceOperation indexer:
                    return Carry(indexer.Instance, byRef && !Symbols.IsRefLike(indexer.Instance.Type));
                case IInlineArrayAccessOperation inlineArray:
                    return Carry(inlineArray.Instance, byRef);
                case ISimpleAssignmentOperation assignment:
                    return Carry(assignment.Value, byRef);
                default:
                    return Union(op.ChildOperations.Where(child => byRef || Symbols.IsTracked(child.Type)).Select(child => Carry(child, byRef)));
            }
        }

        // MemoryExtensions.Trim, TrimStart and TrimEnd return a slice of their first span only: the trim elements are not kept.
        private static bool DropsTrimElements(ISymbol member, IParameterSymbol parameter) =>
            parameter.Ordinal > 0 && member.Name is "Trim" or "TrimStart" or "TrimEnd" && member.ContainingType?.ToDisplayString() is "System.MemoryExtensions";

        private static bool IsLocation(IOperation op) =>
            op is ILocalReferenceOperation or IParameterReferenceOperation or IFieldReferenceOperation or IArrayElementReferenceOperation
                or IFlowCaptureReferenceOperation or IInlineArrayAccessOperation or IImplicitIndexerReferenceOperation or IInstanceReferenceOperation
                or ISimpleAssignmentOperation { IsRef: true }
            || (op is IInvocationOperation or IPropertyReferenceOperation && ReturnsRef(op));

        // The compiler's rule: what can a call's output point into? A method of this compilation passes on only what
        // its body lets reach that output.
        private ImmutableHashSet<SpanFact> Inputs(IOperation call, int output)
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

            List<(int Source, ImmutableHashSet<SpanFact> Facts)> sources = [];
            if (instance is not null && Unwrap(instance) is { Type: { } instanceType } receiver)
            {
                if (instanceType.IsRefLikeType)
                {
                    sources.Add((ParameterFlows.This, Carry(receiver, false)));
                }
                else if (instanceType.IsValueType && HasUnscopedRef(member))
                {
                    sources.Add((ParameterFlows.This, Carry(receiver, true)));
                }
            }

            foreach (IArgumentOperation argument in arguments)
            {
                if (argument.Parameter is { } parameter)
                {
                    sources.Add((parameter.Ordinal, ArgumentCarry(member, parameter, argument.Value)));
                }
            }

            sources.RemoveAll(source => source.Facts.IsEmpty);
            ImmutableHashSet<(int Output, int Source)>? passed =
                sources.Count != 0 && call is IInvocationOperation && Call.Of(call) is { } invoked ? _flow.Flows(invoked) : null;
            return result.Union(Union(sources.Where(source => passed?.Contains((output, source.Source)) != false).Select(source => source.Facts)));
        }

        // What an argument passes on to a call's result, by the parameter's ref-ness and `scoped`.
        private ImmutableHashSet<SpanFact> ArgumentCarry(ISymbol member, IParameterSymbol parameter, IOperation value)
        {
            if (parameter.RefKind == RefKind.Out || DropsTrimElements(member, parameter))
            {
                return None;
            }

            // Unsafe and MemoryMarshal declare `scoped` on purpose to launder a reference: ignore it for them.
            bool launders = member.ContainingType?.ToDisplayString() is "System.Runtime.CompilerServices.Unsafe" or "System.Runtime.InteropServices.MemoryMarshal";
            ScopedKind scope = launders ? ScopedKind.None : parameter.ScopedKind;
            ImmutableHashSet<SpanFact> result = Symbols.IsRefLike(parameter.Type) && scope != ScopedKind.ScopedValue ? Carry(value, false) : None;
            return parameter.RefKind is RefKind.Ref or RefKind.In or RefKind.RefReadOnlyParameter && scope == ScopedKind.None
                ? result.Union(Carry(value, true))
                : result;
        }

        // A user-defined operator or conversion is a call whose arguments are its operands.
        private ImmutableHashSet<SpanFact> OperatorCarry(IMethodSymbol method, params IOperation[] operands) =>
            Union(operands.Zip(method.Parameters, (operand, parameter) => ArgumentCarry(method, parameter, operand)));

        // `new T { View = s }` and `t with { View = s }` store what the initializer assigns.
        private ImmutableHashSet<SpanFact> CarryInitializer(IObjectOrCollectionInitializerOperation? initializer) =>
            initializer is null
                ? None
                : Union(initializer.Initializers.Select(item => item switch
                {
                    ISimpleAssignmentOperation assigned => Carry(assigned.Value, assigned.IsRef),
                    IMemberInitializerOperation nested => CarryInitializer(nested.Initializer),
                    _ => None
                }));

        private ImmutableHashSet<SpanFact> CarryField(IOperation op, IFieldSymbol field)
        {
            if (field.IsStatic || InstanceOf(op) is not { Type.IsValueType: true } instance)
            {
                return None;
            }

            return !Carries(field) ? Carry(instance, true)
                : PathOf(op) is { } path ? Read(path.Variable, path.Path)
                : Carry(instance, false);
        }

        // A field reference, or an auto-property reference, which behaves like its backing field.
        private IFieldSymbol? FieldOf(IOperation op) => op switch
        {
            IFieldReferenceOperation field => field.Field,
            IPropertyReferenceOperation { Instance: not null, Arguments.IsEmpty: true } property =>
                Symbols.RefStructs.BackingField(property.Property),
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

        // UGG override: UGG4002
        // Why: A variable is a symbol, a capture id or a marker object, which share no type but object; this test tells them apart.
        private static bool IsRefVariable(object variable) =>
            variable == Flow.This || variable is ILocalSymbol { RefKind: not RefKind.None } or IParameterSymbol { RefKind: not RefKind.None };

        // The variable (local, parameter or flow capture) an expression names; leases are not carriers.
        private object? VariableOf(IOperation? operation) => operation is null ? null : _flow.Resolved(operation) switch
        {
            ILocalReferenceOperation local when !Symbols.IsLease(local.Local.Type) => local.Local,
            IParameterReferenceOperation parameter when !Symbols.IsLease(parameter.Parameter.Type) => parameter.Parameter,
            IFlowCaptureReferenceOperation capture when !Symbols.IsLease(capture.Type) => capture.Id,
            IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance, Type.IsValueType: true }
                when _flow.Traced is not null => Flow.This,
            _ => null
        };

        // A variable and the fields below it: entries on a path cover the paths above and below it.
        private ImmutableHashSet<SpanFact> Read(object variable, ImmutableArray<IFieldSymbol> path = default) =>
            Union(_state.Map.Where(pair => Key.SameVariable(pair.Key.Variable, variable) && Related(pair.Key.Path, Key.Normal(path))).Select(pair => pair.Value));

        private static bool Related(ImmutableArray<IFieldSymbol> a, ImmutableArray<IFieldSymbol> b) =>
            a.Zip(b, (x, y) => SymbolEqualityComparer.Default.Equals(x, y)).All(same => same);

        // The variable an expression names with the fields it goes through (`o.I.V` is o, [I, V]), and the variable's type.
        private (object Variable, ImmutableArray<IFieldSymbol> Path, ITypeSymbol? Root)? PathOf(IOperation? operation)
        {
            if (operation is null)
            {
                return null;
            }

            IOperation op = _flow.Resolved(operation);
            if (FieldOf(op) is { IsStatic: false } field && InstanceOf(op) is { Type.IsValueType: true } instance && PathOf(instance) is { } inner)
            {
                return (inner.Variable, inner.Path.Add(field), inner.Root);
            }

            // UGG override: UGG4002
            // Why: VariableOf gives null when the expression names no variable, and then there is no path to return.
            return VariableOf(op) is { } variable ? (variable, ImmutableArray<IFieldSymbol>.Empty, op.Type) : null;
        }

        private void Put(object variable, ImmutableArray<IFieldSymbol> path, ImmutableHashSet<SpanFact> facts)
        {
            // Recorded at the store: the body may leave by a throw, and then the caller still has what was stored.
            if (_flow.Traced is { } traced && OutputOf(variable, traced) is { } output)
            {
                _flow.AddOutputs(output, facts);
            }

            Key key = new(variable, path);
            if (facts.IsEmpty)
            {
                _state.Map.Remove(key);
            }
            else
            {
                _state.Map[key] = facts;
            }
        }

        // What a store into this variable of a traced body hands to the caller.

        // UGG override: UGG4002
        // Why: A variable is a symbol, a capture id or a marker object, which share no type but object; this test tells them apart.
        private static int? OutputOf(object variable, IMethodSymbol traced) =>
            variable == Flow.This ? ParameterFlows.This
            : variable is IParameterSymbol { RefKind: RefKind.Ref or RefKind.Out } parameter
                && SymbolEqualityComparer.Default.Equals(parameter.ContainingSymbol, traced) ? parameter.Ordinal
            : null;

        private ImmutableHashSet<SpanFact> Entry(object variable, ImmutableArray<IFieldSymbol> path) =>
            _state.Map.TryGetValue(new Key(variable, path), out ImmutableHashSet<SpanFact>? facts) ? facts : None;

        // UGG override: UGG4002
        // Why: A variable is a symbol, a capture id or a marker object, which share no type but object; this test tells them apart.
        private IEnumerable<object> Members(object variable) =>
            variable is ISymbol symbol && _flow.GroupOf(symbol) is { } group ? group.Cast<object>() : [variable];

        // A plain write replaces what the path held, and what is below it; `add` and grouped variables only add,
        // to the variable's whole entry (a write through an alias may land anywhere below it).
        private void Write(object variable, ImmutableArray<IFieldSymbol> path, ITypeSymbol? root, ImmutableHashSet<SpanFact> facts, bool add = false)
        {
            path = Key.Normal(path);
            // UGG override: UGG4002
            // Why: A variable is a symbol, a capture id or a marker object, which share no type but object; this test tells them apart.
            bool grouped = variable is ISymbol symbol && _flow.GroupOf(symbol) is not null;
            foreach (object member in Members(variable))
            {
                if (add || grouped)
                {
                    Put(member, [], Entry(member, []).Union(facts));
                    continue;
                }

                // An entry above the path covers it: hand its facts to the other carrying fields on the way down.
                ITypeSymbol? level = root;
                for (int depth = 0; depth < path.Length && level is not null; depth++)
                {
                    ImmutableArray<IFieldSymbol> above = path.Take(depth).ToImmutableArray();
                    ImmutableHashSet<SpanFact> covering = Entry(member, above);
                    if (!covering.IsEmpty)
                    {
                        Put(member, above, None);
                        ITypeSymbol? split = level;
                        for (int step = depth; step < path.Length && split is not null; step++)
                        {
                            foreach (IFieldSymbol other in RefStructs.Fields(split)
                                .Where(candidate => Carries(candidate) && !SymbolEqualityComparer.Default.Equals(candidate, path[step])))
                            {
                                ImmutableArray<IFieldSymbol> sibling = path.Take(step).Append(other).ToImmutableArray();
                                Put(member, sibling, Entry(member, sibling).Union(covering));
                            }

                            split = path[step].Type;
                        }
                    }

                    level = path[depth].Type;
                }

                foreach (Key key in _state.Map.Keys.Where(key => Key.SameVariable(key.Variable, member) && key.Path.Length >= path.Length && Related(key.Path, path)).ToArray())
                {
                    _state.Map.Remove(key);
                }

                Put(member, path, facts);
            }
        }

        private void Assign(object variable, ImmutableHashSet<SpanFact> facts, bool add = false) =>
            Write(variable, [], null, facts, add);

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
                    Use(operation, VariableOf(operation));
                    return;
                case IFieldReferenceOperation or IPropertyReferenceOperation when FieldOf(operation) is { IsStatic: false } field && PathOf(operation) is { } path:
                    // Reading a field that cannot carry a view (h.Count) is not a use of the view.
                    if (Carries(field))
                    {
                        Use(operation, path.Variable, path.Path);
                    }

                    return;
                case ICompoundAssignmentOperation { OperatorMethod: { } compoundOperator } compound:
                    Visit(compound.Target);
                    Visit(compound.Value);
                    // An instance operator (`void operator +=(Span<int> s)`) keeps what the target has and may add the value.
                    StoreResult(
                        compound.Target,
                        compoundOperator.IsStatic
                            ? OperatorCarry(compoundOperator, compound.Target, compound.Value)
                            : Carry(compound.Target, false).Union(ArgumentCarry(compoundOperator, compoundOperator.Parameters[0], compound.Value)));
                    ApplyCall(compound);
                    return;
                case IIncrementOrDecrementOperation { OperatorMethod: { } stepOperator } step:
                    Visit(step.Target);
                    if (stepOperator.IsStatic)
                    {
                        StoreResult(step.Target, OperatorCarry(stepOperator, step.Target));
                    }

                    ApplyCall(step);
                    return;
                case IIsPatternOperation isPattern:
                    // Every ref-like local a pattern declares may hold what was matched.
                    Visit(isPattern.Value);
                    foreach (IOperation pattern in isPattern.Pattern.DescendantsAndSelf())
                    {
                        ISymbol? declared = pattern switch
                        {
                            IDeclarationPatternOperation declaration => declaration.DeclaredSymbol,
                            IRecursivePatternOperation recursive => recursive.DeclaredSymbol,
                            IListPatternOperation list => list.DeclaredSymbol,
                            _ => null
                        };
                        if (declared is ILocalSymbol { Type.IsRefLikeType: true } local)
                        {
                            Assign(local, Carry(isPattern.Value, false));
                        }
                    }

                    return;
                case IDeconstructionAssignmentOperation deconstruction:
                    Visit(deconstruction.Value);
                    ApplyCall(deconstruction);
                    foreach (IOperation part in deconstruction.Target.DescendantsAndSelf())
                    {
                        // UGG override: UGG4002
                        // Why: VariableOf gives null for a lease or for a part that names no variable, and such a part is not assigned.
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
                    ApplyCall(creation);
                    Visit(creation.Initializer);
                    return;
                case IPropertyReferenceOperation getter:
                    // `s.Length` after the end copies a number out of the variable; a call's result is still passed in.
                    if (PathOf(getter.Instance) is null || !Symbols.RefStructs.ReadsNoElements(getter, _flow.Cancellation))
                    {
                        foreach (IOperation child in getter.ChildOperations)
                        {
                            Visit(child);
                        }
                    }

                    ApplyCall(getter);
                    return;
                case IBinaryOperation or IUnaryOperation or IConversionOperation:
                    foreach (IOperation child in operation.ChildOperations)
                    {
                        Visit(child);
                    }

                    ApplyCall(operation);
                    return;
            }

            foreach (IOperation child in operation.ChildOperations)
            {
                Visit(child);
            }
        }

        // `n += s` and `n++` with a user-defined operator store the operator's result in n.
        private void StoreResult(IOperation target, ImmutableHashSet<SpanFact> facts)
        {
            if (Symbols.IsRefLike(target.Type) && PathOf(target) is { } written)
            {
                Write(written.Variable, written.Path, written.Root, facts);
            }
            else
            {
                _flow.Lost |= Symbols.IsRefLike(target.Type);
            }
        }

        private static bool IsPointerNullCheck(IOperation reference)
        {
            if (!Symbols.IsPointer(reference.Type))
            {
                return false;
            }

            IOperation current = reference;
            while (current.Parent is IConversionOperation conversion && Symbols.IsPointer(conversion.Type))
            {
                current = conversion;
            }

            return current.Parent is IBinaryOperation { OperatorKind: BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals } binary
                && Unwrap(binary.LeftOperand == current ? binary.RightOperand : binary.LeftOperand) is ILiteralOperation { ConstantValue: { HasValue: true, Value: null } }
                    or IDefaultValueOperation;
        }

        private void Use(IOperation reference, object? variable, ImmutableArray<IFieldSymbol> path = default)
        {
            // UGG override: UGG4002
            // Why: A missing variable, a pointer null check, or a flow capture that is an assignment target or does not hold a ref struct or pointer is not checked as a use.
            if (variable is null
                || IsPointerNullCheck(reference)
                || (reference is IFlowCaptureReferenceOperation capture && (_flow.IsTarget(capture.Id) || !Symbols.IsTracked(capture.Type))))
            {
                return;
            }

            SpanFact? ended = Read(variable, path)
                .Where(fact => fact.EndedBy is not null)
                .OrderBy(fact => fact.EndedBy, StringComparer.Ordinal)
                .FirstOrDefault();
            if (ended is not null)
            {
                // UGG override: UGG4002, UGG7001
                // Why: A capture has no name of its own, so a capture of exactly one value borrows that value's name. Only a capture holding exactly one value names one thing; otherwise the message uses the reference's own source text.
                ImmutableArray<ISymbol> captured = variable is CaptureId id && _flow.CapturedValues(id).Length == 1
                    ? _flow.ResolveSymbols(_flow.CapturedValues(id)[0])
                    : [];
                // UGG override: UGG4002
                // Why: A variable is a symbol, a capture id or a marker object, which share no type but object; this test tells them apart.
                string name = variable is ISymbol symbol ? symbol.Name
                    : captured.IsEmpty ? reference.Syntax.ToString() : captured[0].Name;
                // UGG override: UGG4003
                // Why: The filter above keeps only facts that have an end reason, and that reason cannot change.
                _flow.Report(reference.Syntax, name, ended.EndedBy!);
            }
        }

        private void VisitAssignment(ISimpleAssignmentOperation assignment)
        {
            IOperation target = _flow.Resolved(assignment.Target);
            Visit(assignment.Value);
            // UGG override: UGG4002
            // Why: The pattern only skips a null, which means this instance is not tracked as a variable.
            switch (target)
            {
                case ILocalReferenceOperation { Local: var local } when !Symbols.IsLease(local.Type):
                    Write(local, local.RefKind, local.Type, assignment, target);
                    break;
                case IParameterReferenceOperation { Parameter: var parameter } when !Symbols.IsLease(parameter.Type):
                    Write(parameter, parameter.RefKind, parameter.Type, assignment, target);
                    break;
                case IFieldReferenceOperation or IPropertyReferenceOperation when FieldOf(target) is { IsStatic: false } field && PathOf(target) is { } path:
                    if (field.RefKind != RefKind.None && !assignment.IsRef)
                    {
                        // `h.R = 5` writes through the ref field: a use of h.R.
                        Use(target, path.Variable, path.Path);
                    }
                    else
                    {
                        // UGG override: UGG4003
                        // Why: A path was just found for this field or property, which happens only when the reference has an instance.
                        if (Carries(field) && InstanceOf(target)!.Type is { IsRefLikeType: true })
                        {
                            Write(path.Variable, path.Path, path.Root, Carry(assignment.Value, assignment.IsRef).Union(Carry(assignment.Value, false)));
                        }
                    }

                    break;
                case IFieldReferenceOperation { Instance: IInvocationOperation holder } when !_flow.RefSources(holder).IsEmpty:
                    // `Same(ref h).View = s` stores into whatever the call returned a reference to.
                    Visit(holder);
                    foreach (ISymbol source in _flow.RefSources(holder))
                    {
                        Assign(source, Carry(assignment.Value, false), add: true);
                    }

                    break;
                case IInstanceReferenceOperation when VariableOf(target) is { } self:
                    Assign(self, Carry(assignment.Value, false));
                    break;
                case IPropertyReferenceOperation property:
                    Visit(property.Instance);
                    foreach (IArgumentOperation argument in property.Arguments)
                    {
                        Visit(argument.Value);
                    }

                    // A setter on a mutable ref struct may store the value.

                    // UGG override: UGG4002, UGG4003
                    // Why: The pattern only checks that the receiver is a tracked variable; any other receiver yields null. A variable was just found for the property's instance, and a missing instance gives no variable.
                    if (VariableOf(property.Instance) is { } receiver
                        && property.Instance!.Type is { IsRefLikeType: true }
                        && property.Property.SetMethod is { IsReadOnly: false })
                    {
                        Assign(receiver, Carry(assignment.Value, false), add: true);
                    }
                    else
                    {
                        _flow.Lost |= property.Instance?.Type is { IsRefLikeType: true } && property.Property.SetMethod is { IsReadOnly: false };
                    }

                    ApplyCall(property);
                    break;
                default:
                    _flow.Lost |= Symbols.IsRefLike(target.Type) && target is not IDiscardOperation;
                    Visit(target);
                    break;
            }
        }

        private void Write(ISymbol variable, RefKind refKind, ITypeSymbol type, ISimpleAssignmentOperation assignment, IOperation target)
        {
            if (assignment.IsRef)
            {
                Assign(variable, Carry(assignment.Value, true).Union(Symbols.IsTracked(type) ? Carry(assignment.Value, false) : None));
            }
            else if (refKind != RefKind.None)
            {
                // `r = 5` writes through the reference: a use of r.
                Use(target, variable);
                if (Symbols.IsTracked(type))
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
                if (argument.Parameter?.RefKind != RefKind.Out || PathOf(argument.Value) is null)
                {
                    Visit(argument.Value);
                }
            }

            // After a call, ref and out arguments and a mutable ref struct receiver may hold any of its inputs.
            foreach (IArgumentOperation argument in arguments)
            {
                if (argument.Parameter is { RefKind: RefKind.Out or RefKind.Ref } parameter && Symbols.IsRefLike(argument.Value.Type))
                {
                    if (PathOf(argument.Value) is { } written)
                    {
                        Write(written.Variable, written.Path, written.Root, Inputs(call, parameter.Ordinal), add: parameter.RefKind == RefKind.Ref);
                    }
                    else
                    {
                        _flow.Lost |= Unwrap(argument.Value) is not IDiscardOperation;
                    }
                }
            }

            if (instance is not null && method is { IsReadOnly: false, ContainingType.IsReadOnly: false }
                && Symbols.IsRefLike(instance.Type))
            {
                if (PathOf(instance) is { } receiver)
                {
                    Write(receiver.Variable, receiver.Path, receiver.Root, Inputs(call, ParameterFlows.This), add: true);
                }
                else
                {
                    _flow.Lost |= Unwrap(instance) is not IObjectCreationOperation;
                }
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

            if (invocation.Instance is not null)
            {
                // A conversion on the receiver does not change which storage it ends: use the operand's type.
                ITypeSymbol? type = Unwrap(invocation.Instance).Type;
                if (string.Equals(name, "Dispose", StringComparison.Ordinal) && Symbols.IsLease(type))
                {
                    foreach (ISymbol receiver in _flow.ResolveSymbols(invocation.Instance))
                    {
                        End(fact => SymbolEqualityComparer.Default.Equals(fact.Lease, receiver), receiver.Name + ".Dispose()");
                    }
                }
                else if (Symbols.IsBumpOwner(type) && name is "Reset" or "Dispose" or "RecycleScoped")
                {
                    bool scopedOnly = string.Equals(name, "RecycleScoped", StringComparison.Ordinal);
                    ImmutableArray<Place> places = _flow.Places.Of(invocation.Instance);
                    End(
                        fact => (!scopedOnly || fact.Scoped) && fact.Owner is { } owner && places.Contains(owner),
                        NameOf(invocation.Instance) + "." + name + "()");
                }
            }

            ApplyCall(invocation);
        }

        // What the body of the called method ends. Only asked while a view of some arena or region is current.
        private void ApplyCall(IOperation operation)
        {
            if (!_state.Map.Values.Any(facts => facts.Any(fact => fact.EndedBy is null && fact.Owner is not null))
                || _flow.Symbols.Owners.CallOf(operation) is not { } call)
            {
                return;
            }

            ImmutableArray<(Place Place, bool ScopedOnly)> ends = _flow.Places.EndsOf(call);
            if (ends.IsEmpty)
            {
                return;
            }

            string reason;
            if (call.Method.MethodKind == MethodKind.DelegateInvoke && call.Instance is not null)
            {
                reason = NameOf(call.Instance) + "()";
            }
            else
            {
                string name = call.Method.MethodKind == MethodKind.Constructor
                    ? call.Method.ContainingType.Name
                    : call.Method.AssociatedSymbol?.Name ?? call.Method.Name;
                reason = call.Instance is null || Unwrap(call.Instance) is IInstanceReferenceOperation
                    ? name + "()"
                    : NameOf(call.Instance) + "." + name + "()";
            }
            End(
                fact => fact.Owner is { } owner && ends.Any(end => (!end.ScopedOnly || fact.Scoped) && end.Place.Equals(owner)),
                reason);
        }

        private string NameOf(IOperation receiver)
        {
            ImmutableArray<ISymbol> symbols = _flow.ResolveSymbols(receiver);
            return symbols.IsEmpty ? receiver.Syntax.ToString() : symbols[0].Name;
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
        internal SpanFact(ISymbol? lease, Place? owner, bool scoped, string? endedBy)
        {
            Lease = lease;
            Owner = owner;
            Scoped = scoped;
            EndedBy = endedBy;
        }

        internal ISymbol? Lease { get; }

        internal Place? Owner { get; }

        internal bool Scoped { get; }

        internal string? EndedBy { get; }

        internal SpanFact WithEnd(string reason) => new(Lease, Owner, Scoped, reason);

        public bool Equals(SpanFact? other) =>
            other is not null
            && SymbolEqualityComparer.Default.Equals(Lease, other.Lease)
            && EqualityComparer<Place?>.Default.Equals(Owner, other.Owner)
            && Scoped == other.Scoped
            && string.Equals(EndedBy, other.EndedBy, StringComparison.Ordinal);

        public override bool Equals(object? obj) => Equals(obj as SpanFact);

        public override int GetHashCode() =>
            (SymbolEqualityComparer.Default.GetHashCode(Lease) * 397)
            ^ (Owner?.GetHashCode() ?? 0)
            ^ (Scoped ? 1 : 0);
    }

    // A variable (local, parameter or flow capture) or one field of a ref struct variable.
    internal sealed class Key : IEquatable<Key>
    {
        internal Key(object variable, ImmutableArray<IFieldSymbol> path)
        {
            Variable = variable;
            Path = Normal(path);
        }

        internal object Variable { get; }

        internal ImmutableArray<IFieldSymbol> Path { get; }

        internal static ImmutableArray<IFieldSymbol> Normal(ImmutableArray<IFieldSymbol> path) => path.IsDefault ? [] : path;

        // UGG override: UGG4002
        // Why: A variable is a symbol, a capture id or a marker object, which share no type but object; this test tells them apart.
        internal static bool SameVariable(object a, object b) =>
            a is ISymbol x && b is ISymbol y ? SymbolEqualityComparer.Default.Equals(x, y) : a.Equals(b);

        public bool Equals(Key? other) =>
            other is not null && SameVariable(Variable, other.Variable) && Path.SequenceEqual<IFieldSymbol>(other.Path, SymbolEqualityComparer.Default);

        public override bool Equals(object? obj) => Equals(obj as Key);

        // UGG override: UGG4002
        // Why: A variable is a symbol, a capture id or a marker object, which share no type but object; this test tells them apart.
        public override int GetHashCode() =>
            Path.Aggregate(
                (Variable is ISymbol symbol ? SymbolEqualityComparer.Default.GetHashCode(symbol) : Variable.GetHashCode()) * 31,
                (hash, field) => (hash * 31) ^ SymbolEqualityComparer.Default.GetHashCode(field));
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
            Owners = new OwnerSummaries(compilation, IsBumpOwner);
            RefStructs = new RefStructs(Owners, IsLibrary);
            Flows = new ParameterFlows(this);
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

        internal OwnerSummaries Owners { get; }

        internal RefStructs RefStructs { get; }

        internal ParameterFlows Flows { get; }

        internal bool IsAvailable => _pooled is not null;

        internal bool IsLease(ITypeSymbol? type) =>
            Is(type, _pooled) || Is(type, _preparedPooled) || Is(type, _arenaLease) || Is(type, _local);

        internal bool IsBumpOwner(ITypeSymbol? type) => Is(type, _arena) || Is(type, _region);

        private bool IsLibrary(ITypeSymbol type) =>
            SymbolEqualityComparer.Default.Equals(type.ContainingAssembly, _pooled?.ContainingAssembly);

        internal static bool IsRefLike(ITypeSymbol? type) => type is { IsRefLikeType: true };

        internal static bool IsPointer(ITypeSymbol? type) => type is { TypeKind: TypeKind.Pointer };

        internal static bool IsTracked(ITypeSymbol? type) => IsRefLike(type) || IsPointer(type);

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
