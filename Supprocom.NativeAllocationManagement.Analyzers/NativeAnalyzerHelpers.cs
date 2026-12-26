using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace Supprocom.NativeAllocationManagement.Analyzers;

internal static class NativeAnalyzerHelpers
{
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
                    && (conversion.Conversion.IsIdentity
                        || conversion.Conversion.IsReference):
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
        declaration.DescendantNodes(descendIntoChildren: node =>
            ReferenceEquals(node, declaration)
            || node is not AnonymousFunctionExpressionSyntax
                and not LocalFunctionStatementSyntax)
            .Any(static node => node is YieldStatementSyntax);
}
