namespace Supprocom.NativeAllocationManagement.Tests;

public sealed class NativeDirectOwnerDiagnosticTests
{
    [Fact]
    public void WorkspaceProcessesPreviouslyInitializedStorageWithoutPublishingPersistentDemand()
    {
        using NativeWorkspace<int> workspace = new(8);
        AssertDirect(workspace.GetStatistics(), workspace.Id, NativeOwnerModel.ThreadConfinedWorkspace, 0, 32, 32);
        int result = workspace.Process(4, values =>
        {
            AssertDirect(workspace.GetStatistics(), workspace.Id, NativeOwnerModel.ThreadConfinedWorkspace, 16, 32, 32);
            Assert.Equal(0, values[3]);
            values.Fill(42);
        }, values =>
        {
            Assert.Throws<InvalidOperationException>(workspace.Reset);
            Assert.Throws<InvalidOperationException>(workspace.Dispose);
            Assert.Throws<InvalidOperationException>(() => workspace.Process(0, 0, static (_, state) => state));
            return values[3];
        });
        Assert.Equal(42, result);
        Assert.Equal(0, workspace.Length);
        AssertDirect(workspace.GetStatistics(), workspace.Id, NativeOwnerModel.ThreadConfinedWorkspace, 0, 32, 32);
        Assert.Throws<InvalidOperationException>(() => workspace.Read(static view => view[0]));
    }

    [Fact]
    public void WorkspaceStateProcessAndZeroLengthKeepTheSameEnteredUseGuards()
    {
        using NativeWorkspace<int> workspace = new(8);
        int result = workspace.Process(6, workspace, static (values, owner) =>
        {
            Assert.Equal(24, owner.GetStatistics().RequestedBytes);
            Assert.Throws<InvalidOperationException>(owner.Dispose);
            values.Fill(7);
            return values[5];
        });
        Assert.Equal(7, result);
        Assert.Equal(0, workspace.GetStatistics().RequestedBytes);
        Assert.Equal(17, workspace.Process(0, workspace, static (values, owner) =>
        {
            Assert.Equal(0, values.Length);
            Assert.Equal(0, owner.GetStatistics().RequestedBytes);
            Assert.Throws<InvalidOperationException>(owner.Dispose);
            return 17;
        }));
        workspace.Reset();
    }

    [Fact]
    public void WorkspaceCheckedInitializationExcludesIncompleteProducersAndPreservesPeaksAfterReset()
    {
        using NativeWorkspace<int> workspace = new(8);
        Assert.Throws<InvalidOperationException>(() => workspace.Initialize(4, writer =>
        {
            writer.Write(42);
            Assert.Equal(0, workspace.GetStatistics().RequestedBytes);
        }));
        workspace.Initialize(3, writer =>
        {
            writer.Fill(17);
        });
        AssertDirect(workspace.GetStatistics(), workspace.Id, NativeOwnerModel.ThreadConfinedWorkspace, 12, 32, 32);
        Assert.Equal(17, workspace.Read(static view => view[2]));
        workspace.Reset();
        AssertDirect(workspace.GetStatistics(), workspace.Id, NativeOwnerModel.ThreadConfinedWorkspace, 0, 32, 32);
        workspace.Dispose();
        AssertDirect(workspace.GetStatistics(), workspace.Id, NativeOwnerModel.ThreadConfinedWorkspace, 0, 0, 32);
        Assert.Equal(NativeOwnerLifecycle.Disposed, workspace.CaptureDiagnosticSnapshot().Lifecycle);
    }

    [Fact]
    public void InvalidAndPreCancelledWorkspaceRequestsDoNotInventEnteredDemand()
    {
        using NativeWorkspace<int> workspace = new(8);
        Assert.Throws<ArgumentOutOfRangeException>(() => workspace.Process(9, 0, static (_, state) => state));
        Assert.Throws<ArgumentOutOfRangeException>(() => workspace.Process(-1, 0, static (_, state) => state));
        using CancellationTokenSource cancellation = new();
        cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => workspace.Process(8, 0, static (_, state) => state, cancellation.Token));
        AssertDirect(workspace.GetStatistics(), workspace.Id, NativeOwnerModel.ThreadConfinedWorkspace, 0, 32, 32);
        Assert.Throws<InvalidOperationException>(() => workspace.Process<int, int>(5, 0, static (_, _) => throw new InvalidOperationException("Entered failure.")));
        AssertDirect(workspace.GetStatistics(), workspace.Id, NativeOwnerModel.ThreadConfinedWorkspace, 0, 32, 32);
    }

    [Fact]
    public void WorkspaceObserversRemainThreadConfinedAfterRelease()
    {
        NativeMemoryBudget budget = new(32);
        using NativeWorkspace<int> workspace = new(budget, 8);
        workspace.Dispose();
        Assert.Equal(0, budget.CaptureStatistics().CommittedBytes);
        Exception? failure = null;
        Thread worker = new(() =>
        {
            try { _ = workspace.GetStatistics(); }
            catch (InvalidOperationException exception) { failure = exception; }
        });
        worker.Start();
        Assert.True(worker.Join(TimeSpan.FromSeconds(10)));
        Assert.IsType<InvalidOperationException>(failure);
        Assert.Equal(32, workspace.CaptureDiagnosticSnapshot().PeakOutstandingNativeBytes);
    }

    [Fact]
    public void DirectCapturesAllocateNothingAndMeasurementResetDoesNotChangeOwnerHistories()
    {
        using NativeWorkspace<int> first = new(4);
        using NativeWorkspace<int> workspace = new(8);
        first.Initialize(1, static writer => writer.Fill(42));
        workspace.Initialize(3, static writer => writer.Fill(17));
        long before = GC.GetAllocatedBytesForCurrentThread();
        long observed = 0;
        for (int index = 0; index < 1_024; index++)
        {
            observed += first.GetStatistics().PeakOutstandingNativeBytes;
            observed += workspace.GetStatistics().PeakOutstandingNativeBytes;
        }
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.Equal(49_152, observed);
        try
        {
            NativeMemoryTestHooks.Reset();
            first.Dispose(); workspace.Dispose();
            Assert.Equal(16, first.CaptureDiagnosticSnapshot().PeakOutstandingNativeBytes);
            Assert.Equal(32, workspace.CaptureDiagnosticSnapshot().PeakOutstandingNativeBytes);
        }
        finally { NativeMemoryTestHooks.Reset(); }
    }

    private static void AssertDirect(NativeOwnerStatistics actual, long id, NativeOwnerModel model,
        long initialized, long backing, long backingPeak)
    {
        Assert.Equal(id, actual.OwnerId);
        Assert.Equal(model, actual.Model);
        Assert.Equal(initialized, actual.RequestedBytes);
        Assert.Equal(backing, actual.OutstandingNativeBytes);
        Assert.Equal(backingPeak, actual.PeakOutstandingNativeBytes);
        Assert.Equal(0, actual.DetachedNativeBytes);
        Assert.Equal(0, actual.BorrowedBytes);
        Assert.Equal(0, actual.RetiredBytes);
        Assert.False(actual.HistoryOverflowed);
    }
}
