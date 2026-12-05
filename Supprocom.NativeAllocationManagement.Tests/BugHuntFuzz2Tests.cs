#pragma warning disable HLQ013
using System.Diagnostics.CodeAnalysis;

namespace Supprocom.NativeAllocationManagement.Tests;

[Collection(EndedThreadGroup.Name)]
public sealed class BugHuntFuzz2Tests
{
    private static readonly int[] Lengths = [0, 1, 2, 3, 7, 8, 9, 31, 33, 100, 129, 1000, 5000, 70_000, 300_000];

    private ref struct ArenaSlots
    {
        internal ArenaLease<int> S0, S1, S2, S3, S4, S5, S6, S7;
        internal const int Count = 8;

        [UnscopedRef]
        internal ref ArenaLease<int> At(int i)
        {
            switch (i)
            {
                case 0: return ref S0;
                case 1: return ref S1;
                case 2: return ref S2;
                case 3: return ref S3;
                case 4: return ref S4;
                case 5: return ref S5;
                case 6: return ref S6;
                default: return ref S7;
            }
        }
    }

    private ref struct LocalSlots
    {
        internal Local<int> S0, S1, S2, S3, S4, S5, S6, S7;
        internal const int Count = 8;

        [UnscopedRef]
        internal ref Local<int> At(int i)
        {
            switch (i)
            {
                case 0: return ref S0;
                case 1: return ref S1;
                case 2: return ref S2;
                case 3: return ref S3;
                case 4: return ref S4;
                case 5: return ref S5;
                case 6: return ref S6;
                default: return ref S7;
            }
        }
    }

    [Theory]
    [InlineData(1, false, NativeMemoryReturn.Reuse)]
    [InlineData(2, true, NativeMemoryReturn.Reuse)]
    [InlineData(3, false, NativeMemoryReturn.Free)]
    [InlineData(4, true, NativeMemoryReturn.Free)]
    public void ArenaModelFuzz(int seedBase, bool budgeted, NativeMemoryReturn policy)
    {
        TestThread.Run(() =>
        {
            for (int seed = seedBase * 1000; seed < seedBase * 1000 + 150; seed++)
            {
                RunArena(seed, budgeted, policy);
            }
        });
    }

