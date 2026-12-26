// What a ref struct's members can do with the views it holds. ParameterFlows says which inputs of a method can reach
// each of its outputs, by running the flow analysis over its body with one marked fact per input. RefStructs says
// which getters read no elements and which field a ref struct's auto-property is. Every "don't
// know" answer keeps the rule from the signature.
using System.Collections.Concurrent;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Supprocom.NativeAllocationManagement.Analyzers;

// (Output, Source): a parameter's ordinal, This, or (as an output only) Result.
internal sealed class ParameterFlows
{
    internal const int This = -1;
    // UGG override: UGG7001
    // Why: The result is marked -2 because parameters are numbered from zero and -1 stands for this.
    internal const int Result = -2;

    private readonly LeaseViewFlow.Symbols _symbols;
    private readonly ConcurrentDictionary<IMethodSymbol, Flows> _finished = new(SymbolEqualityComparer.Default);

    internal ParameterFlows(LeaseViewFlow.Symbols symbols) => _symbols = symbols;

    // Null: any input may reach any output the signature allows.
    internal ImmutableHashSet<(int Output, int Source)>? Of(Call call, CancellationToken cancellation) =>
        Join(call, method => Finished(method, cancellation), cancellation);

    private ImmutableHashSet<(int Output, int Source)>? Join(Call call, Func<IMethodSymbol, Flows> lookup, CancellationToken cancellation)
    {
        ImmutableArray<IMethodSymbol> targets = _symbols.Owners.Targets(call, cancellation);
        // Another assembly may override or implement what is visible to it.
        if (IsOpen(targets[0]))
        {
            return null;
        }

        ImmutableHashSet<(int, int)>? joined = null;
        foreach (IMethodSymbol target in targets)
        {
            // A declaration without a body is covered by its implementations.
            // UGG override: UGG7001
            // Why: An abstract declaration is skipped when there are other targets, because the implementations hold the bodies.
            if (target.IsAbstract && targets.Length > 1)
            {
                continue;
            }

            if (lookup(target).Pairs is not { } pairs)
            {
                return null;
            }

            joined = joined is null ? pairs : joined.Union(pairs);
        }

        return joined;
    }

    private static bool IsOpen(IMethodSymbol method)
    {
        bool replaceable = method.ContainingType is { TypeKind: TypeKind.Interface }
            ? method.MethodKind != MethodKind.LocalFunction && (method.IsVirtual || method.IsAbstract)
            : (method.IsVirtual || method.IsAbstract || method.IsOverride) && !method.IsSealed && method.ContainingType is { IsSealed: false };
        if (!replaceable)
        {
            return false;
        }

        for (ISymbol? symbol = method; symbol is not null and not INamespaceSymbol; symbol = symbol.ContainingSymbol)
        {
            if (symbol.DeclaredAccessibility is Accessibility.Private or Accessibility.Internal or Accessibility.ProtectedAndInternal)
            {
                return false;
            }
        }

        return true;
    }

    // Only a body whose signature can hand a view back is followed; for any other the signature rule stands.
    private bool HasFlows(IMethodSymbol method) =>
        method.MethodKind is MethodKind.Ordinary or MethodKind.LocalFunction or MethodKind.ExplicitInterfaceImplementation
            or MethodKind.UserDefinedOperator or MethodKind.Conversion
        && CanPassOn(method)
        && _symbols.Owners.IsSource(method) && method.DeclaringSyntaxReferences.Length != 0;

    private static bool CanPassOn(IMethodSymbol method) =>
        method.ReturnsByRef || method.ReturnsByRefReadonly || method.ReturnType.IsRefLikeType
        || method.Parameters.Any(parameter => parameter.RefKind is RefKind.Ref or RefKind.Out && parameter.Type.IsRefLikeType)
        || (!method.IsStatic && !method.IsReadOnly && method.ContainingType is { IsRefLikeType: true, IsReadOnly: false });

