using System.Buffers;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Supprocom.NativeAllocationManagement;
using Supprocom.NativeAllocationManagement.Analyzers;

namespace Supprocom.NativeAllocationManagement.Performance;

internal static class Program
{
    // UGG override: UGG7001
    // Why: A fixed number of generated projects in the test solution; changing it would make results incomparable with earlier runs.
    private const int CorpusProjects = 8;
    // UGG override: UGG7001
    // Why: A fixed number of methods in each generated project; changing it would make results incomparable with earlier runs.
    private const int MethodsPerProject = 12;
    // UGG override: UGG7001
    // Why: A fixed number of iterations of each allocation workload; changing it would make results incomparable with earlier runs.
    private const int WorkloadIterations = 500;
    // UGG override: UGG7001
    // Why: A fixed size of this workload; changing it would make results incomparable with earlier runs.
    private const int CoordinateElements = 8_192;
    // UGG override: UGG7001
    // Why: A fixed size of this workload; changing it would make results incomparable with earlier runs.
    private const int VoxelElements = 4_096;
    // UGG override: UGG7001
    // Why: A fixed size of this workload; changing it would make results incomparable with earlier runs.
    private const int UploadElements = 16_384;
    // UGG override: UGG7001
    // Why: Each iteration handles three arrays, coordinates, voxels and upload bytes, and each counts as one operation.
    private const int WorkloadOperationsPerIteration = 3;
    private static readonly string[] WorkloadNames = ["managed-array", "array-pool", "native-pool", "native-region", "native-arena"];
    private static int _sink;

    private static async Task<int> Main(string[] args)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;

        if (args.Length != 0 && string.Equals(args[0], "--compiler-cost-worker", StringComparison.Ordinal))
        {
            throw new ArgumentException("SDK compiler cost measurements require the Roslyn-free Supprocom.NativeAllocationManagement.CompilerHost executable.", nameof(args));
        }

        if (args is ["--analyzer-cancellation-worker", "--response", string cancellationResponse, "--project-directory", string projectDirectory])
        {
            return await NativeAnalyzerCancellationWorker.RunAsync(cancellationResponse, projectDirectory).ConfigureAwait(false);
        }

        if (args is ["--allocator-regression-worker", "--kind", "Region"])
        {
            RegionRegressionReport report =
                AllocatorPerformanceRegression.RunRegion();
            Console.WriteLine(JsonSerializer.Serialize(report));
            return report.Passed ? 0 : 3;
        }

        if (args is ["--allocator-regression-worker", "--kind", "Arena"])
        {
            ArenaRegressionReport report =
                ArenaPerformanceRegression.Run();
            Console.WriteLine(JsonSerializer.Serialize(report));
            return report.Passed ? 0 : 3;
        }

        if (args is ["--allocator-regression-worker", "--kind", "ArenaScoped"])
        {
            ArenaScopedRegressionReport report =
                ArenaScopedPerformanceRegression.Run();
            Console.WriteLine(JsonSerializer.Serialize(report));
            return report.Passed ? 0 : 3;
        }

        if (args is ["--region-phase-comparison"])
        {
            NativeRegionPhaseReport report =
                NativeRegionPhaseBenchmark.Run();
            Console.WriteLine(JsonSerializer.Serialize(report));
            return report.ExactOutput ? 0 : 3;
        }

        if (args is ["--region-jit-probe"])
        {
            Console.WriteLine(NativeRegionJitProbe.Run());
            return 0;
        }

        if (args.Length != 0 && string.Equals(args[0], "--prepared-page-worker", StringComparison.Ordinal))
        {
            return NativePreparedPageMeasurement.RunCommand(args);
        }

        if (args.Length != 0 && string.Equals(args[0], "--layout-full-cost-worker", StringComparison.Ordinal))
        {
            return NativeLayoutFullCostMeasurement.RunCommand(args);
        }

        if (args.Length != 0 && string.Equals(args[0], "--ownership-full-cost-worker", StringComparison.Ordinal))
        {
            return NativeOwnershipFullCostMeasurement.RunCommand(args);
        }

        if (args is ["--detailed-counters-probe"])
        {
            return DetailedCountersProbe.Run();
        }

        if (args is ["--fill-returned-probe", { } fillReturnedKind])
        {
            return FillReturnedMemoryProbe.Run(fillReturnedKind);
        }

        if (args.Length != 0 && string.Equals(args[0], "--ownership-allocation-probe", StringComparison.Ordinal))
        {
            return NativeOwnershipAllocationProbe.RunCommand(args);
        }

        if (args.Length != 0 && string.Equals(args[0], "--admission-full-cost-worker", StringComparison.Ordinal))
        {
            return NativeAdmissionFullCostMeasurement.RunCommand(args);
        }

        if (args.Length != 0
            && args[0] is "--voxel-handoff" or "--voxel-handoff-worker")
        {
            return await VoxelHandoffBenchmark.RunCommandAsync(args).ConfigureAwait(false);
        }

        if (args.Length != 0
            && args[0] is "--native-builder" or "--native-builder-worker")
        {
            return await NativeBuilderBenchmark.RunCommandAsync(args).ConfigureAwait(false);
        }

        if (args.Length != 0
            && args[0] is "--native-builder-write"
                or "--native-builder-write-worker")
        {
            return await NativeBuilderWriteRegression.RunCommandAsync(args).ConfigureAwait(false);
        }

        if (args.Length != 0
            && args[0] is "--native-builder-pair"
                or "--native-builder-pair-worker")
        {
            return await NativeBuilderPairRegression.RunCommandAsync(args).ConfigureAwait(false);
        }

        if (args.Length != 0
            && args[0] is "--native-builder-state"
                or "--native-builder-state-worker")
        {
            return await NativeBuilderStateRegression.RunCommandAsync(args).ConfigureAwait(false);
        }

        if (args.Length != 0
            && args[0] is "--pooled-regression" or "--pooled-regression-worker")
        {
            return await PooledPerformanceRegression.RunCommandAsync(args).ConfigureAwait(false);
        }

        if (args.Length != 0 && string.Equals(args[0], "--shared-pool-rent", StringComparison.Ordinal))
        {
            return SharedPoolRentProbe.RunCommand(args);
        }

        if (args is ["--pool-size-class-probe"])
        {
            Console.WriteLine(JsonSerializer.Serialize(
                PoolSizeClassProbe.Run()));
            return 0;
        }

        if (args.Length != 0
            && string.Equals(args[0], "--pool-binary-comparison", StringComparison.Ordinal))
        {
            return PoolBinaryComparison.RunCommand(args);
        }

        if (args.Length != 0
            && args[0] is "--native-workspace-state"
                or "--native-workspace-state-worker"
                or "--native-workspace-state-pair-worker")
        {
            return await NativeWorkspaceStateBenchmark.RunCommandAsync(args).ConfigureAwait(false);
        }

        if (args is ["--native-workspace-worker", "--output", _])
        {
            return await NativeWorkspaceWorkerRegression.RunCommandAsync(
                args[2]).ConfigureAwait(false);
        }

        if (args is ["--native-pool-retirement", "--output", _])
        {
            return await NativePoolRetirementRegression.RunCommandAsync(
                args[2]).ConfigureAwait(false);
        }

        if (args is ["--scoped-recycle-probe"])
        {
            Console.WriteLine(
                JsonSerializer.Serialize(MeasureScopedRecycleProbe()));
            return 0;
        }

