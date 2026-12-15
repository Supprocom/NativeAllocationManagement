using System.Diagnostics;
using System.Globalization;

namespace Supprocom.NativeAllocationManagement.Performance;

internal readonly record struct JitWindowMark(
    long PreByteOffset,
    int PreLineCount,
    int RequiredTotal,
    int RequiredFinal,
    int UnpromotedHot,
    string MissingOrUnpromotedSummary,
    string[] HotPatterns);

internal static class JitTierRecord
{
    internal static string SettingTag
    {
        get
        {
            string? tc = Environment.GetEnvironmentVariable("DOTNET_TieredCompilation");
            string? r2r = Environment.GetEnvironmentVariable("DOTNET_ReadyToRun");
            string? delay = Environment.GetEnvironmentVariable("DOTNET_TC_CallCountingDelayMs");

            if (string.Equals(tc, "0", StringComparison.Ordinal))
            {
                return string.Equals(r2r, "0", StringComparison.Ordinal)
                    ? "FullOpts(TC=0,R2R=0)"
                    : "FullOpts(TC=0,R2R=1)";
            }

            if (string.Equals(tc, "1", StringComparison.Ordinal) && string.Equals(delay, "0", StringComparison.Ordinal))
            {
                return string.Equals(r2r, "0", StringComparison.Ordinal)
                    ? "Tier1Pgo(TC=1,Delay=0,R2R=0)"
                    : "Tier1Pgo(TC=1,Delay=0)";
            }

            return string.Create(
                CultureInfo.InvariantCulture,
                $"Custom(TC={tc ?? "def"},R2R={r2r ?? "def"},Delay={delay ?? "def"})");
        }
    }

    internal static bool IsTieredEnabled =>
        !string.Equals(Environment.GetEnvironmentVariable("DOTNET_TieredCompilation"), "0", StringComparison.Ordinal);

