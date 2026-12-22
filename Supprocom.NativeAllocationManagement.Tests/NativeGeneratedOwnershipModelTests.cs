using Xunit.Abstractions;

namespace Supprocom.NativeAllocationManagement.Tests;

public sealed class NativeGeneratedOwnershipModelTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(17)]
    [InlineData(101)]
    [InlineData(379)]
    public void SeededPublicProgramsMatchIndependentByteAndOwnershipModels(int seed)
    {
        List<string> trace = [];
        try
        {
            NativeGeneratedScenarios.RunPreparedPool(seed, 512, trace.Add);
            NativeGeneratedScenarios.RunPreparedArena(seed, 512, trace.Add);
            NativeGeneratedScenarios.RunOutliers(seed, 128, trace.Add);
            NativeGeneratedScenarios.RunDirectOwners(seed, 128, trace.Add);
        }
        finally { SaveTrace(seed, "models", trace); }
    }

    private void SaveTrace(int seed, string category, List<string> trace)
    {
        output.WriteLine($"seed={seed};category={category};operations={trace.Count}");
        if (!PackageFixtureEvidence.IsEnabled(Environment.GetEnvironmentVariable("NAM_RETAIN_PACKAGE_EVIDENCE"))) return;
        string directory = Path.Combine(Path.GetTempPath(), "nam-generated-runtime", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        File.WriteAllLines(Path.Combine(directory, "operations.log"), trace);
        output.WriteLine($"generatedRuntimeEvidence={directory}");
    }
}
