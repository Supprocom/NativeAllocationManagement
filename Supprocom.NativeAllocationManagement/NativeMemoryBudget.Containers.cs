namespace Supprocom.NativeAllocationManagement;

public sealed partial class NativeMemoryBudget
{
    /// <summary>[wording: A budget sized from GC.GetGCMemoryInfo().TotalAvailableMemoryBytes. That is the GC heap hard limit when one is in effect (by default, on 64-bit, 75% of a container or job memory limit and at least 20 MiB), otherwise the physical memory or the container limit the runtime sees.]</summary>
    /// <param name="fraction">[wording: The fraction taken of GC.GetGCMemoryInfo().TotalAvailableMemoryBytes, not of the raw container limit.]</param>
    /// <param name="traceCapacity">[wording: traceCapacity]</param>
    /// <returns>[wording: container-sized budget]</returns>
    public static NativeMemoryBudget FromContainerLimit(double fraction = 0.75, int traceCapacity = 0)
    {
        if (!(fraction > 0.0 && fraction <= 1.0))
        {
            throw new ArgumentOutOfRangeException(
                nameof(fraction),
                fraction,
                "The container memory fraction must be greater than zero and at most one.");
        }

        ArgumentOutOfRangeException.ThrowIfNegative(traceCapacity);
        long limitBytes = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        if (limitBytes <= 0)
        {
            throw new InvalidOperationException("Unable to determine a positive container or host memory limit.");
        }

        double scaled = Math.Floor(limitBytes * fraction);
        long capacityBytes = scaled >= limitBytes
            ? limitBytes
            : Math.Max(1L, (long)scaled);
        return new NativeMemoryBudget(capacityBytes, traceCapacity);
    }
}
