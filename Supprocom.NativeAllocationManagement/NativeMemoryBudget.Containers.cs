using System.Globalization;
using System.Runtime.InteropServices;

namespace Supprocom.NativeAllocationManagement;

public sealed partial class NativeMemoryBudget
{
    private const long UnlimitedThresholdBytes = 1L << 60;

    /// <summary>[wording: FromContainerLimit]</summary>
    /// <param name="fraction">[wording: fraction]</param>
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
        long limitBytes = TryGetContainerLimitBytes(out long containerLimit)
            ? containerLimit
            : GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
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

    /// <summary>[wording: TryGetContainerLimitBytes]</summary>
    /// <param name="limitBytes">[wording: limitBytes]</param>
    /// <returns>[wording: true when an OS container or job memory cap is active]</returns>
    public static bool TryGetContainerLimitBytes(out long limitBytes)
    {
        if (OperatingSystem.IsLinux())
        {
            return TryReadLinuxCgroupLimitBytes("/proc/self/cgroup", "/sys/fs/cgroup", out limitBytes);
        }

        if (OperatingSystem.IsWindows())
        {
            return TryReadWindowsJobLimitBytes(out limitBytes);
        }

        limitBytes = 0;
        return false;
    }

    internal static bool TryReadLinuxCgroupLimitBytes(
        string procCgroupPath,
        string sysFsCgroupRoot,
        out long limitBytes)
    {
        limitBytes = 0;
        long best = long.MaxValue;

        try
        {
            string? v2Rel = null;
            string? v1MemRel = null;
            if (File.Exists(procCgroupPath))
            {
                foreach (string line in File.ReadAllLines(procCgroupPath))
                {
                    if (line.StartsWith("0::", StringComparison.Ordinal))
                    {
                        v2Rel = line.Substring(3).Trim().TrimStart('/');
                    }
                    else
                    {
                        int firstColon = line.IndexOf(':', StringComparison.Ordinal);
                        if (firstColon > 0)
                        {
                            int secondColon = line.IndexOf(':', firstColon + 1);
                            if (secondColon > firstColon)
                            {
                                ReadOnlySpan<char> controllers = line.AsSpan(firstColon + 1, secondColon - firstColon - 1);
                                if (ContainsMemoryController(controllers))
                                {
                                    v1MemRel = line.Substring(secondColon + 1).Trim().TrimStart('/');
                                }
                            }
                        }
                    }
                }
            }

            // 1. cgroup v2 hierarchy walk (leaf -> sysFsCgroupRoot).
            StringComparison pathComparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            string rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sysFsCgroupRoot));
            if (Directory.Exists(rootFull))
            {
                string startDir = string.IsNullOrEmpty(v2Rel)
                    ? rootFull
                    : Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(rootFull, v2Rel)));
                if (!Directory.Exists(startDir))
                {
                    startDir = rootFull;
                }

                string? cur = startDir;
                while (IsWithinOrEqualDirectory(cur, rootFull, pathComparison))
                {
                    TryUpdateMinLimitFromFile(Path.Combine(cur, "memory.max"), ref best);
                    if (string.Equals(cur, rootFull, pathComparison))
                    {
                        break;
                    }

                    cur = Path.GetDirectoryName(cur);
                }

                // 2. cgroup v1 fallback (/sys/fs/cgroup/memory/.../memory.limit_in_bytes).
                string v1Root = Path.TrimEndingDirectorySeparator(Path.Combine(rootFull, "memory"));
                if (Directory.Exists(v1Root))
                {
                    string v1Start = string.IsNullOrEmpty(v1MemRel)
                        ? v1Root
                        : Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(v1Root, v1MemRel)));
                    if (!Directory.Exists(v1Start))
                    {
                        v1Start = v1Root;
                    }

                    string? v1Cur = v1Start;
                    while (IsWithinOrEqualDirectory(v1Cur, v1Root, pathComparison))
                    {
                        TryUpdateMinLimitFromFile(Path.Combine(v1Cur, "memory.limit_in_bytes"), ref best);
                        TryUpdateV1HierarchicalStatLimit(Path.Combine(v1Cur, "memory.stat"), ref best);
                        if (string.Equals(v1Cur, v1Root, pathComparison))
                        {
                            break;
                        }

                        v1Cur = Path.GetDirectoryName(v1Cur);
                    }
                }
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        if (best > 0 && best < UnlimitedThresholdBytes)
        {
            limitBytes = best;
            return true;
        }

        return false;
    }

    private static bool IsWithinOrEqualDirectory([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? candidate, string rootFull, StringComparison comparison)
    {
        if (string.IsNullOrEmpty(candidate))
        {
            return false;
        }

        if (string.Equals(candidate, rootFull, comparison))
        {
            return true;
        }

        return candidate.Length > rootFull.Length
            && candidate.StartsWith(rootFull, comparison)
            && (candidate[rootFull.Length] == Path.DirectorySeparatorChar || candidate[rootFull.Length] == Path.AltDirectorySeparatorChar);
    }

    private static bool ContainsMemoryController(ReadOnlySpan<char> controllers)
    {
        while (!controllers.IsEmpty)
        {
            int comma = controllers.IndexOf(',');
            ReadOnlySpan<char> token = comma < 0 ? controllers : controllers.Slice(0, comma);
            if (token.Equals("memory".AsSpan(), StringComparison.Ordinal))
            {
                return true;
            }

            if (comma < 0)
            {
                break;
            }

            controllers = controllers.Slice(comma + 1);
        }

        return false;
    }

    private static void TryUpdateMinLimitFromFile(string path, ref long best)
    {
        if (!File.Exists(path))
        {
            return;
        }

        string raw = File.ReadAllText(path).Trim();
        if (!string.Equals(raw, "max", StringComparison.OrdinalIgnoreCase)
            && long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out long val)
            && val > 0
            && val < UnlimitedThresholdBytes
            && val < best)
        {
            best = val;
        }
    }

    private static void TryUpdateV1HierarchicalStatLimit(string statPath, ref long best)
    {
        if (!File.Exists(statPath))
        {
            return;
        }

        const string Prefix = "hierarchical_memory_limit ";
        foreach (string line in File.ReadAllLines(statPath))
        {
            if (line.StartsWith(Prefix, StringComparison.Ordinal)
                && long.TryParse(line.AsSpan(Prefix.Length).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long val)
                && val > 0
                && val < UnlimitedThresholdBytes
                && val < best)
            {
                best = val;
            }
        }
    }

    private static unsafe bool TryReadWindowsJobLimitBytes(out long limitBytes)
    {
        limitBytes = 0;
        const uint JobObjectLimitProcessMemory = 0x0000_0100u;
        const uint JobObjectLimitJobMemory = 0x0000_0200u;
        const int JobObjectExtendedLimitInformationClass = 9;

        Win32JobObjectExtendedLimitInformation info = default;
        if (!QueryInformationJobObject(
                IntPtr.Zero,
                JobObjectExtendedLimitInformationClass,
                &info,
                (uint)sizeof(Win32JobObjectExtendedLimitInformation),
                out _))
        {
            return false;
        }

        long best = long.MaxValue;
        if ((info.BasicLimitInformation.LimitFlags & JobObjectLimitProcessMemory) != 0
            && info.ProcessMemoryLimit > 0
            && (ulong)info.ProcessMemoryLimit < (ulong)UnlimitedThresholdBytes)
        {
            best = Math.Min(best, (long)info.ProcessMemoryLimit);
        }

        if ((info.BasicLimitInformation.LimitFlags & JobObjectLimitJobMemory) != 0
            && info.JobMemoryLimit > 0
            && (ulong)info.JobMemoryLimit < (ulong)UnlimitedThresholdBytes)
        {
            best = Math.Min(best, (long)info.JobMemoryLimit);
        }

        if (best > 0 && best < UnlimitedThresholdBytes)
        {
            limitBytes = best;
            return true;
        }

        return false;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32JobObjectBasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32JobObjectExtendedLimitInformation
    {
        public Win32JobObjectBasicLimitInformation BasicLimitInformation;
        public Win32IoCounters IoInfo;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool QueryInformationJobObject(
        IntPtr hJob,
        int jobObjectInformationClass,
        Win32JobObjectExtendedLimitInformation* lpJobObjectInformation,
        uint cbJobObjectInformationLength,
        out uint lpReturnLength);
}
