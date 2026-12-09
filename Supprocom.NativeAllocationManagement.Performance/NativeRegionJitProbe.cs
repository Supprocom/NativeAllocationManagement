using System.Runtime.CompilerServices;

namespace Supprocom.NativeAllocationManagement.Performance;

internal static class NativeRegionJitProbe
{
    private static readonly NativeLeaseInitializer<int>
        Initializer = static writer => writer.Fill(7);

    internal static int Run()
    {
        NativeRegionKernel region = new(
            4_096,
            NativeMemoryReturn.Free);
        try
        {
            Local<int> local = region.LeaseInitialized(
                1,
                Initializer);
            return ProbeNewAccess(local)
                + ProbeNewLease(region);
        }
        finally
        {
            region.Dispose();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ProbeNewAccess(scoped Local<int> local) =>
        local.Read(static view => view[0]);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ProbeNewLease(NativeRegionKernel kernel)
    {
        Local<int> local = kernel.LeaseInitialized(
            1,
            Initializer);
        return local.Read(static view => view[0]);
    }
}