        if (args is ["--scoped-recycle-no-access-probe"])
        {
            Console.WriteLine(
                JsonSerializer.Serialize(
                    MeasureScopedRecycleProbe(includeAccess: false)));
            return 0;
        }

        if (args is ["--safe-recycle-probe"])
        {
            Console.WriteLine(
                JsonSerializer.Serialize(MeasureSafeRecycleProbe()));
            return 0;
        }

        if (args is ["--scoped-initialize-probe"])
        {
            Console.WriteLine(
                JsonSerializer.Serialize(
                    MeasureScopedRecycleProbe(
                        includeAccess: false)));
            return 0;
        }

        if (args is ["--native-access-probe"])
        {
            Console.WriteLine(
                JsonSerializer.Serialize(MeasureNativeAccessProbe()));
            return 0;
        }

        if (args is ["--scoped-phase-probe"])
        {
            Console.WriteLine(
                JsonSerializer.Serialize(MeasureScopedPhaseProbe()));
            return 0;
        }

        if (args is ["--workload", string workloadArgument])
        {
            Console.WriteLine(JsonSerializer.Serialize(MeasureSingleWorkload(workloadArgument)));
            return 0;
        }

        // These literals define an invariant Markdown evidence format, not localized UI text.
#pragma warning disable CA1303
        Console.WriteLine("# NativeAllocationManagement V1 performance evidence");
        Console.WriteLine();
        Console.WriteLine("Analyzer measurements retain a representative eight-project graph. Workload measurements run one workload per child process so GC, LOH, resident-memory, and native baselines are isolated.");
        Console.WriteLine();

        AnalyzerEvidence analyzer = await MeasureAnalyzerAsync().ConfigureAwait(false);
        Console.WriteLine("## Analyzer measurements");
        Console.WriteLine();
        Console.WriteLine("| case | elapsedMs | allocatedBytes | diagnostics | projects analyzed | operation blocks | cancellation |");
        Console.WriteLine("| --- | ---: | ---: | ---: | ---: | ---: | --- |");
        Console.WriteLine($"| cold | {analyzer.ColdElapsedMs:F2} | {analyzer.ColdAllocatedBytes} | {analyzer.ColdDiagnostics} | {analyzer.ColdProjectsAnalyzed} | {analyzer.ColdOperationBlocks} | no |");
        Console.WriteLine($"| changed-project incremental | {analyzer.IncrementalElapsedMs:F2} | {analyzer.IncrementalAllocatedBytes} | {analyzer.IncrementalDiagnostics} | {analyzer.IncrementalProjectsAnalyzed} of {analyzer.TotalProjects} | {analyzer.IncrementalOperationBlocks} of {analyzer.FullOperationBlocks} | no |");
        Console.WriteLine($"| cancellation | {analyzer.CancellationElapsedMs:F2} | n/a | n/a | n/a | n/a | {analyzer.CancellationObserved} |");
        Console.WriteLine();
        Console.WriteLine($"Representative graph: {analyzer.TotalProjects} versioned project models in a reference chain, {analyzer.FullOperationBlocks} cold method blocks with 2 NAM-heavy and 10 ordinary methods per project, and heavy method 0 in project {analyzer.ChangedProjectId} edited. The retained cache hit projects [{analyzer.CacheHitProjectIds}], invalidated and reanalyzed projects [{analyzer.ReanalyzedProjectIds}], and the aggregate consumed {analyzer.AggregateOperationBlocks} total blocks ({analyzer.AggregateOperationBlocks - analyzer.IncrementalOperationBlocks} cached, {analyzer.IncrementalOperationBlocks} reanalyzed).");
        Console.WriteLine();

        Console.WriteLine("## Isolated workload measurements");
        Console.WriteLine();
        Console.WriteLine("| workload | elapsedMs | throughputPerSecond | managedAllocatedBytes | gen0 | gen1 | gen2 | lohSizeBeforeForcedGc | lohSizeAfterForcedGc | lohSizeDeltaAfterForcedGc | nativeBytesBefore | peakNativeBytes | peakRetainedNativeBytes | peakRetiredNativeBytes | trimmedNativeBytes | finalRetainedNativeBytes | finalRetiredNativeBytes | finalNativeBytes | directBoundaryNs | accessBoundaryNs | readBoundaryNs | callbackBodyNs | boundaryMinusBodyNs | peakResidentBytes |");
        Console.WriteLine("| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |");
#pragma warning restore CA1303
        foreach (string workloadName in WorkloadNames)
        {
            WorkloadEvidence workload = await MeasureIsolatedWorkloadAsync(workloadName).ConfigureAwait(false);
            Console.WriteLine($"| {workload.Name} | {workload.ElapsedMs:F2} | {workload.ThroughputPerSecond:F2} | {workload.ManagedAllocatedBytes} | {workload.Gen0Collections} | {workload.Gen1Collections} | {workload.Gen2Collections} | {workload.LohSizeBeforeForcedGc} | {workload.LohSizeAfterForcedGc} | {workload.LohSizeDeltaAfterForcedGc} | {workload.NativeBytesBefore} | {workload.PeakNativeBytes} | {workload.PeakRetainedNativeBytes} | {workload.PeakRetiredNativeBytes} | {workload.TrimmedNativeBytes} | {workload.FinalRetainedNativeBytes} | {workload.FinalRetiredNativeBytes} | {workload.FinalNativeBytes} | {workload.DirectBoundaryNanoseconds:F2} | {workload.AccessBoundaryNanoseconds:F2} | {workload.ReadBoundaryNanoseconds:F2} | {workload.CallbackBodyNanoseconds:F2} | {workload.BoundaryMinusBodyNanoseconds:F2} | {workload.PeakResidentBytes} |");
        }

