#pragma warning disable HLQ013
using System.Diagnostics.CodeAnalysis;

namespace Supprocom.NativeAllocationManagement.Tests;

internal sealed class Rng(int seed)
{
    private uint _s = (uint)seed * 2654435761u + 1;

    internal int Next(int max)
    {
        _s ^= _s << 13; _s ^= _s >> 17; _s ^= _s << 5;
        return (int)(_s % (uint)max);
    }

    internal int Next(int min, int max) => min + Next(max - min);
}

[Collection(EndedThreadGroup.Name)]
public sealed class BugHuntFuzzTests
{
    private static readonly int[] Lengths = [0, 1, 2, 3, 7, 8, 9, 31, 33, 100, 129, 1000, 5000, 70_000];

    private ref struct PoolSlots
    {
        internal Pooled<int> S0, S1, S2, S3, S4, S5;
        internal const int Count = 6;

        [UnscopedRef]
        internal ref Pooled<int> At(int i)
        {
            switch (i)
            {
                case 0: return ref S0;
                case 1: return ref S1;
                case 2: return ref S2;
                case 3: return ref S3;
                case 4: return ref S4;
                default: return ref S5;
            }
        }
    }

    [Theory]
    [InlineData(1, false, NativeMemoryReturn.Reuse)]
    [InlineData(2, true, NativeMemoryReturn.Reuse)]
    [InlineData(3, false, NativeMemoryReturn.Free)]
    [InlineData(4, true, NativeMemoryReturn.Free)]
    public void PoolModelFuzz(int seedBase, bool budgeted, NativeMemoryReturn policy)
    {
        TestThread.Run(() =>
        {
            for (int seed = seedBase * 1000; seed < seedBase * 1000 + 150; seed++)
            {
                RunPool(seed, budgeted, policy);
            }
        });
    }

    internal static void Drain()
    {
        while (NativeMemoryTestHooks.FaultInjectionPending)
        {
            try
            {
                using NativeArena a = new(1 << 16, NativeMemoryReturn.Free);
            }
            catch (NativeAllocationFailedException)
            {
            }
        }
    }

