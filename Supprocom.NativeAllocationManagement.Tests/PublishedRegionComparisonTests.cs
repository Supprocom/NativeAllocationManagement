using System.Diagnostics;
using System.IO.Compression;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Xunit.Abstractions;

namespace Supprocom.NativeAllocationManagement.Tests;

// The published 0.3.6 runtime and the candidate run one compiled Region workload, eight balanced
// process pairs per compilation mode. Needs the network and a Release build: NAM_RUN_PUBLISHED_REGION=1.
[Collection(PerformanceRegressionGroup.Name)]
public sealed class PublishedRegionComparisonTests
{
    private const string PackageSha256 = "6BBE1BC4FE49AFF68353EE90C94164CE064C4088D3BFADC0628CF590AD67F49B";
    private const string RuntimeSha256 = "0C2DD3C12A8AE99836FDB1479925C0964DD7DF7F964BC9820E3CD5DAF2BA4107";
    private const string PackageUrl = "https://api.nuget.org/v3-flatcontainer/supprocom.nativeallocationmanagement/0.3.6/supprocom.nativeallocationmanagement.0.3.6.nupkg";
    private const string RuntimeEntry = "lib/net10.0/Supprocom.NativeAllocationManagement.dll";
    private const string Dll = "Supprocom.NativeAllocationManagement.dll";
    private readonly ITestOutputHelper _output;

