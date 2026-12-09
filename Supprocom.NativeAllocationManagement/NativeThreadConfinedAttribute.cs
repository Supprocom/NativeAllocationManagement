namespace Supprocom.NativeAllocationManagement;

/// <summary>[wording: NativeThreadConfinedAttribute summary]</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, Inherited = false, AllowMultiple = false)]
public sealed class NativeThreadConfinedAttribute : Attribute
{
}