    private static void RunPool(int seed, bool budgeted, NativeMemoryReturn policy)
    {
        Rng rnd = new(seed);
        NativeMemoryBudget? budget = budgeted ? new NativeMemoryBudget(256L << 20) : null;
        int pre = rnd.Next(3) == 0 ? Lengths[rnd.Next(Lengths.Length)] : 0;
        NativePool<int> pool = budget is null
            ? new NativePool<int>(pre, policy)
            : new NativePool<int>(budget, pre, 0, policy);
        PoolSlots slots = default;
        int[] len = new int[PoolSlots.Count];
        int[] baseValue = new int[PoolSlots.Count];
        bool[] live = new bool[PoolSlots.Count];
        bool[] constant = new bool[PoolSlots.Count];
        try
        {
            for (int step = 0; step < 120; step++)
            {
                int op = rnd.Next(10);
                int slot = rnd.Next(PoolSlots.Count);
                switch (op)
                {
                    case 0:
                    case 1:
                    case 2:
                    {
                        if (live[slot]) break;
                        int n = Lengths[rnd.Next(Lengths.Length)];
                        int b = rnd.Next(1000) * 1000;
                        bool inject = rnd.Next(6) == 0;
                        if (inject) NativeMemoryTestHooks.FailNextAllocation();
                        try
                        {
                            if (op == 0)
                            {
                                slots.At(slot) = pool.Rent(n, w => { for (int i = 0; i < n; i++) w.Write(b + i); });
                            }
                            else if (op == 1)
                            {
                                slots.At(slot) = pool.Rent(n, -b - 1);
                            }
                            else
                            {
                                slots.At(slot) = pool.RentUninitialized(n);
                                Span<int> s = slots.At(slot).AsSpan();
                                for (int i = 0; i < s.Length; i++) s[i] = b + i;
                            }
                        }
                        catch (NativeAllocationFailedException) when (inject)
                        {
                            Drain();
                            break;
                        }
                        baseValue[slot] = b;
                        constant[slot] = op == 1;
                        len[slot] = n; live[slot] = true;
                        Assert.Equal(n, slots.At(slot).Length);
                        Assert.True(slots.At(slot).Capacity >= n);
                        break;
                    }
                    case 3:
                    case 4:
                        if (!live[slot]) break;
                        slots.At(slot).Dispose();
                        live[slot] = false;
                        break;
                    case 5:
                        pool.TrimRetainedMemory();
                        break;
                    case 6:
                        pool.TrimRetainedMemoryByBytes((nuint)rnd.Next(0, 100_000));
                        break;
                    case 7:
                    {
                        // Initializer that throws partway.
                        int n = Lengths[rnd.Next(1, Lengths.Length)];
                        Assert.Throws<InvalidOperationException>(() =>
                            pool.Rent(n, w => { w.Write(1); throw new InvalidOperationException("x"); }));
                        break;
                    }
                    case 8:
                    {
                        // Move to a free slot.
                        if (!live[slot]) break;
                        int to = rnd.Next(PoolSlots.Count);
                        if (live[to]) break;
                        Pooled<int> moved = Pooled<int>.Move(ref slots.At(slot));
                        slots.At(to) = moved;
                        live[to] = true; live[slot] = false;
                        len[to] = len[slot]; baseValue[to] = baseValue[slot]; constant[to] = constant[slot];
                        break;
                    }
                    default:
                    {
                        int n = Lengths[rnd.Next(Lengths.Length)];
                        int r = pool.Process(n, 7, 0, static (span, state) => span.Length == 0 ? 0 : span[^1]);
                        Assert.Equal(n == 0 ? 0 : 7, r);
                        break;
                    }
                }

                long expectedBytes = 0;
                for (int i = 0; i < PoolSlots.Count; i++)
                {
                    if (!live[i]) continue;
                    expectedBytes += (long)len[i] * 4;
                    Span<int> s = slots.At(i).AsSpan();
                    Assert.Equal(len[i], s.Length);
                    for (int k = 0; k < s.Length; k++)
                    {
                        int want = constant[i] ? -baseValue[i] - 1 : baseValue[i] + k;
                        if (s[k] != want) Assert.Fail($"seed {seed} step {step} op {op}: slot {i} idx {k} got {s[k]} want {want}");
                    }
                }

                Drain();
                NativeOwnerStatistics st = pool.GetStatistics();
                if (st.InitializedPayloadBytes != expectedBytes)
                    Assert.Fail($"seed {seed} step {step} op {op}: payload {st.InitializedPayloadBytes} expected {expectedBytes}");
                if (budget is not null)
                {
                    NativeMemoryBudgetStatistics bs = budget.CaptureStatistics();
                    if (bs.CommittedBytes != st.RetainedBytes || bs.ReservedBytes != 0)
                        Assert.Fail($"seed {seed} step {step} op {op}: budget committed {bs.CommittedBytes} reserved {bs.ReservedBytes} retained {st.RetainedBytes}");
                }
                Assert.True(st.PeakInitializedPayloadBytes >= st.InitializedPayloadBytes);
                Assert.True(st.PeakOutstandingNativeBytes >= st.OutstandingNativeBytes);
            }
        }
        finally
        {
        }

        Pooled<int> stale = default;
        int staleLength = -1;
        for (int i = 0; i < PoolSlots.Count; i++)
        {
            if (live[i])
            {
                stale = slots.At(i);
                staleLength = len[i];
                slots.At(i).Dispose();
                live[i] = false;
            }
        }

        if (staleLength >= 0)
        {
            bool threw = false;
            try { stale.Dispose(); } catch (NativeAllocationReturnedException) { threw = true; }
            Assert.True(threw, "double return of a stale copy must throw");
            threw = false;
            try { _ = stale.AsSpan(); } catch (NativeAllocationReturnedException) { threw = true; }
            Assert.True(threw, "AsSpan of a returned lease must throw");
        }

        NativeOwnerStatistics end = pool.GetStatistics();
        Assert.Equal(0, end.InitializedPayloadBytes);
        pool.Dispose();
        pool.Dispose();
        if (staleLength >= 0)
        {
            bool threw = false;
            try { _ = stale.AsSpan(); } catch (NativeAllocationDisposedException) { threw = true; }
            Assert.True(threw, "AsSpan of a lease of a disposed pool must throw");
            NativePool<int> second = budget is null ? new NativePool<int>(0, policy) : new NativePool<int>(budget, 0, 0, policy);
            Pooled<int> fresh = second.Rent(staleLength, 77);
            threw = false;
            try { stale.Dispose(); } catch (NativeAllocationDisposedException) { threw = true; }
            Assert.True(threw, "Dispose of a stale lease must not touch the next pool");
            threw = false;
            try { _ = stale.AsSpan(); } catch (NativeAllocationDisposedException) { threw = true; }
            Assert.True(threw);
            Span<int> fs = fresh.AsSpan();
            for (int q = 0; q < fs.Length; q++) Assert.Equal(77, fs[q]);
            fresh.Dispose();
            second.Dispose();
        }

        if (budget is not null && policy == NativeMemoryReturn.Free)
        {
            NativeMemoryBudgetStatistics bs = budget.CaptureStatistics();
            Assert.Equal(0, bs.CommittedBytes);
            Assert.Equal(0, bs.ReservedBytes);
        }
    }
}