    private Flows Finished(IMethodSymbol method, CancellationToken cancellation)
    {
        if (!HasFlows(method))
        {
            return Flows.Unknown;
        }

        if (_finished.TryGetValue(method, out Flows? known))
        {
            return known;
        }

        // Every followed method reachable from here; recursion needs no special case.
        Dictionary<IMethodSymbol, (ControlFlowGraph? Graph, Flows Flows)> work = new(SymbolEqualityComparer.Default);
        List<IMethodSymbol> found = [];
        Queue<IMethodSymbol> pending = new();
        pending.Enqueue(method);
        while (pending.Count != 0)
        {
            cancellation.ThrowIfCancellationRequested();
            IMethodSymbol next = pending.Dequeue();
            if (!HasFlows(next) || work.ContainsKey(next) || _finished.ContainsKey(next))
            {
                continue;
            }

            ControlFlowGraph? graph = GraphOf(next, cancellation);
            work[next] = (graph, graph is null ? Flows.Unknown : Flows.Nothing);
            found.Add(next);
            foreach (IMethodSymbol callee in _symbols.Owners.Callees(next, cancellation))
            {
                pending.Enqueue(callee);
            }
        }

        // Callees first. A method that grows sends back only the ones that have read it.
        found.Reverse();
        Queue<IMethodSymbol> due = new(found);
        HashSet<IMethodSymbol> queued = new(found, SymbolEqualityComparer.Default);
        Dictionary<IMethodSymbol, HashSet<IMethodSymbol>> readers = new(SymbolEqualityComparer.Default);
        Flows Current(IMethodSymbol target, IMethodSymbol reader)
        {
            if (!work.TryGetValue(target, out (ControlFlowGraph? Graph, Flows Flows) working))
            {
                return _finished.TryGetValue(target, out Flows? done) ? done : Flows.Unknown;
            }

            if (!readers.TryGetValue(target, out HashSet<IMethodSymbol>? seen))
            {
                readers[target] = seen = new(SymbolEqualityComparer.Default);
            }

            seen.Add(reader);
            return working.Flows;
        }

        while (due.Count != 0)
        {
            cancellation.ThrowIfCancellationRequested();
            IMethodSymbol member = due.Dequeue();
            queued.Remove(member);
            (ControlFlowGraph? graph, Flows before) = work[member];
            if (graph is null || before.Pairs is null)
            {
                continue;
            }

            ImmutableHashSet<(int, int)>? now = LeaseViewFlow.Trace(
                graph, member, _symbols, call => Join(call, target => Current(target, member), cancellation), cancellation);
            if (now is not null && now.IsSubsetOf(before.Pairs))
            {
                continue;
            }

            work[member] = (graph, now is null ? Flows.Unknown : new Flows(before.Pairs.Union(now)));
            if (readers.TryGetValue(member, out HashSet<IMethodSymbol>? stale))
            {
                foreach (IMethodSymbol reader in stale.Where(queued.Add))
                {
                    due.Enqueue(reader);
                }
            }
        }

        foreach (KeyValuePair<IMethodSymbol, (ControlFlowGraph? Graph, Flows Flows)> pair in work)
        {
            _finished.TryAdd(pair.Key, pair.Value.Flows);
        }

        return work[method].Flows;
    }

    // The graph of a method or local function, or null when the flow analysis does not follow something in its body.
    private ControlFlowGraph? GraphOf(IMethodSymbol method, CancellationToken cancellation)
    {
        if (_symbols.Owners.BodyOf(method, cancellation) is not { } body || !IsFollowed(body.Operation, method))
        {
            return null;
        }

        IOperation root = body.Operation;
        while (root.Parent is { } parent)
        {
            root = parent;
        }

        ControlFlowGraph? graph = root switch
        {
            IMethodBodyOperation declaration => ControlFlowGraph.Create(declaration, cancellation),
            IBlockOperation block => ControlFlowGraph.Create(block, cancellation),
            _ => null
        };
        return graph is null || method.MethodKind != MethodKind.LocalFunction ? graph : LocalGraph(graph, method, cancellation);
    }

