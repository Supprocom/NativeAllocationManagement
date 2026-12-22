using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Text;

namespace Supprocom.NativeAllocationManagement.Analyzers;

internal static class AnalyzerSharedHelpers
{
    // The item of a list that holds exactly one; null for an empty or a longer list.
    internal static T? Sole<T>(this ImmutableArray<T> items)
        where T : class =>
        // UGG override: UGG7001
        // Why: a sole item is by definition a list of length one, so there is nothing here to tune.
        items.Length == 1 ? items[0] : null;

    // The same question for a syntax list.
    internal static T? Sole<T>(this SyntaxList<T> items)
        where T : SyntaxNode =>
        // UGG override: UGG7001
        // Why: a sole item is by definition a list of length one, so there is nothing here to tune.
        items.Count == 1 ? items[0] : null;

    internal static IOperation UnwrapCallbackValue(IOperation value)
    {
        IOperation current = value;
        while (true)
        {
            switch (current)
            {
                case IParenthesizedOperation parenthesized:
                    current = parenthesized.Operand;
                    continue;
                case IConversionOperation conversion
                    when conversion.OperatorMethod is null
                        && (conversion.Conversion.IsIdentity || conversion.Conversion.IsReference):
                    current = conversion.Operand;
                    continue;
                case IDelegateCreationOperation creation:
                    current = creation.Target;
                    continue;
                default:
                    return current;
            }
        }
    }

    internal static bool HasDirectYield(SyntaxNode declaration) =>
        declaration.DescendantNodes(descendIntoChildren: static node =>
            node is not AnonymousFunctionExpressionSyntax and not LocalFunctionStatementSyntax)
            .Any(static node => node is YieldStatementSyntax);

    internal static void ReportDeduplicated(
        Action<Diagnostic> report,
        HashSet<(string Id, SyntaxTree Tree, int Start, int Length)> reported,
        DiagnosticDescriptor descriptor,
        SyntaxNode syntax,
        string name,
        string destination)
    {
        TextSpan span = syntax.Span;
        if (reported.Add((descriptor.Id, syntax.SyntaxTree, span.Start, span.Length)))
        {
            report(Diagnostic.Create(descriptor, syntax.GetLocation(), name, destination));
        }
    }
}