    internal static JitWindowMark MarkPreTimed(params string[] requiredHotPatterns)
    {
        string? jitPath = Environment.GetEnvironmentVariable("DOTNET_JitStdOutFile");
        if (string.IsNullOrEmpty(jitPath) || !File.Exists(jitPath))
        {
            return new JitWindowMark(
                PreByteOffset: -1,
                PreLineCount: 0,
                RequiredTotal: requiredHotPatterns.Length,
                RequiredFinal: 0,
                UnpromotedHot: 0,
                MissingOrUnpromotedSummary: "NO_JIT_FILE",
                HotPatterns: requiredHotPatterns);
        }

        // When tiered compilation is on, allow background JIT worker threads a brief settle window
        // to finish emitting queued Tier-1 compilations triggered during warmup.
        int tries = IsTieredEnabled ? 40 : 1;
        long preOffset = 0;
        int preLines = 0;
        int reqFinal = 0;
        int unpromotedHot = 0;
        string summary = "OK";

        for (int attempt = 0; attempt < tries; attempt++)
        {
            Dictionary<string, string> latestTierByMethod = new(StringComparer.Ordinal);
            ReadJitRecords(jitPath, startOffset: 0, out preOffset, out preLines, latestTierByMethod);

            reqFinal = 0;
            unpromotedHot = 0;
            List<string>? issues = null;

            foreach (string pattern in requiredHotPatterns)
            {
                bool anyMatched = false;
                bool anyFinal = false;
                int patternUnpromoted = 0;

                foreach (KeyValuePair<string, string> kv in latestTierByMethod)
                {
                    if (!kv.Key.Contains(pattern, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    anyMatched = true;
                    if (IsFinalOptimizedTier(kv.Value))
                    {
                        anyFinal = true;
                    }
                    else
                    {
                        patternUnpromoted++;
                    }
                }

                if (!anyMatched)
                {
                    issues ??= [];
                    issues.Add($"MISS:{ShortPattern(pattern)}");
                }
                else if (patternUnpromoted > 0 || !anyFinal)
                {
                    unpromotedHot += Math.Max(1, patternUnpromoted);
                    issues ??= [];
                    issues.Add($"UNOPT:{ShortPattern(pattern)}({patternUnpromoted})");
                }
                else
                {
                    reqFinal++;
                }
            }

            if (issues is null)
            {
                summary = "OK";
                break;
            }

            summary = string.Join(',', issues);
            if (attempt + 1 < tries)
            {
                Thread.Sleep(15);
            }
        }

        return new JitWindowMark(
            PreByteOffset: preOffset,
            PreLineCount: preLines,
            RequiredTotal: requiredHotPatterns.Length,
            RequiredFinal: reqFinal,
            UnpromotedHot: unpromotedHot,
            MissingOrUnpromotedSummary: summary,
            HotPatterns: requiredHotPatterns);
    }

    internal static (bool Verified, string Tag) CompleteTimed(in JitWindowMark mark)
    {
        if (mark.PreByteOffset < 0)
        {
            return (false, "NO_JIT_FILE");
        }

        string? jitPath = Environment.GetEnvironmentVariable("DOTNET_JitStdOutFile");
        int duringHot = 0;
        if (!string.IsNullOrEmpty(jitPath) && File.Exists(jitPath))
        {
            Dictionary<string, string> duringMap = new(StringComparer.Ordinal);
            ReadJitRecords(jitPath, mark.PreByteOffset, out _, out _, duringMap);
            foreach (string method in duringMap.Keys)
            {
                foreach (string pattern in mark.HotPatterns)
                {
                    if (method.Contains(pattern, StringComparison.Ordinal))
                    {
                        duringHot++;
                        break;
                    }
                }
            }
        }

        bool ok = mark.RequiredFinal == mark.RequiredTotal && mark.UnpromotedHot == 0 && duringHot == 0;
        string status = ok ? "OK" : mark.MissingOrUnpromotedSummary;
        return (
            ok,
            string.Create(
                CultureInfo.InvariantCulture,
                $"{status}(req={mark.RequiredFinal}/{mark.RequiredTotal},pre={mark.PreLineCount},unopt={mark.UnpromotedHot},duringHot={duringHot})"));
    }

    internal static void PropagateToChild(ProcessStartInfo psi, string childSuffix)
    {
        CopyEnvIfPresent(psi, "DOTNET_TieredCompilation");
        CopyEnvIfPresent(psi, "DOTNET_ReadyToRun");
        CopyEnvIfPresent(psi, "DOTNET_TC_CallCountingDelayMs");
        CopyEnvIfPresent(psi, "DOTNET_JitDisasmSummary");

        string? parentJitFile = Environment.GetEnvironmentVariable("DOTNET_JitStdOutFile");
        if (!string.IsNullOrEmpty(parentJitFile))
        {
            psi.Environment["DOTNET_JitStdOutFile"] = $"{parentJitFile}.{childSuffix}";
        }
    }

    private static void CopyEnvIfPresent(ProcessStartInfo psi, string name)
    {
        string? value = Environment.GetEnvironmentVariable(name);
        if (!string.IsNullOrEmpty(value))
        {
            psi.Environment[name] = value;
        }
    }

    private static bool IsFinalOptimizedTier(string tier)
    {
        if (tier.StartsWith("FullOpts", StringComparison.Ordinal))
        {
            return true;
        }

        return tier.StartsWith("Tier1", StringComparison.Ordinal)
            && !tier.Contains("Instrumented", StringComparison.Ordinal);
    }

    private static string ShortPattern(string pattern)
    {
        int colon = pattern.LastIndexOf(':');
        if (colon >= 0 && colon + 1 < pattern.Length)
        {
            return pattern[(colon + 1)..];
        }

        int idx = pattern.LastIndexOf('.');
        return idx >= 0 && idx + 1 < pattern.Length ? pattern[(idx + 1)..] : pattern;
    }

    private static void ReadJitRecords(
        string path,
        long startOffset,
        out long endOffset,
        out int lineCount,
        Dictionary<string, string> latestTierByMethod)
    {
        endOffset = startOffset;
        lineCount = 0;
        try
        {
            using FileStream fs = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (startOffset > 0 && startOffset <= fs.Length)
            {
                _ = fs.Seek(startOffset, SeekOrigin.Begin);
            }

            using StreamReader reader = new(fs);
            while (reader.ReadLine() is string line)
            {
                lineCount++;
                const string Marker = "JIT compiled ";
                int mIdx = line.IndexOf(Marker, StringComparison.Ordinal);
                if (mIdx < 0)
                {
                    continue;
                }

                int tierOpen = line.LastIndexOf('[');
                if (tierOpen <= mIdx)
                {
                    continue;
                }

                int comma = line.IndexOf(',', tierOpen);
                int tierClose = comma > tierOpen ? comma : line.IndexOf(']', tierOpen);
                if (tierClose <= tierOpen)
                {
                    continue;
                }

                string methodSig = line.Substring(mIdx + Marker.Length, tierOpen - (mIdx + Marker.Length)).Trim();
                string tier = line.Substring(tierOpen + 1, tierClose - tierOpen - 1).Trim();
                latestTierByMethod[methodSig] = tier;
            }

            endOffset = fs.Position;
        }
        catch (IOException)
        {
        }
    }
}