        GC.KeepAlive(_sink);
        return 0;
    }

    private static async Task<AnalyzerEvidence> MeasureAnalyzerAsync()
    {
        RepresentativeSolution solution = CreateRepresentativeSolution();

        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        long coldAllocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
        Stopwatch coldClock = Stopwatch.StartNew();
        ProjectAnalysis[] coldResults = await Task.WhenAll(
            solution.Projects.Select(project => AnalyzeProjectAsync(project, CancellationToken.None))).ConfigureAwait(false);
        coldClock.Stop();
        long coldAllocated = GC.GetTotalAllocatedBytes(precise: true) - coldAllocatedBefore;
        int fullOperationBlocks = coldResults.Sum(result => result.OperationBlocks);

        int changedProjectId = CorpusProjects / 2;
        ProjectModel changedProject = solution.Projects[changedProjectId];
        RepresentativeSolution editedSolution = CreateEditedSolution(solution, changedProjectId);
        AnalysisCache cache = new(coldResults);
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        long incrementalAllocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
        Stopwatch incrementalClock = Stopwatch.StartNew();
        List<ProjectAnalysis> aggregateResults = [];
        List<int> cacheHitProjects = [];
        List<int> reanalyzedProjects = [];
        foreach (ProjectModel project in editedSolution.Projects)
        {
            if (cache.TryGet(project, out ProjectAnalysis? cached) && cached is not null)
            {
                aggregateResults.Add(cached);
                cacheHitProjects.Add(project.Id);
                continue;
            }

            ProjectAnalysis analyzed = await AnalyzeProjectAsync(project, CancellationToken.None).ConfigureAwait(false);
            cache.Store(analyzed);
            aggregateResults.Add(analyzed);
            reanalyzedProjects.Add(project.Id);
        }

        int aggregateDiagnostics = aggregateResults.Sum(result => result.Diagnostics.Length);
        int aggregateOperationBlocks = aggregateResults.Sum(result => result.OperationBlocks);
        incrementalClock.Stop();
        long incrementalAllocated = GC.GetTotalAllocatedBytes(precise: true) - incrementalAllocatedBefore;

        int expectedCacheHits = editedSolution.Projects.Count(project =>
            ReferenceEquals(project.Compilation, solution.Projects[project.Id].Compilation));
        int expectedReanalyzed = editedSolution.Projects.Count - expectedCacheHits;
        if (cacheHitProjects.Count != expectedCacheHits
            || reanalyzedProjects.Count != expectedReanalyzed
            || aggregateOperationBlocks != fullOperationBlocks
            || !cacheHitProjects.SequenceEqual(editedSolution.Projects
                .Where(project => ReferenceEquals(project.Compilation, solution.Projects[project.Id].Compilation))
                .Select(project => project.Id))
            || !reanalyzedProjects.SequenceEqual(editedSolution.Projects
                .Where(project => !ReferenceEquals(project.Compilation, solution.Projects[project.Id].Compilation))
                .Select(project => project.Id)))
        {
            throw new InvalidOperationException("The retained incremental cache did not produce the expected identity and aggregate counts.");
        }

        using CancellationTokenSource cancellation = new();
        await cancellation.CancelAsync().ConfigureAwait(false);
        Stopwatch cancellationClock = Stopwatch.StartNew();
        bool cancellationObserved;
        try
        {
            _ = await AnalyzeAsync(changedProject.Compilation, cancellation.Token).ConfigureAwait(false);
            cancellationObserved = false;
        }
        catch (OperationCanceledException)
        {
            cancellationObserved = true;
        }

        cancellationClock.Stop();
        return new AnalyzerEvidence(
            coldClock.Elapsed.TotalMilliseconds,
            coldAllocated,
            coldResults.Sum(result => result.Diagnostics.Length),
            incrementalClock.Elapsed.TotalMilliseconds,
            incrementalAllocated,
            aggregateDiagnostics,
            cancellationClock.Elapsed.TotalMilliseconds,
            cancellationObserved,
            solution.Projects.Count,
            changedProjectId,
            fullOperationBlocks,
            coldResults.Sum(result => result.OperationBlocks),
            reanalyzedProjects.Sum(projectId => aggregateResults.First(result => result.ProjectId == projectId).OperationBlocks),
            cacheHitProjects.Count,
            reanalyzedProjects.Count,
            string.Join(",", cacheHitProjects),
            string.Join(",", reanalyzedProjects),
            aggregateOperationBlocks);
    }

    private static async Task<ProjectAnalysis> AnalyzeProjectAsync(
        ProjectModel project,
        CancellationToken cancellationToken)
    {
        OperationBlockCounterAnalyzer counter = new();
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(project.Compilation, cancellationToken, counter).ConfigureAwait(false);
        return new ProjectAnalysis(project.Id, project.Compilation, diagnostics, counter.Count);
    }

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(
        CSharpCompilation compilation,
        CancellationToken cancellationToken,
        params DiagnosticAnalyzer[] additionalAnalyzers)
    {
        DiagnosticAnalyzer[] analyzers =
        [
            new NativeAllocationAnalyzer(),
            new NativeBuilderWriteAnalyzer(),
            .. additionalAnalyzers
        ];
        CompilationWithAnalyzers analyzed = compilation.WithAnalyzers(ImmutableArray.CreateRange(analyzers));
        return await analyzed.GetAnalyzerDiagnosticsAsync(cancellationToken).ConfigureAwait(false);
    }

    private static RepresentativeSolution CreateRepresentativeSolution()
    {
        List<ProjectModel> projects = [];
        MetadataReference[] commonReferences =
        [
            .. GetTrustedPlatformReferences(),
            MetadataReference.CreateFromFile(typeof(NativePool<int>).Assembly.Location)
        ];

        for (int project = 0; project < CorpusProjects; project++)
        {
            SyntaxTree tree = CSharpSyntaxTree.ParseText(
                CreateCorpusSource(project),
                new CSharpParseOptions(LanguageVersion.CSharp13),
                $"Project{project}.cs");
            List<MetadataReference> references = [.. commonReferences];
            if (projects.Count > 0)
            {
                references.Add(projects[^1].Compilation.ToMetadataReference());
            }

            CSharpCompilation compilation = CSharpCompilation.Create(
                $"NativeAllocationPerformanceProject{project}",
                [tree],
                references,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true));
            projects.Add(new ProjectModel(project, compilation, tree));
        }

        return new RepresentativeSolution(projects);
    }

    private static RepresentativeSolution CreateEditedSolution(
        RepresentativeSolution original,
        int changedProjectId)
    {
        List<ProjectModel> projects = [];
        MetadataReference[] commonReferences =
        [
            .. GetTrustedPlatformReferences(),
            MetadataReference.CreateFromFile(typeof(NativePool<int>).Assembly.Location)
        ];

        for (int project = 0; project < original.Projects.Count; project++)
        {
            if (project < changedProjectId)
            {
                projects.Add(original.Projects[project]);
                continue;
            }

            SyntaxTree tree = CSharpSyntaxTree.ParseText(
                CreateCorpusSource(project, editHeavyMethod: project == changedProjectId),
                new CSharpParseOptions(LanguageVersion.CSharp13),
                $"Project{project}.edited.cs");
            List<MetadataReference> references = [.. commonReferences];
            if (projects.Count > 0)
            {
                references.Add(projects[^1].Compilation.ToMetadataReference());
            }

            CSharpCompilation compilation = CSharpCompilation.Create(
                $"NativeAllocationPerformanceProject{project}.Edited",
                [tree],
                references,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true));
            projects.Add(new ProjectModel(project, compilation, tree));
        }

        return new RepresentativeSolution(projects);
    }

    private static string CreateCorpusSource(int project, bool editHeavyMethod = false)
    {
        StringBuilder source = new();
        source.AppendLine("using Supprocom.NativeAllocationManagement;");
        source.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"public static class CorpusProject{project} {{");
        for (int method = 0; method < MethodsPerProject; method++)
        {
            // UGG override: UGG7001
            // Why: The first two methods of each generated project use a native pool; the others only return a number.
            if (method < 2)
            {
                int value = editHeavyMethod && method == 0 ? 1 : 0;
                source.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"public static void Method{method}() {{ NativePool<int> pool = new(); Pooled<int> value = pool.Rent(1, static writer => writer.Fill(default!)); value.Access(static view => view[0] = {value}); value.Dispose(); pool.Dispose(); }}");
            }
            else
            {
                source.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"public static int Method{method}() => {project} + {method};");
            }
        }

        source.AppendLine("}");
        return source.ToString();
    }

    private static IEnumerable<MetadataReference> GetTrustedPlatformReferences()
    {
        string trustedAssemblies = AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string
            ?? throw new InvalidOperationException("The runtime did not expose trusted platform assemblies.");
        return trustedAssemblies.Split(Path.PathSeparator).Select(path => MetadataReference.CreateFromFile(path));
    }

    private static async Task<WorkloadEvidence> MeasureIsolatedWorkloadAsync(string workloadName)
    {
        string processPath = Environment.ProcessPath
            ?? throw new InvalidOperationException("The performance process path was unavailable.");
        using Process process = new();
        process.StartInfo = new ProcessStartInfo
        {
            FileName = processPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        if (string.Equals(Path.GetFileNameWithoutExtension(processPath), "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            process.StartInfo.ArgumentList.Add(typeof(Program).Assembly.Location);
        }

        process.StartInfo.ArgumentList.Add("--workload");
        process.StartInfo.ArgumentList.Add(workloadName);
        if (!process.Start())
        {
            throw new InvalidOperationException($"Could not start isolated workload '{workloadName}'.");
        }

        Task<string> outputTask = process.StandardOutput.ReadToEndAsync();
        Task<string> errorTask = process.StandardError.ReadToEndAsync();
        Task exitTask = process.WaitForExitAsync();
        // UGG override: UGG7001
        // Why: A limit on waiting for another process; a run that reaches it is reported as failed.
        if (await Task.WhenAny(exitTask, Task.Delay(WorkerDeadline.Hang)).ConfigureAwait(false) != exitTask)
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"Isolated workload '{workloadName}' exceeded the {WorkerDeadline.Hang.TotalMinutes} minute limit.");
        }

        string output = await outputTask.ConfigureAwait(false);
        string error = await errorTask.ConfigureAwait(false);
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"Isolated workload '{workloadName}' failed with exit code {process.ExitCode}: {error}");
        }

        string json = output
            .Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries)
            .LastOrDefault()
            ?? throw new InvalidDataException($"Isolated workload '{workloadName}' produced no evidence. stderr: {error}");
        return JsonSerializer.Deserialize<WorkloadEvidence>(json)
            ?? throw new InvalidDataException($"Isolated workload '{workloadName}' produced invalid JSON: {json}");
    }

    private static WorkloadEvidence MeasureSingleWorkload(string name)
    {
        Action<CallbackMeasurement> workload = name switch
        {
            "managed-array" => RunManagedArray,
            "array-pool" => RunArrayPool,
            "native-pool" => RunNativePool,
            "native-region" => RunNativeRegion,
            "native-arena" => RunNativeArena,
            _ => throw new ArgumentOutOfRangeException(nameof(name), name, "Unknown workload.")
        };

        NativeMemoryTestHooks.Reset();
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        long peakResident = Process.GetCurrentProcess().WorkingSet64;
        NativeMemoryStatistics initialNative = NativeMemoryTestHooks.Snapshot();
        CallbackMeasurement callback = new(peakResident, initialNative.OutstandingNativeBytes);
        if (string.Equals(name, "native-arena", StringComparison.Ordinal))
        {
            RunNativeArenaSpikeEvidence(callback);
        }

        long managedBefore = GC.GetTotalAllocatedBytes(precise: true);
        int gen0Before = GC.CollectionCount(0);
        int gen1Before = GC.CollectionCount(1);
        int gen2Before = GC.CollectionCount(2);
        long lohBefore = GetLohSizeAfterForcedGc();
        NativeMemoryStatistics nativeBefore = NativeMemoryTestHooks.Snapshot();

        Stopwatch clock = Stopwatch.StartNew();
        workload(callback);
        clock.Stop();

        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        long managedAllocated = GC.GetTotalAllocatedBytes(precise: true) - managedBefore;
        NativeMemoryStatistics nativeAfter = NativeMemoryTestHooks.Snapshot();
        long lohAfter = GetLohSizeAfterForcedGc();
        return new WorkloadEvidence(
            name,
            clock.Elapsed.TotalMilliseconds,
            WorkloadIterations * WorkloadOperationsPerIteration / clock.Elapsed.TotalSeconds,
            managedAllocated,
            GC.CollectionCount(0) - gen0Before,
            GC.CollectionCount(1) - gen1Before,
            GC.CollectionCount(2) - gen2Before,
            lohBefore,
            lohAfter,
            lohAfter - lohBefore,
            nativeBefore.OutstandingNativeBytes,
            Math.Max(nativeAfter.OutstandingNativeBytes, callback.PeakNativeBytes),
            callback.PeakRetainedNativeBytes,
            callback.PeakRetiredNativeBytes,
            callback.TrimmedNativeBytes,
            nativeAfter.RetainedNativeBytes,
            nativeAfter.RetiredNativeBytes,
            nativeAfter.OutstandingNativeBytes,
            callback.DirectBoundaryNanoseconds,
            callback.AccessBoundaryNanoseconds,
            callback.ReadBoundaryNanoseconds,
            callback.BodyNanoseconds,
            callback.BoundaryMinusBodyNanoseconds,
            callback.PeakResidentBytes);
    }

    private static void RunManagedArray(CallbackMeasurement callback)
    {
        for (int iteration = 0; iteration < WorkloadIterations; iteration++)
        {
            Coordinate[] coordinates = new Coordinate[CoordinateElements];
            Voxel[] voxels = new Voxel[VoxelElements];
            byte[] upload = new byte[UploadElements];
            callback.Run(coordinates.AsSpan());
            callback.Run(voxels.AsSpan());
            callback.Run(upload.AsSpan());
        }
    }

    private static void RunArrayPool(CallbackMeasurement callback)
    {
        ArrayPool<Coordinate> coordinatePool = ArrayPool<Coordinate>.Shared;
        ArrayPool<Voxel> voxelPool = ArrayPool<Voxel>.Shared;
        ArrayPool<byte> uploadPool = ArrayPool<byte>.Shared;
        for (int iteration = 0; iteration < WorkloadIterations; iteration++)
        {
            Coordinate[] coordinates = coordinatePool.Rent(CoordinateElements);
            Voxel[] voxels = voxelPool.Rent(VoxelElements);
            byte[] upload = uploadPool.Rent(UploadElements);
            try
            {
                callback.Run(coordinates.AsSpan(0, CoordinateElements));
                callback.Run(voxels.AsSpan(0, VoxelElements));
                callback.Run(upload.AsSpan(0, UploadElements));
            }
            finally
            {
                coordinatePool.Return(coordinates, clearArray: true);
                voxelPool.Return(voxels, clearArray: true);
                uploadPool.Return(upload, clearArray: true);
            }
        }
    }

    private static void RunNativePool(CallbackMeasurement callback)
    {
        NativePool<Coordinate> coordinatePool = new(CoordinateElements, NativeMemoryReturn.Free);
        NativePool<Voxel> voxelPool = new(VoxelElements, NativeMemoryReturn.Free);
        NativePool<byte> uploadPool = new(UploadElements, NativeMemoryReturn.Free);
        try
        {
            for (int iteration = 0; iteration < WorkloadIterations; iteration++)
            {
                // UGG override: UGG4003
                // Why: The element type is a struct, so its default is a value.
                Pooled<Coordinate> coordinates = coordinatePool.Rent(CoordinateElements, static writer => writer.Fill(default!));
                // UGG override: UGG4003
                // Why: The element type is a struct, so its default is a value.
                Pooled<Voxel> voxels = voxelPool.Rent(VoxelElements, static writer => writer.Fill(default!));
                // UGG override: UGG4003
                // Why: The element type is a struct, so its default is a value.
                Pooled<byte> upload = uploadPool.Rent(UploadElements, static writer => writer.Fill(default!));
                callback.Run(coordinates);
                callback.Run(voxels);
                callback.Run(upload);
                coordinates.Dispose();
                voxels.Dispose();
                upload.Dispose();
            }
        }
        finally
        {
            coordinatePool.Dispose();
            voxelPool.Dispose();
            uploadPool.Dispose();
        }
    }

    private static void RunNativeRegion(CallbackMeasurement callback)
    {
        for (int iteration = 0; iteration < WorkloadIterations; iteration++)
        {
            nuint reservation = checked(
                (nuint)(CoordinateElements * NativeTypeLayout.StorageSize<Coordinate>()
                    + VoxelElements * NativeTypeLayout.StorageSize<Voxel>()
                    + UploadElements * NativeTypeLayout.StorageSize<byte>()));
            using (NativeRegion region = new(reservation, NativeMemoryReturn.Free))
            {
                // UGG override: UGG4003
                // Why: The element type is a struct, so its default is a value.
                Local<Coordinate> coordinates = region.Lease<Coordinate>(CoordinateElements, static writer => writer.Fill(default!));
                // UGG override: UGG4003
                // Why: The element type is a struct, so its default is a value.
                Local<Voxel> voxels = region.Lease<Voxel>(VoxelElements, static writer => writer.Fill(default!));
                // UGG override: UGG4003
                // Why: The element type is a struct, so its default is a value.
                Local<byte> upload = region.Lease<byte>(UploadElements, static writer => writer.Fill(default!));
                callback.Run(coordinates);
                callback.Run(voxels);
                callback.Run(upload);
            }
        }
    }

    private static void RunNativeArena(CallbackMeasurement callback)
    {
        NativeArena arena = new(
            returnMemoryOnDispose: NativeMemoryReturn.Free);
        try
        {
            for (int iteration = 0; iteration < WorkloadIterations; iteration++)
            {
                // UGG override: UGG4003
                // Why: The element type is a struct, so its default is a value.
                ArenaLease<Coordinate> coordinates = arena.Scratch<Coordinate>(CoordinateElements, static writer => writer.Fill(default!));
                // UGG override: UGG4003
                // Why: The element type is a struct, so its default is a value.
                ArenaLease<Voxel> voxels = arena.Scratch<Voxel>(VoxelElements, static writer => writer.Fill(default!));
                // UGG override: UGG4003
                // Why: The element type is a struct, so its default is a value.
                ArenaLease<byte> upload = arena.Scratch<byte>(UploadElements, static writer => writer.Fill(default!));
                callback.Run(coordinates);
                callback.Run(voxels);
                callback.Run(upload);
                arena.Reset();
            }
        }
        finally
        {
            arena.Dispose();
        }
    }

    private static void RunNativeArenaSpikeEvidence(CallbackMeasurement callback)
    {
        NativeArena arena = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
        try
        {
            // UGG override: UGG4003
            // Why: The element type is a struct, so its default is a value.
            ArenaLease<byte> firstSpike = arena.Scratch<byte>(3 * 1024 * 1024, static writer => writer.Fill(default!));
            _ = firstSpike.Length;
            callback.SampleResources();
            arena.Reset();
            nuint trimmedByBytes = arena.TrimRetainedMemoryByBytes(1);

            // UGG override: UGG4003
            // Why: The element type is a struct, so its default is a value.
            ArenaLease<byte> secondSpike = arena.Scratch<byte>(5 * 1024 * 1024, static writer => writer.Fill(default!));
            _ = secondSpike.Length;
            callback.SampleResources();
            arena.Reset();
            nuint trimmedByLeaseShape = arena.TrimRetainedMemoryByBytes(1);
            callback.RecordTrimmedBytes(checked(trimmedByBytes + trimmedByLeaseShape));
        }
        finally
        {
            arena.Dispose();
        }
    }

    private static ScopedRecycleProbeEvidence MeasureScopedRecycleProbe(
        bool includeAccess = true)
    {
        // UGG override: UGG7001
        // Why: The probe first runs this many iterations outside the measurement, so that one-time start-up costs are not timed.
        const int warmupIterations = 10_000;
        // UGG override: UGG7001
        // Why: The probe measures this many iterations and reports the time per iteration, which evens out the noise of very short runs.
        const int measuredIterations = 1_000_000;
        NativeConcurrentArena arena = new(
            preAllocateBytes: 4_096,
            returnMemoryOnDispose: NativeMemoryReturn.Free);
        try
        {
            ConcurrentArenaLease<byte> source = arena.Scratch<byte>(
                1,
                static writer => writer.Fill(1));
            RunScopedRecycleProbeIterations(
                arena,
                source,
                warmupIterations,
                includeAccess);

            long managedBefore =
                GC.GetAllocatedBytesForCurrentThread();
            Stopwatch clock = Stopwatch.StartNew();
            RunScopedRecycleProbeIterations(
                arena,
                source,
                measuredIterations,
                includeAccess);
            clock.Stop();
            long managedBytes =
                GC.GetAllocatedBytesForCurrentThread()
                - managedBefore;
            return new(
                measuredIterations,
                clock.Elapsed.TotalMilliseconds,
                clock.Elapsed.TotalNanoseconds
                    / measuredIterations,
                managedBytes,
                _sink);
        }
        finally
        {
            arena.Dispose();
        }
    }

    private static void RunScopedRecycleProbeIterations(
        NativeConcurrentArena arena,
        ConcurrentArenaLease<byte> source,
        int iterations,
        bool includeAccess)
    {
        for (int iteration = 0; iteration < iterations; iteration++)
        {
            NativeLeaseOperations.InitializeScoped<
                byte,
                byte,
                short,
                int,
                long,
                float,
                double,
                Coordinate,
                Voxel>(
                source,
                arena,
                1,
                1,
                1,
                1,
                1,
                1,
                1,
                1,
                static (
                    input,
                    first,
                    second,
                    third,
                    fourth,
                    fifth,
                    sixth,
                    seventh,
                    eighth) =>
                {
                    first[0] = input[0];
                    second[0] = 2;
                    third[0] = 3;
                    fourth[0] = 4;
                    fifth[0] = 5;
                    sixth[0] = 6;
                    seventh[0] = default;
                    eighth[0] = default;
                },
                out ConcurrentArenaLease<byte> first,
                out ConcurrentArenaLease<short> second,
                out ConcurrentArenaLease<int> third,
                out ConcurrentArenaLease<long> fourth,
                out ConcurrentArenaLease<float> fifth,
                out ConcurrentArenaLease<double> sixth,
                out ConcurrentArenaLease<Coordinate> seventh,
                out ConcurrentArenaLease<Voxel> eighth);
            if (includeAccess)
            {
                NativeLeaseOperations.Access(
                    first,
                    second,
                    third,
                    fourth,
                    fifth,
                    sixth,
                    seventh,
                    eighth,
                    ConsumeNativeProbe);
            }

            arena.RecycleScoped();
        }
    }

    private static ScopedPhaseProbeEvidence
        MeasureScopedPhaseProbe()
    {
        // UGG override: UGG7001
        // Why: The probe first runs this many iterations outside the measurement, so that one-time start-up costs are not timed.
        const int warmupIterations = 10_000;
        // UGG override: UGG7001
        // Why: The probe measures this many iterations and reports times per iteration, which evens out the noise of very short runs.
        const int measuredIterations = 1_000_000;
        using NativeConcurrentArena arena = new(
            preAllocateBytes: 4_096,
            returnMemoryOnDispose:
                NativeMemoryReturn.Free);
        ConcurrentArenaLease<byte> source = arena.Scratch<byte>(
            1,
            static writer => writer.Fill(1));
        RunScopedRecycleProbeIterations(
            arena,
            source,
            warmupIterations,
            includeAccess: true);

        long initializationTicks = 0;
        long accessTicks = 0;
        long recycleTicks = 0;
        long wallStart = Stopwatch.GetTimestamp();
        for (int iteration = 0;
            iteration < measuredIterations;
            iteration++)
        {
            long start = Stopwatch.GetTimestamp();
            NativeLeaseOperations.InitializeScoped<
                byte,
                byte,
                short,
                int,
                long,
                float,
                double,
                Coordinate,
                Voxel>(
                source,
                arena,
                1,
                1,
                1,
                1,
                1,
                1,
                1,
                1,
                static (
                    input,
                    first,
                    second,
                    third,
                    fourth,
                    fifth,
                    sixth,
                    seventh,
                    eighth) =>
                {
                    first[0] = input[0];
                    second[0] = 2;
                    third[0] = 3;
                    fourth[0] = 4;
                    fifth[0] = 5;
                    sixth[0] = 6;
                    seventh[0] = default;
                    eighth[0] = default;
                },
                out ConcurrentArenaLease<byte> first,
                out ConcurrentArenaLease<short> second,
                out ConcurrentArenaLease<int> third,
                out ConcurrentArenaLease<long> fourth,
                out ConcurrentArenaLease<float> fifth,
                out ConcurrentArenaLease<double> sixth,
                out ConcurrentArenaLease<Coordinate> seventh,
                out ConcurrentArenaLease<Voxel> eighth);
            long initialized = Stopwatch.GetTimestamp();
            NativeLeaseOperations.Access(
                first,
                second,
                third,
                fourth,
                fifth,
                sixth,
                seventh,
                eighth,
                ConsumeNativeProbe);
            long accessed = Stopwatch.GetTimestamp();
            arena.RecycleScoped();
            long recycled = Stopwatch.GetTimestamp();
            initializationTicks = checked(
                initializationTicks
                + initialized
                - start);
            accessTicks = checked(
                accessTicks
                + accessed
                - initialized);
            recycleTicks = checked(
                recycleTicks
                + recycled
                - accessed);
        }

        long wallTicks =
            Stopwatch.GetTimestamp() - wallStart;
        return new ScopedPhaseProbeEvidence(
            measuredIterations,
            ToNanoseconds(
                initializationTicks,
                measuredIterations),
            ToNanoseconds(
                accessTicks,
                measuredIterations),
            ToNanoseconds(
                recycleTicks,
                measuredIterations),
            ToNanoseconds(
                wallTicks,
                measuredIterations),
            _sink);
    }

    private static double ToNanoseconds(
        long ticks,
        int iterations) =>
        ticks
        * 1_000_000_000d
        / Stopwatch.Frequency
        / iterations;

    private static ScopedRecycleProbeEvidence MeasureNativeAccessProbe()
    {
        // UGG override: UGG7001
        // Why: The probe first runs this many iterations outside the measurement, so that one-time start-up costs are not timed.
        const int warmupIterations = 10_000;
        // UGG override: UGG7001
        // Why: The probe measures this many iterations and reports the time per iteration, which evens out the noise of very short runs.
        const int measuredIterations = 1_000_000;
        using NativeConcurrentArena arena = new(
            preAllocateBytes: 4_096,
            returnMemoryOnDispose: NativeMemoryReturn.Free);
        ConcurrentArenaLease<byte> first = arena.Scratch<byte>(
            1,
            static writer => writer.Write(1));
        ConcurrentArenaLease<short> second = arena.Scratch<short>(
            1,
            static writer => writer.Write(2));
        ConcurrentArenaLease<int> third = arena.Scratch<int>(
            1,
            static writer => writer.Write(3));
        ConcurrentArenaLease<long> fourth = arena.Scratch<long>(
            1,
            static writer => writer.Write(4));
        ConcurrentArenaLease<float> fifth = arena.Scratch<float>(
            1,
            static writer => writer.Write(5));
        ConcurrentArenaLease<double> sixth = arena.Scratch<double>(
            1,
            static writer => writer.Write(6));
        ConcurrentArenaLease<Coordinate> seventh =
            arena.Scratch<Coordinate>(
                1,
                static writer =>
                    writer.Write(default(Coordinate)));
        ConcurrentArenaLease<Voxel> eighth = arena.Scratch<Voxel>(
            1,
            static writer => writer.Write(default(Voxel)));
        RunNativeAccessProbeIterations(
            first,
            second,
            third,
            fourth,
            fifth,
            sixth,
            seventh,
            eighth,
            warmupIterations);

        long managedBefore =
            GC.GetAllocatedBytesForCurrentThread();
        Stopwatch clock = Stopwatch.StartNew();
        RunNativeAccessProbeIterations(
            first,
            second,
            third,
            fourth,
            fifth,
            sixth,
            seventh,
            eighth,
            measuredIterations);
        clock.Stop();
        return new(
            measuredIterations,
            clock.Elapsed.TotalMilliseconds,
            clock.Elapsed.TotalNanoseconds
                / measuredIterations,
            GC.GetAllocatedBytesForCurrentThread()
                - managedBefore,
            _sink);
    }

    private static void RunNativeAccessProbeIterations(
        ConcurrentArenaLease<byte> first,
        ConcurrentArenaLease<short> second,
        ConcurrentArenaLease<int> third,
        ConcurrentArenaLease<long> fourth,
        ConcurrentArenaLease<float> fifth,
        ConcurrentArenaLease<double> sixth,
        ConcurrentArenaLease<Coordinate> seventh,
        ConcurrentArenaLease<Voxel> eighth,
        int iterations)
    {
        for (int iteration = 0; iteration < iterations; iteration++)
        {
            NativeLeaseOperations.Access(
                first,
                second,
                third,
                fourth,
                fifth,
                sixth,
                seventh,
                eighth,
                ConsumeNativeProbe);
        }
    }

    private static void ConsumeNativeProbe(
        scoped NativeLeaseView<byte> first,
        scoped NativeLeaseView<short> second,
        scoped NativeLeaseView<int> third,
        scoped NativeLeaseView<long> fourth,
        scoped NativeLeaseView<float> fifth,
        scoped NativeLeaseView<double> sixth,
        scoped NativeLeaseView<Coordinate> seventh,
        scoped NativeLeaseView<Voxel> eighth)
    {
        _sink = unchecked(
            _sink
            + first[0]
            + second[0]
            + third[0]
            + (int)fourth[0]
            + (int)fifth[0]
            + (int)sixth[0]
            + seventh[0].X
            + eighth[0].Material);
    }

    private static ScopedRecycleProbeEvidence MeasureSafeRecycleProbe()
    {
        // UGG override: UGG7001
        // Why: The probe first runs this many iterations outside the measurement, so that one-time start-up costs are not timed.
        const int warmupIterations = 10_000;
        // UGG override: UGG7001
        // Why: The probe measures this many iterations and reports the time per iteration, which evens out the noise of very short runs.
        const int measuredIterations = 1_000_000;
        ArrayPool<byte> firstPool = ArrayPool<byte>.Create(16, 1);
        ArrayPool<short> secondPool = ArrayPool<short>.Create(16, 1);
        ArrayPool<int> thirdPool = ArrayPool<int>.Create(16, 1);
        ArrayPool<long> fourthPool = ArrayPool<long>.Create(16, 1);
        ArrayPool<float> fifthPool = ArrayPool<float>.Create(16, 1);
        ArrayPool<double> sixthPool = ArrayPool<double>.Create(16, 1);
        ArrayPool<Coordinate> seventhPool =
            ArrayPool<Coordinate>.Create(16, 1);
        ArrayPool<Voxel> eighthPool =
            ArrayPool<Voxel>.Create(16, 1);
        RunSafeRecycleProbeIterations(
            firstPool,
            secondPool,
            thirdPool,
            fourthPool,
            fifthPool,
            sixthPool,
            seventhPool,
            eighthPool,
            warmupIterations);

        long managedBefore =
            GC.GetAllocatedBytesForCurrentThread();
        Stopwatch clock = Stopwatch.StartNew();
        RunSafeRecycleProbeIterations(
            firstPool,
            secondPool,
            thirdPool,
            fourthPool,
            fifthPool,
            sixthPool,
            seventhPool,
            eighthPool,
            measuredIterations);
        clock.Stop();
        long managedBytes =
            GC.GetAllocatedBytesForCurrentThread()
            - managedBefore;
        return new(
            measuredIterations,
            clock.Elapsed.TotalMilliseconds,
            clock.Elapsed.TotalNanoseconds
                / measuredIterations,
            managedBytes,
            _sink);
    }

    private static void RunSafeRecycleProbeIterations(
        ArrayPool<byte> firstPool,
        ArrayPool<short> secondPool,
        ArrayPool<int> thirdPool,
        ArrayPool<long> fourthPool,
        ArrayPool<float> fifthPool,
        ArrayPool<double> sixthPool,
        ArrayPool<Coordinate> seventhPool,
        ArrayPool<Voxel> eighthPool,
        int iterations)
    {
        for (int iteration = 0; iteration < iterations; iteration++)
        {
            byte[] first = firstPool.Rent(1);
            short[] second = secondPool.Rent(1);
            int[] third = thirdPool.Rent(1);
            long[] fourth = fourthPool.Rent(1);
            float[] fifth = fifthPool.Rent(1);
            double[] sixth = sixthPool.Rent(1);
            Coordinate[] seventh = seventhPool.Rent(1);
            Voxel[] eighth = eighthPool.Rent(1);
            first[0] = 1;
            second[0] = 2;
            third[0] = 3;
            fourth[0] = 4;
            fifth[0] = 5;
            sixth[0] = 6;
            seventh[0] = default;
            eighth[0] = default;
            _sink = unchecked(
                _sink
                + first[0]
                + second[0]
                + third[0]
                + (int)fourth[0]
                + (int)fifth[0]
                + (int)sixth[0]
                + seventh[0].X
                + eighth[0].Material);
            firstPool.Return(first, clearArray: false);
            secondPool.Return(second, clearArray: false);
            thirdPool.Return(third, clearArray: false);
            fourthPool.Return(fourth, clearArray: false);
            fifthPool.Return(fifth, clearArray: false);
            sixthPool.Return(sixth, clearArray: false);
            seventhPool.Return(seventh, clearArray: false);
            eighthPool.Return(eighth, clearArray: false);
        }
    }

    private static long GetLohSizeAfterForcedGc()
    {
        ReadOnlySpan<GCGenerationInfo> generations = GC.GetGCMemoryInfo().GenerationInfo;
        // UGG override: UGG7001
        // Why: The runtime lists generations 0, 1 and 2 first and the large object heap at index 3; a shorter list yields -1.
        return generations.Length > 3 ? generations[3].SizeAfterBytes : -1;
    }

    private sealed class CallbackMeasurement
    {
        internal CallbackMeasurement(long initialResidentBytes, long initialNativeBytes)
        {
            PeakResidentBytes = initialResidentBytes;
            PeakNativeBytes = initialNativeBytes;
        }

        internal long Count { get; private set; }
        internal long BodyElapsedTicks { get; private set; }
        internal long BoundaryElapsedTicks { get; private set; }
        internal long AccessBoundaryTicks { get; private set; }
        internal long ReadBoundaryTicks { get; private set; }
        internal long DirectBoundaryTicks { get; private set; }
        internal long DirectCount { get; private set; }
        internal long AccessCount { get; private set; }
        internal long ReadCount { get; private set; }
        internal long PeakNativeBytes { get; private set; }
        internal long PeakRetainedNativeBytes { get; private set; }
        internal long PeakRetiredNativeBytes { get; private set; }
        internal long TrimmedNativeBytes { get; private set; }
        internal long PeakResidentBytes { get; private set; }

        internal double DirectBoundaryNanoseconds => Nanoseconds(DirectBoundaryTicks, DirectCount);
        internal double AccessBoundaryNanoseconds => Nanoseconds(AccessBoundaryTicks, AccessCount);
        internal double ReadBoundaryNanoseconds => Nanoseconds(ReadBoundaryTicks, ReadCount);
        internal double BodyNanoseconds => Nanoseconds(BodyElapsedTicks, Count);
        internal double BoundaryMinusBodyNanoseconds => Nanoseconds(BoundaryElapsedTicks, Count) - BodyNanoseconds;

        internal void RecordTrimmedBytes(nuint bytes)
        {
            TrimmedNativeBytes = checked(TrimmedNativeBytes + (long)bytes);
        }

        internal void SampleResources() => NoteCurrentResources();

        internal void Run<T>(Span<T> values)
        {
            long start = Stopwatch.GetTimestamp();
            if ((Count & 1) == 0)
            {
                RunBody(values);
                CompleteBoundary(start, operation: 0);
            }
            else
            {
                _ = RunReadBody((ReadOnlySpan<T>)values);
                CompleteBoundary(start, operation: 0);
            }
        }

        internal void Run<T>(Pooled<T> values)
            where T : unmanaged
        {
            long start = Stopwatch.GetTimestamp();
            if ((Count & 1) == 0)
            {
                values.Access(view => RunNativeBody(view));
                CompleteBoundary(start, operation: 1);
            }
            else
            {
                _ = values.Read<int>(view => RunNativeReadBody(view));
                CompleteBoundary(start, operation: 2);
            }
        }

        internal void Run<T>(Local<T> values)
            where T : unmanaged
        {
            long start = Stopwatch.GetTimestamp();
            if ((Count & 1) == 0)
            {
                values.Access(view => RunNativeBody(view));
                CompleteBoundary(start, operation: 1);
            }
            else
            {
                _ = values.Read<int>(view => RunNativeReadBody(view));
                CompleteBoundary(start, operation: 2);
            }
        }

        internal void Run<T>(ConcurrentArenaLease<T> values)
            where T : unmanaged
        {
            long start = Stopwatch.GetTimestamp();
            if ((Count & 1) == 0)
            {
                values.Access(view => RunNativeBody(view));
                CompleteBoundary(start, operation: 1);
            }
            else
            {
                _ = values.Read<int>(view => RunNativeReadBody(view));
                CompleteBoundary(start, operation: 2);
            }
        }

        internal void Run<T>(ArenaLease<T> values)
            where T : unmanaged
        {
            long start = Stopwatch.GetTimestamp();
            if ((Count & 1) == 0)
            {
                values.Access(view => RunNativeBody(view));
                CompleteBoundary(start, operation: 1);
            }
            else
            {
                _ = values.Read<int>(view => RunNativeReadBody(view));
                CompleteBoundary(start, operation: 2);
            }
        }

        private void RunBody<T>(Span<T> values)
        {
            long start = Stopwatch.GetTimestamp();
            if (values.Length > 0)
            {
                Volatile.Write(ref _sink, values.Length);
            }

            BodyElapsedTicks += Stopwatch.GetTimestamp() - start;
        }

        private int RunReadBody<T>(ReadOnlySpan<T> values)
        {
            long start = Stopwatch.GetTimestamp();
            int value = values.Length;
            Volatile.Write(ref _sink, value);
            BodyElapsedTicks += Stopwatch.GetTimestamp() - start;
            return value;
        }

        private void RunNativeBody<T>(NativeLeaseView<T> values)
        {
            long start = Stopwatch.GetTimestamp();
            Volatile.Write(ref _sink, values.Length);
            BodyElapsedTicks += Stopwatch.GetTimestamp() - start;
        }

        private int RunNativeReadBody<T>(NativeLeaseView<T> values)
        {
            long start = Stopwatch.GetTimestamp();
            int value = values.Length;
            Volatile.Write(ref _sink, value);
            BodyElapsedTicks += Stopwatch.GetTimestamp() - start;
            return value;
        }

        private void CompleteBoundary(long start, int operation)
        {
            long elapsed = Stopwatch.GetTimestamp() - start;
            BoundaryElapsedTicks += elapsed;
            if (operation == 1)
            {
                AccessBoundaryTicks += elapsed;
                AccessCount++;
            }
            else if (operation == 2)
            {
                ReadBoundaryTicks += elapsed;
                ReadCount++;
            }
            else
            {
                DirectBoundaryTicks += elapsed;
                DirectCount++;
            }

            Count++;
            NoteCurrentResources();
        }

        private void NoteCurrentResources()
        {
            NativeMemoryStatistics metrics = NativeMemoryTestHooks.Snapshot();
            PeakNativeBytes = Math.Max(PeakNativeBytes, metrics.OutstandingNativeBytes);
            PeakRetainedNativeBytes = Math.Max(PeakRetainedNativeBytes, metrics.RetainedNativeBytes);
            PeakRetiredNativeBytes = Math.Max(PeakRetiredNativeBytes, metrics.RetiredNativeBytes);
            if (Count == 1 || Count % 128 == 0)
            {
                PeakResidentBytes = Math.Max(PeakResidentBytes, Process.GetCurrentProcess().WorkingSet64);
            }
        }

        private static double Nanoseconds(long ticks, long count)
        {
            return count == 0
                ? 0
                : ticks * 1_000_000_000d / Stopwatch.Frequency / count;
        }
    }

    private sealed class RepresentativeSolution
    {
        internal RepresentativeSolution(IReadOnlyList<ProjectModel> projects)
        {
            Projects = projects;
        }

        internal IReadOnlyList<ProjectModel> Projects { get; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct Coordinate
    {
        internal int X { get; init; }

        internal int Y { get; init; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct Voxel
    {
        internal long Value { get; init; }

        internal int Material { get; init; }
    }

    private sealed class AnalysisCache
    {
        private readonly Dictionary<int, ProjectAnalysis> _entries = [];

        internal AnalysisCache(IEnumerable<ProjectAnalysis> analyses)
        {
            foreach (ProjectAnalysis analysis in analyses)
            {
                Store(analysis);
            }
        }

        internal void Store(ProjectAnalysis analysis)
        {
            _entries[analysis.ProjectId] = analysis;
        }

        internal bool TryGet(ProjectModel project, out ProjectAnalysis? analysis)
        {
            if (_entries.TryGetValue(project.Id, out ProjectAnalysis? cached)
                && ReferenceEquals(cached.Compilation, project.Compilation))
            {
                analysis = cached;
                return true;
            }

            analysis = null;
            return false;
        }
    }

    private sealed record ProjectModel(int Id, CSharpCompilation Compilation, SyntaxTree Tree);

    private sealed record ProjectAnalysis(
        int ProjectId,
        CSharpCompilation Compilation,
        ImmutableArray<Diagnostic> Diagnostics,
        int OperationBlocks);

    private sealed record AnalyzerEvidence(
        double ColdElapsedMs,
        long ColdAllocatedBytes,
        int ColdDiagnostics,
        double IncrementalElapsedMs,
        long IncrementalAllocatedBytes,
        int IncrementalDiagnostics,
        double CancellationElapsedMs,
        bool CancellationObserved,
        int TotalProjects,
        int ChangedProjectId,
        int FullOperationBlocks,
        int ColdOperationBlocks,
        int IncrementalOperationBlocks,
        int CacheHitProjects,
        int ReanalyzedProjects,
        string CacheHitProjectIds,
        string ReanalyzedProjectIds,
        int AggregateOperationBlocks)
    {
        internal int ColdProjectsAnalyzed => TotalProjects;
        internal int IncrementalProjectsAnalyzed => ReanalyzedProjects;
    }

    private sealed record WorkloadEvidence(
        string Name,
        double ElapsedMs,
        double ThroughputPerSecond,
        long ManagedAllocatedBytes,
        int Gen0Collections,
        int Gen1Collections,
        int Gen2Collections,
        long LohSizeBeforeForcedGc,
        long LohSizeAfterForcedGc,
        long LohSizeDeltaAfterForcedGc,
        long NativeBytesBefore,
        long PeakNativeBytes,
        long PeakRetainedNativeBytes,
        long PeakRetiredNativeBytes,
        long TrimmedNativeBytes,
        long FinalRetainedNativeBytes,
        long FinalRetiredNativeBytes,
        long FinalNativeBytes,
        double DirectBoundaryNanoseconds,
        double AccessBoundaryNanoseconds,
        double ReadBoundaryNanoseconds,
        double CallbackBodyNanoseconds,
        double BoundaryMinusBodyNanoseconds,
        long PeakResidentBytes);

    private sealed record ScopedRecycleProbeEvidence(
        int Iterations,
        double ElapsedMilliseconds,
        double NanosecondsPerBatch,
        long ManagedAllocatedBytes,
        int Sink);

    private sealed record ScopedPhaseProbeEvidence(
        int Iterations,
        double InitializationNanoseconds,
        double AccessNanoseconds,
        double RecycleNanoseconds,
        double WallNanoseconds,
        int Sink);

    // This analyzer is instantiated only inside the benchmark, not shipped as a compiler extension.
#pragma warning disable RS1001, RS1036, RS1041, RS2008
    [DiagnosticAnalyzer(LanguageNames.CSharp)]
    private sealed class OperationBlockCounterAnalyzer : DiagnosticAnalyzer
    {
        private static readonly DiagnosticDescriptor CounterDescriptor = new(
            "NAMPERF0001",
            "Operation-block counter",
            "Operation-block counter",
            "Performance",
            DiagnosticSeverity.Hidden,
            isEnabledByDefault: true);

        private int _count;

        internal int Count => Volatile.Read(ref _count);

        public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(CounterDescriptor);

        public override void Initialize(AnalysisContext context)
        {
            context.EnableConcurrentExecution();
            context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
            context.RegisterOperationBlockAction(_ => Interlocked.Increment(ref _count));
        }
    }
#pragma warning restore RS1001, RS1036, RS1041, RS2008
}
