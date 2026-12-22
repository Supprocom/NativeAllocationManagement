#pragma warning disable CA1051, CA5394, HLQ005, HLQ012, HLQ013
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Supprocom.NativeAllocationManagement.Analyzers;
using Supprocom.NativeAllocationManagement.Generators;

namespace Supprocom.NativeAllocationManagement.Tests;

[NativeObject]
internal sealed partial class StressCustomer
{
    public long Id;

    [NativeText(16)]
    public string Code = string.Empty;

    public string Name = string.Empty;
}

[NativeObject]
internal sealed partial class StressFill
{
    public long FillId;
    public int Quantity;
    public double Price;
}

[NativeObject]
internal sealed partial class StressOrder
{
    public long OrderId;
    public decimal LimitPrice;

    [NativeText(12)]
    public string Symbol = string.Empty;

    public string Memo = string.Empty;
    public StressCustomer? Customer;
    public List<int> LotSizes = [];
    public List<StressFill> Fills = [];
}

[NativeObject]
internal sealed partial class StressNode
{
    public int Value;
    public long Stamp;

    [NativeText(16)]
    public string Tag = string.Empty;

    public StressNode? Next;
    public StressNode? Prev;
}

[Collection(EndedThreadGroup.Name)]
public sealed class NativeObjectStressTests
{
    private static readonly int Scale =
        int.TryParse(Environment.GetEnvironmentVariable("NAM_OBJECT_STRESS"), System.Globalization.CultureInfo.InvariantCulture, out int v) && v > 0
            ? v
            : 1;

    [Fact]
    public void HandleSizesAreCompactAndUnmanaged()
    {
        Assert.Equal(16, Unsafe.SizeOf<NativeRef<StressNode>>());
        Assert.Equal(16, Unsafe.SizeOf<NativeList<int>>());
        Assert.Equal(16, Unsafe.SizeOf<NativeList<NativeRef<StressFill>>>());
        Assert.Equal(24, Unsafe.SizeOf<NativeText>());
        Assert.True(NativeRef<StressNode>.Null.IsNull);
        Assert.True(NativeList<int>.Null.IsNull);
        Assert.True(NativeText.Empty.IsEmpty);
    }

