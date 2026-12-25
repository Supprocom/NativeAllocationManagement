// Which arena or region does an expression name, and what does a call end? A Place is a root (local, parameter, this,
// or nothing for a static member) and the fields and auto-properties below it; two equal places are the same owner.
// A method's summary holds the places it may reset, dispose or recycle and the places it may return, in its own names;
// a call translates them to the caller's names. It is a "may" answer, like the joins of the flow analysis: conditional
// ends count. Only bodies of this compilation are read; an expression that is not understood names no place, and no
// place matches nothing. One resolver serves the control flow graph and the body trees: they differ only in where the
// values of a flow capture and the summaries come from.
using System.Collections.Concurrent;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Supprocom.NativeAllocationManagement.Analyzers;

internal sealed class Place : IEquatable<Place>
{
    // The root of a member of `this`.
    internal static readonly object This = new();

    internal Place(object? root, ImmutableArray<ISymbol> path)
    {
        Root = root;
        Path = path;
    }

    internal object? Root { get; }

    internal ImmutableArray<ISymbol> Path { get; }

    // A member appears once in a path: this keeps `_next._next...` and recursive summaries finite.
    internal Place? Then(ISymbol member)
    {
        ISymbol definition = member.OriginalDefinition;
        return Path.Contains(definition, SymbolEqualityComparer.Default) ? null : new Place(Root, Path.Add(definition));
    }

    public bool Equals(Place? other) =>
        other is not null
        && (Root is ISymbol symbol ? SymbolEqualityComparer.Default.Equals(symbol, other.Root as ISymbol) : ReferenceEquals(Root, other.Root))
        && Path.SequenceEqual(other.Path, SymbolEqualityComparer.Default);

    public override bool Equals(object? obj) => Equals(obj as Place);

    public override int GetHashCode() =>
        Path.Aggregate(
            Root is ISymbol symbol ? SymbolEqualityComparer.Default.GetHashCode(symbol) : Root is null ? 0 : 1,
            (hash, member) => (hash * 31) ^ SymbolEqualityComparer.Default.GetHashCode(member));
}

// One call: a method, constructor, accessor or the Dispose of a `using` resource.
internal sealed class Call
{
    internal Call(IMethodSymbol method, IOperation? instance, ImmutableArray<IArgumentOperation> arguments, ILocalSymbol? resource = null)
    {
        Method = method;
        Instance = instance;
        Arguments = arguments;
        Resource = resource;
    }

    internal IMethodSymbol Method { get; }

    internal IOperation? Instance { get; }

    internal ImmutableArray<IArgumentOperation> Arguments { get; }

    // The local a `using` declares: the receiver of its Dispose.
    internal ILocalSymbol? Resource { get; }

    internal ITypeSymbol? ReceiverType => Resource?.Type ?? (Instance is null ? null : PlaceResolver.Unwrap(Instance).Type);

    internal static Call? Of(IOperation operation)
    {
        switch (operation)
        {
            case IInvocationOperation invocation:
                return new Call(invocation.TargetMethod, invocation.Instance, invocation.Arguments);
            case IPropertyReferenceOperation property:
                bool written = property.Parent is ISimpleAssignmentOperation assignment && assignment.Target == property;
                IMethodSymbol? accessor = written ? property.Property.SetMethod : property.Property.GetMethod;
                return accessor is null ? null : new Call(accessor, property.Instance, property.Arguments);
            case IObjectCreationOperation { Constructor: { } constructor } creation:
                return new Call(constructor, null, creation.Arguments);
            default:
                return null;
        }
    }
}

internal sealed class MethodSummary
{
    internal static readonly MethodSummary Empty =
        new(ImmutableHashSet<(Place Place, bool ScopedOnly)>.Empty, ImmutableHashSet<Place>.Empty);

    internal MethodSummary(ImmutableHashSet<(Place Place, bool ScopedOnly)> ends, ImmutableHashSet<Place> returned)
    {
        Ends = ends;
        Returned = returned;
    }

    internal ImmutableHashSet<(Place Place, bool ScopedOnly)> Ends { get; }

    internal ImmutableHashSet<Place> Returned { get; }
}

internal sealed class PlaceResolver
{
    private readonly OwnerSummaries _owners;
    private readonly Dictionary<ISymbol, List<IOperation?>> _assigned;
    private readonly Func<CaptureId, ImmutableArray<IOperation>> _captured;
    private readonly Func<IMethodSymbol, MethodSummary> _summary;
    private readonly CancellationToken _cancellation;

