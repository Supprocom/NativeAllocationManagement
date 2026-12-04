using Supprocom.NativeAllocationManagement;

namespace Supprocom.NativeAllocationManagement.Tests;

public sealed class RuntimeConcurrencyCoverageTests
{
    // A lambda cannot capture a ref struct lease (CS8175), so the stale read is caught here.
    private static NativeAllocationException? StaleReadFailure(scoped ConcurrentPooled<int> lease)
    {
        try
        {
            _ = lease.Read(static view => view.Length);
            return null;
        }
        catch (NativeAllocationException exception)
        {
            return exception;
        }
    }

    [Fact]
    public async Task EveryNativeTouchAppliesTheSelectedReturnPolicyWhileEntered()
    {
        string[] operations = ["Clear", "CopyFrom", "CopyTo", "Access", "Read"];
        foreach (NativeMemoryReturn policy in Enum.GetValues<NativeMemoryReturn>())
        {
            NativeConcurrentPool<string> pool = new();
            try
            {
                foreach (string operation in operations)
                {
                    await RaceReturnAgainstOperationAsync(pool, policy, operation);
                }
            }
            finally
            {
                NativeMemoryTestHooks.Reset();
                pool.Dispose();
            }
        }
    }

    [Fact]
    public async Task EveryNativeTouchBlocksAWholeGenerationReturnBeforeEntry()
    {
        string[] operations = ["Clear", "CopyFrom", "CopyTo", "Access", "Read"];
        foreach (NativeMemoryReturn policy in Enum.GetValues<NativeMemoryReturn>())
        {
            foreach (string operation in operations)
            {
                await RaceReturnIsRefusedBeforeOperationEntryAsync(policy, operation);
            }
        }
    }

    [Fact]
    public async Task EveryArenaNativeTouchAppliesBothReturnPoliciesWhileEntered()
    {
        string[] operations = ["Clear", "CopyFrom", "CopyTo", "Access", "Read"];
        foreach (NativeMemoryReturn policy in Enum.GetValues<NativeMemoryReturn>())
        {
            foreach (string operation in operations)
            {
                await RaceArenaTransitionAgainstOperationAsync(policy, operation, returnMemory: true);
                await RaceArenaTransitionAgainstOperationAsync(policy, operation, returnMemory: false);
            }
        }
    }

    [Fact]
    public async Task EveryArenaNativeTouchRejectsASelectedTransitionThatWinsBeforeEntry()
    {
        string[] operations = ["Clear", "CopyFrom", "CopyTo", "Access", "Read"];
        foreach (NativeMemoryReturn policy in Enum.GetValues<NativeMemoryReturn>())
        {
            foreach (string operation in operations)
            {
                await RaceArenaTransitionWinsBeforeEntryAsync(policy, operation, returnMemory: true);
                await RaceArenaTransitionWinsBeforeEntryAsync(policy, operation, returnMemory: false);
            }
        }
    }