    private static void RunArena(int seed, bool budgeted, NativeMemoryReturn policy)
    {
        Rng rnd = new(seed);
        NativeMemoryBudget? budget = budgeted ? new NativeMemoryBudget(512L << 20) : null;
        nuint pre = rnd.Next(3) == 0 ? (nuint)Lengths[rnd.Next(Lengths.Length)] * 4 : 0;
        NativeArena arena = budget is null ? new NativeArena(pre, policy) : new NativeArena(budget, pre, policy);
        ArenaSlots slots = default;
        int[] len = new int[ArenaSlots.Count];
        int[] baseValue = new int[ArenaSlots.Count];
        bool[] live = new bool[ArenaSlots.Count];
        bool[] scoped = new bool[ArenaSlots.Count];
        bool[] constant = new bool[ArenaSlots.Count];
        long payload = 0, scopedPayload = 0;
        for (int step = 0; step < 150; step++)
        {
            int op = rnd.Next(12);
            int slot = rnd.Next(ArenaSlots.Count);
            string where = $"seed {seed} step {step} op {op}";
            switch (op)
            {
                case 0:
                case 1:
                case 2:
                case 3:
                {
                    int n = Lengths[rnd.Next(Lengths.Length)];
                    int b = rnd.Next(1000) * 1000;
                    bool sc = rnd.Next(2) == 0;
                    bool inject = rnd.Next(6) == 0;
                    if (inject) NativeMemoryTestHooks.FailNextAllocation();
                    ArenaLease<int> lease;
                    try
                    {
                        if (op == 0 || op == 3)
                        {
                            lease = sc ? arena.ScratchScoped<int>(n, w => { for (int i = 0; i < n; i++) w.Write(b + i); })
                                       : arena.Scratch<int>(n, w => { for (int i = 0; i < n; i++) w.Write(b + i); });
                        }
                        else if (op == 1)
                        {
                            lease = sc ? arena.ScratchScoped(n, -b - 1) : arena.Scratch(n, -b - 1);
                        }
                        else
                        {
                            lease = sc ? arena.ScratchScopedUninitialized<int>(n) : arena.ScratchUninitialized<int>(n);
                            Span<int> s = lease.AsSpan();
                            for (int i = 0; i < s.Length; i++) s[i] = b + i;
                        }
                    }
                    catch (NativeAllocationFailedException) when (inject)
                    {
                        BugHuntFuzzTests.Drain();
                        break;
                    }
                    slots.At(slot) = lease;
                    baseValue[slot] = b;
                    constant[slot] = op == 1;
                    len[slot] = n; live[slot] = true; scoped[slot] = sc;
                    payload += (long)n * 4;
                    if (sc) scopedPayload += (long)n * 4;
                    break;
                }
                case 4:
                {
                    int n = Lengths[rnd.Next(1, Lengths.Length)];
                    bool sc = rnd.Next(2) == 0;
                    Assert.Throws<InvalidOperationException>(() =>
                    {
                        NativeLeaseInitializer<int> init = w => { w.Write(1); throw new InvalidOperationException("x"); };
                        if (sc) arena.ScratchScoped(n, init); else arena.Scratch(n, init);
                    });
                    break;
                }
                case 5:
                    arena.Reset();
                    Array.Clear(live);
                    payload = 0; scopedPayload = 0;
                    break;
                case 6:
                    arena.RecycleScoped();
                    for (int i = 0; i < ArenaSlots.Count; i++) if (scoped[i]) live[i] = false;
                    payload -= scopedPayload; scopedPayload = 0;
                    break;
                case 7:
                    arena.TrimRetainedMemory();
                    break;
                case 8:
                    arena.TrimRetainedMemoryByBytes((nuint)rnd.Next(0, 200_000));
                    break;
                case 9:
                {
                    // Growth while a span is held through Access.
                    if (!live[slot]) break;
                    int n = Lengths[rnd.Next(Lengths.Length)];
                    int bb = baseValue[slot]; int ln = len[slot];
                    slots.At(slot).Access(view =>
                    {
                        view.AsSpan();
                    });
                    break;
                }
                default:
                {
                    int n = Lengths[rnd.Next(Lengths.Length)];
                    ArenaLease<int> t = arena.Scratch(n, 5);
                    payload += (long)n * 4;
                    // leave it untracked
                    _ = t;
                    break;
                }
            }

            for (int i = 0; i < ArenaSlots.Count; i++)
            {
                if (!live[i]) continue;
                Span<int> s = slots.At(i).AsSpan();
                Assert.Equal(len[i], s.Length);
                for (int k = 0; k < s.Length; k++)
                {
                    int want = constant[i] ? -baseValue[i] - 1 : baseValue[i] + k;
                    if (s[k] != want) Assert.Fail($"{where}: slot {i} idx {k} got {s[k]} want {want}");
                }
            }

            BugHuntFuzzTests.Drain();
            NativeOwnerStatistics st = arena.GetStatistics();
            if (st.InitializedPayloadBytes != payload)
                Assert.Fail($"{where}: payload {st.InitializedPayloadBytes} expected {payload}");
            if (budget is not null)
            {
                NativeMemoryBudgetStatistics bs = budget.CaptureStatistics();
                if (bs.CommittedBytes != st.RetainedBytes || bs.ReservedBytes != 0)
                    Assert.Fail($"{where}: budget committed {bs.CommittedBytes} reserved {bs.ReservedBytes} retained {st.RetainedBytes}");
            }
        }

        arena.Dispose();
        if (budget is not null && policy == NativeMemoryReturn.Free)
        {
            NativeMemoryBudgetStatistics bs = budget.CaptureStatistics();
            Assert.Equal(0, bs.CommittedBytes);
            Assert.Equal(0, bs.ReservedBytes);
        }
    }

    [Theory]
    [InlineData(1, false, NativeMemoryReturn.Reuse)]
    [InlineData(2, true, NativeMemoryReturn.Reuse)]
    [InlineData(3, false, NativeMemoryReturn.Free)]
    [InlineData(4, true, NativeMemoryReturn.Free)]
    public void RegionModelFuzz(int seedBase, bool budgeted, NativeMemoryReturn policy)
    {
        TestThread.Run(() =>
        {
            for (int seed = seedBase * 1000; seed < seedBase * 1000 + 150; seed++)
            {
                RunRegion(seed, budgeted, policy);
            }
        });
    }

