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
/// that method: any view of the storage (slice, ref, cast, holder, enumerator, helper result)
/// reachable after Dispose, Move, an owner Reset, a scoped recycle or the end of the owning
/// region or arena. A view carries the storage of every input the compiler's ref-safety rules
/// allow it to point into.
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

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        ImmutableArray.Create(SpanAfterLeaseEnd);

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
            LeaseViewFlow.Symbols symbols = new(startContext.Compilation);
            // UGG override: UGG3105
            // Why: A compilation that does not use the library has nothing for this analyzer to check.
            if (!symbols.IsAvailable)
            {
                return;
            }

            startContext.RegisterOperationBlockAction(blockContext => AnalyzeBlock(blockContext, symbols));
        });
    }

    private static void AnalyzeBlock(OperationBlockAnalysisContext context, LeaseViewFlow.Symbols symbols)
    {
        foreach (IOperation block in context.OperationBlocks)
        {
            if (!block.DescendantsAndSelf().Any(operation => symbols.IsLease(operation.Type)))
            {
                continue;
            }

            AnalyzeGraph(context.GetControlFlowGraph(block), symbols, context, []);
        }
    }

    private static void AnalyzeGraph(
        ControlFlowGraph graph,
        LeaseViewFlow.Symbols symbols,
        OperationBlockAnalysisContext context,
        HashSet<Location> reported)
    {
        LeaseViewFlow.Run(graph, symbols, (syntax, span, reason) =>
        {
            Location location = syntax.GetLocation();
            if (reported.Add(location))
            {
                context.ReportDiagnostic(Diagnostic.Create(SpanAfterLeaseEnd, location, span, reason));
            }
        }, context.CancellationToken);

        foreach (IMethodSymbol localFunction in graph.LocalFunctions)
        {
            AnalyzeGraph(graph.GetLocalFunctionControlFlowGraph(localFunction), symbols, context, reported);
        }

        foreach (IFlowAnonymousFunctionOperation anonymous in graph.Blocks
            .SelectMany(block => block.Operations.Concat(block.BranchValue is null ? [] : [block.BranchValue]))
            .SelectMany(operation => operation.DescendantsAndSelf())
            .OfType<IFlowAnonymousFunctionOperation>())
        {
            AnalyzeGraph(graph.GetAnonymousFunctionControlFlowGraph(anonymous), symbols, context, reported);
        }
    }
}
