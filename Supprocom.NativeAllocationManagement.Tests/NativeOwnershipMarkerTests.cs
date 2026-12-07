using System.Reflection;
using Supprocom.NativeAllocationManagement;

namespace Supprocom.NativeAllocationManagement.Tests;

// A new extension method on an owner, or a new method returning a transfer, must say what it does to the analyzer.
public sealed class NativeOwnershipMarkerTests
{
    private static readonly string[] OtherTransferReturners =
    [
        "NativeMemoryReservation`1.Activate",
        "NativeTransfer`1.Move",
        "NativeTransfer`1.Create",
        "NativeTransfer`1.CreateUninitialized",
        "NativeBuilder`1.Complete",
        "NativeLayoutOwner.DetachField",
    ];

    private static bool Has(MethodInfo method, string name) =>
        method.CustomAttributes.Any(a => string.Equals(a.AttributeType.Name, name, StringComparison.Ordinal));

    [Fact]
    public void EveryOwnerExtensionIsMarkedAsABorrow()
    {
        MethodInfo[] extensions = [.. typeof(NativeTransfer<>).Assembly.GetExportedTypes()
            .Where(type => type.IsAbstract && type.IsSealed)
            .SelectMany(type => type.GetMethods(BindingFlags.Public | BindingFlags.Static))
            .Where(method => method.IsDefined(typeof(System.Runtime.CompilerServices.ExtensionAttribute), false)
                && string.Equals(method.GetParameters()[0].ParameterType.Namespace, "Supprocom.NativeAllocationManagement", StringComparison.Ordinal))];

        Assert.NotEmpty(extensions);
        Assert.All(extensions, method => Assert.True(Has(method, "NativeReceiverBorrowAttribute"), method.ToString()));
    }

    [Fact]
    public void EveryTransferReturningMethodIsAMarkedFactoryOrListed()
    {
        MethodInfo[] returners = [.. typeof(NativeTransfer<>).Assembly.GetExportedTypes()
            .SelectMany(type => type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            .Where(method => method.ReturnType.IsGenericType
                && method.ReturnType.GetGenericTypeDefinition() == typeof(NativeTransfer<>))];

        Assert.All(returners, method => Assert.True(
            Has(method, "NativeTransferFactoryAttribute")
                || OtherTransferReturners.Contains(method.DeclaringType!.Name + "." + method.Name, StringComparer.Ordinal),
            method.ToString()));
        // RentTransferable with an initializer; the by-value and uninitialized overloads were unshipped and removed.
        Assert.Equal(1, returners.Count(method => Has(method, "NativeTransferFactoryAttribute")));
    }
}
