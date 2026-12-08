using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Text;

namespace Supprocom.NativeAllocationManagement.Analyzers;

/// <summary>
/// Enforces the source-visible ownership and lifecycle rules for native pool and region values.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class NativeAllocationAnalyzer : DiagnosticAnalyzer
{
    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => NativeAllocationDiagnosticDescriptors.All;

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
            NativeSymbols symbols = new(startContext.Compilation);
            if (!symbols.IsAvailable)
            {
                return;
            }

            NativeRegionManagedAllocationAnalysis managedAllocationAnalysis = new(
                startContext.Compilation,
                symbols);
            managedAllocationAnalysis.Register(startContext);

            startContext.RegisterOperationBlockAction(blockContext =>
            {
                if (!symbols.HasTrackedParameters(
                        blockContext.OwningSymbol)
                    && !blockContext.OperationBlocks.Any(
                        symbols.ContainsNativeOwnership))
                {
                    return;
                }

                blockContext.CancellationToken.ThrowIfCancellationRequested();
                MethodFlowAnalyzer analyzer = new(blockContext, symbols);
                foreach (IOperation operationBlock in blockContext.OperationBlocks)
                {
                    analyzer.AnalyzeOperationBlock(operationBlock);
                }

                analyzer.Complete();
            });
            startContext.RegisterOperationAction(operationContext =>
            {
                if (operationContext.Operation is not IAnonymousFunctionOperation anonymous)
                {
                    return;
                }

                if (!symbols.HasTrackedParameters(anonymous.Symbol)
                    && !symbols.ContainsNativeOwnership(anonymous.Body))
                {
                    return;
                }

                MethodFlowAnalyzer analyzer = new(operationContext, symbols);
                analyzer.AnalyzeOperationBlock(anonymous.Body);
                analyzer.Complete();
            }, OperationKind.AnonymousFunction);
            startContext.RegisterOperationAction(operationContext =>
            {
                if (operationContext.Operation is ILocalFunctionOperation localFunction
                    && symbols.HasTrackedParameters(localFunction.Symbol))
                {
                    new MethodFlowAnalyzer(operationContext, symbols)
                        .ReportLocalFunctionParameters(localFunction.Symbol);
                }
            }, OperationKind.LocalFunction);
        });
    }

    [Flags]
    internal enum TypeRole
    {
        None = 0,
        PoolLike = 1 << 0,
        Region = 1 << 1,
        Arena = 1 << 2,
        PooledHandle = 1 << 3,
        LocalHandle = 1 << 4,
        ArenaHandle = 1 << 5,
        Transfer = 1 << 6,
        Builder = 1 << 7,
        Workspace = 1 << 8,
        LeaseView = 1 << 9,
        TrackedView = 1 << 10,
        Owner = PoolLike | Region | Arena,
        Handle = PooledHandle | LocalHandle | ArenaHandle,
        TrackedParameter = Owner | Transfer | Builder | Workspace,
        StableIdentity = Builder | Workspace | Transfer,
        Tracked = Owner | Handle | Transfer | Builder | Workspace | TrackedView,
    }

    internal sealed class NativeSymbols
    {
        private const string Namespace =
            "Supprocom.NativeAllocationManagement.";

        private readonly Dictionary<INamedTypeSymbol, TypeRole> _roles = new(SymbolEqualityComparer.Default);

        internal NativeSymbols(Compilation compilation)
        {
            Disposable = compilation.GetSpecialType(SpecialType.System_IDisposable);
            Pool = compilation.GetTypeByMetadataName(Namespace + "NativePool`1");
            IAssemblySymbol? runtimeAssembly = Pool?.ContainingAssembly;
            if (runtimeAssembly is null)
            {
                return;
            }

            INamedTypeSymbol? T(string name, TypeRole role = TypeRole.None)
            {
                INamedTypeSymbol? symbol = runtimeAssembly.GetTypeByMetadataName(Namespace + name);
                if (symbol is not null && role != TypeRole.None)
                {
                    _roles[symbol] = role;
                }

                return symbol;
            }

            _roles[Pool!] = TypeRole.PoolLike;
            Region = T("NativeRegion", TypeRole.Region);
            ConcurrentPool = T("NativeConcurrentPool`1", TypeRole.PoolLike);
            Arena = T("NativeArena", TypeRole.Arena);
            ConcurrentArena = T("NativeConcurrentArena", TypeRole.Arena);
            Pooled = T("Pooled`1", TypeRole.PooledHandle);
            PreparedPool = T("NativePreparedPool`1", TypeRole.PoolLike);
            PreparedPooled = T("PreparedPooled`1", TypeRole.PooledHandle);
            ConcurrentPooled = T("ConcurrentPooled`1", TypeRole.PooledHandle);
            MappedFile = T("NativeMappedFile", TypeRole.PoolLike);
            MappedView = T("MappedView`1", TypeRole.PooledHandle);
            Utf8Table = T("NativeUtf8Table", TypeRole.PoolLike);
            NativeMap = T("NativeMap`2", TypeRole.PoolLike);
            NativeMapUtf8Ext = T("NativeMapUtf8Extensions");
            SharedRing = T("NativeSharedRing", TypeRole.PoolLike);
            Local = T("Local`1", TypeRole.LocalHandle);
            ArenaLease = T("ArenaLease`1", TypeRole.ArenaHandle);
            ConcurrentArenaLease = T("ConcurrentArenaLease`1", TypeRole.ArenaHandle);
            Transfer = T("NativeTransfer`1", TypeRole.Transfer);
            Reservation = T("NativeMemoryReservation`1", TypeRole.Transfer);
            MemoryBudget = T("NativeMemoryBudget");
            Layout = T("NativeLayout");
            LayoutOwner = T("NativeLayoutOwner", TypeRole.Transfer);
            LayoutReservation = T("NativeLayoutReservation", TypeRole.Transfer);
            LayoutView = T("NativeLayoutView", TypeRole.LeaseView | TypeRole.TrackedView);
            LayoutWriter = T("NativeLayoutWriter", TypeRole.LeaseView | TypeRole.TrackedView);
            Shared = T("NativeShared`1", TypeRole.Transfer);
            Weak = T("NativeWeak`1", TypeRole.Transfer);
            ReadOnlyLeaseView = T("NativeReadOnlyLeaseView`1", TypeRole.LeaseView | TypeRole.TrackedView);
            Builder = T("NativeBuilder`1", TypeRole.Builder);
            BuilderPairBorrowAction = T("NativeBuilderPairBorrowAction`1");
            Workspace = T("NativeWorkspace`1", TypeRole.Workspace);
            LeaseView = T("NativeLeaseView`1", TypeRole.LeaseView);
            PoolPreparation = T("NativePoolPreparation");
            LeaseOperations = T("NativeLeaseOperations");
            ReceiverBorrow = T("NativeReceiverBorrowAttribute");
            TransferFactory = T("NativeTransferFactoryAttribute");
            ConcurrentQueue = compilation.GetTypeByMetadataName("System.Collections.Concurrent.ConcurrentQueue`1");
            ConcurrentStack = compilation.GetTypeByMetadataName("System.Collections.Concurrent.ConcurrentStack`1");
            ConcurrentBag = compilation.GetTypeByMetadataName("System.Collections.Concurrent.ConcurrentBag`1");
        }

        internal INamedTypeSymbol Disposable { get; }
        internal INamedTypeSymbol? Pool { get; }
        internal INamedTypeSymbol? Region { get; }
        internal INamedTypeSymbol? ConcurrentPool { get; }
        internal INamedTypeSymbol? Arena { get; }
        internal INamedTypeSymbol? ConcurrentArena { get; }
        internal INamedTypeSymbol? Pooled { get; }
        internal INamedTypeSymbol? PreparedPool { get; }
        internal INamedTypeSymbol? PreparedPooled { get; }
        internal INamedTypeSymbol? ConcurrentPooled { get; }
        // A mapped file follows the pool rules and its views follow the lease rules.
        internal INamedTypeSymbol? MappedFile { get; }
        internal INamedTypeSymbol? MappedView { get; }
        internal INamedTypeSymbol? Utf8Table { get; }
        internal INamedTypeSymbol? NativeMap { get; }
        internal INamedTypeSymbol? NativeMapUtf8Ext { get; }
        internal INamedTypeSymbol? SharedRing { get; }
        internal INamedTypeSymbol? Local { get; }
        internal INamedTypeSymbol? ArenaLease { get; }
        internal INamedTypeSymbol? ConcurrentArenaLease { get; }
        internal INamedTypeSymbol? Transfer { get; }
        internal INamedTypeSymbol? Reservation { get; }
        internal INamedTypeSymbol? MemoryBudget { get; }
        internal INamedTypeSymbol? Shared { get; }
        internal INamedTypeSymbol? Weak { get; }
        internal INamedTypeSymbol? ReadOnlyLeaseView { get; }
        internal INamedTypeSymbol? Layout { get; }
        internal INamedTypeSymbol? LayoutOwner { get; }
        internal INamedTypeSymbol? LayoutReservation { get; }
        internal INamedTypeSymbol? LayoutView { get; }
        internal INamedTypeSymbol? LayoutWriter { get; }
        internal INamedTypeSymbol? Builder { get; }
        internal INamedTypeSymbol? BuilderPairBorrowAction { get; }
        internal INamedTypeSymbol? Workspace { get; }
        internal INamedTypeSymbol? LeaseView { get; }
        internal INamedTypeSymbol? PoolPreparation { get; }
        internal INamedTypeSymbol? LeaseOperations { get; }
        internal INamedTypeSymbol? ReceiverBorrow { get; }
        internal INamedTypeSymbol? TransferFactory { get; }
        internal INamedTypeSymbol? ConcurrentQueue { get; }
        internal INamedTypeSymbol? ConcurrentStack { get; }
        internal INamedTypeSymbol? ConcurrentBag { get; }

        internal ConcurrentDictionary<ISymbol, bool> ProvenWorkspaceFields { get; } =
            new(SymbolEqualityComparer.Default);
        internal ConcurrentDictionary<ISymbol, bool> ProvenPoolRetirementFields { get; } =
            new(SymbolEqualityComparer.Default);
        internal ConcurrentDictionary<string, string?> LifecycleSummaries { get; } =
            new(StringComparer.Ordinal);
        internal ConcurrentDictionary<string, bool> NonRetainingOwnerParameters { get; } =
            new(StringComparer.Ordinal);

        internal bool IsAvailable => Pool is not null;

        internal bool ContainsNativeOwnership(IOperation operation) =>
            operation.DescendantsAndSelf().Any(candidate =>
                HasRole(candidate.Type, TypeRole.Tracked)
                || (candidate is IPatternOperation pattern
                    && (HasRole(pattern.NarrowedType, TypeRole.Tracked)
                        || HasRole(pattern.InputType, TypeRole.Tracked))));

        internal bool HasTrackedParameters(ISymbol? symbol) =>
            symbol is IMethodSymbol method
            && method.Parameters.Any(parameter => HasRole(parameter.Type, TypeRole.TrackedParameter));

        internal bool IsStableOwnershipIdentity(IPropertySymbol property) =>
            string.Equals(property.Name, "Id", StringComparison.Ordinal)
            && !property.IsStatic
            && !property.IsIndexer
            && property.GetMethod is not null
            && property.SetMethod is null
            && property.Type.SpecialType == SpecialType.System_Int64
            && HasRole(property.ContainingType, TypeRole.StableIdentity);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool HasRole(ITypeSymbol? candidate, TypeRole mask)
        {
            if (candidate is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
            {
                candidate = nullable.TypeArguments[0];
            }

            return candidate is INamedTypeSymbol named
                && _roles.TryGetValue(named.OriginalDefinition, out TypeRole role)
                && (role & mask) != TypeRole.None;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool Is(
            ITypeSymbol? candidate,
            INamedTypeSymbol? expected)
        {
            if (candidate is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
            {
                candidate = nullable.TypeArguments[0];
            }
            return candidate is INamedTypeSymbol named
                && SymbolEqualityComparer.Default.Equals(
                    named.OriginalDefinition,
                    expected);
        }
    }

    private interface IFlowAnalysisContext
    {
        Compilation Compilation { get; }

        CancellationToken CancellationToken { get; }

        ISymbol? OwningSymbol { get; }

        void ReportDiagnostic(Diagnostic diagnostic);
    }

    private sealed class OperationBlockContextAdapter : IFlowAnalysisContext
    {
        private readonly OperationBlockAnalysisContext _context;

        internal OperationBlockContextAdapter(OperationBlockAnalysisContext context)
        {
            _context = context;
        }

        public Compilation Compilation => _context.Compilation;

        public CancellationToken CancellationToken => _context.CancellationToken;

        public ISymbol? OwningSymbol => _context.OwningSymbol;

        public void ReportDiagnostic(Diagnostic diagnostic) => _context.ReportDiagnostic(diagnostic);
    }

    private sealed class OperationContextAdapter : IFlowAnalysisContext
    {
        private readonly OperationAnalysisContext _context;

        internal OperationContextAdapter(OperationAnalysisContext context)
        {
            _context = context;
        }

        public Compilation Compilation => _context.Compilation;

        public CancellationToken CancellationToken => _context.CancellationToken;

        public ISymbol? OwningSymbol => _context.ContainingSymbol;

        public void ReportDiagnostic(Diagnostic diagnostic) => _context.ReportDiagnostic(diagnostic);
    }

    private sealed class MethodFlowAnalyzer : OperationWalker
    {
        private readonly IFlowAnalysisContext _context;
        private readonly NativeSymbols _symbols;
        private Dictionary<ISymbol, OwnerState> _owners = new(SymbolEqualityComparer.Default);
        private Dictionary<ISymbol, HandleState> _handles = new(SymbolEqualityComparer.Default);
        private Dictionary<ISymbol, TransferState> _transfers = new(SymbolEqualityComparer.Default);
        private readonly Dictionary<ISymbol, bool> _boundedTransferChannelProvenance =
            new(SymbolEqualityComparer.Default);
        private readonly HashSet<string> _lifecycleSummaryVisiting = new(StringComparer.Ordinal);
        private readonly HashSet<string> _nonRetainingOwnerParameterVisiting =
            new(StringComparer.Ordinal);
        private List<RegionScope> _regions = [];
        private HashSet<OwnerState> _borrowedOwners = [];
        private readonly List<(ISymbol? OwnerSymbol, string HandleName)> _borrowScopes = [];
        private readonly Dictionary<ISymbol, ControlFlowRegion> _localLifetimeRegions = new(SymbolEqualityComparer.Default);
        private readonly HashSet<ISymbol> _usingResourceSymbols = new(SymbolEqualityComparer.Default);
        // Flow captures that hold the hidden copy of a "using (lease)" resource, so the Dispose in the lowered finally
        // reaches the lease the name still refers to.
        private readonly Dictionary<CaptureId, ISymbol> _usingCaptures = [];
        private readonly Dictionary<CaptureId, IOperation> _flowCaptureOperations = [];
        private readonly HashSet<ISymbol> _visitedPatternLocals = new(SymbolEqualityComparer.Default);
        private readonly List<FlowSnapshot> _exitSnapshots = [];
        private readonly HashSet<string> _reported = new(StringComparer.Ordinal);
        private readonly HashSet<ISymbol> _reportedScopedCompletions = new(SymbolEqualityComparer.Default);
        private readonly HashSet<ISymbol> _reportedRegionParameters = new(SymbolEqualityComparer.Default);
        private readonly HashSet<IInvocationOperation> _preprocessedTransferInvocations = [];
        private Dictionary<TextSpan, IArgumentOperation>?
            _sourceTransferDestinationArguments;
        private readonly Dictionary<ControlFlowRegion, List<FinallyAnalysisCacheEntry>>
            _finallyAnalysisCache = new();
        private readonly HashSet<int> _ownershipRelevantBlocks = [];
        private int _closureDepth;
        private int _finallyProtectionDepth;
        private int _finallyDepth;
        private bool _cfgMode;
        private bool _suppressDiagnostics;
        private IOperation? _analysisRootOperation;
        private bool _isStandaloneClosureAnalysis;

        internal MethodFlowAnalyzer(
            OperationBlockAnalysisContext context,
            NativeSymbols symbols)
        {
            _context = new OperationBlockContextAdapter(context);
            _symbols = symbols;
        }

        internal MethodFlowAnalyzer(
            OperationAnalysisContext context,
            NativeSymbols symbols)
        {
            _context = new OperationContextAdapter(context);
            _symbols = symbols;
        }

        internal void AnalyzeOperationBlock(IOperation operationBlock)
        {
            _context.CancellationToken.ThrowIfCancellationRequested();
            _analysisRootOperation = operationBlock;
            IAnonymousFunctionOperation? closure =
                operationBlock.Parent as IAnonymousFunctionOperation;
            _isStandaloneClosureAnalysis = closure is not null;
            IMethodSymbol? method = closure?.Symbol
                ?? _context.OwningSymbol as IMethodSymbol;
            RegisterParameters(method, localFunctionOnly: false);
            RegisterWorkspaceOwnerFields(method);

            if (operationBlock is IMethodBodyOperation methodBody)
            {
                AnalyzeControlFlowGraph(ControlFlowGraph.Create(methodBody, _context.CancellationToken));
                ReportLoweredPatternDesignations(operationBlock.Syntax);
                return;
            }

            if (operationBlock.Parent is IMethodBodyOperation parentMethodBody)
            {
                AnalyzeControlFlowGraph(ControlFlowGraph.Create(parentMethodBody, _context.CancellationToken));
                ReportLoweredPatternDesignations(operationBlock.Syntax);
                return;
            }

            if (operationBlock is IBlockOperation block && block.Parent is null)
            {
                AnalyzeControlFlowGraph(ControlFlowGraph.Create(block, _context.CancellationToken));
                ReportLoweredPatternDesignations(operationBlock.Syntax);
                return;
            }

            _cfgMode = false;
            Visit(operationBlock);
            ReportLoweredPatternDesignations(operationBlock.Syntax);
            _exitSnapshots.Add(CaptureSnapshot());
        }

        private SyntaxNode ParameterSyntax(IParameterSymbol parameter, IMethodSymbol method, bool regionMessage = false) =>
            parameter.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(_context.CancellationToken)
            ?? (regionMessage
                ? method.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(_context.CancellationToken)
                    ?? throw new InvalidOperationException("The NativeRegion parameter has no source declaration.")
                : method.DeclaringSyntaxReferences.First().GetSyntax(_context.CancellationToken));

        private void RegisterParameters(IMethodSymbol? method, bool localFunctionOnly)
        {
            if (method is null)
            {
                return;
            }

            foreach (IParameterSymbol parameter in method.Parameters)
            {
                if (!localFunctionOnly && IsNativeRegion(parameter.Type) && _reportedRegionParameters.Add(parameter))
                {
                    Report(
                        NativeAllocationDiagnosticDescriptors.RegionMustBeUsing,
                        ParameterSyntax(parameter, method, regionMessage: true),
                        parameter.Name);
                }

                if (!localFunctionOnly && IsOwnerType(parameter.Type) && !_owners.ContainsKey(parameter))
                {
                    _owners.Add(
                        parameter,
                        new OwnerState(
                            parameter,
                            parameter.Type,
                            IsNativeRegion(parameter.Type),
                            IsNativeArena(parameter.Type),
                            isUsing: false,
                            isField: false,
                            requiresDeterministicReturn: false,
                            ParameterSyntax(parameter, method))
                        {
                            IsExternalReceiver = true,
                            CanAssumeActiveWhenAbsent = true,
                            ScopedOwnerEligible = false
                        });
                }

                if (IsNativeTransfer(parameter.Type) && !_transfers.ContainsKey(parameter))
                {
                    SyntaxNode syntax = ParameterSyntax(parameter, method);
                    if (parameter.RefKind != RefKind.None)
                    {
                        Report(
                            NativeAllocationDiagnosticDescriptors.UnsupportedTransferParameter,
                            syntax,
                            parameter.Name,
                            ParameterModifier(parameter.RefKind));
                        _transfers.Add(
                            parameter,
                            parameter.RefKind == RefKind.Out
                                ? TransferState.Create(parameter, syntax, TransferStatus.Unowned, mustEnd: false, isUsing: false)
                                : TransferState.CreateExternal(parameter, syntax));
                    }
                    else
                    {
                        _transfers.Add(parameter, TransferState.CreateExternal(parameter, syntax, mustEnd: true));
                    }
                }
                else if (IsNativeBuilder(parameter.Type) && !_transfers.ContainsKey(parameter))
                {
                    SyntaxNode syntax = ParameterSyntax(parameter, method);
                    Report(NativeAllocationDiagnosticDescriptors.UnsupportedBuilderParameter, syntax, parameter.Name);
                    _transfers.Add(parameter, TransferState.CreateExternal(parameter, syntax, OwnershipKind.Builder));
                }
                else if (IsNativeWorkspace(parameter.Type) && !_transfers.ContainsKey(parameter))
                {
                    SyntaxNode syntax = ParameterSyntax(parameter, method);
                    if (parameter.RefKind != RefKind.In || parameter.ScopedKind == ScopedKind.None)
                    {
                        Report(
                            NativeAllocationDiagnosticDescriptors.UnsupportedWorkspaceParameter,
                            syntax,
                            parameter.Name,
                            WorkspaceParameterMode(parameter.RefKind));
                    }

                    _transfers.Add(parameter, TransferState.CreateExternal(parameter, syntax, OwnershipKind.WorkspaceBorrow));
                }
            }
        }

        private void RegisterWorkspaceOwnerFields(
            IMethodSymbol? method)
        {
            if (method is null || method.IsStatic)
            {
                return;
            }

            foreach (IFieldSymbol field in method.ContainingType
                .GetMembers()
                .OfType<IFieldSymbol>()
                .Where(IsProvenWorkspaceOwnerField))
            {
                if (_transfers.ContainsKey(field))
                {
                    continue;
                }

                SyntaxNode syntax = field.DeclaringSyntaxReferences[0]
                    .GetSyntax(_context.CancellationToken);
                _transfers.Add(
                    field,
                    TransferState.Create(
                        field,
                        syntax,
                        TransferStatus.Active,
                        mustEnd: false,
                        isUsing: false,
                        OwnershipKind.Workspace));
            }
        }

        internal void Complete()
        {
            _context.CancellationToken.ThrowIfCancellationRequested();
            List<FlowSnapshot> exits = _exitSnapshots.Count == 0
                ? [CaptureSnapshot()]
                : _exitSnapshots;

            foreach (FlowSnapshot exit in exits)
            {
                foreach (TransferState transfer in exit.Transfers.Values)
                {
                    if (!transfer.MustEnd
                        || transfer.IsUsing
                        || transfer.Status is TransferStatus.Moved or TransferStatus.Disposed or TransferStatus.Unowned)
                    {
                        continue;
                    }

                    ReportOwnershipLifetime(
                        transfer,
                        transfer.Syntax);
                }

                foreach (HandleState handle in exit.Handles.Values)
                {
                    if (IsHandleEnded(handle)
                        || handle.IsUsing
                        || handle.IsBorrowed
                        || handle.Owner.IsRegion
                        || handle.Owner.IsArena && handle.Owner.IsUsing)
                    {
                        continue;
                    }

                    if (handle.IsScoped)
                    {
                        ReportMissingScopedCompletion(handle.Owner, handle.Syntax);
                        continue;
                    }

                    Report(
                        NativeAllocationDiagnosticDescriptors.LifetimeEscape,
                        handle.Syntax,
                        handle.DisplayName);
                }

                foreach (OwnerState owner in exit.Owners.Values)
                {
                    if ((owner.ScopedPending || owner.ScopedPendingAmbiguous)
                        && !exit.Handles.Values.Any(handle => ReferenceEquals(handle.Owner, owner) && handle.IsScoped && !IsHandleEnded(handle)))
                    {
                        ReportMissingScopedCompletion(owner, owner.Syntax);
                    }

                    if (owner.IsExternalReceiver
                        || owner.IsField
                        || owner.IsUsing
                        || owner.IsRegion
                        || IsOwnerEnded(owner))
                    {
                        continue;
                    }

                    if (owner.RequiresDeterministicReturn
                        || owner.IsArena
                        || owner.Retired)
                    {
                        Report(
                            NativeAllocationDiagnosticDescriptors.LifetimeEscape,
                            owner.Syntax,
                            owner.DisplayName);
                    }
                }
            }
        }

        private void AnalyzeControlFlowGraph(ControlFlowGraph graph)
        {
            _context.CancellationToken.ThrowIfCancellationRequested();
            _finallyAnalysisCache.Clear();
            _usingCaptures.Clear();
            BuildOwnershipRelevantBlocks(graph);
            BuildLocalLifetimeRegions(graph);
            BasicBlock entry = graph.Blocks[0];
            FlowSnapshot initial = CaptureSnapshot();
            Dictionary<BasicBlock, FlowSnapshot> entryStates = new();
            Dictionary<BasicBlock, FlowSnapshot> exitStates = new();
            Queue<BasicBlock> work = new([entry]);

            _cfgMode = true;
            _suppressDiagnostics = true;
            while (work.Count != 0)
            {
                _context.CancellationToken.ThrowIfCancellationRequested();
                BasicBlock block = work.Dequeue();
                FlowSnapshot incoming;
                if (block == entry)
                {
                    incoming = CloneSnapshot(initial);
                }
                else
                {
                    FlowSnapshot[] predecessorStates = GraphPredecessors(graph, block)
                        .Where(branch => branch.Source is not null
                            && !IsFinallyBlock(graph, branch.Source)
                            && exitStates.ContainsKey(branch.Source))
                        .Select(branch => ApplyBranchTransfer(
                            graph,
                            branch,
                            exitStates[branch.Source!],
                            emitDiagnostics: false))
                        .ToArray();
                    if (predecessorStates.Length == 0)
                    {
                        continue;
                    }

                    incoming = MergeSnapshotsForResult(predecessorStates);
                }

                if (entryStates.TryGetValue(block, out FlowSnapshot? oldEntry)
                    && SnapshotEquivalent(oldEntry, incoming))
                {
                    continue;
                }

                entryStates[block] = incoming;
                FlowSnapshot outgoing;
                if (_ownershipRelevantBlocks.Contains(block.Ordinal))
                {
                    RestoreSnapshot(incoming);
                    VisitBlock(block);
                    outgoing = CaptureSnapshot();
                }
                else
                {
                    outgoing = incoming;
                }
                bool changed = !exitStates.TryGetValue(block, out FlowSnapshot? oldExit)
                    || !SnapshotEquivalent(oldExit, outgoing);
                exitStates[block] = outgoing;
                if (changed)
                {
                    foreach (BasicBlock successor in GraphSuccessors(graph, block))
                    {
                        work.Enqueue(successor);
                    }
                }
            }

            _suppressDiagnostics = false;
            ReportFinalLexicalScopeExits(graph, exitStates);
            _exitSnapshots.AddRange(exitStates
                .Where(pair => pair.Key.Kind == BasicBlockKind.Exit)
                .Select(pair => pair.Value));

            foreach (BasicBlock block in graph.Blocks)
            {
                _context.CancellationToken.ThrowIfCancellationRequested();
                if (!entryStates.TryGetValue(block, out FlowSnapshot? incoming))
                {
                    continue;
                }

                if (!_ownershipRelevantBlocks.Contains(block.Ordinal))
                {
                    continue;
                }

                RestoreSnapshot(incoming);
                VisitBlock(block);
            }

            _cfgMode = false;
        }

        private void BuildLocalLifetimeRegions(ControlFlowGraph graph)
        {
            _localLifetimeRegions.Clear();
            foreach (ControlFlowRegion region in FlattenRegions(graph.Root))
            {
                if (region.Kind != ControlFlowRegionKind.LocalLifetime)
                {
                    continue;
                }

                foreach (ILocalSymbol local in region.Locals)
                {
                    if (IsOwnerType(local.Type)
                        || IsHandleType(local.Type)
                        || IsNativeTransfer(local.Type)
                        || IsNativeBuilder(local.Type)
                        || IsNativeWorkspace(local.Type))
                    {
                        _localLifetimeRegions[local] = region;
                    }
                }
            }
        }

        private void ReportFinalLexicalScopeExits(
            ControlFlowGraph graph,
            IReadOnlyDictionary<BasicBlock, FlowSnapshot> exitStates)
        {
            foreach (KeyValuePair<BasicBlock, FlowSnapshot> pair in exitStates)
            {
                if (IsFinallyBlock(graph, pair.Key))
                {
                    continue;
                }

                foreach (ControlFlowBranch branch in GraphBranches(graph, pair.Key))
                {
                    _ = ApplyBranchTransfer(graph, branch, pair.Value, emitDiagnostics: true);
                }
            }
        }

        private FlowSnapshot ApplyLexicalScopeExit(
            BasicBlock source,
            BasicBlock? destination,
            FlowSnapshot result,
            bool emitDiagnostics,
            bool enteringFinally)
        {
            HashSet<ISymbol> exitingSymbols = new(
                _localLifetimeRegions
                    .Where(pair => ContainsBlock(pair.Value, source.Ordinal)
                        && (destination is null || !ContainsBlock(pair.Value, destination.Ordinal)))
                    .Select(pair => pair.Key),
                SymbolEqualityComparer.Default);
            if (exitingSymbols.Count == 0)
            {
                return result;
            }

            foreach (HandleState handle in result.Handles.Values)
            {
                if (handle.Symbol is null || !exitingSymbols.Contains(handle.Symbol))
                {
                    continue;
                }

                if (enteringFinally && handle.IsScoped && handle.Owner.Symbol is not null
                    && !exitingSymbols.Contains(handle.Owner.Symbol))
                {
                    continue;
                }

                if (!IsHandleEndedAtScopeExit(handle, source, destination) && emitDiagnostics)
                {
                    if (handle.IsScoped
                        && handle.Owner.Symbol is not null
                        && !exitingSymbols.Contains(handle.Owner.Symbol))
                    {
                        if (result.Owners.TryGetValue(handle.Owner.Symbol, out OwnerState? owner))
                        {
                            owner.ScopedPending = true;
                        }
                    }
                    else if (handle.IsScoped)
                    {
                        ReportMissingScopedCompletion(handle.Owner, handle.Syntax);
                    }
                    else
                    {
                        Report(
                            NativeAllocationDiagnosticDescriptors.LifetimeEscape,
                            handle.Syntax,
                            handle.DisplayName);
                    }
                }
            }

            foreach (OwnerState owner in result.Owners.Values)
            {
                if (owner.Symbol is null || !exitingSymbols.Contains(owner.Symbol))
                {
                    continue;
                }

                if ((owner.RequiresDeterministicReturn || owner.Retired)
                    && !owner.IsUsing
                    && !owner.IsRegion
                    && !IsOwnerEnded(owner)
                    && emitDiagnostics)
                {
                    Report(
                        NativeAllocationDiagnosticDescriptors.LifetimeEscape,
                        owner.Syntax,
                        owner.DisplayName);
                }

                if (owner.ScopedPending && emitDiagnostics)
                {
                    ReportMissingScopedCompletion(owner, owner.Syntax);
                }
            }

            foreach (TransferState transfer in result.Transfers.Values)
            {
                if (transfer.Symbol is not null
                    && exitingSymbols.Contains(transfer.Symbol)
                    && transfer.MustEnd
                    && !transfer.IsUsing
                    && transfer.Status is TransferStatus.Active or TransferStatus.Ambiguous
                    && emitDiagnostics)
                {
                    ReportOwnershipLifetime(transfer, transfer.Syntax);
                }
            }

            foreach (ISymbol symbol in exitingSymbols)
            {
                if (enteringFinally
                    && result.Handles.TryGetValue(symbol, out HandleState? handle)
                    && handle.IsScoped
                    && handle.Owner.Symbol is not null
                    && !exitingSymbols.Contains(handle.Owner.Symbol))
                {
                    continue;
                }

                result.Handles.Remove(symbol);
                result.Owners.Remove(symbol);
                result.Transfers.Remove(symbol);
            }

            return result;
        }

        private bool IsHandleEndedAtScopeExit(HandleState handle, BasicBlock source, BasicBlock? destination)
        {
            if (handle.IsScoped)
            {
                return IsHandleEnded(handle);
            }

            if (handle.IsUsing || IsHandleEnded(handle))
            {
                return true;
            }

            return handle.Owner.IsArena
                || handle.Owner.IsRegion
                    && handle.Owner.Symbol is not null
                    && IsLifetimeLeaving(handle.Owner.Symbol, source, destination);
        }

        private static bool IsHandleEnded(HandleState handle)
        {
            return handle.Returned
                && !handle.Ambiguous
                && handle.GenerationRelation != GenerationRelationKind.Unknown;
        }

        private static bool IsOwnerEnded(OwnerState owner)
        {
            return (owner.Returned || owner.Disposed)
                && !owner.Ambiguous
                && owner.GenerationRelation != GenerationRelationKind.Unknown;
        }

        private bool IsLifetimeLeaving(ISymbol symbol, BasicBlock source, BasicBlock? destination)
        {
            return _localLifetimeRegions.TryGetValue(symbol, out ControlFlowRegion? region)
                && ContainsBlock(region, source.Ordinal)
                && (destination is null || !ContainsBlock(region, destination.Ordinal));
        }

        private void VisitBlock(BasicBlock block)
        {
            if (!_ownershipRelevantBlocks.Contains(block.Ordinal))
            {
                return;
            }

            foreach (IOperation operation in block.Operations)
            {
                Visit(operation);
            }

            if (block.BranchValue is not null)
            {
                Visit(block.BranchValue);
                ReportOwnerBranchReturn(
                    block,
                    block.BranchValue);
                ReportWorkspaceBranchReturn(
                    block,
                    block.BranchValue);
            }
        }

        private void ReportOwnerBranchReturn(
            BasicBlock block,
            IOperation value)
        {
            if (block.FallThroughSuccessor?.Semantics
                    != ControlFlowBranchSemantics.Return
                || !IsOwnerType(value.Type)
                || Unwrap(value) is IObjectCreationOperation
                || IsMappedFileFactory(value))
            {
                return;
            }

            if (GetOwner(value) is OwnerState owner)
            {
                ReportOwnerTransfer(
                    owner,
                    new Target(null, value.Syntax));
            }
        }

        private void ReportWorkspaceBranchReturn(
            BasicBlock block,
            IOperation value)
        {
            if (block.FallThroughSuccessor?.Semantics
                    != ControlFlowBranchSemantics.Return
                || !IsNativeWorkspace(value.Type)
                || IsWorkspaceFactoryOperation(value))
            {
                return;
            }

            if (GetWorkspace(value) is TransferState workspace)
            {
                ReportTransferCopy(
                    workspace,
                    value.Syntax,
                    "the return value");
            }
            else
            {
                ReportUnknownOwnershipCopy(
                    OwnershipKind.Workspace,
                    value.Syntax,
                    "the return value");
            }
        }

        private void BuildOwnershipRelevantBlocks(ControlFlowGraph graph)
        {
            _ownershipRelevantBlocks.Clear();
            foreach (BasicBlock block in graph.Blocks)
            {
                bool relevant = block.Operations.Any(OperationRequiresOwnershipVisit)
                    || block.BranchValue is not null
                        && OperationRequiresOwnershipVisit(block.BranchValue);
                if (relevant)
                {
                    _ownershipRelevantBlocks.Add(block.Ordinal);
                }
            }
        }

        private bool OperationRequiresOwnershipVisit(IOperation operation)
        {
            return operation.DescendantsAndSelf().Any(candidate =>
                IsOwnerType(candidate.Type)
                || IsHandleType(candidate.Type)
                || IsNativeTransfer(candidate.Type)
                || IsNativeBuilder(candidate.Type)
                || IsNativeWorkspace(candidate.Type)
                || candidate is IAwaitOperation
                || candidate is IReturnOperation
                || candidate is IThrowOperation);
        }

        private FlowSnapshot ApplyBranchTransfer(
            ControlFlowGraph graph,
            ControlFlowBranch branch,
            FlowSnapshot state,
            bool emitDiagnostics)
        {
            FlowSnapshot result = CloneSnapshot(state);
            if (IsExhaustiveSwitchThrow(graph, branch))
            {
                // Roslyn keeps the implicit SwitchExpressionException branch after a `_` arm; it cannot run.
                return result;
            }

            RefineNullableOwnership(branch, result);
            RefinePreparedAcquisition(branch, result);
            result = ApplyFinallyRegions(graph, branch, result, emitDiagnostics, out bool hasFinallyRegions);
            return branch.Source is null
                ? result
                : ApplyLexicalScopeExit(
                    branch.Source,
                    branch.Destination,
                    result,
                    emitDiagnostics,
                    enteringFinally: hasFinallyRegions);
        }

        private static bool IsExhaustiveSwitchThrow(ControlFlowGraph graph, ControlFlowBranch branch) =>
            branch.Semantics == ControlFlowBranchSemantics.Throw
            && branch.Source?.BranchValue is { IsImplicit: true, Type.Name: "SwitchExpressionException" } thrown
            && graph.OriginalOperation.DescendantsAndSelf()
                .OfType<ISwitchExpressionOperation>()
                .Where(switchExpression => switchExpression.Syntax.Span.Contains(thrown.Syntax.Span))
                .OrderBy(static switchExpression => switchExpression.Syntax.Span.Length)
                .FirstOrDefault()?.IsExhaustive == true;

        private static ControlFlowRegion[] GetFinallyRegionsForBranch(
            ControlFlowGraph graph,
            ControlFlowBranch branch)
        {
            if (!branch.FinallyRegions.IsDefaultOrEmpty)
            {
                return branch.FinallyRegions.ToArray();
            }

            if (branch.Destination is null
                && branch.Source is not null
                && (branch.Semantics == ControlFlowBranchSemantics.Throw
                    || (branch.Semantics == ControlFlowBranchSemantics.StructuredExceptionHandling
                        && !IsFinallyBlock(graph, branch.Source))))
            {
                return FlattenRegions(graph.Root)
                .Where(region => region.Kind == ControlFlowRegionKind.TryAndFinally)
                .Where(region => region.NestedRegions.Any(nested =>
                    nested.Kind == ControlFlowRegionKind.Try
                    && ContainsBlock(nested, branch.Source.Ordinal)))
                .OrderBy(region => region.LastBlockOrdinal - region.FirstBlockOrdinal)
                .SelectMany(region => region.NestedRegions
                    .Where(nested => nested.Kind == ControlFlowRegionKind.Finally))
                .ToArray();
            }

            return [];
        }

        private static bool TryGetBranchCondition(
            ControlFlowBranch branch,
            out IOperation? condition,
            out bool whenTrue)
        {
            if (branch.Source is not BasicBlock source
                || source.ConditionKind == ControlFlowConditionKind.None)
            {
                condition = null;
                whenTrue = false;
                return false;
            }

            condition = Unwrap(source.BranchValue);
            bool negated = false;
            while (condition is IUnaryOperation { OperatorKind: UnaryOperatorKind.Not } unary)
            {
                negated = !negated;
                condition = Unwrap(unary.Operand);
            }

            bool conditionTrue = source.ConditionKind == ControlFlowConditionKind.WhenTrue
                ? branch.IsConditionalSuccessor
                : !branch.IsConditionalSuccessor;
            whenTrue = conditionTrue != negated;
            return true;
        }

        private void RefineNullableOwnership(ControlFlowBranch branch, FlowSnapshot state)
        {
            if (!TryGetBranchCondition(branch, out IOperation? condition, out bool whenTrue)) return;
            IOperation? operand;
            bool trueMeansAbsent;
            if (condition is IIsNullOperation isNull) { operand = isNull.Operand; trueMeansAbsent = true; }
            else if (condition is IPropertyReferenceOperation property && IsNullableMember(property.Property, "HasValue"))
            { operand = property.Instance; trueMeansAbsent = false; }
            else return;
            if (operand is null) return;
            ISymbol? symbol = GetSymbol(Unwrap(operand)) ?? GetSemanticSymbol(operand);
            if (symbol is null || GetSymbolType(symbol) is not INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T }
                || !state.Transfers.TryGetValue(symbol, out TransferState? ownership)) return;
            bool absent = whenTrue == trueMeansAbsent;
            if (absent)
            {
                ownership.Status = TransferStatus.Unowned;
                ownership.MustEnd = false;
                ownership.ConditionalPending = false;
                ownership.MayBePresentWithoutAuthority = false;
                ownership.HasConstructedControl = false;
            }
            else if (ownership.Status == TransferStatus.Ambiguous && !ownership.MayBePresentWithoutAuthority)
            {
                // An active-or-absent binding gains no new owner here. Presence
                // only selects its already-owning branch, not a disposed/default value.
                ownership.Status = TransferStatus.Active;
            }
        }

        private void RefinePreparedAcquisition(ControlFlowBranch branch, FlowSnapshot state)
        {
            if (!TryGetBranchCondition(branch, out IOperation? condition, out bool acquired)
                || condition is not IInvocationOperation invocation
                || !IsPreparedTryAcquisition(invocation) && !IsSharingTryAcquisition(invocation))
            {
                return;
            }
            foreach (IArgumentOperation argument in invocation.Arguments)
            {
                if (argument.Parameter?.RefKind == RefKind.Out && IsNativeTransfer(argument.Parameter.Type))
                {
                    ISymbol? destination = GetPreparedOutSymbol(argument.Value);
                    if (destination is not null && state.Transfers.TryGetValue(destination, out TransferState? binding)
                        && binding.Syntax.SyntaxTree == invocation.Syntax.SyntaxTree && binding.Syntax.Span == invocation.Syntax.Span)
                    {
                        binding.Status = acquired ? TransferStatus.Active : TransferStatus.Unowned;
                        binding.HasConstructedControl = acquired;
                        binding.ConditionalPending = false;
                        binding.MustEnd = acquired && destination is ILocalSymbol;
                    }
                    continue;
                }
                if (argument.Parameter?.RefKind != RefKind.Out || !IsHandleType(argument.Parameter.Type))
                {
                    continue;
                }
                ISymbol? symbol = GetPreparedOutSymbol(argument.Value);
                if (symbol is not null && state.Handles.TryGetValue(symbol, out HandleState? handle)
                    && handle.Syntax.SyntaxTree == invocation.Syntax.SyntaxTree
                    && handle.Syntax.Span == invocation.Syntax.Span)
                {
                    handle.Returned = !acquired;
                    handle.ConditionalPending = false;
                    handle.Ambiguous = false;
                    handle.GenerationRelation = GenerationRelationKind.Exact;
                    if (!acquired && handle.IsScoped)
                    {
                        handle.Owner.ScopedPending = handle.ScopedPendingBeforeAcquisition;
                    }
                }
            }
        }

        private FlowSnapshot AnalyzeFinallyRegion(
            ControlFlowGraph graph,
            ControlFlowRegion finallyRegion,
            FlowSnapshot input,
            bool emitDiagnostics)
        {
            if (finallyRegion.Kind == ControlFlowRegionKind.TryAndFinally)
            {
                finallyRegion = finallyRegion.NestedRegions
                    .FirstOrDefault(region => region.Kind == ControlFlowRegionKind.Finally)
                    ?? finallyRegion;
            }

            if (_finallyAnalysisCache.TryGetValue(
                finallyRegion,
                out List<FinallyAnalysisCacheEntry>? cachedEntries))
            {
                FinallyAnalysisCacheEntry? cached = cachedEntries.FirstOrDefault(
                    entry => SnapshotEquivalent(entry.Input, input));
                if (cached is not null
                    && (!emitDiagnostics || cached.DiagnosticsEmitted))
                {
                    return CloneSnapshot(cached.Output);
                }
            }
            else
            {
                cachedEntries = [];
                _finallyAnalysisCache.Add(finallyRegion, cachedEntries);
            }

            BasicBlock[] blocks = graph.Blocks
                .Where(block => ContainsBlock(finallyRegion, block.Ordinal))
                .ToArray();
            if (blocks.Length == 0)
            {
                return input;
            }

            HashSet<int> memberOrdinals = [.. blocks.Select(block => block.Ordinal)];
            (ControlFlowBranch[] Inside, ControlFlowBranch[] Outside) PartitionBranches(BasicBlock block)
            {
                ControlFlowBranch[] all = GraphBranches(graph, block);
                return (
                    all.Where(branch => branch.Destination is not null && memberOrdinals.Contains(branch.Destination.Ordinal)).ToArray(),
                    all.Where(branch => branch.Destination is null || !memberOrdinals.Contains(branch.Destination.Ordinal)).ToArray());
            }

            BasicBlock[] entries = blocks
                .Where(block => GraphPredecessors(graph, block, includeFinallySources: true).Any(branch =>
                    branch.Source is null || !memberOrdinals.Contains(branch.Source.Ordinal)))
                .ToArray();
            if (entries.Length == 0)
            {
                entries = [blocks[0]];
            }

            Dictionary<BasicBlock, FlowSnapshot> entryStates = new();
            Dictionary<BasicBlock, FlowSnapshot> exitStates = new();
            Queue<BasicBlock> work = new();
            foreach (BasicBlock entry in entries)
            {
                entryStates[entry] = CloneSnapshot(input);
                work.Enqueue(entry);
            }

            bool previousConvergenceSuppression = _suppressDiagnostics;
            try
            {
                _suppressDiagnostics = true;
                while (work.Count != 0)
                {
                    _context.CancellationToken.ThrowIfCancellationRequested();
                    BasicBlock block = work.Dequeue();
                    if (!entryStates.TryGetValue(block, out FlowSnapshot? incoming))
                    {
                        continue;
                    }

                    FlowSnapshot outgoing;
                    if (_ownershipRelevantBlocks.Contains(block.Ordinal))
                    {
                        RestoreSnapshot(incoming);
                        VisitBlock(block);
                        outgoing = CaptureSnapshot();
                    }
                    else
                    {
                        outgoing = incoming;
                    }
                    bool changed = !exitStates.TryGetValue(block, out FlowSnapshot? oldExit)
                        || !SnapshotEquivalent(oldExit, outgoing);
                    exitStates[block] = outgoing;
                    if (!changed)
                    {
                        continue;
                    }

                    foreach (ControlFlowBranch branch in PartitionBranches(block).Inside)
                    {
                        BasicBlock successor = branch.Destination!;
                        FlowSnapshot candidate = ApplyBranchTransfer(
                            graph,
                            branch,
                            outgoing,
                            emitDiagnostics: false);
                        if (entryStates.TryGetValue(successor, out FlowSnapshot? oldEntry))
                        {
                            candidate = MergeSnapshotsForResult(oldEntry, candidate);
                        }

                        if (!entryStates.TryGetValue(successor, out oldEntry)
                            || !SnapshotEquivalent(oldEntry, candidate))
                        {
                            entryStates[successor] = CloneSnapshot(candidate);
                            work.Enqueue(successor);
                        }
                    }
                }
            }
            finally
            {
                _suppressDiagnostics = previousConvergenceSuppression;
            }

            if (emitDiagnostics)
            {
                bool previousReportingSuppression = _suppressDiagnostics;
                try
                {
                    _suppressDiagnostics = false;
                    foreach (BasicBlock block in blocks)
                    {
                        if (!entryStates.TryGetValue(block, out FlowSnapshot? stableEntry))
                        {
                            continue;
                        }

                        RestoreSnapshot(stableEntry);
                        VisitBlock(block);
                        RestoreSnapshot(stableEntry);
                        if (!exitStates.TryGetValue(block, out FlowSnapshot? stableOutgoing))
                        {
                            continue;
                        }

                        foreach (ControlFlowBranch branch in PartitionBranches(block).Outside)
                        {
                            _ = ApplyFinallyRegions(graph, branch, stableOutgoing, emitDiagnostics: true, out _);
                        }
                    }
                }
                finally
                {
                    _suppressDiagnostics = previousReportingSuppression;
                }
            }

            List<FlowSnapshot> exits = [];
            foreach (BasicBlock block in blocks)
            {
                if (!exitStates.TryGetValue(block, out FlowSnapshot? stableOutgoing))
                {
                    continue;
                }

                (ControlFlowBranch[] insideBranches, ControlFlowBranch[] outgoingBranches) = PartitionBranches(block);
                foreach (ControlFlowBranch branch in outgoingBranches)
                {
                    exits.Add(ApplyFinallyRegions(graph, branch, stableOutgoing, emitDiagnostics: false, out _));
                }

                if (outgoingBranches.Length == 0 && insideBranches.Length == 0)
                {
                    exits.Add(stableOutgoing);
                }
            }

            FlowSnapshot output = exits.Count == 0
                ? input
                : MergeSnapshotsForResult(exits);
            FinallyAnalysisCacheEntry? existing = cachedEntries.FirstOrDefault(
                entry => SnapshotEquivalent(entry.Input, input));
            if (existing is null)
            {
                cachedEntries.Add(new FinallyAnalysisCacheEntry(
                    CloneSnapshot(input),
                    CloneSnapshot(output),
                    emitDiagnostics));
            }
            else
            {
                existing.Output = CloneSnapshot(output);
                existing.DiagnosticsEmitted |= emitDiagnostics;
            }

            return output;
        }

        private sealed class FinallyAnalysisCacheEntry(
            FlowSnapshot input,
            FlowSnapshot output,
            bool diagnosticsEmitted)
        {
            internal FlowSnapshot Input { get; } = input;
            internal FlowSnapshot Output { get; set; } = output;
            internal bool DiagnosticsEmitted { get; set; } = diagnosticsEmitted;
        }

        private FlowSnapshot ApplyFinallyRegions(
            ControlFlowGraph graph,
            ControlFlowBranch branch,
            FlowSnapshot state,
            bool emitDiagnostics,
            out bool hasFinallyRegions)
        {
            ControlFlowRegion[] finallyRegions = GetFinallyRegionsForBranch(graph, branch);
            hasFinallyRegions = finallyRegions.Length != 0;
            FlowSnapshot result = state;
            foreach (ControlFlowRegion region in finallyRegions)
            {
                result = AnalyzeFinallyRegion(graph, region, result, emitDiagnostics);
            }

            return result;
        }

        private static IEnumerable<ControlFlowRegion> FlattenRegions(ControlFlowRegion region)
        {
            yield return region;
            foreach (ControlFlowRegion child in region.NestedRegions)
            {
                foreach (ControlFlowRegion nested in FlattenRegions(child))
                {
                    yield return nested;
                }
            }
        }

        private static bool ContainsBlock(ControlFlowRegion region, int ordinal)
        {
            return ordinal >= region.FirstBlockOrdinal && ordinal <= region.LastBlockOrdinal;
        }

        private static ControlFlowBranch[] GraphBranches(ControlFlowGraph graph, BasicBlock block)
        {
            return ControlFlowTopology.For(graph).Branches(block);
        }

        private static BasicBlock[] GraphSuccessors(ControlFlowGraph graph, BasicBlock block)
        {
            return ControlFlowTopology.For(graph).Successors(block);
        }

        private static IEnumerable<ControlFlowBranch> GraphPredecessors(
            ControlFlowGraph graph,
            BasicBlock destination,
            bool includeFinallySources = false)
        {
            return ControlFlowTopology.For(graph)
                .Predecessors(destination, includeFinallySources);
        }

        private static bool IsFinallyBlock(ControlFlowGraph graph, BasicBlock block)
        {
            return ControlFlowTopology.For(graph).IsFinallyBlock(block);
        }

        private sealed class ControlFlowTopology
        {
            private static readonly ConditionalWeakTable<
                ControlFlowGraph,
                ControlFlowTopology> Cache = new();

            private readonly Dictionary<int, ControlFlowBranch[]> _branchesBySource;
            private readonly Dictionary<int, ControlFlowBranch[]> _predecessorsByDestination;
            private readonly Dictionary<int, BasicBlock[]> _successorsBySource;
            private readonly HashSet<int> _finallyBlocks;

            private ControlFlowTopology(ControlFlowGraph graph)
            {
                Dictionary<int, HashSet<ControlFlowBranch>> branchesBySource = [];
                Dictionary<int, HashSet<ControlFlowBranch>> predecessorsByDestination = [];
                Dictionary<int, BasicBlock> blocksByOrdinal = graph.Blocks.ToDictionary(
                    static block => block.Ordinal);
                foreach (BasicBlock block in graph.Blocks)
                {
                    Add(block.ConditionalSuccessor);
                    Add(block.FallThroughSuccessor);
                    foreach (ControlFlowBranch branch in block.Predecessors)
                    {
                        Add(branch);
                    }
                }

                _branchesBySource = branchesBySource.ToDictionary(
                    static pair => pair.Key,
                    static pair => pair.Value.ToArray());
                _predecessorsByDestination = predecessorsByDestination.ToDictionary(
                    static pair => pair.Key,
                    static pair => pair.Value.ToArray());
                _finallyBlocks = [];
                foreach (ControlFlowRegion region in FlattenRegions(graph.Root)
                    .Where(static region => region.Kind == ControlFlowRegionKind.Finally))
                {
                    for (int ordinal = region.FirstBlockOrdinal;
                        ordinal <= region.LastBlockOrdinal;
                        ordinal++)
                    {
                        _finallyBlocks.Add(ordinal);
                    }
                }

                _successorsBySource = [];
                foreach (KeyValuePair<int, ControlFlowBranch[]> pair in _branchesBySource)
                {
                    _successorsBySource[pair.Key] = pair.Value
                        .Where(static branch => branch.Destination is not null)
                        .Select(static branch => branch.Destination!)
                        .Where(destination => !_finallyBlocks.Contains(destination.Ordinal))
                        .Distinct()
                        .ToArray();
                }

                void Add(ControlFlowBranch? branch)
                {
                    if (branch is null)
                    {
                        return;
                    }

                    if (branch.Source is BasicBlock source)
                    {
                        if (!branchesBySource.TryGetValue(
                            source.Ordinal,
                            out HashSet<ControlFlowBranch>? sourceBranches))
                        {
                            sourceBranches = [];
                            branchesBySource.Add(source.Ordinal, sourceBranches);
                        }

                        sourceBranches.Add(branch);
                    }

                    if (branch.Destination is BasicBlock destination
                        && blocksByOrdinal.ContainsKey(destination.Ordinal))
                    {
                        if (!predecessorsByDestination.TryGetValue(
                            destination.Ordinal,
                            out HashSet<ControlFlowBranch>? destinationBranches))
                        {
                            destinationBranches = [];
                            predecessorsByDestination.Add(
                                destination.Ordinal,
                                destinationBranches);
                        }

                        destinationBranches.Add(branch);
                    }
                }
            }

            internal static ControlFlowTopology For(ControlFlowGraph graph)
            {
                return Cache.GetValue(
                    graph,
                    static candidate => new ControlFlowTopology(candidate));
            }

            internal Microsoft.CodeAnalysis.FlowAnalysis.ControlFlowBranch[] Branches(BasicBlock source)
            {
                return _branchesBySource.TryGetValue(
                    source.Ordinal,
                    out ControlFlowBranch[]? branches)
                    ? branches
                    : [];
            }

            internal Microsoft.CodeAnalysis.FlowAnalysis.BasicBlock[] Successors(BasicBlock source)
            {
                return _successorsBySource.TryGetValue(
                    source.Ordinal,
                    out BasicBlock[]? successors)
                    ? successors
                    : [];
            }

            internal IEnumerable<ControlFlowBranch> Predecessors(
                BasicBlock destination,
                bool includeFinallySources)
            {
                if (!_predecessorsByDestination.TryGetValue(
                    destination.Ordinal,
                    out ControlFlowBranch[]? predecessors))
                {
                    return [];
                }

                return includeFinallySources
                    ? predecessors
                    : predecessors.Where(
                        branch => branch.Source is null
                            || !_finallyBlocks.Contains(branch.Source.Ordinal));
            }

            internal bool IsFinallyBlock(BasicBlock block)
            {
                return _finallyBlocks.Contains(block.Ordinal);
            }
        }

        private FlowSnapshot CaptureSnapshot() =>
            CloneSnapshot(new FlowSnapshot(_owners, _handles, _transfers, _regions, _borrowedOwners));

        private void RestoreSnapshot(FlowSnapshot snapshot)
        {
            FlowSnapshot copy = CloneSnapshot(snapshot);
            _owners = copy.Owners;
            _handles = copy.Handles;
            _transfers = copy.Transfers;
            _regions = copy.Regions;
            _borrowedOwners = copy.BorrowedOwners;
        }

        private static FlowSnapshot MergeSnapshotsForResult(FlowSnapshot first, FlowSnapshot second) =>
            MergeSnapshotsForResult([first, second]);

        private static FlowSnapshot MergeSnapshotsForResult(IReadOnlyList<FlowSnapshot> paths)
        {
            HashSet<ISymbol> UnionKeys<T>(Func<FlowSnapshot, Dictionary<ISymbol, T>> selector)
            {
                HashSet<ISymbol> symbols = new(SymbolEqualityComparer.Default);
                foreach (FlowSnapshot path in paths)
                {
                    symbols.UnionWith(selector(path).Keys);
                }

                return symbols;
            }

            Dictionary<ISymbol, OwnerState> owners = new(SymbolEqualityComparer.Default);
            foreach (ISymbol symbol in UnionKeys(static path => path.Owners))
            {
                OwnerState[] present = paths
                    .Select(path => path.Owners.TryGetValue(symbol, out OwnerState? owner) ? owner : null)
                    .OfType<OwnerState>()
                    .ToArray();
                if (present.Length == 0)
                {
                    continue;
                }

                OwnerState first = present[0];
                OwnerState merged = first.Clone();
                bool presentOnEveryPath = present.Length == paths.Count;
                foreach (OwnerState owner in present)
                {
                    merged.Returned &= owner.Returned;
                    merged.Disposed &= owner.Disposed;
                    merged.Retired &= owner.Retired;
                    merged.Unleased &= owner.Unleased;
                    merged.ScopedOwnerEligible &= owner.ScopedOwnerEligible;
                    merged.Ambiguous |= owner.Ambiguous;
                    merged.ScopedPending |= owner.ScopedPending;
                    merged.ScopedPendingPreparedOnly &= owner.ScopedPendingPreparedOnly;
                    merged.ScopedPendingAmbiguous |= owner.ScopedPendingAmbiguous;
                    foreach (GenerationLivenessFact fact in owner.LivenessFacts)
                    {
                        if (!merged.LivenessFacts.Any(existing => existing.SameAs(fact)))
                        {
                            merged.LivenessFacts.Add(fact);
                        }
                    }
                }

                bool canAssumeActiveWhenAbsent = merged.CanAssumeActiveWhenAbsent && present.All(IsImplicitlyActiveOwner);
                if (!presentOnEveryPath && !canAssumeActiveWhenAbsent)
                {
                    merged.Ambiguous = true;
                    merged.ScopedOwnerEligible = false;
                }

                if (present.Any(owner => owner.Returned != merged.Returned
                    || owner.Disposed != merged.Disposed
                    || owner.Retired != merged.Retired
                    || owner.Unleased != merged.Unleased))
                {
                    merged.Ambiguous = true;
                }

                if (present.Any(owner => owner.ScopedPending != merged.ScopedPending) && !merged.ScopedPendingPreparedOnly)
                {
                    merged.ScopedPendingAmbiguous = true;
                }

                merged.GenerationRelation = !presentOnEveryPath && canAssumeActiveWhenAbsent
                    ? GenerationRelationKind.Exact
                    : MergeOwnerGenerationRelation(present, paths.Count, first);
                if (merged.GenerationRelation == GenerationRelationKind.Unknown)
                {
                    merged.Generation = present.Max(static owner => owner.Generation);
                }

                owners.Add(symbol, merged);
            }

            Dictionary<ISymbol, HandleState> handles = new(SymbolEqualityComparer.Default);
            foreach (ISymbol symbol in UnionKeys(static path => path.Handles))
            {
                HandleState[] present = paths
                    .Select(path => path.Handles.TryGetValue(symbol, out HandleState? handle) ? handle : null)
                    .OfType<HandleState>()
                    .ToArray();
                if (present.Length == 0)
                {
                    continue;
                }

                HandleState first = present[0];
                OwnerState owner = first.Owner.Symbol is not null
                    && owners.TryGetValue(first.Owner.Symbol, out OwnerState? mergedOwner)
                    ? mergedOwner
                    : first.Owner.Clone();
                HandleState mergedHandle = first.Clone(owner);
                bool presentOnEveryPath = present.Length == paths.Count;
                foreach (HandleState handle in present)
                {
                    mergedHandle.Returned &= handle.Returned;
                    mergedHandle.Ambiguous |= handle.Ambiguous;
                    mergedHandle.ConditionalPending |= handle.ConditionalPending;
                    mergedHandle.ScopedPendingBeforeAcquisition |= handle.ScopedPendingBeforeAcquisition;
                }

                if (!presentOnEveryPath)
                {
                    if (present.All(IsHandleEnded))
                    {
                        mergedHandle.Returned = true;
                        mergedHandle.Ambiguous = false;
                        mergedHandle.GenerationRelation = GenerationRelationKind.Current;
                    }
                    else
                    {
                        mergedHandle.Ambiguous = true;
                    }
                }

                if (present.Any(handle => handle.Returned != mergedHandle.Returned))
                {
                    mergedHandle.Ambiguous = true;
                }

                mergedHandle.GenerationRelation = MergeHandleGenerationRelation(present, paths.Count, first, mergedHandle);
                if (!presentOnEveryPath && !mergedHandle.Ambiguous && mergedHandle.Returned)
                {
                    mergedHandle.GenerationRelation = GenerationRelationKind.Current;
                }

                if (mergedHandle.GenerationRelation == GenerationRelationKind.Unknown)
                {
                    mergedHandle.Generation = present.Max(static handle => handle.Generation);
                }

                handles.Add(symbol, mergedHandle);
            }

            Dictionary<ISymbol, TransferState> transfers = new(SymbolEqualityComparer.Default);
            foreach (ISymbol symbol in UnionKeys(static path => path.Transfers))
            {
                TransferState[] present = paths
                    .Select(path => path.Transfers.TryGetValue(symbol, out TransferState? transfer) ? transfer : null)
                    .OfType<TransferState>()
                    .ToArray();
                if (present.Length == 0)
                {
                    continue;
                }

                TransferState first = present[0];
                TransferState merged = first.Clone();
                if (present.Length != paths.Count
                    || present.Any(transfer => transfer.Kind != first.Kind
                        || transfer.Status != first.Status
                        || !string.Equals(transfer.OwnershipIdentity, first.OwnershipIdentity, StringComparison.Ordinal)))
                {
                    merged.Status = TransferStatus.Ambiguous;
                }

                merged.MustEnd = present.Any(static transfer => transfer.MustEnd);
                merged.ConditionalPending = present.Any(static transfer => transfer.ConditionalPending);
                merged.MayBePresentWithoutAuthority = present.Any(static transfer => transfer.MayBePresentWithoutAuthority);
                merged.HasConstructedControl = present.Length == paths.Count && present.All(static transfer => transfer.HasConstructedControl);
                if (present.Length == paths.Count && present.All(static transfer => transfer.Status is TransferStatus.Unowned or TransferStatus.Disposed or TransferStatus.Moved))
                {
                    merged.Status = TransferStatus.Unowned;
                    merged.MustEnd = false;
                }

                transfers.Add(symbol, merged);
            }

            List<RegionScope> regions = [];
            foreach (FlowSnapshot path in paths)
            {
                foreach (RegionScope region in path.Regions)
                {
                    if (!regions.Any(existing => string.Equals(existing.Name, region.Name, StringComparison.Ordinal) && existing.Start == region.Start))
                    {
                        regions.Add(region);
                    }
                }
            }

            HashSet<OwnerState> borrowed = [];
            foreach (FlowSnapshot path in paths)
            {
                foreach (OwnerState owner in path.BorrowedOwners)
                {
                    if (owner.Symbol is not null && owners.TryGetValue(owner.Symbol, out OwnerState? mergedOwner))
                    {
                        borrowed.Add(mergedOwner);
                    }
                }
            }

            return new FlowSnapshot(owners, handles, transfers, regions, borrowed);
        }

        private static FlowSnapshot CloneSnapshot(FlowSnapshot snapshot)
        {
            Dictionary<ISymbol, OwnerState> owners = new(SymbolEqualityComparer.Default);
            Dictionary<OwnerState, OwnerState> ownerCopies = new();
            foreach (KeyValuePair<ISymbol, OwnerState> pair in snapshot.Owners)
            {
                OwnerState copy = pair.Value.Clone();
                owners.Add(pair.Key, copy);
                ownerCopies.Add(pair.Value, copy);
            }

            Dictionary<ISymbol, HandleState> handles = new(SymbolEqualityComparer.Default);
            foreach (KeyValuePair<ISymbol, HandleState> pair in snapshot.Handles)
            {
                OwnerState owner = ownerCopies.TryGetValue(pair.Value.Owner, out OwnerState? copy)
                    ? copy
                    : pair.Value.Owner.Clone();
                handles.Add(pair.Key, pair.Value.Clone(owner));
            }

            Dictionary<ISymbol, TransferState> transfers = new(SymbolEqualityComparer.Default);
            foreach (KeyValuePair<ISymbol, TransferState> pair in snapshot.Transfers)
            {
                transfers.Add(pair.Key, pair.Value.Clone());
            }

            HashSet<OwnerState> borrowed = [];
            foreach (OwnerState owner in snapshot.BorrowedOwners)
            {
                borrowed.Add(ownerCopies.TryGetValue(owner, out OwnerState? copy) ? copy : owner.Clone());
            }

            return new FlowSnapshot(owners, handles, transfers, [.. snapshot.Regions], borrowed);
        }

        private static bool IsImplicitlyActiveOwner(OwnerState owner) =>
            !owner.Returned
            && !owner.Disposed
            && !owner.Retired
            && !owner.Unleased
            && !owner.Ambiguous
            && owner.Generation == 0
            && owner.GenerationRelation == GenerationRelationKind.Exact
            && !owner.ScopedPending
            && !owner.ScopedPendingAmbiguous;

        private static GenerationRelationKind MergeOwnerGenerationRelation(
            OwnerState[] states,
            int pathCount,
            OwnerState first)
        {
            if (states.Length != pathCount || states.Any(static state => state.Ambiguous))
            {
                return GenerationRelationKind.Unknown;
            }

            GenerationRelationKind relation = JoinGenerationRelations(states.Select(static state => state.GenerationRelation));
            if (states.Any(state => state.Returned != first.Returned
                || state.Disposed != first.Disposed
                || state.Retired != first.Retired
                || state.Unleased != first.Unleased))
            {
                return GenerationRelationKind.Unknown;
            }

            return states.Any(state => state.Generation != first.Generation)
                ? relation == GenerationRelationKind.Unknown ? GenerationRelationKind.Unknown : GenerationRelationKind.Current
                : relation;
        }

        private static GenerationRelationKind MergeHandleGenerationRelation(
            HandleState[] states,
            int pathCount,
            HandleState first,
            HandleState merged)
        {
            if (states.Length != pathCount || states.Any(static state => state.Ambiguous))
            {
                return GenerationRelationKind.Unknown;
            }

            GenerationRelationKind relation = JoinGenerationRelations(states.Select(static state => state.GenerationRelation));
            if (states.Any(state => state.Returned != first.Returned))
            {
                return GenerationRelationKind.Unknown;
            }

            if (!states.Any(state => state.Generation != first.Generation))
            {
                return relation;
            }

            // A returned handle is stale regardless of the numeric generation used by
            // the path that returned it. An active handle with two generation numbers
            // is not proven to refer to one current allocation and remains unknown.
            return merged.Returned
                ? relation == GenerationRelationKind.Unknown ? GenerationRelationKind.Unknown : GenerationRelationKind.Current
                : GenerationRelationKind.Unknown;
        }

        private static GenerationRelationKind JoinGenerationRelations(IEnumerable<GenerationRelationKind> relations)
        {
            GenerationRelationKind result = GenerationRelationKind.Exact;
            foreach (GenerationRelationKind relation in relations)
            {
                if (relation == GenerationRelationKind.Unknown)
                {
                    return GenerationRelationKind.Unknown;
                }

                if (relation == GenerationRelationKind.Current)
                {
                    result = GenerationRelationKind.Current;
                }
            }

            return result;
        }

        private static bool LivenessFactsEquivalent(
            IReadOnlyList<GenerationLivenessFact> left,
            IReadOnlyList<GenerationLivenessFact> right)
        {
            return left.Count == right.Count
                && left.All(fact => right.Any(other => other.SameAs(fact)));
        }

        private static bool SnapshotEquivalent(FlowSnapshot left, FlowSnapshot right)
        {
            if (left.Owners.Count != right.Owners.Count
                || left.Handles.Count != right.Handles.Count
                || left.Transfers.Count != right.Transfers.Count)
            {
                return false;
            }

            foreach (KeyValuePair<ISymbol, OwnerState> pair in left.Owners)
            {
                if (!right.Owners.TryGetValue(pair.Key, out OwnerState? other)
                    || pair.Value.Returned != other.Returned
                    || pair.Value.Disposed != other.Disposed
                    || pair.Value.Retired != other.Retired
                    || pair.Value.Unleased != other.Unleased
                    || pair.Value.ScopedOwnerEligible != other.ScopedOwnerEligible
                    || pair.Value.Ambiguous != other.Ambiguous
                    || pair.Value.ScopedPending != other.ScopedPending
                    || pair.Value.ScopedPendingPreparedOnly != other.ScopedPendingPreparedOnly
                    || pair.Value.ScopedPendingAmbiguous != other.ScopedPendingAmbiguous
                    || pair.Value.Generation != other.Generation
                    || pair.Value.GenerationRelation != other.GenerationRelation
                    || !LivenessFactsEquivalent(pair.Value.LivenessFacts, other.LivenessFacts))
                {
                    return false;
                }
            }

            foreach (KeyValuePair<ISymbol, HandleState> pair in left.Handles)
            {
                if (!right.Handles.TryGetValue(pair.Key, out HandleState? other)
                    || pair.Value.Returned != other.Returned
                    || pair.Value.Ambiguous != other.Ambiguous
                    || pair.Value.ConditionalPending != other.ConditionalPending
                    || pair.Value.ScopedPendingBeforeAcquisition != other.ScopedPendingBeforeAcquisition
                    || pair.Value.Generation != other.Generation
                    || pair.Value.GenerationRelation != other.GenerationRelation)
                {
                    return false;
                }
            }

            foreach (KeyValuePair<ISymbol, TransferState> pair in left.Transfers)
            {
                if (!right.Transfers.TryGetValue(pair.Key, out TransferState? other)
                    || pair.Value.Kind != other.Kind
                    || pair.Value.Status != other.Status
                    || !string.Equals(pair.Value.OwnershipIdentity, other.OwnershipIdentity, StringComparison.Ordinal) || pair.Value.MustEnd != other.MustEnd
                    || pair.Value.IsUsing != other.IsUsing
                    || pair.Value.ConditionalPending != other.ConditionalPending
                    || pair.Value.MayBePresentWithoutAuthority != other.MayBePresentWithoutAuthority
                    || pair.Value.HasConstructedControl != other.HasConstructedControl)
                {
                    return false;
                }
            }

            if (left.Regions.Count != right.Regions.Count || left.BorrowedOwners.Count != right.BorrowedOwners.Count)
            {
                return false;
            }

            for (int index = 0; index < left.Regions.Count; index++)
            {
                RegionScope a = left.Regions[index];
                RegionScope b = right.Regions[index];
                if (!string.Equals(a.Name, b.Name, StringComparison.Ordinal) || a.Scope != b.Scope || a.Start != b.Start)
                {
                    return false;
                }
            }

            return left.BorrowedOwners.All(owner => owner.Symbol is not null
                && right.BorrowedOwners.Any(other => SymbolEqualityComparer.Default.Equals(other.Symbol, owner.Symbol)));
        }

        public override void VisitObjectCreation(IObjectCreationOperation operation)
        {
            if (IsNativeBuilder(operation.Type))
            {
                RegisterBuilderFactory(
                    operation,
                    "NativeBuilder");
            }
            else if (IsNativeWorkspace(operation.Type))
            {
                RegisterWorkspaceFactory(
                    operation,
                    "NativeWorkspace");
            }
            else if (IsOwnerType(operation.Type))
            {
                RegisterOwner(operation);
            }

            base.VisitObjectCreation(operation);
        }

        public override void VisitUsing(IUsingOperation operation)
        {
            foreach (IVariableDeclaratorOperation declarator in operation.Resources.DescendantsAndSelf().OfType<IVariableDeclaratorOperation>())
            {
                _usingResourceSymbols.Add(declarator.Symbol);
            }

            // Tree mode (lambda bodies); the control-flow graph lowers the statement, see VisitFlowCapture.
            IOperation? resource = operation.Resources is IVariableDeclarationGroupOperation ? null : Unwrap(operation.Resources);
            HandleState? existing = IsHandleType(resource?.Type) ? GetHandle(resource) : null;
            if (existing is not null)
            {
                ReportUsingCopy(existing, resource!.Syntax);
            }

            base.VisitUsing(operation);
            if (existing is not null)
            {
                existing.Returned = true;
            }
        }

        public override void VisitFlowCapture(IFlowCaptureOperation operation)
        {
            // The lowered form of "using (lease)" and of a switch over a lease/owner/transfer: a hidden copy that the lowered
            // finally or the arm patterns refer to, so the capture is mapped back to the original value.
            IOperation? value = Unwrap(operation.Value);
            if (value is not null)
            {
                _flowCaptureOperations[operation.Id] = value;
                if (IsHandleType(value.Type) && GetHandle(value) is HandleState handle)
                {
                    SyntaxNode? parent = value.Syntax.Parent;
                    if (parent is UsingStatementSyntax statement && statement.Expression == value.Syntax)
                    {
                        ReportUsingCopy(handle, value.Syntax);
                    }

                    if (handle.Symbol is not null
                        && (parent is UsingStatementSyntax
                            || parent is SwitchStatementSyntax or SwitchExpressionSyntax))
                    {
                        _usingCaptures[operation.Id] = handle.Symbol;
                    }
                }
            }

            base.VisitFlowCapture(operation);
        }

        public override void VisitDeclarationPattern(IDeclarationPatternOperation operation)
        {
            ReportPatternCopy(operation, operation.DeclaredSymbol);
            base.VisitDeclarationPattern(operation);
        }

        public override void VisitRecursivePattern(IRecursivePatternOperation operation)
        {
            ReportPatternCopy(operation, operation.DeclaredSymbol);
            foreach (IPatternOperation element in operation.DeconstructionSubpatterns)
            {
                ReportPatternCopy(
                    element,
                    (element as IDeclarationPatternOperation)?.DeclaredSymbol ?? (element as IRecursivePatternOperation)?.DeclaredSymbol);
            }

            base.VisitRecursivePattern(operation);
        }

        // The compiler disposes a hidden copy of "using (lease)" while the name stays in scope as a stale handle.
        private void ReportUsingCopy(HandleState handle, SyntaxNode syntax) =>
            Report(NativeAllocationDiagnosticDescriptors.HandleUsingCopy, syntax, handle.DisplayName);

        // A pattern variable ("is var x", "is { } x", "{ Lease: var x }", switch arms and case clauses) is a second
        // owner-shaped name across handles, transfers, builders, workspaces, and owners.
        private void ReportPatternCopy(IPatternOperation pattern, ISymbol? declared)
        {
            if (declared is not ILocalSymbol local)
            {
                return;
            }

            bool isHandle = IsHandleType(local.Type);
            bool isTransfer = !isHandle && IsNativeTransfer(local.Type);
            bool isBuilder = !isHandle && !isTransfer && IsNativeBuilder(local.Type);
            bool isWorkspace = !isHandle && !isTransfer && !isBuilder && IsNativeWorkspace(local.Type);
            bool isOwner = !isHandle && !isTransfer && !isBuilder && !isWorkspace && IsOwnerType(local.Type);
            if (!isHandle && !isTransfer && !isBuilder && !isWorkspace && !isOwner)
            {
                return;
            }

            if (!_suppressDiagnostics)
            {
                _visitedPatternLocals.Add(local);
            }

            IOperation? input = ResolvePatternInput(pattern);
            Target target = new(local, pattern.Syntax);

            if (isHandle)
            {
                // An input that is not a tracked handle (a lowered capture of a Deconstruct out-value, a metadata member)
                // still leaves a handle-typed variable: it is reported by the source text or the type.
                if (input is not null && GetHandle(input) is HandleState handle)
                {
                    ReportHandleTransfer(handle, target);
                    _handles[local] = new HandleState(local, handle.Owner, handle.Generation, isUsing: false, pattern.Syntax)
                    {
                        GenerationRelation = handle.GenerationRelation,
                        IsBorrowed = true,
                    };
                    return;
                }

                Report(NativeAllocationDiagnosticDescriptors.HandleAlias, pattern.Syntax, TopPatternInputText(pattern, local), local.Name);
                OwnerState dummyOwner = new(symbol: null, local.Type, IsNativeLocal(local.Type), isArena: false, isUsing: false, isField: false, requiresDeterministicReturn: false, pattern.Syntax);
                _handles[local] = new HandleState(local, dummyOwner, 0, isUsing: false, pattern.Syntax) { IsBorrowed = true };
                return;
            }

            if (isTransfer)
            {
                if (input is not null)
                {
                    ProcessTransferAssignment(target, input);
                    return;
                }

                Report(NativeAllocationDiagnosticDescriptors.TransferAlias, pattern.Syntax, TopPatternInputText(pattern, local), local.Name);
                _transfers[local] = TransferState.CreateExternal(local, pattern.Syntax);
                return;
            }

            if (isBuilder || isWorkspace)
            {
                OwnershipKind kind = isBuilder ? OwnershipKind.Builder : OwnershipKind.Workspace;
                if (input is not null)
                {
                    ProcessExclusiveOwnershipAssignment(target, input, kind);
                    return;
                }

                ReportUnknownOwnershipCopy(kind, pattern.Syntax, local.Name);
                if (isBuilder)
                {
                    _transfers[local] = TransferState.CreateExternal(local, pattern.Syntax, OwnershipKind.Builder);
                }

                return;
            }

            if (input is not null && TryRegisterSharedPoolLocal(target, input))
            {
                return;
            }

            if (input is not null && GetOwner(input) is OwnerState owner)
            {
                if (!SymbolEqualityComparer.Default.Equals(owner.Symbol, local))
                {
                    ReportOwnerTransfer(owner, target);
                }

                return;
            }

            Report(NativeAllocationDiagnosticDescriptors.OwnerAlias, pattern.Syntax, TopPatternInputText(pattern, local), local.Name);
        }

        private IOperation? ResolvePatternInput(IPatternOperation pattern)
        {
            IOperation? input = Unwrap(PatternInput(pattern));
            while (input is IFlowCaptureReferenceOperation capture
                && _flowCaptureOperations.TryGetValue(capture.Id, out IOperation? captured))
            {
                input = Unwrap(captured);
            }

            return input;
        }

        private static string TopPatternInputText(IPatternOperation pattern, ILocalSymbol local)
        {
            IOperation top = pattern;
            while (top.Parent is IPatternOperation or IPropertySubpatternOperation)
            {
                top = top.Parent;
            }

            return (top is IPatternOperation topPattern ? PatternInput(topPattern)?.Syntax.ToString() : null) ?? local.Type.Name;
        }

        private static bool IsPatternVariableDesignation(SingleVariableDesignationSyntax designation) =>
            designation.Ancestors().Any(static node => node is PatternSyntax);

        private static string FindPatternInputSyntaxText(SyntaxNode designation, ITypeSymbol fallbackType)
        {
            for (SyntaxNode? node = designation; node is not null; node = node.Parent)
            {
                ExpressionSyntax? input = node switch
                {
                    IsPatternExpressionSyntax test => test.Expression,
                    SwitchExpressionSyntax arms => arms.GoverningExpression,
                    SwitchStatementSyntax statement => statement.Expression,
                    _ => null,
                };
                if (input is not null)
                {
                    return input.ToString();
                }
            }

            return fallbackType.Name;
        }

        private void ReportLoweredPatternDesignations(SyntaxNode rootSyntax)
        {
            IEnumerable<SingleVariableDesignationSyntax> designations = rootSyntax
                .DescendantNodes(descendIntoChildren: static node =>
                    node is not AnonymousFunctionExpressionSyntax and not LocalFunctionStatementSyntax)
                .OfType<SingleVariableDesignationSyntax>()
                .Where(IsPatternVariableDesignation);

            SemanticModel? model = null;
            foreach (SingleVariableDesignationSyntax designation in designations)
            {
                model ??= _context.Compilation.GetSemanticModel(rootSyntax.SyntaxTree);
                if (model.GetDeclaredSymbol(designation, _context.CancellationToken) is not ILocalSymbol local
                    || _visitedPatternLocals.Contains(local)
                    || _handles.ContainsKey(local)
                    || _transfers.ContainsKey(local)
                    || _owners.ContainsKey(local))
                {
                    continue;
                }

                DiagnosticDescriptor? descriptor = IsHandleType(local.Type)
                    ? NativeAllocationDiagnosticDescriptors.HandleAlias
                    : IsNativeTransfer(local.Type)
                        ? NativeAllocationDiagnosticDescriptors.TransferAlias
                        : IsNativeBuilder(local.Type)
                            ? NativeAllocationDiagnosticDescriptors.BuilderAlias
                            : IsNativeWorkspace(local.Type)
                                ? NativeAllocationDiagnosticDescriptors.WorkspaceAlias
                                : IsOwnerType(local.Type)
                                    ? NativeAllocationDiagnosticDescriptors.OwnerAlias
                                    : null;
                if (descriptor is null)
                {
                    continue;
                }

                _visitedPatternLocals.Add(local);
                Report(
                    descriptor,
                    designation,
                    FindPatternInputSyntaxText(designation, local.Type),
                    designation.Identifier.ValueText);
            }
        }

        private static IOperation? PatternInput(IPatternOperation pattern) => pattern.Parent switch
        {
            IIsPatternOperation test => test.Value,
            ISwitchExpressionArmOperation { Parent: ISwitchExpressionOperation arms } => arms.Value,
            IPatternCaseClauseOperation { Parent: ISwitchCaseOperation { Parent: ISwitchOperation cases } } => cases.Value,
            IPropertySubpatternOperation member => member.Member,
            IBinaryPatternOperation or INegatedPatternOperation => PatternInput((IPatternOperation)pattern.Parent),
            _ => null
        };

        public override void VisitInvocation(IInvocationOperation operation)
        {
            if (operation.TargetMethod.IsStatic
                && ((operation.TargetMethod.Name is "OpenRead" or "OpenReadWrite"
                        && NativeSymbols.Is(operation.TargetMethod.ContainingType, _symbols.MappedFile))
                    || (operation.TargetMethod.Name is "Create" or "Open"
                        && NativeSymbols.Is(operation.TargetMethod.ContainingType, _symbols.SharedRing))))
            {
                // The mapped file or shared ring is an owner created by a factory instead of a constructor.
                RegisterOwner(operation);
                base.VisitInvocation(operation);
                return;
            }

            if (operation.IsImplicit && IsNullableValueExtraction(operation) && IsNativeTransfer(operation.Type))
            {
                base.VisitInvocation(operation);
                return;
            }
            bool transferWasPreprocessed = _preprocessedTransferInvocations.Remove(operation);
            if (IsApplicationTryAcquisition(operation))
            {
                RegisterConditionalTransferOutputs(operation);
            }
            else if (!transferWasPreprocessed && IsTransferMoveInvocation(operation))
            {
                ProcessTransferMove(operation);
                if (string.Equals(operation.TargetMethod.Name, "Activate", StringComparison.Ordinal) && NativeSymbols.Is(operation.TargetMethod.ContainingType, _symbols.LayoutReservation))
                    ReportTransferViewEscapes(operation);
            }
            else if (!transferWasPreprocessed && IsTransferFactoryInvocation(operation))
            {
                RegisterTransferFactory(operation);
            }
            else if (!transferWasPreprocessed
                && IsNativeTransfer(operation.TargetMethod.ContainingType))
            {
                ProcessTransferInvocation(operation);
            }

            if (IsBuilderFactoryOperation(operation))
            {
                RegisterBuilderFactory(
                    operation,
                    operation.TargetMethod.Name);
            }
            else if (IsNativeBuilder(
                operation.TargetMethod.ContainingType))
            {
                ProcessBuilderInvocation(operation);
            }

            if (IsNativeWorkspace(
                operation.TargetMethod.ContainingType))
            {
                ProcessWorkspaceInvocation(operation);
            }

            if (operation.IsImplicit)
            {
                // The compiler-made Dispose of "using (lease)" disposes a hidden copy; the lease itself is disposed too.
                if (Unwrap(operation.Instance) is IFlowCaptureReferenceOperation { } copy
                    && _usingCaptures.ContainsKey(copy.Id)
                    && GetHandle(copy) is HandleState disposed)
                {
                    disposed.Returned = true;
                }

                base.VisitInvocation(operation);
                return;
            }

            IOperation? instance = Unwrap(operation.Instance);
            HandleState? handle = GetHandle(instance);
            OwnerState? owner = GetOwner(instance);
            OwnerState? borrowedOwner = null;

            if (handle is not null)
            {
                if (!CheckHandleUse(handle, operation.Syntax, operation.TargetMethod.Name))
                {
                    base.VisitInvocation(operation);
                    return;
                }

                if (string.Equals(operation.TargetMethod.Name, "Dispose", StringComparison.Ordinal))
                {
                    handle.Returned = true;
                }

                if (operation.TargetMethod.Name is "Access" or "Read" or "Process")
                {
                    borrowedOwner = handle.Owner;
                }
            }

            if (owner is not null)
            {
                ProcessOwnerLifecycle(owner, operation.TargetMethod.Name, operation.Syntax);
                if (IsPoolProcess(operation))
                {
                    borrowedOwner = owner;
                }
            }

            foreach (IArgumentOperation argument in operation.Arguments)
            {
                IOperation? argumentValue = Unwrap(argument.Value);
                if (argumentValue is null
                    || !IsOwnerType(argumentValue.Type)
                    || GetOwner(argumentValue) is not OwnerState argumentOwner)
                {
                    continue;
                }

                if (GetLifecycleEffect(operation.TargetMethod, argument.Parameter) is string effect)
                {
                    ProcessOwnerLifecycle(argumentOwner, effect, operation.Syntax);
                }
            }

            if (IsPooledMoveInvocation(operation))
            {
                ProcessPooledMove(operation);
            }
            else if (IsHandleCreatingInvocation(operation))
            {
                RegisterHandle(operation);
            }
            else if (IsScopedGroupInitialization(operation))
            {
                RegisterScopedGroupHandles(operation);
            }
            else if (IsPreparedTryAcquisition(operation))
            {
                RegisterPreparedHandle(operation);
            }

            bool addedBorrowedOwner = false;
            if (borrowedOwner is not null)
            {
                addedBorrowedOwner = _borrowedOwners.Add(borrowedOwner);
                _borrowScopes.Add((borrowedOwner.Symbol, handle?.DisplayName ?? borrowedOwner.DisplayName));
                ReportBorrowedCallbackLifecycle(operation, borrowedOwner);
            }

            int compositeScopeStart = _borrowScopes.Count;
            HashSet<OwnerState>? newCompositeOwners = null;
            if (IsNonRetainingCompositeLeaseOperation(operation))
            {
                newCompositeOwners = [];
                foreach (IArgumentOperation argument in operation.Arguments)
                {
                    if (argument.Parameter?.RefKind == RefKind.Out)
                    {
                        continue;
                    }
                    HandleState? compositeHandle = GetHandle(Unwrap(argument.Value));
                    if (compositeHandle is not null)
                    {
                        CheckHandleUse(compositeHandle, argument.Syntax, operation.TargetMethod.Name);
                        _borrowScopes.Add((compositeHandle.Owner.Symbol, compositeHandle.DisplayName));
                        if (_borrowedOwners.Add(compositeHandle.Owner))
                        {
                            newCompositeOwners.Add(compositeHandle.Owner);
                        }
                        ReportBorrowedCallbackLifecycle(operation, compositeHandle.Owner);
                    }
                }
            }

            try
            {
                base.VisitInvocation(operation);
            }
            finally
            {
                if (newCompositeOwners is not null)
                {
                    _borrowScopes.RemoveRange(compositeScopeStart, _borrowScopes.Count - compositeScopeStart);
                    foreach (OwnerState compositeOwner in newCompositeOwners)
                    {
                        _borrowedOwners.Remove(compositeOwner);
                    }
                }
                if (borrowedOwner is not null)
                {
                    _borrowScopes.RemoveAt(_borrowScopes.Count - 1);
                    if (addedBorrowedOwner)
                    {
                        _borrowedOwners.Remove(borrowedOwner);
                    }
                }
            }
        }

        public override void VisitConditional(IConditionalOperation operation)
        {
            Visit(operation.Condition);
            FlowSnapshot before = CaptureSnapshot();

            Visit(operation.WhenTrue);
            FlowSnapshot whenTrue = CaptureSnapshot();

            RestoreSnapshot(before);
            Visit(operation.WhenFalse);
            FlowSnapshot whenFalse = CaptureSnapshot();

            RestoreSnapshot(MergeSnapshotsForResult(whenTrue, whenFalse));
            ApplyGuaranteedConditionalTransferCleanup(operation);
        }

        private void ApplyGuaranteedConditionalTransferCleanup(
            IConditionalOperation operation)
        {
            if (operation.Syntax is not IfStatementSyntax statement
                || statement.Else is not null)
            {
                return;
            }

            ExpressionStatementSyntax? cleanup = statement.Statement switch
            {
                ExpressionStatementSyntax expression => expression,
                BlockSyntax
                {
                    Statements.Count: 1
                } block => block.Statements[0] as ExpressionStatementSyntax,
                _ => null
            };
            if (cleanup is null)
            {
                return;
            }

            SemanticModel model = _context.Compilation.GetSemanticModel(
                cleanup.SyntaxTree);
            if (model.GetOperation(
                    cleanup.Expression,
                    _context.CancellationToken)
                is not IInvocationOperation
                {
                    TargetMethod.Name: "Dispose"
                } invocation)
            {
                return;
            }

            TransferState? transfer = GetTransfer(
                GetTransferInvocationInstance(invocation));
            if (transfer is null
                || !ConditionProvesNotNull(
                    statement.Condition,
                    transfer.Symbol))
            {
                return;
            }

            MarkTransferIdentity(
                transfer.OwnershipIdentity,
                TransferStatus.Disposed);
        }

        public override void VisitForEachLoop(IForEachLoopOperation operation)
        {
            VisitLoopWithSnapshot(operation, () => base.VisitForEachLoop(operation));
        }

        public override void VisitForLoop(IForLoopOperation operation)
        {
            VisitLoopWithSnapshot(operation, () => base.VisitForLoop(operation));
        }

        public override void VisitWhileLoop(IWhileLoopOperation operation)
        {
            VisitLoopWithSnapshot(operation, () => base.VisitWhileLoop(operation));
        }

        private void VisitLoopWithSnapshot(ILoopOperation operation, Action visit)
        {
            FlowSnapshot before = CaptureSnapshot();
            FlowSnapshot header = before;
            bool previousSuppression = _suppressDiagnostics;
            _suppressDiagnostics = true;
            for (int iteration = 0; iteration < 32; iteration++)
            {
                RestoreSnapshot(header);
                visit();
                FlowSnapshot bodyExit = CaptureSnapshot();
                FlowSnapshot next = MergeSnapshotsForResult(before, bodyExit);
                if (SnapshotEquivalent(header, next))
                {
                    header = next;
                    break;
                }

                header = next;
            }

            _suppressDiagnostics = previousSuppression;
            RestoreSnapshot(header);
        }

        public override void VisitSwitch(ISwitchOperation operation)
        {
            Visit(operation.Value);
            FlowSnapshot before = CaptureSnapshot();
            List<FlowSnapshot> paths = [before];

            foreach (ISwitchCaseOperation switchCase in operation.Cases)
            {
                RestoreSnapshot(before);
                Visit(switchCase);
                paths.Add(CaptureSnapshot());
            }

            RestoreSnapshot(MergeSnapshotsForResult(paths));
        }

        public override void VisitTry(ITryOperation operation)
        {
            FlowSnapshot before = CaptureSnapshot();
            int previousProtectionDepth = _finallyProtectionDepth;
            if (operation.Finally is not null)
            {
                _finallyProtectionDepth++;
            }

            FlowSnapshot tryPath;
            List<FlowSnapshot> paths;
            try
            {
                Visit(operation.Body);
                tryPath = EndNestedTransferScope(
                    operation.Body,
                    CaptureSnapshot());
                FlowSnapshot catchEntry = MergeSnapshotsForResult(before, tryPath);
                paths = [tryPath, catchEntry];

                foreach (ICatchClauseOperation catchClause in operation.Catches)
                {
                    RestoreSnapshot(catchEntry);
                    Visit(catchClause);
                    paths.Add(EndNestedTransferScope(
                        catchClause,
                        CaptureSnapshot()));
                }
            }
            finally
            {
                _finallyProtectionDepth = previousProtectionDepth;
            }

            if (operation.Finally is not null)
            {
                int previousFinallyDepth = _finallyDepth;
                _finallyDepth++;
                try
                {
                    for (int index = 0; index < paths.Count; index++)
                    {
                        RestoreSnapshot(paths[index]);
                        Visit(operation.Finally);
                        paths[index] = EndNestedTransferScope(
                            operation.Finally,
                            CaptureSnapshot());
                    }
                }
                finally
                {
                    _finallyDepth = previousFinallyDepth;
                }
            }

            RestoreSnapshot(MergeSnapshotsForResult(paths));
        }

        private FlowSnapshot EndNestedTransferScope(
            IOperation scope,
            FlowSnapshot snapshot)
        {
            FlowSnapshot result = CloneSnapshot(snapshot);
            foreach (KeyValuePair<ISymbol, TransferState> pair in result.Transfers
                .Where(pair => pair.Key is ILocalSymbol
                    && IsDeclaredWithin(pair.Key, scope.Syntax))
                .ToArray())
            {
                TransferState transfer = pair.Value;
                if (transfer.MustEnd
                    && !transfer.IsUsing
                    && transfer.Status is TransferStatus.Active or TransferStatus.Ambiguous)
                {
                    ReportOwnershipLifetime(
                        transfer,
                        transfer.Syntax);
                }

                result.Transfers.Remove(pair.Key);
            }

            return result;
        }

        private bool IsDeclaredWithin(
            ISymbol symbol,
            SyntaxNode scope)
        {
            foreach (SyntaxReference reference in symbol.DeclaringSyntaxReferences)
            {
                SyntaxNode declaration = reference.GetSyntax(
                    _context.CancellationToken);
                if (ReferenceEquals(
                        declaration.SyntaxTree,
                        scope.SyntaxTree)
                    && scope.Span.Contains(declaration.SpanStart))
                {
                    return true;
                }
            }

            return false;
        }

        public override void VisitPropertyReference(IPropertyReferenceOperation operation)
        {
            if (IsNullableMember(operation.Property, "HasValue")
                && IsNativeTransfer(operation.Instance?.Type))
            {
                // Presence of a nullable binding is not payload-use authority.
                base.VisitPropertyReference(operation);
                return;
            }
            if (IsNullableValueExtraction(operation) && IsNativeTransfer(operation.Type))
            {
                // Extraction preserves the binding's identity. Its outer payload
                // use, copy, destination or escape performs the ownership check.
                base.VisitPropertyReference(operation);
                return;
            }
            if (_symbols.IsStableOwnershipIdentity(operation.Property))
            {
                // Ended bindings retain immutable identity, but default/cleared
                // bindings have no control and conditional acquisitions need proof.
                if (IsNativeTransfer(operation.Instance?.Type)
                    && GetTransfer(Unwrap(operation.Instance)) is TransferState identity
                    && (identity.ConditionalPending || !identity.HasConstructedControl))
                {
                    CheckTransferActive(identity, operation.Syntax, operation.Property.Name);
                }
                // Still visit the receiver so nested calls/copies retain their checks.
                base.VisitPropertyReference(operation);
                return;
            }

            if (IsNativeTransfer(operation.Instance?.Type)
                && GetTransfer(Unwrap(operation.Instance)) is TransferState transfer)
            {
                CheckTransferActive(
                    transfer,
                    operation.Syntax,
                    operation.Property.Name);
            }

            if (IsNativeBuilder(operation.Instance?.Type)
                && GetBuilder(Unwrap(operation.Instance)) is TransferState builder)
            {
                CheckBuilderActive(
                    builder,
                    operation.Syntax,
                    operation.Property.Name);
            }

            if (IsNativeWorkspace(operation.Instance?.Type)
                && GetWorkspace(Unwrap(operation.Instance)) is TransferState workspace)
            {
                CheckWorkspaceActive(
                    workspace,
                    operation.Syntax,
                    operation.Property.Name);
            }

            if ((NativeSymbols.Is(operation.Instance?.Type, _symbols.Utf8Table)
                    || NativeSymbols.Is(operation.Instance?.Type, _symbols.NativeMap)
                    || NativeSymbols.Is(operation.Instance?.Type, _symbols.SharedRing))
                && !string.Equals(operation.Property.Name, "Id", StringComparison.Ordinal)
                && !string.Equals(operation.Property.Name, "IsDisposed", StringComparison.Ordinal)
                && !string.Equals(operation.Property.Name, "Name", StringComparison.Ordinal)
                && !string.Equals(operation.Property.Name, "IsProducer", StringComparison.Ordinal)
                && GetOwner(Unwrap(operation.Instance)) is OwnerState utf8Owner)
            {
                CheckOwnerActive(utf8Owner, operation.Syntax, operation.Property.IsIndexer ? "this[]" : operation.Property.Name);
            }

            HandleState? handle = GetHandle(Unwrap(operation.Instance));
            if (handle is not null)
            {
                CheckHandleUse(handle, operation.Syntax, operation.Property.Name);
            }

            base.VisitPropertyReference(operation);
        }

        public override void VisitArrayElementReference(IArrayElementReferenceOperation operation)
        {
            HandleState? handle = GetHandle(Unwrap(operation.ArrayReference));
            if (handle is not null)
            {
                CheckHandleUse(handle, operation.Syntax, "indexer");
            }

            base.VisitArrayElementReference(operation);
        }

        public override void VisitSimpleAssignment(ISimpleAssignmentOperation operation)
        {
            ProcessAssignment(GetTarget(operation.Target), operation.Target.Type, operation.Value);
            base.VisitSimpleAssignment(operation);
        }

        public override void VisitVariableDeclarator(IVariableDeclaratorOperation operation)
        {
            ProcessAssignment(new Target(operation.Symbol, operation.Syntax), operation.Symbol.Type, operation.Initializer?.Value);
            base.VisitVariableDeclarator(operation);
        }

        private void ProcessAssignment(Target target, ITypeSymbol? targetType, IOperation? rawValue)
        {
            IOperation? value = Unwrap(rawValue);
            if (IsDefaultHandleValue(value))
            {
                RegisterDefaultHandle(target, value!.Type!);
                return;
            }

            if (IsNativeTransfer(targetType))
            {
                ProcessTransferAssignment(target, value);
            }
            else if (IsNativeBuilder(targetType))
            {
                ProcessExclusiveOwnershipAssignment(target, value, OwnershipKind.Builder);
            }
            else if (IsNativeWorkspace(targetType))
            {
                ProcessExclusiveOwnershipAssignment(target, value, OwnershipKind.Workspace);
            }

            if (value is not null && value is not IObjectCreationOperation && !IsMappedFileFactory(value)
                && !IsHandleCreatingInvocation(value) && !IsPooledMoveInvocation(value))
            {
                if (IsHandleType(value.Type) && GetHandle(value) is HandleState handle)
                {
                    ReportHandleTransfer(handle, target);
                }
                else if (!TryRegisterSharedPoolLocal(target, value)
                    && IsOwnerType(value.Type)
                    && GetOwner(value) is OwnerState owner
                    && !SymbolEqualityComparer.Default.Equals(owner.Symbol, target.Symbol))
                {
                    ReportOwnerTransfer(owner, target);
                }
            }
        }

        private static string ArgumentDestination(IArgumentOperation operation, bool suppressDiagnostics) =>
            suppressDiagnostics
                ? string.Empty
                : operation.Parent is IInvocationOperation invocation
                    ? invocation.TargetMethod.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)
                    : "the call argument";

        public override void VisitArgument(IArgumentOperation operation)
        {
            if (operation.Parameter?.RefKind == RefKind.Out
                && operation.Parent is IInvocationOperation sharing && IsSharingTryAcquisition(sharing))
            {
                base.VisitArgument(operation);
                return;
            }
            IOperation? value = Unwrap(operation.Value);
            if (value is not null && IsNativeTransfer(value.Type))
            {
                if ((operation.Parent is not IInvocationOperation transferCall
                        || !IsTransferMoveInvocation(transferCall)
                        || operation.Parameter?.RefKind != RefKind.Ref)
                    && !IsTransferMoveInvocation(value)
                    && !IsTransferFactoryInvocation(value)
                    && GetTransfer(value) is TransferState transfer)
                {
                    ReportTransferCopy(
                        transfer,
                        operation.Syntax,
                        ArgumentDestination(operation, _suppressDiagnostics));
                }
            }

            if (value is not null
                && ((IsNativeBuilder(value.Type)
                        && !IsBuilderFactoryOperation(value)
                        && !IsCompositeBuilderBorrowArgument(operation))
                    || (IsNativeWorkspace(value.Type)
                        && !IsWorkspaceFactoryOperation(value)
                        && !IsWorkspaceBorrowArgument(operation))))
            {
                OwnershipKind kind = IsNativeBuilder(value.Type) ? OwnershipKind.Builder : OwnershipKind.Workspace;
                string destination = ArgumentDestination(operation, _suppressDiagnostics);
                if ((kind == OwnershipKind.Builder ? GetBuilder(value) : GetWorkspace(value)) is TransferState tracked)
                {
                    ReportTransferCopy(tracked, operation.Syntax, destination);
                }
                else
                {
                    ReportUnknownOwnershipCopy(kind, operation.Syntax, destination);
                }
            }

            if (value is not null && value is not IObjectCreationOperation && !IsMappedFileFactory(value))
            {
                if (operation.Parent is IInvocationOperation composite
                    && (IsNonRetainingCompositeLeaseOperation(composite)
                        || IsPooledMoveInvocation(composite) && operation.Parameter?.RefKind == RefKind.Ref
                        || IsPreparedTryAcquisition(composite) && operation.Parameter?.Ordinal == 2))
                {
                    base.VisitArgument(operation);
                    return;
                }

                if (IsHandleType(value.Type) && GetHandle(value) is HandleState handle)
                {
                    string callName = operation.Parent is IInvocationOperation invocation
                        ? invocation.TargetMethod.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)
                        : "an unknown call";
                    RecordGenerationLiveness(
                        handle,
                        GenerationLivenessKind.UnknownRetention,
                        handle.DisplayName + " -> " + callName);
                    Report(
                        handle.Owner.IsRegion
                            ? NativeAllocationDiagnosticDescriptors.LocalEscape
                            : NativeAllocationDiagnosticDescriptors.UnknownCall,
                        operation.Syntax,
                        handle.DisplayName,
                        callName);
                }
                else if (IsOwnerType(value.Type) && GetOwner(value) is OwnerState owner)
                {
                    if (operation.Parent is IObjectCreationOperation mapCreation
                        && NativeSymbols.Is(mapCreation.Type, _symbols.NativeMap))
                    {
                        CheckOwnerActive(owner, operation.Syntax, "new NativeMap");
                        base.VisitArgument(operation);
                        return;
                    }

                    if (operation.Parent is IInvocationOperation invocation
                        && (IsTransferFactoryInvocation(invocation)
                            || IsBuilderFactoryOperation(invocation)
                            || IsNativeObjectOwnerBorrowInvocation(invocation)
                            || operation.Parameter?.Ordinal == 0 && HasMarker(invocation.TargetMethod, _symbols.ReceiverBorrow)
                            || GetLifecycleEffect(invocation.TargetMethod, operation.Parameter) is not null
                            || IsNonRetainingOwnerParameter(
                                invocation.TargetMethod,
                                operation.Parameter)))
                    {
                        if (NativeSymbols.Is(invocation.TargetMethod.ContainingType, _symbols.NativeMapUtf8Ext)
                            && operation.Parameter?.Ordinal == 0)
                        {
                            CheckOwnerActive(owner, operation.Syntax, invocation.TargetMethod.Name);
                        }

                        base.VisitArgument(operation);
                        return;
                    }

                    Report(
                        NativeAllocationDiagnosticDescriptors.OwnerAlias,
                        operation.Syntax,
                        owner.DisplayName,
                        "the call argument");
                }
            }

            base.VisitArgument(operation);
        }

        public override void VisitReturn(IReturnOperation operation)
        {
            IOperation? value = Unwrap(operation.ReturnedValue);
            if (value is IInvocationOperation transferInvocation
                && IsTransferMoveInvocation(transferInvocation))
            {
                ProcessTransferMove(transferInvocation);
                _preprocessedTransferInvocations.Add(transferInvocation);
            }

            if (value is not null
                && IsNativeTransfer(value.Type)
                && !IsTransferMoveInvocation(value)
                && !IsTransferFactoryInvocation(value)
                && GetTransfer(value) is TransferState transfer)
            {
                ReportTransferCopy(
                    transfer,
                    operation.Syntax,
                    "the return value");
            }

            if (value is not null
                && ((IsNativeBuilder(value.Type) && !IsBuilderFactoryOperation(value))
                    || (IsNativeWorkspace(value.Type) && !IsWorkspaceFactoryOperation(value))))
            {
                OwnershipKind kind = IsNativeBuilder(value.Type) ? OwnershipKind.Builder : OwnershipKind.Workspace;
                if ((kind == OwnershipKind.Builder ? GetBuilder(value) : GetWorkspace(value)) is TransferState tracked)
                {
                    ReportTransferCopy(tracked, operation.Syntax, "the return value");
                }
                else
                {
                    ReportUnknownOwnershipCopy(kind, operation.Syntax, "the return value");
                }
            }

            if (value is not null && value is not IObjectCreationOperation && !IsMappedFileFactory(value))
            {
                if (IsHandleType(value.Type) && GetHandle(value) is HandleState handle)
                {
                    ReportHandleTransfer(handle, new Target(null, operation.Syntax));
                }
                else if (IsOwnerType(value.Type) && GetOwner(value) is OwnerState owner)
                {
                    ReportOwnerTransfer(owner, new Target(null, operation.Syntax));
                }
            }

            if (operation.Syntax is YieldStatementSyntax)
            {
                ReportActiveOwnershipAcrossBoundary(operation.Syntax);
            }
            else if (!_cfgMode && _finallyProtectionDepth == 0 && _finallyDepth == 0)
            {
                ReportActiveExit(operation.Syntax);
            }

            base.VisitReturn(operation);
        }

        public override void VisitThrow(IThrowOperation operation)
        {
            if (!_cfgMode && _finallyProtectionDepth == 0 && _finallyDepth == 0)
            {
                ReportActiveExit(operation.Syntax);
            }

            base.VisitThrow(operation);
        }

        public override void VisitAwait(IAwaitOperation operation)
        {
            ReportActiveOwnershipAcrossBoundary(operation.Syntax);
            base.VisitAwait(operation);
        }

        public override void VisitAnonymousFunction(IAnonymousFunctionOperation operation) =>
            VisitClosure(operation.Body);

        public override void VisitLocalFunction(ILocalFunctionOperation operation) =>
            VisitClosure(operation.Body);

        private void VisitClosure(IOperation? body)
        {
            _closureDepth++;
            try
            {
                Visit(body);
            }
            finally
            {
                _closureDepth--;
            }
        }

        public override void VisitLocalReference(ILocalReferenceOperation operation)
        {
            if (_closureDepth > 0)
            {
                if (IsCapturedLocal(
                    operation.Local,
                    operation.Syntax))
                {
                    _transfers.TryGetValue(
                        operation.Local,
                        out TransferState? transfer);
                    transfer ??= GetNativeOwnership(operation);
                    if (transfer is not null)
                    {
                        ReportTransferCopy(
                            transfer,
                            operation.Syntax,
                            "a closure");
                    }
                }

                if (_handles.TryGetValue(operation.Local, out HandleState? handle) && !handle.Returned)
                {
                    RecordGenerationLiveness(
                        handle,
                        GenerationLivenessKind.UnknownRetention,
                        handle.DisplayName + " -> a closure");
                    Report(
                        handle.Owner.IsRegion
                            ? NativeAllocationDiagnosticDescriptors.LocalEscape
                            : NativeAllocationDiagnosticDescriptors.PooledEscape,
                        operation.Syntax,
                        handle.DisplayName,
                        "a closure");
                }
                else if (_owners.TryGetValue(operation.Local, out OwnerState? owner) && !owner.IsField)
                {
                    owner.ScopedOwnerEligible = false;
                    Report(
                        NativeAllocationDiagnosticDescriptors.OwnerAlias,
                        operation.Syntax,
                        owner.DisplayName,
                        "a closure");
                }
            }
            else if (_isStandaloneClosureAnalysis
                && (IsNativeTransfer(operation.Type)
                    || IsNativeBuilder(operation.Type)
                    || IsNativeWorkspace(operation.Type))
                && IsCapturedLocal(
                    operation.Local,
                    operation.Syntax)
                && GetNativeOwnership(operation) is TransferState ownership)
            {
                ReportTransferCopy(
                    ownership,
                    operation.Syntax,
                    "a closure");
            }

            base.VisitLocalReference(operation);
        }

        private bool IsCapturedLocal(
            ILocalSymbol local,
            SyntaxNode referenceSyntax)
        {
            AnonymousFunctionExpressionSyntax? containingCallback = referenceSyntax
                .Ancestors()
                .OfType<AnonymousFunctionExpressionSyntax>()
                .FirstOrDefault();
            if (containingCallback is null)
            {
                return false;
            }

            SyntaxNode? declaration = local.DeclaringSyntaxReferences
                .FirstOrDefault()
                ?.GetSyntax(_context.CancellationToken);
            return declaration is null
                || !containingCallback.Span.Contains(declaration.SpanStart);
        }

        public override void VisitConversion(IConversionOperation operation)
        {
            IOperation? operand = Unwrap(operation.Operand);
            if (operand is not null
                && (IsNativeTransfer(operand.Type)
                    || IsNativeBuilder(operand.Type)
                    || IsNativeWorkspace(operand.Type))
                && !IsNativeTransfer(operation.Type)
                && !IsNativeBuilder(operation.Type)
                && !IsNativeWorkspace(operation.Type)
                && !IsNullComparisonConversion(operation)
                && !(IsNativeBuilder(operand.Type)
                    && operation.IsImplicit
                    && IsDirectUsingResourceConversion(
                        operation.Syntax))
                && !(IsNativeWorkspace(operand.Type)
                    && operation.IsImplicit
                    && IsDirectUsingResourceConversion(
                        operation.Syntax))
                )
            {
                string destination = operation.Type?.ToDisplayString(
                    SymbolDisplayFormat.MinimallyQualifiedFormat)
                    ?? "a converted value";
                if (GetNativeOwnership(operand) is TransferState transfer)
                {
                    ReportTransferCopy(
                        transfer,
                        operation.Syntax,
                        destination);
                }
                else if (IsNativeBuilder(operand.Type))
                {
                    ReportUnknownOwnershipCopy(OwnershipKind.Builder, operation.Syntax, destination);
                }
                else if (IsNativeWorkspace(operand.Type))
                {
                    ReportUnknownOwnershipCopy(OwnershipKind.Workspace, operation.Syntax, destination);
                }
            }

            if (operand is not null
                && (IsOwnerType(operand.Type) || NativeSymbols.Is(operand.Type, _symbols.MappedView))
                && operation.IsImplicit
                && IsDirectUsingResourceConversion(operation.Syntax))
            {
                base.VisitConversion(operation);
                return;
            }

            if (operand is not null && IsHandleType(operand.Type) && !IsHandleType(operation.Type))
            {
                if (GetHandle(operand) is HandleState handle)
                {
                    RecordGenerationLiveness(
                        handle,
                        GenerationLivenessKind.AliasOrEscape,
                        handle.DisplayName + " -> " + (operation.Type?.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat) ?? "a converted value"));
                    Report(
                        handle.Owner.IsRegion
                            ? NativeAllocationDiagnosticDescriptors.LocalEscape
                            : NativeAllocationDiagnosticDescriptors.PooledEscape,
                        operation.Syntax,
                        handle.DisplayName,
                        operation.Type?.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat) ?? "a converted value");
                }
            }
            else if (operand is not null && IsOwnerType(operand.Type) && !IsOwnerType(operation.Type))
            {
                if (GetOwner(operand) is OwnerState owner)
                {
                    ReportOwnerTransfer(owner, new Target(null, operation.Syntax));
                }
            }

            base.VisitConversion(operation);
        }

        private static bool IsNullComparisonConversion(
            IConversionOperation operation)
        {
            if (operation.Parent is not IBinaryOperation binary
                || binary.OperatorMethod is not null
                || binary.OperatorKind is not (
                    BinaryOperatorKind.Equals
                    or BinaryOperatorKind.NotEquals))
            {
                return false;
            }

            IOperation other = ReferenceEquals(binary.LeftOperand, operation)
                ? binary.RightOperand
                : binary.LeftOperand;
            IOperation? unwrapped = Unwrap(other);
            return unwrapped is not null
                && IsNullValue(unwrapped);
        }

        private static bool IsDirectUsingResourceConversion(SyntaxNode syntax)
        {
            return syntax.AncestorsAndSelf()
                .OfType<UsingStatementSyntax>()
                .Any(statement =>
                    statement.Declaration?.Span.Contains(syntax.Span) == true
                    || statement.Expression?.Span.Contains(syntax.Span) == true)
                || syntax.AncestorsAndSelf()
                    .OfType<LocalDeclarationStatementSyntax>()
                    .Any(statement => statement.UsingKeyword.IsKind(SyntaxKind.UsingKeyword)
                        && statement.Declaration.Span.Contains(syntax.Span));
        }

        public override void VisitTuple(ITupleOperation operation)
        {
            ReportCollectionElementCopies(operation.Elements, operation.Syntax, "a tuple");
            base.VisitTuple(operation);
        }

        public override void VisitArrayInitializer(IArrayInitializerOperation operation)
        {
            ReportCollectionElementCopies(operation.ElementValues, operation.Syntax, "an array");
            base.VisitArrayInitializer(operation);
        }

        private void ReportCollectionElementCopies(
            ImmutableArray<IOperation> elements,
            SyntaxNode syntax,
            string containerName)
        {
            foreach (IOperation element in elements)
            {
                if (IsNativeTransfer(element.Type)
                    || IsNativeBuilder(element.Type)
                    || IsNativeWorkspace(element.Type))
                {
                    if (GetNativeOwnership(Unwrap(element)) is TransferState transfer)
                    {
                        ReportTransferCopy(transfer, syntax, containerName);
                    }
                    else if (IsNativeBuilder(element.Type))
                    {
                        ReportUnknownOwnershipCopy(OwnershipKind.Builder, syntax, containerName);
                    }
                    else if (IsNativeWorkspace(element.Type))
                    {
                        ReportUnknownOwnershipCopy(OwnershipKind.Workspace, syntax, containerName);
                    }
                }
                else if (IsHandleType(element.Type) && GetHandle(Unwrap(element)) is HandleState handle)
                {
                    ReportHandleTransfer(handle, new Target(null, syntax));
                }
                else if (IsOwnerType(element.Type) && GetOwner(Unwrap(element)) is OwnerState owner)
                {
                    ReportOwnerTransfer(owner, new Target(null, syntax));
                }
            }
        }

        public override void VisitCollectionExpression(ICollectionExpressionOperation operation)
        {
            foreach (IOperation element in operation.Elements)
            {
                IOperation? value = Unwrap(element);
                if (GetNativeOwnership(value) is TransferState ownership)
                {
                    ReportTransferCopy(ownership, operation.Syntax, "collection storage");
                }
                else if (value is not null && IsHandleType(value.Type) && GetHandle(value) is HandleState handle)
                {
                    ReportHandleTransfer(handle, new Target(null, operation.Syntax));
                }
                else if (value is not null && IsOwnerType(value.Type) && GetOwner(value) is OwnerState owner)
                {
                    ReportOwnerTransfer(owner, new Target(null, operation.Syntax));
                }
            }
            base.VisitCollectionExpression(operation);
        }

        public override void VisitDeconstructionAssignment(IDeconstructionAssignmentOperation operation)
        {
            foreach (IOperation value in operation.Value is ITupleOperation tuple
                ? tuple.Elements
                : [operation.Value])
            {
                if (IsHandleType(value.Type) && GetHandle(Unwrap(value)) is HandleState handle)
                {
                    ReportHandleTransfer(
                        handle,
                        new Target(null, operation.Syntax));
                }
            }

            base.VisitDeconstructionAssignment(operation);
        }

        private void ProcessTransferInvocation(
            IInvocationOperation operation)
        {
            IOperation? instance = GetTransferInvocationInstance(operation);
            TransferState? transfer = GetTransfer(instance);
            if (transfer is null)
            {
                return;
            }

            if ((NativeSymbols.Is(operation.TargetMethod.ContainingType, _symbols.Shared)
                    || NativeSymbols.Is(operation.TargetMethod.ContainingType, _symbols.Weak)
                    || NativeSymbols.Is(operation.TargetMethod.ContainingType, _symbols.Reservation)
                    || NativeSymbols.Is(operation.TargetMethod.ContainingType, _symbols.LayoutOwner)
                    || NativeSymbols.Is(operation.TargetMethod.ContainingType, _symbols.LayoutReservation)
                    || NativeSymbols.Is(operation.TargetMethod.ContainingType, _symbols.Transfer))
                && operation.TargetMethod.Name is "CaptureSnapshot" or "TryCompletePayloadReturn")
            {
                if (transfer.ConditionalPending || !transfer.HasConstructedControl)
                    CheckTransferActive(transfer, operation.Syntax, operation.TargetMethod.Name);
                return;
            }

            if (string.Equals(operation.TargetMethod.Name, "Dispose", StringComparison.Ordinal) && IsConditionalTransferCleanup(operation, transfer))
            {
                if (_cfgMode)
                {
                    if (transfer.Status == TransferStatus.Active)
                        MarkTransferIdentity(transfer.OwnershipIdentity, TransferStatus.Disposed);
                    else if (transfer.Status == TransferStatus.Ambiguous || transfer.MayBePresentWithoutAuthority)
                        CheckTransferActive(transfer, operation.Syntax, operation.TargetMethod.Name);
                    return;
                }

                if (transfer.Status == TransferStatus.Disposed)
                {
                    CheckTransferActive(
                        transfer,
                        operation.Syntax,
                        operation.TargetMethod.Name);
                    return;
                }

                MarkTransferIdentity(
                    transfer.OwnershipIdentity,
                    TransferStatus.Disposed);
                return;
            }

            if (!CheckTransferActive(
                    transfer,
                    operation.Syntax,
                    operation.TargetMethod.Name))
            {
                return;
            }

            if (operation.TargetMethod.Name is "Access" or "Read")
            {
                ReportTransferViewEscapes(operation);
                return;
            }

            if (IsSharingTryAcquisition(operation))
            {
                RegisterConditionalTransferOutputs(operation);
            }

            if (string.Equals(operation.TargetMethod.Name, "Dispose", StringComparison.Ordinal))
            {
                MarkTransferIdentity(
                    transfer.OwnershipIdentity,
                    TransferStatus.Disposed);
            }
        }

        private void RegisterConditionalTransferOutputs(IInvocationOperation operation)
        {
            foreach (IArgumentOperation argument in operation.Arguments)
            {
                if (argument.Parameter?.RefKind != RefKind.Out || !IsNativeTransfer(argument.Parameter.Type)) continue;
                ISymbol? symbol = GetPreparedOutSymbol(argument.Value);
                if (IsApplicationTryAcquisition(operation) && symbol is not ILocalSymbol)
                {
                    Report(NativeAllocationDiagnosticDescriptors.TransferAcquisitionEscape,
                        argument.Syntax, operation.TargetMethod.Name);
                    continue;
                }
                if (symbol is null) continue;
                Target target = new(symbol, argument.Syntax);
                RegisterTransferDestination(target, operation.Syntax, mustEnd: symbol is ILocalSymbol, isUsing: false);
                _transfers[symbol].ConditionalPending = true;
            }
        }

        private IOperation? GetTransferInvocationInstance(
            IInvocationOperation operation)
        {
            IOperation? instance = Unwrap(operation.Instance);
            if (instance is not IConditionalAccessInstanceOperation
                && instance is not IFlowCaptureReferenceOperation)
            {
                return instance;
            }

            for (IOperation? current = operation.Parent;
                current is not null;
                current = current.Parent)
            {
                if (current is IConditionalAccessOperation conditional)
                {
                    return Unwrap(conditional.Operation);
                }
            }

            ConditionalAccessExpressionSyntax? syntax = operation.Syntax
                .AncestorsAndSelf()
                .OfType<ConditionalAccessExpressionSyntax>()
                .FirstOrDefault();
            if (syntax is not null)
            {
                SemanticModel model = _context.Compilation.GetSemanticModel(
                    syntax.SyntaxTree);
                return Unwrap(model.GetOperation(
                    syntax.Expression,
                    _context.CancellationToken));
            }

            return instance;
        }

        private bool IsConditionalTransferCleanup(
            IInvocationOperation operation,
            TransferState transfer)
        {
            if (!string.Equals(operation.TargetMethod.Name, "Dispose", StringComparison.Ordinal))
            {
                return false;
            }

            for (IOperation? current = operation.Parent;
                current is not null;
                current = current.Parent)
            {
                if (current is IConditionalAccessOperation conditional
                    && SymbolEqualityComparer.Default.Equals(
                        GetSymbol(Unwrap(conditional.Operation)),
                        transfer.Symbol))
                {
                    return true;
                }
            }

            ConditionalAccessExpressionSyntax? conditionalSyntax = operation.Syntax
                .AncestorsAndSelf()
                .OfType<ConditionalAccessExpressionSyntax>()
                .FirstOrDefault();
            if (conditionalSyntax is not null
                && ExpressionReferencesSymbol(
                    conditionalSyntax.Expression,
                    transfer.Symbol))
            {
                return true;
            }

            return operation.Syntax.Ancestors()
                .OfType<IfStatementSyntax>()
                .Any(statement => statement.Statement.Span.Contains(
                        operation.Syntax.Span)
                    && ConditionProvesNotNull(
                        statement.Condition,
                        transfer.Symbol));
        }

        private bool ConditionProvesNotNull(
            ExpressionSyntax condition,
            ISymbol? transferSymbol)
        {
            if (transferSymbol is null)
            {
                return false;
            }

            SemanticModel model = _context.Compilation.GetSemanticModel(condition.SyntaxTree);
            if (Unwrap(model.GetOperation(condition, _context.CancellationToken)) is IPropertyReferenceOperation property
                && IsNullableMember(property.Property, "HasValue")
                && SymbolEqualityComparer.Default.Equals(GetSymbol(Unwrap(property.Instance)), transferSymbol))
            {
                return true;
            }

            if (condition is BinaryExpressionSyntax binary
                && binary.IsKind(SyntaxKind.NotEqualsExpression))
            {
                return IsNullLiteral(binary.Left)
                        && ExpressionReferencesSymbol(
                            binary.Right,
                            transferSymbol)
                    || IsNullLiteral(binary.Right)
                        && ExpressionReferencesSymbol(
                            binary.Left,
                            transferSymbol);
            }

            return condition is IsPatternExpressionSyntax
            {
                Expression: { } expression,
                Pattern: UnaryPatternSyntax
                {
                    Pattern: ConstantPatternSyntax
                    {
                        Expression: LiteralExpressionSyntax literal
                    }
                } pattern
            }
                && pattern.IsKind(SyntaxKind.NotPattern)
                && literal.IsKind(SyntaxKind.NullLiteralExpression)
                && ExpressionReferencesSymbol(
                    expression,
                    transferSymbol);
        }

        private static bool IsNullLiteral(ExpressionSyntax expression) =>
            expression.IsKind(SyntaxKind.NullLiteralExpression);

        private bool ExpressionReferencesSymbol(
            ExpressionSyntax expression,
            ISymbol symbol)
        {
            SemanticModel model = _context.Compilation.GetSemanticModel(
                expression.SyntaxTree);
            return SymbolEqualityComparer.Default.Equals(
                model.GetSymbolInfo(
                    expression,
                    _context.CancellationToken).Symbol,
                symbol);
        }

        private void ProcessBuilderInvocation(
            IInvocationOperation operation)
        {
            IOperation? instance = Unwrap(operation.Instance);
            TransferState? builder = GetBuilder(instance);
            if (builder is null)
            {
                return;
            }

            if (operation.TargetMethod.Name is "GetStatistics" or "CaptureDiagnosticSnapshot"
                && builder.HasConstructedControl && !builder.ConditionalPending
                && builder.Status != TransferStatus.Ambiguous)
            {
                return;
            }

            if (string.Equals(operation.TargetMethod.Name, "Complete", StringComparison.Ordinal))
            {
                if (builder.Status != TransferStatus.Active)
                {
                    Report(
                        NativeAllocationDiagnosticDescriptors.InvalidBuilderCompletion,
                        operation.Syntax,
                        builder.DisplayName,
                        DescribeTransferStatus(builder.Status));
                    return;
                }

                if (!HasSafeBuilderCompletionDestination(operation))
                {
                    Report(
                        NativeAllocationDiagnosticDescriptors.BuilderCompletionEscape,
                        operation.Syntax,
                        builder.DisplayName);
                }

                MarkTransferIdentity(
                    builder.OwnershipIdentity,
                    TransferStatus.Moved);
                return;
            }

            if (operation.IsImplicit
                && string.Equals(operation.TargetMethod.Name, "Dispose", StringComparison.Ordinal) && builder.Status is TransferStatus.Moved or TransferStatus.Disposed)
            {
                return;
            }

            if (!CheckBuilderActive(
                builder,
                operation.Syntax,
                operation.TargetMethod.Name))
            {
                return;
            }

            if (TryGetCompositeBuilderBorrow(
                    operation,
                    out TransferState second)
                && !CheckBuilderActive(
                    second,
                    operation.Syntax,
                    operation.TargetMethod.Name))
            {
                return;
            }

            if (string.Equals(operation.TargetMethod.Name, "Dispose", StringComparison.Ordinal))
            {
                MarkTransferIdentity(
                    builder.OwnershipIdentity,
                    TransferStatus.Disposed);
            }
        }

        private void ProcessWorkspaceInvocation(
            IInvocationOperation operation)
        {
            IOperation? instance = Unwrap(operation.Instance);
            TransferState? workspace = GetWorkspace(instance);
            if (workspace is null)
            {
                return;
            }

            if (operation.TargetMethod.Name is "GetStatistics" or "CaptureDiagnosticSnapshot"
                && workspace.HasConstructedControl && !workspace.ConditionalPending
                && workspace.Status != TransferStatus.Ambiguous)
            {
                return;
            }

            if (operation.IsImplicit
                && string.Equals(operation.TargetMethod.Name, "Dispose", StringComparison.Ordinal) && workspace.Status == TransferStatus.Disposed)
            {
                return;
            }

            if (!CheckWorkspaceActive(
                    workspace,
                    operation.Syntax,
                    operation.TargetMethod.Name))
            {
                return;
            }

            if (string.Equals(operation.TargetMethod.Name, "Dispose", StringComparison.Ordinal))
            {
                MarkTransferIdentity(
                    workspace.OwnershipIdentity,
                    TransferStatus.Disposed);
            }
        }

        private void RegisterBuilderFactory(
            IOperation operation,
            string operationName)
        {
            Target target = FindTarget(operation);
            if (target.Symbol is not ILocalSymbol
                || !IsNativeBuilder(GetSymbolType(target.Symbol)))
            {
                Report(
                    NativeAllocationDiagnosticDescriptors.BuilderAcquisitionEscape,
                    operation.Syntax,
                    operationName);
                return;
            }

            ReportActiveTransferOverwrite(target);
            _transfers[target.Symbol] = TransferState.Create(
                target.Symbol,
                operation.Syntax,
                TransferStatus.Active,
                mustEnd: true,
                isUsing: IsUsingSyntax(
                    operation.Syntax,
                    target.Symbol),
                OwnershipKind.Builder);
        }

        private void RegisterWorkspaceFactory(
            IOperation operation,
            string operationName)
        {
            Target target = FindTarget(operation);
            if (target.Symbol is IFieldSymbol field
                && IsProvenWorkspaceOwnerField(field))
            {
                _transfers[target.Symbol] = TransferState.Create(
                    target.Symbol,
                    operation.Syntax,
                    TransferStatus.Active,
                    mustEnd: false,
                    isUsing: false,
                    OwnershipKind.Workspace);
                return;
            }

            if (target.Symbol is not ILocalSymbol
                || !IsNativeWorkspace(GetSymbolType(target.Symbol)))
            {
                Report(
                    NativeAllocationDiagnosticDescriptors.WorkspaceAcquisitionEscape,
                    operation.Syntax,
                    operationName);
                return;
            }

            ReportActiveTransferOverwrite(target);
            _transfers[target.Symbol] = TransferState.Create(
                target.Symbol,
                operation.Syntax,
                TransferStatus.Active,
                mustEnd: true,
                isUsing: IsUsingSyntax(
                    operation.Syntax,
                    target.Symbol),
                OwnershipKind.Workspace);
        }

        private void ProcessExclusiveOwnershipAssignment(
            Target target,
            IOperation? value,
            OwnershipKind kind)
        {
            bool isBuilder = kind == OwnershipKind.Builder;
            bool IsKindType(ITypeSymbol? type) => isBuilder ? IsNativeBuilder(type) : IsNativeWorkspace(type);
            bool IsKindFactory(IOperation candidate) => isBuilder ? IsBuilderFactoryOperation(candidate) : IsWorkspaceFactoryOperation(candidate);
            TransferState? GetKindState(IOperation candidate) => isBuilder ? GetBuilder(candidate) : GetWorkspace(candidate);

            if (target.Symbol is null)
            {
                if (value is not null && IsKindType(value.Type) && !IsKindFactory(value))
                {
                    if (GetKindState(value) is TransferState discarded)
                    {
                        ReportTransferCopy(discarded, target.Syntax, "a discarded value");
                    }
                    else
                    {
                        ReportUnknownOwnershipCopy(kind, target.Syntax, "a discarded value");
                    }
                }

                return;
            }

            if (value is null || IsNullValue(value))
            {
                ReportActiveTransferOverwrite(target);
                _transfers[target.Symbol] = TransferState.Create(
                    target.Symbol,
                    target.Syntax,
                    TransferStatus.Unowned,
                    mustEnd: false,
                    isUsing: false,
                    kind);
                return;
            }

            if (IsKindFactory(value) || !IsKindType(value.Type))
            {
                return;
            }

            TransferState? source = GetKindState(value);
            if (source is null)
            {
                ReportActiveTransferOverwrite(target);
                ReportUnknownOwnershipCopy(kind, target.Syntax, target.Symbol.Name);
                _transfers[target.Symbol] = TransferState.Create(
                    target.Symbol,
                    target.Syntax,
                    TransferStatus.Ambiguous,
                    mustEnd: target.Symbol is ILocalSymbol,
                    isUsing: IsUsingSyntax(target.Syntax, target.Symbol),
                    kind);
                return;
            }

            if (SymbolEqualityComparer.Default.Equals(source.Symbol, target.Symbol))
            {
                return;
            }

            ReportActiveTransferOverwrite(target);
            ReportTransferCopy(source, target.Syntax, target.Symbol.Name);
            _transfers[target.Symbol] = source.CloneFor(
                target.Symbol,
                mustEnd: target.Symbol is ILocalSymbol,
                isUsing: IsUsingSyntax(target.Syntax, target.Symbol),
                target.Syntax);
        }

        private bool HasSafeBuilderCompletionDestination(
            IInvocationOperation completion)
        {
            Target target = FindTarget(completion);
            if (target.Symbol is ILocalSymbol)
            {
                return IsNativeTransfer(
                    GetSymbolType(target.Symbol));
            }

            if (target.Symbol is IFieldSymbol field)
            {
                return IsNativeTransfer(field.Type)
                    && HasFieldDisposalPath(field);
            }

            if (target.Symbol is not null)
            {
                return false;
            }

            return IsSafeTransferEscape(completion);
        }

        private void ProcessTransferMove(
            IInvocationOperation operation)
        {
            IArgumentOperation? sourceArgument = operation.Arguments
                .FirstOrDefault(argument => argument.Parameter?.RefKind == RefKind.Ref);
            IOperation? sourceOperation = Unwrap(sourceArgument?.Value);
            TransferState? source = GetTransfer(sourceOperation);
            if (source is null)
            {
                Report(
                    NativeAllocationDiagnosticDescriptors.InvalidTransferMove,
                    operation.Syntax,
                    sourceOperation?.Syntax.ToString() ?? "the source",
                    "unknown");
                return;
            }

            if (source.IsUsing)
            {
                Report(
                    NativeAllocationDiagnosticDescriptors.InvalidTransferMove,
                    operation.Syntax,
                    source.DisplayName,
                    "bound to automatic disposal");
                return;
            }

            if (source.Status != TransferStatus.Active)
            {
                Report(
                    NativeAllocationDiagnosticDescriptors.InvalidTransferMove,
                    operation.Syntax,
                    source.DisplayName,
                    DescribeTransferStatus(source.Status));
                return;
            }

            MarkTransferIdentity(
                source.OwnershipIdentity,
                TransferStatus.Moved);
            // The ref source is actually cleared; independent stale value aliases
            // still have their old CLR control, but this nullable variable does not.
            source.HasConstructedControl = false;
            Target target = FindTarget(operation);
            if (target.Symbol is not null)
            {
                if (!IsNativeTransfer(GetSymbolType(target.Symbol)))
                {
                    Report(
                        NativeAllocationDiagnosticDescriptors.TransferLifetime,
                        operation.Syntax,
                        "the moved destination");
                    return;
                }

                RegisterTransferDestination(
                    target,
                    operation.Syntax,
                    mustEnd: target.Symbol is ILocalSymbol,
                    isUsing: IsUsingSyntax(operation.Syntax, target.Symbol));
                return;
            }

            if (!IsSafeTransferEscape(operation))
            {
                Report(
                    NativeAllocationDiagnosticDescriptors.TransferLifetime,
                    operation.Syntax,
                    "the moved destination");
            }
        }

        private void RegisterTransferFactory(
            IInvocationOperation operation)
        {
            if (NativeSymbols.Is(operation.TargetMethod.ContainingType, _symbols.LayoutOwner))
                ProcessTransferInvocation(operation);
            Target target = FindTarget(operation);
            if (target.Symbol is not ILocalSymbol)
            {
                Report(
                    NativeAllocationDiagnosticDescriptors.TransferAcquisitionEscape,
                    operation.Syntax,
                    operation.TargetMethod.Name);
                return;
            }

            RegisterTransferDestination(
                target,
                operation.Syntax,
                mustEnd: true,
                isUsing: IsUsingSyntax(operation.Syntax, target.Symbol));
        }

        private void ProcessTransferAssignment(
            Target target,
            IOperation? value)
        {
            if (target.Symbol is null)
            {
                if (value is not null
                    && IsNativeTransfer(value.Type)
                    && !IsTransferMoveInvocation(value)
                    && !IsTransferFactoryInvocation(value)
                    && GetTransfer(value) is TransferState discarded)
                {
                    ReportTransferCopy(
                        discarded,
                        target.Syntax,
                        "a discarded value");
                }

                return;
            }

            if (value is null || IsNullValue(value)
                || value is IDefaultValueOperation && IsNativeTransfer(value.Type)
                || value is IObjectCreationOperation creation && IsNativeTransfer(creation.Type) && creation.Arguments.Length == 0)
            {
                ReportActiveTransferOverwrite(target);
                TransferState unowned = TransferState.Create(
                    target.Symbol,
                    target.Syntax,
                    TransferStatus.Unowned,
                    mustEnd: false,
                    isUsing: false);
                unowned.MayBePresentWithoutAuthority = value is not null && !IsNullValue(value)
                    && value.Type is not INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T };
                _transfers[target.Symbol] = unowned;
                return;
            }

            if (IsTransferMoveInvocation(value)
                || IsTransferFactoryInvocation(value))
            {
                return;
            }

            if (IsNativeTransfer(value.Type)
                && GetTransfer(value) is TransferState source)
            {
                if (SymbolEqualityComparer.Default.Equals(
                    source.Symbol,
                    target.Symbol))
                {
                    return;
                }

                ReportActiveTransferOverwrite(target);
                if (CheckTransferActive(
                    source,
                    target.Syntax,
                    "copy"))
                {
                    Report(
                        NativeAllocationDiagnosticDescriptors.TransferAlias,
                        target.Syntax,
                        source.DisplayName,
                        target.Symbol.Name);
                }

                _transfers[target.Symbol] = source.CloneFor(
                    target.Symbol,
                    mustEnd: target.Symbol is ILocalSymbol,
                    isUsing: IsUsingSyntax(target.Syntax, target.Symbol),
                    target.Syntax);
                return;
            }

            if (IsNativeTransfer(GetSymbolType(target.Symbol)))
            {
                RegisterTransferDestination(
                    target,
                    value.Syntax,
                    mustEnd: target.Symbol is ILocalSymbol,
                    isUsing: IsUsingSyntax(value.Syntax, target.Symbol));
            }
        }

        private void RegisterTransferDestination(
            Target target,
            SyntaxNode origin,
            bool mustEnd,
            bool isUsing)
        {
            if (target.Symbol is null)
            {
                return;
            }

            ReportActiveTransferOverwrite(target);
            _transfers[target.Symbol] = TransferState.Create(
                target.Symbol,
                origin,
                TransferStatus.Active,
                mustEnd,
                isUsing);
        }

        private void ReportActiveTransferOverwrite(Target target)
        {
            if (target.Symbol is null
                || !_transfers.TryGetValue(
                    target.Symbol,
                    out TransferState? previous)
                || previous.Status != TransferStatus.Active)
            {
                return;
            }

            ReportOwnershipLifetime(
                previous,
                target.Syntax);
        }

        private TransferState? GetTransfer(IOperation? operation)
        {
            if (operation is null || !IsNativeTransfer(operation.Type))
            {
                return null;
            }

            ISymbol? symbol = GetSymbol(operation);
            if (symbol is null)
            {
                return null;
            }

            if (_transfers.TryGetValue(
                symbol,
                out TransferState? existing))
            {
                return existing.Kind == OwnershipKind.Transfer
                    ? existing
                    : null;
            }

            TransferState external = TransferState.CreateExternal(
                symbol,
                operation.Syntax);
            _transfers.Add(symbol, external);
            return external;
        }

        private TransferState? GetBuilder(IOperation? operation)
        {
            if (operation is null || !IsNativeBuilder(operation.Type))
            {
                return null;
            }

            ISymbol? symbol = GetSymbol(operation);
            if (symbol is null)
            {
                return null;
            }

            if (_transfers.TryGetValue(
                symbol,
                out TransferState? existing))
            {
                return existing.Kind == OwnershipKind.Builder
                    ? existing
                    : null;
            }

            TransferState external = TransferState.CreateExternal(
                symbol,
                operation.Syntax,
                OwnershipKind.Builder);
            _transfers.Add(symbol, external);
            if (symbol is not ILocalSymbol)
            {
                Report(
                    NativeAllocationDiagnosticDescriptors.BuilderAlias,
                    operation.Syntax,
                    symbol.Name,
                    "a nonlocal binding");
            }

            return external;
        }

        private TransferState? GetWorkspace(IOperation? operation)
        {
            if (operation is null || !IsNativeWorkspace(operation.Type))
            {
                return null;
            }

            ISymbol? symbol = GetSymbol(operation);
            if (symbol is null)
            {
                return null;
            }

            if (_transfers.TryGetValue(
                symbol,
                out TransferState? existing))
            {
                ReportCapturedWorkspaceField(
                    operation,
                    symbol,
                    existing);
                return existing.Kind is OwnershipKind.Workspace
                    or OwnershipKind.WorkspaceBorrow
                        ? existing
                        : null;
            }

            TransferState external = TransferState.CreateExternal(
                symbol,
                operation.Syntax,
                OwnershipKind.Workspace);
            _transfers.Add(symbol, external);
            ReportCapturedWorkspaceField(
                operation,
                symbol,
                external);
            if (symbol is not ILocalSymbol
                && (symbol is not IFieldSymbol field
                    || !IsProvenWorkspaceOwnerField(field)))
            {
                Report(
                    NativeAllocationDiagnosticDescriptors.WorkspaceAlias,
                    operation.Syntax,
                    symbol.Name,
                    "a nonlocal binding");
            }

            return external;
        }

        private void ReportCapturedWorkspaceField(
            IOperation operation,
            ISymbol symbol,
            TransferState workspace)
        {
            if (symbol is not IFieldSymbol field
                || !IsProvenWorkspaceOwnerField(field)
                || !operation.Syntax.Ancestors().Any(candidate =>
                    candidate is AnonymousFunctionExpressionSyntax
                        or LocalFunctionStatementSyntax))
            {
                return;
            }

            ReportTransferCopy(
                workspace,
                operation.Syntax,
                "a callback capture");
        }

        private bool IsProvenWorkspaceOwnerField(IFieldSymbol field) =>
            _symbols.ProvenWorkspaceFields.GetOrAdd(field, candidate => IsProvenWorkspaceOwnerFieldCore((IFieldSymbol)candidate));

        private bool IsProvenWorkspaceOwnerFieldCore(
            IFieldSymbol field)
        {
            if (field.IsStatic
                || !field.IsReadOnly
                || field.DeclaredAccessibility
                    != Accessibility.Private
                || !IsNativeWorkspace(field.Type)
                || field.ContainingType.TypeKind != TypeKind.Class
                || !field.ContainingType.IsSealed
                || field.ContainingType.DeclaringSyntaxReferences.Length != 1
                || !field.ContainingType.AllInterfaces.Any(candidate =>
                    candidate.SpecialType
                        == SpecialType.System_IDisposable)
                || field.DeclaringSyntaxReferences.Length != 1
                || field.DeclaringSyntaxReferences[0].GetSyntax()
                    is not VariableDeclaratorSyntax variable
                || variable.Initializer is null)
            {
                return false;
            }

            SemanticModel fieldModel = _context.Compilation
                .GetSemanticModel(variable.SyntaxTree);
            if (fieldModel.GetOperation(
                    variable.Initializer.Value,
                    _context.CancellationToken)
                    is not IObjectCreationOperation creation
                || !IsNativeWorkspace(creation.Type))
            {
                return false;
            }

            IMethodSymbol[] disposals = field.ContainingType
                .GetMembers("Dispose")
                .OfType<IMethodSymbol>()
                .Where(method =>
                    !method.IsStatic
                    && !method.IsAsync
                    && method.ReturnsVoid
                    && method.Parameters.Length == 0
                    && method.DeclaringSyntaxReferences.Length == 1)
                .ToArray();
            if (disposals.Length != 1)
            {
                return false;
            }

            IMethodSymbol disposal = disposals[0];
            SyntaxNode syntax = disposal.DeclaringSyntaxReferences[0]
                .GetSyntax();
            SyntaxNode? body = syntax is MethodDeclarationSyntax declaration
                ? (SyntaxNode?)declaration.Body
                    ?? declaration.ExpressionBody?.Expression
                : null;
            if (body is null)
            {
                return false;
            }

            SemanticModel model = _context.Compilation.GetSemanticModel(
                body.SyntaxTree);
            if (model.GetOperation(
                    body,
                    _context.CancellationToken)
                    is not { } operation)
            {
                return false;
            }

            IInvocationOperation[] releases = operation
                .DescendantsAndSelf()
                .OfType<IInvocationOperation>()
                .Where(invocation => string.Equals(invocation.TargetMethod.Name, "Dispose", StringComparison.Ordinal) && GetSymbol(Unwrap(invocation.Instance))
                        is IFieldSymbol candidate
                    && SymbolEqualityComparer.Default.Equals(
                        candidate,
                        field)
                    && !HasNestedFunctionAncestor(
                        invocation,
                        operation))
                .ToArray();
            return releases.Length == 1
                && IsDirectFirstDisposalStatement(
                    syntax,
                    releases[0].Syntax);
        }

        private static bool HasNestedFunctionAncestor(
            IOperation operation,
            IOperation boundary)
        {
            for (IOperation? current = operation.Parent;
                current is not null
                    && !ReferenceEquals(current, boundary);
                current = current.Parent)
            {
                if (current is IAnonymousFunctionOperation
                    or ILocalFunctionOperation)
                {
                    return true;
                }
            }

            return false;
        }

        private static bool IsDirectFirstDisposalStatement(
            SyntaxNode methodSyntax,
            SyntaxNode invocationSyntax)
        {
            if (methodSyntax is not MethodDeclarationSyntax method)
            {
                return false;
            }

            if (method.ExpressionBody is not null)
            {
                return method.ExpressionBody.Expression.Span
                    .Contains(invocationSyntax.Span);
            }

            StatementSyntax? statement = invocationSyntax
                .AncestorsAndSelf()
                .OfType<StatementSyntax>()
                .FirstOrDefault();
            return method.Body is { Statements.Count: > 0 } body
                && ReferenceEquals(statement, body.Statements[0])
                && statement is ExpressionStatementSyntax;
        }

        private TransferState? GetNativeOwnership(
            IOperation? operation) =>
            IsNativeBuilder(operation?.Type)
                ? GetBuilder(operation)
                : IsNativeWorkspace(operation?.Type)
                    ? GetWorkspace(operation)
                    : GetTransfer(operation);

        private bool CheckTransferActive(
            TransferState transfer,
            SyntaxNode syntax,
            string operation)
        {
            if (transfer.ConditionalPending)
            {
                Report(NativeAllocationDiagnosticDescriptors.PreparedAcquisitionGuard, syntax,
                    transfer.DisplayName, operation);
                return false;
            }
            if (transfer.Status == TransferStatus.Active)
            {
                return true;
            }

            Report(
                NativeAllocationDiagnosticDescriptors.InactiveTransferUse,
                syntax,
                transfer.DisplayName,
                operation,
                DescribeTransferStatus(transfer.Status));
            return false;
        }

        private bool CheckBuilderActive(
            TransferState builder,
            SyntaxNode syntax,
            string operation)
        {
            if (builder.Status == TransferStatus.Active)
            {
                return true;
            }

            Report(
                NativeAllocationDiagnosticDescriptors.InactiveBuilderUse,
                syntax,
                builder.DisplayName,
                operation,
                DescribeTransferStatus(builder.Status));
            return false;
        }

        private bool CheckWorkspaceActive(
            TransferState workspace,
            SyntaxNode syntax,
            string operation)
        {
            if (workspace.Status != TransferStatus.Active)
            {
                Report(
                    NativeAllocationDiagnosticDescriptors.InactiveWorkspaceUse,
                    syntax,
                    workspace.DisplayName,
                    operation,
                    DescribeTransferStatus(workspace.Status));
                return false;
            }

            if (workspace.Kind == OwnershipKind.WorkspaceBorrow
                && string.Equals(operation, "Dispose", StringComparison.Ordinal))
            {
                Report(
                    NativeAllocationDiagnosticDescriptors.InactiveWorkspaceUse,
                    syntax,
                    workspace.DisplayName,
                    operation,
                    "borrowed");
                return false;
            }

            return true;
        }

        private static DiagnosticDescriptor AliasDescriptor(OwnershipKind kind) =>
            kind switch
            {
                OwnershipKind.Builder => NativeAllocationDiagnosticDescriptors.BuilderAlias,
                OwnershipKind.Workspace or OwnershipKind.WorkspaceBorrow => NativeAllocationDiagnosticDescriptors.WorkspaceAlias,
                _ => NativeAllocationDiagnosticDescriptors.TransferAlias,
            };

        private static DiagnosticDescriptor LifetimeDescriptor(OwnershipKind kind) =>
            kind switch
            {
                OwnershipKind.Builder => NativeAllocationDiagnosticDescriptors.BuilderLifetime,
                OwnershipKind.Workspace or OwnershipKind.WorkspaceBorrow => NativeAllocationDiagnosticDescriptors.WorkspaceLifetime,
                _ => NativeAllocationDiagnosticDescriptors.TransferLifetime,
            };

        private void ReportTransferCopy(
            TransferState transfer,
            SyntaxNode syntax,
            string destination)
        {
            bool active = transfer.Kind switch
            {
                OwnershipKind.Builder => CheckBuilderActive(transfer, syntax, "copy"),
                OwnershipKind.Workspace or OwnershipKind.WorkspaceBorrow => CheckWorkspaceActive(transfer, syntax, "copy"),
                _ => CheckTransferActive(transfer, syntax, "copy"),
            };
            if (active)
            {
                Report(AliasDescriptor(transfer.Kind), syntax, transfer.DisplayName, destination);
            }
        }

        private void ReportUnknownOwnershipCopy(
            OwnershipKind kind,
            SyntaxNode syntax,
            string destination) =>
            Report(
                AliasDescriptor(kind),
                syntax,
                kind == OwnershipKind.Builder ? "the builder expression" : "the workspace expression",
                destination);

        private void ReportOwnershipLifetime(
            TransferState ownership,
            SyntaxNode syntax) =>
            Report(LifetimeDescriptor(ownership.Kind), syntax, ownership.DisplayName);

        private void MarkTransferIdentity(
            string ownershipIdentity,
            TransferStatus status)
        {
            foreach (TransferState transfer in _transfers.Values)
            {
                if (string.Equals(transfer.OwnershipIdentity, ownershipIdentity, StringComparison.Ordinal))
                {
                    transfer.Status = status;
                    if (status == TransferStatus.Disposed) transfer.MayBePresentWithoutAuthority = true;
                }
            }
        }

        private static string DescribeTransferStatus(
            TransferStatus status) =>
            status switch
            {
                TransferStatus.Unowned => "absent",
                TransferStatus.Moved => "moved",
                TransferStatus.Disposed => "disposed",
                TransferStatus.Ambiguous => "not proven active",
                _ => "active"
            };

        private static bool IsNullValue(IOperation operation) =>
            operation.ConstantValue.HasValue
            && operation.ConstantValue.Value is null;

        private static string WorkspaceParameterMode(RefKind refKind) =>
            refKind switch
            {
                RefKind.None => "by value",
                RefKind.In => "by 'in' without 'scoped'",
                RefKind.Ref => "by 'ref'",
                RefKind.Out => "by 'out'",
                _ => "by '" + refKind + "'"
            };

        internal void ReportLocalFunctionParameters(IMethodSymbol method) =>
            RegisterParameters(method, localFunctionOnly: true);

        private static string ParameterModifier(RefKind refKind) =>
            refKind switch
            {
                RefKind.In => "in",
                RefKind.Ref => "ref",
                RefKind.Out => "out",
                _ => refKind.ToString()
            };

        private bool IsSafeTransferEscape(
            IInvocationOperation move)
        {
            IOperation current = move;
            while (true)
            {
                if (current.Parent is IConversionOperation conversion
                    && conversion.Operand == current
                    && IsNativeTransfer(conversion.Type))
                {
                    current = conversion;
                    continue;
                }

                if (current.Parent is IParenthesizedOperation parenthesized
                    && parenthesized.Operand == current
                    && IsNativeTransfer(parenthesized.Type))
                {
                    current = parenthesized;
                    continue;
                }

                break;
            }

            IArgumentOperation? destinationArgument =
                GetDirectMoveDestinationArgument(move, current);
            bool safeOperationDestination = destinationArgument is
            {
                Parameter: { RefKind: RefKind.None } parameter
            }
                && (HasExactTransferParameterDeclaration(parameter)
                    || IsProvenBoundedChannelHandoff(destinationArgument));
            if (!safeOperationDestination
                && current.Parent is IReturnOperation
                {
                    ReturnedValue: { } returnedValue
                }
                && returnedValue == current)
            {
                safeOperationDestination = IsNativeTransfer(
                    GetEffectiveReturnType(move.Syntax));
            }

            return safeOperationDestination || IsDirectTypedReturnSyntax(move);
        }

        private IArgumentOperation? GetDirectMoveDestinationArgument(
            IInvocationOperation move,
            IOperation current)
        {
            if (current.Parent is IArgumentOperation directArgument
                && IsDirectTransferProducerValue(
                    directArgument.Value,
                    move))
            {
                return directArgument;
            }

            if (_analysisRootOperation is null
                || _analysisRootOperation.Syntax.SyntaxTree != move.Syntax.SyntaxTree)
            {
                return null;
            }

            _sourceTransferDestinationArguments ??=
                BuildSourceTransferDestinationArguments();
            return _sourceTransferDestinationArguments.TryGetValue(
                move.Syntax.Span,
                out IArgumentOperation? sourceArgument)
                    ? sourceArgument
                    : null;
        }

        private Dictionary<TextSpan, IArgumentOperation>
            BuildSourceTransferDestinationArguments()
        {
            Dictionary<TextSpan, IArgumentOperation> arguments = [];
            foreach (IArgumentOperation argument in _analysisRootOperation!
                .DescendantsAndSelf()
                .OfType<IArgumentOperation>())
            {
                IInvocationOperation? producer =
                    GetDirectTransferProducer(argument.Value);
                if (producer is not null
                    && !arguments.ContainsKey(producer.Syntax.Span))
                {
                    arguments.Add(producer.Syntax.Span, argument);
                }
            }

            return arguments;
        }

        private bool IsDirectTransferProducerValue(
            IOperation value,
            IInvocationOperation producer)
        {
            IInvocationOperation? candidate =
                GetDirectTransferProducer(value);
            return candidate is not null
                && candidate.Syntax.SyntaxTree == producer.Syntax.SyntaxTree
                && candidate.Syntax.Span == producer.Syntax.Span;
        }

        private IInvocationOperation? GetDirectTransferProducer(
            IOperation value)
        {
            IOperation current = value;
            while (true)
            {
                if (current is IConversionOperation conversion
                    && IsNativeTransfer(conversion.Type))
                {
                    current = conversion.Operand;
                    continue;
                }

                if (current is IParenthesizedOperation parenthesized
                    && IsNativeTransfer(parenthesized.Type))
                {
                    current = parenthesized.Operand;
                    continue;
                }

                break;
            }

            return current is IInvocationOperation candidate
                && IsNativeTransfer(candidate.Type)
                    ? candidate
                    : null;
        }

        private bool HasExactTransferParameterDeclaration(
            IParameterSymbol parameter)
        {
            if (parameter.RefKind != RefKind.None
                || !IsNativeTransfer(parameter.Type)
                || parameter.ContainingSymbol is not IMethodSymbol method)
            {
                return false;
            }

            IMethodSymbol declaration = method.OriginalDefinition;
            // Adds that can neither fail nor drop, and have a consuming out-take.
            return parameter.Ordinal >= 0
                && parameter.Ordinal < declaration.Parameters.Length
                && (IsNativeTransfer(declaration.Parameters[parameter.Ordinal].Type)
                    || declaration.Parameters[parameter.Ordinal].Type is ITypeParameterSymbol { TypeParameterKind: TypeParameterKind.Type }
                        && (declaration.Name is "Enqueue" && NativeSymbols.Is(declaration.ContainingType, _symbols.ConcurrentQueue)
                            || declaration.Name is "Push" && NativeSymbols.Is(declaration.ContainingType, _symbols.ConcurrentStack)
                            || declaration.Name is "Add" && NativeSymbols.Is(declaration.ContainingType, _symbols.ConcurrentBag)));
        }

        private bool IsProvenBoundedChannelHandoff(
            IArgumentOperation argument)
        {
            if (argument.Parameter is not
                {
                    Ordinal: 0,
                    RefKind: RefKind.None
                }
                || argument.Parent is not IInvocationOperation write
                || !string.Equals(write.TargetMethod.Name, "WriteAsync", StringComparison.Ordinal) || !string.Equals(write.TargetMethod.ContainingType.OriginalDefinition.ToDisplayString()
, "System.Threading.Channels.ChannelWriter<T>", StringComparison.Ordinal) || Unwrap(write.Instance) is not IPropertyReferenceOperation
{
    Property.Name: "Writer",
    Instance: { } channel
})
            {
                return false;
            }

            IOperation? source = Unwrap(channel);
            return source switch
            {
                ILocalReferenceOperation local =>
                    IsProvenBoundedChannelLocal(local.Local),
                IInvocationOperation factory =>
                    IsBoundedTransferChannelFactory(factory),
                _ => false
            };
        }

        private bool IsProvenBoundedChannelLocal(ILocalSymbol local)
        {
            if (_boundedTransferChannelProvenance.TryGetValue(
                local,
                out bool proven))
            {
                return proven;
            }

            if (!IsTransferChannel(local.Type)
                || _analysisRootOperation is null
                || local.DeclaringSyntaxReferences.Length != 1
                || local.DeclaringSyntaxReferences[0].GetSyntax(
                    _context.CancellationToken) is not VariableDeclaratorSyntax
                    {
                        Initializer.Value: { } initializer
                    } declaration
                || !ReferenceEquals(
                    declaration.SyntaxTree,
                    _analysisRootOperation.Syntax.SyntaxTree)
                || !_analysisRootOperation.Syntax.Span.Contains(declaration.Span))
            {
                _boundedTransferChannelProvenance[local] = false;
                return false;
            }

            SemanticModel model = _context.Compilation.GetSemanticModel(
                declaration.SyntaxTree);
            proven = model.GetOperation(
                    initializer,
                    _context.CancellationToken) is IInvocationOperation factory
                && IsBoundedTransferChannelFactory(factory)
                && !HasWritableReference(local);
            _boundedTransferChannelProvenance[local] = proven;
            return proven;
        }

        private bool HasWritableReference(ILocalSymbol local)
        {
            return _analysisRootOperation!.DescendantsAndSelf()
                .OfType<ILocalReferenceOperation>()
                .Where(reference => SymbolEqualityComparer.Default.Equals(
                    reference.Local,
                    local))
                .Any(IsWritableReference);
        }

        private static bool IsWritableReference(
            ILocalReferenceOperation reference)
        {
            IOperation current = reference;
            while (current.Parent is IConversionOperation conversion
                    && conversion.Operand == current
                || current.Parent is IParenthesizedOperation parenthesized
                    && parenthesized.Operand == current)
            {
                current = current.Parent;
            }

            if (current.Parent is ISimpleAssignmentOperation assignment
                    && assignment.Target == current
                || current.Parent is ICompoundAssignmentOperation compound
                    && compound.Target == current
                || current.Parent is ICoalesceAssignmentOperation coalesce
                    && coalesce.Target == current
                || current.Parent is IIncrementOrDecrementOperation increment
                    && increment.Target == current
                || current.Parent is IArgumentOperation argument
                    && argument.Parameter?.RefKind is RefKind.Ref or RefKind.Out)
            {
                return true;
            }

            IOperation? ancestor = current.Parent;
            while (ancestor is not null
                && ancestor is not IDeconstructionAssignmentOperation)
            {
                ancestor = ancestor.Parent;
            }

            IDeconstructionAssignmentOperation? deconstruction =
                ancestor as IDeconstructionAssignmentOperation;
            return deconstruction?.Target.DescendantsAndSelf()
                    .Any(operation => ReferenceEquals(operation, reference)) == true
                || reference.Syntax.AncestorsAndSelf()
                    .Any(syntax => syntax is RefExpressionSyntax);
        }

        private bool IsBoundedTransferChannelFactory(
            IInvocationOperation factory)
        {
            return string.Equals(factory.TargetMethod.Name, "CreateBounded", StringComparison.Ordinal) && string.Equals(factory.TargetMethod.ContainingType.ToDisplayString()
, "System.Threading.Channels.Channel", StringComparison.Ordinal) && IsTransferChannel(factory.Type);
        }

        private bool IsTransferChannel(ITypeSymbol? type)
        {
            return type is INamedTypeSymbol
            {
                TypeArguments.Length: 1
            } channel
                && string.Equals(channel.OriginalDefinition.ToDisplayString()
, "System.Threading.Channels.Channel<T>", StringComparison.Ordinal) && IsNativeTransfer(channel.TypeArguments[0]);
        }

        private bool IsDirectTypedReturnSyntax(IInvocationOperation move)
        {
            ExpressionSyntax directExpression = (ExpressionSyntax)move.Syntax;
            while (directExpression.Parent is ParenthesizedExpressionSyntax parenthesized
                && parenthesized.Expression == directExpression)
            {
                directExpression = parenthesized;
            }

            ExpressionSyntax? returnedExpression = directExpression.Parent switch
            {
                ReturnStatementSyntax statement => statement.Expression,
                ArrowExpressionClauseSyntax arrow => arrow.Expression,
                _ => null
            };
            return returnedExpression is not null
                && UnwrapParenthesizedExpression(returnedExpression) == move.Syntax
                && IsNativeTransfer(GetEffectiveReturnType(move.Syntax));
        }

        private static ExpressionSyntax UnwrapParenthesizedExpression(
            ExpressionSyntax expression)
        {
            while (expression is ParenthesizedExpressionSyntax parenthesized)
            {
                expression = parenthesized.Expression;
            }

            return expression;
        }

        private ITypeSymbol? GetEffectiveReturnType(SyntaxNode syntax)
        {
            SemanticModel model = _context.Compilation.GetSemanticModel(
                syntax.SyntaxTree);
            return model.GetEnclosingSymbol(
                syntax.SpanStart,
                _context.CancellationToken) switch
            {
                IMethodSymbol method => method.ReturnType,
                IPropertySymbol property => property.Type,
                _ => null
            };
        }

        private bool IsTransferMoveInvocation(IOperation operation) =>
            operation is IInvocationOperation invocation
            && (string.Equals(invocation.TargetMethod.Name, "Move", StringComparison.Ordinal) && NativeSymbols.Is(invocation.TargetMethod.ContainingType, _symbols.Transfer)
                || invocation.TargetMethod.Name is "Move" or "Activate" && NativeSymbols.Is(invocation.TargetMethod.ContainingType, _symbols.Reservation)
                || invocation.TargetMethod.Name is "Move" or "Activate" && NativeSymbols.Is(invocation.TargetMethod.ContainingType, _symbols.LayoutReservation)
                || string.Equals(invocation.TargetMethod.Name, "Move", StringComparison.Ordinal) && NativeSymbols.Is(invocation.TargetMethod.ContainingType, _symbols.LayoutOwner)
                || string.Equals(invocation.TargetMethod.Name, "Create", StringComparison.Ordinal) && NativeSymbols.Is(invocation.TargetMethod.ContainingType, _symbols.Shared))
            && IsNativeTransfer(invocation.Type);

        private bool IsSharingTryAcquisition(IInvocationOperation invocation) =>
            (IsApplicationTryAcquisition(invocation)
                || NativeSymbols.Is(invocation.TargetMethod.ContainingType, _symbols.Shared)
                && invocation.TargetMethod.Name is "TryShare" or "TrySlice" or "TryDowngrade" or "TryDetach"
                || NativeSymbols.Is(invocation.TargetMethod.ContainingType, _symbols.Weak)
                && invocation.TargetMethod.Name is "TryUpgrade")
            && invocation.TargetMethod.ReturnType.SpecialType == SpecialType.System_Boolean
            && invocation.Arguments.Any(argument => argument.Parameter?.RefKind == RefKind.Out && IsNativeTransfer(argument.Parameter.Type));

        private bool IsApplicationTryAcquisition(IInvocationOperation invocation) =>
            (NativeSymbols.Is(invocation.TargetMethod.ContainingType, _symbols.MemoryBudget)
                || NativeSymbols.Is(invocation.TargetMethod.ContainingType, _symbols.Layout))
            && string.Equals(invocation.TargetMethod.Name, "TryReserve", StringComparison.Ordinal)
            && invocation.TargetMethod.ReturnType.SpecialType == SpecialType.System_Boolean
            && invocation.Arguments.Any(argument => argument.Parameter?.RefKind == RefKind.Out
                && (NativeSymbols.Is(argument.Parameter.Type, _symbols.Reservation)
                    || NativeSymbols.Is(argument.Parameter.Type, _symbols.LayoutReservation)));

        private static bool HasMarker(IMethodSymbol method, INamedTypeSymbol? marker) =>
            marker is not null
            && method.GetAttributes().Any(attribute => SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, marker));

        private bool IsTransferFactoryInvocation(IOperation operation) =>
            operation is IInvocationOperation invocation
            && IsNativeTransfer(invocation.Type)
            && (string.Equals(invocation.TargetMethod.Name, "DetachField", StringComparison.Ordinal)
                && NativeSymbols.Is(invocation.TargetMethod.ContainingType, _symbols.LayoutOwner)
                || HasMarker(invocation.TargetMethod, _symbols.TransferFactory)
                || invocation.TargetMethod.IsStatic
                    && string.Equals(invocation.TargetMethod.Name, "Create", StringComparison.Ordinal)
                    && IsNativeTransfer(invocation.TargetMethod.ContainingType));

        private bool IsBuilderFactoryOperation(IOperation operation) =>
            operation is IObjectCreationOperation creation
                && IsNativeBuilder(creation.Type);

        private bool IsCompositeBuilderBorrowArgument(
            IArgumentOperation argument) =>
            argument.Parent is IInvocationOperation invocation
            && IsCompositeBuilderBorrowInvocation(invocation)
            && argument.Parameter?.Ordinal == 0
            && Unwrap(argument.Value) is ILocalReferenceOperation local
            && GetBuilder(local) is not null;

        private bool TryGetCompositeBuilderBorrow(
            IInvocationOperation invocation,
            out TransferState second)
        {
            second = null!;
            if (!IsCompositeBuilderBorrowInvocation(invocation))
            {
                return false;
            }

            IArgumentOperation? argument = invocation.Arguments
                .FirstOrDefault(item => item.Parameter?.Ordinal == 0);
            if (Unwrap(argument?.Value) is not ILocalReferenceOperation local)
            {
                return false;
            }

            TransferState? candidate = GetBuilder(local);
            if (candidate is null)
            {
                return false;
            }

            second = candidate;
            return true;
        }

        private bool IsCompositeBuilderBorrowInvocation(
            IInvocationOperation invocation) => string.Equals(invocation.TargetMethod.Name, "Borrow", StringComparison.Ordinal) && IsNativeBuilder(invocation.TargetMethod.ContainingType)
            && invocation.TargetMethod.Parameters.Length >= 2
            && IsNativeBuilder(
                invocation.TargetMethod.Parameters[0].Type)
            && NativeSymbols.Is(
                invocation.TargetMethod.Parameters[1].Type,
                _symbols.BuilderPairBorrowAction);

        private bool IsWorkspaceFactoryOperation(IOperation? operation) =>
            operation is IObjectCreationOperation creation
            && IsNativeWorkspace(creation.Type);

        private bool IsWorkspaceBorrowArgument(
            IArgumentOperation argument) =>
            argument.Parameter is
            {
                RefKind: RefKind.In,
                ScopedKind: not ScopedKind.None
            }
            && IsNativeWorkspace(argument.Parameter.Type)
            && argument.Parameter.DeclaringSyntaxReferences.Length != 0;

        private void ReportTransferViewEscapes(
            IInvocationOperation operation)
        {
            SemanticModel model = _context.Compilation.GetSemanticModel(
                operation.Syntax.SyntaxTree);
            foreach (IArgumentOperation argument in operation.Arguments)
            {
                AnonymousFunctionExpressionSyntax[] callbackSyntaxes = argument.Value.Syntax
                    .DescendantNodesAndSelf()
                    .OfType<AnonymousFunctionExpressionSyntax>()
                    .ToArray();
                if (callbackSyntaxes.Length != 0)
                {
                    ReportTransferViewSyntaxEscapes(callbackSyntaxes[0]);
                }

                foreach (AnonymousFunctionExpressionSyntax callbackSyntax in callbackSyntaxes)
                {
                    if (model.GetOperation(
                        callbackSyntax,
                        _context.CancellationToken) is not IAnonymousFunctionOperation callback)
                    {
                        continue;
                    }

                    IParameterSymbol[] viewParameters = callback.Symbol.Parameters
                        .Where(parameter => IsNativeLeaseView(parameter.Type))
                        .ToArray();
                    if (viewParameters.Length == 0)
                    {
                        continue;
                    }

                    TransferViewEscapeWalker walker = new(
                        this,
                        viewParameters);
                    walker.Visit(callback.Body);
                }
            }
        }

        private void ReportTransferViewSyntaxEscapes(
            AnonymousFunctionExpressionSyntax callback)
        {
            string[] parameterNames = callback switch
            {
                SimpleLambdaExpressionSyntax simple =>
                    [simple.Parameter.Identifier.ValueText],
                ParenthesizedLambdaExpressionSyntax parenthesized =>
                    parenthesized.ParameterList.Parameters
                        .Select(parameter => parameter.Identifier.ValueText)
                        .ToArray(),
                AnonymousMethodExpressionSyntax anonymous =>
                    anonymous.ParameterList?.Parameters
                        .Select(parameter => parameter.Identifier.ValueText)
                        .ToArray()
                    ?? [],
                _ => []
            };
            if (parameterNames.Length == 0)
            {
                return;
            }

            foreach (AnonymousFunctionExpressionSyntax nested in callback
                .DescendantNodes()
                .OfType<AnonymousFunctionExpressionSyntax>())
            {
                IdentifierNameSyntax? captured = nested
                    .DescendantNodes()
                    .OfType<IdentifierNameSyntax>()
                    .FirstOrDefault(identifier => parameterNames.Contains(
                        identifier.Identifier.ValueText,
                        StringComparer.Ordinal));
                if (captured is null)
                {
                    continue;
                }

                Report(
                    NativeAllocationDiagnosticDescriptors.TransferViewEscape,
                    nested,
                    captured.Identifier.ValueText,
                    "a nested callback");
            }
        }

        private static IParameterReferenceOperation? FindViewParameterReference(
            IOperation? operation,
            IReadOnlyCollection<IParameterSymbol> viewParameters) =>
            operation?.DescendantsAndSelf()
                .OfType<IParameterReferenceOperation>()
                .FirstOrDefault(reference => viewParameters.Any(parameter =>
                    SymbolEqualityComparer.Default.Equals(parameter, reference.Parameter)));

        private bool IsViewDerived(
            IOperation? operation,
            IReadOnlyCollection<IParameterSymbol> viewParameters) =>
            operation is not null
            && IsViewLikeType(operation.Type)
            && FindViewParameterReference(operation, viewParameters) is not null;

        private bool IsViewLikeType(ITypeSymbol? type)
        {
            if (IsNativeLeaseView(type))
            {
                return true;
            }

            if (type is not INamedTypeSymbol named)
            {
                return type?.TypeKind == TypeKind.Pointer;
            }

            string metadataName = named.OriginalDefinition.ToDisplayString();
            return metadataName is "System.Span<T>"
                or "System.ReadOnlySpan<T>";
        }

        private sealed class TransferViewEscapeWalker : OperationWalker
        {
            private readonly MethodFlowAnalyzer _analyzer;
            private readonly IParameterSymbol[] _viewParameters;

            internal TransferViewEscapeWalker(
                MethodFlowAnalyzer analyzer,
                IParameterSymbol[] viewParameters)
            {
                _analyzer = analyzer;
                _viewParameters = viewParameters;
            }

            public override void VisitReturn(IReturnOperation operation)
            {
                if (_analyzer.IsViewDerived(
                    operation.ReturnedValue,
                    _viewParameters))
                {
                    _analyzer.Report(
                        NativeAllocationDiagnosticDescriptors.TransferViewEscape,
                        operation.Syntax,
                        ViewName(operation.ReturnedValue),
                        "the callback return");
                }

                base.VisitReturn(operation);
            }

            public override void VisitSimpleAssignment(
                ISimpleAssignmentOperation operation)
            {
                if (_analyzer.IsViewDerived(
                    operation.Value,
                    _viewParameters)
                    && operation.Target is IFieldReferenceOperation
                        or IPropertyReferenceOperation
                        or IArrayElementReferenceOperation)
                {
                    _analyzer.Report(
                        NativeAllocationDiagnosticDescriptors.TransferViewEscape,
                        operation.Syntax,
                        ViewName(operation.Value),
                        "a nonlocal assignment");
                }

                base.VisitSimpleAssignment(operation);
            }

            public override void VisitArgument(IArgumentOperation operation)
            {
                if (_analyzer.IsViewDerived(
                    operation.Value,
                    _viewParameters)
                    && operation.Parameter?.ScopedKind == ScopedKind.None)
                {
                    string destination = operation.Parent is IInvocationOperation invocation
                        ? invocation.TargetMethod.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)
                        : "an unscoped call";
                    _analyzer.Report(
                        NativeAllocationDiagnosticDescriptors.TransferViewEscape,
                        operation.Syntax,
                        ViewName(operation.Value),
                        destination);
                }

                base.VisitArgument(operation);
            }

            public override void VisitAnonymousFunction(
                IAnonymousFunctionOperation operation)
            {
                IParameterReferenceOperation? captured = FindViewParameterReference(operation.Body, _viewParameters);
                if (captured is not null)
                {
                    _analyzer.Report(
                        NativeAllocationDiagnosticDescriptors.TransferViewEscape,
                        operation.Syntax,
                        captured.Parameter.Name,
                        "a nested callback");
                    return;
                }

                base.VisitAnonymousFunction(operation);
            }

            private string ViewName(IOperation? operation) =>
                FindViewParameterReference(operation, _viewParameters)?.Parameter.Name ?? "view";
        }

        private void RegisterOwner(IOperation operation)
        {
            IObjectCreationOperation? creation = operation as IObjectCreationOperation;
            Target target = FindTarget(operation);
            bool isRegion = IsNativeRegion(operation.Type);
            bool isUsing = isRegion
                ? IsDirectRegionUsingSyntax(operation.Syntax, target.Symbol)
                : IsUsingSyntax(operation.Syntax, target.Symbol);
            bool requiresDeterministicReturn = IsNativeArena(operation.Type)
                || NativeSymbols.Is(operation.Type, _symbols.SharedRing)
                || (creation is not null && RequiresDeterministicReturn(creation));
            TextSpan? regionScope = isRegion && isUsing ? GetUsingScope(operation.Syntax, target.Symbol) : null;

            if (target.Symbol is null)
            {
                if (isRegion)
                {
                    Report(
                        NativeAllocationDiagnosticDescriptors.RegionMustBeUsing,
                        operation.Syntax,
                        "the temporary owner");
                }
                else
                {
                    Report(
                        NativeAllocationDiagnosticDescriptors.OwnerAlias,
                        operation.Syntax,
                        "a new " + operation.Type?.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
                        DescribeDestination(operation));
                }

                return;
            }

            OwnerState owner = new(
                target.Symbol,
                operation.Type!,
                isRegion,
                IsNativeArena(operation.Type),
                isUsing,
                target.Symbol is IFieldSymbol,
                requiresDeterministicReturn,
                operation.Syntax,
                regionScope);
            owner.CanAssumeActiveWhenAbsent = target.Symbol is IFieldSymbol stableField
                && IsStableFieldOwner(stableField);
            owner.ScopedOwnerEligible = target.Symbol is ILocalSymbol
                && (!isRegion || isUsing);
            switch (creation is null ? DeclarationActivation.Active : GetDeclarationActivation(creation))
            {
                case DeclarationActivation.Unleased:
                    owner.Unleased = true;
                    break;
                case DeclarationActivation.Unknown:
                    owner.Ambiguous = true;
                    break;
            }
            _owners[target.Symbol] = owner;

            if (isRegion && (!isUsing || target.Symbol is IFieldSymbol))
            {
                Report(NativeAllocationDiagnosticDescriptors.RegionMustBeUsing, operation.Syntax, target.Symbol.Name);
            }

            if (requiresDeterministicReturn
                && target.Symbol is IFieldSymbol field
                && !HasFieldLifetimePath(field))
            {
                Report(NativeAllocationDiagnosticDescriptors.FieldDisposal, operation.Syntax, field.Name);
            }

            if (regionScope is TextSpan scope)
            {
                _regions.Add(new RegionScope(target.Symbol.Name, scope, operation.Syntax.Span.Start));
            }
        }

        private bool IsPooledMoveInvocation(IOperation operation) =>
            operation is IInvocationOperation invocation
            && string.Equals(invocation.TargetMethod.Name, "Move", StringComparison.Ordinal)
            && (NativeSymbols.Is(invocation.TargetMethod.ContainingType, _symbols.Pooled)
                && NativeSymbols.Is(invocation.Type, _symbols.Pooled)
                || NativeSymbols.Is(invocation.TargetMethod.ContainingType, _symbols.PreparedPooled)
                && NativeSymbols.Is(invocation.Type, _symbols.PreparedPooled))
            && invocation.Arguments.Length == 1
            && invocation.Arguments[0].Parameter?.RefKind == RefKind.Ref;

        private void ProcessPooledMove(IInvocationOperation operation)
        {
            IArgumentOperation argument = operation.Arguments[0];
            HandleState? source = GetHandle(Unwrap(argument.Value));
            if (source is null || !CheckHandleUse(source, argument.Syntax, "Move"))
            {
                if (source is null)
                {
                    Report(NativeAllocationDiagnosticDescriptors.PooledEscape,
                        argument.Syntax, "the unproven move source", "Move");
                }
                return;
            }

            if (IsActivelyBorrowed(source))
            {
                Report(NativeAllocationDiagnosticDescriptors.InvalidLifecycle,
                    operation.Syntax, source.DisplayName, "Move during a bounded callback");
                return;
            }

            Target target = FindTarget(operation);
            if (target.Symbol is not ILocalSymbol)
            {
                Report(NativeAllocationDiagnosticDescriptors.PooledEscape,
                    operation.Syntax, source.DisplayName,
                    DestinationName(target.Symbol));
                return;
            }

            source.Returned = true;
            ReportPooledBindingReplacement(target.Symbol, operation.Syntax);
            _handles[target.Symbol] = new HandleState(target.Symbol, source.Owner,
                source.Generation, IsUsingSyntax(operation.Syntax, target.Symbol), operation.Syntax)
            {
                GenerationRelation = source.GenerationRelation
            };
        }

        private void RegisterHandle(IInvocationOperation operation)
        {
            IOperation? instance = Unwrap(operation.Instance);
            OwnerState? owner = instance is null && operation.TargetMethod.IsStatic && IsNativePool(operation.TargetMethod.ContainingType)
                ? GetOrCreateSharedPoolOwner(operation.TargetMethod.ContainingType, operation.Syntax)
                : GetOwner(instance);
            if (owner is null || !CheckOwnerActive(owner, operation.Syntax, operation.TargetMethod.Name))
            {
                return;
            }

            Target target = FindTarget(operation);
            bool scopedAcquisition = AcquisitionName(operation.TargetMethod) is "LeaseScoped" or "ScratchScoped";
            if (target.Symbol is null
                && !scopedAcquisition
                && (((owner.IsArena || owner.IsRegion) && IsImmediateBoundedLeaseUse(operation))
                    || (owner.IsRegion && IsDiscarded(operation))))
            {
                // An arena or region generation ends the lease; using the temporary at once or discarding a region lease retains nothing.
                return;
            }

            if (target.Symbol is not ILocalSymbol)
            {
                Report(
                    scopedAcquisition
                        ? NativeAllocationDiagnosticDescriptors.ScopedAcquisitionEscape
                        : owner.IsRegion
                            ? NativeAllocationDiagnosticDescriptors.LocalEscape
                            : NativeAllocationDiagnosticDescriptors.PooledEscape,
                    operation.Syntax,
                    scopedAcquisition ? operation.TargetMethod.Name : DescribeValue(operation),
                    scopedAcquisition ? "" : target.Symbol?.Name ?? DescribeDestination(operation));
                return;
            }

            if (owner.IsRegion && owner.RegionScope is TextSpan scope && !scope.Contains(target.Syntax.Span.Start))
            {
                Report(
                    NativeAllocationDiagnosticDescriptors.LocalEscape,
                    target.Syntax,
                    DescribeValue(operation),
                    target.Symbol.Name);
                return;
            }

            ReportPooledBindingReplacement(target.Symbol, operation.Syntax);
            HandleState handle = new(
                target.Symbol,
                owner,
                owner.Generation,
                IsUsingSyntax(operation.Syntax, target.Symbol),
                operation.Syntax);
            handle.GenerationRelation = owner.GenerationRelation;
            if (scopedAcquisition)
            {
                if (!owner.ScopedOwnerEligible
                    || !IsDirectScopedLocalInitialization(operation.Syntax, target.Symbol))
                {
                    Report(
                        NativeAllocationDiagnosticDescriptors.ScopedAcquisitionEscape,
                        operation.Syntax,
                        owner.ScopedOwnerEligible
                            ? operation.TargetMethod.Name
                            : operation.TargetMethod.Name + " (receiver is not an exclusive local owner)");
                }
                else
                {
                    handle.IsScoped = true;
                    owner.ScopedPendingPreparedOnly = false;
                    owner.ScopedPending = true;
                }
            }
            else if (owner.ScopedOwnerEligible
                && IsDirectScopedLocalInitialization(operation.Syntax, target.Symbol)
                && AcquisitionName(operation.TargetMethod) is "Rent" or "Lease" or "Scratch")
            {
                Report(
                    NativeAllocationDiagnosticDescriptors.OrdinaryAcquisitionScopedWarning,
                    operation.Syntax,
                    operation.TargetMethod.Name);
            }
            _handles[target.Symbol] = handle;
        }

        private void RegisterScopedGroupHandles(
            IInvocationOperation operation)
        {
            IArgumentOperation? ownerArgument = operation.Arguments
                .FirstOrDefault(argument => string.Equals(argument.Parameter?.Name, "arena", StringComparison.Ordinal));
            OwnerState? owner = GetOwner(
                Unwrap(ownerArgument?.Value));
            if (owner is null
                || !CheckOwnerActive(
                    owner,
                    operation.Syntax,
                    operation.TargetMethod.Name))
            {
                return;
            }

            IArgumentOperation? sourceArgument = operation.Arguments
                .FirstOrDefault(argument => string.Equals(argument.Parameter?.Name, "source", StringComparison.Ordinal));
            HandleState? source = GetHandle(
                Unwrap(sourceArgument?.Value));
            if (source is not null)
            {
                CheckHandleUse(
                    source,
                    sourceArgument!.Syntax,
                    operation.TargetMethod.Name);
            }

            foreach (IArgumentOperation argument in operation.Arguments)
            {
                if (argument.Parameter?.RefKind != RefKind.Out
                    || !IsHandleType(argument.Value.Type))
                {
                    continue;
                }

                IOperation? value = Unwrap(argument.Value);
                ISymbol? symbol = value is null
                    ? null
                    : GetPreparedOutSymbol(value);
                if (symbol is not ILocalSymbol)
                {
                    Report(
                        NativeAllocationDiagnosticDescriptors
                            .ScopedAcquisitionEscape,
                        argument.Syntax,
                        operation.TargetMethod.Name);
                    continue;
                }

                HandleState handle = new(
                    symbol,
                    owner,
                    owner.Generation,
                    isUsing: false,
                    argument.Syntax)
                {
                    GenerationRelation =
                        owner.GenerationRelation,
                    IsScoped = true
                };
                _handles[symbol] = handle;
                owner.ScopedPendingPreparedOnly = false;
                owner.ScopedPending = true;
            }
        }

        private bool IsPreparedTryAcquisition(IInvocationOperation invocation)
        {
            if (invocation.TargetMethod.ReturnType.SpecialType != SpecialType.System_Boolean)
            {
                return false;
            }
            bool pool = (NativeSymbols.Is(invocation.TargetMethod.ContainingType, _symbols.Pool)
                || NativeSymbols.Is(invocation.TargetMethod.ContainingType, _symbols.PreparedPool))
                && string.Equals(invocation.TargetMethod.Name, "TryRent", StringComparison.Ordinal)
                && invocation.Arguments.Length == 4;
            bool arena = NativeSymbols.Is(invocation.TargetMethod.ContainingType, _symbols.Arena)
                && invocation.TargetMethod.Name is "TryScratch" or "TryScratchScoped"
                && invocation.Arguments.Length == 3;
            return IsPreparedTryGroupAcquisition(invocation) || (pool || arena)
                && invocation.Arguments.Any(argument => argument.Parameter is { Ordinal: 2, RefKind: RefKind.Out }
                    && (pool ? IsNativePooled(argument.Parameter.Type)
                        : NativeSymbols.Is(argument.Parameter.Type, _symbols.ArenaLease)));
        }

        private bool IsPreparedTryGroupAcquisition(IInvocationOperation invocation) =>
            string.Equals(invocation.TargetMethod.Name, "TryInitializeScoped", StringComparison.Ordinal)
            && invocation.TargetMethod.ReturnType.SpecialType == SpecialType.System_Boolean
            && IsLeaseOperation(invocation)
            && invocation.TargetMethod.Parameters.Length is 11 or 19
            && NativeSymbols.Is(invocation.TargetMethod.Parameters[0].Type, _symbols.ArenaLease)
            && NativeSymbols.Is(invocation.TargetMethod.Parameters[1].Type, _symbols.Arena);

        private static ISymbol? GetPreparedOutSymbol(IOperation operation) =>
            operation is IDeclarationExpressionOperation declaration
                ? GetSymbol(Unwrap(declaration.Expression)) : GetSymbol(Unwrap(operation));

        private void ReportPooledBindingReplacement(ISymbol symbol, SyntaxNode syntax)
        {
            if (_handles.TryGetValue(symbol, out HandleState? previous)
                && !previous.IsBorrowed
                && !IsHandleEnded(previous)
                && !previous.Owner.IsArena
                && !previous.Owner.IsRegion)
            {
                Report(NativeAllocationDiagnosticDescriptors.LifetimeEscape, syntax, previous.DisplayName);
            }
        }

        private bool IsDefaultHandleValue(IOperation? value) => value is not null && IsHandleType(value.Type)
            && (value is IDefaultValueOperation
                || value is IObjectCreationOperation { Constructor.IsImplicitlyDeclared: true, Arguments.IsEmpty: true });

        private void RegisterDefaultHandle(Target target, ITypeSymbol type)
        {
            if (target.Symbol is not ILocalSymbol symbol)
            {
                return;
            }
            ReportPooledBindingReplacement(symbol, target.Syntax);
            OwnerState owner = new(symbol: null, type, IsNativeLocal(type), isArena: false,
                isUsing: false, isField: false, requiresDeterministicReturn: false, target.Syntax);
            _handles[symbol] = new HandleState(symbol, owner, 0, isUsing: false, target.Syntax)
            {
                Returned = true
            };
        }

        private void RegisterPreparedHandle(IInvocationOperation operation)
        {
            bool group = IsPreparedTryGroupAcquisition(operation);
            OwnerState? owner = GetOwner(Unwrap(group
                ? operation.Arguments.First(argument => argument.Parameter?.Ordinal == 1).Value : operation.Instance));
            if (owner is null || !CheckOwnerActive(owner, operation.Syntax, operation.TargetMethod.Name))
            {
                return;
            }
            bool scopedAcquisition = group || string.Equals(operation.TargetMethod.Name, "TryScratchScoped", StringComparison.Ordinal);
            if (scopedAcquisition && !owner.ScopedOwnerEligible)
            {
                Report(NativeAllocationDiagnosticDescriptors.ScopedAcquisitionEscape, operation.Syntax,
                    operation.TargetMethod.Name + " (receiver is not an exclusive local owner)");
            }
            foreach (IArgumentOperation argument in operation.Arguments)
            {
                if (argument.Parameter?.RefKind != RefKind.Out || !IsHandleType(argument.Parameter.Type))
                {
                    continue;
                }
                ISymbol? symbol = GetPreparedOutSymbol(argument.Value);
                if (symbol is not ILocalSymbol)
                {
                    Report(NativeAllocationDiagnosticDescriptors.PooledEscape, operation.Syntax,
                        "the prepared allocation", DestinationName(symbol));
                    continue;
                }
                ReportPooledBindingReplacement(symbol, operation.Syntax);
                _handles[symbol] = new HandleState(symbol, owner, owner.Generation,
                    isUsing: false, operation.Syntax)
                {
                    GenerationRelation = owner.GenerationRelation,
                    ConditionalPending = true,
                    ScopedPendingBeforeAcquisition = owner.ScopedPending,
                    IsScoped = scopedAcquisition && owner.ScopedOwnerEligible
                };
            }
            if (scopedAcquisition && owner.ScopedOwnerEligible)
            {
                // The complete potentially acquired scoped set is known even
                // when capacity refusal means its physical set is empty.
                owner.ScopedPendingPreparedOnly |= !owner.ScopedPending;
                owner.ScopedPending = true;
            }
        }

        private void ProcessOwnerLifecycle(OwnerState owner, string name, SyntaxNode syntax)
        {
            if (string.Equals(name, "MaintainRetention", StringComparison.Ordinal)
                && IsNativeArena(owner.Type))
            {
                if (CheckOwnerActive(owner, syntax, name) && _borrowedOwners.Contains(owner))
                {
                    Report(NativeAllocationDiagnosticDescriptors.InvalidLifecycle, syntax, owner.DisplayName, name);
                }
                return;
            }
            if ((string.Equals(name, "View", StringComparison.Ordinal) && NativeSymbols.Is(owner.Type, _symbols.MappedFile))
                || (NativeSymbols.Is(owner.Type, _symbols.Utf8Table) && name is "Add" or "TryGetId" or "Contains" or "Equals" or "ToString")
                || (NativeSymbols.Is(owner.Type, _symbols.NativeMap)
                    && name is "TryGetValue" or "ContainsKey" or "Add" or "TryAdd" or "GetValueRef" or "GetValueRefOrAddDefault"
                        or "AccessValue" or "Remove" or "Clear" or "EnsureCapacity" or "GetEnumerator")
                || (NativeSymbols.Is(owner.Type, _symbols.SharedRing)
                    && name is "Write" or "TryWrite" or "TryRead" or "Heartbeat" or "IsPeerCrashed" or "ResetAfterPeerCrash")
                || AcquisitionName(name) is "Rent" or "TryRent" or "TryScratch" or "TryScratchScoped" or "Lease" or "Scratch" or "LeaseScoped" or "ScratchScoped"
                || (string.Equals(name, "Process", StringComparison.Ordinal) && NativeSymbols.Is(owner.Type, _symbols.Pool)))
            {
                CheckOwnerActive(owner, syntax, name);
                return;
            }

            if (string.Equals(name, "Retire", StringComparison.Ordinal))
            {
                if (!IsNativePool(owner.Type)
                    || !CheckOwnerActive(owner, syntax, name))
                {
                    return;
                }

                if (owner.Symbol is IFieldSymbol field
                    && (!HasFieldRetirementPath(field)
                        || !IsCurrentFieldRetirementMethod(
                            field,
                            "Retire")))
                {
                    Report(
                        NativeAllocationDiagnosticDescriptors.FieldDisposal,
                        syntax,
                        owner.DisplayName);
                    return;
                }

                GenerationReturnLiveness[] findings =
                    FindGenerationReturnLiveness(owner);
                ReportGenerationReturnLiveness(
                    owner,
                    name,
                    syntax,
                    findings);
                if (findings.Length != 0)
                {
                    return;
                }

                owner.Retired = true;
                owner.Returned = false;
                owner.Ambiguous = false;
                return;
            }

            if (string.Equals(name, "ReleaseRetiredStorage", StringComparison.Ordinal))
            {
                bool acceptedFieldRelease =
                    owner.Symbol is IFieldSymbol field
                    && HasFieldRetirementPath(field)
                    && IsCurrentFieldRetirementMethod(
                        field,
                        "ReleaseRetiredStorage");
                if (owner.Ambiguous
                    || owner.GenerationRelation ==
                        GenerationRelationKind.Unknown
                    || owner.Disposed
                    || (!owner.Retired && !acceptedFieldRelease))
                {
                    Report(
                        NativeAllocationDiagnosticDescriptors.InvalidLifecycle,
                        syntax,
                        owner.DisplayName,
                        name);
                    return;
                }

                owner.Retired = false;
                owner.Disposed = true;
                owner.Returned = true;
                owner.Ambiguous = false;
                return;
            }

            if (name is "ReturnMemoryToNativeMemory" or "ReturnMemoryToGarbageCollector"
                or "ReleaseLeasesToNativeMemory" or "ReleaseLeasesToGarbageCollector"
                or "Reset")
            {
                bool isMemoryReturn = name.StartsWith("ReturnMemory", StringComparison.Ordinal);
                bool isNative = string.Equals(name, "Reset", StringComparison.Ordinal) || name.EndsWith("ToNativeMemory", StringComparison.Ordinal);
                if (isMemoryReturn && owner.IsUsing && !owner.IsRegion)
                {
                    Report(NativeAllocationDiagnosticDescriptors.ScopedLifecycle, syntax, owner.DisplayName, name);
                    return;
                }

                if (!CheckOwnerActive(owner, syntax, name))
                {
                    return;
                }

                GenerationReturnLiveness[] findings = FindGenerationReturnLiveness(owner);
                ReportGenerationReturnLiveness(owner, name, syntax, findings);
                if (isNative && findings.Any(finding => finding.Kind == GenerationLivenessKind.ActiveBorrow))
                {
                    return;
                }

                owner.Returned = isMemoryReturn;
                owner.Ambiguous = false;
                owner.GenerationRelation = owner.GenerationRelation == GenerationRelationKind.Unknown
                    ? GenerationRelationKind.Current
                    : owner.GenerationRelation;
                owner.Generation++;
                owner.ScopedPending = false;
                owner.ScopedPendingAmbiguous = false;
                owner.ScopedPendingPreparedOnly = false;
                foreach (HandleState handle in _handles.Values)
                {
                    if (ReferenceEquals(handle.Owner, owner) && !handle.Returned)
                    {
                        handle.Returned = true;
                        handle.Ambiguous = false;
                        handle.GenerationRelation = GenerationRelationKind.Current;
                    }
                }

                return;
            }

            if (string.Equals(name, "RecycleScoped", StringComparison.Ordinal))
            {
                if (!CheckOwnerActive(owner, syntax, name))
                {
                    return;
                }

                if (!owner.ScopedOwnerEligible)
                {
                    ReportCore(
                        NativeAllocationDiagnosticDescriptors.GenerationReturnLiveValue,
                        syntax,
                        owner.DisplayName + " -> non-exclusive receiver",
                        owner.DisplayName,
                        name,
                        "non-exclusive receiver",
                        "Scoped recycling requires an analyzer-proven exclusive local owner; a parameter, field, alias, capture, or unknown receiver cannot discharge another frame's pending set.");
                    return;
                }

                GenerationReturnLiveness[] pending = FindGenerationReturnLiveness(owner, syntax)
                    .Where(finding => finding.IsScoped)
                    .ToArray();
                if (pending.Length != 0)
                {
                    ReportGenerationReturnLiveness(owner, "RecycleScoped", syntax, pending);
                    return;
                }

                if (owner.ScopedPendingAmbiguous)
                {
                    ReportCore(
                        NativeAllocationDiagnosticDescriptors.GenerationReturnLiveValue,
                        syntax,
                        owner.DisplayName + " -> ambiguous scoped allocation",
                        owner.DisplayName,
                        "RecycleScoped",
                        "ambiguous scoped allocation",
                        "The scoped pending set is ambiguous across control-flow paths; prove the complete set is dead before recycling.");
                    return;
                }

                owner.ScopedPending = false;
                owner.ScopedPendingAmbiguous = false;
                owner.ScopedPendingPreparedOnly = false;
                foreach (HandleState handle in _handles.Values)
                {
                    if (ReferenceEquals(handle.Owner, owner)
                        && handle.IsScoped
                        && !handle.Returned)
                    {
                        handle.Returned = true;
                        handle.Ambiguous = false;
                        handle.GenerationRelation = GenerationRelationKind.Current;
                    }
                }
                return;
            }

            if (string.Equals(name, "LeaseFromMemory", StringComparison.Ordinal))
            {
                if (owner.IsUsing && !owner.IsRegion && !owner.Unleased)
                {
                    Report(NativeAllocationDiagnosticDescriptors.ScopedLifecycle, syntax, owner.DisplayName, name);
                    return;
                }

                if (owner.Ambiguous
                    || owner.GenerationRelation == GenerationRelationKind.Unknown
                    || owner.Disposed
                    || owner.Retired
                    || (owner.IsRegion && !owner.Unleased)
                    || (!owner.Unleased && !owner.Returned))
                {
                    Report(NativeAllocationDiagnosticDescriptors.InvalidLifecycle, syntax, owner.DisplayName, name);
                    return;
                }

                owner.Unleased = false;
                owner.Returned = false;
                owner.Ambiguous = false;
                return;
            }

            if (string.Equals(name, "Dispose", StringComparison.Ordinal))
            {
                if (owner.IsUsing && !owner.IsRegion)
                {
                    Report(NativeAllocationDiagnosticDescriptors.ScopedLifecycle, syntax, owner.DisplayName, name);
                    return;
                }

                if (owner.Ambiguous
                    || owner.GenerationRelation ==
                        GenerationRelationKind.Unknown
                    || owner.Disposed
                    || owner.Retired)
                {
                    Report(NativeAllocationDiagnosticDescriptors.InvalidLifecycle, syntax, owner.DisplayName, name);
                    return;
                }

                owner.Disposed = true;
                owner.Ambiguous = false;
                owner.Unleased = false;
                owner.Returned = true;
                owner.ScopedPending = false;
                owner.ScopedPendingAmbiguous = false;
                owner.ScopedPendingPreparedOnly = false;
                foreach (HandleState handle in _handles.Values)
                {
                    if (ReferenceEquals(handle.Owner, owner))
                    {
                        handle.Returned = true;
                    }
                }
            }
        }

        private GenerationReturnLiveness[] FindGenerationReturnLiveness(OwnerState owner, SyntaxNode? atSyntax = null)
        {
            List<GenerationReturnLiveness> findings = [];
            HashSet<string> paths = new(StringComparer.Ordinal);

            foreach (HandleState handle in _handles.Values
                .Where(handle => ReferenceEquals(handle.Owner, owner)
                    && !IsHandleEnded(handle)
                    && (atSyntax is null
                        || !handle.IsScoped
                        || IsScopedHandleLiveAt(handle, atSyntax))
                    && IsCurrentGeneration(handle.Generation, handle.GenerationRelation, owner))
                .OrderBy(handle => handle.Syntax.SpanStart))
            {
                GenerationLivenessKind kind = IsActivelyBorrowed(handle)
                    ? GenerationLivenessKind.ActiveBorrow
                    : GenerationLivenessKind.RootReference;
                string path = kind == GenerationLivenessKind.ActiveBorrow
                    ? handle.DisplayName + " -> scoped callback"
                    : handle.DisplayName;
                if (paths.Add(kind + ":" + path))
                {
                    findings.Add(new GenerationReturnLiveness(kind, path, handle.IsScoped));
                }
            }

            foreach (GenerationLivenessFact fact in owner.LivenessFacts
                .Where(fact => IsCurrentGeneration(fact.Generation, fact.GenerationRelation, owner))
                .OrderBy(fact => fact.Path, StringComparer.Ordinal))
            {
                if (paths.Add(fact.Kind + ":" + fact.Path))
                {
                    findings.Add(new GenerationReturnLiveness(fact.Kind, fact.Path, isScoped: false));
                }
            }

            // A pool Process scope has no handle. Generation-based owners instead
            // use the handle facts above, so retired callbacks cannot pin a new generation.
            if (NativeSymbols.Is(owner.Type, _symbols.Pool))
            {
                for (int scopeIndex = 0; scopeIndex < _borrowScopes.Count; scopeIndex++)
                {
                    (ISymbol? ownerSymbol, string handleName) = _borrowScopes[scopeIndex];
                    if (SymbolEqualityComparer.Default.Equals(ownerSymbol, owner.Symbol))
                    {
                        string path = handleName + " -> scoped callback";
                        if (paths.Add(GenerationLivenessKind.ActiveBorrow + ":" + path))
                        {
                            findings.Add(new GenerationReturnLiveness(GenerationLivenessKind.ActiveBorrow, path, isScoped: false));
                        }
                    }
                }
            }

            return findings.ToArray();
        }

        private static bool IsScopedHandleLiveAt(HandleState handle, SyntaxNode operationSyntax)
        {
            if (!handle.IsScoped)
            {
                return true;
            }

            SyntaxNode? lexicalScope = handle.Syntax.AncestorsAndSelf()
                .FirstOrDefault(node => node is BlockSyntax or SwitchSectionSyntax);
            return lexicalScope is null || lexicalScope.Span.Contains(operationSyntax.SpanStart);
        }

        private static bool IsCurrentGeneration(int generation, GenerationRelationKind relation, OwnerState owner) =>
            generation == owner.Generation
            || (relation == GenerationRelationKind.Current
                && owner.GenerationRelation == GenerationRelationKind.Current);

        private void ReportGenerationReturnLiveness(
            OwnerState owner,
            string operation,
            SyntaxNode syntax,
            IEnumerable<GenerationReturnLiveness> findings)
        {
            DiagnosticDescriptor descriptor = operation is "ReturnMemoryToNativeMemory" or "ReleaseLeasesToNativeMemory" or "Reset" or "RecycleScoped" or "Dispose" or "Retire"
                ? NativeAllocationDiagnosticDescriptors.GenerationReturnLiveValue
                : NativeAllocationDiagnosticDescriptors.DeferredReturnLiveValue;

            foreach (GenerationReturnLiveness finding in findings)
            {
                ReportCore(
                    descriptor,
                    syntax,
                    owner.DisplayName + " -> " + finding.Path,
                    owner.DisplayName,
                    operation,
                    finding.Path,
                    DescribeGenerationLiveness(finding.Kind, operation));
            }
        }

        private static string DescribeGenerationLiveness(GenerationLivenessKind kind, string operation)
        {
            return kind switch
            {
                GenerationLivenessKind.RootReference when operation is "ReturnMemoryToNativeMemory" or "ReleaseLeasesToNativeMemory" or "Reset" or "RecycleScoped" or "Dispose" or "Retire"
                        => string.Equals(operation, "Dispose", StringComparison.Ordinal) ? "The root/reference would become stale when owner disposal ends the generation; end it before disposing the owner."
                            : "The root/reference would become stale at the generation boundary; end it before deterministic native return.",
                GenerationLivenessKind.RootReference
                    => "The root/reference becomes stale immediately; it does not retain detached native storage.",
                GenerationLivenessKind.ActiveBorrow when operation is "ReturnMemoryToNativeMemory" or "ReleaseLeasesToNativeMemory" or "Reset" or "RecycleScoped" or "Retire"
                        => "An entered bounded operation still holds the generation; end the callback before deterministic native return.",
                GenerationLivenessKind.ActiveBorrow when string.Equals(operation, "Dispose", StringComparison.Ordinal) => "An entered bounded operation still holds the generation; end the callback before disposing the owner.",
                GenerationLivenessKind.ActiveBorrow
                    => "The entered operation token retains detached native storage until the callback exits.",
                GenerationLivenessKind.AliasOrEscape
                    => "The owner-derived value has an alias or escape path that must end before the generation boundary.",
                GenerationLivenessKind.UnknownRetention
                    => "The value may be retained across the generation boundary; prove non-retention before returning the owner.",
                _ => "End the owner-derived value before returning the generation."
            };
        }

        private void ReportBorrowedCallbackLifecycle(IInvocationOperation operation, OwnerState owner)
        {
            SemanticModel model = _context.Compilation.GetSemanticModel(operation.Syntax.SyntaxTree);
            foreach (IArgumentOperation argument in operation.Arguments)
            {
                if (!argument.Value.Syntax.DescendantNodesAndSelf().OfType<AnonymousFunctionExpressionSyntax>().Any())
                {
                    continue;
                }

                foreach (InvocationExpressionSyntax invocation in argument.Value.Syntax
                    .DescendantNodesAndSelf()
                    .OfType<InvocationExpressionSyntax>())
                {
                    if (invocation.Expression is not MemberAccessExpressionSyntax member)
                    {
                        continue;
                    }

                    string lifecycleName = member.Name.Identifier.ValueText;
                    if (lifecycleName is not ("ReturnMemoryToNativeMemory" or "ReturnMemoryToGarbageCollector"
                        or "ReleaseLeasesToNativeMemory" or "ReleaseLeasesToGarbageCollector" or "Dispose"
                        or "Reset" or "RecycleScoped" or "MaintainRetention" or "Retire"))
                    {
                        continue;
                    }

                    ISymbol? receiver = model.GetSymbolInfo(member.Expression, _context.CancellationToken).Symbol;
                    if (!SymbolEqualityComparer.Default.Equals(receiver, owner.Symbol))
                    {
                        continue;
                    }

                    if (string.Equals(lifecycleName, "MaintainRetention", StringComparison.Ordinal))
                    {
                        Report(NativeAllocationDiagnosticDescriptors.InvalidLifecycle, invocation, owner.DisplayName, lifecycleName);
                    }
                    else if (owner.IsUsing && !owner.IsRegion && lifecycleName is not ("Reset" or "RecycleScoped"))
                    {
                        Report(
                            NativeAllocationDiagnosticDescriptors.ScopedLifecycle,
                            invocation,
                            owner.DisplayName,
                            lifecycleName);
                    }
                    else
                    {
                        ReportGenerationReturnLiveness(
                            owner,
                            lifecycleName,
                            invocation,
                            FindGenerationReturnLiveness(owner));
                    }
                }
            }
        }

        private bool IsActivelyBorrowed(HandleState handle)
        {
            return _borrowScopes.Any(scope =>
                SymbolEqualityComparer.Default.Equals(scope.OwnerSymbol, handle.Owner.Symbol)
                && string.Equals(scope.HandleName, handle.DisplayName, StringComparison.Ordinal));
        }

        private bool CheckOwnerActive(OwnerState owner, SyntaxNode syntax, string operation)
        {
            if (owner.Ambiguous
                || owner.GenerationRelation ==
                    GenerationRelationKind.Unknown
                || owner.Disposed
                || owner.Retired
                || owner.Returned
                || owner.Unleased)
            {
                Report(NativeAllocationDiagnosticDescriptors.InvalidLifecycle, syntax, owner.DisplayName, operation);
                return false;
            }

            return true;
        }

        private bool CheckHandleUse(HandleState handle, SyntaxNode syntax, string operation)
        {
            if (handle.ConditionalPending)
            {
                Report(NativeAllocationDiagnosticDescriptors.PreparedAcquisitionGuard, syntax,
                    handle.DisplayName, operation);
                return false;
            }
            if (handle.Owner.IsRegion && handle.Owner.RegionScope is TextSpan scope && !scope.Contains(syntax.Span.Start))
            {
                Report(
                    NativeAllocationDiagnosticDescriptors.LocalEscape,
                    syntax,
                    handle.DisplayName,
                    "outside its NativeRegion scope");
                return false;
            }

            if (handle.Ambiguous
                || handle.GenerationRelation == GenerationRelationKind.Unknown
                || handle.Owner.Ambiguous
                || handle.Owner.GenerationRelation == GenerationRelationKind.Unknown
                || handle.Returned
                || handle.Owner.Returned
                || handle.Owner.Disposed
                || !IsCurrentGeneration(handle.Generation, handle.GenerationRelation, handle.Owner))
            {
                Report(
                    NativeAllocationDiagnosticDescriptors.ReturnedHandle,
                    syntax,
                    handle.DisplayName,
                    operation);
                return false;
            }

            return true;
        }

        private static string DestinationName(ISymbol? symbol) =>
            symbol?.Name ?? "an escaping destination";

        private void ReportHandleTransfer(HandleState handle, Target target)
        {
            string destination = DestinationName(target.Symbol);
            if (handle.Owner.IsRegion)
            {
                Report(
                    NativeAllocationDiagnosticDescriptors.LocalEscape,
                    target.Syntax,
                    handle.DisplayName,
                    destination);
                return;
            }

            RecordGenerationLiveness(
                handle,
                GenerationLivenessKind.AliasOrEscape,
                handle.DisplayName + " -> " + destination);

            if (target.Symbol is ILocalSymbol && !SymbolEqualityComparer.Default.Equals(handle.Symbol, target.Symbol))
            {
                Report(
                    NativeAllocationDiagnosticDescriptors.HandleAlias,
                    target.Syntax,
                    handle.DisplayName,
                    target.Symbol.Name);
                return;
            }

            Report(
                NativeAllocationDiagnosticDescriptors.PooledEscape,
                target.Syntax,
                handle.DisplayName,
                destination);
        }

        private static void RecordGenerationLiveness(
            HandleState handle,
            GenerationLivenessKind kind,
            string path)
        {
            if (handle.Owner.IsRegion || handle.Owner.Symbol is null || handle.Returned)
            {
                return;
            }

            handle.Owner.LivenessFacts.Add(new GenerationLivenessFact(
                handle.Generation,
                handle.GenerationRelation,
                kind,
                path));
        }

        private void ReportOwnerTransfer(OwnerState owner, Target target)
        {
            owner.ScopedOwnerEligible = false;
            Report(
                NativeAllocationDiagnosticDescriptors.OwnerAlias,
                target.Syntax,
                owner.DisplayName,
                DestinationName(target.Symbol));
        }

        private void ReportActiveOwnershipAcrossBoundary(SyntaxNode syntax)
        {
            foreach (HandleState handle in _handles.Values)
            {
                if (!IsHandleEnded(handle))
                {
                    RecordGenerationLiveness(
                        handle,
                        GenerationLivenessKind.UnknownRetention,
                        handle.DisplayName + " -> an asynchronous boundary");
                    Report(NativeAllocationDiagnosticDescriptors.AcrossAsync, syntax, handle.DisplayName);
                }
            }

            foreach (TransferState ownership in _transfers.Values)
            {
                if (ownership.Kind is not (OwnershipKind.Workspace or OwnershipKind.WorkspaceBorrow)
                    || ownership.Status is not (TransferStatus.Active or TransferStatus.Ambiguous))
                {
                    continue;
                }

                Report(
                    NativeAllocationDiagnosticDescriptors.WorkspaceAlias,
                    syntax,
                    ownership.DisplayName,
                    "an asynchronous boundary");
            }
        }

        private void ReportActiveExit(SyntaxNode syntax)
        {
            foreach (HandleState handle in _handles.Values)
            {
                if (!IsHandleEnded(handle)
                    && !handle.IsUsing
                    && !handle.IsBorrowed
                    && !handle.Owner.IsRegion
                    && !(handle.Owner.IsArena && handle.Owner.IsUsing))
                {
                    Report(
                        NativeAllocationDiagnosticDescriptors.LifetimeEscape,
                        syntax,
                        handle.DisplayName);
                }
            }

            foreach (OwnerState owner in _owners.Values)
            {
                if (!owner.IsExternalReceiver
                    && !owner.IsField
                    && !owner.IsUsing
                    && !owner.IsRegion
                    && (owner.RequiresDeterministicReturn || owner.Retired)
                    && !IsOwnerEnded(owner))
                {
                    Report(
                        NativeAllocationDiagnosticDescriptors.LifetimeEscape,
                        syntax,
                        owner.DisplayName);
                }
            }
        }

        private OwnerState? GetOwner(IOperation? operation)
        {
            if (operation is null)
            {
                return null;
            }

            ISymbol? symbol = GetSymbol(operation) ?? GetSemanticSymbol(operation);
            if (symbol is not null && _owners.TryGetValue(symbol, out OwnerState? existing))
            {
                return existing;
            }

            SemanticModel model = _context.Compilation.GetSemanticModel(operation.Syntax.SyntaxTree);
            ITypeSymbol? type = operation.Type
                ?? (symbol as ILocalSymbol)?.Type
                ?? model.GetTypeInfo(operation.Syntax, _context.CancellationToken).Type;
            if (!IsOwnerType(type))
            {
                return null;
            }

            OwnerState owner = new(
                symbol,
                type!,
                IsNativeRegion(type),
                IsNativeArena(type),
                isUsing: false,
                symbol is IFieldSymbol,
                requiresDeterministicReturn: false,
                operation.Syntax);
            owner.CanAssumeActiveWhenAbsent = symbol switch
            {
                IParameterSymbol => true,
                IFieldSymbol field => IsStableFieldOwner(field),
                IPropertySymbol { IsStatic: true, Name: "Shared" } property when IsNativePool(property.ContainingType) => true,
                _ => false
            };
            if (symbol is not null)
            {
                owner.IsExternalReceiver = _context is OperationContextAdapter
                    || _isStandaloneClosureAnalysis
                    || operation.Syntax.Ancestors().Any(node => node is AnonymousFunctionExpressionSyntax)
                    || !IsSymbolDeclaredInsideAnalysisRoot(symbol);
                _owners[symbol] = owner;
            }

            return owner;
        }

        private OwnerState GetOrCreateSharedPoolOwner(INamedTypeSymbol poolType, SyntaxNode syntax)
        {
            IPropertySymbol? shared = poolType.GetMembers("Shared").OfType<IPropertySymbol>().FirstOrDefault();
            if (shared is not null && _owners.TryGetValue(shared, out OwnerState? existing))
            {
                return existing;
            }

            OwnerState owner = new(
                shared,
                poolType,
                isRegion: false,
                isArena: false,
                isUsing: false,
                isField: false,
                requiresDeterministicReturn: false,
                syntax)
            {
                CanAssumeActiveWhenAbsent = true,
                IsExternalReceiver = true
            };
            if (shared is not null)
            {
                _owners[shared] = owner;
            }

            return owner;
        }

        // NativePool<T>.Shared is the calling thread's pool: a local copy borrows it
        // like a pool parameter, with no disposal obligation of its own.
        private bool TryRegisterSharedPoolLocal(Target target, IOperation value)
        {
            if (target.Symbol is not ILocalSymbol local
                || Unwrap(value) is not IPropertyReferenceOperation { Property: { IsStatic: true, Name: "Shared" } property }
                || !IsNativePool(property.ContainingType))
            {
                return false;
            }

            _owners[local] = new OwnerState(
                local,
                local.Type,
                isRegion: false,
                isArena: false,
                isUsing: false,
                isField: false,
                requiresDeterministicReturn: false,
                target.Syntax)
            {
                CanAssumeActiveWhenAbsent = true,
                IsExternalReceiver = true
            };
            return true;
        }

        private bool IsStableFieldOwner(IFieldSymbol field) =>
            field.IsReadOnly
            && !field.IsStatic
            && !IsNativeRegion(field.Type)
            && HasFieldLifetimePath(field);

        private bool IsSymbolDeclaredInsideAnalysisRoot(ISymbol symbol)
        {
            if (_analysisRootOperation is null)
            {
                return false;
            }

            SyntaxTree rootTree = _analysisRootOperation.Syntax.SyntaxTree;
            TextSpan rootSpan = _analysisRootOperation.Syntax.Span;
            foreach (SyntaxReference reference in symbol.DeclaringSyntaxReferences)
            {
                SyntaxNode declaration = reference.GetSyntax(_context.CancellationToken);
                if (ReferenceEquals(declaration.SyntaxTree, rootTree)
                    && rootSpan.Contains(declaration.SpanStart))
                {
                    return true;
                }
            }

            return false;
        }

        private ISymbol? GetSemanticSymbol(IOperation operation)
        {
            SemanticModel model = _context.Compilation.GetSemanticModel(operation.Syntax.SyntaxTree);
            return model.GetSymbolInfo(operation.Syntax, _context.CancellationToken).Symbol;
        }

        private HandleState? GetHandle(IOperation? operation)
        {
            if (operation is null || !IsHandleType(operation.Type))
            {
                return null;
            }

            ISymbol? symbol = GetSymbol(operation);
            if (symbol is null && operation is IFlowCaptureReferenceOperation capture)
            {
                _usingCaptures.TryGetValue(capture.Id, out symbol);
            }

            if (symbol is not null && _handles.TryGetValue(symbol, out HandleState? existing))
            {
                return existing;
            }

            OwnerState owner = new(
                symbol: null,
                operation.Type!,
                IsNativeLocal(operation.Type),
                isArena: false,
                isUsing: false,
                isField: false,
                requiresDeterministicReturn: false,
                operation.Syntax);
            HandleState handle = new(symbol, owner, 0, isUsing: false, operation.Syntax)
            {
                // A lease passed by in, ref or ref readonly stays owned by the caller.
                IsBorrowed = symbol is IParameterSymbol { RefKind: RefKind.In or RefKind.Ref or RefKind.RefReadOnlyParameter }
            };
            if (symbol is not null)
            {
                _handles[symbol] = handle;
            }

            // A positional or var-deconstruct pattern variable ("is (var alias, _)", "is var (alias, _)") has no pattern or
            // Deconstruct operation after lowering: its first read finds the copy here. It is reported once and does not own.
            if (symbol is ILocalSymbol { DeclaringSyntaxReferences.Length: 1 } local
                && local.DeclaringSyntaxReferences[0].GetSyntax(_context.CancellationToken) is SingleVariableDesignationSyntax designation
                && IsPatternVariableDesignation(designation))
            {
                handle.IsBorrowed = true;
                if (!_suppressDiagnostics)
                {
                    _visitedPatternLocals.Add(local);
                }

                Report(
                    NativeAllocationDiagnosticDescriptors.HandleAlias,
                    designation,
                    FindPatternInputSyntaxText(designation, operation.Type!),
                    designation.Identifier.ValueText);
            }

            return handle;
        }

        private bool HasFieldLifetimePath(IFieldSymbol field) =>
            HasFieldDisposalPath(field)
            || HasFieldRetirementPath(field);

        private bool HasFieldRetirementPath(IFieldSymbol field) =>
            _symbols.ProvenPoolRetirementFields.GetOrAdd(
                field,
                candidate =>
                {
                    IFieldSymbol poolField = (IFieldSymbol)candidate;
                    return IsNativePool(poolField.Type)
                        && !poolField.IsStatic
                        && poolField.IsReadOnly
                        && poolField.DeclaredAccessibility == Accessibility.Private
                        && poolField.ContainingType.IsSealed
                        && IsDirectFieldInitialization(poolField)
                        && GetFieldRetirementMethod(poolField, "Retire") is not null
                        && GetFieldRetirementMethod(poolField, "ReleaseRetiredStorage") is not null;
                });

        private bool IsCurrentFieldRetirementMethod(
            IFieldSymbol field,
            string operation)
        {
            IMethodSymbol? method = GetFieldRetirementMethod(
                field,
                operation);
            return method is not null
                && SymbolEqualityComparer.Default.Equals(
                    method,
                    _context.OwningSymbol);
        }

        private IMethodSymbol? GetFieldRetirementMethod(
            IFieldSymbol field,
            string operation)
        {
            if (string.Equals(operation, "Retire", StringComparison.Ordinal))
            {
                return field.ContainingType.GetMembers("Retire")
                    .OfType<IMethodSymbol>()
                    .FirstOrDefault(method =>
                        IsExactRetirementBoundary(method)
                        && MethodDirectlyCallsFieldOperation(
                            method,
                            field,
                            operation));
            }

            IMethodSymbol? contract = _symbols.Disposable
                .GetMembers("Dispose")
                .OfType<IMethodSymbol>()
                .FirstOrDefault();
            IMethodSymbol? implementation = contract is null
                ? null
                : field.ContainingType
                    .FindImplementationForInterfaceMember(contract)
                    as IMethodSymbol;
            return implementation is not null
                && IsExactRetirementBoundary(implementation)
                && MethodDirectlyCallsFieldOperation(
                    implementation,
                    field,
                    operation)
                    ? implementation
                    : null;
        }

        private static bool IsExactRetirementBoundary(
            IMethodSymbol method) =>
            !method.IsStatic
            && !method.IsAsync
            && !method.IsGenericMethod
            && method.ReturnsVoid
            && method.Parameters.Length == 0
            && method.DeclaringSyntaxReferences.Length == 1;

        private bool MethodDirectlyCallsFieldOperation(
            IMethodSymbol method,
            IFieldSymbol field,
            string operation)
        {
            SyntaxNode declaration = method.DeclaringSyntaxReferences[0]
                .GetSyntax(_context.CancellationToken);
            if (declaration is not MethodDeclarationSyntax
                {
                    ExpressionBody: not null
                }
                && declaration is not MethodDeclarationSyntax
                {
                    Body.Statements.Count: 1
                })
            {
                return false;
            }

            SemanticModel model = _context.Compilation.GetSemanticModel(
                declaration.SyntaxTree);
            IOperation? body = model.GetOperation(
                declaration,
                _context.CancellationToken);
            if (body is null)
            {
                return false;
            }

            FieldInvocationWalker walker = new();
            walker.Visit(body);
            return walker.Invocations.Count(invocation => string.Equals(invocation.TargetMethod.Name, operation, StringComparison.Ordinal) && IsNativePool(
                    invocation.TargetMethod.ContainingType)
                && Unwrap(invocation.Instance)
                    is IFieldReferenceOperation reference
                && SymbolEqualityComparer.Default.Equals(
                    reference.Field,
                    field)) == 1;
        }

        private bool IsDirectFieldInitialization(IFieldSymbol field)
        {
            foreach (SyntaxReference reference in
                field.DeclaringSyntaxReferences)
            {
                if (reference.GetSyntax(_context.CancellationToken)
                        is not VariableDeclaratorSyntax
                        {
                            Initializer.Value: ExpressionSyntax value
                        })
                {
                    continue;
                }

                SemanticModel model = _context.Compilation
                    .GetSemanticModel(value.SyntaxTree);
                if (Unwrap(model.GetOperation(
                        value,
                        _context.CancellationToken))
                        is IObjectCreationOperation creation
                    && IsNativePool(creation.Type))
                {
                    return true;
                }
            }

            return false;
        }

        private bool HasFieldDisposalPath(IFieldSymbol field)
        {
            if (!field.ContainingType.AllInterfaces.Contains(_symbols.Disposable, SymbolEqualityComparer.Default))
            {
                return false;
            }

            IMethodSymbol? interfaceDispose = _symbols.Disposable.GetMembers("Dispose").OfType<IMethodSymbol>().FirstOrDefault();
            return interfaceDispose is not null
                && field.ContainingType.FindImplementationForInterfaceMember(interfaceDispose) is IMethodSymbol implementation
                && MethodDisposesField(implementation, field, new HashSet<ISymbol>(SymbolEqualityComparer.Default));
        }

        private bool MethodDisposesField(
            IMethodSymbol method,
            IFieldSymbol field,
            HashSet<ISymbol> visiting,
            bool? knownBoolean = null)
        {
            if (!visiting.Add(method) || method.DeclaringSyntaxReferences.Length == 0)
            {
                return false;
            }

            try
            {
                SyntaxNode declaration = method.DeclaringSyntaxReferences[0].GetSyntax(_context.CancellationToken);
                SemanticModel model = _context.Compilation.GetSemanticModel(declaration.SyntaxTree);
                if (model.GetOperation(declaration, _context.CancellationToken) is not IMethodBodyOperation body)
                {
                    return false;
                }

                ControlFlowGraph graph = ControlFlowGraph.Create(body, _context.CancellationToken);
                BasicBlock entry = graph.Blocks[0];
                Dictionary<BasicBlock, bool> inStates = new();
                Dictionary<BasicBlock, bool> outStates = new();
                Queue<BasicBlock> work = new([entry]);

                while (work.Count != 0)
                {
                    _context.CancellationToken.ThrowIfCancellationRequested();
                    BasicBlock block = work.Dequeue();
                    bool incoming;
                    if (block == entry)
                    {
                        incoming = false;
                    }
                    else
                    {
                        bool[] predecessors = block.Predecessors
                            .Where(branch => branch.Source is not null
                                && outStates.ContainsKey(branch.Source)
                                && FieldSuccessors(graph, branch.Source!, method, knownBoolean).Contains(block))
                            .Select(branch => ApplyFieldFinalizers(
                                graph,
                                branch.Source!,
                                block,
                                outStates[branch.Source!]
                                    || BranchProvesFieldNull(
                                        branch.Source!,
                                        block,
                                        field),
                                field,
                                visiting,
                                method,
                                knownBoolean))
                            .ToArray();
                        if (predecessors.Length == 0)
                        {
                            continue;
                        }

                        incoming = predecessors.All(value => value);
                    }

                    if (inStates.TryGetValue(block, out bool oldIncoming) && oldIncoming == incoming)
                    {
                        continue;
                    }

                    inStates[block] = incoming;
                    bool outgoing = incoming || BlockDisposesField(block, field, visiting);
                    bool changed = !outStates.TryGetValue(block, out bool oldOutgoing) || oldOutgoing != outgoing;
                    outStates[block] = outgoing;
                    if (changed)
                    {
                        foreach (BasicBlock successor in FieldSuccessors(graph, block, method, knownBoolean))
                        {
                            work.Enqueue(successor);
                        }
                    }
                }

                return graph.Blocks
                    .Where(block => block.Kind == BasicBlockKind.Exit && outStates.ContainsKey(block))
                    .Select(block => outStates[block])
                    .All(value => value);
            }
            finally
            {
                visiting.Remove(method);
            }
        }

        private bool ApplyFieldFinalizers(
            ControlFlowGraph graph,
            BasicBlock source,
            BasicBlock destination,
            bool state,
            IFieldSymbol field,
            HashSet<ISymbol> visiting,
            IMethodSymbol method,
            bool? knownBoolean)
        {
            foreach (ControlFlowRegion pair in graph.Root.NestedRegions
                .SelectMany(FlattenRegions)
                .Where(region => region.Kind == ControlFlowRegionKind.TryAndFinally))
            {
                ControlFlowRegion? tryRegion = pair.NestedRegions.FirstOrDefault(region => region.Kind == ControlFlowRegionKind.Try);
                ControlFlowRegion? finallyRegion = pair.NestedRegions.FirstOrDefault(region => region.Kind == ControlFlowRegionKind.Finally);
                if (tryRegion is null || finallyRegion is null
                    || !ContainsBlock(tryRegion, source.Ordinal)
                    || ContainsBlock(pair, destination.Ordinal))
                {
                    continue;
                }

                state |= FieldRegionDisposesOnEveryPath(graph, finallyRegion, field, visiting, method, knownBoolean);
            }

            return state;
        }

        private bool BlockDisposesField(BasicBlock block, IFieldSymbol field, HashSet<ISymbol> visiting)
        {
            FieldInvocationWalker walker = new();
            foreach (IOperation operation in block.Operations)
            {
                walker.Visit(operation);
            }

            if (block.BranchValue is not null)
            {
                walker.Visit(block.BranchValue);
            }

            return walker.Invocations.Any(invocation => InvocationDisposesField(invocation, field, visiting));
        }

        private static IEnumerable<BasicBlock> FieldSuccessors(
            ControlFlowGraph graph,
            BasicBlock block,
            IMethodSymbol method,
            bool? knownBoolean)
        {
            IEnumerable<BasicBlock> successors = GraphSuccessors(graph, block);
            if (!knownBoolean.HasValue)
            {
                return successors;
            }

            IParameterSymbol? booleanParameter = method.Parameters
                .FirstOrDefault(parameter => parameter.Type.SpecialType == SpecialType.System_Boolean);
            if (booleanParameter is null
                || !IsKnownBooleanBranch(block, booleanParameter))
            {
                return successors;
            }

            bool branchIsNegated = block.BranchValue?.Syntax.ToString().TrimStart().StartsWith("!", StringComparison.Ordinal) == true;
            bool branchValue = branchIsNegated ? !knownBoolean.Value : knownBoolean.Value;
            BasicBlock? chosen = branchValue
                ? block.FallThroughSuccessor?.Destination
                : block.ConditionalSuccessor?.Destination;
            return chosen is null
                ? successors
                : successors.Where(successor => ReferenceEquals(successor, chosen));
        }

        private bool BranchProvesFieldNull(
            BasicBlock source,
            BasicBlock destination,
            IFieldSymbol field)
        {
            IOperation? operand;
            bool trueMeansNull;
            if (source.BranchValue is IIsNullOperation isNull)
            {
                operand = isNull.Operand;
                trueMeansNull = true;
            }
            else if (source.BranchValue is IPropertyReferenceOperation property
                && IsNullableMember(property.Property, "HasValue"))
            {
                operand = property.Instance;
                trueMeansNull = false;
            }
            else
            {
                return false;
            }
            if (operand is null || !SymbolEqualityComparer.Default.Equals(
                    GetSymbol(Unwrap(operand)) ?? GetSemanticSymbol(operand), field))
            {
                return false;
            }

            BasicBlock? trueDestination = source.ConditionKind switch
            {
                ControlFlowConditionKind.WhenTrue =>
                    source.ConditionalSuccessor?.Destination,
                ControlFlowConditionKind.WhenFalse =>
                    source.FallThroughSuccessor?.Destination,
                _ => null
            };
            // Roslyn can merge an empty presence branch into the same successor.
            // That successor is then reachable with a live field as well as null;
            // the null edge alone cannot establish cleanup for the merged block.
            if (trueDestination is null
                || ReferenceEquals(source.ConditionalSuccessor?.Destination,
                    source.FallThroughSuccessor?.Destination))
            {
                return false;
            }
            BasicBlock? nullDestination = trueMeansNull ? trueDestination
                : ReferenceEquals(trueDestination, source.ConditionalSuccessor?.Destination)
                    ? source.FallThroughSuccessor?.Destination : source.ConditionalSuccessor?.Destination;
            return ReferenceEquals(
                nullDestination,
                destination);
        }

        private static bool IsKnownBooleanBranch(BasicBlock block, IParameterSymbol parameter)
        {
            if (IsParameterReference(block.BranchValue, parameter))
            {
                return true;
            }

            string text = block.BranchValue?.Syntax.ToString().Trim() ?? string.Empty;
            return string.Equals(text, parameter.Name, StringComparison.Ordinal) || string.Equals(text, "!" + parameter.Name, StringComparison.Ordinal);
        }

        private bool FieldRegionDisposesOnEveryPath(
            ControlFlowGraph graph,
            ControlFlowRegion region,
            IFieldSymbol field,
            HashSet<ISymbol> visiting,
            IMethodSymbol method,
            bool? knownBoolean)
        {
            BasicBlock[] blocks = graph.Blocks
                .Where(block => ContainsBlock(region, block.Ordinal))
                .ToArray();
            if (blocks.Length == 0)
            {
                return false;
            }

            HashSet<BasicBlock> members = [.. blocks];
            BasicBlock[] entries = blocks
                .Where(block => block.Predecessors.All(branch => branch.Source is null || !members.Contains(branch.Source)))
                .ToArray();
            if (entries.Length == 0)
            {
                entries = [blocks[0]];
            }

            Dictionary<BasicBlock, bool> incoming = new();
            Dictionary<BasicBlock, bool> outgoing = new();
            Dictionary<BasicBlock, bool> blockDisposes = new();
            Dictionary<BasicBlock, BasicBlock[]> fieldSuccessors = new();
            BasicBlock[] GetSuccessors(BasicBlock current) =>
                fieldSuccessors.TryGetValue(current, out BasicBlock[]? cached)
                    ? cached
                    : fieldSuccessors[current] = FieldSuccessors(graph, current, method, knownBoolean).ToArray();
            bool Disposes(BasicBlock current) =>
                blockDisposes.TryGetValue(current, out bool cached)
                    ? cached
                    : blockDisposes[current] = BlockDisposesField(current, field, visiting);

            Queue<BasicBlock> work = new(entries);
            while (work.Count != 0)
            {
                BasicBlock block = work.Dequeue();
                bool state = !entries.Contains(block)
                    && block.Predecessors
                        .Where(branch => branch.Source is not null
                            && members.Contains(branch.Source)
                            && outgoing.ContainsKey(branch.Source)
                            && GetSuccessors(branch.Source!).Contains(block))
                        .Select(branch => outgoing[branch.Source!]
                            || BranchProvesFieldNull(branch.Source!, block, field))
                        .DefaultIfEmpty(false)
                        .All(static value => value);
                bool changed = !incoming.TryGetValue(block, out bool previousIncoming) || previousIncoming != state;
                incoming[block] = state;
                outgoing[block] = state || Disposes(block);
                if (changed)
                {
                    foreach (BasicBlock successor in GetSuccessors(block).Where(members.Contains))
                    {
                        work.Enqueue(successor);
                    }
                }
            }

            BasicBlock[] exits = blocks
                .Where(block => outgoing.ContainsKey(block)
                    && GetSuccessors(block).All(successor => !members.Contains(successor)))
                .ToArray();
            return exits.Length != 0 && exits.All(block => outgoing.TryGetValue(block, out bool state) && state);
        }

        private bool InvocationDisposesField(
            IInvocationOperation invocation,
            IFieldSymbol field,
            HashSet<ISymbol> visiting)
        {
            IOperation? receiver = Unwrap(invocation.Instance);
            if ((receiver is IFieldReferenceOperation fieldReference
                    && SymbolEqualityComparer.Default.Equals(
                        fieldReference.Field,
                        field)
                || receiver is IFlowCaptureReferenceOperation
                    && SymbolEqualityComparer.Default.Equals(
                        GetSemanticSymbol(receiver),
                        field))
                && ToLifecycleEffect(invocation.TargetMethod.Name) is not null)
            {
                return true;
            }

            if (receiver is IInstanceReferenceOperation
                && invocation.TargetMethod.DeclaringSyntaxReferences.Length != 0)
            {
                IMethodSymbol target = ResolveMostDerivedMethod(invocation.TargetMethod, field);
                bool? knownBoolean = invocation.Arguments.Length == 1
                    && invocation.Arguments[0].Value.ConstantValue.HasValue
                    && invocation.Arguments[0].Value.ConstantValue.Value is bool value
                    ? value
                    : null;
                return MethodDisposesField(target, field, visiting, knownBoolean);
            }

            return false;
        }

        private static IMethodSymbol ResolveMostDerivedMethod(IMethodSymbol method, IFieldSymbol field) =>
            !method.IsVirtual && !method.IsOverride
                ? method
                : field.ContainingType.GetMembers(method.Name)
                    .OfType<IMethodSymbol>()
                    .FirstOrDefault(candidate => candidate.Parameters.Length == method.Parameters.Length
                        && candidate.Parameters.Select(static parameter => parameter.Type)
                            .SequenceEqual(method.Parameters.Select(static parameter => parameter.Type), SymbolEqualityComparer.Default))
                    ?? method;

        private string? GetLifecycleEffect(IMethodSymbol method, IParameterSymbol? parameter)
        {
            if (parameter is null || !method.ReturnsVoid || method.DeclaringSyntaxReferences.Length != 1)
            {
                return null;
            }

            string cacheKey = method.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) + "|" + parameter.Name;
            if (_symbols.LifecycleSummaries.TryGetValue(cacheKey, out string? cached))
            {
                return cached;
            }

            if (!_lifecycleSummaryVisiting.Add(cacheKey))
            {
                return null;
            }

            try
            {
                string? result = AnalyzeLifecycleSummary(method, parameter);
                _symbols.LifecycleSummaries[cacheKey] = result;
                return result;
            }
            finally
            {
                _lifecycleSummaryVisiting.Remove(cacheKey);
            }
        }

        private bool IsNonRetainingOwnerParameter(
            IMethodSymbol method,
            IParameterSymbol? parameter)
        {
            if (parameter is null
                || (!IsNativePool(parameter.Type)
                    && !IsNativeArena(parameter.Type))
                || parameter.RefKind != RefKind.None
                || method.IsAsync
                || method.DeclaringSyntaxReferences.Length != 1)
            {
                return false;
            }

            string cacheKey = method.ToDisplayString(
                SymbolDisplayFormat.FullyQualifiedFormat)
                + "|borrow|"
                + parameter.Name;
            if (_symbols.NonRetainingOwnerParameters.TryGetValue(
                cacheKey,
                out bool cached))
            {
                return cached;
            }

            if (!_nonRetainingOwnerParameterVisiting.Add(cacheKey))
            {
                return false;
            }

            try
            {
                SyntaxNode syntax = method.DeclaringSyntaxReferences[0]
                    .GetSyntax(_context.CancellationToken);
                if (syntax.DescendantNodes().Any(node =>
                    node is AwaitExpressionSyntax
                        or YieldStatementSyntax))
                {
                    _symbols.NonRetainingOwnerParameters[cacheKey] = false;
                    return false;
                }

                SemanticModel model = _context.Compilation.GetSemanticModel(
                    syntax.SyntaxTree);
                IOperation? operation = model.GetOperation(
                    syntax,
                    _context.CancellationToken);
                if (operation is null)
                {
                    _symbols.NonRetainingOwnerParameters[cacheKey] = false;
                    return false;
                }

                bool result = operation.DescendantsAndSelf()
                    .OfType<IParameterReferenceOperation>()
                    .Where(reference => SymbolEqualityComparer.Default.Equals(
                        reference.Parameter,
                        parameter))
                    .All(reference => IsNonRetainingOwnerReference(
                        reference,
                        syntax));
                _symbols.NonRetainingOwnerParameters[cacheKey] = result;
                return result;
            }
            finally
            {
                _nonRetainingOwnerParameterVisiting.Remove(cacheKey);
            }
        }

        private bool IsNonRetainingOwnerReference(
            IParameterReferenceOperation reference,
            SyntaxNode methodSyntax)
        {
            for (IOperation? ancestor = reference.Parent;
                ancestor is not null;
                ancestor = ancestor.Parent)
            {
                if (ancestor.Syntax == methodSyntax)
                {
                    break;
                }

                if (ancestor is IAnonymousFunctionOperation
                    or ILocalFunctionOperation)
                {
                    return false;
                }
            }

            IOperation current = SkipWrappers(reference);

            if (current.Parent is IInvocationOperation invocation
                && ReferenceEquals(Unwrap(invocation.Instance), reference))
            {
                return IsApprovedBorrowedOwnerInvocation(invocation);
            }

            if (current.Parent is not IArgumentOperation argument)
            {
                return false;
            }

            if (argument.Parent is IObjectCreationOperation mapCtor
                && NativeSymbols.Is(mapCtor.Type, _symbols.NativeMap))
            {
                return true;
            }

            if (argument.Parent is not IInvocationOperation call)
            {
                return false;
            }

            return IsApprovedBorrowedOwnerFactoryArgument(call, argument)
                || IsNonRetainingOwnerParameter(
                    call.TargetMethod,
                    argument.Parameter);
        }

        private bool IsApprovedBorrowedOwnerInvocation(
            IInvocationOperation invocation)
        {
            if (IsTransferFactoryInvocation(invocation)
                || IsBuilderFactoryOperation(invocation)
                || IsNativeObjectOwnerBorrowInvocation(invocation))
            {
                return true;
            }

            string name = invocation.TargetMethod.Name;
            if (IsNativePool(invocation.TargetMethod.ContainingType))
            {
                return IsPoolProcess(invocation) || AcquisitionName(invocation.TargetMethod) is "Rent" or "TryRent" or "GetStatistics"
                    or "CaptureDiagnosticSnapshot" or "CapturePreparedSnapshot";
            }

            return IsNativeArena(invocation.TargetMethod.ContainingType)
                && name is "GetStatistics"
                    or "CaptureDiagnosticSnapshot" or "CapturePreparedSnapshot" or "CaptureRetentionSnapshot";
        }

        private bool IsPoolProcess(IInvocationOperation invocation) =>
            string.Equals(invocation.TargetMethod.Name, "Process", StringComparison.Ordinal)
            && NativeSymbols.Is(invocation.TargetMethod.ContainingType, _symbols.Pool);

        private bool IsApprovedBorrowedOwnerFactoryArgument(
            IInvocationOperation invocation,
            IArgumentOperation argument)
        {
            if (IsNativeObjectOwnerBorrowInvocation(invocation))
            {
                return true;
            }

            if (argument.Parameter?.RefKind != RefKind.None)
            {
                return false;
            }

            return (IsNativePool(argument.Parameter.Type)
                    || IsNativeArena(argument.Parameter.Type))
                && (IsTransferFactoryInvocation(invocation)
                    || IsBuilderFactoryOperation(invocation));
        }

        private static bool IsNativeObjectOwnerBorrowInvocation(IInvocationOperation invocation)
        {
            IMethodSymbol method = invocation.TargetMethod.ReducedFrom ?? invocation.TargetMethod;
            INamedTypeSymbol? containing = method.ContainingType;
            if (containing is null)
            {
                return false;
            }

            if (string.Equals(containing.ContainingNamespace?.ToDisplayString(), "Supprocom.NativeAllocationManagement", StringComparison.Ordinal))
            {
                if (containing.MetadataName is "NativeText" or "NativeList`1" or "INativeObject`1" or "NativeMap`2" or "NativeMapUtf8Extensions" or "NativeSharedRing")
                {
                    return true;
                }

                if (containing.MetadataName is "NativePool`1" or "NativeArena" or "NativeRegion" or "NativeUtf8Table"
                    && method.Name is "New" or "AllocateObject" or "ResolveObject" or "ResolveObjectRef" or "ObjectViewOwner" or "FreeObject"
                        or "Add" or "TryGetId" or "Contains" or "Equals" or "ToString")
                {
                    return true;
                }
            }

            foreach (AttributeData attr in containing.GetAttributes())
            {
                string? attrName = attr.AttributeClass?.ToDisplayString();
                if (string.Equals(attrName, "Supprocom.NativeAllocationManagement.NativeObjectViewAttribute", StringComparison.Ordinal))
                {
                    return true;
                }

                if (string.Equals(attrName, "System.CodeDom.Compiler.GeneratedCodeAttribute", StringComparison.Ordinal)
                    && attr.ConstructorArguments.Length >= 1
                    && string.Equals(attr.ConstructorArguments[0].Value as string, "Supprocom.NativeAllocationManagement.Generators", StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        private static readonly HashSet<string> s_lifecycleEffectNames = new(StringComparer.Ordinal)
        {
            "ReturnMemoryToNativeMemory",
            "ReturnMemoryToGarbageCollector",
            "ReleaseLeasesToNativeMemory",
            "Reset",
            "ReleaseLeasesToGarbageCollector",
            "LeaseFromMemory",
            "RecycleScoped",
            "Dispose",
        };

        private static string? ToLifecycleEffect(string methodName) =>
            s_lifecycleEffectNames.Contains(methodName) ? methodName : null;

        private string? AnalyzeLifecycleSummary(IMethodSymbol method, IParameterSymbol parameter)
        {
            if (method.DeclaringSyntaxReferences.Length != 1)
            {
                return null;
            }

            SyntaxNode syntax = method.DeclaringSyntaxReferences[0].GetSyntax(_context.CancellationToken);
            if (syntax.DescendantNodes().OfType<CatchClauseSyntax>().Any())
            {
                return null;
            }

            SemanticModel model = _context.Compilation.GetSemanticModel(syntax.SyntaxTree);
            if (model.GetOperation(syntax, _context.CancellationToken) is not IMethodBodyOperation body)
            {
                return null;
            }

            ControlFlowGraph graph;
            try
            {
                graph = ControlFlowGraph.Create(body, _context.CancellationToken);
            }
            catch (ArgumentException)
            {
                return null;
            }

            BasicBlock entry = graph.Blocks[0];
            Dictionary<BasicBlock, LifecycleSummaryState> entryStates = new();
            Dictionary<BasicBlock, LifecycleSummaryState> exitStates = new();
            Queue<BasicBlock> work = new([entry]);
            while (work.Count != 0)
            {
                _context.CancellationToken.ThrowIfCancellationRequested();
                BasicBlock block = work.Dequeue();
                LifecycleSummaryState incoming;
                if (block == entry)
                {
                    incoming = new();
                }
                else
                {
                    LifecycleSummaryState[] predecessorStates = block.Predecessors
                        .Where(branch => branch.Source is not null && exitStates.ContainsKey(branch.Source))
                        .Select(branch => exitStates[branch.Source!])
                        .ToArray();
                    if (predecessorStates.Length == 0)
                    {
                        continue;
                    }

                    incoming = LifecycleSummaryState.Merge(predecessorStates);
                }

                if (entryStates.TryGetValue(block, out LifecycleSummaryState? oldEntry)
                    && oldEntry.EquivalentTo(incoming))
                {
                    continue;
                }

                entryStates[block] = incoming.Clone();
                LifecycleSummaryState outgoing = incoming.Clone();
                LifecycleSummaryWalker walker = new(parameter, GetLifecycleEffect);
                foreach (IOperation operation in block.Operations)
                {
                    walker.Visit(operation);
                }

                if (block.BranchValue is not null)
                {
                    walker.Visit(block.BranchValue);
                }

                if (walker.Unknown)
                {
                    outgoing.Unknown = true;
                }

                foreach (string effect in walker.Effects)
                {
                    if (outgoing.Unknown || outgoing.Effect is not null)
                    {
                        outgoing.Unknown = true;
                    }
                    else
                    {
                        outgoing.Effect = effect;
                    }
                }

                bool changed = !exitStates.TryGetValue(block, out LifecycleSummaryState? oldExit)
                    || !oldExit.EquivalentTo(outgoing);
                exitStates[block] = outgoing;
                if (changed)
                {
                    foreach (BasicBlock successor in GraphSuccessors(graph, block))
                    {
                        work.Enqueue(successor);
                    }
                }
            }

            LifecycleSummaryState[] exits = graph.Blocks
                .Where(block => block.Kind == BasicBlockKind.Exit && exitStates.ContainsKey(block))
                .Select(block => exitStates[block])
                .ToArray();
            if (exits.Length == 0 || exits.Any(static state => state.Unknown || state.Effect is null))
            {
                return null;
            }

            string? effectAtFirstExit = exits[0].Effect;
            return exits.All(state => string.Equals(state.Effect, effectAtFirstExit, StringComparison.Ordinal))
                ? effectAtFirstExit
                : null;
        }

        private sealed class LifecycleSummaryState
        {
            internal string? Effect { get; set; }
            internal bool Unknown { get; set; }

            internal LifecycleSummaryState Clone() =>
                new() { Effect = Effect, Unknown = Unknown };

            internal bool EquivalentTo(LifecycleSummaryState other) =>
                string.Equals(Effect, other.Effect, StringComparison.Ordinal) && Unknown == other.Unknown;

            internal static LifecycleSummaryState Merge(IEnumerable<LifecycleSummaryState> states)
            {
                LifecycleSummaryState[] paths = states.ToArray();
                LifecycleSummaryState merged = new();
                foreach (LifecycleSummaryState path in paths)
                {
                    if (path.Unknown)
                    {
                        merged.Unknown = true;
                        continue;
                    }

                    if (merged.Effect is null)
                    {
                        merged.Effect = path.Effect;
                    }
                    else if (path.Effect is null || !string.Equals(path.Effect, merged.Effect, StringComparison.Ordinal))
                    {
                        merged.Unknown = true;
                    }
                }

                if (paths.Any(static path => path.Effect is null)
                    && paths.Any(static path => path.Effect is not null))
                {
                    merged.Unknown = true;
                }

                return merged;
            }
        }

        private sealed class LifecycleSummaryWalker(
            IParameterSymbol _parameter,
            Func<IMethodSymbol, IParameterSymbol?, string?> _resolveNestedLifecycleEffect) : OperationWalker
        {
            internal bool Unknown { get; private set; }
            internal List<string> Effects { get; } = [];

            public override void VisitInvocation(IInvocationOperation operation)
            {
                string? effect = ToLifecycleEffect(operation.TargetMethod.Name);
                IOperation? receiver = Unwrap(operation.Instance);
                bool exactReceiver = receiver is IParameterReferenceOperation parameterReference
                    && SymbolEqualityComparer.Default.Equals(parameterReference.Parameter, _parameter);
                if (effect is not null && exactReceiver)
                {
                    Effects.Add(effect);
                }
                else if (effect is null
                    && operation.TargetMethod.ReturnsVoid
                    && operation.Arguments.Count(argument => IsParameterReference(argument.Value, _parameter)) == 1)
                {
                    IArgumentOperation argument = operation.Arguments.First(argument => IsParameterReference(argument.Value, _parameter));
                    string? nestedEffect = _resolveNestedLifecycleEffect(operation.TargetMethod, argument.Parameter);
                    if (nestedEffect is not null
                        && !ContainsParameterReference(operation.Instance, _parameter)
                        && !operation.Arguments.Any(other => other != argument && ContainsParameterReference(other.Value, _parameter)))
                    {
                        Effects.Add(nestedEffect);
                    }
                    else
                    {
                        Unknown = true;
                    }
                }
                else if (ContainsParameterReference(operation.Instance, _parameter)
                    || operation.Arguments.Any(argument => ContainsParameterReference(argument.Value, _parameter)))
                {
                    Unknown = true;
                }

                base.VisitInvocation(operation);
            }

            public override void VisitSimpleAssignment(ISimpleAssignmentOperation operation)
            {
                if (IsParameterReference(operation.Target, _parameter)
                    || ContainsParameterReference(operation.Value, _parameter))
                {
                    Unknown = true;
                }

                base.VisitSimpleAssignment(operation);
            }

            public override void VisitVariableDeclarator(IVariableDeclaratorOperation operation)
            {
                if (ContainsParameterReference(operation.Initializer?.Value, _parameter))
                {
                    Unknown = true;
                }

                base.VisitVariableDeclarator(operation);
            }

            public override void VisitArgument(IArgumentOperation operation)
            {
                if (operation.Parent is IInvocationOperation invocation
                    && invocation.TargetMethod.ReturnsVoid
                    && IsParameterReference(operation.Value, _parameter)
                    && invocation.Arguments.Count(argument => IsParameterReference(argument.Value, _parameter)) == 1
                    && _resolveNestedLifecycleEffect(invocation.TargetMethod, operation.Parameter) is not null)
                {
                    base.VisitArgument(operation);
                    return;
                }

                if (ContainsParameterReference(operation.Value, _parameter))
                {
                    Unknown = true;
                }

                base.VisitArgument(operation);
            }

            public override void VisitReturn(IReturnOperation operation)
            {
                if (ContainsParameterReference(operation.ReturnedValue, _parameter))
                {
                    Unknown = true;
                }

                base.VisitReturn(operation);
            }

            public override void VisitAnonymousFunction(IAnonymousFunctionOperation operation) =>
                Unknown = true;

            public override void VisitLocalFunction(ILocalFunctionOperation operation) =>
                Unknown = true;
        }

        private static bool IsParameterReference(IOperation? operation, IParameterSymbol parameter) =>
            Unwrap(operation) is IParameterReferenceOperation reference
            && SymbolEqualityComparer.Default.Equals(reference.Parameter, parameter);

        private static bool ContainsParameterReference(IOperation? operation, IParameterSymbol parameter) =>
            operation?.DescendantsAndSelf()
                .OfType<IParameterReferenceOperation>()
                .Any(reference => SymbolEqualityComparer.Default.Equals(reference.Parameter, parameter)) == true;

        private sealed class FieldInvocationWalker : OperationWalker
        {
            internal List<IInvocationOperation> Invocations { get; } = [];

            public override void VisitInvocation(IInvocationOperation operation)
            {
                Invocations.Add(operation);
                base.VisitInvocation(operation);
            }

            public override void VisitAnonymousFunction(IAnonymousFunctionOperation operation)
            {
            }

            public override void VisitLocalFunction(ILocalFunctionOperation operation)
            {
            }
        }

        private bool RequiresDeterministicReturn(IObjectCreationOperation operation)
        {
            if (NativeSymbols.Is(operation.Type, _symbols.Utf8Table))
            {
                return true;
            }

            if (NativeSymbols.Is(operation.Type, _symbols.NativeMap))
            {
                return !operation.Arguments.Any(a => IsNativeArena(a.Parameter?.Type));
            }

            if ((NativeSymbols.Is(operation.Type, _symbols.Pool)
                    || NativeSymbols.Is(operation.Type, _symbols.PreparedPool))
                && operation.Constructor?.Parameters.Length == 2
                && NativeSymbols.Is(operation.Constructor.Parameters[0].Type, _symbols.PoolPreparation))
            {
                return true;
            }
            return operation.Arguments.FirstOrDefault(static argument =>
                string.Equals(argument.Parameter?.Name, "returnMemoryOnDispose", StringComparison.Ordinal)) switch
            {
                null => false,
                { Value.ConstantValue: { HasValue: true, Value: var value } } => value is 1,
                _ => true,
            };
        }

        private enum DeclarationActivation
        {
            Active,
            Unleased,
            Unknown
        }

        private static DeclarationActivation GetDeclarationActivation(IObjectCreationOperation operation) =>
            operation.Arguments.FirstOrDefault(static argument =>
                string.Equals(argument.Parameter?.Name, "doNotLeaseOnDeclaration", StringComparison.Ordinal)) switch
            {
                null => DeclarationActivation.Active,
                { Value.ConstantValue: { HasValue: true, Value: bool value } } =>
                    value ? DeclarationActivation.Unleased : DeclarationActivation.Active,
                _ => DeclarationActivation.Unknown,
            };

        private bool IsMappedFileFactory(IOperation operation) =>
            Unwrap(operation) is IInvocationOperation { TargetMethod: { IsStatic: true } method }
            && ((method.Name is "OpenRead" or "OpenReadWrite" && NativeSymbols.Is(method.ContainingType, _symbols.MappedFile))
                || (method.Name is "Create" or "Open" && NativeSymbols.Is(method.ContainingType, _symbols.SharedRing)));

        private bool IsHandleCreatingInvocation(IOperation operation)
        {
            return operation is IInvocationOperation invocation
                && AcquisitionName(invocation.TargetMethod) is var name
                && (((name is "Rent" or "LeaseScoped") && IsNativePool(invocation.TargetMethod.ContainingType))
                    || ((name is "Lease" or "LeaseScoped") && IsNativeRegion(invocation.TargetMethod.ContainingType))
                    || ((name is "Scratch" or "ScratchScoped") && IsNativeArena(invocation.TargetMethod.ContainingType)));
        }

        private static bool IsImmediateBoundedLeaseUse(IInvocationOperation acquisition) =>
            acquisition.Parent switch
            {
                IInvocationOperation use => ReferenceEquals(use.Instance, acquisition)
                    && use.TargetMethod.Name is "AsSpan" or "Access" or "Read" or "Process" or "Clear" or "CopyFrom" or "CopyTo",
                IPropertyReferenceOperation property => ReferenceEquals(property.Instance, acquisition)
                    && property.Property.Name is "Length" or "Capacity",
                _ => false
            };

        // A mapped file's View follows the pool Rent rules; no other type's View does.
        private string AcquisitionName(IMethodSymbol method) =>
            string.Equals(method.Name, "View", StringComparison.Ordinal)
            && NativeSymbols.Is(method.ContainingType, _symbols.MappedFile)
                ? "Rent"
                : AcquisitionName(method.Name);

        // An uninitialized acquisition follows its filled counterpart's ownership rules.
        private static string AcquisitionName(string name) => name switch
        {
            "RentUninitialized" or "RentShared" or "RentSharedUninitialized" => "Rent",
            "LeaseUninitialized" => "Lease",
            "ScratchUninitialized" => "Scratch",
            "ScratchScopedUninitialized" => "ScratchScoped",
            _ => name
        };

        private bool IsLeaseOperation(IInvocationOperation operation) =>
            NativeSymbols.Is(operation.TargetMethod.ContainingType, _symbols.LeaseOperations);

        private bool IsNonRetainingCompositeLeaseOperation(IInvocationOperation operation) =>
            (operation.TargetMethod.Name is "Access" or "InitializeScoped" or "TryInitializeScoped")
            && IsLeaseOperation(operation);

        private bool IsScopedGroupInitialization(IInvocationOperation operation) =>
            string.Equals(operation.TargetMethod.Name, "InitializeScoped", StringComparison.Ordinal)
            && IsLeaseOperation(operation);

        private static IOperation SkipWrappers(IOperation operation)
        {
            IOperation current = operation;
            while (current.Parent is IConversionOperation or IParenthesizedOperation)
            {
                current = current.Parent;
            }

            return current;
        }

        private static bool IsDiscarded(IOperation operation)
        {
            IOperation current = SkipWrappers(operation);
            return current.Parent is IExpressionStatementOperation
                || current.Parent is ISimpleAssignmentOperation { Target: IDiscardOperation } assignment
                    && assignment.Value == current
                    && assignment.Parent is IExpressionStatementOperation;
        }

        private static string DescribeValue(IOperation operation)
        {
            string text = operation.Syntax.ToString();
            text = string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            return text.Length > 60 ? text.Substring(0, 57) + "..." : text;
        }

        private static string DescribeDestination(IOperation operation)
        {
            IOperation current = SkipWrappers(operation);
            return current.Parent switch
            {
                IReturnOperation => "the return value",
                IArgumentOperation { Parent: IInvocationOperation call } => "an argument of '" + call.TargetMethod.Name + "'",
                ISimpleAssignmentOperation { Target: IDiscardOperation } => "a discarded result",
                IExpressionStatementOperation => "a discarded result",
                ISimpleAssignmentOperation assignment when assignment.Value == current
                    => "'" + assignment.Target.Syntax.ToString() + "'",
                _ => DescribeDestinationSyntax(operation.Syntax)
            };
        }

        // Control-flow graphs detach the operation parent, so fall back to the syntax.
        private static string DescribeDestinationSyntax(SyntaxNode syntax)
        {
            SyntaxNode? current = syntax;
            while (current?.Parent is ParenthesizedExpressionSyntax or CastExpressionSyntax)
            {
                current = current.Parent;
            }

            return current?.Parent switch
            {
                ReturnStatementSyntax or ArrowExpressionClauseSyntax => "the return value",
                ArgumentSyntax { Parent: BaseArgumentListSyntax { Parent: InvocationExpressionSyntax call } }
                    => "an argument of '" + call.Expression.ToString() + "'",
                ExpressionStatementSyntax => "a discarded result",
                AssignmentExpressionSyntax assignment when assignment.Right == current
                    => assignment.Left.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.IdentifierName)
                        && string.Equals(assignment.Left.ToString(), "_", StringComparison.Ordinal)
                        ? "a discarded result"
                        : "'" + assignment.Left.ToString() + "'",
                _ => "an escaping destination"
            };
        }

        private static Target FindTarget(IOperation operation)
        {
            IOperation current = SkipWrappers(operation);

            if (current.Parent is IVariableInitializerOperation initializer
                && initializer.Value == current
                && initializer.Parent is IVariableDeclaratorOperation declarator)
            {
                return new Target(declarator.Symbol, declarator.Syntax);
            }

            if (current.Parent is IFieldInitializerOperation fieldInitializer
                && fieldInitializer.InitializedFields.Length == 1)
            {
                return new Target(fieldInitializer.InitializedFields[0], fieldInitializer.Syntax);
            }

            if (current.Parent is ISimpleAssignmentOperation assignment && assignment.Value == current)
            {
                return GetTarget(assignment.Target);
            }

            return new Target(null, operation.Syntax);
        }

        private static Target GetTarget(IOperation operation)
        {
            IOperation target = Unwrap(operation) ?? operation;
            return new Target(GetSymbol(target), target.Syntax);
        }

        private static IOperation? Unwrap(IOperation? operation)
        {
            while (true)
            {
                switch (operation)
                {
                    case IConversionOperation conversion:
                        operation = conversion.Operand;
                        break;
                    case IPropertyReferenceOperation property when IsNullableValueExtraction(property):
                        operation = property.Instance;
                        break;
                    case IInvocationOperation invocation when IsNullableValueExtraction(invocation):
                        operation = invocation.Instance;
                        break;
                    default:
                        return operation;
                }
            }
        }

        private static ISymbol? GetSymbol(IOperation? operation)
        {
            return operation switch
            {
                ILocalReferenceOperation local => local.Local,
                IFieldReferenceOperation field => field.Field,
                IParameterReferenceOperation parameter => parameter.Parameter,
                IPropertyReferenceOperation property when IsNullableValueExtraction(property) => GetSymbol(Unwrap(property.Instance)),
                IInvocationOperation invocation when IsNullableValueExtraction(invocation) => GetSymbol(Unwrap(invocation.Instance)),
                IPropertyReferenceOperation property => property.Property,
                _ => null
            };
        }

        private static bool IsNullableMember(ISymbol symbol, string name) =>
            symbol.ContainingType?.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T
            && string.Equals(symbol.Name, name, StringComparison.Ordinal);

        private static bool IsNullableValueExtraction(IPropertyReferenceOperation operation) =>
            IsNullableMember(operation.Property, "Value");

        private static bool IsNullableValueExtraction(IInvocationOperation operation) =>
            IsNullableMember(operation.TargetMethod, "GetValueOrDefault")
            && operation.Arguments.Length == 0;

        private static ITypeSymbol? GetSymbolType(ISymbol symbol) =>
            symbol switch
            {
                ILocalSymbol local => local.Type,
                IFieldSymbol field => field.Type,
                IParameterSymbol parameter => parameter.Type,
                IPropertySymbol property => property.Type,
                _ => null
            };

        private bool IsOwnerType(ITypeSymbol? type) => _symbols.HasRole(type, TypeRole.Owner);
        private bool IsHandleType(ITypeSymbol? type) => _symbols.HasRole(type, TypeRole.Handle);
        private bool IsNativeTransfer(ITypeSymbol? type) => _symbols.HasRole(type, TypeRole.Transfer);
        private bool IsNativeBuilder(ITypeSymbol? type) => _symbols.HasRole(type, TypeRole.Builder);
        private bool IsNativeWorkspace(ITypeSymbol? type) => _symbols.HasRole(type, TypeRole.Workspace);
        private bool IsNativeLeaseView(ITypeSymbol? type) => _symbols.HasRole(type, TypeRole.LeaseView);
        private bool IsNativePool(ITypeSymbol? type) => _symbols.HasRole(type, TypeRole.PoolLike);
        private bool IsNativeRegion(ITypeSymbol? type) => _symbols.HasRole(type, TypeRole.Region);
        private bool IsNativeArena(ITypeSymbol? type) => _symbols.HasRole(type, TypeRole.Arena);
        private bool IsNativePooled(ITypeSymbol? type) => _symbols.HasRole(type, TypeRole.PooledHandle);
        private bool IsNativeLocal(ITypeSymbol? type) => _symbols.HasRole(type, TypeRole.LocalHandle);
        private bool IsNativeArenaLease(ITypeSymbol? type) => _symbols.HasRole(type, TypeRole.ArenaHandle);

        private bool IsUsingSyntax(SyntaxNode syntax, ISymbol? symbol)
        {
            if (symbol is not null && _usingResourceSymbols.Contains(symbol))
            {
                return true;
            }

            UsingStatementSyntax? usingStatement = syntax.AncestorsAndSelf()
                .OfType<UsingStatementSyntax>()
                .FirstOrDefault(statement => IsDirectUsingInitializer(statement, syntax, symbol));
            if (usingStatement is not null)
            {
                return true;
            }

            return syntax.AncestorsAndSelf()
                .OfType<LocalDeclarationStatementSyntax>()
                .Any(statement => statement.UsingKeyword.IsKind(SyntaxKind.UsingKeyword)
                    && IsDirectUsingDeclarationInitializer(statement, syntax, symbol));
        }

        private static bool IsDirectScopedLocalInitialization(SyntaxNode syntax, ISymbol? symbol)
        {
            if (symbol is not ILocalSymbol)
            {
                return false;
            }

            LocalDeclarationStatementSyntax? declaration = syntax.AncestorsAndSelf()
                .OfType<LocalDeclarationStatementSyntax>()
                .FirstOrDefault();
            bool isScoped = declaration is not null
                && (declaration.Modifiers.Any(modifier =>
                        modifier.IsKind(SyntaxKind.ScopedKeyword)
                        || string.Equals(modifier.ValueText, "scoped", StringComparison.Ordinal))
                    || declaration.ToString().TrimStart().StartsWith("scoped ", StringComparison.Ordinal));
            return declaration is not null
                && isScoped
                && declaration.Declaration.Variables.Any(variable => string.Equals(variable.Identifier.ValueText, symbol.Name, StringComparison.Ordinal) && variable.Initializer?.Value is SyntaxNode initializer
                    && initializer.Span.Contains(syntax.Span));
        }

        private TextSpan? GetUsingScope(SyntaxNode syntax, ISymbol? symbol)
        {
            UsingStatementSyntax? usingStatement = syntax.AncestorsAndSelf()
                .OfType<UsingStatementSyntax>()
                .FirstOrDefault(statement => IsDirectUsingInitializer(statement, syntax, symbol));
            if (usingStatement is not null)
            {
                return usingStatement.Statement is BlockSyntax block
                    ? block.Span
                    : null;
            }

            LocalDeclarationStatementSyntax? declaration = syntax.AncestorsAndSelf()
                .OfType<LocalDeclarationStatementSyntax>()
                .FirstOrDefault(statement => statement.UsingKeyword.IsKind(SyntaxKind.UsingKeyword)
                    && IsDirectUsingDeclarationInitializer(statement, syntax, symbol));
            if (declaration is null)
            {
                return null;
            }

            SyntaxNode lexicalScope = declaration.Parent switch
            {
                GlobalStatementSyntax global => global.Parent ?? global,
                SyntaxNode parent => parent,
                null => declaration.SyntaxTree.GetRoot(_context.CancellationToken)
            };
            int start = declaration.Span.End;
            return TextSpan.FromBounds(start, lexicalScope.Span.End);

        }

        private static bool IsDirectRegionUsingSyntax(SyntaxNode syntax, ISymbol? symbol)
        {
            bool bracedUsing = syntax.AncestorsAndSelf()
                .OfType<UsingStatementSyntax>()
                .Any(statement => statement.Statement is BlockSyntax
                    && IsDirectUsingInitializer(statement, syntax, symbol));
            if (bracedUsing)
            {
                return true;
            }

            return syntax.AncestorsAndSelf()
                .OfType<LocalDeclarationStatementSyntax>()
                .Any(statement => statement.UsingKeyword.IsKind(SyntaxKind.UsingKeyword)
                    && IsDirectUsingDeclarationInitializer(statement, syntax, symbol));
        }

        private static bool HasDirectVariableInitializer(
            SeparatedSyntaxList<VariableDeclaratorSyntax> variables,
            SyntaxNode syntax,
            ISymbol? symbol) =>
            variables.Any(variable =>
                variable.Initializer?.Value is SyntaxNode initializer
                && initializer.Span.Contains(syntax.Span)
                && (symbol is null || string.Equals(variable.Identifier.ValueText, symbol.Name, StringComparison.Ordinal)));

        private static bool IsDirectUsingInitializer(UsingStatementSyntax statement, SyntaxNode syntax, ISymbol? symbol) =>
            statement.Expression is not null
                ? symbol is null && statement.Expression.Span.Contains(syntax.Span)
                : statement.Declaration is not null && HasDirectVariableInitializer(statement.Declaration.Variables, syntax, symbol);

        private static bool IsDirectUsingDeclarationInitializer(
            LocalDeclarationStatementSyntax statement,
            SyntaxNode syntax,
            ISymbol? symbol) =>
            HasDirectVariableInitializer(statement.Declaration.Variables, syntax, symbol);

        private void ReportMissingScopedCompletion(OwnerState owner, SyntaxNode syntax)
        {
            if (owner.Symbol is not null && !_reportedScopedCompletions.Add(owner.Symbol))
            {
                return;
            }

            Report(
                NativeAllocationDiagnosticDescriptors.MissingScopedCompletion,
                syntax,
                owner.DisplayName);
        }

        private void Report(DiagnosticDescriptor descriptor, SyntaxNode syntax, params object[] arguments) =>
            ReportCore(descriptor, syntax, provenance: null, arguments);

        private void ReportCore(
            DiagnosticDescriptor descriptor,
            SyntaxNode syntax,
            string? provenance,
            params object[] arguments)
        {
            if (_suppressDiagnostics)
            {
                return;
            }

            string key = descriptor.Id + ":" + syntax.SpanStart + ":" + string.Join("|", arguments);
            if (!_reported.Add(key))
            {
                return;
            }

            FileLinePositionSpan line = syntax.GetLocation().GetLineSpan();
            string diagnosticProvenance = provenance
                ?? string.Join(" -> ", arguments.Select(argument => argument?.ToString() ?? string.Empty));
            string sourceFile = string.IsNullOrEmpty(line.Path)
                ? syntax.SyntaxTree.FilePath is { Length: > 0 } filePath ? filePath : "<in-memory>"
                : line.Path;
            ImmutableDictionary<string, string?> properties = ImmutableDictionary<string, string?>.Empty
                .Add("NAM.DiagnosticId", descriptor.Id)
                .Add("NAM.Provenance", diagnosticProvenance)
                .Add("NAM.ProvenancePath", diagnosticProvenance)
                .Add("NAM.Source", $"{sourceFile}:{line.StartLinePosition.Line + 1}:{line.StartLinePosition.Character + 1}")
                .Add("NAM.SourceFile", sourceFile)
                .Add("NAM.SourceLine", (line.StartLinePosition.Line + 1).ToString(System.Globalization.CultureInfo.InvariantCulture))
                .Add("NAM.SourceColumn", (line.StartLinePosition.Character + 1).ToString(System.Globalization.CultureInfo.InvariantCulture))
                .Add("NAM.Operation", descriptor.Title.ToString(System.Globalization.CultureInfo.InvariantCulture))
                .Add("NAM.OperationId", descriptor.Id);
            _context.ReportDiagnostic(Diagnostic.Create(
                descriptor,
                syntax.GetLocation(),
                properties: properties,
                messageArgs: arguments));
        }

        private enum GenerationRelationKind
        {
            Exact,
            Current,
            Unknown
        }

        private enum GenerationLivenessKind
        {
            RootReference,
            ActiveBorrow,
            AliasOrEscape,
            UnknownRetention
        }

        private sealed class GenerationLivenessFact
        {
            internal GenerationLivenessFact(
                int generation,
                GenerationRelationKind generationRelation,
                GenerationLivenessKind kind,
                string path)
            {
                Generation = generation;
                GenerationRelation = generationRelation;
                Kind = kind;
                Path = path;
            }

            internal int Generation { get; }
            internal GenerationRelationKind GenerationRelation { get; }
            internal GenerationLivenessKind Kind { get; }
            internal string Path { get; }

            internal bool SameAs(GenerationLivenessFact other)
            {
                return Generation == other.Generation
                    && GenerationRelation == other.GenerationRelation
                    && Kind == other.Kind
                    && string.Equals(Path, other.Path, StringComparison.Ordinal);
            }
        }

        private readonly struct GenerationReturnLiveness
        {
            internal GenerationReturnLiveness(GenerationLivenessKind kind, string path, bool isScoped)
            {
                Kind = kind;
                Path = path;
                IsScoped = isScoped;
            }

            internal GenerationLivenessKind Kind { get; }
            internal string Path { get; }
            internal bool IsScoped { get; }
        }

        private sealed class OwnerState
        {
            internal OwnerState(
                ISymbol? symbol,
                ITypeSymbol type,
                bool isRegion,
                bool isArena,
                bool isUsing,
                bool isField,
                bool requiresDeterministicReturn,
                SyntaxNode syntax,
                TextSpan? regionScope = null)
            {
                Symbol = symbol;
                Type = type;
                IsRegion = isRegion;
                IsArena = isArena;
                IsUsing = isUsing;
                IsField = isField;
                RequiresDeterministicReturn = requiresDeterministicReturn;
                Syntax = syntax;
                RegionScope = regionScope;
            }

            internal ISymbol? Symbol { get; }
            internal ITypeSymbol Type { get; }
            internal bool IsRegion { get; }
            internal bool IsArena { get; }
            internal bool IsUsing { get; }
            internal bool IsField { get; }
            internal bool RequiresDeterministicReturn { get; }
            internal bool Returned { get; set; }
            internal bool Disposed { get; set; }
            internal bool Retired { get; set; }
            internal bool Unleased { get; set; }
            internal bool ScopedOwnerEligible { get; set; }
            internal bool IsExternalReceiver { get; set; }
            internal bool CanAssumeActiveWhenAbsent { get; set; }
            internal bool Ambiguous { get; set; }
            internal bool ScopedPending { get; set; }
            internal bool ScopedPendingAmbiguous { get; set; }
            internal bool ScopedPendingPreparedOnly { get; set; }
            internal int Generation { get; set; }
            internal GenerationRelationKind GenerationRelation { get; set; } = GenerationRelationKind.Exact;
            internal SyntaxNode Syntax { get; }
            internal TextSpan? RegionScope { get; }
            internal List<GenerationLivenessFact> LivenessFacts { get; private set; } = [];
            internal string DisplayName => Symbol?.Name ?? Type.Name;

            internal OwnerState Clone()
            {
                OwnerState copy = (OwnerState)MemberwiseClone();
                copy.LivenessFacts = [.. LivenessFacts];
                return copy;
            }
        }

        private sealed class HandleState
        {
            internal HandleState(ISymbol? symbol, OwnerState owner, int generation, bool isUsing, SyntaxNode syntax)
            {
                Symbol = symbol;
                Owner = owner;
                Generation = generation;
                IsUsing = isUsing;
                Syntax = syntax;
            }

            internal ISymbol? Symbol { get; }
            internal OwnerState Owner { get; private set; }
            internal int Generation { get; set; }
            internal bool IsUsing { get; set; }
            internal bool IsScoped { get; set; }
            internal bool IsBorrowed { get; set; }
            internal bool Returned { get; set; }
            internal bool Ambiguous { get; set; }
            internal bool ConditionalPending { get; set; }
            internal bool ScopedPendingBeforeAcquisition { get; set; }
            internal GenerationRelationKind GenerationRelation { get; set; } = GenerationRelationKind.Exact;
            internal SyntaxNode Syntax { get; }
            internal string DisplayName => Symbol?.Name ?? Owner.Type.Name;

            internal HandleState Clone(OwnerState owner)
            {
                HandleState copy = (HandleState)MemberwiseClone();
                copy.Owner = owner;
                return copy;
            }
        }

        private enum TransferStatus
        {
            Unowned,
            Active,
            Moved,
            Disposed,
            Ambiguous
        }

        private enum OwnershipKind
        {
            Transfer,
            Builder,
            Workspace,
            WorkspaceBorrow
        }

        private sealed class TransferState
        {
            private TransferState(
                ISymbol symbol,
                string ownershipIdentity,
                OwnershipKind kind,
                TransferStatus status,
                bool mustEnd,
                bool isUsing,
                SyntaxNode syntax)
            {
                Symbol = symbol;
                OwnershipIdentity = ownershipIdentity;
                Kind = kind;
                Status = status;
                HasConstructedControl = status == TransferStatus.Active;
                MustEnd = mustEnd;
                IsUsing = isUsing;
                Syntax = syntax;
            }

            internal ISymbol Symbol { get; private set; }
            internal string OwnershipIdentity { get; }
            internal OwnershipKind Kind { get; }
            internal TransferStatus Status { get; set; }
            internal bool ConditionalPending { get; set; }
            internal bool MayBePresentWithoutAuthority { get; set; }
            internal bool HasConstructedControl { get; set; }
            internal bool MustEnd { get; set; }
            internal bool IsUsing { get; private set; }
            internal SyntaxNode Syntax { get; private set; }
            internal string DisplayName => Symbol.Name;

            internal static TransferState CreateExternal(
                ISymbol symbol,
                SyntaxNode syntax,
                OwnershipKind kind = OwnershipKind.Transfer,
                bool mustEnd = false) =>
                new(
                    symbol,
                    CreateSymbolIdentity(symbol),
                    kind,
                    TransferStatus.Active,
                    mustEnd,
                    isUsing: false,
                    syntax);

            internal static TransferState Create(
                ISymbol symbol,
                SyntaxNode origin,
                TransferStatus status,
                bool mustEnd,
                bool isUsing,
                OwnershipKind kind = OwnershipKind.Transfer) =>
                new(
                    symbol,
                    CreateSyntaxIdentity(origin),
                    kind,
                    status,
                    mustEnd,
                    isUsing,
                    origin);

            internal TransferState Clone() => (TransferState)MemberwiseClone();

            internal TransferState CloneFor(
                ISymbol symbol,
                bool mustEnd,
                bool isUsing,
                SyntaxNode syntax)
            {
                TransferState copy = Clone();
                copy.Symbol = symbol;
                copy.MustEnd = mustEnd;
                copy.IsUsing = isUsing;
                copy.Syntax = syntax;
                return copy;
            }

            private static string CreateSyntaxIdentity(SyntaxNode syntax) =>
                $"{syntax.SyntaxTree.FilePath}:{syntax.SpanStart}:{syntax.RawKind}";

            private static string CreateSymbolIdentity(ISymbol symbol)
            {
                Location? source = symbol.Locations.FirstOrDefault(location => location.IsInSource);
                return source is null
                    ? "external:" + symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)
                    : $"{source.SourceTree?.FilePath}:{source.SourceSpan.Start}:{symbol.Name}";
            }
        }

        private sealed class FlowSnapshot
        {
            internal FlowSnapshot(
                Dictionary<ISymbol, OwnerState> owners,
                Dictionary<ISymbol, HandleState> handles,
                Dictionary<ISymbol, TransferState> transfers,
                List<RegionScope> regions,
                HashSet<OwnerState> borrowedOwners)
            {
                Owners = owners;
                Handles = handles;
                Transfers = transfers;
                Regions = regions;
                BorrowedOwners = borrowedOwners;
            }

            internal Dictionary<ISymbol, OwnerState> Owners { get; }
            internal Dictionary<ISymbol, HandleState> Handles { get; }
            internal Dictionary<ISymbol, TransferState> Transfers { get; }
            internal List<RegionScope> Regions { get; }
            internal HashSet<OwnerState> BorrowedOwners { get; }
        }

        private readonly struct Target
        {
            internal Target(ISymbol? symbol, SyntaxNode syntax)
            {
                Symbol = symbol;
                Syntax = syntax;
            }

            internal ISymbol? Symbol { get; }
            internal SyntaxNode Syntax { get; }
        }

        private readonly struct RegionScope
        {
            internal RegionScope(string name, TextSpan scope, int start)
            {
                Name = name;
                Scope = scope;
                Start = start;
            }

            internal string Name { get; }
            internal TextSpan Scope { get; }
            internal int Start { get; }
        }
    }
}
