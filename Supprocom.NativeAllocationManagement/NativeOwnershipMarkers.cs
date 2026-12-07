namespace Supprocom.NativeAllocationManagement;

// Read by the analyzer from metadata: an extension method that only borrows its receiver, and a method that returns a new owned transfer.
[AttributeUsage(AttributeTargets.Method)]
internal sealed class NativeReceiverBorrowAttribute : Attribute;

[AttributeUsage(AttributeTargets.Method)]
internal sealed class NativeTransferFactoryAttribute : Attribute;
