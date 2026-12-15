namespace Supprocom.NativeAllocationManagement;

// Read by the analyzer from metadata: an extension method that only borrows its receiver.
[AttributeUsage(AttributeTargets.Method)]
internal sealed class NativeReceiverBorrowAttribute : Attribute;
