using System.Globalization;

namespace Supprocom.NativeAllocationManagement;

// The limits on the storage that disposed owners keep for reuse. All are read
// from AppContext on first use and then fixed; static readonly, so optimized
// code treats them as constants.
internal static class NativeReuseLimits
{
    private const string Prefix = "Supprocom.NativeAllocationManagement.";

    // The most one disposed pool, arena or region keeps for its thread's next
    // one. 0 keeps no storage.
    internal static readonly long ThreadReuseLimitBytes =
        (long)Read(nameof(ThreadReuseLimitBytes), 1024 * 1024, minimum: 0, long.MaxValue);

    // The most a thread keeps of one kind behind that slot, for nested scopes.
    // 0 keeps no storage there.
    internal static readonly long NestedReuseLimitBytes =
        (long)Read(nameof(NestedReuseLimitBytes), 512 * 1024, minimum: 0, long.MaxValue);

    // The smallest block NativeLargeBlocks keeps. 0 switches it off: no block
    // is as long as the value then used.
    internal static readonly nuint LargeBlockMinimumBytes = NoneIfZero(
        (nuint)Read(nameof(LargeBlockMinimumBytes), 256 * 1024, minimum: 0, nuint.MaxValue));

    // The most NativeLargeBlocks keeps, in all. 0 keeps none.
    internal static readonly nuint LargeBlockLimitBytes =
        (nuint)Read(nameof(LargeBlockLimitBytes), 64 * 1024 * 1024, minimum: 0, nuint.MaxValue);

    // The most blocks NativeLargeBlocks keeps: room for a block between one
    // owner's return and its next use on many threads at once; the bytes bound
    // is what limits what is kept.
    internal static readonly int LargeBlockCapacity =
        (int)Read(nameof(LargeBlockCapacity), 32, minimum: 1, int.MaxValue);

    // A whole number in the range, given as a number or as a string, as some
    // hosts pass runtimeconfig values; the fallback when there is none.
    internal static ulong Parse(string name, object? value, ulong fallback, ulong minimum, ulong maximum)
    {
        if (value is null)
        {
            return fallback;
        }

        if (value is IConvertible convertible
            && ulong.TryParse(
                convertible.ToString(CultureInfo.InvariantCulture),
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out ulong number)
            && number >= minimum
            && number <= maximum)
        {
            return number;
        }

        throw new InvalidOperationException(string.Create(
            CultureInfo.InvariantCulture,
            $"The setting {Prefix}{name} must be a whole number from {minimum} to {maximum}, not '{value}'."));
    }

    private static ulong Read(string name, ulong fallback, ulong minimum, ulong maximum) =>
        Parse(name, AppContext.GetData(Prefix + name), fallback, minimum, maximum);

    private static nuint NoneIfZero(nuint minimumBytes) => minimumBytes == 0 ? nuint.MaxValue : minimumBytes;
}
