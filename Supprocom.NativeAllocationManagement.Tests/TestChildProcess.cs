using System.Diagnostics;
using System.Globalization;
using System.Reflection;

namespace Supprocom.NativeAllocationManagement.Tests;

internal static class TestChildProcess
{
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "The child test runner writes the unhandled failure to stderr and returns a nonzero exit code to the parent test.")]
    private static async Task<int> Main(string[] args)
    {
        if (args is not ["--child-switch", var switchName, var typeName, var methodName, .. var rawArguments])
        {
            return 0;
        }

        // Set the AppContext switch before touching any NAM type so static readonly flags observe it.
        AppContext.SetSwitch(switchName, isEnabled: true);
        object? instance = null;
        try
        {
            Type type = typeof(TestChildProcess).Assembly.GetType(typeName, throwOnError: true)!;
            MethodInfo method = type.GetMethod(
                methodName,
                BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                ?? throw new InvalidOperationException($"Missing child test method {typeName}.{methodName}.");
            ParameterInfo[] parameters = method.GetParameters();
            object?[] arguments = new object?[parameters.Length];
            for (int i = 0; i < parameters.Length; i++)
            {
                arguments[i] = Convert.ChangeType(rawArguments[i], parameters[i].ParameterType, CultureInfo.InvariantCulture);
            }

            instance = method.IsStatic ? null : Activator.CreateInstance(type);
            object? result = method.Invoke(instance, arguments);
            if (result is Task task)
            {
                await task.ConfigureAwait(false);
            }

            return 0;
        }
        catch (TargetInvocationException invocation) when (invocation.InnerException is not null)
        {
            await Console.Error.WriteLineAsync(invocation.InnerException.ToString()).ConfigureAwait(false);
            return 1;
        }
        catch (Exception failure)
        {
            await Console.Error.WriteLineAsync(failure.ToString()).ConfigureAwait(false);
            return 1;
        }
        finally
        {
            (instance as IDisposable)?.Dispose();
        }
    }

    internal static void RunWithSwitch(string switchName, Type testType, string methodName, params string[] arguments)
    {
        ProcessStartInfo start = new(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        start.ArgumentList.Add(typeof(TestChildProcess).Assembly.Location);
        start.ArgumentList.Add("--child-switch");
        start.ArgumentList.Add(switchName);
        start.ArgumentList.Add(testType.FullName!);
        start.ArgumentList.Add(methodName);
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using Process process = Process.Start(start) ?? throw new InvalidOperationException("The child test process did not start.");
        string output = process.StandardOutput.ReadToEnd();
        string error = process.StandardError.ReadToEnd();
        if (!process.WaitForExit((int)TimeSpan.FromMinutes(2).TotalMilliseconds))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"Child test {testType.Name}.{methodName} timed out.");
        }

        Assert.True(process.ExitCode == 0, output + error);
    }
}
