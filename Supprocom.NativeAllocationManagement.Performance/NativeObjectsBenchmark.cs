#pragma warning disable CA1051, CA1303, CA1812, HLQ005, HLQ012, HLQ013
using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Supprocom.NativeAllocationManagement.Performance;

[NativeObject]
internal sealed partial class BenchCustomer
{
    public long Id;
    public int Tier;
    public int RegionCode;

    [NativeText(8)]
    public string Code = string.Empty;
}

[NativeObject]
internal sealed partial class BenchOrder
{
    public long Id;
    public double Price;
    public BenchCustomer? Owner;

    [NativeText(8)]
    public string Symbol = string.Empty;
}

[NativeObject]
internal sealed partial class BenchFill
{
    public long Id;
    public int Quantity;
    public int Flags;
    public double Price;
    public BenchOrder? Order;
}

internal static class NativeObjectsBenchmark
{
    private static readonly string[] Symbols = ["AAPL", "MSFT", "NVDA", "GOOG", "AMZN", "META", "TSLA", "AVGO"];
    private static readonly byte[][] SymbolUtf8 = Symbols.Select(static s => Encoding.UTF8.GetBytes(s)).ToArray();

    internal sealed record WorkerReport(
        string Mode,
        bool ServerGc,
        int TotalObjects,
        int Customers,
        int Orders,
        int Fills,
        double BuildWallMs,
        double BuildCpuMs,
        double TraverseWallMs,
        double TraverseCpuMs,
        long Checksum,
        long GcHeapBytes,
        long NativeOutstandingBytes,
        long WorkingSetBytes,
        int Gen0,
        int Gen1,
        int Gen2,
        double GcPauseMs,
        string LoadBefore,
        string LoadAfter);

    private sealed class ManagedCustomer
    {
        public long Id;
        public int Tier;
        public int RegionCode;
        public string Code = string.Empty;
    }

    private sealed class ManagedOrder
    {
        public long Id;
        public double Price;
        public required ManagedCustomer Owner;
        public string Symbol = string.Empty;
    }

    private sealed class ManagedFill
    {
        public long Id;
        public int Quantity;
        public int Flags;
        public double Price;
        public required ManagedOrder Order;
    }

