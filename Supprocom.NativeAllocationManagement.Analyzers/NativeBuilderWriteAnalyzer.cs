using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Text;

namespace Supprocom.NativeAllocationManagement.Analyzers;

/// <summary>Enforces bounded NativeBuilder write authority.</summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class NativeBuilderWriteAnalyzer : DiagnosticAnalyzer
{
    private static readonly DiagnosticDescriptor ViewEscape = NativeAllocationDiagnosticDescriptors.CreateDescriptor(
        "NAM1041",
        "Native builder write view cannot escape",
        "Builder write view '{0}' cannot escape through '{1}'. Use it only in the NativeBuilder.Write callback.");

    private static readonly DiagnosticDescriptor InvalidAuthority = NativeAllocationDiagnosticDescriptors.CreateDescriptor(
        "NAM1042",
        "Native builder write authority must remain direct",
        "Builder writer '{0}' cannot transfer commit authority through '{1}'. Use only a source-visible scoped ref helper.");

    private static readonly DiagnosticDescriptor BorrowEscape = NativeAllocationDiagnosticDescriptors.CreateDescriptor(
        "NAM1043",
        "Exclusive native builder borrow cannot escape",
        "Builder borrow '{0}' cannot escape through '{1}'. Use it only during the NativeBuilder.Borrow callback.");

    private static readonly DiagnosticDescriptor InvalidBorrowAuthority = NativeAllocationDiagnosticDescriptors.CreateDescriptor(
        "NAM1044",
        "Exclusive native builder borrow requires scoped ref authority",
        "Builder borrow '{0}' cannot use '{1}'. Forward it only through a source-visible scoped ref parameter.");

    private static readonly DiagnosticDescriptor StateEscape = NativeAllocationDiagnosticDescriptors.CreateDescriptor(
        "NAM1045",
        "Native builder write state cannot escape",
        "Builder write state '{0}' cannot escape through '{1}'. Keep it inside the active Write callback.");

    private static readonly DiagnosticDescriptor InvalidStateAuthority = NativeAllocationDiagnosticDescriptors.CreateDescriptor(
        "NAM1046",
        "Native builder write state requires direct authority",
        "Builder write state '{0}' cannot use '{1}'. Use one exact static callback and scoped input state.");

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        ImmutableArray.Create(
            ViewEscape,
            InvalidAuthority,
            BorrowEscape,
            InvalidBorrowAuthority,
            StateEscape,
            InvalidStateAuthority);

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        if (context is null)
        {
            throw new ArgumentNullException(nameof(context));
        }

        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(
            GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationStartAction(startContext =>
        {
            Symbols symbols = new(startContext.Compilation);
            if (!symbols.IsAvailable)
            {
                return;
            }

            startContext.RegisterSyntaxNodeAction(
                nodeContext => AnalyzeDeclaredMethod(
                    nodeContext,
                    symbols),
                SyntaxKind.MethodDeclaration,
                SyntaxKind.ConstructorDeclaration,
                SyntaxKind.DestructorDeclaration,
                SyntaxKind.OperatorDeclaration,
                SyntaxKind.ConversionOperatorDeclaration,
                SyntaxKind.LocalFunctionStatement);
            startContext.RegisterSyntaxNodeAction(
                nodeContext => AnalyzeInvocation(
                    nodeContext,
                    symbols),
                SyntaxKind.InvocationExpression);
            startContext.RegisterSyntaxNodeAction(
                nodeContext => AnalyzeAnonymousFunction(
                    nodeContext,
                    symbols),
                SyntaxKind.SimpleLambdaExpression,
                SyntaxKind.ParenthesizedLambdaExpression,
                SyntaxKind.AnonymousMethodExpression);
        });
    }

    private static void AnalyzeAnonymousFunction(
        SyntaxNodeAnalysisContext context,
        Symbols symbols)
    {
        if (!HasPotentialBuilderInvocationAncestor(context.Node)
            || context.SemanticModel.GetOperation(
            context.Node,
            context.CancellationToken)
            is not IAnonymousFunctionOperation anonymous
            || anonymous.Symbol.Parameters.Length == 0)
        {
            return;
        }

        IParameterSymbol[] parameters = anonymous.Symbol.Parameters.ToArray();
        if (parameters.Length == 1
            && symbols.IsWriter(parameters[0].Type))
        {
            AnalyzeAuthorityBody(
                anonymous.Body,
                parameters,
                [],
                [],
                symbols,
                context.ReportDiagnostic,
                expressionReturn: false);
            return;
        }

        if (parameters.Length == 2
            && (symbols.IsWriter(parameters[0].Type)
                || symbols.IsBorrow(parameters[0].Type))
            && !symbols.IsBorrow(parameters[1].Type))
        {
            AnalyzeAuthorityBody(
                anonymous.Body,
                symbols.IsWriter(parameters[0].Type)
                    ? [parameters[0]]
                    : [],
                symbols.IsBorrow(parameters[0].Type)
                    ? [parameters[0]]
                    : [],
                [parameters[1]],
                symbols,
                context.ReportDiagnostic,
                expressionReturn: false);
            return;
        }

        if (parameters.Length is not (1 or 2)
            || parameters.Any(parameter =>
                !symbols.IsBorrow(parameter.Type)))
        {
            return;
        }

        ReportInvalidBorrowParameters(
            parameters,
            context.ReportDiagnostic);
        AnalyzeAuthorityBody(
            anonymous.Body,
            [],
            parameters,
            [],
            symbols,
            context.ReportDiagnostic,
            expressionReturn: false);
    }

    private static bool HasPotentialBuilderInvocationAncestor(
        SyntaxNode node)
    {
        for (SyntaxNode? ancestor = node.Parent;
            ancestor is not null;
            ancestor = ancestor.Parent)
        {
            if (ancestor is InvocationExpressionSyntax invocation
                && IsPotentialBuilderInvocation(invocation))
            {
                return true;
            }
        }

        return false;
    }

    private static void AnalyzeDeclaredMethod(
        SyntaxNodeAnalysisContext context,
        Symbols symbols)
    {
        SyntaxNode? body;
        IMethodSymbol? method;
        bool expressionBody;
        if (context.Node is BaseMethodDeclarationSyntax baseMethod)
        {
            method = context.SemanticModel.GetDeclaredSymbol(
                baseMethod,
                context.CancellationToken) as IMethodSymbol;
            body = (SyntaxNode?)baseMethod.Body
                ?? baseMethod.ExpressionBody?.Expression;
            expressionBody = baseMethod.ExpressionBody is not null;
        }
        else if (context.Node
            is LocalFunctionStatementSyntax localFunction)
        {
            method = context.SemanticModel.GetDeclaredSymbol(
                localFunction,
                context.CancellationToken) as IMethodSymbol;
            body = (SyntaxNode?)localFunction.Body
                ?? localFunction.ExpressionBody?.Expression;
            expressionBody = localFunction.ExpressionBody is not null;
        }
        else
        {
            return;
        }

        if (method is null)
        {
            return;
        }

        IParameterSymbol[] writers = method.Parameters
            .Where(parameter => symbols.IsWriter(parameter.Type))
            .ToArray();
        IParameterSymbol[] borrows = method.Parameters
            .Where(parameter => symbols.IsBorrow(parameter.Type))
            .ToArray();
        IParameterSymbol[] states = writers.Length + borrows.Length == 1
                && method.Parameters.Length == 2
            ? method.Parameters
                .Where(parameter =>
                    !writers.Any(writer =>
                        SymbolEqualityComparer.Default.Equals(
                            parameter,
                            writer))
                    && !borrows.Any(borrow =>
                        SymbolEqualityComparer.Default.Equals(
                            parameter,
                            borrow)))
                .ToArray()
            : [];
        if (writers.Length == 0
            && borrows.Length == 0
            && states.Length == 0)
        {
            return;
        }

        if (borrows.Length != 0)
        {
            ReportInvalidBorrowParameters(
                borrows,
                context.ReportDiagnostic);
        }

        if (body is null
            || context.SemanticModel.GetOperation(
                body,
                context.CancellationToken)
                is not { } operation)
        {
            return;
        }

        AnalyzeAuthorityBody(
            operation,
            writers,
            borrows,
            states,
            symbols,
            context.ReportDiagnostic,
            expressionBody && !method.ReturnsVoid);
    }

    private static bool IsPotentialBuilderInvocation(
        InvocationExpressionSyntax invocation)
    {
        SimpleNameSyntax? name = invocation.Expression switch
        {
            MemberAccessExpressionSyntax member => member.Name,
            MemberBindingExpressionSyntax binding => binding.Name,
            IdentifierNameSyntax identifier => identifier,
            GenericNameSyntax generic => generic,
            _ => null
        };
        return name?.Identifier.ValueText is "Write" or "Borrow";
    }

    private static void AnalyzeInvocation(
        SyntaxNodeAnalysisContext context,
        Symbols symbols)
    {
        if (context.Node is not InvocationExpressionSyntax syntax
            || !IsPotentialBuilderInvocation(syntax)
            || context.SemanticModel.GetOperation(
                syntax,
                context.CancellationToken)
                is not IInvocationOperation invocation)
        {
            return;
        }

        if (symbols.IsBuilderStateWrite(invocation.TargetMethod))
        {
            AnalyzeStateCallbackArgument(
                context.ReportDiagnostic,
                invocation,
                symbols,
                symbols.IsWriteStateAction,
                symbols.IsWriter,
                RefKind.None,
                "writer state");
            return;
        }

        if (symbols.IsBuilderCompileTimeStateWrite(
                invocation.TargetMethod))
        {
            AnalyzeCompileTimeStateWrite(
                context.ReportDiagnostic,
                invocation,
                symbols);
            return;
        }

        if (symbols.IsBuilderWrite(invocation.TargetMethod))
        {
            AnalyzeCallbackArgument(
                context.ReportDiagnostic,
                invocation,
                symbols.GetWriteActionArity,
                symbols.IsWriter,
                RefKind.None,
                InvalidAuthority,
                "writer");
            return;
        }

        if (symbols.IsBuilderBorrow(invocation.TargetMethod))
        {
            AnalyzeCallbackArgument(
                context.ReportDiagnostic,
                invocation,
                symbols.GetBorrowActionArity,
                symbols.IsBorrow,
                RefKind.Ref,
                InvalidBorrowAuthority,
                "borrow");
            return;
        }

        if (symbols.IsBuilderStateBorrow(invocation.TargetMethod))
        {
            AnalyzeStateCallbackArgument(
                context.ReportDiagnostic,
                invocation,
                symbols,
                symbols.IsBorrowStateAction,
                symbols.IsBorrow,
                RefKind.Ref,
                "borrow state");
        }
    }

    private static void AnalyzeAuthorityBody(
        IOperation body,
        IParameterSymbol[] writers,
        IParameterSymbol[] borrows,
        IParameterSymbol[] states,
        Symbols symbols,
        Action<Diagnostic> report,
        bool expressionReturn)
    {
        AuthorityWalkerBase?[] walkers =
        [
            writers.Length != 0 ? new WriterUsageWalker(symbols, writers, report) : null,
            borrows.Length != 0 ? new BorrowUsageWalker(symbols, borrows, report) : null,
            states.Length != 0 ? new StateUsageWalker(symbols, states, report) : null,
        ];
        foreach (AuthorityWalkerBase? walker in walkers)
        {
            if (walker is null)
            {
                continue;
            }

            if (expressionReturn)
            {
                walker.ReportExpressionReturn(body);
            }

            walker.Visit(body);
        }
    }

    private static void AnalyzeCallbackArgument(
        Action<Diagnostic> report,
        IInvocationOperation invocation,
        Func<ITypeSymbol?, int> getActionArity,
        Func<ITypeSymbol?, bool> isAuthority,
        RefKind refKind,
        DiagnosticDescriptor descriptor,
        string name)
    {
        IArgumentOperation? callback = invocation.Arguments
            .FirstOrDefault(argument =>
                getActionArity(argument.Parameter?.Type) != 0);
        if (callback is null)
        {
            return;
        }

        int expectedParameterCount = getActionArity(
            callback.Parameter?.Type);
        if (!IsDirectCallback(
            callback.Value,
            isAuthority,
            refKind,
            expectedParameterCount))
        {
            report(Diagnostic.Create(
                descriptor,
                callback.Syntax.GetLocation(),
                name,
                "an indirect callback"));
        }
    }

    private static void AnalyzeStateCallbackArgument(
        Action<Diagnostic> report,
        IInvocationOperation invocation,
        Symbols symbols,
        Func<ITypeSymbol?, bool> isAction,
        Func<ITypeSymbol?, bool> isAuthority,
        RefKind authorityRefKind,
        string authorityName)
    {
        IArgumentOperation? callback = invocation.Arguments
            .FirstOrDefault(argument =>
                isAction(argument.Parameter?.Type));
        if (callback is null
            || callback.Parameter?.Type is not INamedTypeSymbol actionType
            || actionType.TypeArguments.Length != 2)
        {
            return;
        }

        ITypeSymbol stateType = actionType.TypeArguments[1];
        if (!IsDirectStateCallback(
                callback.Value,
                symbols,
                stateType,
                isAuthority,
                authorityRefKind))
        {
            report(Diagnostic.Create(
                InvalidStateAuthority,
                callback.Syntax.GetLocation(),
                authorityName,
                "an indirect or capturing callback"));
        }

        ReportIfOwnerBearingState(report, invocation, symbols, stateType);
    }

    private static void AnalyzeCompileTimeStateWrite(
        Action<Diagnostic> report,
        IInvocationOperation invocation,
        Symbols symbols)
    {
        if (!symbols.TryGetCompileTimeStateWrite(
                invocation.TargetMethod,
                out ITypeSymbol stateType,
                out IMethodSymbol action))
        {
            report(Diagnostic.Create(
                InvalidStateAuthority,
                invocation.Syntax.GetLocation(),
                "writer state",
                "an unresolved compile-time callback"));
            return;
        }

        if (action.IsAsync
            || action.DeclaringSyntaxReferences.Length != 1
            || AnalyzerSharedHelpers.HasDirectYield(
                action.DeclaringSyntaxReferences[0].GetSyntax()))
        {
            report(Diagnostic.Create(
                InvalidStateAuthority,
                invocation.Syntax.GetLocation(),
                "writer state",
                "an asynchronous or iterator callback"));
        }

        ReportIfOwnerBearingState(report, invocation, symbols, stateType);
    }

    private static void ReportIfOwnerBearingState(
        Action<Diagnostic> report,
        IInvocationOperation invocation,
        Symbols symbols,
        ITypeSymbol stateType)
    {
        IArgumentOperation? state = invocation.Arguments
            .FirstOrDefault(argument =>
                argument.Parameter?.RefKind == RefKind.In);
        if (state is not null
            && symbols.IsOwnerBearingState(stateType))
        {
            report(Diagnostic.Create(
                InvalidStateAuthority,
                state.Syntax.GetLocation(),
                "state",
                "an ownership-bearing state type"));
        }
    }

    private static bool IsDirectStateCallback(
        IOperation value,
        Symbols symbols,
        ITypeSymbol stateType,
        Func<ITypeSymbol?, bool> isAuthority,
        RefKind authorityRefKind)
    {
        IOperation callback = AnalyzerSharedHelpers.UnwrapCallbackValue(value);
        if (callback is IAnonymousFunctionOperation anonymous)
        {
            return anonymous.Syntax
                    is AnonymousFunctionExpressionSyntax syntax
                && syntax.Modifiers.Any(modifier =>
                    modifier.IsKind(SyntaxKind.StaticKeyword))
                && !anonymous.Symbol.IsAsync
                && HasStateCallbackParameters(
                    anonymous.Symbol.Parameters,
                    symbols,
                    stateType,
                    isAuthority,
                    authorityRefKind);
        }

        if (callback is not IMethodReferenceOperation reference)
        {
            return false;
        }

        IMethodSymbol method = reference.Method;
        IMethodSymbol declaration = method.OriginalDefinition;
        return method.ReturnsVoid
            && method.IsStatic
            && !method.IsAsync
            && declaration.DeclaringSyntaxReferences.Length == 1
            && HasStateCallbackParameters(
                method.Parameters,
                symbols,
                stateType,
                isAuthority,
                authorityRefKind);
    }

    private static bool HasStateCallbackParameters(
        ImmutableArray<IParameterSymbol> parameters,
        Symbols symbols,
        ITypeSymbol stateType,
        Func<ITypeSymbol?, bool> isAuthority,
        RefKind authorityRefKind) =>
        parameters.Length == 2
        && parameters[0].RefKind == authorityRefKind
        && parameters[0].ScopedKind != ScopedKind.None
        && isAuthority(parameters[0].Type)
        && parameters[1].RefKind == RefKind.In
        && parameters[1].ScopedKind != ScopedKind.None
        && SymbolEqualityComparer.Default.Equals(
            parameters[1].Type,
            stateType);

    private static bool IsDirectCallback(
        IOperation value,
        Func<ITypeSymbol?, bool> isAuthority,
        RefKind refKind,
        int expectedParameterCount)
    {
        IOperation callback = AnalyzerSharedHelpers.UnwrapCallbackValue(value);
        if (callback is IAnonymousFunctionOperation anonymous)
        {
            return anonymous.Symbol.Parameters.Length
                    == expectedParameterCount
                && anonymous.Symbol.Parameters.All(parameter =>
                    parameter.RefKind == refKind
                    && isAuthority(parameter.Type));
        }

        if (callback is not IMethodReferenceOperation reference)
        {
            return false;
        }

        IMethodSymbol declaration = reference.Method.OriginalDefinition;
        return declaration.ReturnsVoid
            && !declaration.IsAsync
            && declaration.Parameters.Length == expectedParameterCount
            && declaration.Parameters.All(parameter =>
                parameter.RefKind == refKind
                && parameter.ScopedKind != ScopedKind.None
                && isAuthority(parameter.Type))
            && declaration.DeclaringSyntaxReferences.Length == 1;
    }

    private static IOperation? ParentSkippingConversions(IOperation operation)
    {
        IOperation? parent = operation.Parent;
        while (parent is IConversionOperation { IsImplicit: true })
        {
            parent = parent.Parent;
        }

        return parent;
    }

    private static void ReportInvalidBorrowParameters(
        IEnumerable<IParameterSymbol> borrows,
        Action<Diagnostic> report)
    {
        foreach (IParameterSymbol borrow in borrows)
        {
            if (borrow.RefKind == RefKind.Ref
                && borrow.ScopedKind != ScopedKind.None)
            {
                continue;
            }

            Location location = borrow.Locations
                .FirstOrDefault(static item => item.IsInSource)
                ?? Location.None;
            report(Diagnostic.Create(
                InvalidBorrowAuthority,
                location,
                borrow.Name,
                DescribeParameterKind(borrow.RefKind)));
        }
    }

    private static string DescribeParameterKind(RefKind refKind) => refKind switch
    {
        RefKind.None => "a by-value parameter",
        RefKind.Ref => "an unscoped ref parameter",
        RefKind.Out => "an out parameter",
        RefKind.In => "an in parameter",
        _ => "a ref readonly parameter",
    };

    private sealed class Symbols
    {
        private const string Namespace =
            "Supprocom.NativeAllocationManagement.";

        internal Symbols(Compilation compilation)
        {
            Compilation = compilation;
            IAssemblySymbol? coreLibrary = compilation
                .GetSpecialType(SpecialType.System_Object)
                .ContainingAssembly;
            MemoryMarshal = GetTrustedFrameworkType(
                compilation,
                coreLibrary,
                "System.Runtime.InteropServices.MemoryMarshal");
            Span = GetTrustedFrameworkType(
                compilation,
                coreLibrary,
                "System.Span`1");
            Builder = compilation.GetTypeByMetadataName(
                Namespace + "NativeBuilder`1");
            IAssemblySymbol? runtimeAssembly =
                Builder?.ContainingAssembly;
            if (runtimeAssembly is null)
            {
                return;
            }

            Writer = runtimeAssembly.GetTypeByMetadataName(
                Namespace + "NativeBuilderWriter`1");
            WriteAction = runtimeAssembly.GetTypeByMetadataName(
                Namespace + "NativeBuilderWriteAction`1");
            WriteStateAction = runtimeAssembly.GetTypeByMetadataName(
                Namespace + "NativeBuilderWriteStateAction`2");
            CompileTimeWriteAction = runtimeAssembly.GetTypeByMetadataName(
                Namespace + "INativeBuilderWriteAction`2");
            Borrow = runtimeAssembly.GetTypeByMetadataName(
                Namespace + "NativeBuilderBorrow`1");
            BorrowAction = runtimeAssembly.GetTypeByMetadataName(
                Namespace + "NativeBuilderBorrowAction`1");
            PairBorrowAction = runtimeAssembly.GetTypeByMetadataName(
                Namespace + "NativeBuilderPairBorrowAction`1");
            BorrowStateAction = runtimeAssembly.GetTypeByMetadataName(
                Namespace + "NativeBuilderBorrowStateAction`2");
        }

        internal Compilation Compilation { get; }

        internal INamedTypeSymbol? Builder { get; }

        private INamedTypeSymbol? MemoryMarshal { get; }

        private INamedTypeSymbol? Span { get; }

        internal INamedTypeSymbol? Writer { get; }

        internal INamedTypeSymbol? WriteAction { get; }

        internal INamedTypeSymbol? WriteStateAction { get; }

        internal INamedTypeSymbol? CompileTimeWriteAction { get; }

        internal INamedTypeSymbol? Borrow { get; }

        internal INamedTypeSymbol? BorrowAction { get; }

        internal INamedTypeSymbol? PairBorrowAction { get; }

        internal INamedTypeSymbol? BorrowStateAction { get; }

        internal bool IsAvailable =>
            Builder is not null
            && Writer is not null
            && WriteAction is not null
            && WriteStateAction is not null
            && CompileTimeWriteAction is not null
            && Borrow is not null
            && BorrowAction is not null
            && PairBorrowAction is not null
            && BorrowStateAction is not null;

        private bool IsWriteHost(IMethodSymbol method) =>
            string.Equals(method.Name, "Write", StringComparison.Ordinal)
            && (Is(method.ContainingType, Builder)
                || Is(method.ContainingType, Borrow));

        private bool IsBorrowHost(IMethodSymbol method) =>
            string.Equals(method.Name, "Borrow", StringComparison.Ordinal)
            && Is(method.ContainingType, Builder);

        internal bool IsBuilderWrite(IMethodSymbol method) =>
            IsWriteHost(method)
            && method.Parameters.Any(parameter =>
                IsWriteAction(parameter.Type));

        internal bool IsBuilderStateWrite(IMethodSymbol method) =>
            IsWriteHost(method)
            && method.Parameters.Any(parameter =>
                IsWriteStateAction(parameter.Type));

        internal bool IsBuilderCompileTimeStateWrite(
            IMethodSymbol method) =>
            IsWriteHost(method)
            && method.TypeArguments.Length == 2
            && method.Parameters.Any(parameter =>
                parameter.RefKind == RefKind.In)
            && !method.Parameters.Any(parameter =>
                IsWriteStateAction(parameter.Type));

        internal bool TryGetCompileTimeStateWrite(
            IMethodSymbol method,
            out ITypeSymbol stateType,
            out IMethodSymbol action)
        {
            stateType = null!;
            action = null!;
            if (!IsBuilderCompileTimeStateWrite(method)
                || method.TypeArguments[1]
                    is not INamedTypeSymbol actionType
                || actionType.TypeKind != TypeKind.Struct
                || actionType.DeclaringSyntaxReferences.Length != 1
                || method.ContainingType.TypeArguments.Length != 1)
            {
                return false;
            }

            ITypeSymbol resolvedStateType = method.TypeArguments[0];
            ITypeSymbol elementType =
                method.ContainingType.TypeArguments[0];
            INamedTypeSymbol? contract = null;
            foreach (INamedTypeSymbol candidate in actionType.AllInterfaces)
            {
                if (!Is(candidate, CompileTimeWriteAction)
                    || candidate.TypeArguments.Length != 2
                    || !SymbolEqualityComparer.Default.Equals(
                        candidate.TypeArguments[0], elementType)
                    || !SymbolEqualityComparer.Default.Equals(
                        candidate.TypeArguments[1], resolvedStateType))
                {
                    continue;
                }

                if (contract is not null)
                {
                    return false;
                }

                contract = candidate;
            }

            // Symbol lookup and interface implementation can fail in incomplete compilations.
#pragma warning disable CA1508
            IMethodSymbol? contractMethod = null;
            if (contract is not null)
            {
                foreach (ISymbol member in contract.GetMembers("Invoke"))
                {
                    if (member is not IMethodSymbol candidate)
                    {
                        continue;
                    }

                    if (contractMethod is not null)
                    {
                        return false;
                    }

                    contractMethod = candidate;
                }
            }
            IMethodSymbol? resolvedAction = contractMethod is null
                ? null
                : actionType.FindImplementationForInterfaceMember(
                    contractMethod) as IMethodSymbol;
            if (resolvedAction is null
                || !resolvedAction.IsStatic
                || !resolvedAction.ReturnsVoid
                || resolvedAction.Parameters.Length != 2
                || resolvedAction.Parameters[0].RefKind != RefKind.None
                || resolvedAction.Parameters[0].ScopedKind == ScopedKind.None
                || !IsWriter(resolvedAction.Parameters[0].Type)
                || resolvedAction.Parameters[1].RefKind != RefKind.In
                || resolvedAction.Parameters[1].ScopedKind == ScopedKind.None
                || !SymbolEqualityComparer.Default.Equals(
                    resolvedAction.Parameters[1].Type,
                    resolvedStateType))
            {
                return false;
            }
#pragma warning restore CA1508

            stateType = resolvedStateType;
            action = resolvedAction;
            return true;
        }

        internal bool IsBuilderBorrow(IMethodSymbol method) =>
            IsBorrowHost(method)
            && method.Parameters.Any(parameter =>
                GetBorrowActionArity(parameter.Type) != 0);

        internal bool IsBuilderStateBorrow(IMethodSymbol method) =>
            IsBorrowHost(method)
            && method.Parameters.Any(parameter =>
                IsBorrowStateAction(parameter.Type));

        internal bool IsWriter(ITypeSymbol? type) =>
            Is(type, Writer);

        internal bool IsWriteAction(ITypeSymbol? type) =>
            Is(type, WriteAction);

        internal bool IsWriteStateAction(ITypeSymbol? type) =>
            Is(type, WriteStateAction);

        internal int GetWriteActionArity(ITypeSymbol? type) =>
            IsWriteAction(type) ? 1 : 0;

        internal bool IsBorrow(ITypeSymbol? type) =>
            Is(type, Borrow);

        internal bool IsBorrowStateAction(ITypeSymbol? type) =>
            Is(type, BorrowStateAction);

        internal int GetBorrowActionArity(ITypeSymbol? type)
        {
            if (Is(type, BorrowAction))
            {
                return 1;
            }

            return Is(type, PairBorrowAction) ? 2 : 0;
        }

        internal bool IsBuilder(ITypeSymbol? type) =>
            Is(type, Builder);

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822", Justification = "Symbol queries remain on the per-compilation Symbols facade.")]
        internal bool IsOwnerBearingState(ITypeSymbol type) =>
            IsOwnerBearingState(
                type,
                new HashSet<ITypeSymbol>(
                    SymbolEqualityComparer.Default));

        internal bool IsMemoryMarshalWriteDestination(
            IArgumentOperation argument)
        {
            if (argument.Parameter?.Ordinal != 0
                || argument.Parent is not IInvocationOperation invocation)
            {
                return false;
            }

            IMethodSymbol method = invocation.TargetMethod;
            IMethodSymbol definition = method.OriginalDefinition;
            return MemoryMarshal is not null
                && Span is not null
                && IsTrustedFrameworkMethod(definition)
                && method.IsStatic
                && method.ReturnsVoid
                && string.Equals(method.Name, "Write", StringComparison.Ordinal) && method.Arity == 1
                && method.Parameters.Length == 2
                && Is(method.ContainingType, MemoryMarshal)
                && method.Parameters[0].RefKind == RefKind.None
                && method.Parameters[0].Type is INamedTypeSymbol destination
                && Is(destination, Span)
                && destination.TypeArguments.Length == 1
                && destination.TypeArguments[0].SpecialType
                    == SpecialType.System_Byte
                && method.Parameters[1].RefKind == RefKind.In
                && SymbolEqualityComparer.Default.Equals(
                    method.Parameters[1].Type,
                    method.TypeArguments[0]);
        }

        private bool IsTrustedFrameworkMethod(
            IMethodSymbol method) =>
            MemoryMarshal is not null
            && method.DeclaringSyntaxReferences.Length == 0
            && !method.Locations.Any(location => location.IsInSource)
            && SymbolEqualityComparer.Default.Equals(
                method.ContainingAssembly,
                MemoryMarshal.ContainingAssembly)
            && !SymbolEqualityComparer.Default.Equals(
                method.ContainingAssembly,
                Compilation.Assembly);

        private static INamedTypeSymbol? GetTrustedFrameworkType(
            Compilation compilation,
            IAssemblySymbol? coreLibrary,
            string metadataName)
        {
            if (coreLibrary is null
                || SymbolEqualityComparer.Default.Equals(
                    coreLibrary,
                    compilation.Assembly))
            {
                return null;
            }

            INamedTypeSymbol? type = coreLibrary
                .GetTypeByMetadataName(metadataName);
            return type is not null
                && type.DeclaringSyntaxReferences.Length == 0
                && !type.Locations.Any(location => location.IsInSource)
                && SymbolEqualityComparer.Default.Equals(
                    type.ContainingAssembly,
                    coreLibrary)
                ? type
                : null;
        }

        internal static bool IsScopedInForward(
            IParameterSymbol? parameter,
            ITypeSymbol stateType)
        {
            if (parameter is null
                || parameter.RefKind != RefKind.In
                || parameter.ScopedKind == ScopedKind.None
                || !SymbolEqualityComparer.Default.Equals(
                    parameter.Type,
                    stateType)
                || parameter.ContainingSymbol
                    is not IMethodSymbol method
                || method.DeclaringSyntaxReferences.Length != 1)
            {
                return false;
            }

            IParameterSymbol declaration =
                method.OriginalDefinition.Parameters[
                    parameter.Ordinal];
            return declaration.RefKind == RefKind.In
                && declaration.ScopedKind != ScopedKind.None;
        }

        internal bool IsStateBoundaryForward(
            IArgumentOperation argument,
            ITypeSymbol stateType) =>
            argument.Parent is IInvocationOperation invocation
            && argument.Parameter?.RefKind == RefKind.In
            && SymbolEqualityComparer.Default.Equals(
                argument.Parameter.Type,
                stateType)
            && (IsBuilderStateWrite(invocation.TargetMethod)
                || IsBuilderStateBorrow(invocation.TargetMethod)
                || IsBuilderCompileTimeStateWrite(
                    invocation.TargetMethod));

        internal static bool IsScopedRefForward(
            IParameterSymbol? parameter,
            Func<ITypeSymbol?, bool> isAuthority)
        {
            if (parameter is null
                || parameter.RefKind != RefKind.Ref
                || parameter.ScopedKind == ScopedKind.None
                || !isAuthority(parameter.Type)
                || parameter.ContainingSymbol
                    is not IMethodSymbol method
                || method.DeclaringSyntaxReferences.Length != 1)
            {
                return false;
            }

            IParameterSymbol declaration =
                method.OriginalDefinition.Parameters[
                    parameter.Ordinal];
            return declaration.RefKind == RefKind.Ref
                && declaration.ScopedKind != ScopedKind.None
                && isAuthority(declaration.Type);
        }

        internal static bool IsScopedAdapterForward(
            IParameterSymbol? parameter,
            ITypeSymbol adapterType)
        {
            if (parameter is null
                || parameter.RefKind == RefKind.Out
                || parameter.ScopedKind == ScopedKind.None
                || !SymbolEqualityComparer.Default.Equals(
                    parameter.Type,
                    adapterType)
                || parameter.ContainingSymbol
                    is not IMethodSymbol method
                || method.IsAsync
                || method.DeclaringSyntaxReferences.Length != 1)
            {
                return false;
            }

            IParameterSymbol declaration =
                method.OriginalDefinition.Parameters[
                    parameter.Ordinal];
            return declaration.RefKind != RefKind.Out
                && declaration.ScopedKind != ScopedKind.None
                && SymbolEqualityComparer.Default.Equals(
                    declaration.Type,
                    adapterType);
        }

        internal static bool IsViewLike(ITypeSymbol? type)
        {
            if (type?.TypeKind == TypeKind.Pointer)
            {
                return true;
            }

            if (type is not INamedTypeSymbol named)
            {
                return false;
            }

            string name = named.OriginalDefinition.ToDisplayString();
            return name is "System.Span<T>"
                or "System.ReadOnlySpan<T>";
        }

        private static bool IsOwnerBearingState(
            ITypeSymbol type,
            HashSet<ITypeSymbol> visited)
        {
            if (!visited.Add(type)
                || type.SpecialType != SpecialType.None
                    && type.SpecialType != SpecialType.System_Object)
            {
                return false;
            }

            if (type.SpecialType == SpecialType.System_Object
                || type.TypeKind is TypeKind.Dynamic
                    or TypeKind.Interface
                    or TypeKind.Delegate
                    or TypeKind.Pointer
                    or TypeKind.FunctionPointer
                    or TypeKind.TypeParameter)
            {
                return true;
            }

            if (type is IArrayTypeSymbol array)
            {
                return IsOwnerBearingState(
                    array.ElementType,
                    visited);
            }

            if (type is not INamedTypeSymbol named)
            {
                return false;
            }

            if (IsNamOwnershipType(named))
            {
                return true;
            }

            if (named.IsTupleType
                && named.TupleElements.Any(element =>
                    IsOwnerBearingState(
                        element.Type,
                        visited)))
            {
                return true;
            }

            if (!named.Locations.Any(location =>
                location.IsInSource))
            {
                return false;
            }

            return named.GetMembers()
                .OfType<IFieldSymbol>()
                .Where(field => !field.IsStatic)
                .Any(field => IsOwnerBearingState(
                    field.Type,
                    visited));
        }

        private static bool IsNamOwnershipType(
            INamedTypeSymbol type)
        {
            if (!string.Equals(type.ContainingNamespace.ToDisplayString()
, "Supprocom.NativeAllocationManagement", StringComparison.Ordinal))
            {
                return false;
            }

            return type.OriginalDefinition.Name is
                "NativePool"
                or "NativePreparedPool"
                or "NativeConcurrentPool"
                or "NativeRegion"
                or "NativeArena"
                or "NativeConcurrentArena"
                or "Pooled"
                or "PreparedPooled"
                or "ConcurrentPooled"
                or "Local"
                or "ArenaLease"
                or "ConcurrentArenaLease"
                or "NativeTransfer"
                or "NativeBuilder"
                or "NativeBuilderBorrow"
                or "NativeBuilderWriter"
                or "NativeWorkspace";
        }

        private static bool Is(
            ITypeSymbol? candidate,
            INamedTypeSymbol? expected) =>
            candidate is INamedTypeSymbol named
            && SymbolEqualityComparer.Default.Equals(
                named.OriginalDefinition,
                expected);
    }

    private abstract class AuthorityWalkerBase(
        Symbols symbols,
        IParameterSymbol[] parameters,
        string defaultName,
        Action<Diagnostic> report) : OperationWalker
    {
        private readonly Action<Diagnostic> _report = report;
        private readonly HashSet<(string Id, SyntaxTree Tree, int Start, int Length)> _reported = [];

        protected Symbols SymbolTable { get; } = symbols;

        protected IParameterSymbol[] Parameters { get; } = parameters;

        internal abstract void ReportExpressionReturn(IOperation operation);

        public override void VisitAnonymousFunction(
            IAnonymousFunctionOperation operation)
        {
            if (!TryReportCapture(
                    operation.Syntax,
                    operation.Body,
                    "a nested callback"))
            {
                base.VisitAnonymousFunction(operation);
            }
        }

        public override void VisitLocalFunction(
            ILocalFunctionOperation operation)
        {
            if (!TryReportCapture(
                    operation.Syntax,
                    operation.Body,
                    "a nested local function"))
            {
                base.VisitLocalFunction(operation);
            }
        }

        protected abstract bool TryReportCapture(
            SyntaxNode syntax,
            IOperation? body,
            string destination);

        protected bool TryReportParameterCapture(
            DiagnosticDescriptor descriptor,
            SyntaxNode syntax,
            IOperation? body,
            string destination)
        {
            IParameterReferenceOperation? captured = body?
                .DescendantsAndSelf()
                .OfType<IParameterReferenceOperation>()
                .FirstOrDefault(reference =>
                    IsTrackedParameter(reference.Parameter));
            if (captured is null)
            {
                return false;
            }

            Report(descriptor, syntax, captured.Parameter.Name, destination);
            return true;
        }

        protected bool IsTrackedParameter(IParameterSymbol parameter) =>
            Parameters.Any(candidate =>
                SymbolEqualityComparer.Default.Equals(candidate, parameter));

        protected bool ContainsParameter(IOperation? operation) =>
            operation?.DescendantsAndSelf()
                .OfType<IParameterReferenceOperation>()
                .Any(reference => IsTrackedParameter(reference.Parameter))
            == true;

        protected string ParameterName(IOperation? operation) =>
            operation?.DescendantsAndSelf()
                .OfType<IParameterReferenceOperation>()
                .FirstOrDefault(reference =>
                    IsTrackedParameter(reference.Parameter))
                ?.Parameter.Name
            ?? defaultName;

        protected void Report(
            DiagnosticDescriptor descriptor,
            SyntaxNode syntax,
            string name,
            string destination) =>
            AnalyzerSharedHelpers.ReportDeduplicated(
                _report,
                _reported,
                descriptor,
                syntax,
                name,
                destination);
    }

    private sealed class WriterUsageWalker(
        Symbols symbols,
        IParameterSymbol[] writers,
        Action<Diagnostic> report)
        : AuthorityWalkerBase(symbols, writers, "view", report)
    {
        private readonly HashSet<ILocalSymbol> _views =
            new(SymbolEqualityComparer.Default);
        private readonly HashSet<ILocalSymbol> _adapters =
            new(SymbolEqualityComparer.Default);
        private readonly HashSet<TextSpan> _adapterArguments = [];

        internal override void ReportExpressionReturn(IOperation operation)
        {
            if (IsViewDerived(operation))
            {
                Report(
                    ViewEscape,
                    operation.Syntax,
                    ViewName(operation),
                    "the helper return");
            }
        }

        public override void VisitVariableDeclarator(
            IVariableDeclaratorOperation operation)
        {
            IOperation? value = operation.Initializer?.Value;
            if (TryRegisterAdapter(operation, value))
            {
                _adapters.Add(operation.Symbol);
            }
            else if (ContainsAdapter(value))
            {
                Report(
                    ViewEscape,
                    operation.Syntax,
                    AdapterName(value),
                    "a local adapter alias");
            }
            else if (IsViewDerived(value))
            {
                _views.Add(operation.Symbol);
            }

            base.VisitVariableDeclarator(operation);
        }

        public override void VisitSimpleAssignment(
            ISimpleAssignmentOperation operation)
        {
            if (ContainsAdapter(operation.Value))
            {
                Report(
                    ViewEscape,
                    operation.Syntax,
                    AdapterName(operation.Value),
                    "an adapter assignment");
            }
            else if (IsViewDerived(operation.Value))
            {
                if (operation.Target is ILocalReferenceOperation local)
                {
                    _views.Add(local.Local);
                }
                else
                {
                    Report(
                        ViewEscape,
                        operation.Syntax,
                        ViewName(operation.Value),
                        "a nonlocal assignment");
                }
            }

            base.VisitSimpleAssignment(operation);
        }

        public override void VisitReturn(IReturnOperation operation)
        {
            if (ContainsAdapter(operation.ReturnedValue))
            {
                Report(
                    ViewEscape,
                    operation.Syntax,
                    AdapterName(operation.ReturnedValue),
                    "the callback return");
            }
            else if (IsViewDerived(operation.ReturnedValue))
            {
                Report(
                    ViewEscape,
                    operation.Syntax,
                    ViewName(operation.ReturnedValue),
                    "the callback return");
            }

            base.VisitReturn(operation);
        }

        public override void VisitArgument(IArgumentOperation operation)
        {
            if (IsViewDerived(operation.Value)
                && !_adapterArguments.Contains(operation.Syntax.Span)
                && operation.Parameter?.ScopedKind
                    == ScopedKind.None)
            {
                string destination = operation.Parent
                    is IInvocationOperation invocation
                    ? invocation.TargetMethod.ToDisplayString(
                        SymbolDisplayFormat.MinimallyQualifiedFormat)
                    : "an unscoped call";
                Report(
                    ViewEscape,
                    operation.Syntax,
                    ViewName(operation.Value),
                    destination);
            }
            else if (ContainsAdapter(operation.Value)
                && !IsScopedAdapterForward(operation))
            {
                Report(
                    ViewEscape,
                    operation.Syntax,
                    AdapterName(operation.Value),
                    "an unscoped adapter call");
            }

            base.VisitArgument(operation);
        }

        public override void VisitLocalReference(
            ILocalReferenceOperation operation)
        {
            if (_adapters.Contains(operation.Local)
                && !IsPermittedAdapterUse(operation))
            {
                Report(
                    ViewEscape,
                    operation.Syntax,
                    operation.Local.Name,
                    "an adapter escape");
            }

            base.VisitLocalReference(operation);
        }

        public override void VisitParameterReference(
            IParameterReferenceOperation operation)
        {
            if (IsTrackedParameter(operation.Parameter)
                && !IsPermittedDirectUse(operation))
            {
                Report(
                    InvalidAuthority,
                    operation.Syntax,
                    operation.Parameter.Name,
                    "an alias or helper");
            }

            base.VisitParameterReference(operation);
        }

        protected override bool TryReportCapture(
            SyntaxNode syntax,
            IOperation? body,
            string destination)
        {
            IOperation? captured = body?
                .DescendantsAndSelf()
                .FirstOrDefault(IsTrackedReference);
            if (captured is null)
            {
                return false;
            }

            Report(
                IsViewDerived(captured) ? ViewEscape : InvalidAuthority,
                syntax,
                ViewName(captured),
                destination);
            return true;
        }

        private bool IsPermittedDirectUse(
            IParameterReferenceOperation reference)
        {
            IOperation? parent = ParentSkippingConversions(reference);

            if (parent is IInvocationOperation invocation
                && ReferenceEquals(invocation.Instance, reference)
                && SymbolTable.IsWriter(
                    invocation.TargetMethod.ContainingType))
            {
                return invocation.TargetMethod.Name
                    is "AsSpan" or "Commit";
            }

            if (parent is IArgumentOperation argument)
            {
                return Symbols.IsScopedRefForward(
                    argument.Parameter,
                    SymbolTable.IsWriter);
            }

            return parent is IPropertyReferenceOperation property
                && ReferenceEquals(property.Instance, reference)
                && string.Equals(property.Property.Name, "Length", StringComparison.Ordinal) && SymbolTable.IsWriter(
                    property.Property.ContainingType);
        }

        private bool IsTrackedReference(IOperation operation) =>
            operation is IParameterReferenceOperation parameter
                && IsTrackedParameter(parameter.Parameter)
            || operation is ILocalReferenceOperation local
                && (_views.Contains(local.Local)
                    || _adapters.Contains(local.Local));

        private bool IsViewDerived(IOperation? operation) =>
            operation is not null
            && Symbols.IsViewLike(operation.Type)
            && operation.DescendantsAndSelf().Any(IsTrackedReference);

        private bool TryRegisterAdapter(
            IVariableDeclaratorOperation declaration,
            IOperation? value)
        {
            IOperation? current = value;
            while (current is IConversionOperation conversion
                && conversion.IsImplicit)
            {
                current = conversion.Operand;
            }

            if (current is not IObjectCreationOperation creation
                || creation.Type is not INamedTypeSymbol adapterType
                || !adapterType.IsRefLikeType
                || adapterType.DeclaringSyntaxReferences.Length != 1
                || creation.Constructor is not { } constructor
                // A synthesized or metadata constructor must fail closed.
#pragma warning disable CA1508
                || constructor.DeclaringSyntaxReferences.Length != 1
#pragma warning restore CA1508
                || !SymbolEqualityComparer.Default.Equals(
                    declaration.Symbol.Type,
                    adapterType))
            {
                return false;
            }

            IArgumentOperation[] viewArguments = creation.Arguments
                .Where(argument => IsViewDerived(argument.Value))
                .ToArray();
            if (viewArguments.Length != 1
                || viewArguments[0].Parameter is not { } viewParameter
                || !ValidateAdapterConstructor(
                    adapterType,
                    constructor,
                    viewParameter))
            {
                return false;
            }

            _adapterArguments.Add(viewArguments[0].Syntax.Span);
            return true;
        }

        private bool ValidateAdapterConstructor(
            INamedTypeSymbol adapterType,
            IMethodSymbol constructor,
            IParameterSymbol viewParameter)
        {
            IFieldSymbol[] viewFields = adapterType.GetMembers()
                .OfType<IFieldSymbol>()
                .Where(field =>
                    !field.IsStatic
                    && Symbols.IsViewLike(field.Type))
                .ToArray();
            if (viewFields.Length != 1
                || !SymbolEqualityComparer.Default.Equals(
                    viewFields[0].Type,
                    viewParameter.Type))
            {
                return false;
            }

            SyntaxNode syntax = constructor
                .DeclaringSyntaxReferences[0]
                .GetSyntax();
            SyntaxNode? body = syntax is ConstructorDeclarationSyntax declaration
                ? (SyntaxNode?)declaration.Body
                    ?? declaration.ExpressionBody?.Expression
                : null;
            if (body is null)
            {
                return false;
            }

            SemanticModel model = SymbolTable.Compilation.GetSemanticModel(
                body.SyntaxTree);
            if (model.GetOperation(body) is not { } operation)
            {
                return false;
            }

            AdapterConstructorWalker walker = new(
                adapterType,
                viewParameter,
                viewFields[0]);
            walker.Visit(operation);
            return walker.IsValid
                && ValidateAdapterMembers(
                    adapterType,
                    viewFields[0]);
        }

        private bool ValidateAdapterMembers(
            INamedTypeSymbol adapterType,
            IFieldSymbol viewField)
        {
            foreach (IMethodSymbol method in adapterType.GetMembers()
                .OfType<IMethodSymbol>()
                .Where(method =>
                    !method.IsStatic
                    && !method.IsImplicitlyDeclared
                    && method.MethodKind
                        is not MethodKind.Constructor
                        and not MethodKind.StaticConstructor))
            {
                if (method.IsAsync
                    || method.ReturnsByRef
                    || method.ReturnsByRefReadonly
                    || Symbols.IsViewLike(method.ReturnType)
                    || SymbolEqualityComparer.Default.Equals(
                        method.ReturnType,
                        adapterType)
                    || method.DeclaringSyntaxReferences.Length != 1)
                {
                    return false;
                }

                SyntaxNode syntax = method.DeclaringSyntaxReferences[0]
                    .GetSyntax();
                if (AnalyzerSharedHelpers.HasDirectYield(syntax)
                    || syntax.DescendantNodes().Any(node =>
                        node is PointerTypeSyntax
                            or FixedStatementSyntax
                            or UnsafeStatementSyntax))
                {
                    return false;
                }

                SyntaxNode? body = syntax switch
                {
                    BaseMethodDeclarationSyntax declaration =>
                        (SyntaxNode?)declaration.Body
                            ?? declaration.ExpressionBody?.Expression,
                    AccessorDeclarationSyntax accessor =>
                        (SyntaxNode?)accessor.Body
                            ?? accessor.ExpressionBody?.Expression,
                    _ => null
                };
                if (body is null)
                {
                    return false;
                }

                SemanticModel model = SymbolTable.Compilation.GetSemanticModel(
                    body.SyntaxTree);
                if (model.GetOperation(body) is not { } operation)
                {
                    return false;
                }

                AdapterMemberWalker walker = new(
                    SymbolTable,
                    viewField);
                walker.Visit(operation);
                if (!walker.IsValid)
                {
                    return false;
                }
            }

            return true;
        }

        private bool IsScopedAdapterForward(
            IArgumentOperation argument)
        {
            ILocalReferenceOperation? adapter = argument.Value
                .DescendantsAndSelf()
                .OfType<ILocalReferenceOperation>()
                .FirstOrDefault(reference =>
                    _adapters.Contains(reference.Local));
            return adapter is not null
                && Symbols.IsScopedAdapterForward(
                    argument.Parameter,
                    adapter.Local.Type);
        }

        private bool IsPermittedAdapterUse(
            ILocalReferenceOperation reference)
        {
            IOperation? parent = ParentSkippingConversions(reference);

            if (parent is IArgumentOperation argument)
            {
                return IsScopedAdapterForward(argument);
            }

            if (parent is IFieldReferenceOperation field
                && ReferenceEquals(field.Instance, reference)
                || parent is IPropertyReferenceOperation property
                && ReferenceEquals(property.Instance, reference))
            {
                return true;
            }

            return parent is IInvocationOperation invocation
                && ReferenceEquals(invocation.Instance, reference)
                && invocation.TargetMethod.DeclaringSyntaxReferences.Length == 1
                && SymbolEqualityComparer.Default.Equals(
                    invocation.TargetMethod.ContainingType,
                    reference.Local.Type);
        }

        private bool ContainsAdapter(IOperation? operation) =>
            operation?.DescendantsAndSelf().Any(item =>
                item is ILocalReferenceOperation local
                && _adapters.Contains(local.Local)) == true;

        private string AdapterName(IOperation? operation) =>
            operation?.DescendantsAndSelf()
                .OfType<ILocalReferenceOperation>()
                .FirstOrDefault(reference =>
                    _adapters.Contains(reference.Local))?
                .Local.Name
            ?? "adapter";

        private string ViewName(IOperation? operation)
        {
            ILocalReferenceOperation? local = operation?
                .DescendantsAndSelf()
                .OfType<ILocalReferenceOperation>()
                .FirstOrDefault(reference =>
                    _views.Contains(reference.Local));
            return local is not null
                ? local.Local.Name
                : ParameterName(operation);
        }
    }

    private sealed class AdapterConstructorWalker : OperationWalker
    {
        private readonly INamedTypeSymbol _adapterType;
        private readonly IParameterSymbol _viewParameter;
        private readonly IFieldSymbol _viewField;
        private int _validAssignments;

        internal AdapterConstructorWalker(
            INamedTypeSymbol adapterType,
            IParameterSymbol viewParameter,
            IFieldSymbol viewField)
        {
            _adapterType = adapterType;
            _viewParameter = viewParameter;
            _viewField = viewField;
        }

        internal bool IsValid => _validAssignments == 1;

        public override void VisitParameterReference(
            IParameterReferenceOperation operation)
        {
            if (!SymbolEqualityComparer.Default.Equals(
                    operation.Parameter,
                    _viewParameter))
            {
                base.VisitParameterReference(operation);
                return;
            }

            IOperation? parent = ParentSkippingConversions(operation);

            if (parent is ISimpleAssignmentOperation assignment
                && ReferenceEquals(
                    UnwrapValue(assignment.Value),
                    operation)
                && assignment.Target is IFieldReferenceOperation field
                && SymbolEqualityComparer.Default.Equals(
                    field.Field,
                    _viewField)
                && field.Instance is IInstanceReferenceOperation instance
                && SymbolEqualityComparer.Default.Equals(
                    instance.Type,
                    _adapterType))
            {
                _validAssignments++;
                return;
            }

            _validAssignments = int.MinValue;
        }

        private static IOperation UnwrapValue(IOperation value)
        {
            IOperation current = value;
            while (current is IConversionOperation conversion
                && conversion.IsImplicit)
            {
                current = conversion.Operand;
            }

            return current;
        }
    }

    private sealed class AdapterMemberWalker : OperationWalker
    {
        private readonly Symbols _symbols;
        private readonly IFieldSymbol _viewField;
        private readonly HashSet<ILocalSymbol> _views =
            new(SymbolEqualityComparer.Default);

        internal AdapterMemberWalker(
            Symbols symbols,
            IFieldSymbol viewField)
        {
            _symbols = symbols;
            _viewField = viewField;
        }

        internal bool IsValid { get; private set; } = true;

        public override void VisitVariableDeclarator(
            IVariableDeclaratorOperation operation)
        {
            if (IsDerived(operation.Initializer?.Value))
            {
                _views.Add(operation.Symbol);
            }

            base.VisitVariableDeclarator(operation);
        }

        public override void VisitSimpleAssignment(
            ISimpleAssignmentOperation operation)
        {
            if (IsDerived(operation.Value))
            {
                if (operation.Target is ILocalReferenceOperation local)
                {
                    _views.Add(local.Local);
                }
                else
                {
                    IsValid = false;
                }
            }

            base.VisitSimpleAssignment(operation);
        }

        public override void VisitReturn(IReturnOperation operation)
        {
            if (IsDerived(operation.ReturnedValue))
            {
                IsValid = false;
            }

            base.VisitReturn(operation);
        }

        public override void VisitArgument(IArgumentOperation operation)
        {
            if (IsDerived(operation.Value)
                && operation.Parameter?.ScopedKind == ScopedKind.None
                && !_symbols.IsMemoryMarshalWriteDestination(operation))
            {
                IsValid = false;
            }

            base.VisitArgument(operation);
        }

        public override void VisitConversion(
            IConversionOperation operation)
        {
            if (IsDerived(operation.Operand)
                && !Symbols.IsViewLike(operation.Type))
            {
                IsValid = false;
            }

            base.VisitConversion(operation);
        }

        public override void VisitAnonymousFunction(
            IAnonymousFunctionOperation operation)
        {
            if (ContainsTrackedReference(operation.Body))
            {
                IsValid = false;
                return;
            }

            base.VisitAnonymousFunction(operation);
        }

        public override void VisitLocalFunction(
            ILocalFunctionOperation operation)
        {
            if (operation.Body is { } body
                && ContainsTrackedReference(body))
            {
                IsValid = false;
                return;
            }

            base.VisitLocalFunction(operation);
        }

        private bool IsDerived(IOperation? operation)
        {
            if (operation is null
                || !Symbols.IsViewLike(operation.Type))
            {
                return false;
            }

            return ContainsTrackedReference(operation);
        }

        private bool ContainsTrackedReference(IOperation operation) =>
            operation.DescendantsAndSelf().Any(item =>
                item is IFieldReferenceOperation field
                    && SymbolEqualityComparer.Default.Equals(
                        field.Field,
                        _viewField)
                || item is ILocalReferenceOperation local
                    && _views.Contains(local.Local));
    }

    private sealed class StateUsageWalker(
        Symbols symbols,
        IParameterSymbol[] states,
        Action<Diagnostic> report)
        : AuthorityWalkerBase(
            symbols,
            // Copying a primitive or enum state value carries no native
            // authority, so reading it is not an alias or an escape.
            states.Where(static state => !IsPlainValueType(state.Type)).ToArray(),
            "state",
            report)
    {
        private static bool IsPlainValueType(ITypeSymbol type) =>
            type.TypeKind == TypeKind.Enum
            || type.SpecialType is >= SpecialType.System_Boolean
                and <= SpecialType.System_Double
            || type.SpecialType is SpecialType.System_IntPtr
                or SpecialType.System_UIntPtr;

        internal override void ReportExpressionReturn(IOperation operation)
        {
            if (ContainsParameter(operation))
            {
                Report(
                    StateEscape,
                    operation.Syntax,
                    ParameterName(operation),
                    "the helper return");
            }
        }

        public override void VisitParameterReference(
            IParameterReferenceOperation operation)
        {
            if (IsTrackedParameter(operation.Parameter)
                && !IsPermittedUse(operation))
            {
                Report(
                    InvalidStateAuthority,
                    operation.Syntax,
                    operation.Parameter.Name,
                    "an alias or unscoped operation");
            }

            base.VisitParameterReference(operation);
        }

        public override void VisitVariableDeclarator(
            IVariableDeclaratorOperation operation)
        {
            if (IsDirectStateValue(operation.Initializer?.Value))
            {
                Report(
                    StateEscape,
                    operation.Syntax,
                    ParameterName(operation.Initializer?.Value),
                    "a local alias");
            }

            base.VisitVariableDeclarator(operation);
        }

        public override void VisitSimpleAssignment(
            ISimpleAssignmentOperation operation)
        {
            if (IsDirectStateValue(operation.Value))
            {
                Report(
                    StateEscape,
                    operation.Syntax,
                    ParameterName(operation.Value),
                    "an assignment");
            }

            base.VisitSimpleAssignment(operation);
        }

        public override void VisitReturn(IReturnOperation operation)
        {
            if (ContainsParameter(operation.ReturnedValue))
            {
                Report(
                    StateEscape,
                    operation.Syntax,
                    ParameterName(operation.ReturnedValue),
                    "the callback return");
            }

            base.VisitReturn(operation);
        }

        public override void VisitArgument(IArgumentOperation operation)
        {
            if (IsDirectStateValue(operation.Value))
            {
                IParameterReferenceOperation reference = operation.Value
                    .DescendantsAndSelf()
                    .OfType<IParameterReferenceOperation>()
                    .First(item => IsTrackedParameter(item.Parameter));
                if (!Symbols.IsScopedInForward(
                        operation.Parameter,
                        reference.Parameter.Type)
                    && !SymbolTable.IsStateBoundaryForward(
                        operation,
                        reference.Parameter.Type))
                {
                    Report(
                        StateEscape,
                        operation.Syntax,
                        reference.Parameter.Name,
                        "an unscoped call");
                }
            }
            else if (ContainsParameter(operation.Value)
                && operation.Value.Type?.IsRefLikeType == true
                && operation.Parameter?.ScopedKind
                    == ScopedKind.None)
            {
                Report(
                    StateEscape,
                    operation.Syntax,
                    ParameterName(operation.Value),
                    "an unscoped derived view");
            }

            base.VisitArgument(operation);
        }

        protected override bool TryReportCapture(
            SyntaxNode syntax,
            IOperation? body,
            string destination) =>
            TryReportParameterCapture(StateEscape, syntax, body, destination);

        private bool IsPermittedUse(
            IParameterReferenceOperation reference)
        {
            IOperation? parent = ParentSkippingConversions(reference);

            if (parent is IFieldReferenceOperation field
                && ReferenceEquals(field.Instance, reference)
                || parent is IPropertyReferenceOperation property
                && ReferenceEquals(property.Instance, reference)
                || parent is IArrayElementReferenceOperation array
                && ReferenceEquals(array.ArrayReference, reference))
            {
                return true;
            }

            return parent is IArgumentOperation argument
                && (Symbols.IsScopedInForward(
                        argument.Parameter,
                        reference.Parameter.Type)
                    || SymbolTable.IsStateBoundaryForward(
                        argument,
                        reference.Parameter.Type));
        }

        private bool IsDirectStateValue(IOperation? operation)
        {
            IOperation? current = operation;
            while (current is IConversionOperation conversion
                && conversion.OperatorMethod is null
                && conversion.Conversion.IsIdentity
                || current is IParenthesizedOperation)
            {
                current = current switch
                {
                    IConversionOperation item => item.Operand,
                    IParenthesizedOperation item => item.Operand,
                    _ => current
                };
            }

            return current is IParameterReferenceOperation reference
                && IsTrackedParameter(reference.Parameter);
        }
    }

    private sealed class BorrowUsageWalker(
        Symbols symbols,
        IParameterSymbol[] borrows,
        Action<Diagnostic> report)
        : AuthorityWalkerBase(symbols, borrows, "borrow", report)
    {
        internal override void ReportExpressionReturn(IOperation operation)
        {
            if (ContainsParameter(operation))
            {
                Report(
                    BorrowEscape,
                    operation.Syntax,
                    ParameterName(operation),
                    "the helper return");
            }
        }

        public override void VisitParameterReference(
            IParameterReferenceOperation operation)
        {
            if (IsTrackedParameter(operation.Parameter)
                && !IsPermittedUse(operation))
            {
                Report(
                    InvalidBorrowAuthority,
                    operation.Syntax,
                    operation.Parameter.Name,
                    "an alias or unscoped helper");
            }

            base.VisitParameterReference(operation);
        }

        public override void VisitReturn(IReturnOperation operation)
        {
            if (ContainsParameter(operation.ReturnedValue))
            {
                Report(
                    BorrowEscape,
                    operation.Syntax,
                    ParameterName(operation.ReturnedValue),
                    "the callback return");
            }

            base.VisitReturn(operation);
        }

        public override void VisitSimpleAssignment(
            ISimpleAssignmentOperation operation)
        {
            if (ContainsParameter(operation.Value))
            {
                Report(
                    BorrowEscape,
                    operation.Syntax,
                    ParameterName(operation.Value),
                    "an assignment");
            }

            base.VisitSimpleAssignment(operation);
        }

        public override void VisitInvocation(
            IInvocationOperation operation)
        {
            if (SymbolTable.IsBuilder(operation.Instance?.Type))
            {
                Report(
                    InvalidBorrowAuthority,
                    operation.Syntax,
                    Parameters[0].Name,
                    "owner use during an active borrow");
            }

            base.VisitInvocation(operation);
        }

        public override void VisitPropertyReference(
            IPropertyReferenceOperation operation)
        {
            if (SymbolTable.IsBuilder(operation.Instance?.Type))
            {
                Report(
                    InvalidBorrowAuthority,
                    operation.Syntax,
                    Parameters[0].Name,
                    "owner use during an active borrow");
            }

            base.VisitPropertyReference(operation);
        }

        protected override bool TryReportCapture(
            SyntaxNode syntax,
            IOperation? body,
            string destination) =>
            TryReportParameterCapture(BorrowEscape, syntax, body, destination);

        private bool IsPermittedUse(
            IParameterReferenceOperation reference)
        {
            IOperation? parent = ParentSkippingConversions(reference);

            if (parent is IInvocationOperation invocation
                && ReferenceEquals(invocation.Instance, reference)
                && SymbolTable.IsBorrow(
                    invocation.TargetMethod.ContainingType))
            {
                return true;
            }

            if (parent is IPropertyReferenceOperation property
                && ReferenceEquals(property.Instance, reference)
                && SymbolTable.IsBorrow(
                    property.Property.ContainingType))
            {
                return true;
            }

            return parent is IArgumentOperation argument
                && Symbols.IsScopedRefForward(
                    argument.Parameter,
                    SymbolTable.IsBorrow);
        }
    }
}
