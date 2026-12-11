using System.Runtime.CompilerServices;

namespace Supprocom.NativeAllocationManagement;

internal static class NativeOwnerIdentity
{
    private const long BlockSize = 1024;
    private static long _claimedIds;

    // Each thread claims a block of identities with one atomic add and hands
    // them out without touching shared state, so owner construction on many
    // threads does not contend on one cache line.
    //
    // One construction-time number, never a registry or an address. Numbers
    // increase within a thread; a claim that wraps throws before an old
    // identity can become a new owner.
    internal static long Next()
    {
        NativeMemoryAccounting.PrepareThread();
        return Next(NativeThreadState.Current);
    }

    internal static long NextWithoutPreparation() => Next(NativeThreadState.Current);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static long Next(NativeThreadState thread)
    {
        long next = thread.NextOwnerId;
        if (next != thread.OwnerIdEnd)
        {
            thread.NextOwnerId = next + 1;
            return next;
        }

        return ClaimBlock(thread);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long ClaimBlock(NativeThreadState thread)
    {
        (long first, long end) = ClaimRange();
        thread.NextOwnerId = first + 1;
        thread.OwnerIdEnd = end;
        return first;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static (long First, long End) ClaimRange()
    {
        long end = Interlocked.Add(ref _claimedIds, BlockSize);
        if (end < 0) throw new OverflowException();
        return (end - BlockSize + 1, end + 1);
    }
}
