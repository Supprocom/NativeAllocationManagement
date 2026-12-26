using System.Reflection;

namespace Supprocom.NativeAllocationManagement.Tests;

internal static class DiagnosticContractTestSupport
{
    internal static void VerifyTestReference(string reference)
    {
        string[] parts = reference.Split('.', 2);
        Assert.Equal(2, parts.Length);
        Type type = typeof(DiagnosticContractTestSupport).Assembly.GetType(
            typeof(DiagnosticContractTestSupport).Namespace + "." + parts[0],
            throwOnError: true)!;
        MethodInfo? method = type.GetMethod(parts[1], BindingFlags.Instance | BindingFlags.Public);
        Assert.NotNull(method);
        Assert.True(method.IsDefined(typeof(FactAttribute)) || method.IsDefined(typeof(TheoryAttribute)), reference);
    }
}
