using System.Reflection;
using System.Text.Json;
using System.Xml.Linq;

namespace Supprocom.NativeAllocationManagement.Tests;

public sealed class NativeExceptionDiagnosticContractTests
{
    private const string ArenaKind = "NativeArena";

    [Fact]
    public void DefaultHandleContainsActualAbsenceNotInventedOwnerState()
    {
        Pooled<int> value = default;
        try
        {
            value.Clear();
            Assert.Fail("An uninitialized handle must not expose storage.");
        }
        catch (NativeAllocationUninitializedException failure)
        {
            Verify(failure, "Pooled", 0, 0, "Clear", 0, 0, NativeOwnerLifecycle.Uninitialized);
            Assert.Null(failure.InnerException);
        }
    }

    [Fact]
    public void ReturnedDecisionPreservesSourceIdentityAfterRolloverAndDisposal()
    {
        NativeMemoryBudget budget = new(4096);
        using NativeArena arena = new(budget, 0, NativeMemoryReturn.Free);
        ArenaLease<int> stale = arena.Scratch<int>(1, static writer => writer.Write(42));
        arena.Reset();
        NativeAllocationReturnedException? held = null;
        try
        {
            _ = stale.Read(static view => view[0]);
            Assert.Fail("Returned storage must not be entered by a stale handle.");
        }
        catch (NativeAllocationReturnedException failure) { held = failure; }
        Assert.NotNull(held);
        Verify(held, ArenaKind, 1, 2, "Read", 0, 0, NativeOwnerLifecycle.Active);
        NativeMemoryBudgetStatistics beforeObservation = budget.CaptureStatistics();
        _ = held.Message;
        Verify(held, ArenaKind, 1, 2, "Read", 0, 0, NativeOwnerLifecycle.Active);
        Assert.Equal(beforeObservation, budget.CaptureStatistics());
        arena.Dispose();
        Verify(held, ArenaKind, 1, 2, "Read", 0, 0, NativeOwnerLifecycle.Active);
        NativeAllocationDisposedException disposed = Assert.Throws<NativeAllocationDisposedException>(() => arena.Scratch<int>(1, static writer => writer.Write(7)));
        Verify(disposed, ArenaKind, 2, 2, "Scratch", 0, 0, NativeOwnerLifecycle.Disposed);
        Assert.Equal(0, budget.CaptureStatistics().CommittedBytes);
    }

    [Fact]
    public void UnleasedAndAlreadyActiveFailuresDoNotChangeTheObservedDecision()
    {
        using NativeArena arena = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
        NativeAllocationStateException? wrongThread = null;
        Thread worker = new(() =>
        {
            try { arena.Dispose(); }
            catch (NativeAllocationStateException failure) { wrongThread = failure; }
        });
        worker.Start();
        Assert.True(worker.Join(TimeSpan.FromSeconds(10)));
        Assert.NotNull(wrongThread);
        Verify(wrongThread, ArenaKind, 1, 1, "Dispose", 0, 0, NativeOwnerLifecycle.Active);
        ArenaLease<int> usable = arena.Scratch<int>(1, static writer => writer.Write(7));
        Assert.Equal(7, usable.Read(static view => view[0]));
        arena.Dispose();
        Verify(wrongThread, ArenaKind, 1, 1, "Dispose", 0, 0, NativeOwnerLifecycle.Active);
    }

    [Fact]
    public void NestedBorrowRefusalReportsTheLeasesOutNotEnteredOperations()
    {
        using NativeArena arena = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
        ArenaLease<int> first = arena.Scratch<int>(1, static writer => writer.Write(11));
        first.Access(view =>
        {
            Assert.Equal(11, view[0]);
            ArenaLease<int> second = arena.Scratch<int>(1, static writer => writer.Write(42));
            second.Access(nested =>
            {
                Assert.Equal(42, nested[0]);
                NativeAllocationInUseException failure = Assert.Throws<NativeAllocationInUseException>(arena.Reset);
                Verify(failure, ArenaKind, 1, 1, "Reset", 2, 0, NativeOwnerLifecycle.Active);
            });
        });
        Assert.Equal(11, first.Read(static view => view[0]));
        arena.Reset();
    }

