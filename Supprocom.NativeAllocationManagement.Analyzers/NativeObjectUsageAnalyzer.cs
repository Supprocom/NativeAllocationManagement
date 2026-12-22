using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Supprocom.NativeAllocationManagement.Analyzers;

/// <summary>Rejects boxing or object-casting of native object handles and same-method cross-allocator handle misuse.</summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class NativeObjectUsageAnalyzer : DiagnosticAnalyzer
{
    private const string Category = "Supprocom.NativeAllocationManagement";

    // Positions in the called member's parameter list: the allocator, handle or key leads it, and a static call that
    // takes the allocator first takes the handle next.
    private const int LeadingParameter = 0;
    private const int ParameterAfterAllocator = 1;

    private static readonly DiagnosticDescriptor HandleBoxed = new(
        "NAM1056",
        "Native object handle cannot be boxed or cast to object",
        "Native handle '{0}' cannot be boxed or converted to '{1}'; resolve handles only through their owning allocator",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Native handle '{0}' cannot be boxed or converted to '{1}'; resolve handles only through their owning allocator.",
        helpLinkUri: "https://github.com/Supprocom/NativeAllocationManagement/blob/main/docs/diagnostics/NAM1056.md",
        customTags: WellKnownDiagnosticTags.Telemetry);

    private static readonly DiagnosticDescriptor CrossAllocatorHandle = new(
        "NAM1057",
        "Native handle belongs to a different allocator",
        "Native handle '{0}' comes from allocator '{1}' and cannot be used with '{2}'",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Native handle '{0}' comes from allocator '{1}' and cannot be used with '{2}'.",
        helpLinkUri: "https://github.com/Supprocom/NativeAllocationManagement/blob/main/docs/diagnostics/NAM1057.md",
        customTags: WellKnownDiagnosticTags.Telemetry);

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        ImmutableArray.Create(HandleBoxed, CrossAllocatorHandle);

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

            startContext.RegisterOperationAction(opContext => AnalyzeConversion(opContext, symbols), OperationKind.Conversion);
            startContext.RegisterOperationBlockAction(blockContext => AnalyzeBlocks(blockContext, symbols));
        });
    }

    private static void AnalyzeConversion(OperationAnalysisContext context, Symbols symbols)
    {
        IConversionOperation conversion = (IConversionOperation)context.Operation;
        if (conversion.Type is not { IsReferenceType: true } targetType)
        {
            return;
        }

        if (!symbols.IsHandle(conversion.Operand.Type))
        {
            return;
        }

        string operandText = conversion.Operand.Syntax.ToString();
        context.ReportDiagnostic(Diagnostic.Create(
            HandleBoxed,
            conversion.Syntax.GetLocation(),
            operandText,
            targetType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)));
    }

    private static void AnalyzeBlocks(OperationBlockAnalysisContext context, Symbols symbols)
    {
        foreach (IOperation block in context.OperationBlocks)
        {
            Dictionary<ILocalSymbol, ISymbol> origins = new(SymbolEqualityComparer.Default);
            Walk(block, symbols, origins, context);
        }
    }

    private static void Walk(
        IOperation operation,
        Symbols symbols,
        Dictionary<ILocalSymbol, ISymbol> origins,
        OperationBlockAnalysisContext context)
    {
        switch (operation)
        {
            case IVariableDeclaratorOperation declarator when symbols.IsHandle(declarator.Symbol.Type):
                if (declarator.Initializer?.Value is { } initVal)
                {
                    Walk(initVal, symbols, origins, context);
                    AssignOrigin(declarator.Symbol, initVal, symbols, origins);
                }

                return;

            case ISimpleAssignmentOperation { Target: ILocalReferenceOperation targetLocal } assignment
                when symbols.IsHandle(targetLocal.Local.Type):
                Walk(assignment.Value, symbols, origins, context);
                AssignOrigin(targetLocal.Local, assignment.Value, symbols, origins);
                return;

            case IVariableDeclaratorOperation mapDeclarator
                when symbols.IsNativeMap(mapDeclarator.Symbol.Type)
                    && mapDeclarator.Initializer?.Value is { } mapInit:
                Walk(mapInit, symbols, origins, context);
                AssignMapUtf8Origin(mapDeclarator.Symbol, mapInit, symbols, origins);
                return;

            case ISimpleAssignmentOperation { Target: ILocalReferenceOperation mapLocalTarget } mapAssign
                when symbols.IsNativeMap(mapLocalTarget.Local.Type):
                Walk(mapAssign.Value, symbols, origins, context);
                AssignMapUtf8Origin(mapLocalTarget.Local, mapAssign.Value, symbols, origins);
                return;

            case IInvocationOperation invocation:
                CheckCrossAllocatorInvocation(invocation, symbols, origins, context);
                RecordOutHandleOrigins(invocation, symbols, origins);
                break;

            case IPropertyReferenceOperation propRef:
                CheckCrossAllocatorIndexer(propRef, symbols, origins, context);
                break;
        }

        foreach (IOperation child in operation.ChildOperations)
        {
            Walk(child, symbols, origins, context);
        }
    }

    private static void AssignOrigin(
        ILocalSymbol local,
        IOperation value,
        Symbols symbols,
        Dictionary<ILocalSymbol, ISymbol> origins)
    {
        IOperation unwrapped = Unwrap(value);
        if (unwrapped is ILocalReferenceOperation other && origins.TryGetValue(other.Local, out ISymbol? copied))
        {
            origins[local] = copied;
            return;
        }

        if (unwrapped is IInvocationOperation invocation && GetAllocationOwner(invocation, symbols) is { } owner)
        {
            origins[local] = owner;
            return;
        }

        origins.Remove(local);
    }

    private static void AssignMapUtf8Origin(
        ILocalSymbol mapLocal,
        IOperation value,
        Symbols symbols,
        Dictionary<ILocalSymbol, ISymbol> origins)
    {
        if (Unwrap(value) is IObjectCreationOperation creation)
        {
            foreach (IArgumentOperation arg in creation.Arguments)
            {
                if (symbols.IsUtf8Table(arg.Parameter?.Type) && SymbolOf(arg.Value) is ISymbol tableSym)
                {
                    origins[mapLocal] = tableSym;
                    return;
                }
            }
        }

        origins.Remove(mapLocal);
    }

    private static ISymbol? GetAllocationOwner(IInvocationOperation invocation, Symbols symbols)
    {
        if (!symbols.IsHandle(invocation.Type))
        {
            return null;
        }

        IMethodSymbol method = invocation.TargetMethod;
        if (method.Name is "New" or "AllocateObject" or "From" or "Create" or "Add")
        {
            if (invocation.Instance is not null && symbols.IsAllocator(invocation.Instance.Type))
            {
                return SymbolOf(invocation.Instance);
            }

            if (ArgumentFor(invocation.Arguments, LeadingParameter) is { } allocator && symbols.IsAllocator(allocator.Parameter?.Type))
            {
                return SymbolOf(allocator.Value);
            }
        }

        return null;
    }

    private static void CheckCrossAllocatorInvocation(
        IInvocationOperation invocation,
        Symbols symbols,
        Dictionary<ILocalSymbol, ISymbol> origins,
        OperationBlockAnalysisContext context)
    {
        // Case 1: Instance method on NativeText or NativeList<T> taking an allocator as argument 0.
        if (invocation.Instance is not null
            && symbols.IsTextOrList(invocation.TargetMethod.ContainingType)
            && Unwrap(invocation.Instance) is ILocalReferenceOperation textOrListLocal
            && origins.TryGetValue(textOrListLocal.Local, out ISymbol? tlOrigin)
            && ArgumentFor(invocation.Arguments, LeadingParameter) is { } allocator
            && symbols.IsAllocator(allocator.Parameter?.Type)
            && SymbolOf(allocator.Value) is ISymbol tlTarget
            && !SymbolEqualityComparer.Default.Equals(tlOrigin, tlTarget))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                CrossAllocatorHandle,
                invocation.Syntax.GetLocation(),
                textOrListLocal.Local.Name,
                tlOrigin.Name,
                tlTarget.Name));
            return;
        }

        // Case 2: NativeMap<NativeUtf8Id, TValue> method called with a NativeUtf8Id from a different NativeUtf8Table.
        if (invocation.Instance is not null
            && symbols.IsNativeMap(invocation.Instance.Type)
            && Unwrap(invocation.Instance) is ILocalReferenceOperation mapLocal
            && origins.TryGetValue(mapLocal.Local, out ISymbol? expectedTable)
            && ArgumentFor(invocation.Arguments, LeadingParameter) is { } key
            && symbols.IsUtf8Id(key.Parameter?.Type)
            && Unwrap(key.Value) is ILocalReferenceOperation keyLocal
            && origins.TryGetValue(keyLocal.Local, out ISymbol? actualTable)
            && !SymbolEqualityComparer.Default.Equals(actualTable, expectedTable))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                CrossAllocatorHandle,
                key.Value.Syntax.GetLocation(),
                keyLocal.Local.Name,
                actualTable.Name,
                expectedTable.Name));
            return;
        }

        // Case 3: Get / Free / ResolveObject / FreeObject / Equals / ToString taking an allocator and a NativeRef<T> or NativeUtf8Id.
        IMethodSymbol method = invocation.TargetMethod;
        if (method.Name is not ("Get" or "Free" or "ResolveObject" or "ResolveObjectRef" or "FreeObject" or "Equals" or "ToString"))
        {
            return;
        }

        IOperation? ownerOp = null;
        IOperation? handleOp = null;
        if (invocation.Instance is not null && symbols.IsAllocator(invocation.Instance.Type))
        {
            ownerOp = invocation.Instance;
            if (ArgumentFor(invocation.Arguments, LeadingParameter) is { } handle && symbols.IsDirectAllocatorHandle(handle.Parameter?.Type))
            {
                handleOp = handle.Value;
            }
        }
        else if (invocation.Instance is null
            && ArgumentFor(invocation.Arguments, LeadingParameter) is { } allocatorArgument
            && ArgumentFor(invocation.Arguments, ParameterAfterAllocator) is { } handleArgument
            && symbols.IsAllocator(allocatorArgument.Parameter?.Type)
            && symbols.IsDirectAllocatorHandle(handleArgument.Parameter?.Type))
        {
            ownerOp = allocatorArgument.Value;
            handleOp = handleArgument.Value;
        }

        if (ownerOp is not null
            && handleOp is not null
            && Unwrap(handleOp) is ILocalReferenceOperation refLocal
            && origins.TryGetValue(refLocal.Local, out ISymbol? refOrigin)
            && SymbolOf(ownerOp) is ISymbol refTarget
            && !SymbolEqualityComparer.Default.Equals(refOrigin, refTarget))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                CrossAllocatorHandle,
                handleOp.Syntax.GetLocation(),
                refLocal.Local.Name,
                refOrigin.Name,
                refTarget.Name));
        }
    }

    private static void RecordOutHandleOrigins(
        IInvocationOperation invocation,
        Symbols symbols,
        Dictionary<ILocalSymbol, ISymbol> origins)
    {
        if (!string.Equals(invocation.TargetMethod.Name, "TryGetId", StringComparison.Ordinal)
            || invocation.Instance is null
            || !symbols.IsAllocator(invocation.Instance.Type)
            || SymbolOf(invocation.Instance) is not ISymbol owner)
        {
            return;
        }

        foreach (IArgumentOperation arg in invocation.Arguments)
        {
            if (arg.Parameter?.RefKind == RefKind.Out)
            {
                IOperation target = Unwrap(arg.Value);
                if (target is ILocalReferenceOperation outLocal && symbols.IsHandle(outLocal.Local.Type))
                {
                    origins[outLocal.Local] = owner;
                }
                else if (target is IDeclarationExpressionOperation { Expression: ILocalReferenceOperation declLocal }
                    && symbols.IsHandle(declLocal.Local.Type))
                {
                    origins[declLocal.Local] = owner;
                }
            }
        }
    }

    private static void CheckCrossAllocatorIndexer(
        IPropertyReferenceOperation propRef,
        Symbols symbols,
        Dictionary<ILocalSymbol, ISymbol> origins,
        OperationBlockAnalysisContext context)
    {
        if (propRef.Instance is not null
            && symbols.IsNativeMap(propRef.Instance.Type)
            && Unwrap(propRef.Instance) is ILocalReferenceOperation mapPropLocal
            && origins.TryGetValue(mapPropLocal.Local, out ISymbol? expectedMapTable)
            && ArgumentFor(propRef.Arguments, LeadingParameter) is { } mapKey
            && symbols.IsUtf8Id(mapKey.Parameter?.Type)
            && Unwrap(mapKey.Value) is ILocalReferenceOperation mapKeyLocal
            && origins.TryGetValue(mapKeyLocal.Local, out ISymbol? actualMapTable)
            && !SymbolEqualityComparer.Default.Equals(actualMapTable, expectedMapTable))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                CrossAllocatorHandle,
                mapKey.Value.Syntax.GetLocation(),
                mapKeyLocal.Local.Name,
                actualMapTable.Name,
                expectedMapTable.Name));
            return;
        }

        if (propRef.Instance is null
            || !symbols.IsAllocator(propRef.Instance.Type)
            || ArgumentFor(propRef.Arguments, LeadingParameter) is not { } index
            || !symbols.IsDirectAllocatorHandle(index.Parameter?.Type))
        {
            return;
        }

        IOperation handleOp = index.Value;
        if (Unwrap(handleOp) is ILocalReferenceOperation idLocal
            && origins.TryGetValue(idLocal.Local, out ISymbol? idOrigin)
            && SymbolOf(propRef.Instance) is ISymbol targetOwner
            && !SymbolEqualityComparer.Default.Equals(idOrigin, targetOwner))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                CrossAllocatorHandle,
                handleOp.Syntax.GetLocation(),
                idLocal.Local.Name,
                idOrigin.Name,
                targetOwner.Name));
        }
    }

    // Operation arguments are listed in evaluation order, which named arguments change.
    private static IArgumentOperation? ArgumentFor(ImmutableArray<IArgumentOperation> arguments, int parameterOrdinal) =>
        arguments.FirstOrDefault(argument => argument.Parameter?.Ordinal == parameterOrdinal);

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
        IParameterReferenceOperation parameter => parameter.Parameter,
        IFieldReferenceOperation field => field.Field,
        IPropertyReferenceOperation property => property.Property,
        _ => null,
    };

    private sealed class Symbols
    {
        private const string Namespace = "Supprocom.NativeAllocationManagement.";
        private readonly INamedTypeSymbol? _nativeRef;
        private readonly INamedTypeSymbol? _nativeText;
        private readonly INamedTypeSymbol? _nativeList;
        private readonly INamedTypeSymbol? _utf8Id;
        private readonly INamedTypeSymbol? _pool;
        private readonly INamedTypeSymbol? _arena;
        private readonly INamedTypeSymbol? _region;
        private readonly INamedTypeSymbol? _utf8Table;
        private readonly INamedTypeSymbol? _nativeMap;

        internal Symbols(Compilation compilation)
        {
            _nativeRef = compilation.GetTypeByMetadataName(Namespace + "NativeRef`1");
            IAssemblySymbol? runtime = _nativeRef?.ContainingAssembly;
            if (runtime is null)
            {
                return;
            }

            _nativeText = runtime.GetTypeByMetadataName(Namespace + "NativeText");
            _nativeList = runtime.GetTypeByMetadataName(Namespace + "NativeList`1");
            _utf8Id = runtime.GetTypeByMetadataName(Namespace + "NativeUtf8Id");
            _pool = runtime.GetTypeByMetadataName(Namespace + "NativePool`1");
            _arena = runtime.GetTypeByMetadataName(Namespace + "NativeArena");
            _region = runtime.GetTypeByMetadataName(Namespace + "NativeRegion");
            _utf8Table = runtime.GetTypeByMetadataName(Namespace + "NativeUtf8Table");
            _nativeMap = runtime.GetTypeByMetadataName(Namespace + "NativeMap`2");
        }

        internal bool IsAvailable => _nativeRef is not null;

        internal bool IsUtf8Id(ITypeSymbol? type) => Is(type, _utf8Id);

        internal bool IsUtf8Table(ITypeSymbol? type) => Is(type, _utf8Table);

        internal bool IsNativeMap(ITypeSymbol? type) => Is(type, _nativeMap);

        internal bool IsDirectAllocatorHandle(ITypeSymbol? type) => Is(type, _nativeRef) || Is(type, _utf8Id);

        internal bool IsTextOrList(ITypeSymbol? type) => Is(type, _nativeText) || Is(type, _nativeList);

        internal bool IsHandle(ITypeSymbol? type) => Is(type, _nativeRef) || Is(type, _nativeText) || Is(type, _nativeList) || Is(type, _utf8Id);

        internal bool IsAllocator(ITypeSymbol? type) => Is(type, _pool) || Is(type, _arena) || Is(type, _region) || Is(type, _utf8Table);

        private static bool Is(ITypeSymbol? candidate, INamedTypeSymbol? expected) =>
            expected is not null
            && candidate is INamedTypeSymbol named
            && SymbolEqualityComparer.Default.Equals(named.OriginalDefinition, expected);
    }
}
