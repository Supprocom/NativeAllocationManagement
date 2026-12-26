using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Supprocom.NativeAllocationManagement.Demos.VoxelChunkPipeline.SharedContract;

namespace Supprocom.NativeAllocationManagement.Demos.VoxelChunkPipeline.Harness;

internal static class CompilationGateHarness
{
    private static readonly JsonSerializerOptions OutputOptions = new(VoxelJson.Options)
    {
        WriteIndented = true
    };

    private static readonly Regex CompilerTiming = new(
        @"^\s*(?<milliseconds>\d+)\s+ms\s+Csc\s+1\s+calls?\s*$",
        RegexOptions.Multiline | RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture,
        TimeSpan.FromSeconds(1));

    internal static async Task<int> RunAsync(string[] args)
    {
        Options options = Options.Parse(args);
        DateTime startedUtc = DateTime.UtcNow;
        // UGG override: UGG7001
        // Why: Reading the commit hash must not stall the gate: after ten seconds git is killed and a TimeoutException ends the run.
        string commit = (await RunCommandAsync(
            "git",
            ["-C", options.RepositoryRoot, "rev-parse", "HEAD"],
            TimeSpan.FromSeconds(10)).ConfigureAwait(false)).StandardOutput.Trim();
        // UGG override: UGG7001
        // Why: Reading the SDK version must not stall the gate: after ten seconds dotnet is killed and a TimeoutException ends the run.
        string sdk = (await RunCommandAsync(
            "dotnet",
            ["--version"],
            TimeSpan.FromSeconds(10)).ConfigureAwait(false)).StandardOutput.Trim();

        string safeProject = Path.Combine(
            options.RepositoryRoot,
            "SafeCSharp",
            "SafeCSharp.csproj");
        string namProject = Path.Combine(
            options.RepositoryRoot,
            "NAM",
            "NAM.csproj");

        List<CompilationSample> warmups = [];
        List<CompilationSample> samples = [];
        for (int pair = 0; pair < options.WarmupPairs; pair++)
        {
            await CompilePairAsync(
                options,
                pair,
                CompilationGatePolicy.SafeRunsFirst(pair),
                safeProject,
                namProject,
                warmups).ConfigureAwait(false);
        }

        bool warmupGatePassed =
            CompilationGatePolicy.HasValidWarmups(
                warmups,
                options.WarmupPairs);
        if (!CompilationGatePolicy.CanStartMeasuredBuilds(
                warmupGatePassed))
        {
            CompilationGateSummary warmupFailure =
                CreateSummary(options, warmups, samples);
            await WriteReportAsync(
                options,
                commit,
                startedUtc,
                sdk,
                warmups,
                samples,
                warmupFailure).ConfigureAwait(false);
            return 3;
        }

        for (int pair = 0; pair < options.MeasuredPairs; pair++)
        {
            await CompilePairAsync(
                options,
                pair,
                CompilationGatePolicy.SafeRunsFirst(pair),
                safeProject,
                namProject,
                samples).ConfigureAwait(false);
        }

        CompilationGateSummary summary =
            CreateSummary(options, warmups, samples);
        await WriteReportAsync(
            options,
            commit,
            startedUtc,
            sdk,
            warmups,
            samples,
            summary).ConfigureAwait(false);
        return summary.GatePassed ? 0 : 3;
    }