    [Fact]
    public void PoolArenaAndRegionSupportCyclicGraphsInlineAndVariableTextListsAndConversions()
    {
        // 1. Pool-backed graph with cycles, [NativeText(n)], variable string, List<int>, List<StressFill>, From & ToObject.
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        long baseline = NativeMemoryDiagnostics.Snapshot().OutstandingNativeBytes;

        using (NativePool<StressCustomerData> customers = new(returnMemoryOnDispose: NativeMemoryReturn.Free))
        using (NativePool<StressOrderData> orders = new(returnMemoryOnDispose: NativeMemoryReturn.Free))
        using (NativePool<StressFillData> fills = new(returnMemoryOnDispose: NativeMemoryReturn.Free))
        using (NativePool<StressNodeData> nodes = new(returnMemoryOnDispose: NativeMemoryReturn.Free))
        using (NativePool<byte> bytes = new(returnMemoryOnDispose: NativeMemoryReturn.Free))
        {
            // Cyclic doubly-linked ring of 3 nodes.
            NativeRef<StressNode> n0 = nodes.New();
            NativeRef<StressNode> n1 = nodes.New();
            NativeRef<StressNode> n2 = nodes.New();

            nodes.Get(n0).Value = 10;
            nodes.Get(n0).SetTag("alpha");
            nodes.Get(n0).Next = n1;
            nodes.Get(n0).Prev = n2;

            nodes.Get(n1).Value = 20;
            nodes.Get(n1).Tag = "beta"u8;
            nodes.Get(n1).Next = n2;
            nodes.Get(n1).Prev = n0;

            nodes.Get(n2).Value = 30;
            nodes.Get(n2).SetTag("gamma-🚀");
            nodes.Get(n2).Next = n0;
            nodes.Get(n2).Prev = n1;

            // Walk cycle 2 full turns.
            NativeRef<StressNode> cur = n0;
            int sum = 0;
            for (int step = 0; step < 6; step++)
            {
                StressNodeView v = nodes.Get(cur);
                sum += v.Value;
                cur = v.Next;
            }

            Assert.Equal(120, sum);
            Assert.Equal(n0, cur);
            Assert.Equal("gamma-🚀", nodes.Get(n2).GetTagString());

            // Inline text bounds checks (RED without check, GREEN with check).
            Assert.Throws<ArgumentOutOfRangeException>(() => nodes.Get(n0).Tag = "0123456789abcdefX"u8);
            Assert.Throws<ArgumentOutOfRangeException>(() => nodes.Get(n0).SetTag("🚀⚡🔥💥🌟")); // 20 UTF-8 bytes > 16

            // Customer + Order + Fill graph with From and ToObject.
            StressCustomer managedCustomer = new() { Id = 501, Code = "CUST-501", Name = "Ada Lovelace" };
            NativeRef<StressCustomer> custRef = customers.From(managedCustomer, bytes);
            StressCustomerView custView = customers.Get(custRef);
            Assert.Equal(501, custView.Id);
            Assert.Equal("CUST-501", custView.GetCodeString());
            Assert.Equal("Ada Lovelace", System.Text.Encoding.UTF8.GetString(custView.GetName(bytes)));

            // Overwriting variable text frees the previous block cleanly.
            custView.SetName(bytes, "Augusta Ada King"u8);
            Assert.Equal("Augusta Ada King", custView.ToObject(bytes).Name);

            StressOrder managedOrder = new()
            {
                OrderId = 9001,
                LimitPrice = 142.75m,
                Symbol = "NVDA",
                Memo = "initial-memo",
                LotSizes = [10, 20, 30, 40, 50],
            };
            NativeRef<StressOrder> orderRef = orders.From(managedOrder, bytes);
            StressOrderView orderView = orders.Get(orderRef);
            orderView.Customer = custRef;

            NativeList<int> lots = orderView.LotSizes;
            Assert.Equal(5, lots.GetCount(bytes));
            lots.RemoveAt(bytes, 1); // removes 20 -> [10, 30, 40, 50]
            lots.Set(bytes, 2, 45);  // -> [10, 30, 45, 50]
            lots.Add(bytes, 60);     // -> [10, 30, 45, 50, 60]
            Assert.Throws<ArgumentOutOfRangeException>(() => NativeList<int>.Create(bytes, -1));
            Assert.Throws<ArgumentOutOfRangeException>(() => lots.Get(bytes, -1));
            Assert.Throws<ArgumentOutOfRangeException>(() => lots.Get(bytes, 5));
            Assert.Throws<ArgumentOutOfRangeException>(() => lots.RemoveAt(bytes, 5));

            NativeList<NativeRef<StressFill>> fillRefs = NativeList<NativeRef<StressFill>>.Create(bytes);
            for (int i = 0; i < 12; i++)
            {
                NativeRef<StressFill> f = fills.New();
                StressFillView fv = fills.Get(f);
                fv.FillId = 100 + i;
                fv.Quantity = (i + 1) * 5;
                fv.Price = 142.5 + i * 0.25;
                fillRefs.Add(bytes, f);
            }

            orderView.Fills = fillRefs;
            Assert.Equal(12, orderView.Fills.GetCount(bytes));
            Assert.Equal(105, fills.Get(orderView.Fills.Get(bytes, 5)).FillId);

            StressOrder roundTrip = orderView.ToObject(bytes);
            Assert.Equal(9001, roundTrip.OrderId);
            Assert.Equal(142.75m, roundTrip.LimitPrice);
            Assert.Equal("NVDA", roundTrip.Symbol);
            Assert.Equal("initial-memo", roundTrip.Memo);
            Assert.Equal([10, 30, 45, 50, 60], roundTrip.LotSizes);

            // Free fills, order, customer, and nodes; verify companion byte pool has 0 live allocations left!
            ReadOnlySpan<NativeRef<StressFill>> fillSpan = orderView.Fills.AsSpan(bytes);
            NativeRef<StressFill>[] toFree = fillSpan.ToArray();
            for (int i = 0; i < toFree.Length; i++)
            {
                fills.Free(toFree[i]);
            }

            orders.Free(orderRef, bytes);
            customers.Free(custRef, bytes);
            nodes.Free(n0);
            nodes.Free(n1);
            nodes.Free(n2);

            Assert.Equal(0, bytes.CurrentAllocationRecordCountForTest);
            Assert.Equal(0, orders.CurrentAllocationRecordCountForTest);
            Assert.Equal(0, customers.CurrentAllocationRecordCountForTest);
            Assert.Equal(0, fills.CurrentAllocationRecordCountForTest);
            Assert.Equal(0, nodes.CurrentAllocationRecordCountForTest);
        }

        Assert.Equal(baseline, NativeMemoryDiagnostics.Snapshot().OutstandingNativeBytes);

        // 2. Multi-segment Arena growth + Reset invalidation.
        using (NativeArena arena = new(256, NativeMemoryReturn.Free))
        {
            NativeRef<StressOrder>[] arenaOrders = new NativeRef<StressOrder>[64];
            for (int i = 0; i < arenaOrders.Length; i++)
            {
                NativeRef<StressOrder> r = arena.New<StressOrder>();
                StressOrderView v = arena.Get(r);
                v.OrderId = 1000 + i;
                v.SetSymbol("SYM" + i.ToString(System.Globalization.CultureInfo.InvariantCulture));
                v.SetMemo(arena, "Arena memo #" + i.ToString(System.Globalization.CultureInfo.InvariantCulture));
                NativeList<int> list = NativeList<int>.Create(arena);
                for (int j = 0; j < 10; j++)
                {
                    list.Add(arena, i * 100 + j);
                }

                v.LotSizes = list;
                arenaOrders[i] = r;
            }

            Assert.True(arena.GetStatistics().SegmentCount > 1);
            for (int i = 0; i < arenaOrders.Length; i++)
            {
                StressOrder copy = arena.Get(arenaOrders[i]).ToObject(arena);
                Assert.Equal(1000 + i, copy.OrderId);
                Assert.Equal(10, copy.LotSizes.Count);
                Assert.Equal(i * 100 + 9, copy.LotSizes[9]);
            }

            StressOrderView staleArenaView = arena.Get(arenaOrders[0]);
            arena.Reset();
            Assert.Throws<NativeAllocationReturnedException>(() => _ = arena.Get(arenaOrders[0]));
            AssertThrowsReturnedOrderRead(staleArenaView);
        }

        // 3. Multi-segment Region growth + lexical Dispose invalidation.
        NativeRef<StressNode> escapedRegionRef;
        using (NativeRegion region = new(128, NativeMemoryReturn.Free))
        {
            NativeRef<StressNode> head = region.New<StressNode>();
            escapedRegionRef = head;
            NativeRef<StressNode> prev = head;
            region.Get(head).Value = 1;
            for (int i = 2; i <= 40; i++)
            {
                NativeRef<StressNode> next = region.New<StressNode>();
                region.Get(next).Value = i;
                region.Get(prev).Next = next;
                prev = next;
            }

            int total = 0;
            NativeRef<StressNode> walk = head;
            while (!walk.IsNull)
            {
                StressNodeView nv = region.Get(walk);
                total += nv.Value;
                walk = nv.Next;
            }

            Assert.Equal(40 * 41 / 2, total);
        }

        using (NativeRegion secondRegion = new(128, NativeMemoryReturn.Free))
        {
            bool threwCrossRegion = false;
            try
            {
                _ = secondRegion.Get(escapedRegionRef);
            }
            catch (NativeAllocationStateException)
            {
                threwCrossRegion = true;
            }

            Assert.True(threwCrossRegion);
        }
    }

