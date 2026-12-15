using System.Reflection;
using Supprocom.NativeAllocationManagement;

namespace Supprocom.NativeAllocationManagement.Tests;

// Every public extension method on a NAM owner must say what it does to the analyzer.
public sealed class NativeOwnershipMarkerTests
{
    private static bool Has(MethodInfo method, string name) =>
        method.CustomAttributes.Any(a => string.Equals(a.AttributeType.Name, name, StringComparison.Ordinal));

    [Fact]
    public void EveryOwnerExtensionIsMarkedAsABorrow()
    {
        MethodInfo[] extensions = [.. typeof(NativePool<>).Assembly.GetExportedTypes()
            .Where(type => type.IsAbstract && type.IsSealed)
            .SelectMany(type => type.GetMethods(BindingFlags.Public | BindingFlags.Static))
            .Where(method => method.IsDefined(typeof(System.Runtime.CompilerServices.ExtensionAttribute), false)
                && string.Equals(method.GetParameters()[0].ParameterType.Namespace, "Supprocom.NativeAllocationManagement", StringComparison.Ordinal))];

        Assert.NotEmpty(extensions);
        Assert.All(extensions, method => Assert.True(Has(method, "NativeReceiverBorrowAttribute"), method.ToString()));
    }
}