    [Fact]
    public void UnpublishedInitializerIsARealOwnerWideReturnObligationNotABorrow()
    {
        using NativeArena arena = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
        ArenaLease<int> value = arena.Scratch<int>(1, writer =>
        {
            NativeAllocationInUseException failure = Assert.Throws<NativeAllocationInUseException>(arena.Dispose);
            Verify(failure, ArenaKind, 1, 1, "Dispose", 1, 0, NativeOwnerLifecycle.Active);
            writer.Write(42);
        });
        Assert.Equal(42, value.Read(static view => view[0]));
    }

    [Fact]
    public void BackendFailureReportsRequestedExtentWithoutInventingPublishedAllocation()
    {
        NativeMemoryTestHooks.Reset();
        NativeMemoryBudget budget = new(16);
        try
        {
            NativeMemoryTestHooks.FailNextAllocation();
            NativeAllocationFailedException failure = Assert.Throws<NativeAllocationFailedException>(() => new NativeWorkspace<int>(budget, 3));
            Verify(failure, "NativeWorkspace", 0, 0, "NativeWorkspace.Constructor", 0, 0, NativeOwnerLifecycle.Active);
            Assert.Equal((nuint)12, failure.RequestedBytes);
            Assert.Null(failure.InnerException);
            NativeMemoryBudgetStatistics after = budget.CaptureStatistics();
            Assert.Equal(0, after.CommittedBytes);
            Assert.Equal(0, after.ReservedBytes);
            Assert.Equal(0, after.AllocationCount);
            Assert.Equal(1, after.FailedAllocationCount);
            using NativeWorkspace<int> retry = new(budget, 3);
            Assert.Equal((nuint)12, failure.RequestedBytes);
            Assert.Equal(12, budget.CaptureStatistics().CommittedBytes);
        }
        finally { NativeMemoryTestHooks.Reset(); }
        Assert.Equal(0, budget.CaptureStatistics().CommittedBytes);
    }

    [Fact]
    public void BudgetRefusalSubtractsActualPendingAndOwnedExtentsAndStaysImmutable()
    {
        NativeMemoryBudget budget = new(32);
        using NativeWorkspace<byte> owned = new(budget, 8);
        Assert.True(budget.TryReserve<byte>(16, out NativeMemoryReservation<byte>? pending, out _));
        NativeMemoryReservation<byte> permission = NativeMemoryReservation<byte>.Move(ref pending);
        try
        {
            NativeMemoryBudgetExceededException failure = Assert.Throws<NativeMemoryBudgetExceededException>(() => new NativeWorkspace<byte>(budget, 9));
            Assert.Equal(budget.Id, failure.BudgetId);
            Assert.Equal(32, failure.CapacityBytes);
            Assert.Equal((nuint)9, failure.RequestedBytes);
            Assert.Equal(8, failure.AvailableBytes);
            Assert.Equal(8, budget.CaptureStatistics().CommittedBytes);
            Assert.Equal(16, budget.CaptureStatistics().ReservedBytes);
            permission.Dispose();
            owned.Dispose();
            Assert.Equal(0, budget.CaptureStatistics().CommittedBytes);
            Assert.Equal(0, budget.CaptureStatistics().ReservedBytes);
            Assert.Equal(8, failure.AvailableBytes);
            Assert.Equal((nuint)9, failure.RequestedBytes);
        }
        finally { if (permission.CaptureSnapshot().BindingIsActive) permission.Dispose(); }
    }