    [Fact]
    public void BorrowBlocksFreeResetAndDisposeAndCrossAllocatorAndNullHandlesFailClosed()
    {
        using NativePool<StressNodeData> poolA = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
        using NativePool<StressNodeData> poolB = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
        using NativeArena arenaA = new(1024, NativeMemoryReturn.Free);
        using NativeArena arenaB = new(1024, NativeMemoryReturn.Free);

        // Null handle checks.
        Assert.Throws<NativeAllocationUninitializedException>(() => _ = poolA.Get(NativeRef<StressNode>.Null));
        Assert.Throws<NativeAllocationUninitializedException>(() => poolA.Free(NativeRef<StressNode>.Null));
        Assert.Throws<NativeAllocationUninitializedException>(() => _ = arenaA.Get(NativeRef<StressNode>.Null));
        Assert.Throws<NativeAllocationUninitializedException>(() => { StressNodeView d = default; _ = d.Value; });
        Assert.Throws<ArgumentNullException>(() => _ = poolA.From(null!));
        Assert.Throws<ArgumentNullException>(() => _ = arenaA.From((StressNode)null!));

        NativeRef<StressNode> rPool = poolA.New();
        NativeRef<StressNode> rArena = arenaA.New<StressNode>();

        // Cross-allocator runtime rejection.
        Assert.Throws<NativeAllocationStateException>(() => _ = poolB.Get(rPool));
        Assert.Throws<NativeAllocationStateException>(() => poolB.Free(rPool));
        Assert.Throws<NativeAllocationStateException>(() => _ = arenaA.Get(rPool));
        Assert.Throws<NativeAllocationStateException>(() => _ = poolA.Get(rArena));
        Assert.Throws<NativeAllocationStateException>(() => _ = arenaB.Get(rArena));

        // Cold-path wrong-thread rejection (hot-path confinement is analyzer-enforced).
        _ = TestThread.Run(() =>
        {
            Assert.Throws<NativeAllocationStateException>(poolA.Dispose);
            Assert.Throws<NativeAllocationStateException>(arenaA.Dispose);
        });
        NativeEndedThreads.ReleaseEndedForTest();

        // Active borrow blocks Free & Dispose on pool (including nested borrow!).
        StressNodeView poolView = poolA.Get(rPool);
        poolView.Access((poolA, rPool), static (ref StressNodeData data, (NativePool<StressNodeData> Pool, NativeRef<StressNode> Handle) state) =>
        {
            data.Value = 42;
            Assert.Throws<InvalidOperationException>(() => state.Pool.Free(state.Handle));
            Assert.Throws<InvalidOperationException>(() => state.Pool.Dispose());

            // Nested borrow on same object: inner exit must leave outer borrow active!
            StressNodeView nested = state.Pool.Get(state.Handle);
            nested.Access(10, static (ref StressNodeData innerData, int add) => innerData.Value += add);
            Assert.Throws<InvalidOperationException>(() => state.Pool.Free(state.Handle));
        });
        Assert.Equal(52, poolView.Value);

        // Active borrow blocks Reset & Dispose on arena.
        StressNodeView arenaView = arenaA.Get(rArena);
        arenaView.Access(arenaA, static (ref StressNodeData data, NativeArena arena) =>
        {
            data.Value = 99;
            Assert.Throws<NativeAllocationInUseException>(() => arena.Reset());
            Assert.Throws<NativeAllocationInUseException>(() => arena.Dispose());
        });
        Assert.Equal(99, arenaView.Value);

        // Callee Free invalidates caller's live view and subsequent double-Free, even after chunk Trim!
        poolA.Free(rPool);
        AssertThrowsReturnedNodeReadAndWrite(poolView);
        Assert.Throws<NativeAllocationReturnedException>(() => poolA.Free(rPool));
        _ = poolA.TrimRetainedMemory();
        Assert.Throws<NativeAllocationReturnedException>(() => _ = poolA.Get(rPool));
        Assert.Throws<NativeAllocationReturnedException>(() => poolA.Free(rPool));
        AssertThrowsReturnedNodeReadAndWrite(poolView);
    }