    private static unsafe IntPtr MakeLocal(ref NativeRegion region, int op, int n, int b)
    {
        Local<int> lease;
        if (op == 0)
        {
            lease = region.Lease<int>(n, w => { for (int i = 0; i < n; i++) w.Write(b + i); });
        }
        else if (op == 1)
        {
            lease = region.Lease(n, -b - 1);
        }
        else
        {
            lease = region.LeaseUninitialized<int>(n);
            Span<int> s = lease.AsSpan();
            for (int i = 0; i < s.Length; i++) s[i] = b + i;
        }

        return (IntPtr)System.Runtime.CompilerServices.Unsafe.AsPointer(ref System.Runtime.InteropServices.MemoryMarshal.GetReference(lease.AsSpan()));
    }

    private static void RunRegion(int seed, bool budgeted, NativeMemoryReturn policy)
    {
        Rng rnd = new(seed);
        NativeMemoryBudget? budget = budgeted ? new NativeMemoryBudget(512L << 20) : null;
        nuint pre = rnd.Next(3) == 0 ? (nuint)Lengths[rnd.Next(Lengths.Length)] * 4 : 0;
        NativeRegion region = budget is null ? new NativeRegion(pre, policy) : new NativeRegion(budget, pre, policy);
        IntPtr[] ptr = new IntPtr[LocalSlots.Count];
        int[] len = new int[LocalSlots.Count];
        int[] baseValue = new int[LocalSlots.Count];
        bool[] live = new bool[LocalSlots.Count];
        bool[] constant = new bool[LocalSlots.Count];
        long payload = 0;
        for (int step = 0; step < 120; step++)
        {
            int op = rnd.Next(6);
            int slot = rnd.Next(LocalSlots.Count);
            string where = $"seed {seed} step {step} op {op}";
            switch (op)
            {
                case 0:
                case 1:
                case 2:
                {
                    int n = Lengths[rnd.Next(Lengths.Length)];
                    int b = rnd.Next(1000) * 1000;
                    bool inject = rnd.Next(6) == 0;
                    if (inject) NativeMemoryTestHooks.FailNextAllocation();
                    IntPtr made;
                    try
                    {
                        made = MakeLocal(ref region, op, n, b);
                    }
                    catch (NativeAllocationFailedException) when (inject)
                    {
                        BugHuntFuzzTests.Drain();
                        break;
                    }
                    ptr[slot] = made;
                    baseValue[slot] = b;
                    constant[slot] = op == 1;
                    len[slot] = n; live[slot] = true;
                    payload += (long)n * 4;
                    break;
                }
                case 3:
                {
                    int n = Lengths[rnd.Next(1, Lengths.Length)];
                    bool threw = false;
                    try { region.Lease<int>(n, w => { w.Write(1); throw new InvalidOperationException("x"); }); }
                    catch (InvalidOperationException) { threw = true; }
                    Assert.True(threw);
                    break;
                }
                case 4:
                    break;
                default:
                {
                    int n = Lengths[rnd.Next(Lengths.Length)];
                    Local<int> t = region.Lease(n, 5);
                    payload += (long)n * 4;
                    _ = t;
                    break;
                }
            }

            for (int i = 0; i < LocalSlots.Count; i++)
            {
                if (!live[i]) continue;
                Span<int> s;
                unsafe { s = new Span<int>((void*)ptr[i], len[i]); }
                Assert.Equal(len[i], s.Length);
                for (int k = 0; k < s.Length; k++)
                {
                    int want = constant[i] ? -baseValue[i] - 1 : baseValue[i] + k;
                    if (s[k] != want) Assert.Fail($"{where}: slot {i} idx {k} got {s[k]} want {want}");
                }
            }

            BugHuntFuzzTests.Drain();
            NativeOwnerStatistics st = region.GetStatistics();
            if (st.InitializedPayloadBytes != payload)
                Assert.Fail($"{where}: payload {st.InitializedPayloadBytes} expected {payload}");
            if (budget is not null)
            {
                NativeMemoryBudgetStatistics bs = budget.CaptureStatistics();
                if (bs.CommittedBytes != st.RetainedBytes || bs.ReservedBytes != 0)
                    Assert.Fail($"{where}: budget committed {bs.CommittedBytes} reserved {bs.ReservedBytes} retained {st.RetainedBytes}");
            }
        }

        region.Dispose();
        if (budget is not null && policy == NativeMemoryReturn.Free)
        {
            NativeMemoryBudgetStatistics bs = budget.CaptureStatistics();
            Assert.Equal(0, bs.CommittedBytes);
            Assert.Equal(0, bs.ReservedBytes);
        }
    }
}
