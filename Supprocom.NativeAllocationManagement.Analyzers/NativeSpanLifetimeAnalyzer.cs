using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Supprocom.NativeAllocationManagement.Analyzers;

/// <summary>Rejects lease spans used after their lease or owner ended the storage.</summary>
/// <remarks>
/// AsSpan validates once and returns a span without ownership. The compiler keeps the
/// span inside the lease's method; this flow analysis covers the remaining hazard inside
/// that method: a span local reachable after Dispose, Move, an owner Reset, a scoped
/// recycle or the end of the owning region or arena.
/// </remarks>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class NativeSpanLifetimeAnalyzer : DiagnosticAnalyzer
{
    private static readonly DiagnosticDescriptor SpanAfterLeaseEnd = new(
        "NAM1051",
        "Lease span is used after its storage ended",
        "Span '{0}' comes from a NAM lease and is used after '{1}'. A span carries no ownership; take a new span from a current lease.",
        "Supprocom.NativeAllocationManagement",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Span '{0}' comes from a NAM lease and is used after '{1}'. A span carries no ownership; take a new span from a current lease.",
        helpLinkUri: "https://github.com/Supprocom/NativeAllocationManagement/blob/main/docs/diagnostics/NAM1051.md",
        customTags: WellKnownDiagnosticTags.Telemetry);

    private static readonly DiagnosticDescriptor MemoryAfterOwnerEnd = new(
        "NAM1052",
        "Owner memory is used after its storage ended",
        "Memory '{0}' comes from a NAM owner's AsMemory() and is used after '{1}'. A Memory<T> is valid only while its owner is; take a new one from a current owner.",
        "Supprocom.NativeAllocationManagement",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Memory '{0}' comes from a NAM owner's AsMemory() and is used after '{1}'. A Memory<T> is valid only while its owner is; take a new one from a current owner.",
        helpLinkUri: "https://github.com/Supprocom/NativeAllocationManagement/blob/main/docs/diagnostics/NAM1052.md",
        customTags: WellKnownDiagnosticTags.Telemetry);

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        ImmutableArray.Create(SpanAfterLeaseEnd, MemoryAfterOwnerEnd);

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        if (context is null)
        {
            throw new ArgumentNullException(nameof(context));
        }

        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationStartAction(startContext =>
        {
            Symbols symbols = new(startContext.Compilation);
            if (!symbols.IsAvailable)
            {
                return;
            }

            startContext.RegisterOperationBlockAction(blockContext => AnalyzeBlock(blockContext, symbols));
        });
    }

    private static void AnalyzeBlock(OperationBlockAnalysisContext context, Symbols symbols)
    {
        foreach (IOperation block in context.OperationBlocks)
        {
            if (!block.DescendantsAndSelf().Any(operation =>
                symbols.IsLeaseAsSpan(operation)
                || symbols.IsOwnerAsMemory(operation)
                || symbols.IsNativeObjectTrackable(operation)))
            {
                continue;
            }

            ControlFlowGraph graph = context.GetControlFlowGraph(block);
            HashSet<Location> reported = [];
            AnalyzeGraph(graph, symbols, context, reported);
        }
    }

    private static void AnalyzeGraph(
        ControlFlowGraph graph,
        Symbols symbols,
        OperationBlockAnalysisContext context,
        HashSet<Location> reported)
    {
        Dictionary<ISymbol, LeaseOrigin> leases = CollectLeaseOrigins(graph, symbols);
        ImmutableArray<BasicBlock> blocks = graph.Blocks;
        FlowState?[] entry = new FlowState?[blocks.Length];
        entry[0] = new FlowState();
        Queue<int> work = new();
        work.Enqueue(0);
        int budget = blocks.Length * 64;
        while (work.Count != 0 && budget-- > 0)
        {
            int ordinal = work.Dequeue();
            FlowState state = entry[ordinal]!.Clone();
            Walker walker = new(symbols, leases, state, report: null);
            walker.VisitBlock(blocks[ordinal]);
            foreach (ControlFlowBranch? branch in new[] { blocks[ordinal].FallThroughSuccessor, blocks[ordinal].ConditionalSuccessor })
            {
                if (branch?.Destination is not BasicBlock destination)
                {
                    continue;
                }

                // Finally regions on this branch run before control reaches the
                // destination; a using statement's implicit Dispose lives there.
                FlowState outgoing = state;
                if (!branch.FinallyRegions.IsEmpty)
                {
                    outgoing = state.Clone();
                    Walker finallyWalker = new(symbols, leases, outgoing, report: null);
                    foreach (ControlFlowRegion region in branch.FinallyRegions)
                    {
                        foreach (BasicBlock finallyBlock in blocks
                            .Skip(region.FirstBlockOrdinal)
                            .Take(region.LastBlockOrdinal - region.FirstBlockOrdinal + 1))
                        {
                            finallyWalker.VisitBlock(finallyBlock);
                        }
                    }
                }

                FlowState? previous = entry[destination.Ordinal];
                FlowState merged = previous is null ? outgoing.Clone() : previous.Merge(outgoing);
                if (previous is null || !merged.SameAs(previous))
                {
                    entry[destination.Ordinal] = merged;
                    work.Enqueue(destination.Ordinal);
                }
            }
        }

        foreach (BasicBlock block in blocks)
        {
            if (entry[block.Ordinal] is not FlowState state)
            {
                continue;
            }

            Walker walker = new(symbols, leases, state.Clone(), (syntax, span, reason, isMemory) =>
            {
                Location location = syntax.GetLocation();
                if (reported.Add(location))
                {
                    context.ReportDiagnostic(Diagnostic.Create(isMemory ? MemoryAfterOwnerEnd : SpanAfterLeaseEnd, location, span, reason));
                }
            });
            walker.VisitBlock(block);
        }

        foreach (IMethodSymbol localFunction in graph.LocalFunctions)
        {
            AnalyzeGraph(graph.GetLocalFunctionControlFlowGraph(localFunction), symbols, context, reported);
        }

        foreach (IFlowAnonymousFunctionOperation anonymous in blocks
            .SelectMany(block => block.Operations.Concat(block.BranchValue is null ? [] : [block.BranchValue]))
            .SelectMany(operation => operation.DescendantsAndSelf())
            .OfType<IFlowAnonymousFunctionOperation>())
        {
            AnalyzeGraph(graph.GetAnonymousFunctionControlFlowGraph(anonymous), symbols, context, reported);
        }
    }

    // Flow-insensitive: which owner produced each lease local, and whether it is scoped.
    private static Dictionary<ISymbol, LeaseOrigin> CollectLeaseOrigins(ControlFlowGraph graph, Symbols symbols)
    {
        Dictionary<ISymbol, LeaseOrigin> origins = new(SymbolEqualityComparer.Default);
        foreach (IOperation operation in graph.Blocks
            .SelectMany(block => block.Operations)
            .SelectMany(operation => operation.DescendantsAndSelf()))
        {
            if (operation is ISimpleAssignmentOperation { Target: ILocalReferenceOperation target } assignment
                && symbols.IsLease(target.Local.Type)
                && Unwrap(assignment.Value) is IInvocationOperation acquisition
                && symbols.IsAcquisition(acquisition.TargetMethod))
            {
                origins[target.Local] = new LeaseOrigin(
                    acquisition.TargetMethod.IsStatic
                        ? acquisition.TargetMethod.ContainingType.GetMembers("Shared").OfType<IPropertySymbol>().FirstOrDefault()
                        : SymbolOf(acquisition.Instance),
                    acquisition.TargetMethod.Name.IndexOf("Scoped", StringComparison.Ordinal) >= 0);
            }
            else if (operation is IInvocationOperation tryAcquisition
                && symbols.IsAcquisition(tryAcquisition.TargetMethod))
            {
                foreach (IArgumentOperation argument in tryAcquisition.Arguments)
                {
                    if (argument.Parameter?.RefKind == RefKind.Out
                        && Unwrap(argument.Value) is ILocalReferenceOperation outLease
                        && symbols.IsLease(outLease.Local.Type))
                    {
                        origins[outLease.Local] = new LeaseOrigin(
                            SymbolOf(tryAcquisition.Instance),
                            tryAcquisition.TargetMethod.Name.IndexOf("Scoped", StringComparison.Ordinal) >= 0);
                    }
                }
            }
            else if (operation is ISimpleAssignmentOperation { Target: ILocalReferenceOperation mapTarget } mapAssignment
                && symbols.IsNativeMap(mapTarget.Local.Type)
                && Unwrap(mapAssignment.Value) is IObjectCreationOperation mapCreation)
            {
                foreach (IArgumentOperation arg in mapCreation.Arguments)
                {
                    if (symbols.IsAnyAllocator(arg.Parameter?.Type) && SymbolOf(arg.Value) is ISymbol allocatorSym)
                    {
                        origins[mapTarget.Local] = new LeaseOrigin(allocatorSym, scoped: false);
                        break;
                    }
                }
            }
        }

        return origins;
    }

    private static IOperation Unwrap(IOperation operation)
    {
        while (operation is IConversionOperation conversion)
        {
            operation = conversion.Operand;
        }

        return operation;
    }

    private static ISymbol? SymbolOf(IOperation? operation) => operation is null ? null : Unwrap(operation) switch
    {
        ILocalReferenceOperation local => local.Local,
        // owner.Value of a nullable owner is the owner variable itself.
        IPropertyReferenceOperation { Property.Name: "Value", Instance: { } nullable }
            when nullable.Type?.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T => SymbolOf(nullable),
        IParameterReferenceOperation parameter => parameter.Parameter,
        IFieldReferenceOperation field => field.Field,
        IPropertyReferenceOperation property => property.Property,
        _ => null
    };

    private sealed class Walker
    {
        private readonly Symbols _symbols;
        private readonly Dictionary<ISymbol, LeaseOrigin> _leases;
        private readonly FlowState _state;
        private readonly Action<SyntaxNode, string, string, bool>? _report;

        internal Walker(
            Symbols symbols,
            Dictionary<ISymbol, LeaseOrigin> leases,
            FlowState state,
            Action<SyntaxNode, string, string, bool>? report)
        {
            _symbols = symbols;
            _leases = leases;
            _state = state;
            _report = report;
        }

        internal void VisitBlock(BasicBlock block)
        {
            foreach (IOperation operation in block.Operations)
            {
                Visit(operation);
            }

            if (block.BranchValue is not null)
            {
                Visit(block.BranchValue);
            }
        }

        private void Visit(IOperation operation)
        {
            switch (operation)
            {
                case ISimpleAssignmentOperation { Target: ILocalReferenceOperation target } assignment
                    when Symbols.IsSpan(target.Local.Type)
                        || Symbols.IsMemory(target.Local.Type)
                        || _symbols.IsNativeObjectView(target.Local.Type)
                        || (target.Local.IsRef && assignment.IsRef):
                    Visit(assignment.Value);
                    Assign(target.Local, assignment.Value);
                    return;
                case IAssignmentOperation { Target: var assignTarget } mapAssign
                    when Unwrap(assignTarget) is IPropertyReferenceOperation { Instance: { } mapInst } mapProp
                        && _symbols.IsNativeMap(mapInst.Type):
                    Visit(mapProp.Instance);
                    foreach (IArgumentOperation arg in mapProp.Arguments)
                    {
                        Visit(arg);
                    }

                    Visit(mapAssign.Value);
                    if (SymbolOf(mapInst) is ISymbol assignedMap)
                    {
                        End(fact => SymbolEqualityComparer.Default.Equals(fact.Lease, assignedMap), assignedMap.Name + "[] = ...");
                    }

                    return;
                case IIncrementOrDecrementOperation { Target: var incTarget } mapInc
                    when Unwrap(incTarget) is IPropertyReferenceOperation { Instance: { } mapInst2 }
                        && _symbols.IsNativeMap(mapInst2.Type):
                    foreach (IOperation child in mapInc.ChildOperations)
                    {
                        Visit(child);
                    }

                    if (SymbolOf(mapInst2) is ISymbol incrementedMap)
                    {
                        End(fact => SymbolEqualityComparer.Default.Equals(fact.Lease, incrementedMap), incrementedMap.Name + "[] = ...");
                    }

                    return;
                case ILocalReferenceOperation reference
                    when _state.Spans.TryGetValue(reference.Local, out SpanFact? fact) && fact.EndedBy is not null:
                    _report?.Invoke(reference.Syntax, reference.Local.Name, fact.EndedBy, fact.IsMemory);
                    return;
                case IFlowCaptureOperation { Value: { } captured } capture:
                    // A using over an existing variable disposes the captured resource.
                    if (Unwrap(captured) is ILocalReferenceOperation or IParameterReferenceOperation && SymbolOf(captured) is ISymbol resource)
                    {
                        _state.Captures[capture.Id] = resource;
                    }

                    break;
                case IInvocationOperation invocation:
                    if (invocation.Instance is not null)
                    {
                        Visit(invocation.Instance);
                    }

                    foreach (IArgumentOperation argument in invocation.Arguments)
                    {
                        if (argument.Parameter?.RefKind == RefKind.Out && Symbols.IsSpan(argument.Parameter.Type))
                        {
                            continue;
                        }

                        Visit(argument);
                    }

                    ApplyEnd(invocation);
                    if (_symbols.IsSharedRingTryRead(invocation)
                        && invocation.Instance is not null
                        && SymbolOf(invocation.Instance) is ISymbol ringSym)
                    {
                        foreach (IArgumentOperation argument in invocation.Arguments)
                        {
                            if (argument.Parameter?.RefKind == RefKind.Out
                                && ExtractOutLocal(argument.Value) is ILocalSymbol outSpanLocal
                                && Symbols.IsSpan(outSpanLocal.Type))
                            {
                                _state.Spans[outSpanLocal] = new SpanFact(ringSym, ringSym, scoped: false, endedBy: null, isMemory: false);
                            }
                        }
                    }

                    return;
            }

            foreach (IOperation child in operation.ChildOperations)
            {
                Visit(child);
            }
        }

        private void Assign(ILocalSymbol span, IOperation value)
        {
            SpanFact? fact = Derive(value);
            if (fact is null)
            {
                _state.Spans.Remove(span);
            }
            else
            {
                _state.Spans[span] = fact;
            }
        }

        private SpanFact? Derive(IOperation value)
        {
            value = Unwrap(value);
            if (value is ILocalReferenceOperation other && _state.Spans.TryGetValue(other.Local, out SpanFact? copied))
            {
                return copied;
            }

            // A range of a tracked memory or span (memory[2..], span[1..]) is the compiler's Slice.
            if (value is IImplicitIndexerReferenceOperation { Instance: { } indexed }
                && Derive(indexed) is SpanFact ranged)
            {
                return ranged;
            }

            if (value is IPropertyReferenceOperation { Instance: { } tableInstance } tableProp
                && Symbols.IsSpan(tableProp.Type)
                && _symbols.IsUtf8Table(tableInstance.Type))
            {
                ISymbol? idSym = tableProp.Arguments.Length >= 1 ? SymbolOf(tableProp.Arguments[0].Value) : null;
                return new SpanFact(idSym, SymbolOf(tableInstance), scoped: false, endedBy: null, isMemory: false);
            }

            if (value is IPropertyReferenceOperation { Instance: { } propInstance } propRef
                && (Symbols.IsSpan(propRef.Type) || propRef.Property.RefKind != RefKind.None)
                && Derive(propInstance) is SpanFact propFact)
            {
                return propFact;
            }

            if (value is IArrayElementReferenceOperation or IFieldReferenceOperation)
            {
                foreach (ILocalReferenceOperation nestedLocal in value.DescendantsAndSelf().OfType<ILocalReferenceOperation>())
                {
                    if (_state.Spans.TryGetValue(nestedLocal.Local, out SpanFact? nestedFact))
                    {
                        return nestedFact;
                    }
                }
            }

            if (value is not IInvocationOperation invocation)
            {
                return null;
            }

            if (_symbols.IsNativeObjectViewGet(invocation, out IOperation? viewOwnerOp, out IOperation? handleOp))
            {
                return new SpanFact(SymbolOf(handleOp), SymbolOf(viewOwnerOp), scoped: false, endedBy: null, isMemory: false);
            }

            if (_symbols.IsNativeMapRefGet(invocation, out IOperation? mapOp))
            {
                ISymbol? mapSym = SymbolOf(mapOp);
                LeaseOrigin? mapOrigin = mapSym is not null && _leases.TryGetValue(mapSym, out LeaseOrigin? knownMapOrigin) ? knownMapOrigin : null;
                return new SpanFact(mapSym, mapOrigin?.Owner, scoped: false, endedBy: null, isMemory: false);
            }

            if (_symbols.IsNativeTextOrListAsSpan(invocation))
            {
                ISymbol? handleSym = SymbolOf(invocation.Instance);
                ISymbol? ownerSym = invocation.Arguments.Length >= 1 ? SymbolOf(invocation.Arguments[0].Value) : null;
                return new SpanFact(handleSym, ownerSym, scoped: false, endedBy: null, isMemory: false);
            }

            if (invocation.Instance is not null
                && (Symbols.IsSpan(invocation.Type) || invocation.TargetMethod.RefKind != RefKind.None)
                && Derive(invocation.Instance) is SpanFact receiverFact)
            {
                ISymbol? explicitOwner = invocation.Arguments.FirstOrDefault(a => _symbols.IsAnyAllocator(a.Parameter?.Type)) is { } ownerArg
                    ? SymbolOf(ownerArg.Value)
                    : null;
                return explicitOwner is null
                    ? receiverFact
                    : new SpanFact(receiverFact.Lease, explicitOwner, receiverFact.Scoped, receiverFact.EndedBy, isMemory: false);
            }

            if (_symbols.IsOwnerAsMemory(invocation))
            {
                ISymbol? owner = invocation.Instance is null ? null : SymbolOf(invocation.Instance);
                return owner is null ? null : new SpanFact(owner, null, false, null, isMemory: true);
            }

            if (_symbols.IsLeaseAsSpan(invocation))
            {
                IOperation? receiver = invocation.Instance is null ? null : Unwrap(invocation.Instance);
                if (receiver is IInvocationOperation acquisition && _symbols.IsAcquisition(acquisition.TargetMethod))
                {
                    return new SpanFact(null, SymbolOf(acquisition.Instance), acquisition.TargetMethod.Name.IndexOf("Scoped", StringComparison.Ordinal) >= 0, null, isMemory: false);
                }

                ISymbol? lease = SymbolOf(receiver);
                LeaseOrigin? origin = lease is not null && _leases.TryGetValue(lease, out LeaseOrigin? known) ? known : null;
                return new SpanFact(lease, origin?.Owner, origin?.Scoped ?? false, null, isMemory: false);
            }

            // Slices and conversions of a tracked span share its storage.
            if ((Symbols.IsSpan(invocation.TargetMethod.ContainingType) || Symbols.IsMemory(invocation.TargetMethod.ContainingType))
                && invocation.Instance is not null
                && Unwrap(invocation.Instance) is ILocalReferenceOperation source
                && _state.Spans.TryGetValue(source.Local, out SpanFact? sliced)
                && (Symbols.IsSpan(invocation.Type) || Symbols.IsMemory(invocation.Type)))
            {
                return sliced;
            }

            if (invocation.TargetMethod.MethodKind == MethodKind.Conversion
                && invocation.Arguments.Length == 1
                && Unwrap(invocation.Arguments[0].Value) is ILocalReferenceOperation converted
                && _state.Spans.TryGetValue(converted.Local, out SpanFact? conversion))
            {
                return conversion;
            }

            return null;
        }

        private void ApplyEnd(IInvocationOperation invocation)
        {
            string name = invocation.TargetMethod.Name;
            ISymbol? receiver = invocation.Instance is IFlowCaptureReferenceOperation captureReference
                && _state.Captures.TryGetValue(captureReference.Id, out ISymbol? captured)
                    ? captured
                    : SymbolOf(invocation.Instance);
            if (string.Equals(name, "Move", StringComparison.Ordinal)
                && invocation.Instance is null
                && (_symbols.IsLease(invocation.TargetMethod.ContainingType) || _symbols.IsMemoryOwner(invocation.TargetMethod.ContainingType)))
            {
                foreach (IArgumentOperation argument in invocation.Arguments)
                {
                    if (argument.Parameter?.RefKind == RefKind.Ref && SymbolOf(argument.Value) is ISymbol moved)
                    {
                        End(fact => SymbolEqualityComparer.Default.Equals(fact.Lease, moved), moved.Name + " was moved");
                    }
                }

                return;
            }

            // Sharing consumes the unique transfer it is given by reference.
            if (string.Equals(name, "Create", StringComparison.Ordinal)
                && invocation.Instance is null
                && _symbols.IsSharedOwner(invocation.TargetMethod.ContainingType))
            {
                foreach (IArgumentOperation argument in invocation.Arguments)
                {
                    if (argument.Parameter?.RefKind == RefKind.Ref && SymbolOf(argument.Value) is ISymbol consumed)
                    {
                        End(fact => SymbolEqualityComparer.Default.Equals(fact.Lease, consumed), consumed.Name + " was shared");
                    }
                }

                return;
            }

            if (name is "Free" or "FreeObject")
            {
                if (invocation.Instance is null
                    && Symbols.IsGeneratedNativeObjectExtension(invocation.TargetMethod)
                    && invocation.Arguments.Length >= 2
                    && SymbolOf(invocation.Arguments[1].Value) is ISymbol extFreed)
                {
                    End(fact => SymbolEqualityComparer.Default.Equals(fact.Lease, extFreed), extFreed.Name + " was freed");
                    return;
                }

                if (invocation.Instance is not null)
                {
                    if (_symbols.IsPoolOwner(invocation.TargetMethod.ContainingType)
                        && invocation.Arguments.Length >= 1
                        && SymbolOf(invocation.Arguments[0].Value) is ISymbol poolFreed)
                    {
                        End(fact => SymbolEqualityComparer.Default.Equals(fact.Lease, poolFreed), poolFreed.Name + " was freed");
                        return;
                    }

                    if (_symbols.IsNativeTextOrList(invocation.TargetMethod.ContainingType) && receiver is not null)
                    {
                        End(fact => SymbolEqualityComparer.Default.Equals(fact.Lease, receiver), receiver.Name + ".Free()");
                        return;
                    }
                }
            }

            if (invocation.Instance is null
                && _symbols.IsNativeMapUtf8Ext(invocation.TargetMethod.ContainingType)
                && name is "Increment" or "Set" or "GetValueRefOrAddDefault" or "Remove"
                && invocation.Arguments.Length >= 1
                && SymbolOf(invocation.Arguments[0].Value) is ISymbol extMap)
            {
                End(fact => SymbolEqualityComparer.Default.Equals(fact.Lease, extMap), extMap.Name + "." + name + "()");
                return;
            }

            if (receiver is null)
            {
                return;
            }

            // A using over a variable disposes through IDisposable on the captured or converted resource.
            bool disposesCapture = invocation.Instance is IFlowCaptureReferenceOperation;
            ITypeSymbol? receiverType = invocation.Instance is null ? null : Unwrap(invocation.Instance).Type;
            if (string.Equals(name, "Dispose", StringComparison.Ordinal)
                && (disposesCapture
                    || _symbols.IsLease(invocation.TargetMethod.ContainingType)
                    || _symbols.IsMemoryOwner(invocation.TargetMethod.ContainingType)
                    || _symbols.IsPoolOwner(invocation.TargetMethod.ContainingType)
                    || _symbols.IsBumpOwner(invocation.TargetMethod.ContainingType)
                    || _symbols.IsNativeMap(invocation.TargetMethod.ContainingType)
                    || _symbols.IsSharedRing(invocation.TargetMethod.ContainingType)
                    || _symbols.IsLease(receiverType)
                    || _symbols.IsMemoryOwner(receiverType)
                    || _symbols.IsPoolOwner(receiverType)
                    || _symbols.IsBumpOwner(receiverType)
                    || _symbols.IsNativeMap(receiverType)
                    || _symbols.IsSharedRing(receiverType)))
            {
                End(
                    fact => SymbolEqualityComparer.Default.Equals(fact.Lease, receiver)
                        || SymbolEqualityComparer.Default.Equals(fact.Owner, receiver),
                    receiver.Name + ".Dispose()");
            }
            else if ((_symbols.IsSharedRing(invocation.TargetMethod.ContainingType) || _symbols.IsSharedRing(receiverType))
                && name is "TryRead" or "ResetAfterPeerCrash")
            {
                End(fact => SymbolEqualityComparer.Default.Equals(fact.Lease, receiver), receiver.Name + "." + name + "()");
            }
            else if ((_symbols.IsNativeMap(invocation.TargetMethod.ContainingType) || _symbols.IsNativeMap(receiverType))
                && name is "Add" or "TryAdd" or "GetValueRefOrAddDefault" or "Remove" or "Clear" or "EnsureCapacity")
            {
                End(fact => SymbolEqualityComparer.Default.Equals(fact.Lease, receiver), receiver.Name + "." + name + "()");
            }
            else if (_symbols.IsPoolOwner(invocation.TargetMethod.ContainingType)
                && name is "TrimRetainedMemory" or "TrimRetainedMemoryByBytes" or "TrimRetainedMemoryByLeaseSize")
            {
                // Pool trim only frees idle chunks; live NativeRef views remain valid.
            }
            else if (_symbols.IsBumpOwner(invocation.TargetMethod.ContainingType))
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

        private static ILocalSymbol? ExtractOutLocal(IOperation operation) => Unwrap(operation) switch
        {
            ILocalReferenceOperation localRef => localRef.Local,
            IDeclarationExpressionOperation { Expression: ILocalReferenceOperation declLocalRef } => declLocalRef.Local,
            _ => null,
        };

        private void End(Func<SpanFact, bool> affected, string reason)
        {
            foreach (ILocalSymbol span in _state.Spans.Keys.ToArray())
            {
                SpanFact fact = _state.Spans[span];
                if (fact.EndedBy is null && affected(fact))
                {
                    _state.Spans[span] = fact.WithEnd(reason);
                }
            }
        }
    }

    private sealed class LeaseOrigin
    {
        internal LeaseOrigin(ISymbol? owner, bool scoped)
        {
            Owner = owner;
            Scoped = scoped;
        }

        internal ISymbol? Owner { get; }

        internal bool Scoped { get; }
    }

    private sealed class SpanFact : IEquatable<SpanFact>
    {
        internal SpanFact(ISymbol? lease, ISymbol? owner, bool scoped, string? endedBy, bool isMemory)
        {
            Lease = lease;
            Owner = owner;
            Scoped = scoped;
            EndedBy = endedBy;
            IsMemory = isMemory;
        }

        // A Memory<T> or ReadOnlyMemory<T> from an owner's AsMemory(), reported as NAM1052.
        internal bool IsMemory { get; }

        internal ISymbol? Lease { get; }

        internal ISymbol? Owner { get; }

        internal bool Scoped { get; }

        internal string? EndedBy { get; }

        internal SpanFact WithEnd(string reason) => new(Lease, Owner, Scoped, reason, IsMemory);

        public bool Equals(SpanFact? other) =>
            other is not null
            && SymbolEqualityComparer.Default.Equals(Lease, other.Lease)
            && SymbolEqualityComparer.Default.Equals(Owner, other.Owner)
            && Scoped == other.Scoped
            && IsMemory == other.IsMemory
            && string.Equals(EndedBy, other.EndedBy, StringComparison.Ordinal);

        public override bool Equals(object? obj) => Equals(obj as SpanFact);

        public override int GetHashCode() =>
            (SymbolEqualityComparer.Default.GetHashCode(Lease) * 397)
            ^ SymbolEqualityComparer.Default.GetHashCode(Owner)
            ^ (Scoped ? 1 : 0);
    }

    private sealed class FlowState
    {
        internal Dictionary<ILocalSymbol, SpanFact> Spans { get; } = new(SymbolEqualityComparer.Default);

        internal Dictionary<CaptureId, ISymbol> Captures { get; } = [];

        internal FlowState Clone()
        {
            FlowState copy = new();
            foreach (KeyValuePair<CaptureId, ISymbol> capture in Captures)
            {
                copy.Captures[capture.Key] = capture.Value;
            }

            foreach (KeyValuePair<ILocalSymbol, SpanFact> pair in Spans)
            {
                copy.Spans[pair.Key] = pair.Value;
            }

            return copy;
        }

        // May-analysis: a span ended on any incoming path stays ended.
        internal FlowState Merge(FlowState other)
        {
            FlowState merged = Clone();
            foreach (KeyValuePair<CaptureId, ISymbol> capture in other.Captures)
            {
                merged.Captures[capture.Key] = capture.Value;
            }

            foreach (KeyValuePair<ILocalSymbol, SpanFact> pair in other.Spans)
            {
                if (!merged.Spans.TryGetValue(pair.Key, out SpanFact? existing) || (existing.EndedBy is null && pair.Value.EndedBy is not null))
                {
                    merged.Spans[pair.Key] = pair.Value;
                }
            }

            return merged;
        }

        internal bool SameAs(FlowState other) =>
            Spans.Count == other.Spans.Count
            && Spans.All(pair => other.Spans.TryGetValue(pair.Key, out SpanFact? fact) && Equals(fact, pair.Value));
    }

    private sealed class Symbols
    {
        private const string Namespace = "Supprocom.NativeAllocationManagement.";
        private readonly INamedTypeSymbol? _pooled;
        private readonly INamedTypeSymbol? _preparedPooled;
        private readonly INamedTypeSymbol? _arenaLease;
        private readonly INamedTypeSymbol? _local;
        private readonly INamedTypeSymbol? _arena;
        private readonly INamedTypeSymbol? _region;
        private readonly INamedTypeSymbol? _mappedView;
        private readonly INamedTypeSymbol? _mappedFile;
        private readonly INamedTypeSymbol? _transfer;
        private readonly INamedTypeSymbol? _shared;
        private readonly INamedTypeSymbol? _pool;
        private readonly INamedTypeSymbol? _nativeObjectViewAttr;
        private readonly INamedTypeSymbol? _nativeText;
        private readonly INamedTypeSymbol? _nativeList;
        private readonly INamedTypeSymbol? _utf8Table;
        private readonly INamedTypeSymbol? _nativeMap;
        private readonly INamedTypeSymbol? _nativeMapUtf8Ext;
        private readonly INamedTypeSymbol? _sharedRing;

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
            _mappedView = runtime.GetTypeByMetadataName(Namespace + "MappedView`1");
            _mappedFile = runtime.GetTypeByMetadataName(Namespace + "NativeMappedFile");
            _transfer = runtime.GetTypeByMetadataName(Namespace + "NativeTransfer`1");
            _shared = runtime.GetTypeByMetadataName(Namespace + "NativeShared`1");
            _pool = runtime.GetTypeByMetadataName(Namespace + "NativePool`1");
            _nativeObjectViewAttr = runtime.GetTypeByMetadataName(Namespace + "NativeObjectViewAttribute");
            _nativeText = runtime.GetTypeByMetadataName(Namespace + "NativeText");
            _nativeList = runtime.GetTypeByMetadataName(Namespace + "NativeList`1");
            _utf8Table = runtime.GetTypeByMetadataName(Namespace + "NativeUtf8Table");
            _nativeMap = runtime.GetTypeByMetadataName(Namespace + "NativeMap`2");
            _nativeMapUtf8Ext = runtime.GetTypeByMetadataName(Namespace + "NativeMapUtf8Extensions");
            _sharedRing = runtime.GetTypeByMetadataName(Namespace + "NativeSharedRing");
        }

        internal bool IsAvailable => _pooled is not null;

        internal bool IsPoolOwner(ITypeSymbol? type) => Is(type, _pool);

        internal bool IsAnyAllocator(ITypeSymbol? type) => Is(type, _pool) || Is(type, _arena) || Is(type, _region);

        internal bool IsNativeTextOrList(ITypeSymbol? type) => Is(type, _nativeText) || Is(type, _nativeList);

        internal bool IsNativeObjectView(ITypeSymbol? type)
        {
            if (_nativeObjectViewAttr is null || type is not INamedTypeSymbol named)
            {
                return false;
            }

            foreach (AttributeData attr in named.GetAttributes())
            {
                if (SymbolEqualityComparer.Default.Equals(attr.AttributeClass, _nativeObjectViewAttr))
                {
                    return true;
                }
            }

            return false;
        }

        internal static bool IsGeneratedNativeObjectExtension(IMethodSymbol method)
        {
            IMethodSymbol target = method.ReducedFrom ?? method;
            if (target.ContainingType is not INamedTypeSymbol containing)
            {
                return false;
            }

            foreach (AttributeData attr in containing.GetAttributes())
            {
                if (string.Equals(attr.AttributeClass?.ToDisplayString(), "System.CodeDom.Compiler.GeneratedCodeAttribute", StringComparison.Ordinal)
                    && attr.ConstructorArguments.Length >= 1
                    && string.Equals(attr.ConstructorArguments[0].Value as string, "Supprocom.NativeAllocationManagement.Generators", StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        internal bool IsNativeObjectViewGet(IInvocationOperation invocation, out IOperation? ownerOp, out IOperation? handleOp)
        {
            ownerOp = null;
            handleOp = null;
            if (!IsNativeObjectView(invocation.Type))
            {
                return false;
            }

            IMethodSymbol method = invocation.TargetMethod;
            if (method.Name is not ("Get" or "ResolveObject" or "ResolveObjectRef"))
            {
                return false;
            }

            if (invocation.Instance is not null)
            {
                ownerOp = invocation.Instance;
                handleOp = invocation.Arguments.Length >= 1 ? invocation.Arguments[0].Value : null;
                return true;
            }

            if (invocation.Arguments.Length >= 2)
            {
                ownerOp = invocation.Arguments[0].Value;
                handleOp = invocation.Arguments[1].Value;
                return true;
            }

            return false;
        }

        internal bool IsNativeTextOrListAsSpan(IOperation operation) =>
            operation is IInvocationOperation invocation
            && invocation.TargetMethod.Name is "AsSpan" or "AsReadOnlySpan"
            && IsNativeTextOrList(invocation.TargetMethod.ContainingType);

        internal bool IsNativeMap(ITypeSymbol? type) => Is(type, _nativeMap);

        internal bool IsNativeMapUtf8Ext(ITypeSymbol? type) => Is(type, _nativeMapUtf8Ext);

        internal bool IsSharedRing(ITypeSymbol? type) => Is(type, _sharedRing);

        internal bool IsSharedRingTryRead(IOperation operation) =>
            operation is IInvocationOperation invocation
            && string.Equals(invocation.TargetMethod.Name, "TryRead", StringComparison.Ordinal)
            && IsSharedRing(invocation.TargetMethod.ContainingType);

        internal bool IsNativeMapRefGet(IInvocationOperation invocation, out IOperation? mapOp)
        {
            mapOp = null;
            if (invocation.TargetMethod.RefKind == RefKind.None)
            {
                return false;
            }

            if (invocation.Instance is not null && IsNativeMap(invocation.TargetMethod.ContainingType))
            {
                mapOp = invocation.Instance;
                return true;
            }

            if (invocation.Instance is null
                && IsNativeMapUtf8Ext(invocation.TargetMethod.ContainingType)
                && invocation.Arguments.Length >= 1)
            {
                mapOp = invocation.Arguments[0].Value;
                return true;
            }

            return false;
        }

        internal bool IsNativeObjectTrackable(IOperation operation) =>
            (operation is IInvocationOperation inv
                && (IsNativeObjectView(inv.Type) || IsNativeTextOrListAsSpan(inv) || IsNativeMapRefGet(inv, out _) || IsSharedRingTryRead(inv)))
            || (operation is ISimpleAssignmentOperation { Target: ILocalReferenceOperation local }
                && IsNativeObjectView(local.Local.Type))
            || (operation is IPropertyReferenceOperation { Instance: { } inst } prop
                && IsSpan(prop.Type)
                && IsUtf8Table(inst.Type));

        internal bool IsLease(ITypeSymbol? type) =>
            Is(type, _pooled) || Is(type, _preparedPooled) || Is(type, _arenaLease) || Is(type, _local) || Is(type, _mappedView);

        // The owners whose AsMemory() hands out a Memory<T> bound to their lifetime.
        internal bool IsMemoryOwner(ITypeSymbol? type) =>
            Is(type, _transfer) || Is(type, _shared);

        internal bool IsSharedOwner(ITypeSymbol? type) => Is(type, _shared);

        internal static bool IsMemory(ITypeSymbol? type) =>
            type is INamedTypeSymbol named
            && named.OriginalDefinition.ToDisplayString() is "System.Memory<T>" or "System.ReadOnlyMemory<T>";

        internal bool IsOwnerAsMemory(IOperation operation) =>
            operation is IInvocationOperation invocation
            && string.Equals(invocation.TargetMethod.Name, "AsMemory", StringComparison.Ordinal)
            && IsMemoryOwner(invocation.TargetMethod.ContainingType);

        internal bool IsUtf8Table(ITypeSymbol? type) => Is(type, _utf8Table);

        internal bool IsBumpOwner(ITypeSymbol? type) => Is(type, _arena) || Is(type, _region) || Is(type, _mappedFile) || Is(type, _utf8Table);

        // Span may be visible through several reference assemblies; match its definition by name.
        internal static bool IsSpan(ITypeSymbol? type) =>
            type is INamedTypeSymbol named
            && named.OriginalDefinition.ToDisplayString() is "System.Span<T>" or "System.ReadOnlySpan<T>";

        internal bool IsLeaseAsSpan(IOperation operation) =>
            operation is IInvocationOperation invocation
            && invocation.TargetMethod.Name is "AsSpan" or "AsReadOnlySpan"
            && IsLease(invocation.TargetMethod.ContainingType);

        internal bool IsAcquisition(IMethodSymbol method) =>
            method.Name is "Rent" or "TryRent" or "Scratch" or "ScratchScoped" or "TryScratch" or "TryScratchScoped" or "Lease"
                or "View" or "RentUninitialized" or "RentShared" or "RentSharedUninitialized" or "LeaseUninitialized" or "ScratchUninitialized" or "ScratchScopedUninitialized"
            && IsLease(method.ReturnType is INamedTypeSymbol { SpecialType: SpecialType.System_Boolean }
                ? method.Parameters.LastOrDefault(parameter => parameter.RefKind == RefKind.Out && IsLease(parameter.Type))?.Type
                : method.ReturnType);

        private static bool Is(ITypeSymbol? candidate, INamedTypeSymbol? expected) =>
            expected is not null
            && candidate is INamedTypeSymbol named
            && SymbolEqualityComparer.Default.Equals(named.OriginalDefinition, expected);
    }
}
