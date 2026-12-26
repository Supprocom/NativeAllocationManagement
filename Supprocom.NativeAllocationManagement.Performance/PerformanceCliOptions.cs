using System.Diagnostics;
using System.Globalization;

namespace Supprocom.NativeAllocationManagement.Performance;

internal static class PerformanceCliOptions
{
    internal static bool HasOption(string[] args, string name) =>
        args.Contains(name, StringComparer.Ordinal);

    internal static string ReadRequiredOption(string[] args, string name) =>
        ReadOptionalOption(args, name)
        ?? throw new ArgumentException(
            $"The required option {name} is missing.",
            nameof(args));

    internal static string? ReadOptionalOption(string[] args, string name)
    {
        for (int index = 0; index < args.Length - 1; index++)
        {
            if (string.Equals(args[index], name, StringComparison.Ordinal))
            {
                return args[index + 1];
            }
        }

        return null;
    }

    internal static int ReadIntOption(string[] args, string name, int fallback)
    {
        string? value = ReadOptionalOption(args, name);
        return value is null
            ? fallback
            : int.Parse(value, CultureInfo.InvariantCulture);
    }

    internal static void AddOption(
        ProcessStartInfo startInfo,
        string name,
        int value)
    {
        startInfo.ArgumentList.Add(name);
        startInfo.ArgumentList.Add(
            value.ToString(CultureInfo.InvariantCulture));
    }
}
