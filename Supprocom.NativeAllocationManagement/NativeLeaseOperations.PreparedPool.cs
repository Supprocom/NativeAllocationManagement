namespace Supprocom.NativeAllocationManagement;

public static partial class NativeLeaseOperations
{
    /// <summary>
    /// Enters both pooled leases for the duration of one callback. Both spans are scoped
    /// to the callback and no handle or view can be retained by the API.
    /// </summary>
    public static void Access<TFirst, TSecond>(
        scoped PreparedPooled<TFirst> first,
        scoped PreparedPooled<TSecond> second,
        NativeLeasePairAction<TFirst, TSecond> action)
        where TFirst : unmanaged
        where TSecond : unmanaged
    {
        ArgumentNullException.ThrowIfNull(action);
        PreparedPooledBorrow<TFirst> firstToken =
            first.EnterBorrow(nameof(Access));
        try
        {
            PreparedPooledBorrow<TSecond> secondToken =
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

    /// <summary>
    /// Enters three pooled leases for the duration of one callback. The callback is
    /// the only place where the three bounded native spans can be observed.
    /// </summary>
    public static void Access<TFirst, TSecond, TThird>(
        scoped PreparedPooled<TFirst> first,
        scoped PreparedPooled<TSecond> second,
        scoped PreparedPooled<TThird> third,
        NativeLeaseTripleAction<TFirst, TSecond, TThird> action)
        where TFirst : unmanaged
        where TSecond : unmanaged
        where TThird : unmanaged
    {
        ArgumentNullException.ThrowIfNull(action);
        PreparedPooledBorrow<TFirst> firstToken =
            first.EnterBorrow(nameof(Access));
        try
        {
            PreparedPooledBorrow<TSecond> secondToken =
                second.EnterBorrow(nameof(Access));
            try
            {
                PreparedPooledBorrow<TThird> thirdToken =
                    third.EnterBorrow(nameof(Access));
                try
                {
                    action(
                        firstToken.View,
                        secondToken.View,
                        thirdToken.View);
                }
                finally
                {
                    thirdToken.Dispose();
                }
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
