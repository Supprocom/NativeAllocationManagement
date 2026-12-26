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
            // UGG override: UGG3105
            // Why: A compilation that does not use the library has nothing for this analyzer to check.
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
                // UGG override: UGG3105
                // Why: Code that holds no native ownership has nothing to track.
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
            startContext.RegisterOperationAction(
                operationContext => AnalyzeFunction(operationContext, symbols),
                OperationKind.AnonymousFunction,
                OperationKind.LocalFunction);
        });
    }

    // A lambda or local function body is analyzed by itself, over its own graph inside the enclosing member's graph.
    private static void AnalyzeFunction(OperationAnalysisContext context, NativeSymbols symbols)
    {
        IOperation function = context.Operation;
        (IMethodSymbol method, IBlockOperation? body) = function is IAnonymousFunctionOperation lambda
            ? (lambda.Symbol, lambda.Body)
            : (((ILocalFunctionOperation)function).Symbol, ((ILocalFunctionOperation)function).Body);
        // UGG override: UGG3105
        // Why: Code that holds no native ownership has nothing to track.
        if (!symbols.HasTrackedParameters(method) && (body is null || !symbols.ContainsNativeOwnership(body)))
        {
            return;
        }

        MethodFlowAnalyzer analyzer = new(context, symbols);
        // A NativeRegion parameter is reported for lambdas and members, not for local functions.
        analyzer.RegisterParameters(method, reportRegions: function is IAnonymousFunctionOperation);
        if (body is null
            || FindFunctionGraph(context.GetControlFlowGraph(), function.Syntax, context.CancellationToken) is not { } graph)
        {
            return;
        }

        analyzer.AnalyzeFunctionBody(method, body, graph);
        analyzer.Complete();
    }

    private static ControlFlowGraph? FindFunctionGraph(
        ControlFlowGraph graph,
        SyntaxNode function,
        CancellationToken cancellationToken)
    {
        foreach (IMethodSymbol localFunction in graph.LocalFunctions)
        {
            // UGG override: UGG7001
            // Why: A local function in this graph is located only when it has exactly one declaring syntax reference.
            SyntaxNode? declaration = localFunction.DeclaringSyntaxReferences.Length == 1
                ? localFunction.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken)
                : null;
            // UGG override: UGG1003
            // Why: Reading the span requires a declaration, and the null check keeps local functions without a single syntax reference from failing.
            if (declaration is not null && declaration.Span.Contains(function.Span))
            {
                ControlFlowGraph inner = graph.GetLocalFunctionControlFlowGraph(localFunction, cancellationToken);
                return declaration == function ? inner : FindFunctionGraph(inner, function, cancellationToken);
            }
        }

        IFlowAnonymousFunctionOperation? enclosing = graph.Blocks
            .SelectMany(static block => block.BranchValue is { } value ? block.Operations.Add(value) : block.Operations)
            .SelectMany(static operation => operation.DescendantsAndSelf())
            .OfType<IFlowAnonymousFunctionOperation>()
            .FirstOrDefault(candidate => candidate.Syntax.Span.Contains(function.Span));
        if (enclosing is null)
        {
            return null;
        }

        ControlFlowGraph lambda = graph.GetAnonymousFunctionControlFlowGraph(enclosing, cancellationToken);
        return enclosing.Syntax == function ? lambda : FindFunctionGraph(lambda, function, cancellationToken);
    }

    internal sealed class NativeSymbols
    {
        private const string Namespace =
            "Supprocom.NativeAllocationManagement.";

        internal NativeSymbols(Compilation compilation)
        {
            ConcurrentQueue = compilation.GetTypeByMetadataName("System.Collections.Concurrent.ConcurrentQueue`1");
            ConcurrentStack = compilation.GetTypeByMetadataName("System.Collections.Concurrent.ConcurrentStack`1");
            ConcurrentBag = compilation.GetTypeByMetadataName("System.Collections.Concurrent.ConcurrentBag`1");
            Pool = compilation.GetTypeByMetadataName(
                Namespace + "NativePool`1");
            IAssemblySymbol? runtimeAssembly = Pool?.ContainingAssembly;
            if (runtimeAssembly is null)
            {
                return;
            }

            Region = runtimeAssembly.GetTypeByMetadataName(
                Namespace + "NativeRegion");
            ConcurrentPool = runtimeAssembly.GetTypeByMetadataName(
                Namespace + "NativeConcurrentPool`1");
            Arena = runtimeAssembly.GetTypeByMetadataName(
                Namespace + "NativeArena");
            ConcurrentArena = runtimeAssembly.GetTypeByMetadataName(
                Namespace + "NativeConcurrentArena");
            Pooled = runtimeAssembly.GetTypeByMetadataName(
                Namespace + "Pooled`1");
            PreparedPool = runtimeAssembly.GetTypeByMetadataName(
                Namespace + "NativePreparedPool`1");
            PreparedPooled = runtimeAssembly.GetTypeByMetadataName(
                Namespace + "PreparedPooled`1");
            ConcurrentPooled = runtimeAssembly.GetTypeByMetadataName(
                Namespace + "ConcurrentPooled`1");
            Local = runtimeAssembly.GetTypeByMetadataName(
                Namespace + "Local`1");
            ArenaLease = runtimeAssembly.GetTypeByMetadataName(
                Namespace + "ArenaLease`1");
            ConcurrentArenaLease = runtimeAssembly.GetTypeByMetadataName(
                Namespace + "ConcurrentArenaLease`1");
            Transfer = runtimeAssembly.GetTypeByMetadataName(
                Namespace + "NativeTransfer`1");
            Reservation = runtimeAssembly.GetTypeByMetadataName(Namespace + "NativeMemoryReservation`1");
            MemoryBudget = runtimeAssembly.GetTypeByMetadataName(Namespace + "NativeMemoryBudget");
            Layout = runtimeAssembly.GetTypeByMetadataName(Namespace + "NativeLayout");
            LayoutOwner = runtimeAssembly.GetTypeByMetadataName(Namespace + "NativeLayoutOwner");
            LayoutReservation = runtimeAssembly.GetTypeByMetadataName(Namespace + "NativeLayoutReservation");
            LayoutView = runtimeAssembly.GetTypeByMetadataName(Namespace + "NativeLayoutView");
            LayoutWriter = runtimeAssembly.GetTypeByMetadataName(Namespace + "NativeLayoutWriter");
            Shared = runtimeAssembly.GetTypeByMetadataName(Namespace + "NativeShared`1");
            Weak = runtimeAssembly.GetTypeByMetadataName(Namespace + "NativeWeak`1");
            ReadOnlyLeaseView = runtimeAssembly.GetTypeByMetadataName(Namespace + "NativeReadOnlyLeaseView`1");
            Builder = runtimeAssembly.GetTypeByMetadataName(
                Namespace + "NativeBuilder`1");
            BuilderPairBorrowAction = runtimeAssembly.GetTypeByMetadataName(
                Namespace + "NativeBuilderPairBorrowAction`1");
            Workspace = runtimeAssembly.GetTypeByMetadataName(
                Namespace + "NativeWorkspace`1");
            LeaseView = runtimeAssembly.GetTypeByMetadataName(
                Namespace + "NativeLeaseView`1");
            PoolPreparation = runtimeAssembly.GetTypeByMetadataName(Namespace + "NativePoolPreparation");
            LeaseOperations = runtimeAssembly.GetTypeByMetadataName(Namespace + "NativeLeaseOperations");
        }

        internal INamedTypeSymbol? Pool { get; }

        internal INamedTypeSymbol? Region { get; }

        internal INamedTypeSymbol? ConcurrentPool { get; }

        internal INamedTypeSymbol? Arena { get; }

        internal INamedTypeSymbol? ConcurrentArena { get; }

        internal INamedTypeSymbol? Pooled { get; }

        internal INamedTypeSymbol? PreparedPool { get; }

        internal INamedTypeSymbol? PreparedPooled { get; }

        internal INamedTypeSymbol? ConcurrentPooled { get; }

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

        internal INamedTypeSymbol? ConcurrentQueue { get; }

        internal INamedTypeSymbol? ConcurrentStack { get; }

        internal INamedTypeSymbol? ConcurrentBag { get; }

        internal bool IsAvailable =>
            Pool is not null
            && ConcurrentPool is not null
            && Region is not null
            && Arena is not null
            && ConcurrentArena is not null
            && Pooled is not null
            && ConcurrentPooled is not null
            && Local is not null
            && ArenaLease is not null
            && ConcurrentArenaLease is not null
            && Transfer is not null
            && Builder is not null
            && BuilderPairBorrowAction is not null
            && Workspace is not null
            && LeaseView is not null;

        internal bool ContainsNativeOwnership(IOperation operation)
        {
            return operation.DescendantsAndSelf().Any(candidate =>
                IsTrackedType(candidate.Type)
                || (candidate is IPatternOperation pattern
                    && (IsTrackedType(pattern.NarrowedType) || IsTrackedType(pattern.InputType))));
        }

        internal bool HasTrackedParameters(ISymbol? symbol)
        {
            return symbol is IMethodSymbol method
                && method.Parameters.Any(parameter =>
                    IsOwnerType(parameter.Type)
                    || Is(parameter.Type, Transfer)
                    || Is(parameter.Type, Reservation)
                    || Is(parameter.Type, LayoutOwner)
                    || Is(parameter.Type, LayoutReservation)
                    || Is(parameter.Type, Shared)
                    || Is(parameter.Type, Weak)
                    || Is(parameter.Type, Builder)
                    || Is(parameter.Type, Workspace));
        }

        internal bool IsStableOwnershipIdentity(IPropertySymbol property) =>
            string.Equals(property.Name, "Id", StringComparison.Ordinal)
            && !property.IsStatic
            && !property.IsIndexer
            && property.GetMethod is not null
            && property.SetMethod is null
            && property.Type.SpecialType == SpecialType.System_Int64
            && (Is(property.ContainingType, Builder)
                || Is(property.ContainingType, Workspace)
                || Is(property.ContainingType, Transfer)
                || Is(property.ContainingType, Reservation)
                || Is(property.ContainingType, LayoutOwner)
                || Is(property.ContainingType, LayoutReservation)
                || Is(property.ContainingType, Shared)
                || Is(property.ContainingType, Weak));


        private bool IsTrackedType(ITypeSymbol? type)
        {
            return IsOwnerType(type)
                || Is(type, Pooled)
                || Is(type, PreparedPooled)
                || Is(type, ConcurrentPooled)
                || Is(type, Local)
                || Is(type, ArenaLease)
                || Is(type, ConcurrentArenaLease)
                || Is(type, Transfer)
                || Is(type, Reservation)
                || Is(type, LayoutOwner)
                || Is(type, LayoutReservation)
                || Is(type, LayoutView)
                || Is(type, LayoutWriter)
                || Is(type, Shared)
                || Is(type, Weak)
                || Is(type, ReadOnlyLeaseView)
                || Is(type, Builder)
                || Is(type, Workspace);
        }

        private bool IsOwnerType(ITypeSymbol? type)
        {
            return Is(type, Pool)
                || Is(type, PreparedPool)
                || Is(type, ConcurrentPool)
                || Is(type, Region)
                || Is(type, Arena)
                || Is(type, ConcurrentArena);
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
        private readonly Dictionary<ISymbol, OwnerState> _owners = new(SymbolEqualityComparer.Default);
        private readonly Dictionary<ISymbol, HandleState> _handles = new(SymbolEqualityComparer.Default);
        private readonly Dictionary<ISymbol, TransferState> _transfers = new(SymbolEqualityComparer.Default);
        private readonly Dictionary<ISymbol, bool> _provenWorkspaceFields =
            new(SymbolEqualityComparer.Default);
        private readonly Dictionary<ISymbol, bool>
            _provenPoolRetirementFields =
                new(SymbolEqualityComparer.Default);
        private readonly Dictionary<ISymbol, bool> _boundedTransferChannelProvenance =
            new(SymbolEqualityComparer.Default);
        private readonly Dictionary<string, LifecycleEffect> _lifecycleSummaries = new(StringComparer.Ordinal);
        private readonly HashSet<string> _lifecycleSummaryVisiting = new(StringComparer.Ordinal);
        private readonly Dictionary<string, bool> _nonRetainingOwnerParameters =
            new(StringComparer.Ordinal);
        private readonly HashSet<string> _nonRetainingOwnerParameterVisiting =
            new(StringComparer.Ordinal);
        private readonly List<RegionScope> _regions = [];
        private readonly HashSet<OwnerState> _borrowedOwners = [];
        private readonly List<(ISymbol? OwnerSymbol, string HandleName)> _borrowScopes = [];
        private readonly Dictionary<ISymbol, ControlFlowRegion> _localLifetimeRegions = new(SymbolEqualityComparer.Default);
        private readonly HashSet<ISymbol> _usingResourceSymbols = new(SymbolEqualityComparer.Default);
        // A pattern local that holds the matched value itself ("is { } x", "case var x") is a second name for the
        // tracked local, parameter or field: every state lookup goes through ResolveAlias. Flows with the snapshots.
        private readonly Dictionary<ISymbol, ISymbol> _patternAliases = new(SymbolEqualityComparer.Default);
        // Flow captures that hold the hidden copy of a "using (lease)" resource, so the Dispose in the lowered finally
        // reaches the lease the name still refers to.
        private readonly Dictionary<CaptureId, ISymbol> _usingCaptures = [];
        private readonly HashSet<CaptureId> _conditionalTransferCaptures = [];
        private readonly Dictionary<CaptureId, IOperation> _flowCaptureOperations = [];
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
        private List<FlowSnapshot>? _operationStarts;
        private bool _suppressDiagnostics;
        private IOperation? _analysisRootOperation;
        private SyntaxTree? _analysisRootTree;
        private TextSpan _analysisRootSpan;
        private bool _hasAnalysisRoot;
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
            _analysisRootTree = operationBlock.Syntax.SyntaxTree;
            _analysisRootSpan = operationBlock.Syntax.Span;
            _hasAnalysisRoot = true;
            _isStandaloneClosureAnalysis = false;
            IMethodSymbol? method = _context.OwningSymbol as IMethodSymbol;
            RegisterParameters(method, reportRegions: true);
            RegisterWorkspaceOwnerFields(method);

            if (operationBlock is IMethodBodyOperation methodBody)
            {
                AnalyzeControlFlowGraph(ControlFlowGraph.Create(methodBody, _context.CancellationToken));
                return;
            }

            if (operationBlock.Parent is IMethodBodyOperation parentMethodBody)
            {
                AnalyzeControlFlowGraph(ControlFlowGraph.Create(parentMethodBody, _context.CancellationToken));
                return;
            }

            if (operationBlock is IBlockOperation block && block.Parent is null)
            {
                AnalyzeControlFlowGraph(ControlFlowGraph.Create(block, _context.CancellationToken));
                return;
            }

            _cfgMode = false;
            Visit(operationBlock);
            _exitSnapshots.Add(CaptureSnapshot());
        }

        internal void AnalyzeFunctionBody(IMethodSymbol method, IBlockOperation body, ControlFlowGraph graph)
        {
            _analysisRootOperation = body;
            _analysisRootTree = body.Syntax.SyntaxTree;
            _analysisRootSpan = body.Syntax.Span;
            _hasAnalysisRoot = true;
            _isStandaloneClosureAnalysis = true;
            RegisterWorkspaceOwnerFields(method);
            AnalyzeControlFlowGraph(graph);
        }

        internal void RegisterParameters(IMethodSymbol? method, bool reportRegions)
        {
            if (reportRegions)
            {
                ReportRegionParameters(method);
            }

            RegisterOwnerParameters(method);
            RegisterTransferParameters(method);
            RegisterBuilderParameters(method);
            RegisterWorkspaceParameters(method);
        }

        private void RegisterOwnerParameters(
            IMethodSymbol? method)
        {
            if (method is null)
            {
                return;
            }

            foreach (IParameterSymbol parameter in method.Parameters
                .Where(parameter => IsOwnerType(parameter.Type)))
            {
                if (_owners.ContainsKey(parameter))
                {
                    continue;
                }

                SyntaxNode syntax = parameter.DeclaringSyntaxReferences
                    .FirstOrDefault()
                    ?.GetSyntax(_context.CancellationToken)
                    ?? method.DeclaringSyntaxReferences
                        .First()
                        .GetSyntax(_context.CancellationToken);
                OwnerState owner = new(
                    parameter,
                    parameter.Type,
                    IsNativeRegion(parameter.Type),
                    IsNativeArena(parameter.Type),
                    isUsing: false,
                    isField: false,
                    requiresDeterministicReturn: false,
                    syntax)
                {
                    IsExternalReceiver = true,
                    CanAssumeActiveWhenAbsent = true,
                    ScopedOwnerEligible = false
                };
                _owners.Add(parameter, owner);
            }
        }

        private void RegisterWorkspaceParameters(
            IMethodSymbol? method)
        {
            if (method is null)
            {
                return;
            }

            foreach (IParameterSymbol parameter in method.Parameters
                .Where(parameter => IsNativeWorkspace(parameter.Type)))
            {
                if (_transfers.ContainsKey(parameter))
                {
                    continue;
                }

                SyntaxNode syntax = parameter.DeclaringSyntaxReferences
                    .FirstOrDefault()
                    ?.GetSyntax(_context.CancellationToken)
                    ?? method.DeclaringSyntaxReferences
                        .First()
                        .GetSyntax(_context.CancellationToken);
                bool isBorrow = parameter.RefKind == RefKind.In
                    && parameter.ScopedKind != ScopedKind.None;
                if (!isBorrow)
                {
                    Report(
                        NativeAllocationDiagnosticDescriptors.UnsupportedWorkspaceParameter,
                        syntax,
                        parameter.Name,
                        WorkspaceParameterMode(parameter.RefKind));
                }

                _transfers.Add(
                    parameter,
                    TransferState.CreateWorkspaceBorrow(
                        parameter,
                        syntax));
            }
        }

        private void RegisterWorkspaceOwnerFields(
            IMethodSymbol? method)
        {
            // UGG override: UGG3105
            // Why: Static methods and blocks without a method symbol have no instance workspace owner fields to register.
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
                    TransferState.CreateWorkspace(
                        field,
                        syntax,
                        TransferStatus.Active,
                        mustEnd: false,
                        isUsing: false));
            }
        }

        private void RegisterBuilderParameters(
            IMethodSymbol? method)
        {
            if (method is null)
            {
                return;
            }

            foreach (IParameterSymbol parameter in method.Parameters
                .Where(parameter => IsNativeBuilder(parameter.Type)))
            {
                if (_transfers.ContainsKey(parameter))
                {
                    continue;
                }

                SyntaxNode syntax = parameter.DeclaringSyntaxReferences
                    .FirstOrDefault()
                    ?.GetSyntax(_context.CancellationToken)
                    ?? method.DeclaringSyntaxReferences
                        .First()
                        .GetSyntax(_context.CancellationToken);
                Report(
                    NativeAllocationDiagnosticDescriptors.UnsupportedBuilderParameter,
                    syntax,
                    parameter.Name);
                _transfers.Add(
                    parameter,
                    TransferState.CreateExternalBuilder(
                        parameter,
                        syntax));
            }
        }

        private void RegisterTransferParameters(
            IMethodSymbol? method)
        {
            if (method is null)
            {
                return;
            }

            foreach (IParameterSymbol parameter in method.Parameters
                .Where(parameter => IsNativeTransfer(parameter.Type)))
            {
                if (_transfers.ContainsKey(parameter))
                {
                    continue;
                }

                SyntaxNode syntax = parameter.DeclaringSyntaxReferences
                    .FirstOrDefault()
                    ?.GetSyntax(_context.CancellationToken)
                    ?? method.DeclaringSyntaxReferences
                        .First()
                        .GetSyntax(_context.CancellationToken);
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
                    continue;
                }

                _transfers.Add(
                    parameter,
                    TransferState.CreateOwnedParameter(
                        parameter,
                        syntax));
            }
        }

        private void ReportRegionParameters(
            IMethodSymbol? method)
        {
            if (method is null)
            {
                return;
            }

            foreach (IParameterSymbol parameter in method.Parameters.Where(parameter => IsNativeRegion(parameter.Type)))
            {
                if (!_reportedRegionParameters.Add(parameter))
                {
                    continue;
                }

                SyntaxNode syntax = parameter.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(_context.CancellationToken)
                    ?? method.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(_context.CancellationToken)
                    ?? throw new InvalidOperationException("The NativeRegion parameter has no source declaration.");
                Report(NativeAllocationDiagnosticDescriptors.RegionMustBeUsing, syntax, parameter.Name);
            }
        }

        internal void Complete()
        {
            _context.CancellationToken.ThrowIfCancellationRequested();
            List<FlowSnapshot> exits = _exitSnapshots.Count == 0
                ? [CaptureSnapshot()]
                : _exitSnapshots;

#pragma warning disable HLQ012 // CollectionsMarshal is unavailable on the analyzer's netstandard2.0 target.
            foreach (FlowSnapshot exit in exits)
            {
                _context.CancellationToken.ThrowIfCancellationRequested();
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
                    if (handle.Returned && !handle.Ambiguous && handle.GenerationRelation != GenerationRelationKind.Unknown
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
                    _context.CancellationToken.ThrowIfCancellationRequested();
                    if ((owner.ScopedPending || owner.ScopedPendingAmbiguous)
                        && !exit.Handles.Values.Any(handle => ReferenceEquals(handle.Owner, owner) && handle.IsScoped && !IsHandleEnded(handle)))
                    {
                        ReportMissingScopedCompletion(owner, owner.Syntax);
                    }

                    if (owner.IsExternalReceiver
                        || owner.IsField
                        || owner.IsUsing
                        || owner.IsRegion
                        || (owner.Returned && !owner.Ambiguous && owner.GenerationRelation != GenerationRelationKind.Unknown)
                        || (owner.Disposed && !owner.Ambiguous && owner.GenerationRelation != GenerationRelationKind.Unknown))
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
#pragma warning restore HLQ012
        }

        private void AnalyzeControlFlowGraph(ControlFlowGraph graph)
        {
            _context.CancellationToken.ThrowIfCancellationRequested();
            _finallyAnalysisCache.Clear();
            _usingCaptures.Clear();
            _conditionalTransferCaptures.Clear();
            _flowCaptureOperations.Clear();
            BuildOwnershipRelevantBlocks(graph);
            BuildLocalLifetimeRegions(graph);
            BasicBlock entry = graph.Blocks.First(block => block.Kind == BasicBlockKind.Entry);
            FlowSnapshot initial = CaptureSnapshot();
            Dictionary<BasicBlock, FlowSnapshot> entryStates = new();
            Dictionary<BasicBlock, FlowSnapshot> exitStates = new();
            Dictionary<BasicBlock, List<FlowSnapshot>> throwingStates = new();
            (ControlFlowRegion Try, int Handler)[] handlers = HandlerEntries(graph).ToArray();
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
                    // UGG override: UGG4003
                    // Why: The filter just before keeps only branches that have a source block.
                    FlowSnapshot[] predecessorStates = GraphPredecessors(graph, block)
                        .Where(branch => branch.Source is not null
                            && !IsFinallyBlock(graph, branch.Source)
                            && exitStates.ContainsKey(branch.Source))
                        .Select(branch => ApplyBranchTransfer(
                            graph,
                            branch,
                            exitStates[branch.Source!],
                            emitDiagnostics: false))
                        .Concat(ThrownStates(graph, block, handlers, throwingStates))
                        .ToArray();
                    if (predecessorStates.Length == 0)
                    {
                        continue;
                    }

                    incoming = MergeSnapshotsForResult(predecessorStates);
                }

                // A loop head keeps what it has already held, so its state only moves one way and the rounds end.
                if (entryStates.TryGetValue(block, out FlowSnapshot? oldEntry)
                    && GraphPredecessors(graph, block).Any(branch => branch.Source?.Ordinal >= block.Ordinal))
                {
                    incoming = MergeSnapshotsForResult(oldEntry, incoming);
                }

                if (entryStates.TryGetValue(block, out oldEntry)
                    && SnapshotEquivalent(oldEntry, incoming))
                {
                    continue;
                }

                FlowSnapshot stableIncoming = CloneSnapshot(incoming);
                entryStates[block] = stableIncoming;
                FlowSnapshot outgoing;
                // Only a block of a try region with handlers records the states an exception can leave it in.
                List<FlowSnapshot>? operationStarts =
                    handlers.Any(handler => ContainsBlock(handler.Try, block.Ordinal)) ? [] : null;
                if (_ownershipRelevantBlocks.Contains(block.Ordinal))
                {
                    RestoreSnapshot(stableIncoming);
                    _operationStarts = operationStarts;
                    VisitBlock(block);
                    _operationStarts = null;
                    outgoing = CaptureSnapshot();
                }
                else
                {
                    outgoing = stableIncoming;
                    if (!block.Operations.IsEmpty || block.BranchValue is not null)
                    {
                        operationStarts?.Add(stableIncoming);
                    }
                }

                if (operationStarts is not null)
                {
                    NoteThrowingStates(graph, block, operationStarts, handlers, throwingStates, work);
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

        // Every catch and filter block, by the ordinal it starts at, with the try region that can throw into it.
        private static IEnumerable<(ControlFlowRegion Try, int Handler)> HandlerEntries(ControlFlowGraph graph)
        {
            foreach (ControlFlowRegion region in FlattenRegions(graph.Root)
                .Where(static region => region.Kind == ControlFlowRegionKind.TryAndCatch))
            {
                ControlFlowRegion tryRegion = region.NestedRegions.First(static nested => nested.Kind == ControlFlowRegionKind.Try);
                foreach (ControlFlowRegion handler in region.NestedRegions.Where(static nested => nested.Kind != ControlFlowRegionKind.Try))
                {
                    if (handler.Kind != ControlFlowRegionKind.FilterAndHandler)
                    {
                        yield return (tryRegion, handler.FirstBlockOrdinal);
                        continue;
                    }

                    foreach (ControlFlowRegion part in handler.NestedRegions)
                    {
                        yield return (tryRegion, part.FirstBlockOrdinal);
                    }
                }
            }
        }

        // An exception can leave before any operation of a try block, never after the last one.
        // Keep distinct states separate so inner finally blocks run on each before merging into handlers.
        private static void NoteThrowingStates(
            ControlFlowGraph graph,
            BasicBlock block,
            List<FlowSnapshot> operationStarts,
            (ControlFlowRegion Try, int Handler)[] handlers,
            Dictionary<BasicBlock, List<FlowSnapshot>> throwingStates,
            Queue<BasicBlock> work)
        {
            // UGG override: UGG3105
            // Why: A block with no operation starts recorded has no throwing state to add.
            if (operationStarts.Count == 0)
            {
                return;
            }

            if (!throwingStates.TryGetValue(block, out List<FlowSnapshot>? recorded))
            {
                recorded = [];
                throwingStates[block] = recorded;
            }

            bool added = false;
#pragma warning disable HLQ012 // CollectionsMarshal is unavailable on the analyzer's netstandard2.0 target.
            foreach (FlowSnapshot snapshot in operationStarts)
            {
                if (!recorded.Any(existing => SnapshotEquivalent(existing, snapshot)))
                {
                    recorded.Add(CloneSnapshot(snapshot));
                    added = true;
                }
            }
#pragma warning restore HLQ012

            if (!added)
            {
                return;
            }

            foreach ((ControlFlowRegion _, int handler) in handlers.Where(handler => ContainsBlock(handler.Try, block.Ordinal)))
            {
                work.Enqueue(graph.Blocks[handler]);
            }
        }

        // What a handler block can start from: the finally blocks inside the try have run, and the locals of the try are gone.
        private IEnumerable<FlowSnapshot> ThrownStates(
            ControlFlowGraph graph,
            BasicBlock handler,
            (ControlFlowRegion Try, int Handler)[] handlers,
            Dictionary<BasicBlock, List<FlowSnapshot>> throwingStates)
        {
            foreach ((ControlFlowRegion tryRegion, int _) in handlers.Where(candidate => candidate.Handler == handler.Ordinal))
            {
                foreach (KeyValuePair<BasicBlock, List<FlowSnapshot>> pair in throwingStates
                    .Where(pair => ContainsBlock(tryRegion, pair.Key.Ordinal))
                    .OrderBy(static pair => pair.Key.Ordinal))
                {
                    ControlFlowRegion[] innerFinallies = FlattenRegions(tryRegion)
                        .Where(region => region.Kind == ControlFlowRegionKind.TryAndFinally
                            && region.NestedRegions.Any(nested => nested.Kind == ControlFlowRegionKind.Try
                                && ContainsBlock(nested, pair.Key.Ordinal)))
                        .OrderBy(static region => region.LastBlockOrdinal - region.FirstBlockOrdinal)
                        .ToArray();
#pragma warning disable HLQ012 // CollectionsMarshal is unavailable on the analyzer's netstandard2.0 target.
                    foreach (FlowSnapshot snapshot in pair.Value)
                    {
                        FlowSnapshot state = CloneSnapshot(snapshot);
                        foreach (ControlFlowRegion inner in innerFinallies)
                        {
                            state = AnalyzeFinallyRegion(graph, inner, state, emitDiagnostics: false);
                        }

                        // A throw before vs after a scoped acquisition in the same try leaves ScopedPending false or true
                        // without making an unconditional RecycleScoped in a handler or finally ambiguous.
                        foreach (OwnerState owner in state.Owners.Values)
                        {
                            if (!owner.ScopedPendingAmbiguous)
                            {
                                owner.ScopedPendingPreparedOnly = true;
                            }
                        }

                        yield return ApplyLexicalScopeExit(
                            graph,
                            pair.Key,
                            handler,
                            CloneSnapshot(state),
                            emitDiagnostics: false,
                            enteringFinally: false);
                    }
#pragma warning restore HLQ012
                }
            }
        }

        private static bool IsInRegion(BasicBlock block, ControlFlowRegionKind kind)
        {
            for (ControlFlowRegion? region = block.EnclosingRegion; region is not null; region = region.EnclosingRegion)
            {
                if (region.Kind == kind)
                {
                    return true;
                }
            }

            return false;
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
            ControlFlowGraph graph,
            BasicBlock source,
            BasicBlock? destination,
            FlowSnapshot state,
            bool emitDiagnostics,
            bool enteringFinally)
        {
            FlowSnapshot result = CloneSnapshot(state);
            HashSet<ISymbol> exitingSymbols = new(SymbolEqualityComparer.Default);
            exitingSymbols.UnionWith(_localLifetimeRegions
                .Where(pair => ContainsBlock(pair.Value, source.Ordinal)
                    && (destination is null || !ContainsBlock(pair.Value, destination.Ordinal)))
                .Select(pair => pair.Key));
            if (exitingSymbols.Count == 0)
            {
                return result;
            }

            foreach (HandleState handle in result.Handles.Values
                .Where(handle => handle.Symbol is not null && exitingSymbols.Contains(handle.Symbol))
                .ToArray())
            {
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
                    else
                    {
                        if (handle.IsScoped)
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
            }

            foreach (OwnerState owner in result.Owners.Values
                .Where(owner => owner.Symbol is not null && exitingSymbols.Contains(owner.Symbol))
                .ToArray())
            {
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

            foreach (TransferState transfer in result.Transfers.Values
                .Where(transfer => transfer.Symbol is not null && exitingSymbols.Contains(transfer.Symbol))
                .ToArray())
            {
                if (transfer.MustEnd
                    && !transfer.IsUsing
                    && transfer.Status is TransferStatus.Active or TransferStatus.Ambiguous
                    && emitDiagnostics)
                {
                    ReportOwnershipLifetime(
                        transfer,
                        transfer.Syntax);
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

            // A region captured by a lambda or local function outlives the body that is analyzed.
            return handle.Owner.IsArena
                || handle.Owner.IsRegion
                    && handle.Owner.Symbol is not null
                    && (IsLifetimeLeaving(handle.Owner.Symbol, source, destination)
                        || _isStandaloneClosureAnalysis && !_localLifetimeRegions.ContainsKey(handle.Owner.Symbol));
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
                NoteOperationStart(operation);
                Visit(operation);
            }

            if (block.BranchValue is not null)
            {
                NoteOperationStart(block.BranchValue);
                Visit(block.BranchValue);
                ReportOwnerBranchReturn(
                    block,
                    block.BranchValue);
                ReportWorkspaceBranchReturn(
                    block,
                    block.BranchValue);
            }
        }

        private void NoteOperationStart(IOperation operation)
        {
            if (_operationStarts is not null && !IsReleaseStatement(operation))
            {
                _operationStarts.Add(CaptureSnapshot());
            }
        }

        // A release does not throw: "lease.Dispose();", "lease?.Dispose();", "owner.Reset();" on a local, parameter or field.
        private bool IsReleaseStatement(IOperation operation)
        {
            if (operation.Syntax.AncestorsAndSelf().OfType<StatementSyntax>().FirstOrDefault()
                is not ExpressionStatementSyntax statement)
            {
                return false;
            }

            IOperation? call = _context.Compilation.GetSemanticModel(statement.SyntaxTree)
                .GetOperation(statement.Expression, _context.CancellationToken);
            (IInvocationOperation? invocation, IOperation? receiver) = call switch
            {
                IConditionalAccessOperation { WhenNotNull: IInvocationOperation conditional } access => (conditional, access.Operation),
                IInvocationOperation direct => (direct, direct.Instance),
                _ => ((IInvocationOperation?)null, (IOperation?)null)
            };
            IOperation? value = Unwrap(receiver);
            if (invocation is null
                || !invocation.Arguments.IsEmpty
                || value is not (ILocalReferenceOperation
                    or IParameterReferenceOperation
                    or IFieldReferenceOperation { Instance: null or IInstanceReferenceOperation }))
            {
                return false;
            }

            return invocation.TargetMethod.Name switch
            {
                "Dispose" => IsHandleType(value.Type) || IsNativeTransfer(value.Type)
                    || IsNativeWorkspace(value.Type) || IsOwnerType(value.Type),
                "Reset" or "RecycleScoped" => IsOwnerType(value.Type),
                _ => false
            };
        }

        private void ReportOwnerBranchReturn(
            BasicBlock block,
            IOperation value)
        {
            if (block.FallThroughSuccessor?.Semantics
                    != ControlFlowBranchSemantics.Return
                || !IsOwnerType(value.Type)
                || Unwrap(value) is IObjectCreationOperation)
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
                ReportUnknownWorkspaceCopy(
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
            if (branch.Destination is null
                && branch.Semantics == ControlFlowBranchSemantics.StructuredExceptionHandling
                && branch.Source is { } filter
                && IsInRegion(filter, ControlFlowRegionKind.Filter))
            {
                // A filter that rejects the exception leaves the handlers, not the member.
                return result;
            }

            if (IsExhaustiveSwitchThrow(graph, branch))
            {
                // Roslyn keeps the implicit SwitchExpressionException branch after a `_` arm; it cannot run.
                return result;
            }

            RefineNullableOwnership(branch, result);
            RefinePreparedAcquisition(branch, result);
            DropUnmatchedNames(branch, result);
            ControlFlowRegion[] finallyRegions = GetFinallyRegionsForBranch(graph, branch);
            foreach (var itemAt40386 in finallyRegions)
            {
                result = AnalyzeFinallyRegion(
                    graph,
                    itemAt40386,
                    result,
                    emitDiagnostics);
            }

            // An exception that leaves the member reports no leak without a try, so rethrowing from a handler does not either.
            return branch.Source is null
                    || branch.Semantics is ControlFlowBranchSemantics.Throw or ControlFlowBranchSemantics.Rethrow
                        && IsInRegion(branch.Source, ControlFlowRegionKind.Catch)
                ? result
                : ApplyLexicalScopeExit(
                    graph,
                    branch.Source,
                    branch.Destination,
                    result,
                    emitDiagnostics,
                    enteringFinally: finallyRegions.Length != 0);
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
                && (branch.Semantics is ControlFlowBranchSemantics.Throw or ControlFlowBranchSemantics.Rethrow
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

        private void RefineNullableOwnership(ControlFlowBranch branch, FlowSnapshot state)
        {
            if (branch.Source is not BasicBlock source || source.ConditionKind == ControlFlowConditionKind.None) return;
            IOperation? condition = Unwrap(source.BranchValue);
            bool negated = false;
            while (condition is IUnaryOperation { OperatorKind: UnaryOperatorKind.Not } unary)
            {
                negated = !negated;
                condition = Unwrap(unary.Operand);
            }
            IOperation? operand;
            bool trueMeansAbsent;
            if (condition is IIsPatternOperation match
                && TestsOnlyPresence(match.Pattern, out bool present, out bool matchesAbsent) && !matchesAbsent)
            { operand = match.Value; trueMeansAbsent = !present; }
            else if (condition is IIsNullOperation isNull) { operand = isNull.Operand; trueMeansAbsent = true; }
            else if (condition is IPropertyReferenceOperation property
                && property.Property.ContainingType.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T
                && string.Equals(property.Property.Name, "HasValue", StringComparison.Ordinal))
            { operand = property.Instance; trueMeansAbsent = false; }
            else if (condition is IInvocationOperation getter
                && getter.TargetMethod.ContainingType.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T
                && string.Equals(getter.TargetMethod.Name, "get_HasValue", StringComparison.Ordinal))
            { operand = getter.Instance; trueMeansAbsent = false; }
            else return;
            if (operand is null) return;
            ISymbol? symbol = GetSymbol(Dereference(operand)) ?? GetSemanticSymbol(operand);
            if (symbol is not null && state.Aliases.TryGetValue(symbol, out ISymbol? aliased)) symbol = aliased;
            if (symbol is null
                || !(GetSymbolType(symbol) is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T }
                    || IsNativeBuilder(GetSymbolType(symbol)))
                || !state.Transfers.TryGetValue(symbol, out TransferState? ownership)) return;
            bool conditionTrue = source.ConditionKind == ControlFlowConditionKind.WhenTrue
                ? branch.IsConditionalSuccessor : !branch.IsConditionalSuccessor;
            bool absent = (conditionTrue != negated) == trueMeansAbsent;
            if (absent)
            {
                // The value was certainly there, so this edge says nothing where paths meet again.
                ownership.RefutedByPresence |= ownership.Status == TransferStatus.Active
                    && !ownership.ConditionalPending && !ownership.MayBePresentWithoutAuthority;
                ownership.Status = TransferStatus.Unowned;
                ownership.DisposedOnSomePath = false;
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

        private static void DropUnmatchedNames(ControlFlowBranch branch, FlowSnapshot state)
        {
            if (branch.Source is not BasicBlock source || source.ConditionKind == ControlFlowConditionKind.None) return;
            IOperation? condition = Unwrap(source.BranchValue);
            bool negated = false;
            while (condition is IUnaryOperation { OperatorKind: UnaryOperatorKind.Not } unary)
            {
                negated = !negated;
                condition = Unwrap(unary.Operand);
            }
            if (condition is not IIsPatternOperation match) return;
            IPatternOperation pattern = match.Pattern;
            while (pattern is INegatedPatternOperation inverse)
            {
                negated = !negated;
                pattern = inverse.Pattern;
            }
            bool conditionTrue = source.ConditionKind == ControlFlowConditionKind.WhenTrue
                ? branch.IsConditionalSuccessor : !branch.IsConditionalSuccessor;
            if (conditionTrue != negated) return;
            foreach (IOperation part in pattern.DescendantsAndSelf())
            {
                ISymbol? name = part switch
                {
                    IDeclarationPatternOperation declaration => declaration.DeclaredSymbol,
                    IRecursivePatternOperation recursive => recursive.DeclaredSymbol,
                    _ => null
                };
                if (name is not null) state.Aliases.Remove(name);
            }
        }

        private void RefinePreparedAcquisition(ControlFlowBranch branch, FlowSnapshot state)
        {
            if (branch.Source is not BasicBlock source || source.ConditionKind == ControlFlowConditionKind.None)
            {
                return;
            }
            IOperation? condition = Unwrap(source.BranchValue);
            bool negated = false;
            while (condition is IUnaryOperation { OperatorKind: UnaryOperatorKind.Not } unary)
            {
                negated = !negated;
                condition = Unwrap(unary.Operand);
            }
            if (condition is not IInvocationOperation invocation
                || !IsPreparedTryAcquisition(invocation) && !IsSharingTryAcquisition(invocation))
            {
                return;
            }
            bool conditionTrue = source.ConditionKind == ControlFlowConditionKind.WhenTrue
                ? branch.IsConditionalSuccessor : !branch.IsConditionalSuccessor;
            bool acquired = conditionTrue != negated;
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
            BasicBlock[] entries = blocks
                .Where(block => GraphPredecessors(graph, block, includeFinallySources: true).Any(branch =>
                    branch.Source is null || !memberOrdinals.Contains(branch.Source.Ordinal)))
                .ToArray();
            if (entries.Length == 0)
            {
                entries = [blocks.OrderBy(block => block.Ordinal).First()];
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

                    foreach (ControlFlowBranch branch in GraphBranches(graph, block)
                        .Where(branch => branch.Destination is not null && memberOrdinals.Contains(branch.Destination.Ordinal)))
                    {
                        // UGG override: UGG4003
                        // Why: The filter just before keeps only branches that have a destination block.
                        BasicBlock successor = blocks.First(candidate => candidate.Ordinal == branch.Destination!.Ordinal);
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
                    foreach (BasicBlock block in blocks.OrderBy(block => block.Ordinal))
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

                        foreach (ControlFlowBranch branch in GraphBranches(graph, block)
                            .Where(branch => branch.Destination is null || !memberOrdinals.Contains(branch.Destination.Ordinal)))
                        {
                            _ = ApplyFinallyRegionExit(
                                graph,
                                branch,
                                stableOutgoing,
                                emitDiagnostics: true,
                                applyExitLexical: false);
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

                ControlFlowBranch[] outgoingBranches = GraphBranches(graph, block)
                    .Where(branch => branch.Destination is null || !memberOrdinals.Contains(branch.Destination.Ordinal))
                    .ToArray();
                foreach (ControlFlowBranch branch in outgoingBranches)
                {
                    exits.Add(ApplyFinallyRegionExit(
                        graph,
                        branch,
                        stableOutgoing,
                        emitDiagnostics: false,
                        applyExitLexical: false));
                }

                if (outgoingBranches.Length == 0
                    && !GraphBranches(graph, block).Any(branch => branch.Destination is not null && memberOrdinals.Contains(branch.Destination.Ordinal)))
                {
                    exits.Add(stableOutgoing);
                }
            }

            FlowSnapshot output = exits.Count == 0
                ? input
                : MergeSnapshotsForResult(exits.ToArray());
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

        private sealed class FinallyAnalysisCacheEntry
        {
            internal FinallyAnalysisCacheEntry(
                FlowSnapshot input,
                FlowSnapshot output,
                bool diagnosticsEmitted)
            {
                Input = input;
                Output = output;
                DiagnosticsEmitted = diagnosticsEmitted;
            }

            internal FlowSnapshot Input { get; }

            internal FlowSnapshot Output { get; set; }

            internal bool DiagnosticsEmitted { get; set; }
        }

        private FlowSnapshot ApplyFinallyRegionExit(
            ControlFlowGraph graph,
            ControlFlowBranch branch,
            FlowSnapshot state,
            bool emitDiagnostics,
            bool applyExitLexical)
        {
            FlowSnapshot result = ApplyFinallyRegions(graph, branch, state, emitDiagnostics);
            if (!applyExitLexical || branch.Source is null)
            {
                return result;
            }

            return ApplyLexicalScopeExit(
                graph,
                branch.Source,
                branch.Destination,
                result,
                emitDiagnostics,
                enteringFinally: GetFinallyRegionsForBranch(graph, branch).Length != 0);
        }

        private FlowSnapshot ApplyFinallyRegions(
            ControlFlowGraph graph,
            ControlFlowBranch branch,
            FlowSnapshot state,
            bool emitDiagnostics)
        {
            FlowSnapshot result = CloneSnapshot(state);
            ControlFlowRegion[] finallyRegions = GetFinallyRegionsForBranch(graph, branch);
            foreach (var itemAt52312 in finallyRegions)
            {
                result = AnalyzeFinallyRegion(
                    graph,
                    itemAt52312,
                    result,
                    emitDiagnostics);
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

        // "{ } x", "var x" and "T x" tell at most presence apart. "present" is the answer for a present value, and
        // "matchesAbsent" says that "var x" answers the same for an absent one.
        private static bool TestsOnlyPresence(IPatternOperation pattern, out bool present, out bool matchesAbsent)
        {
            present = true;
            matchesAbsent = false;
            while (pattern is INegatedPatternOperation negation)
            {
                present = !present;
                pattern = negation.Pattern;
            }

            ITypeSymbol input = pattern.InputType is INamedTypeSymbol
            {
                OriginalDefinition.SpecialType: SpecialType.System_Nullable_T
            } nullable
                ? nullable.TypeArguments[0]
                : pattern.InputType;
            if (pattern is IDeclarationPatternOperation { MatchesNull: true, MatchedType: null })
            {
                matchesAbsent = true;
                return true;
            }

            if (pattern is IConstantPatternOperation constant
                && Unwrap(constant.Value) is { } constantValue
                && IsNullValue(constantValue))
            {
                present = !present;
                return true;
            }

            return pattern switch
            {
                IRecursivePatternOperation recursive => recursive.PropertySubpatterns.IsEmpty
                    && recursive.DeconstructionSubpatterns.IsEmpty
                    && SymbolEqualityComparer.Default.Equals(recursive.MatchedType, input),
                IDeclarationPatternOperation declaration => !declaration.MatchesNull
                    && SymbolEqualityComparer.Default.Equals(declaration.MatchedType, input),
                _ => false
            };
        }

        // A lease or transfer that is not nullable is always present, so a presence pattern on it has one way out.
        // Without this "if (lease is { } x) x.Dispose();" would leave a path that keeps the lease.
        private static bool IsNeverTaken(ControlFlowBranch branch)
        {
            if (branch.Source is not BasicBlock source || source.ConditionKind == ControlFlowConditionKind.None)
            {
                return false;
            }

            IOperation? condition = Unwrap(source.BranchValue);
            bool negated = false;
            while (condition is IUnaryOperation { OperatorKind: UnaryOperatorKind.Not } unary)
            {
                negated = !negated;
                condition = Unwrap(unary.Operand);
            }

            if (condition is not IIsPatternOperation
                {
                    Value.Type: { IsValueType: true, OriginalDefinition.SpecialType: not SpecialType.System_Nullable_T } type
                } match
                || !string.Equals(type.ContainingNamespace?.ToDisplayString(), "Supprocom.NativeAllocationManagement",
                    StringComparison.Ordinal)
                || !TestsOnlyPresence(match.Pattern, out bool present, out _))
            {
                return false;
            }

            bool conditionTrue = source.ConditionKind == ControlFlowConditionKind.WhenTrue
                ? branch.IsConditionalSuccessor : !branch.IsConditionalSuccessor;
            return conditionTrue != (present != negated);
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
                    // UGG override: UGG4003
                    // Why: The filter just before keeps only branches that have a destination block.
                    _successorsBySource[pair.Key] = pair.Value
                        .Where(static branch => branch.Destination is not null)
                        .Select(static branch => branch.Destination!)
                        .Where(destination => !_finallyBlocks.Contains(destination.Ordinal))
                        .Distinct()
                        .ToArray();
                }

                void Add(ControlFlowBranch? branch)
                {
                    // UGG override: UGG3105
                    // Why: A missing branch, or one that is never taken, adds no successor.
                    if (branch is null || IsNeverTaken(branch))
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

        private static FlowSnapshot EmptySnapshot()
        {
            return new FlowSnapshot(
                new Dictionary<ISymbol, OwnerState>(SymbolEqualityComparer.Default),
                new Dictionary<ISymbol, HandleState>(SymbolEqualityComparer.Default),
                new Dictionary<ISymbol, TransferState>(SymbolEqualityComparer.Default),
                [],
                []);
        }

        private FlowSnapshot CaptureSnapshot()
        {
            _context.CancellationToken.ThrowIfCancellationRequested();
            Dictionary<ISymbol, OwnerState> owners = new(SymbolEqualityComparer.Default);
            Dictionary<OwnerState, OwnerState> ownerCopies = new();
            foreach (KeyValuePair<ISymbol, OwnerState> pair in _owners)
            {
                OwnerState copy = pair.Value.Clone();
                owners.Add(pair.Key, copy);
                ownerCopies.Add(pair.Value, copy);
            }

            Dictionary<ISymbol, HandleState> handles = new(SymbolEqualityComparer.Default);
            foreach (KeyValuePair<ISymbol, HandleState> pair in _handles)
            {
                OwnerState owner = ownerCopies.TryGetValue(pair.Value.Owner, out OwnerState? copy)
                    ? copy
                    : pair.Value.Owner.Clone();
                handles.Add(pair.Key, pair.Value.Clone(owner));
            }

            Dictionary<ISymbol, TransferState> transfers = new(SymbolEqualityComparer.Default);
            foreach (KeyValuePair<ISymbol, TransferState> pair in _transfers)
            {
                transfers.Add(pair.Key, pair.Value.Clone());
            }

            HashSet<OwnerState> borrowed = [];
            foreach (OwnerState owner in _borrowedOwners)
            {
                borrowed.Add(ownerCopies.TryGetValue(owner, out OwnerState? copy) ? copy : owner.Clone());
            }

            FlowSnapshot captured = new(owners, handles, transfers, [.. _regions], borrowed);
            CopyAliases(_patternAliases, captured.Aliases);
            return captured;
        }

        private void RestoreSnapshot(FlowSnapshot snapshot)
        {
            FlowSnapshot copy = CloneSnapshot(snapshot);
            _owners.Clear();
            foreach (KeyValuePair<ISymbol, OwnerState> pair in copy.Owners)
            {
                _owners.Add(pair.Key, pair.Value);
            }

            _handles.Clear();
            foreach (KeyValuePair<ISymbol, HandleState> pair in copy.Handles)
            {
                _handles.Add(pair.Key, pair.Value);
            }

            _transfers.Clear();
            foreach (KeyValuePair<ISymbol, TransferState> pair in copy.Transfers)
            {
                _transfers.Add(pair.Key, pair.Value);
            }

            _patternAliases.Clear();
            CopyAliases(copy.Aliases, _patternAliases);

            _regions.Clear();
            _regions.AddRange(copy.Regions);
            _borrowedOwners.Clear();
            foreach (OwnerState owner in copy.BorrowedOwners)
            {
                _borrowedOwners.Add(owner);
            }
        }

        private void MergeSnapshots(params FlowSnapshot[] paths)
        {
            RestoreSnapshot(MergeSnapshotsForResult(paths));
        }

        private static bool IsEnded(TransferState transfer) =>
            transfer.Status is TransferStatus.Unowned or TransferStatus.Disposed or TransferStatus.Moved;

        // A name has its own entry on a path where its variable took a new value, and is only a second name on
        // the others. There it gets a copy of the variable's entry, so a later use is judged on every path. The
        // copy carries no duty to end the value. A live transfer is not copied if the name ended its own elsewhere,
        // and a live handle never is: a handle entry always carries the duty.
        private static FlowSnapshot[] EnterSecondNames(FlowSnapshot[] paths)
        {
            HashSet<ISymbol> transferNames = new(SymbolEqualityComparer.Default);
            HashSet<ISymbol> handleNames = new(SymbolEqualityComparer.Default);
            foreach (FlowSnapshot path in paths)
            {
                transferNames.UnionWith(path.Transfers.Keys.Where(IsPatternName));
                handleNames.UnionWith(path.Handles.Keys.Where(IsPatternName));
            }

            // Also a second name that does not name the same variable on every path.
            foreach (FlowSnapshot path in paths)
            {
                foreach (KeyValuePair<ISymbol, ISymbol> alias in path.Aliases)
                {
                    if (paths.Any(other => !other.Aliases.TryGetValue(alias.Key, out ISymbol? target)
                        || !SymbolEqualityComparer.Default.Equals(target, alias.Value)))
                    {
                        transferNames.Add(alias.Key);
                        handleNames.Add(alias.Key);
                    }
                }
            }

            return paths.Select(path =>
            {
                FlowSnapshot? named = null;
                foreach (KeyValuePair<ISymbol, ISymbol> alias in path.Aliases)
                {
                    if (transferNames.Contains(alias.Key) && !path.Transfers.ContainsKey(alias.Key)
                        && path.Transfers.TryGetValue(alias.Value, out TransferState? transfer)
                        && (IsEnded(transfer) || !paths.Any(other => other.Transfers.TryGetValue(alias.Key, out TransferState? own)
                            && IsEnded(own))))
                    {
                        named ??= CloneSnapshot(path);
                        TransferState copy = transfer.Clone();
                        copy.Symbol = alias.Key;
                        copy.MustEnd = false;
                        named.Transfers[alias.Key] = copy;
                    }

                    if (handleNames.Contains(alias.Key) && !path.Handles.ContainsKey(alias.Key)
                        && path.Handles.TryGetValue(alias.Value, out HandleState? handle))
                    {
                        if (handle.Returned && !handle.Ambiguous)
                        {
                            named ??= CloneSnapshot(path);
                            HandleState copy = named.Handles[alias.Value].Clone(named.Handles[alias.Value].Owner);
                            copy.Symbol = alias.Key;
                            named.Handles[alias.Key] = copy;
                        }
                        else if (!handle.Ambiguous
                            && paths.Any(other => other.Handles.ContainsKey(alias.Key)
                                && (!other.Aliases.TryGetValue(alias.Key, out ISymbol? otherTarget)
                                    || !SymbolEqualityComparer.Default.Equals(otherTarget, alias.Value)))
                            && paths.All(other => ReferenceEquals(other, path)
                                || (other.Aliases.TryGetValue(alias.Key, out ISymbol? sameTarget)
                                    && SymbolEqualityComparer.Default.Equals(sameTarget, alias.Value))
                                || (other.Handles.ContainsKey(alias.Key)
                                    && (!other.Handles.TryGetValue(alias.Value, out HandleState? refilled)
                                        || refilled.Returned && !refilled.Ambiguous))))
                        {
                            // A refill on another branch left alias.Key holding this handle while alias.Value moved on and ended.
                            named ??= CloneSnapshot(path);
                            HandleState moved = named.Handles[alias.Value].Clone(named.Handles[alias.Value].Owner);
                            moved.Symbol = alias.Key;
                            named.Handles.Remove(alias.Value);
                            named.Handles[alias.Key] = moved;
                            named.Aliases.Remove(alias.Key);
                        }
                    }
                }

                return named ?? path;
            }).ToArray();
        }

        private static bool IsPatternName(ISymbol symbol) => symbol is ILocalSymbol
            && symbol.DeclaringSyntaxReferences.Any(reference => reference.GetSyntax() is SingleVariableDesignationSyntax);

        private static FlowSnapshot MergeSnapshotsForResult(params FlowSnapshot[] paths)
        {
            if (paths.Length == 0)
            {
                return new FlowSnapshot(
                    new Dictionary<ISymbol, OwnerState>(SymbolEqualityComparer.Default),
                    new Dictionary<ISymbol, HandleState>(SymbolEqualityComparer.Default),
                    new Dictionary<ISymbol, TransferState>(SymbolEqualityComparer.Default),
                    [],
                    []);
            }

            paths = EnterSecondNames(paths);

            Dictionary<ISymbol, OwnerState> owners = new(SymbolEqualityComparer.Default);
            HashSet<ISymbol> ownerSymbols = new(SymbolEqualityComparer.Default);
            foreach (FlowSnapshot path in paths)
            {
                ownerSymbols.UnionWith(path.Owners.Keys);
            }

            foreach (ISymbol symbol in ownerSymbols)
            {
                OwnerState? first = paths
                    .Select(path => path.Owners.TryGetValue(symbol, out OwnerState? owner) ? owner : null)
                    .FirstOrDefault(owner => owner is not null);
                // UGG override: UGG3105
                // Why: Each symbol comes from some path's keys, so a state is found; the check satisfies the compiler's null analysis.
                if (first is null)
                {
                    continue;
                }

                OwnerState merged = first.Clone();
                bool presentOnEveryPath = true;
                foreach (FlowSnapshot path in paths)
                {
                    if (!path.Owners.TryGetValue(symbol, out OwnerState? owner))
                    {
                        presentOnEveryPath = false;
                        continue;
                    }

                    merged.Returned &= owner.Returned;
                    merged.Disposed &= owner.Disposed;
                    merged.Retired &= owner.Retired;
                    merged.Unleased &= owner.Unleased;
                    merged.ScopedOwnerEligible &= owner.ScopedOwnerEligible;
                    merged.Ambiguous |= owner.Ambiguous;
                    merged.ScopedPending |= owner.ScopedPending;
                    merged.ScopedPendingPreparedOnly &= owner.ScopedPendingPreparedOnly;
                    merged.ScopedPendingAmbiguous |= owner.ScopedPendingAmbiguous;
#pragma warning disable HLQ012 // CollectionsMarshal is unavailable on the analyzer's netstandard2.0 target.
                    foreach (GenerationLivenessFact fact in owner.LivenessFacts)
                    {
                        if (!merged.LivenessFacts.Any(existing => existing.SameAs(fact)))
                        {
                            merged.LivenessFacts.Add(fact);
                        }
                    }
#pragma warning restore HLQ012
                }

                bool canAssumeActiveWhenAbsent =
                    merged.CanAssumeActiveWhenAbsent
                    && paths
                        .Where(path => path.Owners.ContainsKey(symbol))
                        .Select(path => path.Owners[symbol])
                        .All(IsImplicitlyActiveOwner);
                if (!presentOnEveryPath
                    && !canAssumeActiveWhenAbsent)
                {
                    merged.Ambiguous = true;
                    merged.ScopedOwnerEligible = false;
                }

                if (paths.Any(path => path.Owners.TryGetValue(symbol, out OwnerState? owner) && owner.Returned != merged.Returned)
                    || paths.Any(path => path.Owners.TryGetValue(symbol, out OwnerState? owner) && owner.Disposed != merged.Disposed)
                    || paths.Any(path => path.Owners.TryGetValue(symbol, out OwnerState? owner) && owner.Retired != merged.Retired)
                    || paths.Any(path => path.Owners.TryGetValue(symbol, out OwnerState? owner) && owner.Unleased != merged.Unleased))
                {
                    merged.Ambiguous = true;
                }

                if (paths.Any(path => path.Owners.TryGetValue(symbol, out OwnerState? owner) && owner.ScopedPending != merged.ScopedPending)
                    && !merged.ScopedPendingPreparedOnly)
                {
                    merged.ScopedPendingAmbiguous = true;
                }

                merged.GenerationRelation = !presentOnEveryPath
                    && canAssumeActiveWhenAbsent
                        ? GenerationRelationKind.Exact
                        : MergeOwnerGenerationRelation(paths, first);
                if (merged.GenerationRelation == GenerationRelationKind.Unknown)
                {
                    merged.Generation = paths
                        .Where(path => path.Owners.ContainsKey(symbol))
                        .Select(path => path.Owners[symbol].Generation)
                        .DefaultIfEmpty(first.Generation)
                        .Max();
                }

                owners.Add(symbol, merged);
            }

            Dictionary<ISymbol, HandleState> handles = new(SymbolEqualityComparer.Default);
            HashSet<ISymbol> handleSymbols = new(SymbolEqualityComparer.Default);
            foreach (FlowSnapshot path in paths)
            {
                handleSymbols.UnionWith(path.Handles.Keys);
            }

            foreach (ISymbol symbol in handleSymbols)
            {
                HandleState? first = paths
                    .Select(path => path.Handles.TryGetValue(symbol, out HandleState? handle) ? handle : null)
                    .FirstOrDefault(handle => handle is not null);
                // UGG override: UGG3105
                // Why: Each symbol comes from some path's keys, so a state is found; the check satisfies the compiler's null analysis.
                if (first is null)
                {
                    continue;
                }

                OwnerState owner = first.Owner.Symbol is not null
                    && owners.TryGetValue(first.Owner.Symbol, out OwnerState? mergedOwner)
                    ? mergedOwner
                    : first.Owner.Clone();
                HandleState mergedHandle = first.Clone(owner);
                bool presentOnEveryPath = true;
                foreach (FlowSnapshot path in paths)
                {
                    if (!path.Handles.TryGetValue(symbol, out HandleState? handle))
                    {
                        presentOnEveryPath = false;
                        continue;
                    }

                    mergedHandle.Returned &= handle.Returned;
                    mergedHandle.Ambiguous |= handle.Ambiguous;
                    mergedHandle.ConditionalPending |= handle.ConditionalPending;
                    mergedHandle.ScopedPendingBeforeAcquisition |= handle.ScopedPendingBeforeAcquisition;
                }

                if (!presentOnEveryPath)
                {
                    bool allPresentPathsEnded = paths
                        .Where(path => path.Handles.ContainsKey(symbol))
                        .Select(path => path.Handles[symbol])
                        .All(IsHandleEnded);
                    if (allPresentPathsEnded)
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

                if (paths.Any(path => path.Handles.TryGetValue(symbol, out HandleState? handle) && handle.Returned != mergedHandle.Returned))
                {
                    mergedHandle.Ambiguous = true;
                }

                mergedHandle.GenerationRelation = MergeHandleGenerationRelation(paths, symbol, first, mergedHandle);
                if (!presentOnEveryPath
                    && !mergedHandle.Ambiguous
                    && mergedHandle.Returned)
                {
                    mergedHandle.GenerationRelation = GenerationRelationKind.Current;
                }
                if (mergedHandle.GenerationRelation == GenerationRelationKind.Unknown)
                {
                    mergedHandle.Generation = paths
                        .Where(path => path.Handles.ContainsKey(symbol))
                        .Select(path => path.Handles[symbol].Generation)
                        .DefaultIfEmpty(first.Generation)
                        .Max();
                }

                handles.Add(symbol, mergedHandle);
            }

            Dictionary<ISymbol, TransferState> transfers = new(SymbolEqualityComparer.Default);
            HashSet<ISymbol> transferSymbols = new(SymbolEqualityComparer.Default);
            foreach (FlowSnapshot path in paths)
            {
                transferSymbols.UnionWith(path.Transfers.Keys);
            }

            foreach (ISymbol symbol in transferSymbols)
            {
                TransferState? first = paths
                    .Select(path => path.Transfers.TryGetValue(symbol, out TransferState? transfer) ? transfer : null)
                    .FirstOrDefault(transfer => transfer is not null);
                // UGG override: UGG3105
                // Why: Each symbol comes from some path's keys, so a state is found; the check satisfies the compiler's null analysis.
                if (first is null)
                {
                    continue;
                }

                TransferState merged = first.Clone();
                TransferState[] present = paths
                    .Select(path => path.Transfers.TryGetValue(symbol, out TransferState? transfer) ? transfer : null)
                    .Where(transfer => transfer is not null)
                    .Cast<TransferState>()
                    .ToArray();
                int joining = paths.Length;
                TransferState[] live = present.Where(transfer => !transfer.RefutedByPresence).ToArray();
                if (live.Length != 0 && live.Length != present.Length)
                {
                    joining -= present.Length - live.Length;
                    present = live;
                    first = live[0];
                    merged = first.Clone();
                }

                if (present.Length != joining
                    || present.Any(transfer => transfer.Kind != first.Kind)
                    || present.Any(transfer => transfer.Status != first.Status)
                    || present.Any(transfer => !string.Equals(transfer.OwnershipIdentity, first.OwnershipIdentity, StringComparison.Ordinal)))
                {
                    merged.Status = TransferStatus.Ambiguous;
                }

                merged.MustEnd = present.Any(transfer => transfer.MustEnd);
                merged.ConditionalPending = present.Any(transfer => transfer.ConditionalPending);
                merged.MayBePresentWithoutAuthority = present.Any(transfer => transfer.MayBePresentWithoutAuthority);
                merged.DisposedOnSomePath = present.Any(transfer => transfer.DisposedOnSomePath);
                merged.HasConstructedControl = present.Length == paths.Length && present.All(transfer => transfer.HasConstructedControl);
                if ((present.Length == joining || IsPatternName(symbol))
                    && present.All(transfer => transfer.Status is TransferStatus.Unowned or TransferStatus.Disposed or TransferStatus.Moved))
                {
                    merged.Status = present.All(transfer => transfer.Status == TransferStatus.Moved)
                        ? TransferStatus.Moved
                        : present.All(transfer => transfer.Status == TransferStatus.Disposed)
                            ? TransferStatus.Disposed
                            : TransferStatus.Unowned;
                    merged.MustEnd = false;
                }
                transfers.Add(symbol, merged);
            }

            List<RegionScope> regions = [];
            foreach (FlowSnapshot path in paths)
            {
#pragma warning disable HLQ012 // CollectionsMarshal is unavailable on the analyzer's netstandard2.0 target.
                foreach (RegionScope region in path.Regions)
                {
                    if (!regions.Any(existing => string.Equals(existing.Name, region.Name, StringComparison.Ordinal) && existing.Start == region.Start))
                    {
                        regions.Add(region);
                    }
                }
#pragma warning restore HLQ012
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

            FlowSnapshot joined = new(owners, handles, transfers, regions, borrowed);
            foreach (KeyValuePair<ISymbol, ISymbol> alias in paths[0].Aliases)
            {
                // A name stays a second name only while every joining path agrees on what it names.
                if (paths.All(path => path.Aliases.TryGetValue(alias.Key, out ISymbol? other)
                    && SymbolEqualityComparer.Default.Equals(other, alias.Value)))
                {
                    joined.Aliases.Add(alias.Key, alias.Value);
                }
            }

            return joined;
        }

        private static void CopyAliases(Dictionary<ISymbol, ISymbol> source, Dictionary<ISymbol, ISymbol> destination)
        {
            foreach (KeyValuePair<ISymbol, ISymbol> alias in source)
            {
                destination.Add(alias.Key, alias.Value);
            }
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

            FlowSnapshot clone = new(owners, handles, transfers, [.. snapshot.Regions], borrowed);
            CopyAliases(snapshot.Aliases, clone.Aliases);
            return clone;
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
            IReadOnlyList<FlowSnapshot> paths,
            OwnerState first)
        {
            // UGG override: UGG4003
            // Why: Each snapshot stores an owner under that owner's own symbol, and this owner came from such a snapshot.
            OwnerState[] states = paths
                .Select(path => path.Owners.TryGetValue(first.Symbol!, out OwnerState? owner) ? owner : null)
                .Where(owner => owner is not null)
                .Cast<OwnerState>()
                .ToArray();

            // UGG override: UGG3103
            // Why: An owner missing from some path, or ambiguous on one, has no known generation relation after the join.
            if (states.Length != paths.Count || states.Any(state => state.Ambiguous))
            {
                return GenerationRelationKind.Unknown;
            }

            GenerationRelationKind relation = JoinGenerationRelations(states.Select(state => state.GenerationRelation));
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
            IReadOnlyList<FlowSnapshot> paths,
            ISymbol symbol,
            HandleState first,
            HandleState merged)
        {
            HandleState[] states = paths
                .Select(path => path.Handles.TryGetValue(symbol, out HandleState? handle) ? handle : null)
                .Where(handle => handle is not null)
                .Cast<HandleState>()
                .ToArray();

            // UGG override: UGG3103
            // Why: A handle missing from some path, or ambiguous on one, has no known generation relation after the join.
            if (states.Length != paths.Count || states.Any(state => state.Ambiguous))
            {
                return GenerationRelationKind.Unknown;
            }

            GenerationRelationKind relation = JoinGenerationRelations(states.Select(state => state.GenerationRelation));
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
                || left.Transfers.Count != right.Transfers.Count
                || left.Aliases.Count != right.Aliases.Count
                || left.Aliases.Any(alias => !right.Aliases.TryGetValue(alias.Key, out ISymbol? target)
                    || !SymbolEqualityComparer.Default.Equals(target, alias.Value)))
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
                    || pair.Value.HasConstructedControl != other.HasConstructedControl
                    || pair.Value.DisposedOnSomePath != other.DisposedOnSomePath
                    || pair.Value.RefutedByPresence != other.RefutedByPresence)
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

            // Tree mode; the control-flow graph lowers the statement, see VisitFlowCapture.
            IOperation? resource = operation.Resources is IVariableDeclarationGroupOperation ? null : Unwrap(operation.Resources);
            HandleState? existing = IsHandleType(resource?.Type) ? GetHandle(resource) : null;
            TransferState? existingTransfer = IsNativeTransfer(resource?.Type) ? GetTransfer(resource)
                : IsNativeBuilder(resource?.Type) ? GetBuilder(resource)
                : null;
            base.VisitUsing(operation);
            if (existing?.Symbol is not null)
            {
                existing.Returned = true;
            }

            if (existingTransfer is not null)
            {
                MarkTransferIdentity(existingTransfer.OwnershipIdentity, TransferStatus.Disposed);
            }
        }

        public override void VisitFlowCapture(IFlowCaptureOperation operation)
        {
            IOperation? value = Unwrap(operation.Value);
            if (value is not null)
            {
                _flowCaptureOperations[operation.Id] = value;
                // The lowered "using (value)" keeps a hidden copy that the lowered finally disposes.
                if (value.Syntax.Parent is UsingStatementSyntax statement && statement.Expression == value.Syntax)
                {
                    ISymbol? resource = IsHandleType(value.Type) ? GetHandle(value)?.Symbol
                        : IsNativeTransfer(value.Type) ? GetTransfer(value)?.Symbol
                        : IsNativeBuilder(value.Type) ? GetBuilder(value)?.Symbol
                        : null;
                    if (resource is not null)
                    {
                        _usingCaptures[operation.Id] = resource;
                    }
                }
                else if (IsNativeTransfer(value.Type)
                    && TryFindConditionalOrCoalesceTransferTarget(value, out bool _) is { Symbol: { } conditionalTarget })
                {
                    _conditionalTransferCaptures.Add(operation.Id);
                    if (IsNullValue(value))
                    {
                        _transfers[conditionalTarget] = TransferState.Create(
                            conditionalTarget,
                            value.Syntax,
                            TransferStatus.Unowned,
                            mustEnd: false,
                            isUsing: false);
                    }
                }
            }

            base.VisitFlowCapture(operation);
        }

        public override void VisitDeclarationPattern(IDeclarationPatternOperation operation)
        {
            TrackPatternAlias(operation, operation.DeclaredSymbol);
            base.VisitDeclarationPattern(operation);
        }

        public override void VisitRecursivePattern(IRecursivePatternOperation operation)
        {
            TrackPatternAlias(operation, operation.DeclaredSymbol);
            base.VisitRecursivePattern(operation);
        }

        private void TrackPatternAlias(IPatternOperation pattern, ISymbol? declared)
        {
            if (declared is not ILocalSymbol local || !IsAliasedType(local.Type))
            {
                return;
            }

            _patternAliases.Remove(local);
            if (IsStoredResult(pattern))
            {
                return;
            }

            IOperation? operand = Dereference(MatchedOperand(pattern));
            ISymbol? source = ResolveAlias(GetSymbol(operand));
            // UGG override: UGG4003
            // Why: The source symbol was just found to be a variable or field, which is impossible without an operand.
            if (source is ILocalSymbol or IParameterSymbol or IFieldSymbol
                && !SymbolEqualityComparer.Default.Equals(source, local)
                && IsAliasedType(operand!.Type))
            {
                _handles.Remove(local);
                _owners.Remove(local);
                _transfers.Remove(local);
                _patternAliases[local] = source;
            }
        }

        // "bool m = x is { } y;": the result is kept, not branched on, so y is not assigned afterwards.
        private static bool IsStoredResult(IPatternOperation pattern)
        {
            if (pattern is IDeclarationPatternOperation { MatchesNull: true })
            {
                return false;
            }

            IOperation? node = pattern;
            while (node is IPatternOperation)
            {
                node = node.Parent;
            }

            if (node is not IIsPatternOperation)
            {
                return false;
            }

            return node.Parent is ISimpleAssignmentOperation;
        }

        // The expression whose value a pattern binds: not a property of it, and an element only of a tuple literal.
        private IOperation? MatchedOperand(IPatternOperation pattern) => pattern.Parent switch
        {
            IIsPatternOperation test => test.Value,
            ISwitchExpressionArmOperation { Parent: ISwitchExpressionOperation arms } => arms.Value,
            IPatternCaseClauseOperation { Parent: ISwitchCaseOperation { Parent: ISwitchOperation cases } } => cases.Value,
            IBinaryPatternOperation or INegatedPatternOperation => MatchedOperand((IPatternOperation)pattern.Parent),
            IRecursivePatternOperation outer when Dereference(MatchedOperand(outer)) is ITupleOperation tuple
                && outer.DeconstructionSubpatterns.IndexOf(pattern) is int index and >= 0 => tuple.Elements[index],
            _ => null
        };

        private IOperation? Dereference(IOperation? operation)
        {
            IOperation? value = Unwrap(operation);
            while (value is IFlowCaptureReferenceOperation capture
                && _flowCaptureOperations.TryGetValue(capture.Id, out IOperation? captured))
            {
                value = Unwrap(captured);
            }

            return value;
        }

        private bool IsAliasedType(ITypeSymbol? type)
        {
            if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
            {
                type = nullable.TypeArguments[0];
            }

            return IsHandleType(type)
                || IsOwnerType(type)
                || IsNativeTransfer(type)
                || IsNativeBuilder(type)
                || IsNativeWorkspace(type);
        }

        private ISymbol? ResolveAlias(ISymbol? symbol) =>
            symbol is not null && _patternAliases.TryGetValue(symbol, out ISymbol? aliased) ? aliased : symbol;

        // Writing either name parts them: the pattern local keeps the value it took ("_t = null; t.Dispose();").
        private void EndPatternAlias(IOperation? target)
        {
            // UGG override: UGG3105
            // Why: A write target that names no symbol has no pattern alias to end.
            if (GetSymbol(Dereference(target)) is not { } symbol)
            {
                return;
            }

            _patternAliases.Remove(symbol);
            foreach (ISymbol name in _patternAliases
                .Where(alias => SymbolEqualityComparer.Default.Equals(alias.Value, symbol))
                .Select(alias => alias.Key)
                .ToArray())
            {
                _patternAliases.Remove(name);
            }
        }

        private ISymbol[] NamesOf(ISymbol variable) => _patternAliases
            .Where(alias => SymbolEqualityComparer.Default.Equals(alias.Value, variable))
            .Select(alias => alias.Key)
            .OrderBy(name => name.Locations[0].SourceSpan.Start)
            .ToArray();

        private bool IsNamedAfter(ISymbol name, SyntaxNode assignment, SemanticModel model) =>
            (_analysisRootOperation?.Syntax ?? assignment.SyntaxTree.GetRoot()).DescendantNodes().OfType<IdentifierNameSyntax>().Any(reference =>
                reference.SpanStart > assignment.Span.End
                && string.Equals(reference.Identifier.ValueText, name.Name, StringComparison.Ordinal)
                && SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(reference).Symbol, name));

        private void HandOver(ISimpleAssignmentOperation operation)
        {
            if (GetSymbol(Dereference(operation.Target)) is not { } variable
                || variable is not (ILocalSymbol or IParameterSymbol))
            {
                return;
            }

            ISymbol[] names = NamesOf(variable);
            if (names.Length == 0)
            {
                return;
            }

            SemanticModel model = _context.Compilation.GetSemanticModel(operation.Syntax.SyntaxTree);
            ISymbol[] visible = names.Where(name => model.LookupSymbols(operation.Syntax.SpanStart, name: name.Name)
                .Contains(name, SymbolEqualityComparer.Default)).ToArray();
            bool moved = false;
            ISymbol? holder = null;
            if (visible.Length != 0)
            {
                holder = visible.FirstOrDefault(name => IsNamedAfter(name, operation.Syntax, model)) ?? visible[0];
                if (_transfers.TryGetValue(variable, out TransferState? transfer)
                    && transfer.Kind is OwnershipKind.Transfer or OwnershipKind.Builder)
                {
                    _transfers.Remove(variable);
                    transfer.Symbol = holder;
                    _transfers[holder] = transfer;
                    moved = true;
                }

                if (_handles.TryGetValue(variable, out HandleState? handle))
                {
                    _handles.Remove(variable);
                    handle.Symbol = holder;
                    _handles[holder] = handle;
                    moved = true;
                }
            }

            foreach (ISymbol name in names)
            {
                _patternAliases.Remove(name);
            }

            if (moved)
            {
                foreach (ISymbol name in visible.Where(name => !SymbolEqualityComparer.Default.Equals(name, holder)))
                {
                    // UGG override: UGG4003
                    // Why: The flag is set only after assigning a non-null holder symbol.
                    _patternAliases[name] = holder!;
                }
            }
        }

        public override void VisitCompoundAssignment(ICompoundAssignmentOperation operation)
        {
            base.VisitCompoundAssignment(operation);
            EndPatternAlias(operation.Target);
        }

        public override void VisitCoalesceAssignment(ICoalesceAssignmentOperation operation)
        {
            base.VisitCoalesceAssignment(operation);
            EndPatternAlias(operation.Target);
        }

        public override void VisitInvocation(IInvocationOperation operation)
        {
            _context.CancellationToken.ThrowIfCancellationRequested();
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
                && (IsNativeTransfer(operation.TargetMethod.ContainingType)
                    || operation.IsImplicit
                        && string.Equals(operation.TargetMethod.Name, "Dispose", StringComparison.Ordinal)
                        && IsNativeTransfer(Unwrap(operation.Instance)?.Type)))
            {
                ProcessTransferInvocation(operation);
            }

            if (IsBuilderFactoryOperation(operation))
            {
                RegisterBuilderFactory(
                    operation,
                    operation.TargetMethod.Name);
            }
            else if (IsNativeBuilder(operation.TargetMethod.ContainingType)
                || operation.IsImplicit
                    && string.Equals(operation.TargetMethod.Name, "Dispose", StringComparison.Ordinal)
                    && IsNativeBuilder(Unwrap(operation.Instance)?.Type))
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
                if (Unwrap(operation.Instance) is IFlowCaptureReferenceOperation copy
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

                LifecycleEffect effect = GetLifecycleEffect(operation.TargetMethod, argument.Parameter);
                if (effect is not LifecycleEffect.None)
                {
                    ProcessOwnerLifecycle(argumentOwner, ToMethodName(effect), operation.Syntax);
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

            MergeSnapshots(whenTrue, whenFalse);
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

            // UGG override: UGG7001
            // Why: Only a block with a single statement is examined for a guaranteed cleanup; longer blocks are left to normal flow analysis.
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
            FlowSnapshot header = CaptureSnapshot();
            bool previousSuppression = _suppressDiagnostics;
            _suppressDiagnostics = true;
            bool settled;
            do
            {
                _context.CancellationToken.ThrowIfCancellationRequested();
                RestoreSnapshot(header);
                visit();
                // Each body exit is merged into the state before it. The merge only adds names, moves each flag, status
                // and generation relation one way, and the generations are finite, so the state stops changing.
                FlowSnapshot next = MergeSnapshotsForResult(header, CaptureSnapshot());
                settled = SnapshotEquivalent(header, next);
                header = next;
            }
            while (!settled);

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

            MergeSnapshots(paths.ToArray());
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

            MergeSnapshots(paths.ToArray());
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
            if (operation.Property.ContainingType.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T
                && string.Equals(operation.Property.Name, "HasValue", StringComparison.Ordinal)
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

            HandleState? handle = GetHandle(Unwrap(operation.Instance));
            if (handle is not null)
            {
                CheckHandleUse(handle, operation.Syntax, operation.Property.Name);
            }

            CheckConditionalRead(operation);
            base.VisitPropertyReference(operation);
        }

        // "x?.Member" reads through a capture of x. Only a value disposed on some path is reported: ?. allows absence.
        private void CheckConditionalRead(IPropertyReferenceOperation operation)
        {
            IOperation? receiver = Unwrap(operation.Instance);
            if (receiver is IInvocationOperation extraction && IsNullableValueExtraction(extraction))
            {
                receiver = Unwrap(extraction.Instance);
            }

            if (receiver is IFlowCaptureReferenceOperation
                && ResolveAlias(GetSymbol(Dereference(receiver))) is { } symbol
                && _transfers.TryGetValue(symbol, out TransferState? transfer)
                && transfer.Kind == OwnershipKind.Transfer
                && transfer.DisposedOnSomePath && transfer.Status != TransferStatus.Active)
            {
                CheckTransferActive(transfer, operation.Syntax, operation.Property.Name);
            }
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
            HandOver(operation);
            IOperation? value = Unwrap(operation.Value);
            if (IsDefaultHandleValue(value))
            {
                // UGG override: UGG4003
                // Why: The test just above succeeds only for a value that is present and has a handle type.
                RegisterDefaultHandle(GetTarget(operation.Target), value!.Type!);
                base.VisitSimpleAssignment(operation);
                EndPatternAlias(operation.Target);
                return;
            }
            if (IsNativeTransfer(operation.Target.Type))
            {
                ProcessTransferAssignment(
                    GetTarget(operation.Target),
                    value);
            }

            if (IsNativeBuilder(operation.Target.Type))
            {
                ProcessBuilderAssignment(
                    GetTarget(operation.Target),
                    value);
            }

            if (IsNativeWorkspace(operation.Target.Type))
            {
                ProcessWorkspaceAssignment(
                    GetTarget(operation.Target),
                    value);
            }

            if (value is not null && value is not IObjectCreationOperation
                && !IsHandleCreatingInvocation(value) && !IsPooledMoveInvocation(value))
            {
                Target target = GetTarget(operation.Target);
                if (IsHandleType(value.Type) && GetHandle(value) is HandleState handle)
                {
                    ReportHandleTransfer(handle, target);
                }
                else if (TryRegisterSharedPoolLocal(target, value))
                {
                }
                else if (IsOwnerType(value.Type)
                    && GetOwner(value) is OwnerState owner
                    && !SymbolEqualityComparer.Default.Equals(owner.Symbol, target.Symbol))
                {
                    ReportOwnerTransfer(owner, target);
                }
            }

            base.VisitSimpleAssignment(operation);
            EndPatternAlias(operation.Target);
        }

        public override void VisitVariableDeclarator(IVariableDeclaratorOperation operation)
        {
            IOperation? value = Unwrap(operation.Initializer?.Value);
            if (IsDefaultHandleValue(value))
            {
                // UGG override: UGG4003
                // Why: The test just above succeeds only for a value that is present and has a handle type.
                RegisterDefaultHandle(new Target(operation.Symbol, operation.Syntax), value!.Type!);
                base.VisitVariableDeclarator(operation);
                return;
            }
            if (IsNativeTransfer(operation.Symbol.Type))
            {
                ProcessTransferAssignment(
                    new Target(operation.Symbol, operation.Syntax),
                    value);
            }

            if (IsNativeBuilder(operation.Symbol.Type))
            {
                ProcessBuilderAssignment(
                    new Target(operation.Symbol, operation.Syntax),
                    value);
            }

            if (IsNativeWorkspace(operation.Symbol.Type))
            {
                ProcessWorkspaceAssignment(
                    new Target(operation.Symbol, operation.Syntax),
                    value);
            }

            if (value is not null && value is not IObjectCreationOperation
                && !IsHandleCreatingInvocation(value) && !IsPooledMoveInvocation(value))
            {
                Target target = new(operation.Symbol, operation.Syntax);
                if (IsHandleType(value.Type) && GetHandle(value) is HandleState handle)
                {
                    ReportHandleTransfer(handle, target);
                }
                else if (TryRegisterSharedPoolLocal(target, value))
                {
                }
                else if (IsOwnerType(value.Type)
                    && GetOwner(value) is OwnerState owner
                    && !SymbolEqualityComparer.Default.Equals(owner.Symbol, target.Symbol))
                {
                    ReportOwnerTransfer(owner, target);
                }
            }

            base.VisitVariableDeclarator(operation);
        }

        public override void VisitArgument(IArgumentOperation operation)
        {
            AnalyzeArgument(operation);
            if (operation.Parameter?.RefKind is RefKind.Out or RefKind.Ref)
            {
                if (operation.Parent is IInvocationOperation { TargetMethod.Name: "Move" }
                    && GetSymbol(Dereference(operation.Value)) is { } source
                    && _transfers.TryGetValue(source, out TransferState? gone) && gone.Kind == OwnershipKind.Transfer)
                {
                    foreach (ISymbol name in NamesOf(source))
                    {
                        TransferState copy = gone.Clone();
                        copy.Symbol = name;
                        copy.Status = TransferStatus.Moved;
                        copy.MustEnd = false;
                        _transfers[name] = copy;
                    }
                }

                EndPatternAlias(operation.Value);
            }
        }

        private void AnalyzeArgument(IArgumentOperation operation)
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
                if (operation.Parent is not IInvocationOperation transferCall
                    || !IsTransferMoveInvocation(transferCall)
                    || operation.Parameter?.RefKind != RefKind.Ref)
                {
                    if (!IsTransferMoveInvocation(value)
                        && !IsTransferFactoryInvocation(value)
                        && GetTransfer(value) is TransferState transfer)
                    {
                        string destination = operation.Parent is IInvocationOperation invocation
                            ? invocation.TargetMethod.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)
                            : "the call argument";
                        ReportTransferCopy(
                            transfer,
                            operation.Syntax,
                            destination);
                    }
                }
            }

            if (value is not null
                && IsNativeBuilder(value.Type)
                && !IsBuilderFactoryOperation(value)
                && !IsCompositeBuilderBorrowArgument(operation))
            {
                string destination = operation.Parent is IInvocationOperation invocation
                    ? invocation.TargetMethod.ToDisplayString(
                        SymbolDisplayFormat.MinimallyQualifiedFormat)
                    : "the call argument";
                if (GetBuilder(value) is TransferState builder)
                {
                    ReportTransferCopy(
                        builder,
                        operation.Syntax,
                        destination);
                }
                else
                {
                    ReportUnknownBuilderCopy(
                        operation.Syntax,
                        destination);
                }
            }

            if (value is not null
                && IsNativeWorkspace(value.Type)
                && !IsWorkspaceFactoryOperation(value)
                && !IsWorkspaceBorrowArgument(operation))
            {
                string destination = operation.Parent is IInvocationOperation invocation
                    ? invocation.TargetMethod.ToDisplayString(
                        SymbolDisplayFormat.MinimallyQualifiedFormat)
                    : "the call argument";
                if (GetWorkspace(value) is TransferState workspace)
                {
                    ReportTransferCopy(
                        workspace,
                        operation.Syntax,
                        destination);
                }
                else
                {
                    ReportUnknownWorkspaceCopy(
                        operation.Syntax,
                        destination);
                }
            }

            if (value is not null && value is not IObjectCreationOperation)
            {
                // UGG override: UGG7001
                // Why: The prepared form returns its lease through the third parameter.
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
                    if (operation.Parent is IInvocationOperation invocation
                        && (IsTransferFactoryInvocation(invocation)
                            || IsBuilderFactoryOperation(invocation)
                            || GetLifecycleEffect(invocation.TargetMethod, operation.Parameter)
                                is not LifecycleEffect.None
                            || IsNonRetainingOwnerParameter(
                                invocation.TargetMethod,
                                operation.Parameter)))
                    {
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
                && IsNativeBuilder(value.Type)
                && !IsBuilderFactoryOperation(value))
            {
                if (GetBuilder(value) is TransferState builder)
                {
                    ReportTransferCopy(
                        builder,
                        operation.Syntax,
                        "the return value");
                }
                else
                {
                    ReportUnknownBuilderCopy(
                        operation.Syntax,
                        "the return value");
                }
            }

            if (value is not null
                && IsNativeWorkspace(value.Type)
                && !IsWorkspaceFactoryOperation(value))
            {
                if (GetWorkspace(value) is TransferState workspace)
                {
                    ReportTransferCopy(
                        workspace,
                        operation.Syntax,
                        "the return value");
                }
                else
                {
                    ReportUnknownWorkspaceCopy(
                        operation.Syntax,
                        "the return value");
                }
            }

            if (value is not null && value is not IObjectCreationOperation)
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

        public override void VisitAnonymousFunction(IAnonymousFunctionOperation operation)
        {
            _closureDepth++;
            try
            {
                Visit(operation.Body);
            }
            finally
            {
                _closureDepth--;
            }
        }

        public override void VisitLocalFunction(ILocalFunctionOperation operation)
        {
            _closureDepth++;
            try
            {
                Visit(operation.Body);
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
                    // UGG override: UGG4003
                    // Why: Alias resolution returns null only for a null symbol, and a local reference always names a local.
                    _transfers.TryGetValue(
                        ResolveAlias(operation.Local)!,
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

                // UGG override: UGG4003
                // Why: Alias resolution returns null only for a null symbol, and a local reference always names a local.
                if (_handles.TryGetValue(ResolveAlias(operation.Local)!, out HandleState? handle) && !handle.Returned)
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
                else
                {
                    // UGG override: UGG4003
                    // Why: Alias resolution returns null only for a null symbol, and a local reference always names a local.
                    if (_owners.TryGetValue(ResolveAlias(operation.Local)!, out OwnerState? owner) && !owner.IsField)
                    {
                        owner.ScopedOwnerEligible = false;
                        Report(
                            NativeAllocationDiagnosticDescriptors.OwnerAlias,
                            operation.Syntax,
                            owner.DisplayName,
                            "a closure");
                    }
                }
            }
            else if (_isStandaloneClosureAnalysis
                && (IsNativeTransfer(operation.Type)
                    || IsNativeBuilder(operation.Type)
                    || IsNativeWorkspace(operation.Type))
                && IsCapturedByFunction(operation.Local, operation.Syntax)
                && GetNativeOwnership(operation) is TransferState ownership)
            {
                ReportTransferCopy(
                    ownership,
                    operation.Syntax,
                    "a closure");
            }
            else if (_isStandaloneClosureAnalysis
                && IsOwnerType(operation.Type)
                && IsOwnerOfEnclosingLambda(operation.Local, operation.Syntax))
            {
                Report(
                    NativeAllocationDiagnosticDescriptors.OwnerAlias,
                    operation.Syntax,
                    operation.Local.Name,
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
            return containingCallback is not null && !IsDeclaredIn(local, containingCallback);
        }

        private bool IsCapturedByFunction(ILocalSymbol local, SyntaxNode referenceSyntax)
        {
            SyntaxNode? function = referenceSyntax
                .Ancestors()
                .FirstOrDefault(static node => node is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax);
            return function is not null && !IsDeclaredIn(local, function);
        }

        // A lambda inside a lambda keeps an owner of the outer lambda alive past its scope.
        private bool IsOwnerOfEnclosingLambda(ILocalSymbol local, SyntaxNode referenceSyntax)
        {
            AnonymousFunctionExpressionSyntax[] lambdas = referenceSyntax
                .Ancestors()
                .OfType<AnonymousFunctionExpressionSyntax>()
                .ToArray();
            return lambdas.Length != 0
                && !IsDeclaredIn(local, lambdas[0])
                && lambdas.Any(lambda => IsDeclaredIn(local, lambda));
        }

        // UGG override: UGG7001
        // Why: A local is matched to a function span only when it has exactly one declaring syntax reference.
        private bool IsDeclaredIn(ILocalSymbol local, SyntaxNode function) =>
            local.DeclaringSyntaxReferences.Length == 1
            && function.Span.Contains(local.DeclaringSyntaxReferences[0].GetSyntax(_context.CancellationToken).SpanStart);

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
                    ReportUnknownBuilderCopy(
                        operation.Syntax,
                        destination);
                }
                else if (IsNativeWorkspace(operand.Type))
                {
                    ReportUnknownWorkspaceCopy(
                        operation.Syntax,
                        destination);
                }
            }

            if (operand is not null
                && IsOwnerType(operand.Type)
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
            foreach (IOperation element in operation.Elements)
            {
                if (IsNativeTransfer(element.Type)
                    || IsNativeBuilder(element.Type)
                    || IsNativeWorkspace(element.Type))
                {
                    if (GetNativeOwnership(
                        Unwrap(element)) is TransferState transfer)
                    {
                        ReportTransferCopy(
                            transfer,
                            operation.Syntax,
                            "a tuple");
                    }
                    else if (IsNativeBuilder(element.Type))
                    {
                        ReportUnknownBuilderCopy(
                            operation.Syntax,
                            "a tuple");
                    }
                    else if (IsNativeWorkspace(element.Type))
                    {
                        ReportUnknownWorkspaceCopy(
                            operation.Syntax,
                            "a tuple");
                    }
                }
                else if (IsHandleType(element.Type) && GetHandle(Unwrap(element)) is HandleState handle)
                {
                    ReportHandleTransfer(
                        handle,
                        new Target(null, operation.Syntax));
                }
                else if (IsOwnerType(element.Type) && GetOwner(Unwrap(element)) is OwnerState owner)
                {
                    ReportOwnerTransfer(owner, new Target(null, operation.Syntax));
                }
            }

            base.VisitTuple(operation);
        }

        public override void VisitArrayInitializer(IArrayInitializerOperation operation)
        {
            foreach (IOperation element in operation.ElementValues)
            {
                if (IsNativeTransfer(element.Type)
                    || IsNativeBuilder(element.Type)
                    || IsNativeWorkspace(element.Type))
                {
                    if (GetNativeOwnership(
                        Unwrap(element)) is TransferState transfer)
                    {
                        ReportTransferCopy(
                            transfer,
                            operation.Syntax,
                            "an array");
                    }
                    else if (IsNativeBuilder(element.Type))
                    {
                        ReportUnknownBuilderCopy(
                            operation.Syntax,
                            "an array");
                    }
                    else if (IsNativeWorkspace(element.Type))
                    {
                        ReportUnknownWorkspaceCopy(
                            operation.Syntax,
                            "an array");
                    }
                }
                else if (IsHandleType(element.Type) && GetHandle(Unwrap(element)) is HandleState handle)
                {
                    ReportHandleTransfer(
                        handle,
                        new Target(null, operation.Syntax));
                }
                else if (IsOwnerType(element.Type) && GetOwner(Unwrap(element)) is OwnerState owner)
                {
                    ReportOwnerTransfer(owner, new Target(null, operation.Syntax));
                }
            }

            base.VisitArrayInitializer(operation);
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

            foreach (IOperation part in operation.Target.DescendantsAndSelf().Where(part => part is not ITupleOperation))
            {
                EndPatternAlias(part);
            }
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
                        ResolveAlias(GetSymbol(Unwrap(conditional.Operation))),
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
                && property.Property.ContainingType.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T
                && string.Equals(property.Property.Name, "HasValue", StringComparison.Ordinal)
                && SymbolEqualityComparer.Default.Equals(ResolveAlias(GetSymbol(Unwrap(property.Instance))), transferSymbol))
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
                ResolveAlias(model.GetSymbolInfo(
                    expression,
                    _context.CancellationToken).Symbol),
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
                && string.Equals(operation.TargetMethod.Name, "Dispose", StringComparison.Ordinal)
                && (builder.Status is TransferStatus.Moved or TransferStatus.Disposed
                    || builder.Status == TransferStatus.Unowned && builder.HasConstructedControl))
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
            _transfers[target.Symbol] = TransferState.CreateBuilder(
                target.Symbol,
                operation.Syntax,
                TransferStatus.Active,
                mustEnd: true,
                isUsing: IsUsingSyntax(
                    operation.Syntax,
                    target.Symbol));
        }

        private void RegisterWorkspaceFactory(
            IOperation operation,
            string operationName)
        {
            Target target = FindTarget(operation);
            if (target.Symbol is IFieldSymbol field
                && IsProvenWorkspaceOwnerField(field))
            {
                _transfers[target.Symbol] = TransferState.CreateWorkspace(
                    target.Symbol,
                    operation.Syntax,
                    TransferStatus.Active,
                    mustEnd: false,
                    isUsing: false);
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
            _transfers[target.Symbol] = TransferState.CreateWorkspace(
                target.Symbol,
                operation.Syntax,
                TransferStatus.Active,
                mustEnd: true,
                isUsing: IsUsingSyntax(
                    operation.Syntax,
                    target.Symbol));
        }

        private void ProcessBuilderAssignment(
            Target target,
            IOperation? value)
        {
            if (target.Symbol is null)
            {
                if (value is not null
                    && IsNativeBuilder(value.Type)
                    && !IsBuilderFactoryOperation(value))
                {
                    if (GetBuilder(value) is TransferState discarded)
                    {
                        ReportTransferCopy(
                            discarded,
                            target.Syntax,
                            "a discarded value");
                    }
                    else
                    {
                        ReportUnknownBuilderCopy(
                            target.Syntax,
                            "a discarded value");
                    }
                }

                return;
            }

            if (value is null || IsNullValue(value))
            {
                ReportActiveTransferOverwrite(target);
                _transfers[target.Symbol] = TransferState.CreateBuilder(
                    target.Symbol,
                    target.Syntax,
                    TransferStatus.Unowned,
                    mustEnd: false,
                    isUsing: false);
                return;
            }

            if (IsBuilderFactoryOperation(value))
            {
                return;
            }

            if (IsNativeBuilder(value.Type))
            {
                TransferState? source = GetBuilder(value);
                if (source is null)
                {
                    ReportActiveTransferOverwrite(target);
                    Report(
                        NativeAllocationDiagnosticDescriptors.BuilderAlias,
                        target.Syntax,
                        "the builder expression",
                        target.Symbol.Name);
                    _transfers[target.Symbol] = TransferState.CreateBuilder(
                        target.Symbol,
                        target.Syntax,
                        TransferStatus.Ambiguous,
                        mustEnd: target.Symbol is ILocalSymbol,
                        isUsing: IsUsingSyntax(
                            target.Syntax,
                            target.Symbol));
                    return;
                }

                if (SymbolEqualityComparer.Default.Equals(
                    source.Symbol,
                    target.Symbol))
                {
                    return;
                }

                ReportActiveTransferOverwrite(target);
                ReportTransferCopy(
                    source,
                    target.Syntax,
                    target.Symbol.Name);
                _transfers[target.Symbol] = source.CloneFor(
                    target.Symbol,
                    mustEnd: target.Symbol is ILocalSymbol,
                    isUsing: IsUsingSyntax(
                        target.Syntax,
                        target.Symbol),
                target.Syntax);
            }
        }

        private void ProcessWorkspaceAssignment(
            Target target,
            IOperation? value)
        {
            if (target.Symbol is null)
            {
                if (value is not null
                    && IsNativeWorkspace(value.Type)
                    && !IsWorkspaceFactoryOperation(value))
                {
                    if (GetWorkspace(value) is TransferState discarded)
                    {
                        ReportTransferCopy(
                            discarded,
                            target.Syntax,
                            "a discarded value");
                    }
                    else
                    {
                        ReportUnknownWorkspaceCopy(
                            target.Syntax,
                            "a discarded value");
                    }
                }

                return;
            }

            if (value is null || IsNullValue(value))
            {
                ReportActiveTransferOverwrite(target);
                _transfers[target.Symbol] = TransferState.CreateWorkspace(
                    target.Symbol,
                    target.Syntax,
                    TransferStatus.Unowned,
                    mustEnd: false,
                    isUsing: false);
                return;
            }

            if (IsWorkspaceFactoryOperation(value))
            {
                return;
            }

            if (IsNativeWorkspace(value.Type))
            {
                TransferState? source = GetWorkspace(value);
                if (source is null)
                {
                    ReportActiveTransferOverwrite(target);
                    Report(
                        NativeAllocationDiagnosticDescriptors.WorkspaceAlias,
                        target.Syntax,
                        "the workspace expression",
                        target.Symbol.Name);
                    _transfers[target.Symbol] = TransferState.CreateWorkspace(
                        target.Symbol,
                        target.Syntax,
                        TransferStatus.Ambiguous,
                        mustEnd: target.Symbol is ILocalSymbol,
                        isUsing: IsUsingSyntax(
                            target.Syntax,
                            target.Symbol));
                    return;
                }

                if (SymbolEqualityComparer.Default.Equals(
                    source.Symbol,
                    target.Symbol))
                {
                    return;
                }

                ReportActiveTransferOverwrite(target);
                ReportTransferCopy(
                    source,
                    target.Syntax,
                    target.Symbol.Name);
                _transfers[target.Symbol] = source.CloneFor(
                    target.Symbol,
                    mustEnd: target.Symbol is ILocalSymbol,
                    isUsing: IsUsingSyntax(
                        target.Syntax,
                        target.Symbol),
                    target.Syntax);
            }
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
            bool fromCoalesce = false;
            if (target.Symbol is null)
            {
                target = TryFindConditionalOrCoalesceTransferTarget(operation, out fromCoalesce);
            }

            if (target.Symbol is not ILocalSymbol)
            {
                Report(
                    NativeAllocationDiagnosticDescriptors.TransferAcquisitionEscape,
                    operation.Syntax,
                    operation.TargetMethod.Name);
                return;
            }

            if (fromCoalesce
                && _transfers.TryGetValue(target.Symbol, out TransferState? prior)
                && prior.RefutedByPresence)
            {
                return;
            }

            RegisterTransferDestination(
                target,
                operation.Syntax,
                mustEnd: true,
                isUsing: IsUsingSyntax(operation.Syntax, target.Symbol));
        }

        private Target TryFindConditionalOrCoalesceTransferTarget(IOperation operation, out bool fromCoalesce)
        {
            fromCoalesce = false;
            SyntaxNode current = operation.Syntax;
            bool inConditionalOrCoalesce = false;
            while (current.Parent is not null)
            {
                if (current.Parent is ParenthesizedExpressionSyntax)
                {
                    current = current.Parent;
                    continue;
                }

                if (current.Parent is ConditionalExpressionSyntax conditional
                    && (conditional.WhenTrue == current || conditional.WhenFalse == current))
                {
                    ExpressionSyntax other = conditional.WhenTrue == current ? conditional.WhenFalse : conditional.WhenTrue;
                    if (!IsNullOrDefaultSyntax(other) && other is not InvocationExpressionSyntax)
                    {
                        return new Target(null, operation.Syntax);
                    }

                    inConditionalOrCoalesce = true;
                    current = conditional;
                    continue;
                }

                if (current.Parent is BinaryExpressionSyntax binary
                    && binary.IsKind(SyntaxKind.CoalesceExpression)
                    && binary.Right == current)
                {
                    inConditionalOrCoalesce = true;
                    current = binary;
                    continue;
                }

                break;
            }

            SemanticModel model = _context.Compilation.GetSemanticModel(current.SyntaxTree);
            if (inConditionalOrCoalesce
                && current.Parent is EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax declarator }
                && model.GetDeclaredSymbol(declarator, _context.CancellationToken) is ILocalSymbol declared
                && IsNativeTransfer(declared.Type))
            {
                return new Target(declared, declarator);
            }

            if (current.Parent is AssignmentExpressionSyntax assignment
                && assignment.Right == current
                && (inConditionalOrCoalesce && assignment.IsKind(SyntaxKind.SimpleAssignmentExpression)
                    || assignment.IsKind(SyntaxKind.CoalesceAssignmentExpression))
                && model.GetSymbolInfo(assignment.Left, _context.CancellationToken).Symbol is ILocalSymbol assigned
                && IsNativeTransfer(assigned.Type))
            {
                fromCoalesce = assignment.IsKind(SyntaxKind.CoalesceAssignmentExpression);
                return new Target(assigned, assignment.Left);
            }

            return new Target(null, operation.Syntax);
        }

        private static bool IsNullOrDefaultSyntax(ExpressionSyntax expression) => expression switch
        {
            LiteralExpressionSyntax literal => literal.IsKind(SyntaxKind.NullLiteralExpression)
                || literal.IsKind(SyntaxKind.DefaultLiteralExpression),
            DefaultExpressionSyntax => true,
            ParenthesizedExpressionSyntax parenthesized => IsNullOrDefaultSyntax(parenthesized.Expression),
            CastExpressionSyntax cast => IsNullOrDefaultSyntax(cast.Expression),
            _ => false
        };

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
                _transfers[target.Symbol] = TransferState.Create(
                    target.Symbol,
                    target.Syntax,
                    TransferStatus.Unowned,
                    mustEnd: false,
                    isUsing: false);
                _transfers[target.Symbol].MayBePresentWithoutAuthority = value is not null && !IsNullValue(value)
                    && value.Type is not INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T };
                return;
            }

            if (IsTransferMoveInvocation(value)
                || IsTransferFactoryInvocation(value)
                || (value is IFlowCaptureReferenceOperation capture && _conditionalTransferCaptures.Contains(capture.Id)))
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
            // UGG override: UGG4003
            // Why: Every caller passes a target that names a variable.
            if (!_transfers.TryGetValue(
                    target.Symbol!,
                    out TransferState? previous)
                || previous.Status != TransferStatus.Active
                    && !(previous.Kind == OwnershipKind.Transfer && previous.MustEnd
                    && previous.Status == TransferStatus.Ambiguous))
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

            ISymbol? symbol = ResolveAlias(GetSymbol(operation));
            if (symbol is null && operation is IFlowCaptureReferenceOperation capture)
            {
                _usingCaptures.TryGetValue(capture.Id, out symbol);
            }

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

            ISymbol? symbol = ResolveAlias(GetSymbol(operation));
            if (symbol is null && operation is IFlowCaptureReferenceOperation capture)
            {
                _usingCaptures.TryGetValue(capture.Id, out symbol);
            }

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

            TransferState external = TransferState.CreateExternalBuilder(
                symbol,
                operation.Syntax);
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

            ISymbol? symbol = ResolveAlias(GetSymbol(operation));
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

            TransferState external = TransferState.CreateExternalWorkspace(
                symbol,
                operation.Syntax);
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

        private bool IsProvenWorkspaceOwnerField(
            IFieldSymbol field)
        {
            if (_provenWorkspaceFields.TryGetValue(
                field,
                out bool result))
            {
                return result;
            }

            result = IsProvenWorkspaceOwnerFieldCore(field);
            _provenWorkspaceFields.Add(field, result);
            return result;
        }

        private bool IsProvenWorkspaceOwnerFieldCore(
            IFieldSymbol field)
        {
            // UGG override: UGG7001
            // Why: A field without a single source declaration has no initializer to read, so it is not proven to own a workspace. A type declared in several parts is not accepted, so one declaration shows the whole type that must dispose the field.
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

            // UGG override: UGG7001
            // Why: Only a Dispose with one source declaration has a body that can be inspected.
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
            // UGG override: UGG7001
            // Why: The proof needs one Dispose to inspect; without exactly one suitable method the field is not proven.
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
            // UGG override: UGG7001
            // Why: The field must be disposed by exactly one call in that body; none or several leave it unproven.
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

        private void ReportTransferCopy(
            TransferState transfer,
            SyntaxNode syntax,
            string destination)
        {
            bool active = transfer.Kind switch
            {
                OwnershipKind.Builder => CheckBuilderActive(
                    transfer,
                    syntax,
                    "copy"),
                OwnershipKind.Workspace or OwnershipKind.WorkspaceBorrow =>
                    CheckWorkspaceActive(
                        transfer,
                        syntax,
                        "copy"),
                _ => CheckTransferActive(
                    transfer,
                    syntax,
                    "copy")
            };
            if (!active)
            {
                return;
            }

            Report(
                transfer.Kind switch
                {
                    OwnershipKind.Builder =>
                        NativeAllocationDiagnosticDescriptors.BuilderAlias,
                    OwnershipKind.Workspace or OwnershipKind.WorkspaceBorrow =>
                        NativeAllocationDiagnosticDescriptors.WorkspaceAlias,
                    _ => NativeAllocationDiagnosticDescriptors.TransferAlias
                },
                syntax,
                transfer.DisplayName,
                destination);
        }

        private void ReportUnknownBuilderCopy(
            SyntaxNode syntax,
            string destination)
        {
            Report(
                NativeAllocationDiagnosticDescriptors.BuilderAlias,
                syntax,
                "the builder expression",
                destination);
        }

        private void ReportUnknownWorkspaceCopy(
            SyntaxNode syntax,
            string destination)
        {
            Report(
                NativeAllocationDiagnosticDescriptors.WorkspaceAlias,
                syntax,
                "the workspace expression",
                destination);
        }

        private void ReportOwnershipLifetime(
            TransferState ownership,
            SyntaxNode syntax)
        {
            Report(
                ownership.Kind switch
                {
                    OwnershipKind.Builder =>
                        NativeAllocationDiagnosticDescriptors.BuilderLifetime,
                    OwnershipKind.Workspace or OwnershipKind.WorkspaceBorrow =>
                        NativeAllocationDiagnosticDescriptors.WorkspaceLifetime,
                    _ => NativeAllocationDiagnosticDescriptors.TransferLifetime
                },
                syntax,
                ownership.DisplayName);
        }

        private void MarkTransferIdentity(
            string ownershipIdentity,
            TransferStatus status)
        {
            foreach (TransferState transfer in _transfers.Values)
            {
                if (string.Equals(transfer.OwnershipIdentity, ownershipIdentity, StringComparison.Ordinal))
                {
                    transfer.Status = status;
                    if (status == TransferStatus.Disposed)
                    {
                        transfer.MayBePresentWithoutAuthority = true;
                        transfer.DisposedOnSomePath = true;
                    }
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

        // UGG override: UGG4002
        // Why: The constant is held as an object, and this pattern checks that it is null.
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
                || _analysisRootTree != move.Syntax.SyntaxTree)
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
            // UGG override: UGG4003
            // Why: The only caller returns early when there is no analysis root operation, and the root is never reset to null.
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

            // UGG override: UGG7001
            // Why: A local without a single source declaration has no initializer that could prove the channel is bounded.
            if (!IsTransferChannel(local.Type)
                || !_hasAnalysisRoot
                || _analysisRootOperation is null
                || local.DeclaringSyntaxReferences.Length != 1
                || local.DeclaringSyntaxReferences[0].GetSyntax(
                    _context.CancellationToken) is not VariableDeclaratorSyntax
                    {
                        Initializer.Value: { } initializer
                    } declaration
                || !ReferenceEquals(
                    declaration.SyntaxTree,
                    _analysisRootTree)
                || !_analysisRootSpan.Contains(declaration.Span))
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
            // UGG override: UGG4003
            // Why: The only caller returns early when there is no analysis root operation, and the root is never reset to null.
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
            // UGG override: UGG7001
            // Why: Channel<T> has one type argument, which must be a native transfer type.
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

        private bool IsTransferFactoryInvocation(IOperation operation) =>
            operation is IInvocationOperation invocation
            && IsNativeTransfer(invocation.Type)
            && (string.Equals(invocation.TargetMethod.Name, "DetachField", StringComparison.Ordinal)
                && NativeSymbols.Is(invocation.TargetMethod.ContainingType, _symbols.LayoutOwner)
                || (string.Equals(invocation.TargetMethod.Name, "RentTransferable", StringComparison.Ordinal)
                    || string.Equals(invocation.TargetMethod.Name, "RentTransferableUninitialized", StringComparison.Ordinal))
                    && string.Equals(invocation.TargetMethod.ContainingType.ToDisplayString(),
                        "Supprocom.NativeAllocationManagement.NativeTransferPoolExtensions", StringComparison.Ordinal)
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
            // UGG override: UGG4003
            // Why: The out value is meaningful only when the method returns true; this placeholder satisfies the compiler until then.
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

        // UGG override: UGG7001
        // Why: The next checks read the first two parameters, the second builder and the pair action, so both must exist.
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
            // UGG override: UGG1003
            // Why: A lambda without parameters has no name to look for, so the search of its nested lambdas is skipped.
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

        private bool IsViewDerived(
            IOperation? operation,
            IReadOnlyCollection<IParameterSymbol> viewParameters)
        {
            if (operation is null
                || !IsViewLikeType(operation.Type))
            {
                return false;
            }

            return operation.DescendantsAndSelf()
                .OfType<IParameterReferenceOperation>()
                .Any(reference => viewParameters.Any(parameter =>
                    SymbolEqualityComparer.Default.Equals(
                        parameter,
                        reference.Parameter)));
        }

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
                IParameterReferenceOperation? captured = operation.Body
                    .DescendantsAndSelf()
                    .OfType<IParameterReferenceOperation>()
                    .FirstOrDefault(reference => _viewParameters.Any(parameter =>
                        SymbolEqualityComparer.Default.Equals(
                            parameter,
                            reference.Parameter)));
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

            private string ViewName(IOperation? operation)
            {
                IParameterReferenceOperation? reference = operation?
                    .DescendantsAndSelf()
                    .OfType<IParameterReferenceOperation>()
                    .FirstOrDefault(item => _viewParameters.Any(parameter =>
                        SymbolEqualityComparer.Default.Equals(
                            parameter,
                            item.Parameter)));
                return reference?.Parameter.Name ?? "view";
            }
        }

        private void RegisterOwner(IObjectCreationOperation operation)
        {
            Target target = FindTarget(operation);
            bool isRegion = IsNativeRegion(operation.Type);
            bool isUsing = isRegion
                ? IsDirectRegionUsingSyntax(operation.Syntax, target.Symbol)
                : IsUsingSyntax(operation.Syntax, target.Symbol);
            bool requiresDeterministicReturn = IsNativeArena(operation.Type) || RequiresDeterministicReturn(operation);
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

            // UGG override: UGG4003
            // Why: The only caller registers an owner after finding that the creation's type is an owner type, so a type exists.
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
            // UGG override: UGG3105
            // Why: An active declaration needs neither flag; only an unleased or unprovable activation is marked.
            switch (GetDeclarationActivation(operation))
            {
                case DeclarationActivation.Unleased:
                    owner.Unleased = true;
                    break;
                case DeclarationActivation.Unknown:
                    owner.Ambiguous = true;
                    break;
            }
            _owners[target.Symbol] = owner;

            if (isRegion && !isUsing)
            {
                Report(NativeAllocationDiagnosticDescriptors.RegionMustBeUsing, operation.Syntax, target.Symbol.Name);
            }

            if (isRegion && target.Symbol is IFieldSymbol)
            {
                Report(NativeAllocationDiagnosticDescriptors.RegionMustBeUsing, operation.Syntax, target.Symbol.Name);
            }

            if (requiresDeterministicReturn
                && target.Symbol is IFieldSymbol field
                && !HasFieldLifetimePath(field))
            {
                Report(NativeAllocationDiagnosticDescriptors.FieldDisposal, operation.Syntax, field.Name);
            }

            if (isRegion && isUsing && GetUsingScope(operation.Syntax, target.Symbol) is TextSpan scope)
            {
                _regions.Add(new RegionScope(target.Symbol.Name, scope, operation.Syntax.Span.Start));
            }
        }

        // UGG override: UGG7001
        // Why: Only a Move whose single argument is passed by ref counts as a pooled move.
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
                    target.Symbol?.Name ?? "an escaping destination");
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
            OwnerState? owner = GetOwner(instance);
            if (owner is null || !CheckOwnerActive(owner, operation.Syntax, operation.TargetMethod.Name))
            {
                return;
            }

            Target target = FindTarget(operation);
            bool scopedAcquisition = AcquisitionName(operation.TargetMethod.Name) is "LeaseScoped" or "ScratchScoped";
            if (target.Symbol is null
                && !scopedAcquisition
                && (owner.IsArena || owner.IsRegion)
                && IsImmediateBoundedLeaseUse(operation))
            {
                // An arena or region generation ends the lease; using the
                // temporary at once (for example AsSpan) retains nothing.
                return;
            }

            if (target.Symbol is null
                && !scopedAcquisition
                && owner.IsRegion
                && IsDiscarded(operation))
            {
                // A discarded region lease is released with the region; nothing escapes.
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
                    || target.Symbol is not ILocalSymbol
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
                && AcquisitionName(operation.TargetMethod.Name) is "Rent" or "Lease" or "Scratch")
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
                // UGG override: UGG4003
                // Why: A source handle was found just above, which happens only when the source argument exists.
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

                // UGG override: UGG7001
                // Why: This method registers only scoped group initialization, so every handle it creates is scoped.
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
            // UGG override: UGG7001
            // Why: The prepared TryRent methods take four arguments; a call with any other number is not one of them.
            bool pool = (NativeSymbols.Is(invocation.TargetMethod.ContainingType, _symbols.Pool)
                || NativeSymbols.Is(invocation.TargetMethod.ContainingType, _symbols.PreparedPool))
                && string.Equals(invocation.TargetMethod.Name, "TryRent", StringComparison.Ordinal)
                && invocation.Arguments.Length == 4;
            // UGG override: UGG7001
            // Why: TryScratch and TryScratchScoped take three arguments; a call with any other number is not one of them.
            bool arena = NativeSymbols.Is(invocation.TargetMethod.ContainingType, _symbols.Arena)
                && invocation.TargetMethod.Name is "TryScratch" or "TryScratchScoped"
                && invocation.Arguments.Length == 3;
            // UGG override: UGG7001
            // Why: The prepared form returns its lease through the third parameter.
            return IsPreparedTryGroupAcquisition(invocation) || (pool || arena)
                && invocation.Arguments.Any(argument => argument.Parameter is { Ordinal: 2, RefKind: RefKind.Out }
                    && (pool ? IsNativePooled(argument.Parameter.Type)
                        : NativeSymbols.Is(argument.Parameter.Type, _symbols.ArenaLease)));
        }

        // UGG override: UGG7001
        // Why: The two TryInitializeScoped overloads have 11 and 19 parameters, for four and for eight outputs.
        private bool IsPreparedTryGroupAcquisition(IInvocationOperation invocation) =>
            string.Equals(invocation.TargetMethod.Name, "TryInitializeScoped", StringComparison.Ordinal)
            && invocation.TargetMethod.ReturnType.SpecialType == SpecialType.System_Boolean
            && NativeSymbols.Is(invocation.TargetMethod.ContainingType, _symbols.LeaseOperations)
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
            // UGG override: UGG7001
            // Why: The group form takes the owner as its second parameter.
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
                        "the prepared allocation", symbol?.Name ?? "an escaping destination");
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
            if (AcquisitionName(name) is "Rent" or "TryRent" or "TryScratch" or "TryScratchScoped" or "Lease" or "Scratch" or "LeaseScoped" or "ScratchScoped"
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
                // The whole generation ended, so no scoped value is left that may or may not be out.
                owner.ScopedPendingAmbiguous = false;
                foreach (HandleState handle in _handles.Values)
                {
                    if (ReferenceEquals(handle.Owner, owner) && !handle.Returned)
                    {
                        handle.Returned = true;
                        handle.Ambiguous = false;
                        handle.GenerationRelation = GenerationRelationKind.Current;
                    }
                }

                _ = isNative;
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
                    ReportWithProvenance(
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
                    ReportWithProvenance(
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
                    || owner.GenerationRelation ==
                        GenerationRelationKind.Unknown
                    || owner.Disposed
                    || owner.Retired)
                {
                    Report(NativeAllocationDiagnosticDescriptors.InvalidLifecycle, syntax, owner.DisplayName, name);
                    return;
                }

                if (owner.IsRegion && !owner.Unleased)
                {
                    Report(NativeAllocationDiagnosticDescriptors.InvalidLifecycle, syntax, owner.DisplayName, name);
                    return;
                }

                if (!owner.Unleased && !owner.Returned)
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
                    && IsCurrentGeneration(handle, owner))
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
                .Where(fact => IsCurrentGeneration(fact, owner))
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

        private static bool IsCurrentGeneration(HandleState handle, OwnerState owner)
        {
            return handle.Generation == owner.Generation
                || handle.GenerationRelation == GenerationRelationKind.Current
                    && owner.GenerationRelation == GenerationRelationKind.Current;
        }

        private static bool IsCurrentGeneration(GenerationLivenessFact fact, OwnerState owner)
        {
            return fact.Generation == owner.Generation
                || fact.GenerationRelation == GenerationRelationKind.Current
                    && owner.GenerationRelation == GenerationRelationKind.Current;
        }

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
                ReportWithProvenance(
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
            // UGG override: UGG3103
            // Why: Any other liveness kind gets this general advice.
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
                    // "owner.Dispose()" and "owner?.Dispose()".
                    (ExpressionSyntax? target, SimpleNameSyntax? name) = invocation.Expression switch
                    {
                        MemberAccessExpressionSyntax member => (member.Expression, member.Name),
                        MemberBindingExpressionSyntax binding when invocation.Parent is ConditionalAccessExpressionSyntax conditional =>
                            (conditional.Expression, binding.Name),
                        _ => ((ExpressionSyntax?)null, (SimpleNameSyntax?)null)
                    };
                    if (target is null || name is null)
                    {
                        continue;
                    }

                    string lifecycleName = name.Identifier.ValueText;
                    if (lifecycleName is not ("ReturnMemoryToNativeMemory" or "ReturnMemoryToGarbageCollector"
                        or "ReleaseLeasesToNativeMemory" or "ReleaseLeasesToGarbageCollector" or "Dispose"
                        or "Reset" or "RecycleScoped" or "MaintainRetention" or "Retire"))
                    {
                        continue;
                    }

                    ISymbol? receiver = ResolveAlias(model.GetSymbolInfo(target, _context.CancellationToken).Symbol);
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
                || handle.Generation != handle.Owner.Generation
                    && !(handle.GenerationRelation == GenerationRelationKind.Current
                        && handle.Owner.GenerationRelation == GenerationRelationKind.Current))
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

        private void ReportHandleTransfer(HandleState handle, Target target)
        {
            if (handle.Owner.IsRegion)
            {
                Report(
                    NativeAllocationDiagnosticDescriptors.LocalEscape,
                    target.Syntax,
                    handle.DisplayName,
                    target.Symbol?.Name ?? "an escaping destination");
                return;
            }

            string destination = target.Symbol?.Name ?? "an escaping destination";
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
                handle.Owner.IsRegion
                    ? NativeAllocationDiagnosticDescriptors.LocalEscape
                    : NativeAllocationDiagnosticDescriptors.PooledEscape,
                target.Syntax,
                handle.DisplayName,
                destination);
        }

        private static void RecordGenerationLiveness(
            HandleState handle,
            GenerationLivenessKind kind,
            string path)
        {
            // UGG override: UGG3105
            // Why: Liveness is recorded only for unreturned handles of named owners other than regions.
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
                target.Symbol?.Name ?? "an escaping destination");
        }

        private void ReportActiveOwnershipAcrossBoundary(SyntaxNode syntax)
        {
            foreach (HandleState handle in _handles.Values)
            {
                if (!handle.Returned || handle.Ambiguous || handle.GenerationRelation == GenerationRelationKind.Unknown)
                {
                    if (!handle.Owner.IsRegion)
                    {
                        RecordGenerationLiveness(
                            handle,
                            GenerationLivenessKind.UnknownRetention,
                            handle.DisplayName + " -> an asynchronous boundary");
                    }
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
                if ((!handle.Returned || handle.Ambiguous || handle.GenerationRelation == GenerationRelationKind.Unknown)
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
                    && (!owner.Returned || owner.Ambiguous || owner.GenerationRelation == GenerationRelationKind.Unknown)
                    && (!owner.Disposed || owner.Ambiguous || owner.GenerationRelation == GenerationRelationKind.Unknown))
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

            ISymbol? symbol = ResolveAlias(GetSymbol(operation) ?? GetSemanticSymbol(operation));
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

            // UGG override: UGG4003
            // Why: The method returned above unless this is an owner type, and a missing type is not one.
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
                ILocalSymbol => !IsSymbolDeclaredInsideAnalysisRoot(symbol),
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
            if (!_hasAnalysisRoot || _analysisRootTree is null)
            {
                return false;
            }

            foreach (SyntaxReference reference in symbol.DeclaringSyntaxReferences)
            {
                SyntaxNode declaration = reference.GetSyntax(_context.CancellationToken);
                if (ReferenceEquals(declaration.SyntaxTree, _analysisRootTree)
                    && _analysisRootSpan.Contains(declaration.SpanStart))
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

            ISymbol? symbol = ResolveAlias(GetSymbol(operation));
            if (symbol is null && operation is IFlowCaptureReferenceOperation capture)
            {
                _usingCaptures.TryGetValue(capture.Id, out symbol);
            }

            if (symbol is not null && _handles.TryGetValue(symbol, out HandleState? existing))
            {
                return existing;
            }

            // UGG override: UGG4003
            // Why: The method returned above unless the operation has a handle type, and a missing type is not one.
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

            return handle;
        }

        private bool HasFieldLifetimePath(IFieldSymbol field) =>
            HasFieldDisposalPath(field)
            || HasFieldRetirementPath(field);

        private bool HasFieldRetirementPath(IFieldSymbol field)
        {
            if (_provenPoolRetirementFields.TryGetValue(
                    field,
                    out bool cached))
            {
                return cached;
            }

            if (!IsNativePool(field.Type)
                || field.IsStatic
                || !field.IsReadOnly
                || field.DeclaredAccessibility != Accessibility.Private
                || !field.ContainingType.IsSealed
                || !IsDirectFieldInitialization(field))
            {
                _provenPoolRetirementFields[field] = false;
                return false;
            }

            IMethodSymbol? retire = GetFieldRetirementMethod(
                field,
                "Retire");
            IMethodSymbol? release = GetFieldRetirementMethod(
                field,
                "ReleaseRetiredStorage");
            bool result = retire is not null && release is not null;
            _provenPoolRetirementFields[field] = result;
            return result;
        }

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

            INamedTypeSymbol? disposable =
                _context.Compilation.GetTypeByMetadataName(
                    "System.IDisposable");
            IMethodSymbol? contract = disposable?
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

        // UGG override: UGG7001
        // Why: Only a method with one source declaration has a body that can be checked as a retirement boundary.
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
            // UGG override: UGG7001
            // Why: Only a method that is one statement or one expression counts as calling the field directly; longer bodies are rejected.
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
            // UGG override: UGG7001
            // Why: The method must make this call on the field exactly once; none or several do not count.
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
            // UGG override: UGG4003
            // Why: Only a compilation without a core library lacks System.IDisposable, and such a compilation cannot build.
            INamedTypeSymbol disposable = _context.Compilation.GetTypeByMetadataName("System.IDisposable")!;
            if (!field.ContainingType.AllInterfaces.Contains(disposable, SymbolEqualityComparer.Default))
            {
                return false;
            }

            IMethodSymbol? interfaceDispose = disposable.GetMembers("Dispose").OfType<IMethodSymbol>().FirstOrDefault();
            if (interfaceDispose is null)
            {
                return false;
            }

            IMethodSymbol? implementation = field.ContainingType.FindImplementationForInterfaceMember(interfaceDispose) as IMethodSymbol;
            HashSet<ISymbol> visiting = new(SymbolEqualityComparer.Default);
            return implementation is not null && MethodDisposesField(implementation, field, visiting);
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
                BasicBlock entry = graph.Blocks.First(block => block.Kind == BasicBlockKind.Entry);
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
                        // UGG override: UGG4003
                        // Why: The filter just before keeps only branches that have a source block.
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
                && property.Property.ContainingType.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T
                && string.Equals(property.Property.Name, "HasValue", StringComparison.Ordinal))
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
                .OrderBy(block => block.Ordinal)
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
            Queue<BasicBlock> work = new(entries);
            while (work.Count != 0)
            {
                BasicBlock block = work.Dequeue();
                // UGG override: UGG4003
                // Why: The filter just before keeps only branches that have a source block.
                bool state = entries.Contains(block)
                    ? false
                    : block.Predecessors
                        .Where(branch => branch.Source is not null
                            && members.Contains(branch.Source)
                            && outgoing.ContainsKey(branch.Source)
                            && FieldSuccessors(graph, branch.Source!, method, knownBoolean).Contains(block))
                        .Select(branch => outgoing[branch.Source!]
                            || BranchProvesFieldNull(
                                branch.Source!,
                                block,
                                field))
                        .DefaultIfEmpty(false)
                        .All(value => value);
                bool changed = !incoming.TryGetValue(block, out bool previousIncoming) || previousIncoming != state;
                incoming[block] = state;
                bool next = state || BlockDisposesField(block, field, visiting);
                bool outputChanged = !outgoing.TryGetValue(block, out bool previousOutgoing) || previousOutgoing != next;
                outgoing[block] = next;
                if (changed || outputChanged)
                {
                    foreach (BasicBlock successor in FieldSuccessors(graph, block, method, knownBoolean).Where(members.Contains))
                    {
                        work.Enqueue(successor);
                    }
                }
            }

            BasicBlock[] exits = blocks
                .Where(block => outgoing.ContainsKey(block)
                    && FieldSuccessors(graph, block, method, knownBoolean).All(successor => !members.Contains(successor)))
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
                && ToLifecycleEffect(invocation.TargetMethod.Name) is not LifecycleEffect.None)
            {
                return true;
            }

            if (receiver is IInstanceReferenceOperation
                && invocation.TargetMethod.DeclaringSyntaxReferences.Length != 0)
            {
                IMethodSymbol target = ResolveMostDerivedMethod(invocation.TargetMethod, field);
                // UGG override: UGG4002, UGG7001
                // Why: Roslyn hands out a constant as an object, and this test checks its type. A known bool is passed on only when the call has a single constant argument, as in Dispose(true).
                bool? knownBoolean = invocation.Arguments.Length == 1
                    && invocation.Arguments[0].Value.ConstantValue.HasValue
                    && invocation.Arguments[0].Value.ConstantValue.Value is bool value
                    ? value
                    : null;
                return MethodDisposesField(target, field, visiting, knownBoolean);
            }

            return false;
        }

        private static IMethodSymbol ResolveMostDerivedMethod(IMethodSymbol method, IFieldSymbol field)
        {
            INamedTypeSymbol containingType = field.ContainingType;
            if (!method.IsVirtual && !method.IsOverride)
            {
                return method;
            }

            foreach (IMethodSymbol candidate in containingType.GetMembers(method.Name).OfType<IMethodSymbol>())
            {
                if (candidate.Parameters.Length == method.Parameters.Length
                    && candidate.Parameters.Select(parameter => parameter.Type)
                        .SequenceEqual(method.Parameters.Select(parameter => parameter.Type), SymbolEqualityComparer.Default))
                {
                    return candidate;
                }
            }

            return method;
        }

        private LifecycleEffect GetLifecycleEffect(IMethodSymbol method, IParameterSymbol? parameter)
        {
            if (parameter is null)
            {
                return LifecycleEffect.None;
            }

            // UGG override: UGG7001
            // Why: Only a void method with one source declaration is summarized; otherwise no lifecycle effect is claimed.
            if (!method.ReturnsVoid || method.DeclaringSyntaxReferences.Length != 1)
            {
                return LifecycleEffect.None;
            }

            string cacheKey = method.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) + "|" + parameter.Name;
            if (_lifecycleSummaries.TryGetValue(cacheKey, out LifecycleEffect cached))
            {
                return cached;
            }

            if (!_lifecycleSummaryVisiting.Add(cacheKey))
            {
                return LifecycleEffect.None;
            }

            try
            {
                LifecycleEffect result = AnalyzeLifecycleSummary(method, parameter);
                _lifecycleSummaries[cacheKey] = result;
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
            // UGG override: UGG7001
            // Why: A parameter is proven not retained only when the method has one source body that can be checked.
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
            if (_nonRetainingOwnerParameters.TryGetValue(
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
                    _nonRetainingOwnerParameters[cacheKey] = false;
                    return false;
                }

                SemanticModel model = _context.Compilation.GetSemanticModel(
                    syntax.SyntaxTree);
                IOperation? operation = model.GetOperation(
                    syntax,
                    _context.CancellationToken);
                if (operation is null)
                {
                    _nonRetainingOwnerParameters[cacheKey] = false;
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
                _nonRetainingOwnerParameters[cacheKey] = result;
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

            IOperation current = reference;
            while (current.Parent is IConversionOperation
                or IParenthesizedOperation)
            {
                current = current.Parent;
            }

            if (current.Parent is IInvocationOperation invocation
                && ReferenceEquals(Unwrap(invocation.Instance), reference))
            {
                return IsApprovedBorrowedOwnerInvocation(invocation);
            }

            if (current.Parent is not IArgumentOperation argument
                || argument.Parent is not IInvocationOperation call)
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
                || IsBuilderFactoryOperation(invocation))
            {
                return true;
            }

            string name = invocation.TargetMethod.Name;
            if (IsNativePool(invocation.TargetMethod.ContainingType))
            {
                return IsPoolProcess(invocation) || AcquisitionName(name) is "Rent" or "TryRent" or "GetStatistics"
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
            if (argument.Parameter?.RefKind != RefKind.None)
            {
                return false;
            }

            return (IsNativePool(argument.Parameter.Type)
                    || IsNativeArena(argument.Parameter.Type))
                && (IsTransferFactoryInvocation(invocation)
                    || IsBuilderFactoryOperation(invocation));
        }

        private LifecycleEffect AnalyzeLifecycleSummary(IMethodSymbol method, IParameterSymbol parameter)
        {
            // UGG override: UGG7001
            // Why: Without exactly one source declaration there is no body to summarize, so no effect is claimed.
            if (method.DeclaringSyntaxReferences.Length != 1)
            {
                return LifecycleEffect.None;
            }

            SyntaxNode syntax = method.DeclaringSyntaxReferences[0].GetSyntax(_context.CancellationToken);
            if (syntax.DescendantNodes().OfType<CatchClauseSyntax>().Any())
            {
                return LifecycleEffect.None;
            }

            SemanticModel model = _context.Compilation.GetSemanticModel(syntax.SyntaxTree);
            if (model.GetOperation(syntax, _context.CancellationToken) is not IMethodBodyOperation body)
            {
                return LifecycleEffect.None;
            }

            ControlFlowGraph graph;
            try
            {
                graph = ControlFlowGraph.Create(body, _context.CancellationToken);
            }
            catch (ArgumentException)
            {
                return LifecycleEffect.None;
            }

            BasicBlock entry = graph.Blocks.First(block => block.Kind == BasicBlockKind.Entry);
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
                    // UGG override: UGG4003
                    // Why: The filter just before keeps only branches that have a source block.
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
                LifecycleSummaryWalker walker = new(parameter, ResolveNestedLifecycleEffect);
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

#pragma warning disable HLQ012 // CollectionsMarshal is unavailable on the analyzer's netstandard2.0 target.
                foreach (LifecycleEffect effect in walker.Effects)
                {
                    if (outgoing.Unknown || outgoing.Effect is not LifecycleEffect.None)
                    {
                        outgoing.Unknown = true;
                    }
                    else
                    {
                        outgoing.Effect = effect;
                    }
                }
#pragma warning restore HLQ012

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
            // UGG override: UGG3103
            // Why: No effect is claimed unless an exit is reached and every reached exit has a known effect.
            if (exits.Length == 0 || exits.Any(state => state.Unknown || state.Effect is LifecycleEffect.None))
            {
                return LifecycleEffect.None;
            }

            LifecycleEffect effectAtFirstExit = exits[0].Effect;
            return exits.All(state => state.Effect == effectAtFirstExit)
                ? effectAtFirstExit
                : LifecycleEffect.None;

            LifecycleEffect ResolveNestedLifecycleEffect(IMethodSymbol nestedMethod, IParameterSymbol? nestedParameter)
            {
                return GetLifecycleEffect(nestedMethod, nestedParameter);
            }
        }

        private static LifecycleEffect ToLifecycleEffect(string methodName)
        {
            return methodName switch
            {
                "ReturnMemoryToNativeMemory" => LifecycleEffect.ReturnMemoryToNativeMemory,
                "ReturnMemoryToGarbageCollector" => LifecycleEffect.ReturnMemoryToGarbageCollector,
                "ReleaseLeasesToNativeMemory" =>
                    LifecycleEffect.ReleaseLeasesToNativeMemory,
                "Reset" => LifecycleEffect.Reset,
                "ReleaseLeasesToGarbageCollector" => LifecycleEffect.ReleaseLeasesToGarbageCollector,
                "LeaseFromMemory" => LifecycleEffect.LeaseFromMemory,
                "RecycleScoped" => LifecycleEffect.RecycleScoped,
                "Dispose" => LifecycleEffect.Dispose,
                _ => LifecycleEffect.None
            };
        }

        private static string ToMethodName(LifecycleEffect effect)
        {
            return effect switch
            {
                LifecycleEffect.ReturnMemoryToNativeMemory => "ReturnMemoryToNativeMemory",
                LifecycleEffect.ReturnMemoryToGarbageCollector => "ReturnMemoryToGarbageCollector",
                LifecycleEffect.ReleaseLeasesToNativeMemory =>
                    "ReleaseLeasesToNativeMemory",
                LifecycleEffect.Reset => "Reset",
                LifecycleEffect.ReleaseLeasesToGarbageCollector => "ReleaseLeasesToGarbageCollector",
                LifecycleEffect.LeaseFromMemory => "LeaseFromMemory",
                LifecycleEffect.RecycleScoped => "RecycleScoped",
                LifecycleEffect.Dispose => "Dispose",
                _ => string.Empty
            };
        }

        private enum LifecycleEffect
        {
            None,
            ReturnMemoryToNativeMemory,
            ReturnMemoryToGarbageCollector,
            ReleaseLeasesToNativeMemory,
            Reset,
            ReleaseLeasesToGarbageCollector,
            LeaseFromMemory,
            RecycleScoped,
            Dispose
        }

        private sealed class LifecycleSummaryState
        {
            internal LifecycleEffect Effect { get; set; }
            internal bool Unknown { get; set; }

            internal LifecycleSummaryState Clone()
            {
                return new LifecycleSummaryState
                {
                    Effect = Effect,
                    Unknown = Unknown
                };
            }

            internal bool EquivalentTo(LifecycleSummaryState other)
            {
                return Effect == other.Effect && Unknown == other.Unknown;
            }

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

                    if (merged.Effect is LifecycleEffect.None)
                    {
                        merged.Effect = path.Effect;
                    }
                    else if (path.Effect is LifecycleEffect.None || path.Effect != merged.Effect)
                    {
                        merged.Unknown = true;
                    }
                }

                if (paths.Any(path => path.Effect is LifecycleEffect.None)
                    && paths.Any(path => path.Effect is not LifecycleEffect.None))
                {
                    merged.Unknown = true;
                }

                return merged;
            }
        }

        private sealed class LifecycleSummaryWalker : OperationWalker
        {
            private readonly IParameterSymbol _parameter;
            private readonly Func<IMethodSymbol, IParameterSymbol?, LifecycleEffect> _resolveNestedLifecycleEffect;

            internal LifecycleSummaryWalker(
                IParameterSymbol parameter,
                Func<IMethodSymbol, IParameterSymbol?, LifecycleEffect> resolveNestedLifecycleEffect)
            {
                _parameter = parameter;
                _resolveNestedLifecycleEffect = resolveNestedLifecycleEffect;
            }

            internal bool Unknown { get; private set; }
            internal List<LifecycleEffect> Effects { get; } = [];

            public override void VisitInvocation(IInvocationOperation operation)
            {
                LifecycleEffect effect = ToLifecycleEffect(operation.TargetMethod.Name);
                IOperation? receiver = Unwrap(operation.Instance);
                bool exactReceiver = receiver is IParameterReferenceOperation parameterReference
                    && SymbolEqualityComparer.Default.Equals(parameterReference.Parameter, _parameter);
                if (effect is not LifecycleEffect.None && exactReceiver)
                {
                    Effects.Add(effect);
                }
                else
                {
                    // UGG override: UGG7001
                    // Why: A nested call is followed only when it takes the parameter in exactly one argument.
                    if (effect is LifecycleEffect.None
                        && operation.TargetMethod.ReturnsVoid
                        && operation.Arguments.Count(argument => IsParameterReference(argument.Value, _parameter)) == 1)
                    {
                        IArgumentOperation argument = operation.Arguments.First(argument => IsParameterReference(argument.Value, _parameter));
                        LifecycleEffect nestedEffect = _resolveNestedLifecycleEffect(operation.TargetMethod, argument.Parameter);
                        if (nestedEffect is not LifecycleEffect.None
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
                // UGG override: UGG7001
                // Why: A void call that takes the parameter once and has a known effect on it does not make the summary unknown.
                if (operation.Parent is IInvocationOperation invocation
                    && invocation.TargetMethod.ReturnsVoid
                    && IsParameterReference(operation.Value, _parameter)
                    && invocation.Arguments.Count(argument => IsParameterReference(argument.Value, _parameter)) == 1
                    && _resolveNestedLifecycleEffect(invocation.TargetMethod, operation.Parameter) is not LifecycleEffect.None)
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

            public override void VisitAnonymousFunction(IAnonymousFunctionOperation operation)
            {
                Unknown = true;
            }

            public override void VisitLocalFunction(ILocalFunctionOperation operation)
            {
                Unknown = true;
            }
        }

        private static bool IsParameterReference(IOperation? operation, IParameterSymbol parameter)
        {
            IOperation? unwrapped = Unwrap(operation);
            return unwrapped is IParameterReferenceOperation reference
                && SymbolEqualityComparer.Default.Equals(reference.Parameter, parameter);
        }

        private static bool ContainsParameterReference(IOperation? operation, IParameterSymbol parameter)
        {
            if (operation is null)
            {
                return false;
            }

            ParameterReferenceWalker walker = new(parameter);
            walker.Visit(operation);
            return walker.Found;
        }

        private sealed class ParameterReferenceWalker : OperationWalker
        {
            private readonly IParameterSymbol _parameter;

            internal ParameterReferenceWalker(IParameterSymbol parameter)
            {
                _parameter = parameter;
            }

            internal bool Found { get; private set; }

            public override void VisitParameterReference(IParameterReferenceOperation operation)
            {
                if (SymbolEqualityComparer.Default.Equals(operation.Parameter, _parameter))
                {
                    Found = true;
                }

                base.VisitParameterReference(operation);
            }
        }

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
            // UGG override: UGG7001
            // Why: A pool built by the two-parameter constructor that takes a preparation always requires deterministic return.
            if ((NativeSymbols.Is(operation.Type, _symbols.Pool)
                    || NativeSymbols.Is(operation.Type, _symbols.PreparedPool))
                && operation.Constructor?.Parameters.Length == 2
                && NativeSymbols.Is(operation.Constructor.Parameters[0].Type, _symbols.PoolPreparation))
            {
                return true;
            }
            bool sawPolicy = false;
            foreach (IArgumentOperation argument in operation.Arguments)
            {
                if (string.Equals(argument.Parameter?.Name, "returnMemoryOnDispose", StringComparison.Ordinal) && argument.Value.ConstantValue.HasValue)
                {
                    // UGG override: UGG4002, UGG7001
                    // Why: Roslyn hands out a constant as an object, and this test checks its type. 1 is the value of NativeMemoryReturn.Free, the policy that requires deterministic return.
                    return argument.Value.ConstantValue.Value is 1;
                }

                if (string.Equals(argument.Parameter?.Name, "returnMemoryOnDispose", StringComparison.Ordinal))
                {
                    sawPolicy = true;
                }
            }

            return sawPolicy;
        }

        private enum DeclarationActivation
        {
            Active,
            Unleased,
            Unknown
        }

        private static DeclarationActivation GetDeclarationActivation(IObjectCreationOperation operation)
        {
            foreach (IArgumentOperation argument in operation.Arguments)
            {
                if (!string.Equals(argument.Parameter?.Name, "doNotLeaseOnDeclaration", StringComparison.Ordinal))
                {
                    continue;
                }

                if (!argument.Value.ConstantValue.HasValue)
                {
                    return DeclarationActivation.Unknown;
                }

                // UGG override: UGG4002
                // Why: Roslyn hands out a constant as an object, and this test checks its type.
                return argument.Value.ConstantValue.Value is bool value
                    ? value ? DeclarationActivation.Unleased : DeclarationActivation.Active
                    : DeclarationActivation.Unknown;
            }

            return DeclarationActivation.Active;
        }

        private bool IsHandleCreatingInvocation(IOperation operation)
        {
            return operation is IInvocationOperation invocation
                && AcquisitionName(invocation.TargetMethod.Name) is var name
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

        // An uninitialized acquisition follows its filled counterpart's ownership rules.
        private static string AcquisitionName(string name) => name switch
        {
            "RentUninitialized" => "Rent",
            "LeaseUninitialized" => "Lease",
            "ScratchUninitialized" => "Scratch",
            "ScratchScopedUninitialized" => "ScratchScoped",
            _ => name
        };

        private bool IsNonRetainingCompositeLeaseOperation(IInvocationOperation operation) =>
            (operation.TargetMethod.Name is "Access" or "InitializeScoped" or "TryInitializeScoped")
            && NativeSymbols.Is(operation.TargetMethod.ContainingType, _symbols.LeaseOperations);

        private bool IsScopedGroupInitialization(IInvocationOperation operation) =>
            string.Equals(operation.TargetMethod.Name, "InitializeScoped", StringComparison.Ordinal)
            && NativeSymbols.Is(operation.TargetMethod.ContainingType, _symbols.LeaseOperations);

        private static bool IsDiscarded(IOperation operation)
        {
            IOperation current = operation;
            while (current.Parent is IConversionOperation or IParenthesizedOperation)
            {
                current = current.Parent;
            }

            return current.Parent is IExpressionStatementOperation
                || current.Parent is ISimpleAssignmentOperation { Target: IDiscardOperation } assignment
                    && assignment.Value == current
                    && assignment.Parent is IExpressionStatementOperation;
        }

        private static string DescribeValue(IOperation operation)
        {
            string text = operation.Syntax.ToString();
            text = string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            // UGG override: UGG7001
            // Why: Long enough to recognise an expression and short enough for a one-line message. 57 characters and the three dots together make the 60-character limit of the message.
            return text.Length > 60 ? text.Substring(0, 57) + "..." : text;
        }

        private static string DescribeDestination(IOperation operation)
        {
            IOperation current = operation;
            while (current.Parent is IConversionOperation or IParenthesizedOperation)
            {
                current = current.Parent;
            }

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
            IOperation current = operation;
            while (current.Parent is IConversionOperation conversion
                    && conversion.Operand == current
                || current.Parent is IParenthesizedOperation parenthesized
                    && parenthesized.Operand == current)
            {
                current = current.Parent;
            }

            if (current.Parent is IVariableInitializerOperation initializer
                && initializer.Value == current
                && initializer.Parent is IVariableDeclaratorOperation declarator)
            {
                return new Target(declarator.Symbol, declarator.Syntax);
            }

            // UGG override: UGG7001
            // Why: A C# field initializer sets one field; only then is there a single target to name.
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

        private static bool IsNullableValueExtraction(IPropertyReferenceOperation operation) =>
            operation.Property.ContainingType.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T
            && string.Equals(operation.Property.Name, "Value", StringComparison.Ordinal);

        private static bool IsNullableValueExtraction(IInvocationOperation operation) =>
            operation.TargetMethod.ContainingType.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T
            && string.Equals(operation.TargetMethod.Name, "GetValueOrDefault", StringComparison.Ordinal)
            && operation.Arguments.Length == 0;

        private static ITypeSymbol? GetSymbolType(ISymbol symbol)
        {
            return symbol switch
            {
                ILocalSymbol local => local.Type,
                IFieldSymbol field => field.Type,
                IParameterSymbol parameter => parameter.Type,
                IPropertySymbol property => property.Type,
                _ => null
            };
        }

        private bool IsOwnerType(ITypeSymbol? type)
        {
            return IsNativePool(type) || IsNativeRegion(type) || IsNativeArena(type);
        }

        private bool IsHandleType(ITypeSymbol? type)
        {
            return IsNativePooled(type) || IsNativeLocal(type) || IsNativeArenaLease(type);
        }

        private bool IsNativeTransfer(ITypeSymbol? type)
        {
            return NativeSymbols.Is(type, _symbols.Transfer)
                || NativeSymbols.Is(type, _symbols.Reservation)
                || NativeSymbols.Is(type, _symbols.LayoutOwner)
                || NativeSymbols.Is(type, _symbols.LayoutReservation)
                || NativeSymbols.Is(type, _symbols.Shared)
                || NativeSymbols.Is(type, _symbols.Weak);
        }

        private bool IsNativeBuilder(ITypeSymbol? type)
        {
            return NativeSymbols.Is(type, _symbols.Builder);
        }

        private bool IsNativeWorkspace(ITypeSymbol? type)
        {
            return NativeSymbols.Is(type, _symbols.Workspace);
        }

        private bool IsNativeLeaseView(ITypeSymbol? type)
        {
            return NativeSymbols.Is(type, _symbols.LeaseView)
                || NativeSymbols.Is(type, _symbols.LayoutView)
                || NativeSymbols.Is(type, _symbols.LayoutWriter)
                || NativeSymbols.Is(type, _symbols.ReadOnlyLeaseView);
        }

        private bool IsNativePool(ITypeSymbol? type)
        {
            return NativeSymbols.Is(type, _symbols.Pool)
                || NativeSymbols.Is(type, _symbols.PreparedPool)
                || NativeSymbols.Is(type, _symbols.ConcurrentPool);
        }

        private bool IsNativeRegion(ITypeSymbol? type)
        {
            return NativeSymbols.Is(type, _symbols.Region);
        }

        private bool IsNativeArena(ITypeSymbol? type)
        {
            return NativeSymbols.Is(type, _symbols.Arena)
                || NativeSymbols.Is(type, _symbols.ConcurrentArena);
        }

        private bool IsNativePooled(ITypeSymbol? type)
        {
            return NativeSymbols.Is(type, _symbols.Pooled)
                || NativeSymbols.Is(type, _symbols.PreparedPooled)
                || NativeSymbols.Is(type, _symbols.ConcurrentPooled);
        }

        private bool IsNativeLocal(ITypeSymbol? type)
        {
            return NativeSymbols.Is(type, _symbols.Local);
        }

        private bool IsNativeArenaLease(ITypeSymbol? type)
        {
            return NativeSymbols.Is(type, _symbols.ArenaLease)
                || NativeSymbols.Is(
                    type,
                    _symbols.ConcurrentArenaLease);
        }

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

        private static bool IsDirectUsingInitializer(UsingStatementSyntax statement, SyntaxNode syntax, ISymbol? symbol)
        {
            if (statement.Expression is not null)
            {
                return symbol is null && statement.Expression.Span.Contains(syntax.Span);
            }

            if (statement.Declaration is null)
            {
                return false;
            }

            return statement.Declaration.Variables.Any(variable =>
                variable.Initializer?.Value is SyntaxNode initializer
                && initializer.Span.Contains(syntax.Span)
                && (symbol is null || string.Equals(variable.Identifier.ValueText, symbol.Name, StringComparison.Ordinal)));
        }

        private static bool IsDirectUsingDeclarationInitializer(
            LocalDeclarationStatementSyntax statement,
            SyntaxNode syntax,
            ISymbol? symbol)
        {
            return statement.Declaration.Variables.Any(variable =>
                variable.Initializer?.Value is SyntaxNode initializer
                && initializer.Span.Contains(syntax.Span)
                && (symbol is null || string.Equals(variable.Identifier.ValueText, symbol.Name, StringComparison.Ordinal)));
        }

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

        private void Report(DiagnosticDescriptor descriptor, SyntaxNode syntax, params object[] arguments)
        {
            ReportCore(descriptor, syntax, provenance: null, arguments);
        }

        private void ReportWithProvenance(
            DiagnosticDescriptor descriptor,
            SyntaxNode syntax,
            string provenance,
            params object[] arguments)
        {
            ReportCore(descriptor, syntax, provenance, arguments);
        }

        private void ReportCore(
            DiagnosticDescriptor descriptor,
            SyntaxNode syntax,
            string? provenance,
            params object[] arguments)
        {
            // UGG override: UGG3105
            // Why: Passes that are still converging on the flow or a loop run this same code and must not report.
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
            // UGG override: UGG4002
            // Why: The message arguments have type object, so each is turned into text, and a null becomes empty.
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
            internal List<GenerationLivenessFact> LivenessFacts { get; } = [];
            internal string DisplayName => Symbol?.Name ?? Type.Name;

            internal OwnerState Clone()
            {
                OwnerState copy = new(
                    Symbol,
                    Type,
                    IsRegion,
                    IsArena,
                    IsUsing,
                    IsField,
                    RequiresDeterministicReturn,
                    Syntax,
                    RegionScope);
                copy.Returned = Returned;
                copy.Disposed = Disposed;
                copy.Retired = Retired;
                copy.Unleased = Unleased;
                copy.ScopedOwnerEligible = ScopedOwnerEligible;
                copy.IsExternalReceiver = IsExternalReceiver;
                copy.CanAssumeActiveWhenAbsent = CanAssumeActiveWhenAbsent;
                copy.Ambiguous = Ambiguous;
                copy.ScopedPending = ScopedPending;
                copy.ScopedPendingAmbiguous = ScopedPendingAmbiguous;
                copy.ScopedPendingPreparedOnly = ScopedPendingPreparedOnly;
                copy.Generation = Generation;
                copy.GenerationRelation = GenerationRelation;
                copy.LivenessFacts.AddRange(LivenessFacts);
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

            internal ISymbol? Symbol { get; set; }
            internal OwnerState Owner { get; }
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
                HandleState copy = new(Symbol, owner, Generation, IsUsing, Syntax)
                {
                    Returned = Returned,
                    IsScoped = IsScoped,
                    IsBorrowed = IsBorrowed
                };
                copy.Ambiguous = Ambiguous;
                copy.ConditionalPending = ConditionalPending;
                copy.ScopedPendingBeforeAcquisition = ScopedPendingBeforeAcquisition;
                copy.GenerationRelation = GenerationRelation;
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

            internal ISymbol Symbol { get; set; }
            internal bool DisposedOnSomePath { get; set; }
            internal bool RefutedByPresence { get; set; }
            internal string OwnershipIdentity { get; }
            internal OwnershipKind Kind { get; }
            internal TransferStatus Status { get; set; }
            internal bool ConditionalPending { get; set; }
            internal bool MayBePresentWithoutAuthority { get; set; }
            internal bool HasConstructedControl { get; set; }
            internal bool MustEnd { get; set; }
            internal bool IsUsing { get; }
            internal SyntaxNode Syntax { get; }
            internal string DisplayName => Symbol.Name;

            internal static TransferState CreateExternal(
                ISymbol symbol,
                SyntaxNode syntax) =>
                new(
                    symbol,
                    CreateSymbolIdentity(symbol),
                    OwnershipKind.Transfer,
                    TransferStatus.Active,
                    mustEnd: false,
                    isUsing: false,
                    syntax);

            internal static TransferState CreateOwnedParameter(
                IParameterSymbol symbol,
                SyntaxNode syntax) =>
                new(
                    symbol,
                    CreateSymbolIdentity(symbol),
                    OwnershipKind.Transfer,
                    TransferStatus.Active,
                    mustEnd: true,
                    isUsing: false,
                    syntax);

            internal static TransferState Create(
                ISymbol symbol,
                SyntaxNode origin,
                TransferStatus status,
                bool mustEnd,
                bool isUsing) =>
                new(
                    symbol,
                    CreateSyntaxIdentity(origin),
                    OwnershipKind.Transfer,
                    status,
                    mustEnd,
                    isUsing,
                    origin);

            internal static TransferState CreateExternalBuilder(
                ISymbol symbol,
                SyntaxNode syntax) =>
                new(
                    symbol,
                    CreateSymbolIdentity(symbol),
                    OwnershipKind.Builder,
                    TransferStatus.Active,
                    mustEnd: false,
                    isUsing: false,
                    syntax);

            internal static TransferState CreateBuilder(
                ISymbol symbol,
                SyntaxNode origin,
                TransferStatus status,
                bool mustEnd,
                bool isUsing) =>
                new(
                    symbol,
                    CreateSyntaxIdentity(origin),
                    OwnershipKind.Builder,
                    status,
                    mustEnd,
                    isUsing,
                    origin);

            internal static TransferState CreateExternalWorkspace(
                ISymbol symbol,
                SyntaxNode syntax) =>
                new(
                    symbol,
                    CreateSymbolIdentity(symbol),
                    OwnershipKind.Workspace,
                    TransferStatus.Active,
                    mustEnd: false,
                    isUsing: false,
                    syntax);

            internal static TransferState CreateWorkspace(
                ISymbol symbol,
                SyntaxNode origin,
                TransferStatus status,
                bool mustEnd,
                bool isUsing) =>
                new(
                    symbol,
                    CreateSyntaxIdentity(origin),
                    OwnershipKind.Workspace,
                    status,
                    mustEnd,
                    isUsing,
                    origin);

            internal static TransferState CreateWorkspaceBorrow(
                ISymbol symbol,
                SyntaxNode syntax) =>
                new(
                    symbol,
                    CreateSymbolIdentity(symbol),
                    OwnershipKind.WorkspaceBorrow,
                    TransferStatus.Active,
                    mustEnd: false,
                    isUsing: false,
                    syntax);

            internal TransferState Clone() =>
                new(
                    Symbol,
                    OwnershipIdentity,
                    Kind,
                    Status,
                    MustEnd,
                    IsUsing,
                    Syntax)
                { ConditionalPending = ConditionalPending, MayBePresentWithoutAuthority = MayBePresentWithoutAuthority, HasConstructedControl = HasConstructedControl, DisposedOnSomePath = DisposedOnSomePath, RefutedByPresence = RefutedByPresence };

            internal TransferState CloneFor(
                ISymbol symbol,
                bool mustEnd,
                bool isUsing,
                SyntaxNode syntax) =>
                new(
                    symbol,
                    OwnershipIdentity,
                    Kind,
                    Status,
                    mustEnd,
                    isUsing,
                    syntax)
                { ConditionalPending = ConditionalPending, MayBePresentWithoutAuthority = MayBePresentWithoutAuthority, HasConstructedControl = HasConstructedControl };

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
            internal Dictionary<ISymbol, ISymbol> Aliases { get; } = new(SymbolEqualityComparer.Default);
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