    public PublishedRegionComparisonTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [EnvironmentFact("NAM_RUN_PUBLISHED_REGION")]
    public async Task CandidateRegionIsNotMateriallySlowerThanThePublishedRuntime()
    {
        string root = Path.Combine(Environment.GetEnvironmentVariable("NAM_EVIDENCE_ROOT") ?? Path.GetTempPath(),
            "published-region-" + Guid.NewGuid().ToString("N"));
        string inputs = Path.Combine(root, "inputs");
        Directory.CreateDirectory(Path.Combine(inputs, "runtime"));
        await PrepareInputsAsync(inputs).ConfigureAwait(true);
        string build = Path.Combine(root, "build");
        foreach (string[] command in (string[][])[["restore", "--force", "--no-cache"], ["build", "--no-restore", "-c", "Release", "--disable-build-servers"]])
        {
            await RunAsync("dotnet", [command[0], Path.Combine(inputs, "PublishedRegionWorker.csproj"), $"-p:ArtifactsPath={build}", "--nologo", "-v", "minimal", .. command[1..]],
                inputs, null, (int)TestDeadline.Hang.TotalMilliseconds, command[0]).ConfigureAwait(true);
        }

        string candidate = typeof(NativeRegion).Assembly.Location;
        string[] variants = ["Published", "Candidate"];
        foreach (string variant in variants)
        {
            string directory = Path.Combine(root, variant);
            Directory.CreateDirectory(directory);
            foreach (string file in Directory.EnumerateFiles(Path.Combine(build, "bin", "PublishedRegionWorker", "release")))
            {
                bool swap = string.Equals(variant, "Candidate", StringComparison.Ordinal) && string.Equals(Path.GetFileName(file), Dll, StringComparison.Ordinal);
                File.Copy(swap ? candidate : file, Path.Combine(directory, Path.GetFileName(file)));
            }

            (_, string identityOutput) = await RunAsync("dotnet", [Path.Combine(directory, "PublishedRegionWorker.dll"), "--identity"],
                inputs, null, (int)TestDeadline.Hang.TotalMilliseconds, "identity-" + variant).ConfigureAwait(true);
            using JsonDocument identity = JsonDocument.Parse(identityOutput);
            JsonElement actual = identity.RootElement;
            Assert.Equal(RuntimeInformation.FrameworkDescription, actual.GetProperty("Framework").GetString());
            Assert.Equal(RuntimeInformation.RuntimeIdentifier, actual.GetProperty("Rid").GetString());
            // Full paths: on Windows the evidence root may arrive with forward slashes, the runtime reports backslashes.
            Assert.Equal(Path.GetFullPath(Path.Combine(directory, Dll)), Path.GetFullPath(actual.GetProperty("RuntimePath").GetString()!));
            if (string.Equals(variant, "Published", StringComparison.Ordinal))
                Assert.Equal(RuntimeSha256, Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(Path.Combine(directory, Dll)).ConfigureAwait(true))));
        }

        bool candidateFloors = true;
        foreach ((string mode, double ceiling, bool useMedian) in new[] { ("Controlled", 1.10, true), ("Default", 1.25, false) })
        {
            // Controlled gates on the summed CPU-time ratio's median; Default on the best-sample Region CPU-time ratio's geometric
            // mean (background tier-up JIT inflates sums). The other ratios are printed beside it and do not gate.
            List<double> summed = [], best = [], wall = [];
            for (int pair = 0; pair < 8; pair++)
            {
                Dictionary<string, (double Wall, double Summed, double Best)> member = [];
                foreach (string variant in pair % 2 == 0 ? variants : [.. variants.Reverse()])
                {
                    (bool passed, double wallTotal, double summedTotal, double bestSample) = await RunPairMemberAsync(mode, pair, variant, root).ConfigureAwait(true);
                    candidateFloors &= passed || !string.Equals(variant, "Candidate", StringComparison.Ordinal);
                    member[variant] = (wallTotal, summedTotal, bestSample);
                }

                (double candidateWall, double candidateSummed, double candidateBest) = member["Candidate"];
                (double publishedWall, double publishedSummed, double publishedBest) = member["Published"];
                summed.Add(candidateSummed / publishedSummed);
                best.Add(candidateBest / publishedBest);
                wall.Add(candidateWall / publishedWall);
                _output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"{mode} pair {pair}: summed {ClockName} ratio {summed[^1]:F3}, best-sample Region {ClockName} ratio {best[^1]:F3}, wall-time ratio {wall[^1]:F3}"));
            }

            string statisticName = useMedian ? "median" : "geometric mean";
            double summedStatistic = Statistic(summed, useMedian), bestStatistic = Statistic(best, useMedian), wallStatistic = Statistic(wall, useMedian);
            string gatedName = useMedian ? $"summed {ClockName} ratio" : $"best-sample Region {ClockName} ratio";
            double gated = useMedian ? summedStatistic : bestStatistic;
            _output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{mode}: candidate/published {gatedName} {gated:F3} ({statisticName}, gated, ceiling {ceiling:F2}); summed {ClockName} ratio {summedStatistic:F3}, best-sample Region {ClockName} ratio {bestStatistic:F3}, wall-time ratio {wallStatistic:F3} ({statisticName}, reported)"));
            Assert.True(gated <= ceiling, string.Create(CultureInfo.InvariantCulture, $"{mode} candidate/published {gatedName} {gated:F3} ({statisticName}) exceeds {ceiling:F2}."));
        }

        Assert.True(candidateFloors, "A candidate worker missed the Region floor.");
    }

    private static async Task PrepareInputsAsync(string inputs)
    {
        string source = RepositoryTestPaths.Root;
        string package = Path.Combine(inputs, "published.nupkg");
        using (HttpClient client = new())
        {
            await File.WriteAllBytesAsync(package, await client.GetByteArrayAsync(new Uri(PackageUrl)).ConfigureAwait(true)).ConfigureAwait(true);
        }

        Assert.Equal(PackageSha256, Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(package).ConfigureAwait(true))));
        string runtime = Path.Combine(inputs, "runtime", Dll);
        using (ZipArchive zip = await ZipFile.OpenReadAsync(package).ConfigureAwait(true))
        {
            await (zip.GetEntry(RuntimeEntry) ?? throw new FileNotFoundException(RuntimeEntry)).ExtractToFileAsync(runtime).ConfigureAwait(true);
        }

        Assert.Equal(RuntimeSha256, Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(runtime).ConfigureAwait(true))));
        foreach (string file in new[] { "Directory.Build.props", "BannedSymbols.txt", ".editorconfig" })
            File.Copy(Path.Combine(source, file), Path.Combine(inputs, file));
        File.Copy(Path.Combine(source, "Supprocom.NativeAllocationManagement.Performance", "AllocatorPerformanceRegression.cs"), Path.Combine(inputs, "AllocatorPerformanceRegression.cs"));
        File.Copy(Path.Combine(source, "Supprocom.NativeAllocationManagement.Performance", "PairedBenchmarkStatistics.cs"), Path.Combine(inputs, "PairedBenchmarkStatistics.cs"));
        string studentT = await File.ReadAllTextAsync(Path.Combine(source, "SharedContract", "StudentT.cs")).ConfigureAwait(true);
        await File.WriteAllTextAsync(
            Path.Combine(inputs, "StudentT.cs"),
            studentT
                .Replace("public static class StudentT", "internal static class StudentT", StringComparison.Ordinal)
                .Replace("Math.Max(degreesOfFreedom, 0)", "degreesOfFreedom", StringComparison.Ordinal)).ConfigureAwait(true);
        string worker = Path.Combine(source, ".github", "ci", "published-region");
        File.Copy(Path.Combine(worker, "Program.cs"), Path.Combine(inputs, "Program.cs"));
        File.Copy(Path.Combine(worker, "PublishedRegionWorker.csproj.in"), Path.Combine(inputs, "PublishedRegionWorker.csproj"));
    }

    private async Task<(bool Passed, double WallTotal, double SummedTotal, double BestSample)> RunPairMemberAsync(string mode, int pair, string variant, string root)
    {
        string name = $"{mode}-{pair}-{variant}";
        string cpuPath = Path.Combine(root, name + ".cpu.json");
        Dictionary<string, string?> environment = new(StringComparer.Ordinal) { ["NAM_REGION_CPU_EVIDENCE"] = cpuPath };
        foreach (string key in Environment.GetEnvironmentVariables().Keys)
        {
            if (AllocatorPerformanceRegressionTests.IsJitSetting(key))
                environment[key] = null;
        }

        if (string.Equals(mode, "Controlled", StringComparison.Ordinal))
        {
            environment["DOTNET_TieredCompilation"] = "0";
            environment["DOTNET_TieredPGO"] = "0";
        }

        DateTimeOffset started = DateTimeOffset.UtcNow;
        (int exit, string output) = await RunAsync("dotnet", [Path.Combine(root, variant, "PublishedRegionWorker.dll")], root, environment, (int)TestDeadline.Hang.TotalMilliseconds, name, allowedExit: 3).ConfigureAwait(true);
        DateTimeOffset ended = DateTimeOffset.UtcNow;
        _output.WriteLine(name + ": " + output.Trim());
        using (JsonDocument cpu = JsonDocument.Parse(await File.ReadAllTextAsync(cpuPath).ConfigureAwait(true)))
        {
            double processor = cpu.RootElement.GetProperty("ProcessorMilliseconds").GetDouble();
            Assert.True(double.IsFinite(processor) && processor > 0, $"{name} recorded {processor} ms of CPU.");
            Assert.InRange(cpu.RootElement.GetProperty("ObservedAt").GetDateTimeOffset(), started, ended);
        }

        using JsonDocument report = JsonDocument.Parse(output);
        JsonElement value = report.RootElement;
        Assert.Equal(512, value.GetProperty("Iterations").GetInt32());
        Assert.Equal(8, value.GetProperty("SampleCount").GetInt32());
        Assert.Equal(1.10, value.GetProperty("MinimumSpeedup").GetDouble());
        string knob = string.Equals(mode, "Controlled", StringComparison.Ordinal) ? "0" : "unset";
        Assert.Equal(knob, value.GetProperty("TieredCompilation").GetString());
        Assert.Equal(knob, value.GetProperty("TieredPgo").GetString());
        JsonElement[] pairs = [.. value.GetProperty("Pairs").EnumerateArray()];
        Assert.Equal(8, pairs.Length);
        List<double> speedups = [], clockSpeedups = [];
        double clockRegion = 0, clockManaged = 0;
        string clock = OperatingSystem.IsWindows() ? "ElapsedMilliseconds" : "CpuMilliseconds";
        double regionTotal = 0, managedTotal = 0, regionBest = double.MaxValue;
        for (int index = 0; index < pairs.Length; index++)
        {
            JsonElement sample = pairs[index];
            Assert.Equal(index, sample.GetProperty("Sample").GetInt32());
            Assert.Equal(index % 2 == 0 ? "ArrayPool-Region" : "Region-ArrayPool", sample.GetProperty("Order").GetString());
            JsonElement managed = sample.GetProperty("ArrayPool");
            JsonElement native = sample.GetProperty("Region");
            Assert.Equal("NativeRegion", native.GetProperty("Implementation").GetString());
            Assert.Equal("ArrayPool", managed.GetProperty("Implementation").GetString());
            Assert.Equal(0, native.GetProperty("ManagedAllocatedBytes").GetInt64());
            Assert.Equal(0, native.GetProperty("FreshSegmentCount").GetInt64());
            foreach (JsonElement side in new[] { managed, native })
            {
                Assert.Equal(9_025_015_936_285_474_816, side.GetProperty("Checksum").GetInt64());
                Assert.Equal(18_612_224, side.GetProperty("LogicalBytes").GetInt64());
                Assert.Equal(0, side.GetProperty("Gen0Collections").GetInt32());
                Assert.Equal(0, side.GetProperty("Gen1Collections").GetInt32());
                Assert.Equal(0, side.GetProperty("Gen2Collections").GetInt32());
                Assert.InRange(side.GetProperty("Attempt").GetInt32(), 1, 3);
                Assert.True(side.GetProperty("ElapsedMilliseconds").GetDouble() >= 10);
            }

            double managedMilliseconds = managed.GetProperty("ElapsedMilliseconds").GetDouble();
            double nativeMilliseconds = native.GetProperty("ElapsedMilliseconds").GetDouble();
            AssertReported(managedMilliseconds / nativeMilliseconds, sample, "Speedup");
            speedups.Add(managedMilliseconds / nativeMilliseconds);
            regionTotal += nativeMilliseconds;
            managedTotal += managedMilliseconds;
            double managedClock = managed.GetProperty(clock).GetDouble(), nativeClock = native.GetProperty(clock).GetDouble();
            Assert.True(managedClock > 0 && nativeClock > 0, $"{name} sample {index} measured no {clock}.");
            clockSpeedups.Add(managedClock / nativeClock);
            clockRegion += nativeClock;
            clockManaged += managedClock;
            regionBest = Math.Min(regionBest, nativeClock);
        }

        // The report's arithmetic and verdict are recomputed from its samples, never trusted.
        speedups.Sort();
        double median = (speedups[3] + speedups[4]) / 2;
        double aggregate = managedTotal / regionTotal;
        AssertReported(median, value, "MedianSpeedup");
        AssertReported(aggregate, value, "AggregateSpeedup");
        AssertReported(regionTotal, value, "RegionElapsedMilliseconds");
        AssertReported(managedTotal, value, "ArrayPoolElapsedMilliseconds");
        // With tiering on, the first samples run unoptimized code and dominate the total, so Default holds only the median.
        bool passed = median >= 1.10 && (mode is "Default" || aggregate >= 1.10);
        Assert.Equal(passed, value.GetProperty("Passed").GetBoolean());
        Assert.Equal(passed ? 0 : 3, exit);
        // The floor the gate holds the candidate to is the same rule on the load-robust clock; the worker's own wall verdict is only checked above.
        clockSpeedups.Sort();
        bool floor = (clockSpeedups[3] + clockSpeedups[4]) / 2 >= 1.10 && (mode is "Default" || clockManaged / clockRegion >= 1.10);
        return (floor, regionTotal, clockRegion, regionBest);
    }

    // The worker records process CPU time (Environment.CpuUsage.TotalTime: user and kernel, so page faults and mapping count) beside
    // wall time. CPU time leaves out time a thread is descheduled, which load inflates for whichever process loses the CPU; it also
    // leaves out time blocked or waiting, which is acceptable here: the measured Region loop runs on one thread with an unbudgeted
    // region whose kernel takes no lock (NativeRegionSimpleTests scans it), and nothing else contends the large-block cache gate.
    // Windows' coarse process-time ticks cannot resolve a 7 ms sample, so there (unloaded CI runners) wall time is the clock.
    private static string ClockName => OperatingSystem.IsWindows() ? "wall-time" : "CPU-time";

    private static double Statistic(List<double> ratios, bool median)
    {
        List<double> sorted = [.. ratios.Order()];
        return median ? (sorted[3] + sorted[4]) / 2 : Math.Exp(sorted.Average(Math.Log));
    }

    private static void AssertReported(double expected, JsonElement report, string property)
    {
        double reported = report.GetProperty(property).GetDouble();
        Assert.True(Math.Abs(reported - expected) <= 1e-12 * Math.Max(1, Math.Abs(expected)), $"{property} {reported} differs from {expected} recomputed from the samples.");
    }

    private static async Task<(int Exit, string Output)> RunAsync(string file, string[] arguments, string directory, Dictionary<string, string?>? environment,
        int timeoutMilliseconds, string name, int allowedExit = 0)
    {
        ProcessStartInfo start = new(file) { WorkingDirectory = directory, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string argument in arguments)
            start.ArgumentList.Add(argument);
        foreach ((string key, string? value) in environment ?? [])
        {
            if (value is null)
                start.Environment.Remove(key);
            else
                start.Environment[key] = value;
        }

        AllocatorPerformanceRegressionTests.WorkerResult result = await AllocatorPerformanceRegressionTests.RunWorkerProcessAsync(
            start, arguments[0], name, retain: false, timeoutMilliseconds, _ => { }).ConfigureAwait(true);
        Assert.True(result.ExitCode == 0 || result.ExitCode == allowedExit, $"{name} exited {result.ExitCode}: {result.StandardOutput}{result.StandardError}");
        Assert.Empty(result.StandardError);
        return (result.ExitCode, result.StandardOutput);
    }
}

// A test CI runs in its own step: it runs only when the named variable is "1".
[AttributeUsage(AttributeTargets.Method)]
internal sealed class EnvironmentFactAttribute : FactAttribute
{
    public EnvironmentFactAttribute(string variable)
    {
        Variable = variable;
        if (!string.Equals(Environment.GetEnvironmentVariable(variable), "1", StringComparison.Ordinal))
            Skip = $"Set {variable}=1 to run this test.";
    }

    public string Variable { get; }
}