    [Theory]
    [InlineData(101)]
    [InlineData(202)]
    [InlineData(303)]
    public void ModelBasedRandomGraphStressWithPoisonedFreedMemoryMatchesOracle(int seed)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        long baseline = NativeMemoryDiagnostics.Snapshot().OutstandingNativeBytes;

        using (NativePool<StressNodeData> pool = new(returnMemoryOnDispose: NativeMemoryReturn.Free))
        {
            const int Capacity = 64;
            NativeRef<StressNode>[] slots = new NativeRef<StressNode>[Capacity];
            int[] expectedValue = new int[Capacity];
            long[] expectedStamp = new long[Capacity];
            int[] expectedNextSlot = new int[Capacity];
            bool[] live = new bool[Capacity];
            List<NativeRef<StressNode>> graveyard = new(256);
            HashSet<nint> livePointers = [];
            Random rng = new(seed * 9973);
            int liveCount = 0;

            int steps = 12_000 * Scale;
            for (int step = 0; step < steps; step++)
            {
                int idx = rng.Next(Capacity);
                int action = rng.Next(100);

                if (!live[idx])
                {
                    NativeRef<StressNode> r = pool.New();
                    StressNodeView v = pool.Get(r);
                    // Fresh object must always start zeroed even after poisoned slots are reused.
                    Assert.Equal(0, v.Value);
                    Assert.Equal(0L, v.Stamp);
                    Assert.True(v.Next.IsNull);
                    Assert.Equal(0, v.Tag.Length);

                    nint ptr = 0;
                    v.Access(0, (ref StressNodeData d, int _) =>
                    {
                        unsafe
                        {
                            ptr = (nint)Unsafe.AsPointer(ref d);
                        }
                    });
                    Assert.True(livePointers.Add(ptr), "Two live native objects aliased the same address.");

                    int val = rng.Next(1, 1_000_000);
                    long stamp = ((long)step << 16) ^ val;
                    int nextIdx = rng.Next(Capacity);
                    v.Value = val;
                    v.Stamp = stamp;
                    v.SetTag("N" + val.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    if (live[nextIdx])
                    {
                        v.Next = slots[nextIdx];
                        expectedNextSlot[idx] = nextIdx;
                    }
                    else
                    {
                        v.Next = idx == nextIdx ? r : NativeRef<StressNode>.Null;
                        expectedNextSlot[idx] = idx == nextIdx ? idx : -1;
                    }

                    slots[idx] = r;
                    expectedValue[idx] = val;
                    expectedStamp[idx] = stamp;
                    live[idx] = true;
                    liveCount++;
                }
                else if (action < 40)
                {
                    // Verify, poison every byte of StressNodeData with 0xDD right before freeing, and free!
                    NativeRef<StressNode> r = slots[idx];
                    StressNodeView v = pool.Get(r);
                    Assert.Equal(expectedValue[idx], v.Value);
                    Assert.Equal(expectedStamp[idx], v.Stamp);

                    nint freedPtr = 0;
                    v.Access(0, (ref StressNodeData d, int _) =>
                    {
                        unsafe
                        {
                            void* p = Unsafe.AsPointer(ref d);
                            freedPtr = (nint)p;
                            NativeMemory.Fill(p, (nuint)sizeof(StressNodeData), 0xDD);
                        }
                    });
                    Assert.True(livePointers.Remove(freedPtr));
                    pool.Free(r);
                    AssertThrowsReturnedNodeReadAndWrite(v);
                    Assert.Throws<NativeAllocationReturnedException>(() => _ = pool.Get(r));

                    if (graveyard.Count < 256)
                    {
                        graveyard.Add(r);
                    }
                    else
                    {
                        graveyard[rng.Next(graveyard.Count)] = r;
                    }

                    live[idx] = false;
                    slots[idx] = default;
                    liveCount--;
                }
                else if (action < 75)
                {
                    // Mutate via view & traverse 1 hop (handling freed target gracefully!).
                    StressNodeView v = pool.Get(slots[idx]);
                    Assert.Equal(expectedValue[idx], v.Value);
                    Assert.Equal(expectedStamp[idx], v.Stamp);

                    NativeRef<StressNode> nextRef = v.Next;
                    int nextSlot = expectedNextSlot[idx];
                    if (nextSlot >= 0 && live[nextSlot] && slots[nextSlot] == nextRef)
                    {
                        Assert.Equal(expectedValue[nextSlot], pool.Get(nextRef).Value);
                    }
                    else if (!nextRef.IsNull)
                    {
                        // Target was freed since the link was written (and possibly reused with a newer gen!).
                        Assert.Throws<NativeAllocationReturnedException>(() => _ = pool.Get(nextRef));
                    }

                    int newVal = expectedValue[idx] + 1;
                    v.Access(newVal, static (ref StressNodeData d, int nv) => d.Value = nv);
                    expectedValue[idx] = newVal;
                }
                else if (action < 90)
                {
                    // Check a random graveyard handle.
                    if (graveyard.Count > 0)
                    {
                        NativeRef<StressNode> dead = graveyard[rng.Next(graveyard.Count)];
                        Assert.Throws<NativeAllocationReturnedException>(() => _ = pool.Get(dead));
                    }
                }
                else
                {
                    _ = pool.TrimRetainedMemory();
                    if (graveyard.Count > 0)
                    {
                        NativeRef<StressNode> dead = graveyard[rng.Next(graveyard.Count)];
                        Assert.Throws<NativeAllocationReturnedException>(() => _ = pool.Get(dead));
                    }
                }

                if ((step & 1023) == 0)
                {
                    Assert.Equal(liveCount, pool.CurrentAllocationRecordCountForTest);
                }
            }

            for (int i = 0; i < Capacity; i++)
            {
                if (live[i])
                {
                    pool.Free(slots[i]);
                }
            }

            Assert.Equal(0, pool.CurrentAllocationRecordCountForTest);
        }

        Assert.Equal(baseline, NativeMemoryDiagnostics.Snapshot().OutstandingNativeBytes);
    }