    private static CompilationGateSummary CreateSummary(
        Options options,
        IReadOnlyList<CompilationSample> warmups,
        IReadOnlyList<CompilationSample> samples)
    {
        bool warmupGatePassed =
            CompilationGatePolicy.HasValidWarmups(
                warmups,
                options.WarmupPairs);
        bool measuredOrderGate =
            CompilationGatePolicy.HasBalancedMeasuredOrder(
                samples,
                options.MeasuredPairs);
        bool measuredCompleted =
            CompilationGatePolicy.HasCompletedMeasuredCompilations(
                samples,
                options.MeasuredPairs);
        CompilationSample[] safeSamples = samples
            .Where(sample => string.Equals(sample.Implementation, "SafeCSharp", StringComparison.Ordinal))
            .ToArray();
        CompilationSample[] namSamples = samples
            .Where(sample => string.Equals(sample.Implementation, "NAM", StringComparison.Ordinal))
            .ToArray();
        bool allCompleted =
            CompilationGatePolicy.AllCompilationsCompleted(
                warmupGatePassed,
                measuredCompleted);
        // UGG override: UGG4003
        // Why: This average runs only when every measured sample completed, which requires a compiler time above zero.
        double? safeMean = measuredCompleted
            ? safeSamples.Average(
                sample => sample.CompilerElapsedMilliseconds!.Value)
            : null;
        // UGG override: UGG4003
        // Why: This average runs only when every measured sample completed, which requires a compiler time above zero.
        double? namMean = measuredCompleted
            ? namSamples.Average(
                sample => sample.CompilerElapsedMilliseconds!.Value)
            : null;
        double? safeWallMean = measuredCompleted
            ? safeSamples.Average(sample => sample.WallElapsedMilliseconds)
            : null;
        double? namWallMean = measuredCompleted
            ? namSamples.Average(sample => sample.WallElapsedMilliseconds)
            : null;
        double? ratio = measuredCompleted && safeMean > 0
            ? namMean / safeMean
            : null;
        double? wallRatio = measuredCompleted && safeWallMean > 0
            ? namWallMean / safeWallMean
            : null;
        CompilationCompilerDiagnostics diagnostics = measuredCompleted
            ? new CompilationCompilerDiagnostics(
                SampleStandardDeviation(safeSamples),
                SampleStandardDeviation(namSamples),
                MeanForPosition(safeSamples, 0),
                MeanForPosition(safeSamples, 1),
                MeanForPosition(namSamples, 0),
                MeanForPosition(namSamples, 1))
            : default;
        bool childConfigurationGate =
            CompilationGatePolicy.HasRequiredChildConfiguration(
                warmups,
                samples,
                options.WarmupPairs,
                options.MeasuredPairs);
        bool compilerGate = measuredCompleted
            && ratio.HasValue
            && CompilationGatePolicy.IsWithinRatioLimit(ratio.Value);
        bool wallGate = measuredCompleted
            && wallRatio.HasValue
            && CompilationGatePolicy.IsWithinRatioLimit(wallRatio.Value);
        return new CompilationGateSummary(
            options.MeasuredPairs,
            CompilationGatePolicy.MaximumNamToSafeRatio,
            safeMean,
            namMean,
            safeWallMean,
            namWallMean,
            ratio,
            wallRatio,
            diagnostics,
            warmupGatePassed,
            allCompleted,
            childConfigurationGate,
            measuredOrderGate,
            compilerGate,
            wallGate,
            CompilationGatePolicy.AllGatesPassed(
                warmupGatePassed,
                childConfigurationGate,
                measuredOrderGate,
                compilerGate,
                wallGate));
    }

    private static async Task WriteReportAsync(
        Options options,
        string commit,
        DateTime startedUtc,
        string sdk,
        IReadOnlyList<CompilationSample> warmups,
        IReadOnlyList<CompilationSample> samples,
        CompilationGateSummary summary)
    {
        CompilationGateReport report = new(
            commit,
            startedUtc,
            DateTime.UtcNow,
            sdk,
            "Release",
            "Each command performs a single-project Rebuild without dependency builds. Build-server reuse and compiler sharing are disabled. NAM uses the built runtime and analyzer files. Each child process disables tiered compilation and tiered PGO. Both warmup builds must complete before measured builds start. Six measured pairs give each implementation three first positions. The Csc task ratio and command wall-time ratio must not exceed 1.10.",
            options.WarmupPairs,
            options.MeasuredPairs,
            options.PerCompilationTimeout.TotalMilliseconds,
            warmups,
            samples,
            summary);

        string? outputDirectory = Path.GetDirectoryName(options.OutputPath);
        if (!string.IsNullOrEmpty(outputDirectory))
        {
            Directory.CreateDirectory(outputDirectory);
        }

        await File.WriteAllTextAsync(
            options.OutputPath,
            JsonSerializer.Serialize(report, OutputOptions)).ConfigureAwait(false);
        Console.WriteLine(JsonSerializer.Serialize(summary, VoxelJson.Options));
        Console.WriteLine(options.OutputPath);
    }

