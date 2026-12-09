using System.Text.Json;
using Supprocom.NativeAllocationManagement;

namespace Supprocom.NativeAllocationManagement.Tests;

public sealed class LifecycleConformanceTests
{
    private static readonly JsonSerializerOptions CorpusJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    [Fact]
    public void ExecutableLifecycleCorpusMatchesObservedOwnerStates()
    {
        string path = Path.Combine(RepositoryTestPaths.Root, "conformance", "native-allocation-lifecycle.json");
        LifecycleCase[] cases = JsonSerializer.Deserialize<LifecycleCase[]>(
            File.ReadAllText(path),
            CorpusJsonOptions)
            ?? throw new InvalidDataException("The executable lifecycle corpus was empty.");

        foreach (LifecycleCase testCase in cases)
        {
            NativeOwnerLifecycle[] actual = Execute(testCase).ToArray();
            Assert.Equal(testCase.States, actual.Select(static state => state.ToString()).ToArray());
            Assert.Equal(testCase.Result, actual[^1].ToString());
        }

        Assert.Equal(8, cases.Length);
    }

    private static List<NativeOwnerLifecycle> Execute(LifecycleCase testCase)
    {
        List<NativeOwnerLifecycle> states = [];
        NativeMemoryReturn returnPolicy = Enum.Parse<NativeMemoryReturn>(testCase.ReturnPolicy, ignoreCase: false);

        if (string.Equals(testCase.Owner, "pool", StringComparison.Ordinal))
        {
            NativePool<int> pool = new(testCase.InitialReservation, returnPolicy);
            states.Add(pool.CurrentLifecycle);
            if (string.Equals(testCase.ReturnKind, "trim", StringComparison.Ordinal))
            {
                _ = pool.TrimRetainedMemory();
                states.Add(pool.CurrentLifecycle);
            }
            else if (!string.Equals(testCase.ReturnKind, "none", StringComparison.Ordinal))
            {
                throw new InvalidDataException($"Unknown pool return kind '{testCase.ReturnKind}'.");
            }

            pool.Dispose();
            states.Add(pool.CurrentLifecycle);
            return states;
        }

        if (string.Equals(testCase.Owner, "region", StringComparison.Ordinal))
        {
            NativeRegion region = new((nuint)testCase.InitialReservation, returnPolicy);
            states.Add(region.CurrentLifecycle);
            if (!string.Equals(testCase.ReturnKind, "none", StringComparison.Ordinal))
            {
                throw new InvalidDataException($"Unknown region return kind '{testCase.ReturnKind}'.");
            }

            region.Dispose();
            states.Add(region.CurrentLifecycle);
            return states;
        }

        if (string.Equals(testCase.Owner, "arena", StringComparison.Ordinal))
        {
            NativeArena arena = new((nuint)testCase.InitialReservation, returnPolicy);
            states.Add(arena.CurrentLifecycle);
            if (string.Equals(testCase.ReturnKind, "reset", StringComparison.Ordinal))
            {
                arena.Reset();
                states.Add(arena.CurrentLifecycle);
            }
            else if (string.Equals(testCase.ReturnKind, "recycleScoped", StringComparison.Ordinal))
            {
                arena.RecycleScoped();
                states.Add(arena.CurrentLifecycle);
            }
            else if (!string.Equals(testCase.ReturnKind, "none", StringComparison.Ordinal))
            {
                throw new InvalidDataException($"Unknown arena return kind '{testCase.ReturnKind}'.");
            }

            arena.Dispose();
            states.Add(arena.CurrentLifecycle);
            return states;
        }

        throw new InvalidDataException($"Unknown lifecycle owner '{testCase.Owner}'.");
    }

    // JSON deserialization constructs this private corpus record by reflection.
#pragma warning disable CA1812
    private sealed record LifecycleCase(
        string Name,
        string Owner,
        int InitialReservation,
        string ReturnPolicy,
        string ReturnKind,
        string[] States,
        string Result);
#pragma warning restore CA1812
}