    internal PlaceResolver(
        OwnerSummaries owners,
        Dictionary<ISymbol, List<IOperation?>> assigned,
        Func<CaptureId, ImmutableArray<IOperation>> captured,
        Func<IMethodSymbol, MethodSummary> summary,
        CancellationToken cancellation)
    {
        _cancellation = cancellation;
        _owners = owners;
        _assigned = assigned;
        _captured = captured;
        _summary = summary;
    }

    internal static IOperation Unwrap(IOperation operation)
    {
        while (operation is IConversionOperation conversion)
        {
            operation = conversion.Operand;
        }

        return operation;
    }

    // Every value a local is given anywhere in the tree; null stands for a write whose value is not visible.
    internal static Dictionary<ISymbol, List<IOperation?>> LocalValues(IOperation operation)
    {
        IOperation root = operation;
        while (root.Parent is not null)
        {
            root = root.Parent;
        }

        Dictionary<ISymbol, List<IOperation?>> values = new(SymbolEqualityComparer.Default);
        foreach (IOperation item in root.DescendantsAndSelf())
        {
            switch (item)
            {
                case IVariableDeclaratorOperation declarator when declarator.GetVariableInitializer() is { } initializer:
                    Add(declarator.Symbol, initializer.Value);
                    break;
                case ISimpleAssignmentOperation { Target: ILocalReferenceOperation target } assignment:
                    Add(target.Local, assignment.Value);
                    break;
                case ICoalesceAssignmentOperation { Target: ILocalReferenceOperation target } assignment:
                    Add(target.Local, assignment.Value);
                    break;
                case IArgumentOperation { Parameter.RefKind: RefKind.Ref or RefKind.Out } argument:
                    IOperation passed = argument.Value is IDeclarationExpressionOperation declaration ? declaration.Expression : argument.Value;
                    if (passed is ILocalReferenceOperation written)
                    {
                        Add(written.Local, null);
                    }

                    break;
                case IDeconstructionAssignmentOperation deconstruction:
                    foreach (ILocalReferenceOperation part in deconstruction.Target.DescendantsAndSelf().OfType<ILocalReferenceOperation>())
                    {
                        Add(part.Local, null);
                    }

                    break;
            }
        }

        return values;

        void Add(ISymbol local, IOperation? value)
        {
            if (!values.TryGetValue(local, out List<IOperation?>? list))
            {
                values[local] = list = [];
            }

            list.Add(value);
        }
    }

    internal ImmutableArray<Place> Of(IOperation? operation) => Of(operation, []);

    internal ImmutableArray<(Place Place, bool ScopedOnly)> EndsOf(Call call)
    {
        ImmutableArray<(Place Place, bool ScopedOnly)>.Builder ends = ImmutableArray.CreateBuilder<(Place Place, bool ScopedOnly)>();
        foreach (IMethodSymbol target in _owners.Targets(call, _cancellation))
        {
            foreach ((Place place, bool scopedOnly) in _summary(target).Ends)
            {
                foreach (Place translated in Translate(place, target, call, []))
                {
                    ends.Add((translated, scopedOnly));
                }
            }
        }

        return ends.ToImmutable();
    }

    private ImmutableArray<Place> ReturnedOf(Call call, HashSet<object> seen) =>
        [.. _owners.Targets(call, _cancellation).SelectMany(target => _summary(target).Returned.SelectMany(place => Translate(place, target, call, seen))).Distinct()];

    // From the callee's names to the caller's.
    private ImmutableArray<Place> Translate(Place place, IMethodSymbol target, Call call, HashSet<object> seen)
    {
        if (ReferenceEquals(place.Root, Place.This))
        {
            // A local function's `this` is the caller's; a constructed object is a new one, which has no name here.
            if (target.MethodKind == MethodKind.LocalFunction)
            {
                return [place];
            }

            return call.Resource is { } resource ? Below(OfLocal(resource, seen), place.Path) : Below(Of(call.Instance, seen), place.Path);
        }

        if (place.Root is IParameterSymbol parameter && Owns(target, parameter.ContainingSymbol))
        {
            IArgumentOperation? argument = call.Arguments.FirstOrDefault(candidate => candidate.Parameter?.Ordinal == parameter.Ordinal);
            return argument is null ? [] : Below(Of(argument.Value, seen), place.Path);
        }

        return place.Root is ILocalSymbol local && Owns(target, local.ContainingSymbol) ? [] : [place];
    }