    [InlineArray(8)]
    private struct InlineCode8
    {
        private byte _b0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CustomerRow
    {
        public long Id;
        public int Tier;
        public int RegionCode;
        public byte CodeLength;
        public InlineCode8 Code;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct OrderRow
    {
        public long Id;
        public double Price;
        public int OwnerIndex;
        public byte SymbolLength;
        public InlineCode8 Symbol;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FillRow
    {
        public long Id;
        public int Quantity;
        public int Flags;
        public double Price;
        public int OrderIndex;
    }

    internal static int RunWorker(string[] args)
    {
        string mode = "NativeObjectsArena";
        int totalObjects = 20_000_000;
        for (int i = 1; i + 1 < args.Length; i += 2)
        {
            if (string.Equals(args[i], "--mode", StringComparison.Ordinal))
            {
                mode = args[i + 1];
            }
            else if (string.Equals(args[i], "--total-objects", StringComparison.Ordinal))
            {
                totalObjects = int.Parse(args[i + 1], CultureInfo.InvariantCulture);
            }
        }

        int customers = Math.Max(1, totalObjects / 20);
        int orders = Math.Max(1, totalObjects / 4);
        int fills = totalObjects - customers - orders;

        for (int w = 0; w < 4; w++)
        {
            _ = ExecuteMode(mode, 250, 1_250, 3_500, warmupOnly: true);
        }

        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);

        WorkerReport report = ExecuteMode(mode, customers, orders, fills, warmupOnly: false);
        Console.WriteLine(JsonSerializer.Serialize(report));
        return 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static (ManagedCustomer[] Customers, ManagedOrder[] Orders, ManagedFill[] Fills) BuildManaged(int customers, int orders, int fills)
    {
        ManagedCustomer[] custArr = new ManagedCustomer[customers];
        for (int i = 0; i < customers; i++)
        {
            custArr[i] = new ManagedCustomer
            {
                Id = i + 1,
                Tier = (i & 3) + 1,
                RegionCode = i % 7,
                Code = Symbols[i & 7],
            };
        }

        ManagedOrder[] ordArr = new ManagedOrder[orders];
        for (int i = 0; i < orders; i++)
        {
            ordArr[i] = new ManagedOrder
            {
                Id = 10_000_000L + i,
                Price = 100.0 + (i & 255) * 0.25,
                Owner = custArr[(int)((uint)(i * 2654435761u) % (uint)customers)],
                Symbol = Symbols[i & 7],
            };
        }

        ManagedFill[] fillArr = new ManagedFill[fills];
        for (int i = 0; i < fills; i++)
        {
            fillArr[i] = new ManagedFill
            {
                Id = 50_000_000L + i,
                Quantity = ((i & 15) + 1) * 10,
                Flags = i & 7,
                Price = 100.5 + (i & 127) * 0.5,
                Order = ordArr[(int)((uint)(i * 2246822519u) % (uint)orders)],
            };
        }

        return (custArr, ordArr, fillArr);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static long TraverseManaged(ManagedFill[] fillArr)
    {
        long checksum = 0;
        for (int i = 0; i < fillArr.Length; i++)
        {
            ManagedFill f = fillArr[i];
            ManagedOrder o = f.Order;
            ManagedCustomer c = o.Owner;
            checksum += f.Quantity * c.Tier + (long)(f.Price * 4.0) + (long)(o.Price * 4.0) + o.Symbol[0] + c.RegionCode;
        }

        return checksum;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static (CustomerRow[] Customers, OrderRow[] Orders, FillRow[] Fills) BuildStructs(int customers, int orders, int fills)
    {
        CustomerRow[] custArr = new CustomerRow[customers];
        for (int i = 0; i < customers; i++)
        {
            ref CustomerRow c = ref custArr[i];
            c.Id = i + 1;
            c.Tier = (i & 3) + 1;
            c.RegionCode = i % 7;
            ReadOnlySpan<byte> sym = SymbolUtf8[i & 7];
            sym.CopyTo((Span<byte>)c.Code);
            c.CodeLength = (byte)sym.Length;
        }

        OrderRow[] ordArr = new OrderRow[orders];
        for (int i = 0; i < orders; i++)
        {
            ref OrderRow o = ref ordArr[i];
            o.Id = 10_000_000L + i;
            o.Price = 100.0 + (i & 255) * 0.25;
            o.OwnerIndex = (int)((uint)(i * 2654435761u) % (uint)customers);
            ReadOnlySpan<byte> sym = SymbolUtf8[i & 7];
            sym.CopyTo((Span<byte>)o.Symbol);
            o.SymbolLength = (byte)sym.Length;
        }

        FillRow[] fillArr = new FillRow[fills];
        for (int i = 0; i < fills; i++)
        {
            ref FillRow f = ref fillArr[i];
            f.Id = 50_000_000L + i;
            f.Quantity = ((i & 15) + 1) * 10;
            f.Flags = i & 7;
            f.Price = 100.5 + (i & 127) * 0.5;
            f.OrderIndex = (int)((uint)(i * 2246822519u) % (uint)orders);
        }

        return (custArr, ordArr, fillArr);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static long TraverseStructs(CustomerRow[] custArr, OrderRow[] ordArr, FillRow[] fillArr)
    {
        long checksum = 0;
        for (int i = 0; i < fillArr.Length; i++)
        {
            ref readonly FillRow f = ref fillArr[i];
            ref readonly OrderRow o = ref ordArr[f.OrderIndex];
            ref readonly CustomerRow c = ref custArr[o.OwnerIndex];
            checksum += f.Quantity * c.Tier + (long)(f.Price * 4.0) + (long)(o.Price * 4.0) + ((ReadOnlySpan<byte>)o.Symbol)[0] + c.RegionCode;
        }

        return checksum;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void BuildArenaObjects(
        NativeArena arena,
        Span<NativeRef<BenchCustomer>> custSpan,
        Span<NativeRef<BenchOrder>> ordSpan,
        Span<NativeRef<BenchFill>> fillSpan)
    {
        int customers = custSpan.Length;
        for (int i = 0; i < customers; i++)
        {
            NativeRef<BenchCustomer> r = arena.New<BenchCustomer>();
            BenchCustomerView v = arena.Get(r);
            v.Id = i + 1;
            v.Tier = (i & 3) + 1;
            v.RegionCode = i % 7;
            v.Code = SymbolUtf8[i & 7];
            custSpan[i] = r;
        }

        int orders = ordSpan.Length;
        for (int i = 0; i < orders; i++)
        {
            NativeRef<BenchOrder> r = arena.New<BenchOrder>();
            BenchOrderView v = arena.Get(r);
            v.Id = 10_000_000L + i;
            v.Price = 100.0 + (i & 255) * 0.25;
            v.Owner = custSpan[(int)((uint)(i * 2654435761u) % (uint)customers)];
            v.Symbol = SymbolUtf8[i & 7];
            ordSpan[i] = r;
        }

        int fills = fillSpan.Length;
        for (int i = 0; i < fills; i++)
        {
            NativeRef<BenchFill> r = arena.New<BenchFill>();
            BenchFillView v = arena.Get(r);
            v.Id = 50_000_000L + i;
            v.Quantity = ((i & 15) + 1) * 10;
            v.Flags = i & 7;
            v.Price = 100.5 + (i & 127) * 0.5;
            v.Order = ordSpan[(int)((uint)(i * 2246822519u) % (uint)orders)];
            fillSpan[i] = r;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static long TraverseArenaObjects(NativeArena arena, ReadOnlySpan<NativeRef<BenchFill>> fillRefs)
    {
        long checksum = 0;
        for (int i = 0; i < fillRefs.Length; i++)
        {
            BenchFillView f = arena.Get(fillRefs[i]);
            BenchOrderView o = arena.Get(f.Order);
            BenchCustomerView c = arena.Get(o.Owner);
            checksum += f.Quantity * c.Tier + (long)(f.Price * 4.0) + (long)(o.Price * 4.0) + o.Symbol[0] + c.RegionCode;
        }

        return checksum;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void BuildPoolObjects(
        NativePool<BenchCustomerData> custPool,
        NativePool<BenchOrderData> ordPool,
        NativePool<BenchFillData> fillPool,
        Span<NativeRef<BenchCustomer>> custSpan,
        Span<NativeRef<BenchOrder>> ordSpan,
        Span<NativeRef<BenchFill>> fillSpan)
    {
        int customers = custSpan.Length;
        for (int i = 0; i < customers; i++)
        {
            NativeRef<BenchCustomer> r = custPool.New();
            BenchCustomerView v = custPool.Get(r);
            v.Id = i + 1;
            v.Tier = (i & 3) + 1;
            v.RegionCode = i % 7;
            v.Code = SymbolUtf8[i & 7];
            custSpan[i] = r;
        }

        int orders = ordSpan.Length;
        for (int i = 0; i < orders; i++)
        {
            NativeRef<BenchOrder> r = ordPool.New();
            BenchOrderView v = ordPool.Get(r);
            v.Id = 10_000_000L + i;
            v.Price = 100.0 + (i & 255) * 0.25;
            v.Owner = custSpan[(int)((uint)(i * 2654435761u) % (uint)customers)];
            v.Symbol = SymbolUtf8[i & 7];
            ordSpan[i] = r;
        }

        int fills = fillSpan.Length;
        for (int i = 0; i < fills; i++)
        {
            NativeRef<BenchFill> r = fillPool.New();
            BenchFillView v = fillPool.Get(r);
            v.Id = 50_000_000L + i;
            v.Quantity = ((i & 15) + 1) * 10;
            v.Flags = i & 7;
            v.Price = 100.5 + (i & 127) * 0.5;
            v.Order = ordSpan[(int)((uint)(i * 2246822519u) % (uint)orders)];
            fillSpan[i] = r;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static long TraversePoolObjects(
        NativePool<BenchCustomerData> custPool,
        NativePool<BenchOrderData> ordPool,
        NativePool<BenchFillData> fillPool,
        ReadOnlySpan<NativeRef<BenchFill>> fillRefs)
    {
        long checksum = 0;
        for (int i = 0; i < fillRefs.Length; i++)
        {
            BenchFillView f = fillPool.Get(fillRefs[i]);
            BenchOrderView o = ordPool.Get(f.Order);
            BenchCustomerView c = custPool.Get(o.Owner);
            checksum += f.Quantity * c.Tier + (long)(f.Price * 4.0) + (long)(o.Price * 4.0) + o.Symbol[0] + c.RegionCode;
        }

        return checksum;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void FreePoolObjects(
        NativePool<BenchCustomerData> custPool,
        NativePool<BenchOrderData> ordPool,
        NativePool<BenchFillData> fillPool,
        ReadOnlySpan<NativeRef<BenchCustomer>> custSpan,
        ReadOnlySpan<NativeRef<BenchOrder>> ordSpan,
        ReadOnlySpan<NativeRef<BenchFill>> fillSpan)
    {
        for (int i = 0; i < fillSpan.Length; i++)
        {
            fillPool.Free(fillSpan[i]);
        }

        for (int i = 0; i < ordSpan.Length; i++)
        {
            ordPool.Free(ordSpan[i]);
        }

        for (int i = 0; i < custSpan.Length; i++)
        {
            custPool.Free(custSpan[i]);
        }
    }

    private static WorkerReport ExecuteMode(string mode, int customers, int orders, int fills, bool warmupOnly)
    {
        using Process proc = Process.GetCurrentProcess();
        string loadBefore = ReadLoadAvg();
        int g0Before = GC.CollectionCount(0);
        int g1Before = GC.CollectionCount(1);
        int g2Before = GC.CollectionCount(2);
        TimeSpan pauseBefore = GC.GetTotalPauseDuration();

        if (string.Equals(mode, "ManagedClasses", StringComparison.Ordinal))
        {
            long t0 = Stopwatch.GetTimestamp();
            TimeSpan cpu0 = proc.TotalProcessorTime;
            (ManagedCustomer[] custArr, ManagedOrder[] ordArr, ManagedFill[] fillArr) = BuildManaged(customers, orders, fills);
            double buildWall = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            double buildCpu = (proc.TotalProcessorTime - cpu0).TotalMilliseconds;
            if (!warmupOnly)
            {
                GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: false);
            }

            long heapBytes = GC.GetTotalMemory(forceFullCollection: false);
            proc.Refresh();
            long wsBytes = proc.WorkingSet64;

            long t1 = Stopwatch.GetTimestamp();
            TimeSpan cpu1 = proc.TotalProcessorTime;
            long checksum = TraverseManaged(fillArr);
            double travWall = Stopwatch.GetElapsedTime(t1).TotalMilliseconds;
            double travCpu = (proc.TotalProcessorTime - cpu1).TotalMilliseconds;
            GC.KeepAlive(custArr);
            GC.KeepAlive(ordArr);
            GC.KeepAlive(fillArr);
            return BuildReport(mode, customers, orders, fills, buildWall, buildCpu, travWall, travCpu, checksum,
                heapBytes, NativeMemoryDiagnostics.Snapshot().OutstandingNativeBytes, wsBytes,
                g0Before, g1Before, g2Before, pauseBefore, loadBefore);
        }

        if (string.Equals(mode, "StructArrays", StringComparison.Ordinal))
        {
            long t0 = Stopwatch.GetTimestamp();
            TimeSpan cpu0 = proc.TotalProcessorTime;
            (CustomerRow[] custArr, OrderRow[] ordArr, FillRow[] fillArr) = BuildStructs(customers, orders, fills);
            double buildWall = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            double buildCpu = (proc.TotalProcessorTime - cpu0).TotalMilliseconds;
            if (!warmupOnly)
            {
                GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: false);
            }

            long heapBytes = GC.GetTotalMemory(forceFullCollection: false);
            proc.Refresh();
            long wsBytes = proc.WorkingSet64;

            long t1 = Stopwatch.GetTimestamp();
            TimeSpan cpu1 = proc.TotalProcessorTime;
            long checksum = TraverseStructs(custArr, ordArr, fillArr);
            double travWall = Stopwatch.GetElapsedTime(t1).TotalMilliseconds;
            double travCpu = (proc.TotalProcessorTime - cpu1).TotalMilliseconds;
            GC.KeepAlive(custArr);
            GC.KeepAlive(ordArr);
            GC.KeepAlive(fillArr);
            return BuildReport(mode, customers, orders, fills, buildWall, buildCpu, travWall, travCpu, checksum,
                heapBytes, NativeMemoryDiagnostics.Snapshot().OutstandingNativeBytes, wsBytes,
                g0Before, g1Before, g2Before, pauseBefore, loadBefore);
        }

        if (string.Equals(mode, "NativeObjectsArena", StringComparison.Ordinal))
        {
            long t0 = Stopwatch.GetTimestamp();
            TimeSpan cpu0 = proc.TotalProcessorTime;
            nuint preBytes = (nuint)((long)customers * Unsafe.SizeOf<BenchCustomerData>()
                + (long)orders * Unsafe.SizeOf<BenchOrderData>()
                + (long)fills * Unsafe.SizeOf<BenchFillData>()
                + 65_536);
            using NativeArena arena = new(preBytes, NativeMemoryReturn.Free);
            using NativePool<NativeRef<BenchCustomer>> custHandlePool = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
            using NativePool<NativeRef<BenchOrder>> ordHandlePool = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
            using NativePool<NativeRef<BenchFill>> fillHandlePool = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
            using Pooled<NativeRef<BenchCustomer>> custHandles = custHandlePool.RentUninitialized(customers);
            using Pooled<NativeRef<BenchOrder>> ordHandles = ordHandlePool.RentUninitialized(orders);
            using Pooled<NativeRef<BenchFill>> fillHandles = fillHandlePool.RentUninitialized(fills);

            BuildArenaObjects(arena, custHandles.AsSpan(), ordHandles.AsSpan(), fillHandles.AsSpan());
            double buildWall = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            double buildCpu = (proc.TotalProcessorTime - cpu0).TotalMilliseconds;
            if (!warmupOnly)
            {
                GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: false);
            }

            long heapBytes = GC.GetTotalMemory(forceFullCollection: false);
            long nativeBytes = arena.GetStatistics().RetainedBytes;
            proc.Refresh();
            long wsBytes = proc.WorkingSet64;

            long t1 = Stopwatch.GetTimestamp();
            TimeSpan cpu1 = proc.TotalProcessorTime;
            long checksum = TraverseArenaObjects(arena, fillHandles.AsSpan());
            double travWall = Stopwatch.GetElapsedTime(t1).TotalMilliseconds;
            double travCpu = (proc.TotalProcessorTime - cpu1).TotalMilliseconds;
            return BuildReport(mode, customers, orders, fills, buildWall, buildCpu, travWall, travCpu, checksum,
                heapBytes, nativeBytes, wsBytes,
                g0Before, g1Before, g2Before, pauseBefore, loadBefore);
        }

        if (string.Equals(mode, "NativeObjectsPool", StringComparison.Ordinal))
        {
            long t0 = Stopwatch.GetTimestamp();
            TimeSpan cpu0 = proc.TotalProcessorTime;
            using NativePool<BenchCustomerData> custPool = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
            using NativePool<BenchOrderData> ordPool = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
            using NativePool<BenchFillData> fillPool = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
            using NativePool<NativeRef<BenchCustomer>> custHandlePool = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
            using NativePool<NativeRef<BenchOrder>> ordHandlePool = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
            using NativePool<NativeRef<BenchFill>> fillHandlePool = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
            using Pooled<NativeRef<BenchCustomer>> custHandles = custHandlePool.RentUninitialized(customers);
            using Pooled<NativeRef<BenchOrder>> ordHandles = ordHandlePool.RentUninitialized(orders);
            using Pooled<NativeRef<BenchFill>> fillHandles = fillHandlePool.RentUninitialized(fills);

            BuildPoolObjects(custPool, ordPool, fillPool, custHandles.AsSpan(), ordHandles.AsSpan(), fillHandles.AsSpan());
            double buildWall = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            double buildCpu = (proc.TotalProcessorTime - cpu0).TotalMilliseconds;
            if (!warmupOnly)
            {
                GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: false);
            }

            long heapBytes = GC.GetTotalMemory(forceFullCollection: false);
            long nativeBytes = custPool.GetStatistics().RetainedBytes
                + ordPool.GetStatistics().RetainedBytes
                + fillPool.GetStatistics().RetainedBytes;
            proc.Refresh();
            long wsBytes = proc.WorkingSet64;

            long t1 = Stopwatch.GetTimestamp();
            TimeSpan cpu1 = proc.TotalProcessorTime;
            long checksum = TraversePoolObjects(custPool, ordPool, fillPool, fillHandles.AsSpan());
            double travWall = Stopwatch.GetElapsedTime(t1).TotalMilliseconds;
            double travCpu = (proc.TotalProcessorTime - cpu1).TotalMilliseconds;
            FreePoolObjects(custPool, ordPool, fillPool, custHandles.AsSpan(), ordHandles.AsSpan(), fillHandles.AsSpan());

            return BuildReport(mode, customers, orders, fills, buildWall, buildCpu, travWall, travCpu, checksum,
                heapBytes, nativeBytes, wsBytes,
                g0Before, g1Before, g2Before, pauseBefore, loadBefore);
        }

        throw new ArgumentOutOfRangeException(nameof(mode), $"Unknown mode: {mode}");
    }

    private static WorkerReport BuildReport(
        string mode,
        int customers,
        int orders,
        int fills,
        double buildWall,
        double buildCpu,
        double travWall,
        double travCpu,
        long checksum,
        long heapBytes,
        long nativeBytes,
        long wsBytes,
        int g0Before,
        int g1Before,
        int g2Before,
        TimeSpan pauseBefore,
        string loadBefore) =>
        new(
            mode,
            GCSettings.IsServerGC,
            customers + orders + fills,
            customers,
            orders,
            fills,
            buildWall,
            buildCpu,
            travWall,
            travCpu,
            checksum,
            heapBytes,
            nativeBytes,
            wsBytes,
            GC.CollectionCount(0) - g0Before,
            GC.CollectionCount(1) - g1Before,
            GC.CollectionCount(2) - g2Before,
            (GC.GetTotalPauseDuration() - pauseBefore).TotalMilliseconds,
            loadBefore,
            ReadLoadAvg());

    internal static int Run(string[] args)
    {
        int totalObjects = 20_000_000;
        int pairs = 5;
        for (int i = 1; i + 1 < args.Length; i += 2)
        {
            if (string.Equals(args[i], "--total-objects", StringComparison.Ordinal))
            {
                totalObjects = int.Parse(args[i + 1], CultureInfo.InvariantCulture);
            }
            else if (string.Equals(args[i], "--pairs", StringComparison.Ordinal))
            {
                pairs = int.Parse(args[i + 1], CultureInfo.InvariantCulture);
            }
        }

        string dllPath = typeof(NativeObjectsBenchmark).Assembly.Location;
        string dotnetHost = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
        string[] modes = ["ManagedClasses", "StructArrays", "NativeObjectsArena", "NativeObjectsPool"];

        Console.WriteLine($"# [proposal 7] Native Objects Benchmark Gate (totalObjects={totalObjects}, pairs={pairs})");
        Console.WriteLine($"# StructSizes: BenchCustomerData={Unsafe.SizeOf<BenchCustomerData>()}B BenchOrderData={Unsafe.SizeOf<BenchOrderData>()}B BenchFillData={Unsafe.SizeOf<BenchFillData>()}B NativeRef={Unsafe.SizeOf<NativeRef<BenchOrder>>()}B");
        Console.WriteLine($"# UTC Start: {DateTimeOffset.UtcNow:O}");

        foreach (bool serverGc in new[] { false, true })
        {
            string gcName = serverGc ? "ServerGC" : "WorkstationGC";
            Console.WriteLine($"\n## GC Mode: {gcName} (DOTNET_gcServer={(serverGc ? "1" : "0")})");
            Dictionary<string, List<WorkerReport>> results = modes.ToDictionary(static m => m, static _ => new List<WorkerReport>(), StringComparer.Ordinal);
            long? expectedChecksum = null;

            for (int pair = 0; pair < pairs; pair++)
            {
                string[] order = (pair & 1) == 0 ? modes : modes.Reverse().ToArray();
                foreach (string mode in order)
                {
                    WorkerReport r = InvokeWorker(dotnetHost, dllPath, mode, totalObjects, serverGc);
                    AssertSameGc(serverGc, r.ServerGc);
                    if (expectedChecksum is null)
                    {
                        expectedChecksum = r.Checksum;
                    }
                    else if (r.Checksum != expectedChecksum.Value)
                    {
                        throw new InvalidDataException($"Checksum mismatch in {mode}: expected {expectedChecksum.Value}, got {r.Checksum}");
                    }

                    results[mode].Add(r);
                    Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                        $"pair={pair + 1} gc={gcName} mode={r.Mode,-18} build_cpu={r.BuildCpuMs,8:F2}ms build_wall={r.BuildWallMs,8:F2}ms trav_cpu={r.TraverseCpuMs,8:F2}ms trav_wall={r.TraverseWallMs,8:F2}ms gc_pause={r.GcPauseMs,8:F2}ms gen2={r.Gen2} heap={r.GcHeapBytes / (1024.0 * 1024.0),7:F1}MiB native={r.NativeOutstandingBytes / (1024.0 * 1024.0),7:F1}MiB rss={r.WorkingSetBytes / (1024.0 * 1024.0),7:F1}MiB load=\"{r.LoadBefore} -> {r.LoadAfter}\""));
                }
            }

            Console.WriteLine($"\n### Summary ({gcName}, {pairs} rotated pairs, checksum={expectedChecksum})");
            for (int m = 0; m < modes.Length; m++)
            {
                string mode = modes[m];
                List<WorkerReport> list = results[mode];
                double medBuildCpu = Median(list.Select(static x => x.BuildCpuMs));
                double minBuildCpu = list.Min(static x => x.BuildCpuMs);
                double medBuildWall = Median(list.Select(static x => x.BuildWallMs));
                double medTravCpu = Median(list.Select(static x => x.TraverseCpuMs));
                double minTravCpu = list.Min(static x => x.TraverseCpuMs);
                double medTravWall = Median(list.Select(static x => x.TraverseWallMs));
                double medPause = Median(list.Select(static x => x.GcPauseMs));
                double medHeapMiB = Median(list.Select(static x => x.GcHeapBytes / (1024.0 * 1024.0)));
                double medNativeMiB = Median(list.Select(static x => x.NativeOutstandingBytes / (1024.0 * 1024.0)));
                double medRssMiB = Median(list.Select(static x => x.WorkingSetBytes / (1024.0 * 1024.0)));

                double ratioBuildVsManaged = Median(Enumerable.Range(0, pairs).Select(p => list[p].BuildCpuMs / results["ManagedClasses"][p].BuildCpuMs));
                double ratioTravVsManaged = Median(Enumerable.Range(0, pairs).Select(p => list[p].TraverseCpuMs / results["ManagedClasses"][p].TraverseCpuMs));
                double ratioTravVsStructs = Median(Enumerable.Range(0, pairs).Select(p => list[p].TraverseCpuMs / results["StructArrays"][p].TraverseCpuMs));

                Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"summary gc={gcName} mode={mode,-18} build_cpu_med={medBuildCpu,8:F2}ms(min={minBuildCpu,8:F2}) build_wall_med={medBuildWall,8:F2}ms trav_cpu_med={medTravCpu,8:F2}ms(min={minTravCpu,8:F2}) trav_wall_med={medTravWall,8:F2}ms build_ratio_vs_managed={ratioBuildVsManaged:F4} trav_ratio_vs_managed={ratioTravVsManaged:F4} trav_ratio_vs_structs={ratioTravVsStructs:F4} gc_pause_med={medPause,8:F2}ms heap_med={medHeapMiB,7:F1}MiB native_med={medNativeMiB,7:F1}MiB rss_med={medRssMiB,7:F1}MiB"));
            }
        }

        Console.WriteLine($"# UTC End: {DateTimeOffset.UtcNow:O}");
        return 0;
    }

    private static void AssertSameGc(bool expectedServer, bool actualServer)
    {
        if (expectedServer != actualServer)
        {
            throw new InvalidOperationException($"Expected ServerGC={expectedServer}, got {actualServer}.");
        }
    }

    private static WorkerReport InvokeWorker(string dotnetHost, string dllPath, string mode, int totalObjects, bool serverGc)
    {
        ProcessStartInfo psi = new(dotnetHost)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add(dllPath);
        psi.ArgumentList.Add("--native-objects-worker");
        psi.ArgumentList.Add("--mode");
        psi.ArgumentList.Add(mode);
        psi.ArgumentList.Add("--total-objects");
        psi.ArgumentList.Add(totalObjects.ToString(CultureInfo.InvariantCulture));
        psi.Environment["DOTNET_gcServer"] = serverGc ? "1" : "0";
        psi.Environment["NAM_DETAILED_COUNTERS"] = "0";

        using Process child = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start worker process.");
        string stdout = child.StandardOutput.ReadToEnd();
        string stderr = child.StandardError.ReadToEnd();
        child.WaitForExit();
        if (child.ExitCode != 0)
        {
            throw new InvalidOperationException($"Worker {mode} failed (exit {child.ExitCode}): {stderr}\n{stdout}");
        }

        string line = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Last();
        return JsonSerializer.Deserialize<WorkerReport>(line)
            ?? throw new InvalidDataException($"Failed to parse worker output: {stdout}");
    }

    private static double Median(IEnumerable<double> source)
    {
        double[] sorted = source.OrderBy(static x => x).ToArray();
        int mid = sorted.Length / 2;
        return (sorted.Length & 1) == 1 ? sorted[mid] : 0.5 * (sorted[mid - 1] + sorted[mid]);
    }

    private static string ReadLoadAvg()
    {
        const string Path = "/proc/loadavg";
        return File.Exists(Path) ? File.ReadAllText(Path).Trim() : "n/a";
    }
}