    [Theory]
    [InlineData("using NativePool<OrderData> p = new(); NativeRef<Order> r = p.New(); object boxed = r; p.Free(r);", "NAM1056")]
    [InlineData("using NativePool<OrderData> p = new(); NativeRef<Order> r = p.New(); System.ValueType vt = r; p.Free(r);", "NAM1056")]
    [InlineData("using NativePool<OrderData> p = new(); NativeRef<Order> r = p.New(); lock ((object)r) { } p.Free(r);", "NAM1056")]
    [InlineData("using NativePool<byte> p = new(); NativeText t = NativeText.Create(p, \"hi\"); object boxed = t; t.Free(p);", "NAM1056")]
    [InlineData("using NativePool<byte> p = new(); NativeList<int> l = NativeList<int>.Create(p); object boxed = l; l.Free(p);", "NAM1056")]
    [InlineData("using NativePool<OrderData> a = new(); using NativePool<OrderData> b = new(); NativeRef<Order> r = a.New(); _ = b.Get(r); a.Free(r);", "NAM1057")]
    [InlineData("using NativePool<OrderData> a = new(); using NativePool<OrderData> b = new(); NativeRef<Order> r = a.New(); b.Free(r);", "NAM1057")]
    [InlineData("using NativePool<OrderData> a = new(); using NativeArena b = new(); NativeRef<Order> r = a.New(); _ = b.Get(r); a.Free(r);", "NAM1057")]
    [InlineData("using NativeArena a = new(); using NativeArena b = new(); NativeRef<Order> r = a.New<Order>(); _ = b.Get(r);", "NAM1057")]
    [InlineData("using NativePool<byte> a = new(); using NativePool<byte> b = new(); NativeText t = NativeText.Create(a, \"x\"); _ = t.AsSpan(b); t.Free(a);", "NAM1057")]
    [InlineData("using NativePool<byte> a = new(); using NativePool<byte> b = new(); NativeList<int> l = NativeList<int>.Create(a); l.Add(b, 1); l.Free(a);", "NAM1057")]
    [InlineData("using NativePool<byte> a = new(); using NativePool<byte> b = new(); NativeList<int> l = NativeList<int>.Create(a); l.Add(item: 1, pool: b); l.Free(a);", "NAM1057")]
    [InlineData("using NativePool<byte> a = new(); using NativePool<byte> b = new(); NativeList<int> l = NativeList<int>.Create(initialCapacity: 4, pool: a); l.Add(b, 1); l.Free(a);", "NAM1057")]
    [InlineData("using NativePool<OrderData> p = new(); NativeRef<Order> r = p.New(); OrderView v = p.Get(r); p.Free(r); _ = v.Id;", "NAM1051")]
    [InlineData("NativePool<OrderData> p = new(); NativeRef<Order> r = p.New(); OrderView v = p.Get(r); p.Free(r); p.Dispose(); _ = v.Id;", "NAM1051")]
    [InlineData("using NativeArena a = new(); NativeRef<Order> r = a.New<Order>(); OrderView v = a.Get(r); a.Reset(); _ = v.Id;", "NAM1051")]
    [InlineData("NativeArena a = new(); NativeRef<Order> r = a.New<Order>(); OrderView v = a.Get(r); a.Dispose(); _ = v.Id;", "NAM1051")]
    [InlineData("using NativePool<OrderData> p = new(); NativeRef<Order> r = p.New(); OrderView v = p.Get(r); System.ReadOnlySpan<byte> s = v.Symbol; p.Free(r); _ = s.Length;", "NAM1051")]
    [InlineData("using NativePool<byte> p = new(); NativeText t = NativeText.Create(p, \"hi\"); System.ReadOnlySpan<byte> s = t.AsSpan(p); t.Free(p); _ = s.Length;", "NAM1051")]
    [InlineData("using NativePool<byte> p = new(); NativeList<int> l = NativeList<int>.Create(p); l.Add(p, 7); ref int item = ref l.AsSpan(p)[0]; l.Free(p); _ = item;", "NAM1051")]
    [InlineData("using NativePool<byte> p = new(); NativeList<int> l = NativeList<int>.Create(p); l.Add(p, 7); Span<int> s = l.AsSpan(p); l.Add(p, 8); _ = s[0]; l.Free(p);", "NAM1051")]
    public async Task AnalyzerRejectsBoxingCrossAllocatorAndUseAfterEnd(string body, string expectedId)
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeGeneratedAsync(body);
        Assert.Contains(expectedId, diagnostics.Select(static d => d.Id), StringComparer.Ordinal);
    }

    [Fact]
    public async Task AnalyzerAcceptsCleanPoolArenaRegionAndHelperUsage()
    {
        const string Body = """
            using NativePool<OrderData> orders = new();
            using NativePool<byte> bytes = new();
            NativeRef<Order> r = orders.New();
            FillOrder(orders, bytes, r);
            OrderView v = orders.Get(r);
            bool same = r == r && r.Equals(r) && !r.IsNull;
            _ = same;
            orders.Free(r, bytes);

            using NativeArena arena = new();
            NativeRef<Order> ar = arena.New<Order>();
            arena.Get(ar).Id = 5;
            arena.Reset();

            using (NativeRegion region = new(256, NativeMemoryReturn.Free))
            {
                NativeRef<Order> rr = region.New<Order>();
                region.Get(rr).Id = 9;
            }
            """;
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeGeneratedAsync(Body, includeHelper: true);
        Assert.Empty(diagnostics.Where(static d => d.Id.StartsWith("NAM", StringComparison.Ordinal) || d.Severity == DiagnosticSeverity.Error));
    }

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeGeneratedAsync(string body, bool includeHelper = false)
    {
        string notesField = includeHelper ? "public string Notes = \"\";" : string.Empty;
        string helper = includeHelper
            ? "private static void FillOrder(NativePool<OrderData> pool, NativePool<byte> bytes, NativeRef<Order> r) { OrderView v = pool.Get(r); v.Id = 42; v.SetSymbol(\"AAPL\"); v.SetNotes(bytes, \"note\"); }"
            : string.Empty;
        string source = $$"""
            using System;
            using System.Collections.Generic;
            using Supprocom.NativeAllocationManagement;

            [NativeObject]
            public partial class Order
            {
                public int Id;
                [NativeText(12)]
                public string Symbol = "";
                {{notesField}}
            }

            public static class Host
            {
                public static void Run()
                {
                    {{body}}
                }
                {{helper}}
            }
            """;

        CSharpParseOptions parseOptions = new(LanguageVersion.CSharp13);
        CSharpCompilation initial = CSharpCompilation.Create(
            "NativeObjectAnalyzerTest",
            [CSharpSyntaxTree.ParseText(source, parseOptions)],
            [.. AnalyzerContractTests.GetTrustedPlatformReferences(), MetadataReference.CreateFromFile(typeof(NativeObjectAttribute).Assembly.Location)],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: false, nullableContextOptions: NullableContextOptions.Enable));

        _ = CSharpGeneratorDriver
            .Create([new NativeObjectGenerator().AsSourceGenerator()], parseOptions: parseOptions)
            .RunGeneratorsAndUpdateCompilation(initial, out Compilation updated, out ImmutableArray<Diagnostic> genDiags);
        Assert.Empty(genDiags);

        CompilationWithAnalyzers analyzed = updated.WithAnalyzers(
            ImmutableArray.Create<DiagnosticAnalyzer>(
                new NativeAllocationAnalyzer(),
                new NativeSpanLifetimeAnalyzer(),
                new NativeObjectUsageAnalyzer()));
        return await analyzed.GetAllDiagnosticsAsync().ConfigureAwait(false);
    }

    private static void AssertThrowsReturnedOrderRead(StressOrderView stale)
    {
        bool threw = false;
        try
        {
            _ = stale.OrderId;
        }
        catch (NativeAllocationReturnedException)
        {
            threw = true;
        }

        Assert.True(threw);
    }

    private static void AssertThrowsReturnedNodeReadAndWrite(StressNodeView stale)
    {
        bool threwRead = false;
        try
        {
            _ = stale.Value;
        }
        catch (NativeAllocationReturnedException)
        {
            threwRead = true;
        }

        Assert.True(threwRead);

        bool threwWrite = false;
        try
        {
            stale.Value = 1;
        }
        catch (NativeAllocationReturnedException)
        {
            threwWrite = true;
        }

        Assert.True(threwWrite);
    }
}