    private static async Task CompilePairAsync(
        Options options,
        int pair,
        bool safeFirst,
        string safeProject,
        string namProject,
        List<CompilationSample> destination)
    {
        (string Name, string Project)[] order = safeFirst
            ? [("SafeCSharp", safeProject), ("NAM", namProject)]
            : [("NAM", namProject), ("SafeCSharp", safeProject)];
        for (int position = 0; position < order.Length; position++)
        {
            destination.Add(
                await CompileAsync(
                    options,
                    pair,
                    position,
                    order[position].Name,
                    order[position].Project).ConfigureAwait(false));
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "The compilation gate records any child-build failure as sample evidence instead of terminating the measurement series.")]
    private static async Task<CompilationSample> CompileAsync(
        Options options,
        int pair,
        int position,
        string implementation,
        string project)
    {
        DateTime startedUtc = DateTime.UtcNow;
        string[] arguments =
        [
            "build",
            project,
            "--configuration",
            "Release",
            "--no-restore",
            "--no-dependencies",
            "--disable-build-servers",
            "--nologo",
            "--verbosity",
            "quiet",
            "-consoleLoggerParameters:PerformanceSummary",
            "-target:Rebuild",
            "-property:UseSharedCompilation=false",
            "-property:CompilationBenchmark=true",
            "-property:GenerateDependencyFile=false",
            "-property:GenerateRuntimeConfigurationFiles=false",
            "-property:UseAppHost=false",
            "-property:OutputPath=" + Path.Combine(
                options.RepositoryRoot,
                "artifacts",
                "compilation-gate",
                implementation)
        ];
        PressureCompilationConfiguration childConfiguration =
            CompilationGatePolicy.RequiredChildCompilationConfiguration;
        string command = FormatCommand("dotnet", arguments);
        Stopwatch stopwatch = Stopwatch.StartNew();
        CommandResult result;
        try
        {
            result = await RunCommandAsync(
                "dotnet",
                arguments,
                options.PerCompilationTimeout,
                childConfiguration).ConfigureAwait(false);
        }
        catch (TimeoutException exception)
        {
            stopwatch.Stop();
            return new CompilationSample(
                pair,
                position,
                implementation,
                childConfiguration,
                startedUtc,
                stopwatch.Elapsed.TotalMilliseconds,
                null,
                CompilationOutcome.DeadlineExceeded,
                null,
                command,
                string.Empty,
                Tail(exception.Message));
        }
        catch (Exception exception)
        {
            stopwatch.Stop();
            return new CompilationSample(
                pair,
                position,
                implementation,
                childConfiguration,
                startedUtc,
                stopwatch.Elapsed.TotalMilliseconds,
                null,
                CompilationOutcome.HarnessFailure,
                null,
                command,
                string.Empty,
                Tail(exception.ToString()));
        }

        stopwatch.Stop();
        Match compilerTiming = CompilerTiming.Match(result.StandardOutput);
        double? compilerElapsed = compilerTiming.Success
            ? double.Parse(
                compilerTiming.Groups["milliseconds"].Value,
                CultureInfo.InvariantCulture)
            : null;
        CompilationOutcome outcome = result.ExitCode != 0
            ? CompilationOutcome.BuildFailure
            : compilerElapsed.HasValue
                ? CompilationOutcome.Completed
                : CompilationOutcome.HarnessFailure;
        return new CompilationSample(
            pair,
            position,
            implementation,
            childConfiguration,
            startedUtc,
            stopwatch.Elapsed.TotalMilliseconds,
            compilerElapsed,
            outcome,
            result.ExitCode,
            command,
            Tail(result.StandardOutput),
            Tail(result.StandardError));
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "A best-effort process kill cannot replace the original timeout failure.")]
    private static async Task<CommandResult> RunCommandAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        PressureCompilationConfiguration? childConfiguration = null)
    {
        ProcessStartInfo start = new(fileName)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        if (childConfiguration is { } configuration)
        {
            start.Environment["DOTNET_TieredCompilation"] =
                configuration.TieredCompilation;
            start.Environment["DOTNET_TieredPGO"] =
                configuration.TieredPgo;
        }

        using Process process = Process.Start(start)
            ?? throw new InvalidOperationException(
                $"Could not start '{fileName}'.");
        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
        Task<string> stderrTask = process.StandardError.ReadToEndAsync();
        using CancellationTokenSource timeoutSource = new(timeout);
        try
        {
            await process.WaitForExitAsync(timeoutSource.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception)
        {
            // UGG override: UGG3106
            // Why: The process may already have ended when it is killed; a failed kill is ignored, and the TimeoutException below reports the overrun.
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch
            {
            }

            await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
            throw new TimeoutException(
                $"'{FormatCommand(fileName, arguments)}' exceeded "
                + $"{timeout.TotalMilliseconds.ToString(CultureInfo.InvariantCulture)} ms.",
                exception);
        }

        return new CommandResult(
            process.ExitCode,
            await stdoutTask.ConfigureAwait(false),
            await stderrTask.ConfigureAwait(false));
    }

    private static string FormatCommand(
        string fileName,
        IEnumerable<string> arguments)
    {
        return fileName
            + " "
            + string.Join(
                " ",
                arguments.Select(argument => argument.Any(char.IsWhiteSpace)
                    ? $"\"{argument.Replace("\"", "\\\"", StringComparison.Ordinal)}\""
                    : argument));
    }

    private static string Tail(string value)
    {
        // UGG override: UGG7001
        // Why: The report keeps only the last 4,096 characters of each build output or error text, so that the report stays small.
        const int maximumCharacters = 4_096;
        return value.Length <= maximumCharacters
            ? value
            : value[^maximumCharacters..];
    }

    private static double? SampleStandardDeviation(
        CompilationSample[] samples)
    {
        // UGG override: UGG7001
        // Why: A spread needs at least two samples.
        if (samples.Length < 2
            || samples.Any(
                static sample =>
                    !sample.CompilerElapsedMilliseconds.HasValue))
        {
            return null;
        }

        // UGG override: UGG4003
        // Why: The method returned null above if any of these samples lacked a compiler time.
        double mean = samples.Average(
            static sample =>
                sample.CompilerElapsedMilliseconds!.Value);
        double sum = samples.Sum(sample =>
        {
            // UGG override: UGG4003
            // Why: The method returned null above if any of these samples lacked a compiler time.
            double delta =
                sample.CompilerElapsedMilliseconds!.Value - mean;
            return delta * delta;
        });
        return Math.Sqrt(sum / (samples.Length - 1));
    }

    private static double? MeanForPosition(
        IReadOnlyList<CompilationSample> samples,
        int position)
    {
        CompilationSample[] positionSamples = samples
            .Where(sample => sample.Position == position)
            .ToArray();
        // UGG override: UGG4003
        // Why: This average runs only after every sample at this position was found to have a compiler time.
        return positionSamples.Length > 0
            && positionSamples.All(
                static sample =>
                    sample.CompilerElapsedMilliseconds.HasValue)
            ? positionSamples.Average(
                static sample =>
                    sample.CompilerElapsedMilliseconds!.Value)
            : null;
    }

    private sealed record Options(
        string RepositoryRoot,
        string OutputPath,
        int WarmupPairs,
        int MeasuredPairs,
        TimeSpan PerCompilationTimeout)
    {
        internal static Options Parse(string[] args)
        {
            Dictionary<string, string> values = new(StringComparer.Ordinal);
            for (int index = 0; index < args.Length; index++)
            {
                if (string.Equals(args[index], "--compile-gate", StringComparison.Ordinal))
                {
                    continue;
                }

                if (!args[index].StartsWith("--", StringComparison.Ordinal)
                    || index + 1 >= args.Length)
                {
                    throw new ArgumentException(
                        $"Unknown compilation-gate argument '{args[index]}'.",
                        nameof(args));
                }

                values[args[index]] = args[++index];
            }

            string repositoryRoot = Required(values, "--repo");
            string output = Required(values, "--output");
            int warmups = values.TryGetValue("--warmup-pairs", out string? warmup)
                ? int.Parse(warmup, CultureInfo.InvariantCulture)
                : CompilationGatePolicy.DefaultWarmupPairCount;
            int pairs = values.TryGetValue("--pairs", out string? pairCount)
                ? int.Parse(pairCount, CultureInfo.InvariantCulture)
                : CompilationGatePolicy.DefaultMeasuredPairCount;
            int timeoutMilliseconds = values.TryGetValue(
                "--compile-timeout-ms",
                out string? timeout)
                ? int.Parse(timeout, CultureInfo.InvariantCulture)
                : 30_000;
            if (warmups
                    != CompilationGatePolicy.DefaultWarmupPairCount
                || !CompilationGatePolicy.IsValidMeasuredPairCount(pairs)
                || timeoutMilliseconds <= 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(args),
                    "The compilation gate requires one warmup pair, a positive even measured count, and a positive timeout.");
            }

            return new Options(
                Path.GetFullPath(repositoryRoot),
                Path.GetFullPath(output),
                warmups,
                pairs,
                TimeSpan.FromMilliseconds(timeoutMilliseconds));
        }

        private static string Required(
            Dictionary<string, string> values,
            string key)
        {
            return values.TryGetValue(key, out string? value)
                && !string.IsNullOrWhiteSpace(value)
                ? value
                : throw new ArgumentException(
                    $"The compilation gate requires '{key}'.",
                    nameof(values));
        }
    }

    private readonly record struct CommandResult(
        int ExitCode,
        string StandardOutput,
        string StandardError);
}