    private static ControlFlowGraph? LocalGraph(ControlFlowGraph graph, IMethodSymbol method, CancellationToken cancellation)
    {
        foreach (IMethodSymbol local in graph.LocalFunctions)
        {
            ControlFlowGraph inner = graph.GetLocalFunctionControlFlowGraph(local, cancellation);
            if (SymbolEqualityComparer.Default.Equals(local, method))
            {
                return inner;
            }

            if (LocalGraph(inner, method, cancellation) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    // Pointers, values of a type parameter that may be a ref struct, deconstruction into fields, interpolated string
    // handlers, operations Roslyn does not describe, and parameters that are not the method's own (the receiver of an
    // extension block, a primary constructor's): the trace gives those no mark.
    private static bool IsFollowed(IOperation body, IMethodSymbol method) =>
        body.DescendantsAndSelf().All(operation =>
            operation.Kind is not (OperationKind.None or OperationKind.Invalid or OperationKind.DeconstructionAssignment
                or OperationKind.InterpolatedStringHandlerCreation or OperationKind.AddressOf)
            && operation.Type is not ({ TypeKind: TypeKind.Pointer or TypeKind.FunctionPointer }
                or ITypeParameterSymbol { AllowsRefLikeType: true })
            && (operation is not IParameterReferenceOperation read || IsOwn(read.Parameter.ContainingSymbol, method)));

    private static bool IsOwn(ISymbol owner, IMethodSymbol method) =>
        owner is IMethodSymbol { MethodKind: MethodKind.AnonymousFunction or MethodKind.LocalFunction }
        || SymbolEqualityComparer.Default.Equals(owner, method);

    private sealed class Flows
    {
        internal static readonly Flows Unknown = new(null);
        internal static readonly Flows Nothing = new(ImmutableHashSet<(int, int)>.Empty);

        internal Flows(ImmutableHashSet<(int Output, int Source)>? pairs) => Pairs = pairs;

        internal ImmutableHashSet<(int Output, int Source)>? Pairs { get; }
    }
}

internal sealed class RefStructs
{
    // BCL members that read no elements. Reference assemblies drop the compiler's auto-property mark.
    private static readonly Dictionary<string, ImmutableHashSet<string>> BclStateOnly = new(StringComparer.Ordinal)
    {
        ["System.Span<T>"] = Names("Length", "IsEmpty"),
        ["System.ReadOnlySpan<T>"] = Names("Length", "IsEmpty"),
        ["System.Text.Json.Utf8JsonReader"] = Names(
            "BytesConsumed", "TokenStartIndex", "CurrentDepth", "TokenType", "HasValueSequence", "ValueIsEscaped",
            "IsFinalBlock", "CurrentState")
    };

    private readonly OwnerSummaries _owners;
    private readonly Func<ITypeSymbol, bool> _isLibrary;

    internal RefStructs(OwnerSummaries owners, Func<ITypeSymbol, bool> isLibrary)
    {
        _owners = owners;
        _isLibrary = isLibrary;
    }

    private static ImmutableHashSet<string> Names(params string[] names) => names.ToImmutableHashSet(StringComparer.Ordinal);

    // A getter that only copies state of the ref struct itself, so calling it reads nothing the views point to.
    internal bool ReadsNoElements(IPropertyReferenceOperation read, CancellationToken cancellation) =>
        ReadsNoElements(read, new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default), cancellation);

    private bool ReadsNoElements(IPropertyReferenceOperation read, HashSet<IMethodSymbol> seen, CancellationToken cancellation)
    {
        IPropertySymbol property = read.Property;
        if (read.Instance?.Type is not { IsRefLikeType: true } || !read.Arguments.IsEmpty || property.RefKind != RefKind.None
            || property.Type is { IsRefLikeType: true } or ITypeParameterSymbol or { TypeKind: TypeKind.Pointer }
            || property.GetMethod is not { } getter)
        {
            return false;
        }

        if (_owners.IsSource(property))
        {
            return ReadsNoView(getter, seen, cancellation);
        }

        return IsCompilerGenerated(getter)
            || (BclStateOnly.TryGetValue(property.ContainingType.OriginalDefinition.ToDisplayString(), out ImmutableHashSet<string>? names)
                && names.Contains(property.Name));
    }

    // Every use of `this` in the body is a field that holds no view or address, a view field asked only for what reads
    // no elements, or another such getter.
    private bool ReadsNoView(IMethodSymbol getter, HashSet<IMethodSymbol> seen, CancellationToken cancellation)
    {
        IMethodSymbol definition = OwnerSummaries.Normal(getter);
        if (!seen.Add(definition) || (definition.AssociatedSymbol is IPropertySymbol auto && _owners.IsAuto(auto)))
        {
            return true;
        }

        return _owners.BodyOf(definition, cancellation) is { } body
            && body.Operation.DescendantsAndSelf().All(operation => operation switch
            {
                IInstanceReferenceOperation { Parent: IFieldReferenceOperation field } =>
                    !HoldsView(field.Field) || OnlyAsked(field, seen, cancellation),
                IInstanceReferenceOperation { Parent: IPropertyReferenceOperation { Property.GetMethod: { } next } property } =>
                    property.Property.RefKind == RefKind.None && !property.Property.Type.IsRefLikeType
                        && ReadsNoView(next, seen, cancellation),
                IInstanceReferenceOperation => false,
                // A local function may read `this` through a copy the walk above does not see.
                IInvocationOperation { TargetMethod.MethodKind: MethodKind.LocalFunction } => false,
                _ => true
            });
    }

    // `_view.Length`: the one thing done with a view field is a member that itself reads no elements.
    private bool OnlyAsked(IFieldReferenceOperation field, HashSet<IMethodSymbol> seen, CancellationToken cancellation) =>
        field.Field.RefKind == RefKind.None && field.Parent is IPropertyReferenceOperation member && member.Instance == field
        && ReadsNoElements(member, seen, cancellation);

    private bool HoldsView(IFieldSymbol field) =>
        field.RefKind != RefKind.None || HoldsAddress(field.Type, new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default));

    // A view, an address, something of this library, or a type that may be one; a struct holds what its fields do.
    private bool HoldsAddress(ITypeSymbol type, HashSet<ITypeSymbol> seen) =>
        type.IsRefLikeType
        || type is ITypeParameterSymbol or { TypeKind: TypeKind.Pointer or TypeKind.FunctionPointer }
            or { SpecialType: SpecialType.System_IntPtr or SpecialType.System_UIntPtr }
        || _isLibrary(type)
        || (type.IsValueType && seen.Add(type) && type.GetMembers().OfType<IFieldSymbol>()
            .Any(field => !field.IsStatic && (field.RefKind != RefKind.None || HoldsAddress(field.Type, seen))));

    private static bool IsCompilerGenerated(ISymbol symbol) =>
        symbol.GetAttributes().Any(attribute => string.Equals(
            attribute.AttributeClass?.ToDisplayString(), "System.Runtime.CompilerServices.CompilerGeneratedAttribute", StringComparison.Ordinal));

    // The backing field of an auto-property, which behaves like a field. Another assembly shows it only by name, so
    // both accessors must carry the compiler's mark there.
    internal IFieldSymbol? BackingField(IPropertySymbol property)
    {
        if (property.ContainingType is not { IsRefLikeType: true } type || _owners.IsSource(property))
        {
            return property.ContainingType.GetMembers().OfType<IFieldSymbol>()
                .FirstOrDefault(candidate => SymbolEqualityComparer.Default.Equals(candidate.AssociatedSymbol, property));
        }

        if (property.GetMethod is not { } getter || !IsCompilerGenerated(getter)
            || property.SetMethod is not { } setter || !IsCompilerGenerated(setter))
        {
            return null;
        }

        string backing = "<" + property.Name + ">k__BackingField";
        return Fields(type).FirstOrDefault(field => string.Equals(field.Name, backing, StringComparison.Ordinal));
    }

    // Roslyn imports every instance field of a referenced struct, the private ones included.
    internal static IEnumerable<IFieldSymbol> Fields(ITypeSymbol type) =>
        type.GetMembers().OfType<IFieldSymbol>().Where(field => !field.IsStatic);
}