    [Fact]
    public void InventoryExactlyBindsAllRuntimeExceptionTypesAndNamDeclaredFields()
    {
        string root = RepositoryTestPaths.Root;
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "conformance", "native-exception-diagnostic-contracts.json")));
        JsonElement registry = document.RootElement;
        Assert.False(registry.GetProperty("completeReleaseInventory").GetBoolean());
        Assert.Equal(16, registry.GetProperty("distinctPropertyCount").GetInt32());
        Assembly runtime = typeof(NativeAllocationException).Assembly;
        Type[] exceptions = runtime.GetExportedTypes().Where(static type => typeof(Exception).IsAssignableFrom(type)).OrderBy(static type => type.FullName, StringComparer.Ordinal).ToArray();
        JsonElement[] schemas = registry.GetProperty("schemas").EnumerateArray().ToArray();
        Assert.Equal(9, exceptions.Length);
        Assert.Equal(exceptions.Select(static type => type.FullName), schemas.Select(static schema => schema.GetProperty("type").GetString()).Order(StringComparer.Ordinal), StringComparer.Ordinal);
        XDocument xml = XDocument.Load(Path.ChangeExtension(runtime.Location, ".xml"));
        Dictionary<string, XElement> definitions = xml.Descendants("member").ToDictionary(static member => (string)member.Attribute("name")!, StringComparer.Ordinal);
        JsonElement[] fields = registry.GetProperty("fields").EnumerateArray().ToArray();
        Assert.Equal(16, fields.Length);
        PropertyInfo[] distinct = exceptions.SelectMany(static type => type.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)).OrderBy(static property => property.DeclaringType!.FullName + "." + property.Name, StringComparer.Ordinal).ToArray();
        Assert.Equal(distinct.Select(static property => property.DeclaringType!.FullName + "." + property.Name), fields.Select(static field => field.GetProperty("key").GetString()).Order(StringComparer.Ordinal), StringComparer.Ordinal);
        foreach (Type exception in exceptions)
        {
            JsonElement schema = schemas.First(item => string.Equals(item.GetProperty("type").GetString(), exception.FullName, StringComparison.Ordinal));
            string[] actual = exception.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(property => property.DeclaringType!.Assembly == runtime).Select(static property => property.DeclaringType!.FullName + "." + property.Name).Order(StringComparer.Ordinal).ToArray();
            Assert.Equal(actual, schema.GetProperty("properties").EnumerateArray().Select(static property => property.GetString()).Order(StringComparer.Ordinal), StringComparer.Ordinal);
            VerifyProof(schema.GetProperty("eventProof").GetString()!);
        }
        foreach (JsonElement field in fields)
        {
            string key = field.GetProperty("key").GetString()!;
            PropertyInfo property = distinct.First(item => string.Equals(item.DeclaringType!.FullName + "." + item.Name, key, StringComparison.Ordinal));
            Assert.Equal(property.PropertyType.ToString(), field.GetProperty("valueType").GetString());
            Assert.Null(property.SetMethod);
            Assert.True(definitions.TryGetValue("P:" + key, out XElement? definition), key);
            Assert.False(string.IsNullOrWhiteSpace(definition.Value), key);
            foreach (string name in new[] { "definition", "units", "consistency", "resetPolicy", "overflow", "availability" })
                Assert.False(string.IsNullOrWhiteSpace(field.GetProperty(name).GetString()), name);
            string[] anchor = field.GetProperty("implementation").GetString()!.Split('#', 2);
            Assert.Equal(2, anchor.Length);
            Assert.Contains(anchor[1], File.ReadAllText(Path.Combine(root, "Supprocom.NativeAllocationManagement", anchor[0])), StringComparison.Ordinal);
            VerifyProof(field.GetProperty("positiveProof").GetString()!);
            VerifyProof(field.GetProperty("negativeProof").GetString()!);
        }
    }

    private static void Verify(NativeAllocationException failure, string kind, long generation, long current, string operation,
        int active, long allocation, NativeOwnerLifecycle lifecycle, int ownerWideReturns = 0, int ownerWideBusy = 0)
    {
        Assert.Equal(kind, failure.OwnerKind);
        Assert.Equal(generation, failure.Generation);
        Assert.Equal(current, failure.CurrentGeneration);
        Assert.Equal(operation, failure.Operation);
        Assert.Equal(active, failure.ActiveOperationCount);
        Assert.Equal(allocation, failure.AllocationId);
        Assert.Equal(lifecycle, failure.CurrentLifecycle);
        Assert.Equal(ownerWideReturns, failure.OwnerWideLeaseReturnCount);
        Assert.Equal(ownerWideBusy, failure.OwnerWideBusyGenerationCount);
    }

    private static void VerifyProof(string proof)
    {
        string[] names = proof.Split('.', 2);
        Assert.Equal(2, names.Length);
        Type type = typeof(NativeExceptionDiagnosticContractTests).Assembly.GetType(typeof(NativeExceptionDiagnosticContractTests).Namespace + "." + names[0], throwOnError: true)!;
        MethodInfo method = type.GetMethod(names[1], BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)!;
        Assert.NotNull(method);
        Assert.True(method.IsDefined(typeof(FactAttribute)) || method.IsDefined(typeof(TheoryAttribute)));
    }
}