    private static bool Owns(IMethodSymbol method, ISymbol? container) =>
        container is IMethodSymbol owner && SymbolEqualityComparer.Default.Equals(OwnerSummaries.Normal(owner), method);

    private static ImmutableArray<Place> Below(ImmutableArray<Place> places, ImmutableArray<ISymbol> path)
    {
        foreach (ISymbol member in path)
        {
            places = Below(places, member);
        }

        return places;
    }

    private static ImmutableArray<Place> Below(ImmutableArray<Place> places, ISymbol member) =>
        [.. places.Select(place => place.Then(member)).OfType<Place>()];

    private ImmutableArray<Place> OfLocal(ILocalSymbol local, HashSet<object> seen)
    {
        if (local.Type.IsReferenceType
            && _assigned.TryGetValue(local, out List<IOperation?>? values)
            && values.Count == 1
            && seen.Add(local))
        {
            ImmutableArray<Place> places = Of(values[0], seen);
            seen.Remove(local);
            if (!places.IsEmpty)
            {
                return places;
            }
        }

        return [new Place(local, [])];
    }

    private ImmutableArray<Place> Either(IOperation? first, IOperation? second, HashSet<object> seen) =>
        [.. Of(first, seen).Union(Of(second, seen))];

    private ImmutableArray<Place> Of(IOperation? operation, HashSet<object> seen)
    {
        switch (operation is null ? null : Unwrap(operation))
        {
            case ILocalReferenceOperation local:
                return OfLocal(local.Local, seen);
            case IParameterReferenceOperation parameter:
                return [new Place(parameter.Parameter, [])];
            case IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance }:
                return [new Place(Place.This, [])];
            case IFieldReferenceOperation field:
                return field.Field.IsStatic ? [new Place(null, [field.Field.OriginalDefinition])] : Below(Of(field.Instance, seen), field.Field);
            case IPropertyReferenceOperation property when property.Arguments.IsEmpty:
                if (!_owners.IsAuto(property.Property) && _owners.IsSource(property.Property))
                {
                    return property.Property.GetMethod is { } getter
                        ? ReturnedOf(new Call(getter, property.Instance, property.Arguments), seen)
                        : [];
                }

                return property.Property.IsStatic
                    ? [new Place(null, [property.Property.OriginalDefinition])]
                    : Below(Of(property.Instance, seen), property.Property);
            case IInvocationOperation invocation:
                return ReturnedOf(new Call(invocation.TargetMethod, invocation.Instance, invocation.Arguments), seen);
            case IFlowCaptureReferenceOperation capture when seen.Add(capture.Id):
                ImmutableArray<Place> captured = [.. _captured(capture.Id).SelectMany(value => Of(value, seen)).Distinct()];
                seen.Remove(capture.Id);
                return captured;
            case ICoalesceOperation coalesce:
                return Either(coalesce.Value, coalesce.WhenNull, seen);
            case ICoalesceAssignmentOperation coalesceAssignment:
                return Either(coalesceAssignment.Target, coalesceAssignment.Value, seen);
            case IConditionalOperation conditional:
                return Either(conditional.WhenTrue, conditional.WhenFalse, seen);
            case ISimpleAssignmentOperation assignment:
                return Either(
                    assignment.Target is IFieldReferenceOperation or IPropertyReferenceOperation ? assignment.Target : null,
                    assignment.Value,
                    seen);
            case IConditionalAccessOperation access:
                return Of(access.WhenNotNull, seen);
            case IConditionalAccessInstanceOperation inner:
                return Of(AccessedBy(inner), seen);
            case IDeclarationExpressionOperation declaration:
                return Of(declaration.Expression, seen);
            default:
                return [];
        }
    }

    // The `x` of the `x?.` this placeholder stands for.
    private static IOperation? AccessedBy(IOperation placeholder)
    {
        for (IOperation child = placeholder; child.Parent is { } parent; child = parent)
        {
            if (parent is IConditionalAccessOperation access && access.WhenNotNull == child)
            {
                return access.Operation;
            }
        }

        return null;
    }
}

// The summaries of one compilation. Only finished summaries are cached.
internal sealed class OwnerSummaries
{
    private readonly Compilation _compilation;
    private readonly Func<ITypeSymbol?, bool> _isBumpOwner;
    private readonly ConcurrentDictionary<IMethodSymbol, MethodSummary> _finished = new(SymbolEqualityComparer.Default);
    private readonly ConcurrentDictionary<IMethodSymbol, Body> _bodies = new(SymbolEqualityComparer.Default);
    // Not a Lazy: that would keep a cancellation as the result.
    private Dictionary<IMethodSymbol, HashSet<IMethodSymbol>>? _implementations;

