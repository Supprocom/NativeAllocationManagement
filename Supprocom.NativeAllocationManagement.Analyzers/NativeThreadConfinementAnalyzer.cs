using System.Collections.Concurrent;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Supprocom.NativeAllocationManagement.Analyzers;

/// <summary>[wording: NativeThreadConfinementAnalyzer summary]</summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class NativeThreadConfinementAnalyzer : DiagnosticAnalyzer
{
    private const string Category = "Supprocom.NativeAllocationManagement";

    // How the compiler opens the name of a field that it generates for a source name.
    private const string GeneratedNameOpening = "<";

    // The position of a local without a declaration in source: every suspension comes after it.
    private const int BeforeAllSource = 0;

    private static readonly DiagnosticDescriptor HolderMustBeMarked = new(
        "NAM1058",
        "Thread-confined owner holder must be sealed and marked [NativeThreadConfined]",
        "Type '{0}' holds thread-confined member '{1}' and must be sealed with [NativeThreadConfined] and readonly fields",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Types holding thread-confined native owners or holders must be sealed, marked [NativeThreadConfined], and store them in readonly fields.",
        helpLinkUri: "https://github.com/Supprocom/NativeAllocationManagement/blob/main/docs/diagnostics/NAM1058.md",
        customTags: WellKnownDiagnosticTags.Telemetry);

    private static readonly DiagnosticDescriptor CaptureOrSuspension = new(
        "NAM1059",
        "Thread-confined value cannot be captured or used across suspension",
        "Thread-confined value '{0}' cannot be captured by a delegate or used across await or yield",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Thread-confined owners and [NativeThreadConfined] holders cannot be captured by delegates or method groups, or cross await or yield boundaries.",
        helpLinkUri: "https://github.com/Supprocom/NativeAllocationManagement/blob/main/docs/diagnostics/NAM1059.md",
        customTags: WellKnownDiagnosticTags.Telemetry);

    private static readonly DiagnosticDescriptor EscapeOrConversion = new(
        "NAM1060",
        "Thread-confined value cannot escape or be converted",
        "Thread-confined value '{0}' cannot escape, be boxed or converted, or be stored in a generic, array, collection, or tuple",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Thread-confined owners and [NativeThreadConfined] holders cannot be returned, aliased, boxed, converted to interfaces/base types/object/dynamic, passed by ref/out, or used as array, tuple, or generic elements.",
        helpLinkUri: "https://github.com/Supprocom/NativeAllocationManagement/blob/main/docs/diagnostics/NAM1060.md",
        customTags: WellKnownDiagnosticTags.Telemetry);

    private static readonly DiagnosticDescriptor StaticOrFinalizer = new(
        "NAM1061",
        "Thread-confined type cannot be static or used in a finalizer",
        "Thread-confined type '{0}' cannot be stored in static member '{1}' or used in a finalizer",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Thread-confined owners and [NativeThreadConfined] holders cannot be stored in static or [ThreadStatic] fields or properties, or referenced in finalizers.",
        helpLinkUri: "https://github.com/Supprocom/NativeAllocationManagement/blob/main/docs/diagnostics/NAM1061.md",
        customTags: WellKnownDiagnosticTags.Telemetry);

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        ImmutableArray.Create(HolderMustBeMarked, CaptureOrSuspension, EscapeOrConversion, StaticOrFinalizer);

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        if (context is null)
        {
            throw new ArgumentNullException(nameof(context));
        }

        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationStartAction(static startContext =>
        {
            Symbols symbols = new(startContext.Compilation);
            if (!symbols.IsAvailable)
            {
                return;
            }

            startContext.RegisterSymbolAction(ctx => AnalyzeNamedType(ctx, symbols), SymbolKind.NamedType);
            startContext.RegisterSymbolAction(ctx => AnalyzeMethodDeclaration(ctx, symbols), SymbolKind.Method);
            startContext.RegisterOperationBlockAction(ctx => AnalyzeOperationBlocks(ctx, symbols));
        });
    }

    private static void AnalyzeNamedType(SymbolAnalysisContext context, Symbols symbols)
    {
        INamedTypeSymbol type = (INamedTypeSymbol)context.Symbol;
        if (symbols.IsRuntimeAssembly(type.ContainingAssembly))
        {
            return;
        }

        bool hasAttr = symbols.HasConfinedAttribute(type);
        if (hasAttr && !type.IsValueType && !type.IsSealed)
        {
            Location loc = type.Locations.FirstOrDefault() ?? Location.None;
            context.ReportDiagnostic(Diagnostic.Create(HolderMustBeMarked, loc, type.Name, type.Name));
        }

        IFieldSymbol? firstConfinedField = null;
        foreach (IFieldSymbol field in type.GetMembers().OfType<IFieldSymbol>())
        {
            if (field.IsStatic)
            {
                if (symbols.IsOwnerOrHolder(field.Type))
                {
                    ISymbol reportedMember = (ISymbol?)field.AssociatedSymbol ?? field;
                    Location loc = reportedMember.Locations.FirstOrDefault() ?? field.Locations.FirstOrDefault() ?? Location.None;
                    context.ReportDiagnostic(Diagnostic.Create(StaticOrFinalizer, loc, UnwrapNullable(field.Type).Name, reportedMember.Name));
                }

                CheckConstructedTypeArguments(context.ReportDiagnostic, field.Type, ((ISymbol?)field.AssociatedSymbol ?? field).Locations.FirstOrDefault(), symbols);
                continue;
            }

            CheckConstructedTypeArguments(context.ReportDiagnostic, field.Type, ((ISymbol?)field.AssociatedSymbol ?? field).Locations.FirstOrDefault(), symbols);

            if (symbols.IsOwnerOrHolder(field.Type))
            {
                firstConfinedField ??= field;
                if (!type.IsRefLikeType && (!field.IsReadOnly || IsPrimaryConstructorCaptureField(field)))
                {
                    ISymbol reportedMember = (ISymbol?)field.AssociatedSymbol ?? field;
                    Location loc = reportedMember.Locations.FirstOrDefault() ?? type.Locations.FirstOrDefault() ?? Location.None;
                    string memberName = CleanMemberName(reportedMember.Name);
                    context.ReportDiagnostic(Diagnostic.Create(HolderMustBeMarked, loc, type.Name, memberName));
                }
            }
        }

        if (firstConfinedField is not null && !type.IsRefLikeType)
        {
            bool sealedOk = type.IsValueType || type.IsSealed;
            if (!sealedOk || !hasAttr)
            {
                Location loc = type.Locations.FirstOrDefault() ?? Location.None;
                ISymbol reportedField = (ISymbol?)firstConfinedField.AssociatedSymbol ?? firstConfinedField;
                context.ReportDiagnostic(Diagnostic.Create(HolderMustBeMarked, loc, type.Name, CleanMemberName(reportedField.Name)));
            }
        }
    }

    private static void AnalyzeMethodDeclaration(SymbolAnalysisContext context, Symbols symbols)
    {
        IMethodSymbol method = (IMethodSymbol)context.Symbol;
        if (symbols.IsRuntimeAssembly(method.ContainingAssembly))
        {
            return;
        }

        if (method.MethodKind == MethodKind.Destructor && symbols.IsConfinedHolder(method.ContainingType))
        {
            Location loc = method.Locations.FirstOrDefault() ?? method.ContainingType.Locations.FirstOrDefault() ?? Location.None;
            context.ReportDiagnostic(Diagnostic.Create(StaticOrFinalizer, loc, method.ContainingType.Name, "~" + method.ContainingType.Name));
            return;
        }

        if (method.IsImplicitlyDeclared)
        {
            return;
        }

        Location methodLoc = method.Locations.FirstOrDefault() ?? Location.None;
        if (!method.ReturnsVoid)
        {
            if (symbols.IsConfinedHolder(method.ReturnType))
            {
                context.ReportDiagnostic(Diagnostic.Create(EscapeOrConversion, methodLoc, UnwrapNullable(method.ReturnType).Name));
            }
            else
            {
                CheckConstructedTypeArguments(context.ReportDiagnostic, method.ReturnType, methodLoc, symbols);
            }
        }

        bool isIteratorSyntax = IsIteratorMethodSyntax(method, context.CancellationToken);
        bool isAsyncOrIterator = method.IsAsync || isIteratorSyntax;

        if (isAsyncOrIterator && !method.IsStatic && symbols.IsConfinedHolder(method.ContainingType))
        {
            context.ReportDiagnostic(Diagnostic.Create(CaptureOrSuspension, methodLoc, "this"));
        }

        foreach (IParameterSymbol param in method.Parameters)
        {
            Location paramLoc = param.Locations.FirstOrDefault() ?? methodLoc;
            if (symbols.IsOwnerOrHolder(param.Type))
            {
                ITypeSymbol unwrapped = UnwrapNullable(param.Type);
                if (!unwrapped.IsRefLikeType && param.RefKind is RefKind.Ref or RefKind.Out)
                {
                    context.ReportDiagnostic(Diagnostic.Create(EscapeOrConversion, paramLoc, param.Name));
                }

                if (isAsyncOrIterator)
                {
                    context.ReportDiagnostic(Diagnostic.Create(CaptureOrSuspension, paramLoc, param.Name));
                }
            }
            else
            {
                CheckConstructedTypeArguments(context.ReportDiagnostic, param.Type, paramLoc, symbols);
            }
        }
    }

    private static void AnalyzeOperationBlocks(OperationBlockAnalysisContext context, Symbols symbols)
    {
        if (symbols.IsRuntimeAssembly(context.OwningSymbol.ContainingAssembly))
        {
            return;
        }

        IMethodSymbol? method = context.OwningSymbol as IMethodSymbol;
        bool inFinalizer = method?.MethodKind == MethodKind.Destructor;
        bool inHolderInstance = !context.OwningSymbol.IsStatic && symbols.IsConfinedHolder(context.OwningSymbol.ContainingType);
        HashSet<IMethodSymbol> delegateConvertedLocalFunctions = new(SymbolEqualityComparer.Default);

        foreach (IOperation root in context.OperationBlocks)
        {
            foreach (IMethodReferenceOperation mref in root.DescendantsAndSelf().OfType<IMethodReferenceOperation>())
            {
                if (mref.Method.MethodKind == MethodKind.LocalFunction)
                {
                    delegateConvertedLocalFunctions.Add(mref.Method.OriginalDefinition);
                }
            }
        }

        foreach (IOperation root in context.OperationBlocks)
        {
            AnalyzeSuspensionAcrossScope(context.ReportDiagnostic, root, method, inHolderInstance, symbols);

            foreach (IOperation op in root.DescendantsAndSelf())
            {
                if (inFinalizer)
                {
                    if (op is IInstanceReferenceOperation && inHolderInstance)
                    {
                        continue;
                    }

                    if (op.Type is not null && symbols.IsOwnerOrHolder(op.Type))
                    {
                        context.ReportDiagnostic(Diagnostic.Create(
                            StaticOrFinalizer,
                            op.Syntax.GetLocation(),
                            UnwrapNullable(op.Type).Name,
                            "~" + context.OwningSymbol.ContainingType.Name));
                        continue;
                    }
                }

                if (op is IVariableDeclaratorOperation declarator)
                {
                    CheckConstructedTypeArguments(context.ReportDiagnostic, declarator.Symbol.Type, declarator.Syntax.GetLocation(), symbols);
                    if (declarator.Initializer?.Value is IOperation initVal && IsCopyOfExistingHolder(initVal, symbols))
                    {
                        context.ReportDiagnostic(Diagnostic.Create(EscapeOrConversion, initVal.Syntax.GetLocation(), initVal.Syntax.ToString()));
                    }
                }

                if (op is ISimpleAssignmentOperation assignment && IsCopyOfExistingHolder(assignment.Value, symbols))
                {
                    bool allowedCtorFieldInit = method?.MethodKind == MethodKind.Constructor
                        && inHolderInstance
                        && assignment.Target is IFieldReferenceOperation fTarget
                        && SymbolEqualityComparer.Default.Equals(fTarget.Field.ContainingType, method.ContainingType)
                        && UnwrapImplicit(assignment.Value) is IObjectCreationOperation;
                    if (!allowedCtorFieldInit && symbols.IsConfinedHolder(assignment.Target.Type))
                    {
                        context.ReportDiagnostic(Diagnostic.Create(EscapeOrConversion, assignment.Value.Syntax.GetLocation(), assignment.Value.Syntax.ToString()));
                    }
                }

                if (op is IArrayCreationOperation arrayCreation && arrayCreation.Type is IArrayTypeSymbol arrType && symbols.IsOwnerOrHolder(arrType.ElementType))
                {
                    context.ReportDiagnostic(Diagnostic.Create(EscapeOrConversion, op.Syntax.GetLocation(), UnwrapNullable(arrType.ElementType).Name));
                }

                if (op is ITupleOperation tupleOp)
                {
                    foreach (IOperation element in tupleOp.Elements)
                    {
                        if (element.Type is not null && symbols.IsOwnerOrHolder(element.Type))
                        {
                            context.ReportDiagnostic(Diagnostic.Create(EscapeOrConversion, element.Syntax.GetLocation(), element.Syntax.ToString()));
                        }
                    }
                }

                if (op is IObjectCreationOperation objCreation && objCreation.Type is INamedTypeSymbol createdNamed)
                {
                    CheckNamedTypeArguments(context.ReportDiagnostic, createdNamed, op.Syntax.GetLocation(), symbols);
                }

                if (op is IConversionOperation conv && conv.Operand.Type is not null && conv.Type is not null)
                {
                    if (conv.Conversion.Exists
                        && conv.Type.TypeKind != TypeKind.Error
                        && conv.Operand.Type.TypeKind != TypeKind.Error
                        && symbols.IsOwnerOrHolder(conv.Operand.Type)
                        && !SymbolEqualityComparer.Default.Equals(UnwrapNullable(conv.Operand.Type), UnwrapNullable(conv.Type))
                        && !IsImplicitUsingDisposableConversion(conv))
                    {
                        context.ReportDiagnostic(Diagnostic.Create(EscapeOrConversion, conv.Syntax.GetLocation(), UnwrapNullable(conv.Operand.Type).Name));
                    }
                }

                if (op is IReturnOperation retOp && retOp.ReturnedValue is { Type: not null } retVal
                    && retOp.Kind == OperationKind.Return
                    && symbols.IsConfinedHolder(retVal.Type))
                {
                    context.ReportDiagnostic(Diagnostic.Create(EscapeOrConversion, retVal.Syntax.GetLocation(), retVal.Syntax.ToString()));
                }

                if (op is IMethodReferenceOperation mref)
                {
                    if (mref.Instance is { Type: not null } inst && symbols.IsOwnerOrHolder(inst.Type))
                    {
                        string targetName = inst is IInstanceReferenceOperation ? "this" : inst.Syntax.ToString();
                        context.ReportDiagnostic(Diagnostic.Create(CaptureOrSuspension, mref.Syntax.GetLocation(), targetName));
                    }

                    CheckMethodTypeArguments(context.ReportDiagnostic, mref.Method, mref.Syntax.GetLocation(), symbols);
                }

                if (op is IAnonymousFunctionOperation anonFn)
                {
                    AnalyzeCapturedReferences(context.ReportDiagnostic, anonFn, anonFn.Symbol, inHolderInstance, symbols);
                }
                else if (op is ILocalFunctionOperation localFn)
                {
                    bool localFnIsAsyncOrIterator = localFn.Symbol.IsAsync || ContainsYield(localFn);
                    if (localFnIsAsyncOrIterator || delegateConvertedLocalFunctions.Contains(localFn.Symbol.OriginalDefinition))
                    {
                        AnalyzeCapturedReferences(context.ReportDiagnostic, localFn, localFn.Symbol, inHolderInstance, symbols);
                    }
                }

                if (op is IInvocationOperation inv)
                {
                    CheckMethodTypeArguments(context.ReportDiagnostic, inv.TargetMethod, inv.Syntax.GetLocation(), symbols);
                    if (inv.TargetMethod.ContainingType is INamedTypeSymbol targetContaining)
                    {
                        CheckNamedTypeArguments(context.ReportDiagnostic, targetContaining, inv.Syntax.GetLocation(), symbols);
                    }

                    foreach (IArgumentOperation arg in inv.Arguments)
                    {
                        ITypeSymbol? argType = arg.Value.Type;
                        if (argType is null || !symbols.IsOwnerOrHolder(argType))
                        {
                            continue;
                        }

                        ITypeSymbol unwrappedArg = UnwrapNullable(argType);
                        RefKind refKind = arg.Parameter?.RefKind ?? RefKind.None;
                        if (!unwrappedArg.IsRefLikeType && refKind is RefKind.Ref or RefKind.Out)
                        {
                            context.ReportDiagnostic(Diagnostic.Create(EscapeOrConversion, arg.Syntax.GetLocation(), arg.Value.Syntax.ToString()));
                            continue;
                        }

                        if (symbols.IsConfinedHolder(unwrappedArg))
                        {
                            bool sameCompilationNonVirtual = SymbolEqualityComparer.Default.Equals(inv.TargetMethod.ContainingAssembly, symbols.CompilationAssembly)
                                && !inv.TargetMethod.IsVirtual
                                && !inv.TargetMethod.IsAbstract
                                && inv.TargetMethod.MethodKind != MethodKind.DelegateInvoke;
                            if (!sameCompilationNonVirtual || (unwrappedArg.IsValueType && refKind != RefKind.In))
                            {
                                context.ReportDiagnostic(Diagnostic.Create(EscapeOrConversion, arg.Syntax.GetLocation(), arg.Value.Syntax.ToString()));
                            }
                        }
                    }
                }
            }
        }
    }

    private static void AnalyzeCapturedReferences(
        Action<Diagnostic> report,
        IOperation functionOperation,
        IMethodSymbol functionSymbol,
        bool outerInHolderInstance,
        Symbols symbols)
    {
        bool reportedThis = false;
        HashSet<ISymbol> reportedSymbols = new(SymbolEqualityComparer.Default);
        foreach (IOperation inner in functionOperation.Descendants())
        {
            if (inner is IInstanceReferenceOperation inst && outerInHolderInstance && symbols.IsConfinedHolder(inst.Type))
            {
                if (!reportedThis)
                {
                    reportedThis = true;
                    report(Diagnostic.Create(CaptureOrSuspension, inner.Syntax.GetLocation(), "this"));
                }

                continue;
            }

            if (inner is ILocalReferenceOperation lref
                && symbols.IsOwnerOrHolder(lref.Local.Type)
                && !IsOwnedByFunctionOrNested(lref.Local.ContainingSymbol, functionSymbol)
                && reportedSymbols.Add(lref.Local))
            {
                report(Diagnostic.Create(CaptureOrSuspension, inner.Syntax.GetLocation(), lref.Local.Name));
            }
            else if (inner is IParameterReferenceOperation pref
                && symbols.IsOwnerOrHolder(pref.Parameter.Type)
                && !IsOwnedByFunctionOrNested(pref.Parameter.ContainingSymbol, functionSymbol)
                && reportedSymbols.Add(pref.Parameter))
            {
                report(Diagnostic.Create(CaptureOrSuspension, inner.Syntax.GetLocation(), pref.Parameter.Name));
            }
        }
    }

    private static void AnalyzeSuspensionAcrossScope(
        Action<Diagnostic> report,
        IOperation root,
        IMethodSymbol? outerMethod,
        bool outerInHolderInstance,
        Symbols symbols)
    {
        AnalyzeSuspensionScopeCore(report, root, outerMethod is { IsAsync: true } || ContainsYieldDirect(root), outerInHolderInstance, symbols);
        foreach (IOperation nested in root.Descendants())
        {
            if (nested is IAnonymousFunctionOperation anon)
            {
                AnalyzeSuspensionScopeCore(report, anon.Body, anon.Symbol.IsAsync || ContainsYieldDirect(anon.Body), inHolderInstance: false, symbols);
            }
            else if (nested is ILocalFunctionOperation localFn && localFn.Body is not null)
            {
                AnalyzeSuspensionScopeCore(report, localFn.Body, localFn.Symbol.IsAsync || ContainsYieldDirect(localFn.Body), inHolderInstance: false, symbols);
            }
        }
    }

    private static void AnalyzeSuspensionScopeCore(
        Action<Diagnostic> report,
        IOperation? scopeRoot,
        bool isAsyncOrIterator,
        bool inHolderInstance,
        Symbols symbols)
    {
        if (scopeRoot is null || !isAsyncOrIterator)
        {
            return;
        }

        List<IOperation> suspensions = [];
        foreach (IOperation op in EnumerateSameFunctionOperations(scopeRoot))
        {
            if (IsSuspension(op))
            {
                suspensions.Add(op);
            }
        }

        if (suspensions.Count == 0)
        {
            return;
        }

        (int Start, int From, int At)[] points = suspensions.Select(SuspensionPoint).ToArray();
        int firstSuspensionEnd = points.Min(static point => point.At);
        HashSet<ISymbol> reported = new(SymbolEqualityComparer.Default);
        bool reportedThis = false;

        foreach (IOperation op in EnumerateSameFunctionOperations(scopeRoot))
        {
            if (op is IUsingDeclarationOperation usingDecl)
            {
                IOperation? enclosingBlock = op.Parent;
                int blockEnd = enclosingBlock?.Syntax.Span.End ?? scopeRoot.Syntax.Span.End;
                foreach (IVariableDeclaratorOperation decl in usingDecl.DeclarationGroup.Declarations.SelectMany(static d => d.Declarators))
                {
                    if (symbols.IsOwnerOrHolder(decl.Symbol.Type)
                        && points.Any(point => point.From > decl.Syntax.SpanStart && point.Start <= blockEnd)
                        && reported.Add(decl.Symbol))
                    {
                        report(Diagnostic.Create(CaptureOrSuspension, decl.Syntax.GetLocation(), decl.Symbol.Name));
                    }
                }
            }
            else if (op is IUsingOperation usingOp)
            {
                bool bodySuspends = EnumerateSameFunctionOperations(usingOp.Body).Any(IsSuspension);
                if (bodySuspends)
                {
                    if (usingOp.Resources is IVariableDeclarationGroupOperation group)
                    {
                        foreach (IVariableDeclaratorOperation decl in group.Declarations.SelectMany(static d => d.Declarators))
                        {
                            if (symbols.IsOwnerOrHolder(decl.Symbol.Type) && reported.Add(decl.Symbol))
                            {
                                report(Diagnostic.Create(CaptureOrSuspension, decl.Syntax.GetLocation(), decl.Symbol.Name));
                            }
                        }
                    }
                    else if (usingOp.Resources.Type is not null && symbols.IsOwnerOrHolder(usingOp.Resources.Type))
                    {
                        report(Diagnostic.Create(CaptureOrSuspension, usingOp.Resources.Syntax.GetLocation(), usingOp.Resources.Syntax.ToString()));
                    }
                }
            }
            else if (op is ILocalReferenceOperation lref && symbols.IsOwnerOrHolder(lref.Local.Type))
            {
                SyntaxReference? declRef = lref.Local.DeclaringSyntaxReferences.FirstOrDefault();
                int declPos = declRef?.Span.Start ?? BeforeAllSource;
                bool insideSuspendingLoop = IsInsideSuspendingLoop(op, declPos);
                bool crosses = points.Any(point => declPos < point.From && lref.Syntax.SpanStart >= point.At)
                    || insideSuspendingLoop;
                if (crosses && reported.Add(lref.Local))
                {
                    report(Diagnostic.Create(CaptureOrSuspension, lref.Syntax.GetLocation(), lref.Local.Name));
                }
            }
            else if (op is IParameterReferenceOperation pref && symbols.IsOwnerOrHolder(pref.Parameter.Type))
            {
                if ((pref.Syntax.SpanStart >= firstSuspensionEnd || IsInsideSuspendingLoop(op, BeforeAllSource)) && reported.Add(pref.Parameter))
                {
                    report(Diagnostic.Create(CaptureOrSuspension, pref.Syntax.GetLocation(), pref.Parameter.Name));
                }
            }
            else if (op is IInstanceReferenceOperation inst && inHolderInstance && symbols.IsConfinedHolder(inst.Type))
            {
                if (!reportedThis && (inst.Syntax.SpanStart >= firstSuspensionEnd || IsInsideSuspendingLoop(op, BeforeAllSource)))
                {
                    reportedThis = true;
                    report(Diagnostic.Create(CaptureOrSuspension, inst.Syntax.GetLocation(), "this"));
                }
            }
        }
    }

    // A value declared at declarationPosition is used at op, in a loop that suspends while the value lives.
    private static bool IsInsideSuspendingLoop(IOperation op, int declarationPosition)
    {
        for (IOperation child = op; child.Parent is { } current; child = current)
        {
            if (current is IAnonymousFunctionOperation or ILocalFunctionOperation)
            {
                return false;
            }

            // await and yield count wherever they are in the loop. The disposal or enumeration that suspends for
            // await using and await foreach only counts for a value that is older than it.
            if (current is ILoopOperation loop
                && EnumerateSameFunctionOperations(loop).Any(suspension => IsSuspension(suspension)
                    // await foreach reads its collection once, before it first suspends.
                    && !(suspension == loop && loop is IForEachLoopOperation each && each.Collection == child)
                    && (suspension is IAwaitOperation or IReturnOperation
                        || declarationPosition < SuspensionPoint(suspension).From)))
            {
                return true;
            }
        }

        return false;
    }

    private static IEnumerable<IOperation> EnumerateSameFunctionOperations(IOperation root)
    {
        Stack<IOperation> stack = new();
        stack.Push(root);
        while (stack.Count > 0)
        {
            IOperation current = stack.Pop();
            yield return current;
            foreach (IOperation child in current.ChildOperations)
            {
                if (child is IAnonymousFunctionOperation or ILocalFunctionOperation)
                {
                    continue;
                }

                stack.Push(child);
            }
        }
    }

    // Where a suspension starts, the position a value must be declared before to live across it, and the position
    // after which a use runs resumed. await using suspends when its scope ends; await foreach after its collection.
    private static (int Start, int From, int At) SuspensionPoint(IOperation suspension)
    {
        int end = suspension.Syntax.Span.End;
        switch (suspension)
        {
            case IForEachLoopOperation loop:
                return (loop.Syntax.SpanStart, loop.Syntax.SpanStart, loop.Collection.Syntax.Span.End);
            case IUsingOperation statement:
                return (end, statement.Syntax.SpanStart, end);
            case IUsingDeclarationOperation declaration:
                int scopeEnd = declaration.Parent?.Syntax.Span.End ?? end;
                return (scopeEnd, declaration.Syntax.SpanStart, scopeEnd);
            default:
                return (suspension.Syntax.SpanStart, end, end);
        }
    }

    private static bool IsSuspension(IOperation op) =>
        op is IAwaitOperation
        || op is IForEachLoopOperation { IsAsynchronous: true }
        || op is IUsingOperation { IsAsynchronous: true }
        || op is IUsingDeclarationOperation { IsAsynchronous: true }
        || (op is IReturnOperation ret && (ret.Kind == OperationKind.YieldReturn || ret.Kind == OperationKind.YieldBreak));

    private static bool ContainsYield(IOperation root) =>
        root.DescendantsAndSelf().Any(static op => op is IReturnOperation ret && (ret.Kind == OperationKind.YieldReturn || ret.Kind == OperationKind.YieldBreak));

    private static bool ContainsYieldDirect(IOperation? root) =>
        root is not null && EnumerateSameFunctionOperations(root).Any(static op => op is IReturnOperation ret && (ret.Kind == OperationKind.YieldReturn || ret.Kind == OperationKind.YieldBreak));

    private static bool IsIteratorMethodSyntax(IMethodSymbol method, CancellationToken cancellationToken)
    {
        foreach (SyntaxReference syntaxRef in method.DeclaringSyntaxReferences)
        {
            SyntaxNode syntax = syntaxRef.GetSyntax(cancellationToken);
            foreach (SyntaxNode node in syntax.DescendantNodes())
            {
                if (node is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax)
                {
                    continue;
                }

                if (node is YieldStatementSyntax)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool IsOwnedByFunctionOrNested(ISymbol? containingSymbol, IMethodSymbol functionSymbol)
    {
        for (ISymbol? current = containingSymbol; current is not null; current = current.ContainingSymbol)
        {
            if (SymbolEqualityComparer.Default.Equals(current, functionSymbol))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsImplicitUsingDisposableConversion(IConversionOperation conv) =>
        conv.IsImplicit
        && conv.Type?.SpecialType == SpecialType.System_IDisposable
        && conv.Operand.Type is { IsReferenceType: true }
        && conv.Parent is IUsingOperation usingOp
        && usingOp.Resources == conv;

    private static bool IsCopyOfExistingHolder(IOperation value, Symbols symbols)
    {
        IOperation unwrapped = UnwrapImplicit(value);
        if (unwrapped.Type is null || !symbols.IsConfinedHolder(unwrapped.Type))
        {
            return false;
        }

        return unwrapped is ILocalReferenceOperation
            or IParameterReferenceOperation
            or IFieldReferenceOperation
            or IPropertyReferenceOperation
            or IInstanceReferenceOperation;
    }

    private static IOperation UnwrapImplicit(IOperation op)
    {
        while (op is IConversionOperation { IsImplicit: true } conv && SymbolEqualityComparer.Default.Equals(conv.Operand.Type, conv.Type))
        {
            op = conv.Operand;
        }

        return op;
    }

    private static void CheckConstructedTypeArguments(Action<Diagnostic> report, ITypeSymbol? type, Location? location, Symbols symbols)
    {
        if (type is null)
        {
            return;
        }

        if (type is IArrayTypeSymbol arrayType)
        {
            if (symbols.IsOwnerOrHolder(arrayType.ElementType))
            {
                report(Diagnostic.Create(EscapeOrConversion, location ?? Location.None, UnwrapNullable(arrayType.ElementType).Name));
                return;
            }

            CheckConstructedTypeArguments(report, arrayType.ElementType, location, symbols);
            return;
        }

        if (type is INamedTypeSymbol named)
        {
            CheckNamedTypeArguments(report, named, location, symbols);
        }
    }

    private static void CheckNamedTypeArguments(Action<Diagnostic> report, INamedTypeSymbol named, Location? location, Symbols symbols)
    {
        if (!named.IsGenericType)
        {
            return;
        }

        foreach (ITypeSymbol typeArg in named.TypeArguments)
        {
            if (symbols.IsOwnerOrHolder(typeArg))
            {
                report(Diagnostic.Create(EscapeOrConversion, location ?? Location.None, UnwrapNullable(typeArg).Name));
            }
            else
            {
                CheckConstructedTypeArguments(report, typeArg, location, symbols);
            }
        }
    }

    private static void CheckMethodTypeArguments(Action<Diagnostic> report, IMethodSymbol method, Location? location, Symbols symbols)
    {
        if (!method.IsGenericMethod)
        {
            return;
        }

        foreach (ITypeSymbol typeArg in method.TypeArguments)
        {
            if (symbols.IsOwnerOrHolder(typeArg))
            {
                report(Diagnostic.Create(EscapeOrConversion, location ?? Location.None, UnwrapNullable(typeArg).Name));
            }
            else
            {
                CheckConstructedTypeArguments(report, typeArg, location, symbols);
            }
        }
    }

    private static bool IsPrimaryConstructorCaptureField(IFieldSymbol field) =>
        field.IsImplicitlyDeclared
        && field.AssociatedSymbol is null
        && field.Name.StartsWith(GeneratedNameOpening, StringComparison.Ordinal)
        && field.Name.EndsWith("P", StringComparison.Ordinal);

    private static string CleanMemberName(string name)
    {
        if (name.StartsWith(GeneratedNameOpening, StringComparison.Ordinal))
        {
            int close = name.IndexOf('>');
            if (close > GeneratedNameOpening.Length)
            {
                return name.Substring(GeneratedNameOpening.Length, close - GeneratedNameOpening.Length);
            }
        }

        return name;
    }

    private static ITypeSymbol UnwrapNullable(ITypeSymbol type) =>
        type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable
            ? nullable.TypeArguments[0]
            : type;

    private sealed class Symbols
    {
        private const string Namespace = "Supprocom.NativeAllocationManagement.";
        private readonly IAssemblySymbol? _runtime;
        private readonly INamedTypeSymbol? _confinedAttribute;
        private readonly ImmutableHashSet<INamedTypeSymbol> _confinedOwners;
        private readonly ConcurrentDictionary<ITypeSymbol, bool> _holderCache = new(SymbolEqualityComparer.Default);

        internal Symbols(Compilation compilation)
        {
            CompilationAssembly = compilation.Assembly;
            _confinedAttribute = compilation.GetTypeByMetadataName(Namespace + "NativeThreadConfinedAttribute");
            _runtime = _confinedAttribute?.ContainingAssembly;
            if (_runtime is null || SymbolEqualityComparer.Default.Equals(_runtime, compilation.Assembly))
            {
                _runtime = null;
                _confinedOwners = ImmutableHashSet<INamedTypeSymbol>.Empty;
                return;
            }

            ImmutableHashSet<INamedTypeSymbol>.Builder builder =
                ImmutableHashSet.CreateBuilder<INamedTypeSymbol>(SymbolEqualityComparer.Default);
            AddOwner(builder, _runtime, "NativePool`1");
            AddOwner(builder, _runtime, "NativePreparedPool`1");
            AddOwner(builder, _runtime, "NativeArena");
            AddOwner(builder, _runtime, "NativeRegion");
            AddOwner(builder, _runtime, "NativeWorkspace`1");
            AddOwner(builder, _runtime, "NativeUtf8Table");
            AddOwner(builder, _runtime, "NativeMap`2");
            AddOwner(builder, _runtime, "NativeMappedFile");
            AddOwner(builder, _runtime, "MappedView`1");
            AddOwner(builder, _runtime, "NativeSharedRing");
            _confinedOwners = builder.ToImmutable();
        }

        internal IAssemblySymbol CompilationAssembly { get; }

        internal bool IsAvailable => _runtime is not null;

        internal bool IsRuntimeAssembly(IAssemblySymbol? assembly) =>
            assembly is not null && _runtime is not null && SymbolEqualityComparer.Default.Equals(assembly, _runtime);

        internal bool HasConfinedAttribute(INamedTypeSymbol type)
        {
            if (_confinedAttribute is null)
            {
                return false;
            }

            foreach (AttributeData attr in type.GetAttributes())
            {
                if (SymbolEqualityComparer.Default.Equals(attr.AttributeClass, _confinedAttribute))
                {
                    return true;
                }
            }

            return false;
        }

        internal bool IsConfinedOwner(ITypeSymbol? type)
        {
            if (type is null)
            {
                return false;
            }

            ITypeSymbol unwrapped = UnwrapNullable(type);
            return unwrapped is INamedTypeSymbol named && _confinedOwners.Contains(named.OriginalDefinition);
        }

        internal bool IsConfinedHolder(ITypeSymbol? type) => IsConfinedHolderCore(type, visiting: null);

        internal bool IsOwnerOrHolder(ITypeSymbol? type) => IsConfinedOwner(type) || IsConfinedHolder(type);

        private bool IsConfinedHolderCore(ITypeSymbol? type, ImmutableHashSet<ITypeSymbol>? visiting)
        {
            if (type is null)
            {
                return false;
            }

            ITypeSymbol unwrapped = UnwrapNullable(type);
            if (unwrapped is not INamedTypeSymbol named || named.IsRefLikeType || IsConfinedOwner(named) || IsRuntimeAssembly(named.ContainingAssembly))
            {
                return false;
            }

            INamedTypeSymbol definition = named.OriginalDefinition;
            if (_holderCache.TryGetValue(definition, out bool cached))
            {
                return cached;
            }

            ImmutableHashSet<ITypeSymbol> nextVisiting = visiting
                ?? ImmutableHashSet<ITypeSymbol>.Empty.WithComparer(SymbolEqualityComparer.Default);
            if (nextVisiting.Contains(definition))
            {
                return false;
            }

            nextVisiting = nextVisiting.Add(definition);
            bool result = HasConfinedAttribute(definition);
            if (!result)
            {
                foreach (IFieldSymbol field in definition.GetMembers().OfType<IFieldSymbol>())
                {
                    if (!field.IsStatic && (IsConfinedOwner(field.Type) || IsConfinedHolderCore(field.Type, nextVisiting)))
                    {
                        result = true;
                        break;
                    }
                }
            }

            if (visiting is null)
            {
                _holderCache[definition] = result;
            }

            return result;
        }

        private static void AddOwner(ImmutableHashSet<INamedTypeSymbol>.Builder builder, IAssemblySymbol runtime, string metadataName)
        {
            INamedTypeSymbol? symbol = runtime.GetTypeByMetadataName(Namespace + metadataName);
            if (symbol is not null)
            {
                builder.Add(symbol);
            }
        }
    }
}