    [Fact]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "The test intentionally captures arbitrary callback or worker failures for lifecycle assertions.")]
    public async Task DisposeRestoresActiveStateAfterAConcurrentOperationWins()
    {
        foreach (NativeMemoryReturn policy in Enum.GetValues<NativeMemoryReturn>())
        {
            NativeConcurrentPool<string> pool = new(returnMemoryOnDispose: policy);
            using ManualResetEventSlim entered = new();
            using ManualResetEventSlim release = new();
            Exception? disposeException = null;
            NativeMemoryTestHooks.SetOperationEntered(operation =>
            {
                if (!string.Equals(operation, nameof(ConcurrentPooled<string>.Access), StringComparison.Ordinal))
                {
                    return;
                }

                entered.Set();
                try
                {
                    pool.Dispose();
                }
                catch (Exception exception)
                {
                    disposeException = exception;
                }

                release.Wait(TimeSpan.FromSeconds(10));
            });

            try
            {
                Task worker = Task.Run(() =>
                {
                    ConcurrentPooled<string> lease = pool.Rent(1, static writer => writer.Fill(default!));
                    try
                    {
                        lease.Access(static span => span[0] = "5");
                    }
                    finally
                    {
                        lease.Dispose();
                    }
                });

                Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
                release.Set();
                await worker.ConfigureAwait(true);
                Assert.IsType<NativeAllocationInUseException>(disposeException);

                pool.Dispose();
            }
            finally
            {
                release.Set();
                NativeMemoryTestHooks.Reset();
            }
        }
    }

    [Fact]
    public async Task TrimNeverFreesAUnitWhileItsOperationIsEntered()
    {
        foreach (NativeMemoryReturn policy in Enum.GetValues<NativeMemoryReturn>())
        {
            for (int trimKind = 0; trimKind < 3; trimKind++)
            {
                using NativeConcurrentPool<string> pool = new(preLease: 16, returnMemoryOnDispose: policy);
                using ManualResetEventSlim entered = new();
                using ManualResetEventSlim release = new();
                NativeMemoryTestHooks.SetOperationEntered(operation =>
                {
                    if (string.Equals(operation, nameof(ConcurrentPooled<string>.Access), StringComparison.Ordinal))
                    {
                        entered.Set();
                        release.Wait(TimeSpan.FromSeconds(10));
                    }
                });

                try
                {
                    Task worker = Task.Run(() =>
                    {
                        ConcurrentPooled<string> lease = pool.Rent(4, static writer => writer.Fill(default!));
                        try
                        {
                            lease.Access(static span => span[0] = "1");
                        }
                        finally
                        {
                            lease.Dispose();
                        }
                    });

                    Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
                    Assert.Equal((nuint)0, TrimPool(pool, trimKind));
                    release.Set();
                    await worker.ConfigureAwait(true);
                    Assert.True(TrimPool(pool, trimKind) > 0);
                }
                finally
                {
                    release.Set();
                    NativeMemoryTestHooks.Reset();
                    pool.Dispose();
                }

                NativeConcurrentArena arena = new(4096, policy);
                using ManualResetEventSlim arenaEntered = new();
                using ManualResetEventSlim arenaRelease = new();
                NativeMemoryTestHooks.SetOperationEntered(operation =>
                {
                    if (string.Equals(operation, nameof(ConcurrentArenaLease<int>.Access), StringComparison.Ordinal))
                    {
                        arenaEntered.Set();
                        arenaRelease.Wait(TimeSpan.FromSeconds(10));
                    }
                });

                try
                {
                    Task worker = Task.Run(() =>
                    {
                        ConcurrentArenaLease<int> lease = arena.Scratch<int>(4, static writer => writer.Fill(default!));
                        lease.Access(static span => span[0] = 2);
                    });

                    Assert.True(arenaEntered.Wait(TimeSpan.FromSeconds(10)));
                    Assert.Equal((nuint)0, TrimArena(arena, trimKind));
                    arenaRelease.Set();
                    await worker.ConfigureAwait(true);
                    arena.ReleaseLeasesToNativeMemory();
                    Assert.True(TrimArena(arena, trimKind) > 0);
                }
                finally
                {
                    arenaRelease.Set();
                    NativeMemoryTestHooks.Reset();
                    arena.Dispose();
                }
            }
        }
    }

    [Fact]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "The test intentionally captures arbitrary callback or worker failures for lifecycle assertions.")]
    public void ReturnAndReLeaseRaceIsSerializedForBothPolicies()
    {
        foreach (NativeMemoryReturn policy in Enum.GetValues<NativeMemoryReturn>())
        {
            NativeConcurrentPool<int> pool = new(returnMemoryOnDispose: policy);
            using Barrier barrier = new(3);
            Exception? returnException = null;
            Exception? leaseException = null;

            Thread returnThread = new(() =>
            {
                barrier.SignalAndWait(TimeSpan.FromSeconds(10));
                try
                {
                    Return(pool, policy);
                }
                catch (Exception exception)
                {
                    returnException = exception;
                }
            });
            Thread leaseThread = new(() =>
            {
                barrier.SignalAndWait(TimeSpan.FromSeconds(10));
                try
                {
                    pool.LeaseFromMemory();
                }
                catch (Exception exception)
                {
                    leaseException = exception;
                }
            });

            returnThread.Start();
            leaseThread.Start();
            barrier.SignalAndWait(TimeSpan.FromSeconds(10));
            Assert.True(returnThread.Join(TimeSpan.FromSeconds(10)));
            Assert.True(leaseThread.Join(TimeSpan.FromSeconds(10)));
            Assert.Null(returnException);
            Assert.True(leaseException is null or NativeAllocationStateException or NativeAllocationInUseException, leaseException?.ToString());

            if (leaseException is null)
            {
                ConcurrentPooled<int> lease = pool.Rent(1, static writer => writer.Fill(default!));
                Assert.Equal(0, lease.Read(__namIndexedView => __namIndexedView[0]));
                lease.Dispose();
            }

            pool.Dispose();
        }
    }

    [Fact]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "The test intentionally captures arbitrary callback or worker failures for lifecycle assertions.")]
    public void ReLeaseAndDisposeRacePublishesAtMostOneTerminalState()
    {
        for (int iteration = 0; iteration < 16; iteration++)
        {
            NativeConcurrentPool<int> pool = new();
            pool.ReturnMemoryToNativeMemory();
            using Barrier barrier = new(3);
            Exception? leaseException = null;
            Exception? disposeException = null;
            Thread leaseThread = new(() =>
            {
                barrier.SignalAndWait(TimeSpan.FromSeconds(10));
                try
                {
                    pool.LeaseFromMemory();
                }
                catch (Exception exception)
                {
                    leaseException = exception;
                }
            });
            Thread disposeThread = new(() =>
            {
                barrier.SignalAndWait(TimeSpan.FromSeconds(10));
                try
                {
                    pool.Dispose();
                }
                catch (Exception exception)
                {
                    disposeException = exception;
                }
            });

            leaseThread.Start();
            disposeThread.Start();
            barrier.SignalAndWait(TimeSpan.FromSeconds(10));
            Assert.True(leaseThread.Join(TimeSpan.FromSeconds(10)));
            Assert.True(disposeThread.Join(TimeSpan.FromSeconds(10)));
            Assert.True(leaseException is null or NativeAllocationDisposedException, leaseException?.ToString());
            Assert.Null(disposeException);

            if (leaseException is null)
            {
                try
                {
                    ConcurrentPooled<int> lease = pool.Rent(1, static writer => writer.Fill(default!));
                    lease.Dispose();
                }
                catch (NativeAllocationDisposedException)
                {
                }

                pool.Dispose();
            }
        }
    }

    [Fact]
    public void LocalCopiedAndFieldOwnerAliasesRemainGenerationSafe()
    {
        NativeConcurrentPool<int> pool = new();
        NativeConcurrentPool<int> localAlias = pool;
        FieldOwner holder = new(pool);
        ConcurrentPooled<int> localLease = localAlias.Rent(1, static writer => writer.Fill(default!));
        ConcurrentPooled<int> copiedLease = localLease;
        ConcurrentPooled<int> fieldLease = holder.Pool.Rent(1, static writer => writer.Fill(default!));

        try
        {
            Assert.Throws<NativeAllocationInUseException>(pool.ReturnMemoryToNativeMemory);
            Assert.Equal(0, copiedLease.Read(static view => view[0]));
            localLease.Dispose();
            fieldLease.Dispose();
            pool.ReturnMemoryToNativeMemory();
            Assert.IsAssignableFrom<NativeAllocationException>(StaleReadFailure(copiedLease));
            Assert.IsAssignableFrom<NativeAllocationException>(StaleReadFailure(fieldLease));
        }
        finally
        {
            localLease.Dispose();
            copiedLease.Dispose();
            fieldLease.Dispose();
            holder.Pool.Dispose();
        }
    }

    [Fact]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "The test intentionally captures arbitrary callback or worker failures for lifecycle assertions.")]
    public void ReturnAndDisposeRaceIsRefusedWhileALeaseIsOut()
    {
        for (int iteration = 0; iteration < 32; iteration++)
        {
            NativeConcurrentPool<int> pool = new(preLease: 2);
            ConcurrentPooled<int> stale = pool.Rent(1, static writer => writer.Fill(default!));
            using Barrier barrier = new(3);
            Exception? returnException = null;
            Exception? disposeException = null;

            Thread returnThread = new(() =>
            {
                barrier.SignalAndWait(TimeSpan.FromSeconds(10));
                try
                {
                    pool.ReturnMemoryToNativeMemory();
                }
                catch (Exception exception)
                {
                    returnException = exception;
                }
            });
            Thread disposeThread = new(() =>
            {
                barrier.SignalAndWait(TimeSpan.FromSeconds(10));
                try
                {
                    pool.Dispose();
                }
                catch (Exception exception)
                {
                    disposeException = exception;
                }
            });

            returnThread.Start();
            disposeThread.Start();
            barrier.SignalAndWait(TimeSpan.FromSeconds(10));
            Assert.True(returnThread.Join(TimeSpan.FromSeconds(10)));
            Assert.True(disposeThread.Join(TimeSpan.FromSeconds(10)));
            Assert.IsType<NativeAllocationInUseException>(returnException);
            Assert.IsType<NativeAllocationInUseException>(disposeException);
            Assert.Equal(0, stale.Read(static view => view[0]));
            stale.Dispose();
            pool.Dispose();
        }
    }

    private static async Task RaceReturnAgainstOperationAsync(
        NativeConcurrentPool<string> pool,
        NativeMemoryReturn policy,
        string operation)
    {
        using ManualResetEventSlim entered = new();
        using ManualResetEventSlim release = new();
        NativeMemoryTestHooks.SetOperationEntered(name =>
        {
            if (string.Equals(name, operation, StringComparison.Ordinal))
            {
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(10));
            }
        });

        try
        {
            Task worker = Task.Run(() => ExecuteOperation(pool, operation));
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)), $"Operation {operation} did not enter.");

            NativeAllocationInUseException exception =
                Assert.Throws<NativeAllocationInUseException>(() => Return(pool, policy));
            Assert.Contains("No lease was invalidated", exception.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(NativeOwnerLifecycle.Active, pool.CurrentLifecycle);
            NativeMemoryTestHooks.SetOperationEntered(null);
            release.Set();
            await worker.ConfigureAwait(true);

            Return(pool, policy);
            Assert.Equal(NativeOwnerLifecycle.Returned, pool.CurrentLifecycle);
            Assert.Throws<NativeAllocationReturnedException>(() => pool.Rent(1, static writer => writer.Fill(default!)));
            pool.LeaseFromMemory();
            ConcurrentPooled<string> current = pool.Rent(1, static writer => writer.Fill(default!));
            current.Access(__namIndexedView => __namIndexedView[0] = "17");
            Assert.Equal("17", current.Read(__namIndexedView => __namIndexedView[0]));
            current.Dispose();
        }
        finally
        {
            release.Set();
        }
    }

    private static async Task RaceArenaTransitionAgainstOperationAsync(
        NativeMemoryReturn policy,
        string operation,
        bool returnMemory)
    {
        NativeConcurrentArena arena = new(returnMemoryOnDispose: policy);
        using ManualResetEventSlim entered = new();
        using ManualResetEventSlim release = new();
        NativeMemoryTestHooks.SetOperationEntered(name =>
        {
            if (string.Equals(name, operation, StringComparison.Ordinal))
            {
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(10));
            }
        });

        try
        {
            Task worker = Task.Run(() =>
            {
                ConcurrentArenaLease<int> lease = arena.Scratch<int>(2, static writer => writer.Fill(default!));
                ExecuteArenaOperation(lease, operation);
            });

            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)), $"Arena operation {operation} did not enter.");
            if (returnMemory)
            {
                if (policy == NativeMemoryReturn.Free)
                {
                    NativeAllocationInUseException exception = Assert.Throws<NativeAllocationInUseException>(arena.ReturnMemoryToNativeMemory);
                    Assert.Equal(NativeOwnerLifecycle.Active, exception.CurrentLifecycle);
                    Assert.Equal(NativeOwnerLifecycle.Active, arena.CurrentLifecycle);
                }
                else
                {
                    arena.ReturnMemoryToGarbageCollector();
                    Assert.Equal(NativeOwnerLifecycle.Returned, arena.CurrentLifecycle);
                }
            }
            else
            {
                if (policy == NativeMemoryReturn.Free)
                {
                    NativeAllocationInUseException exception = Assert.Throws<NativeAllocationInUseException>(arena.ReleaseLeasesToNativeMemory);
                    Assert.Equal(NativeOwnerLifecycle.Active, exception.CurrentLifecycle);
                    Assert.Equal(NativeOwnerLifecycle.Active, arena.CurrentLifecycle);
                }
                else
                {
                    arena.ReleaseLeasesToGarbageCollector();
                    Assert.Equal(NativeOwnerLifecycle.Active, arena.CurrentLifecycle);
                }
            }

            release.Set();
            await worker.ConfigureAwait(true);

            if (returnMemory)
            {
                if (policy == NativeMemoryReturn.Free)
                {
                    arena.ReturnMemoryToNativeMemory();
                }
                else
                {
                    arena.LeaseFromMemory();
                }
            }
            else if (policy == NativeMemoryReturn.Free)
            {
                arena.ReleaseLeasesToNativeMemory();
            }
        }
        finally
        {
            release.Set();
            NativeMemoryTestHooks.Reset();
            arena.Dispose();
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "The test intentionally captures arbitrary callback or worker failures for lifecycle assertions.")]
    private static async Task RaceArenaTransitionWinsBeforeEntryAsync(
        NativeMemoryReturn policy,
        string operation,
        bool returnMemory)
    {
        NativeConcurrentArena arena = new(returnMemoryOnDispose: policy);
        using ManualResetEventSlim beforeEntry = new();
        using ManualResetEventSlim release = new();
        NativeMemoryTestHooks.SetBeforeOperationEntry(name =>
        {
            if (string.Equals(name, operation, StringComparison.Ordinal))
            {
                beforeEntry.Set();
                release.Wait(TimeSpan.FromSeconds(10));
            }
        });

        try
        {
            Task<Exception?> worker = Task.Run(() =>
            {
                try
                {
                    ExecuteArenaOperation(arena.Scratch<int>(2, static writer => writer.Fill(default!)), operation);
                    return (Exception?)null;
                }
                catch (Exception exception)
                {
                    return exception;
                }
            });

            Assert.True(beforeEntry.Wait(TimeSpan.FromSeconds(10)), $"Arena operation {operation} did not reach its entry barrier.");
            if (returnMemory)
            {
                if (policy == NativeMemoryReturn.Free)
                {
                    arena.ReturnMemoryToNativeMemory();
                }
                else
                {
                    arena.ReturnMemoryToGarbageCollector();
                }
            }
            else if (policy == NativeMemoryReturn.Free)
            {
                arena.ReleaseLeasesToNativeMemory();
            }
            else
            {
                arena.ReleaseLeasesToGarbageCollector();
            }

            release.Set();
            Assert.IsType<NativeAllocationReturnedException>(await worker.ConfigureAwait(true));
        }
        finally
        {
            release.Set();
            NativeMemoryTestHooks.Reset();
            arena.Dispose();
        }
    }

    private static void ExecuteArenaOperation(ConcurrentArenaLease<int> lease, string operation)
    {
        switch (operation)
        {
            case "Clear":
                lease.Clear();
                break;
            case "CopyFrom":
                lease.CopyFrom(new int[2]);
                break;
            case "CopyTo":
                lease.CopyTo(new int[2]);
                break;
            case "Access":
                lease.Access(static span => span[0] = 1);
                break;
            case "Read":
                _ = lease.Read(static span => span[0]);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(operation), operation, "Unknown test operation.");
        }
    }

    private static void Return<T>(NativeConcurrentPool<T> pool, NativeMemoryReturn policy)
    {
        if (policy == NativeMemoryReturn.Free)
        {
            pool.ReturnMemoryToNativeMemory();
        }
        else
        {
            pool.ReturnMemoryToGarbageCollector();
        }
    }

    private static nuint TrimPool<T>(NativeConcurrentPool<T> pool, int trimKind) => trimKind switch
    {
        0 => pool.TrimRetainedMemory(),
        1 => pool.TrimRetainedMemoryByBytes(1),
        _ => pool.TrimRetainedMemoryByLeaseSize(1)
    };

    private static nuint TrimArena(NativeConcurrentArena arena, int trimKind) => trimKind switch
    {
        0 => arena.TrimRetainedMemory(),
        1 => arena.TrimRetainedMemoryByBytes(1),
        _ => arena.TrimRetainedMemoryByLeaseSize<int>(1)
    };

    private static void ExecuteOperation(NativeConcurrentPool<string> pool, string operation)
    {
        ConcurrentPooled<string> lease = pool.Rent(2, static writer => writer.Fill(default!));
        try
        {
            switch (operation)
            {
                case "Clear":
                    lease.Clear();
                    break;
                case "CopyFrom":
                    lease.CopyFrom(new string[2]);
                    break;
                case "CopyTo":
                    lease.CopyTo(new string[2]);
                    break;
                case "Access":
                    lease.Access(static span => span[0] = "1");
                    break;
                case "Read":
                    _ = lease.Read(static span => span[0]);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(operation), operation, "Unknown test operation.");
            }
        }
        finally
        {
            lease.Dispose();
        }
    }

    private sealed class FieldOwner
    {
        internal FieldOwner(NativeConcurrentPool<int> pool)
        {
            Pool = pool;
        }

        internal NativeConcurrentPool<int> Pool { get; }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "The test intentionally captures arbitrary callback or worker failures for lifecycle assertions.")]
    private static async Task RaceReturnIsRefusedBeforeOperationEntryAsync(NativeMemoryReturn policy, string operation)
    {
        NativeConcurrentPool<string> pool = new();
        using ManualResetEventSlim beforeEntry = new();
        using ManualResetEventSlim release = new();
        NativeMemoryTestHooks.SetBeforeOperationEntry(name =>
        {
            if (string.Equals(name, operation, StringComparison.Ordinal))
            {
                beforeEntry.Set();
                release.Wait(TimeSpan.FromSeconds(10));
            }
        });

        try
        {
            Task<Exception?> worker = Task.Run(() =>
            {
                ConcurrentPooled<string> lease = pool.Rent(2, static writer => writer.Fill(default!));
                try
                {
                    ExecuteOperation(pool, operation);
                    return (Exception?)null;
                }
                catch (Exception exception)
                {
                    return exception;
                }
                finally
                {
                    lease.Dispose();
                }
            });

            Assert.True(beforeEntry.Wait(TimeSpan.FromSeconds(10)), $"Operation {operation} did not reach its entry barrier.");
            Assert.Throws<NativeAllocationInUseException>(() => Return(pool, policy));

            release.Set();
            Exception? exception = await worker.ConfigureAwait(true);
            Assert.Null(exception);
        }
        finally
        {
            release.Set();
            NativeMemoryTestHooks.Reset();
            pool.Dispose();
        }
    }
}