    internal OwnerSummaries(Compilation compilation, Func<ITypeSymbol?, bool> isBumpOwner)
    {
        _compilation = compilation;
        _isBumpOwner = isBumpOwner;
    }

    internal static IMethodSymbol Normal(IMethodSymbol method)
    {
        IMethodSymbol definition = (method.ReducedFrom ?? method).OriginalDefinition;
        return definition.PartialImplementationPart ?? definition;
    }

    internal bool IsSource(ISymbol symbol) =>
        SymbolEqualityComparer.Default.Equals(symbol.ContainingAssembly, _compilation.Assembly);

    internal bool IsAuto(IPropertySymbol property) =>
        IsSource(property)
        && property.OriginalDefinition.ContainingType.GetMembers().OfType<IFieldSymbol>()
            .Any(field => SymbolEqualityComparer.Default.Equals(field.AssociatedSymbol, property.OriginalDefinition));

    // The methods a call may run: the implementation the receiver's type selects, and every override below it.
    internal ImmutableArray<IMethodSymbol> Targets(Call call, CancellationToken cancellation)
    {
        IMethodSymbol method = call.Method;
        if (method.ContainingType is { TypeKind: TypeKind.Interface }
            && method.MethodKind != MethodKind.LocalFunction
            && call.ReceiverType is { TypeKind: not TypeKind.Interface } receiver
            && receiver.FindImplementationForInterfaceMember(method) is IMethodSymbol implementation)
        {
            method = implementation;
        }

        IMethodSymbol target = Normal(method);
        return IsDispatched(target) && Implementations(cancellation).TryGetValue(target, out HashSet<IMethodSymbol>? more)
            ? [target, .. more]
            : [target];
    }

    // The map is stored only when the walk finished.
    private Dictionary<IMethodSymbol, HashSet<IMethodSymbol>> Implementations(CancellationToken cancellation)
    {
        if (Volatile.Read(ref _implementations) is { } known)
        {
            return known;
        }

        Dictionary<IMethodSymbol, HashSet<IMethodSymbol>> found = FindImplementations(cancellation);
        return Interlocked.CompareExchange(ref _implementations, found, null) ?? found;
    }

    internal MethodSummary SummaryOf(IMethodSymbol method, CancellationToken cancellation)
    {
        if (_finished.TryGetValue(method, out MethodSummary? known))
        {
            return known;
        }

        // Every method reachable from here, then repeat until nothing grows: recursion needs no special case.
        Dictionary<IMethodSymbol, MethodSummary> work = new(SymbolEqualityComparer.Default);
        Queue<IMethodSymbol> pending = new();
        pending.Enqueue(method);
        while (pending.Count != 0)
        {
            cancellation.ThrowIfCancellationRequested();
            IMethodSymbol next = pending.Dequeue();
            if (work.ContainsKey(next) || _finished.ContainsKey(next))
            {
                continue;
            }

            work[next] = MethodSummary.Empty;
            foreach (IMethodSymbol callee in Callees(next, cancellation))
            {
                pending.Enqueue(callee);
            }
        }

        MethodSummary Current(IMethodSymbol target) =>
            work.TryGetValue(target, out MethodSummary? working) ? working
                : _finished.TryGetValue(target, out MethodSummary? done) ? done
                : MethodSummary.Empty;

        bool grew = true;
        while (grew)
        {
            grew = false;
            foreach (IMethodSymbol member in work.Keys.ToArray())
            {
                cancellation.ThrowIfCancellationRequested();
                MethodSummary before = work[member];
                MethodSummary now = Compute(member, Current, cancellation);
                ImmutableHashSet<(Place Place, bool ScopedOnly)> ends = before.Ends.Union(now.Ends);
                ImmutableHashSet<Place> returned = before.Returned.Union(now.Returned);
                if (ends.Count != before.Ends.Count || returned.Count != before.Returned.Count)
                {
                    work[member] = new MethodSummary(ends, returned);
                    grew = true;
                }
            }
        }

        foreach (KeyValuePair<IMethodSymbol, MethodSummary> pair in work)
        {
            _finished.TryAdd(pair.Key, pair.Value);
        }

        return work[method];
    }

