using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace Supprocom.NativeAllocationManagement.Tests;

// The native diagnostics of a method body that owns one pool named "pool".
internal static class FlowGapTestSource
{
    internal static async Task<string[]> DiagnosticsAsync(string body, string members = "")
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzerContractTests.AnalyzeAsync(
            $$"""
            using System;
            using System.Collections.Generic;
            using System.Threading.Tasks;
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                {{members}}

                public static void Run(bool condition)
                {
                    using NativePool<int> pool = new();
                    {{body}}
                }

                private static void Log()
                {
                }
            }
            """,
            treatWarningsAsErrors: true).ConfigureAwait(false);
        Assert.DoesNotContain(
            diagnostics,
            static d => string.Equals(d.Id, "AD0001", StringComparison.Ordinal) || d.Id.StartsWith("CS", StringComparison.Ordinal) && d.Severity == DiagnosticSeverity.Error);
        return AnalyzerContractTests.NativeDiagnostics(diagnostics);
    }
}
