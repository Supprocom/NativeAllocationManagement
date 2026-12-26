using System.Diagnostics;
using System.Text.Json.Nodes;
using Supprocom.NativeAllocationManagement.Performance;

namespace Supprocom.NativeAllocationManagement.Tests;

public sealed class FillReturnedMemoryTests
{
    [Theory]
    [InlineData("pool")]
    [InlineData("arena-reset")]
    [InlineData("arena-recycle-scoped")]
    [InlineData("arena-dispose")]
    [InlineData("region")]
    [InlineData("prepared-pool")]
    [InlineData("concurrent-pool")]
    [InlineData("concurrent-pool-locked")]
    [InlineData("concurrent-pool-transfer")]
    [InlineData("concurrent-pool-transfer-remote")]
    [InlineData("concurrent-arena-scoped")]
    [InlineData("transfer")]
    [InlineData("builder")]
    [InlineData("large-block")]
    public async Task EnabledProcessFillsReturnedStorageWithPattern(string kind)
    {
        string report = await RunProbeAsync(kind, enabled: true).ConfigureAwait(true);
        Assert.Contains("enabled=True ", report, StringComparison.Ordinal);
        Assert.Contains("allPattern=True ", report, StringComparison.Ordinal);
        Assert.Contains("first=0xDDDDDDDD", report, StringComparison.Ordinal);
        if (string.Equals(kind, "arena-recycle-scoped", StringComparison.Ordinal))
        {
            Assert.Contains("ordinaryFirst=1", report, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("pool")]
    [InlineData("arena-reset")]
    [InlineData("arena-recycle-scoped")]
    [InlineData("arena-dispose")]
    [InlineData("region")]
    [InlineData("prepared-pool")]
    [InlineData("concurrent-pool")]
    [InlineData("concurrent-pool-locked")]
    [InlineData("concurrent-pool-transfer")]
    [InlineData("concurrent-pool-transfer-remote")]
    [InlineData("concurrent-arena-scoped")]
    [InlineData("transfer")]
    [InlineData("builder")]
    [InlineData("large-block")]
    public async Task DisabledProcessLeavesReturnedStorageUnchanged(string kind)
    {
        string report = await RunProbeAsync(kind, enabled: false).ConfigureAwait(true);
        Assert.Contains("enabled=False ", report, StringComparison.Ordinal);
        Assert.Contains("allInitial=True ", report, StringComparison.Ordinal);
        Assert.Contains("first=0x00000001", report, StringComparison.Ordinal);
        if (string.Equals(kind, "arena-recycle-scoped", StringComparison.Ordinal))
        {
            Assert.Contains("ordinaryFirst=1", report, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StringElementsAreClearedWithoutFilling(bool enabled)
    {
        string report = await RunProbeAsync("concurrent-pool-string", enabled).ConfigureAwait(true);
        Assert.Contains(enabled ? "enabled=True " : "enabled=False ", report, StringComparison.Ordinal);
        Assert.Contains("allNull=True", report, StringComparison.Ordinal);
    }

    private static async Task<string> RunProbeAsync(string kind, bool enabled)
    {
        string probeAssembly = typeof(PooledPerformanceRegression).Assembly.Location;
        string baseRuntimeConfig = Path.ChangeExtension(probeAssembly, ".runtimeconfig.json");
        string depsFile = Path.ChangeExtension(probeAssembly, ".deps.json");
        string tempConfig = Path.Combine(
            Path.GetTempPath(),
            $"nam-fill-returned-{Guid.NewGuid():N}.runtimeconfig.json");
        try
        {
            JsonObject root = JsonNode.Parse(await File.ReadAllTextAsync(baseRuntimeConfig).ConfigureAwait(false))?.AsObject()
                ?? throw new InvalidOperationException("The probe runtimeconfig is invalid.");
            JsonObject runtimeOptions = root["runtimeOptions"]?.AsObject()
                ?? throw new InvalidOperationException("The probe runtimeconfig has no runtimeOptions.");
            JsonObject configProperties = runtimeOptions["configProperties"] as JsonObject ?? [];
            configProperties["Supprocom.NativeAllocationManagement.FillReturnedMemory"] = enabled;
            runtimeOptions["configProperties"] = configProperties;
            await File.WriteAllTextAsync(tempConfig, root.ToJsonString()).ConfigureAwait(false);

            ProcessStartInfo start = new(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            start.ArgumentList.Add("exec");
            start.ArgumentList.Add("--runtimeconfig");
            start.ArgumentList.Add(tempConfig);
            start.ArgumentList.Add("--depsfile");
            start.ArgumentList.Add(depsFile);
            start.ArgumentList.Add(probeAssembly);
            start.ArgumentList.Add("--fill-returned-probe");
            start.ArgumentList.Add(kind);

            using Process process = Process.Start(start) ?? throw new InvalidOperationException("The probe did not start.");
            Task<string> output = process.StandardOutput.ReadToEndAsync();
            Task<string> error = process.StandardError.ReadToEndAsync();
            using CancellationTokenSource timeout = new(TestDeadline.Hang);
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            string report = await output.ConfigureAwait(false);
            Assert.True(process.ExitCode == 0, report + await error.ConfigureAwait(false));
            return report;
        }
        finally
        {
            if (File.Exists(tempConfig))
            {
                File.Delete(tempConfig);
            }
        }
    }
}