    private static bool IsDispatched(IMethodSymbol method) =>
        method.IsVirtual || method.IsAbstract || method.IsOverride || method.ContainingType is { TypeKind: TypeKind.Interface };

    internal IEnumerable<IMethodSymbol> Callees(IMethodSymbol method, CancellationToken cancellation)
    {
        if (BodyOf(method, cancellation) is not { } body)
        {
            yield break;
        }

        // Also the values of locals declared outside this body (a local function reads them).
        IEnumerable<IOperation> values = body.Assigned.Values.SelectMany(list => list).OfType<IOperation>()
            .SelectMany(value => value.DescendantsAndSelf());
        foreach (IOperation operation in Own(body.Operation).Concat(values))
        {
            cancellation.ThrowIfCancellationRequested();
            foreach (Call call in Call.Of(operation) is { } direct ? [direct] : Disposals(operation).Select(pair => pair.Call).OfType<Call>())
            {
                foreach (IMethodSymbol target in Targets(call, cancellation))
                {
                    yield return target;
                }
            }
        }
    }

    // What one body ends and returns, with the current summaries of what it calls. Lambdas and local functions
    // count where they are called.
    private MethodSummary Compute(IMethodSymbol method, Func<IMethodSymbol, MethodSummary> summary, CancellationToken cancellation)
    {
        if (method is { MethodKind: MethodKind.PropertyGet, AssociatedSymbol: IPropertySymbol property } && IsAuto(property))
        {
            Place backing = new(property.IsStatic ? null : Place.This, [property.OriginalDefinition]);
            return new MethodSummary(MethodSummary.Empty.Ends, ImmutableHashSet.Create(backing));
        }

        if (BodyOf(method, cancellation) is not { } body)
        {
            return MethodSummary.Empty;
        }

        PlaceResolver places = new(this, body.Assigned, _ => [], summary, cancellation);
        HashSet<(Place Place, bool ScopedOnly)> ends = [];
        HashSet<Place> returned = [];
        bool returnsReference = method.ReturnType is { IsReferenceType: true };
        if (body.IsExpression && returnsReference)
        {
            returned.UnionWith(places.Of(body.Operation));
        }

        foreach (IOperation operation in Own(body.Operation))
        {
            cancellation.ThrowIfCancellationRequested();
            if (operation is IReturnOperation { ReturnedValue: { } value } && returnsReference)
            {
                returned.UnionWith(places.Of(value));
            }

            if (operation is IInvocationOperation { Instance: { } instance } invocation
                && _isBumpOwner(PlaceResolver.Unwrap(instance).Type)
                && invocation.TargetMethod.Name is "Reset" or "Dispose" or "RecycleScoped")
            {
                bool scopedOnly = string.Equals(invocation.TargetMethod.Name, "RecycleScoped", StringComparison.Ordinal);
                ends.UnionWith(places.Of(instance).Select(place => (place, scopedOnly)));
            }
            else if (Call.Of(operation) is { } call)
            {
                ends.UnionWith(places.EndsOf(call));
            }

            foreach ((Call? dispose, IOperation? resource, ILocalSymbol? local) in Disposals(operation))
            {
                if (dispose is not null)
                {
                    ends.UnionWith(places.EndsOf(dispose));
                }
                else
                {
                    ImmutableArray<Place> owners = local is null ? places.Of(resource) : [new Place(local, [])];
                    ends.UnionWith(owners.Select(place => (place, false)));
                }
            }
        }

        return new MethodSummary(ends.ToImmutableHashSet(), returned.ToImmutableHashSet());
    }

    // What the `using` statements and declarations of an operation dispose: an arena or region (no call), or the
    // Dispose method of another object.
    private IEnumerable<(Call? Call, IOperation? Resource, ILocalSymbol? Local)> Disposals(IOperation operation)
    {
        IOperation? resources = operation switch
        {
            IUsingOperation statement => statement.Resources,
            IUsingDeclarationOperation declaration => declaration.DeclarationGroup,
            _ => null
        };
        if (resources is null)
        {
            yield break;
        }

        if (resources is not IVariableDeclarationGroupOperation group)
        {
            ITypeSymbol? type = PlaceResolver.Unwrap(resources).Type;
            if (_isBumpOwner(type))
            {
                yield return (null, resources, null);
            }
            else if (DisposeOf(type) is { } method)
            {
                yield return (new Call(method, resources, []), resources, null);
            }

            yield break;
        }

        foreach (IVariableDeclaratorOperation declarator in group.Declarations.SelectMany(declaration => declaration.Declarators))
        {
            ILocalSymbol local = declarator.Symbol;
            if (_isBumpOwner(local.Type))
            {
                yield return (null, null, local);
            }
            else if (DisposeOf(local.Type) is { } method)
            {
                yield return (new Call(method, null, [], local), null, local);
            }
        }
    }

