namespace Supprocom.NativeAllocationManagement;

/// <summary>Runs one synchronous operation over two bounded pooled native views.</summary>
public delegate void NativeLeasePairAction<TFirst, TSecond>(
    scoped NativeLeaseView<TFirst> first,
    scoped NativeLeaseView<TSecond> second);

/// <summary>Runs one synchronous operation over three bounded pooled native views.</summary>
public delegate void NativeLeaseTripleAction<TFirst, TSecond, TThird>(
    scoped NativeLeaseView<TFirst> first,
    scoped NativeLeaseView<TSecond> second,
    scoped NativeLeaseView<TThird> third);

/// <summary>Runs one synchronous operation over four bounded native views.</summary>
public delegate void NativeLeaseQuadrupleAction<TFirst, TSecond, TThird, TFourth>(
    scoped NativeLeaseView<TFirst> first,
    scoped NativeLeaseView<TSecond> second,
    scoped NativeLeaseView<TThird> third,
    scoped NativeLeaseView<TFourth> fourth);

/// <summary>Runs one synchronous operation over a pooled view and an arena view.</summary>
public delegate void NativeLeasePooledArenaAction<TPooled, TArena>(
    scoped NativeLeaseView<TPooled> pooled,
    scoped NativeLeaseView<TArena> arena);

/// <summary>Runs one operation over one pooled view and two arena views.</summary>
public delegate void NativeLeasePooledArenaPairAction<TPooled, TFirst, TSecond>(
    scoped NativeLeaseView<TPooled> pooled,
    scoped NativeLeaseView<TFirst> first,
    scoped NativeLeaseView<TSecond> second);

/// <summary>Runs one bounded operation over five direct native views.</summary>
public delegate void NativeLeaseQuintupleAction<TFirst, TSecond, TThird, TFourth, TFifth>(
    scoped NativeLeaseView<TFirst> first,
    scoped NativeLeaseView<TSecond> second,
    scoped NativeLeaseView<TThird> third,
    scoped NativeLeaseView<TFourth> fourth,
    scoped NativeLeaseView<TFifth> fifth);

/// <summary>Runs one bounded operation over seven direct native views.</summary>
public delegate void NativeLeaseSeptupleAction<
    TFirst,
    TSecond,
    TThird,
    TFourth,
    TFifth,
    TSixth,
    TSeventh>(
    scoped NativeLeaseView<TFirst> first,
    scoped NativeLeaseView<TSecond> second,
    scoped NativeLeaseView<TThird> third,
    scoped NativeLeaseView<TFourth> fourth,
    scoped NativeLeaseView<TFifth> fifth,
    scoped NativeLeaseView<TSixth> sixth,
    scoped NativeLeaseView<TSeventh> seventh);

/// <summary>Runs one bounded operation over eight direct native views.</summary>
public delegate void NativeLeaseOctupleAction<
    TFirst,
    TSecond,
    TThird,
    TFourth,
    TFifth,
    TSixth,
    TSeventh,
    TEighth>(
    scoped NativeLeaseView<TFirst> first,
    scoped NativeLeaseView<TSecond> second,
    scoped NativeLeaseView<TThird> third,
    scoped NativeLeaseView<TFourth> fourth,
    scoped NativeLeaseView<TFifth> fifth,
    scoped NativeLeaseView<TSixth> sixth,
    scoped NativeLeaseView<TSeventh> seventh,
    scoped NativeLeaseView<TEighth> eighth);

/// <summary>Reads one lease while it initializes four scoped heterogeneous ranges.</summary>
public delegate void NativeLeaseSourceQuadInitializer<
    TSource,
    TFirst,
    TSecond,
    TThird,
    TFourth>(
    scoped NativeLeaseView<TSource> source,
    scoped NativeLeaseWriter<TFirst> first,
    scoped NativeLeaseWriter<TSecond> second,
    scoped NativeLeaseWriter<TThird> third,
    scoped NativeLeaseWriter<TFourth> fourth);

/// <summary>Initializes four unmanaged ranges before atomic publication.</summary>
public delegate void NativeLeaseSourceQuadSpanInitializer<
    TSource,
    TFirst,
    TSecond,
    TThird,
    TFourth>(
    scoped NativeLeaseView<TSource> source,
    scoped Span<TFirst> first,
    scoped Span<TSecond> second,
    scoped Span<TThird> third,
    scoped Span<TFourth> fourth)
    where TFirst : unmanaged
    where TSecond : unmanaged
    where TThird : unmanaged
    where TFourth : unmanaged;

/// <summary>Initializes eight unmanaged ranges before atomic publication.</summary>
public delegate void NativeLeaseSourceOctupleSpanInitializer<
    TSource,
    TFirst,
    TSecond,
    TThird,
    TFourth,
    TFifth,
    TSixth,
    TSeventh,
    TEighth>(
    scoped NativeLeaseView<TSource> source,
    scoped Span<TFirst> first,
    scoped Span<TSecond> second,
    scoped Span<TThird> third,
    scoped Span<TFourth> fourth,
    scoped Span<TFifth> fifth,
    scoped Span<TSixth> sixth,
    scoped Span<TSeventh> seventh,
    scoped Span<TEighth> eighth)
    where TFirst : unmanaged
    where TSecond : unmanaged
    where TThird : unmanaged
    where TFourth : unmanaged
    where TFifth : unmanaged
    where TSixth : unmanaged
    where TSeventh : unmanaged
    where TEighth : unmanaged;

/// <summary>Provides bounded multi-buffer operations without managed mirror copies.</summary>
public static partial class NativeLeaseOperations
{
    /// <summary>
    /// Enters both pooled leases for the duration of one callback. Both spans are scoped
    /// to the callback and no handle or view can be retained by the API.
    /// </summary>
    public static void Access<TFirst, TSecond>(
        scoped Pooled<TFirst> first,
        scoped Pooled<TSecond> second,
        NativeLeasePairAction<TFirst, TSecond> action)
        where TFirst : unmanaged
        where TSecond : unmanaged
    {
        ArgumentNullException.ThrowIfNull(action);
        PooledBorrow<TFirst> firstToken =
            first.EnterBorrow(nameof(Access));
        try
        {
            PooledBorrow<TSecond> secondToken =
                second.EnterBorrow(nameof(Access));
            try
            {
                action(firstToken.View, secondToken.View);
            }
            finally
            {
                secondToken.Dispose();
            }
        }
        finally
        {
            firstToken.Dispose();
        }
    }
}