    private IMethodSymbol? DisposeOf(ITypeSymbol? type)
    {
        if (type is null)
        {
            return null;
        }

        IMethodSymbol? contract = _compilation.GetSpecialType(SpecialType.System_IDisposable)
            .GetMembers("Dispose").OfType<IMethodSymbol>().FirstOrDefault();
        return contract is not null && type.FindImplementationForInterfaceMember(contract) is IMethodSymbol implementation
            ? implementation
            : type.GetMembers("Dispose").OfType<IMethodSymbol>().FirstOrDefault(method => method.Parameters.IsEmpty);
    }

    private static IEnumerable<IOperation> Own(IOperation root)
    {
        Stack<IOperation> pending = new();
        pending.Push(root);
        while (pending.Count != 0)
        {
            IOperation operation = pending.Pop();
            yield return operation;
            foreach (IOperation child in operation.ChildOperations)
            {
                if (child is not (IAnonymousFunctionOperation or ILocalFunctionOperation))
                {
                    pending.Push(child);
                }
            }
        }
    }

    internal Body? BodyOf(IMethodSymbol method, CancellationToken cancellation)
    {
        if (_bodies.TryGetValue(method, out Body? known))
        {
            return known;
        }

        if (!IsSource(method) || method.DeclaringSyntaxReferences.Length == 0)
        {
            return null;
        }

        SyntaxNode declaration = method.DeclaringSyntaxReferences[0].GetSyntax(cancellation);
        SemanticModel model = _compilation.GetSemanticModel(declaration.SyntaxTree);
        IOperation? operation = model.GetOperation(declaration, cancellation);
        bool isExpression = false;
        if (operation is null && declaration is ArrowExpressionClauseSyntax arrow)
        {
            operation = model.GetOperation(arrow.Expression, cancellation);
            isExpression = true;
        }

        return operation is null
            ? null
            : _bodies.GetOrAdd(method, new Body(operation, isExpression, PlaceResolver.LocalValues(operation)));
    }

    private Dictionary<IMethodSymbol, HashSet<IMethodSymbol>> FindImplementations(CancellationToken cancellation)
    {
        Dictionary<IMethodSymbol, HashSet<IMethodSymbol>> map = new(SymbolEqualityComparer.Default);
        Stack<INamespaceOrTypeSymbol> pending = new();
        pending.Push(_compilation.Assembly.GlobalNamespace);
        while (pending.Count != 0)
        {
            cancellation.ThrowIfCancellationRequested();
            INamespaceOrTypeSymbol container = pending.Pop();
            foreach (ISymbol member in container.GetMembers())
            {
                if (member is INamespaceOrTypeSymbol nested)
                {
                    pending.Push(nested);
                }
                else if (member is IMethodSymbol method)
                {
                    for (IMethodSymbol? overridden = method.OverriddenMethod; overridden is not null; overridden = overridden.OverriddenMethod)
                    {
                        Add(overridden, method);
                    }
                }
            }

            if (container is not INamedTypeSymbol { TypeKind: not TypeKind.Interface } type)
            {
                continue;
            }

            foreach (IMethodSymbol contract in type.AllInterfaces.SelectMany(item => item.GetMembers().OfType<IMethodSymbol>()))
            {
                if (type.FindImplementationForInterfaceMember(contract) is IMethodSymbol implementation)
                {
                    Add(contract, implementation);
                }
            }
        }

        return map;

        void Add(IMethodSymbol contract, IMethodSymbol implementation)
        {
            IMethodSymbol key = Normal(contract);
            if (!map.TryGetValue(key, out HashSet<IMethodSymbol>? set))
            {
                map[key] = set = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
            }

            set.Add(Normal(implementation));
        }
    }

    internal sealed class Body
    {
        internal Body(IOperation operation, bool isExpression, Dictionary<ISymbol, List<IOperation?>> assigned)
        {
            Operation = operation;
            IsExpression = isExpression;
            Assigned = assigned;
        }

        internal IOperation Operation { get; }

        internal bool IsExpression { get; }

        internal Dictionary<ISymbol, List<IOperation?>> Assigned { get; }
    }
}
