using System.Diagnostics.CodeAnalysis;

namespace Supprocom.NativeAllocationManagement.Tests;

/// <summary>A native object compiled by the bundled generator under this project's analyzer settings; the build proves it is warning-free.</summary>
[NativeObject]
[SuppressMessage("Design", "CA1051:Do not declare visible instance fields", Justification = "The fields describe the generated data struct.")]
[SuppressMessage("Maintainability", "CA1515:Consider making public types internal", Justification = "Public fixture exercises public generator accessibility.")]
public sealed partial class NativeObjectFixture
{
    public int Id;
    public long Total;
    public double Weight;
    public NativeObjectFixtureKind Kind;
}

/// <summary>A native object with a variable and an inline text field, so a conversion can fail after it took storage.</summary>
[NativeObject]
[SuppressMessage("Design", "CA1051:Do not declare visible instance fields", Justification = "The fields describe the generated data struct.")]
[SuppressMessage("Maintainability", "CA1515:Consider making public types internal", Justification = "Public fixture exercises public generator accessibility.")]
public sealed partial class NativeObjectTextFixture
{
    public string Name = "";
    [NativeText(4)]
    public string Code = "";
}

/// <summary>An enum field of the fixture.</summary>
[SuppressMessage("Design", "CA1028:Enum Storage should be Int32", Justification = "Byte enum exercises sub-word field packing.")]
[SuppressMessage("Maintainability", "CA1515:Consider making public types internal", Justification = "Public fixture exercises public generator accessibility.")]
public enum NativeObjectFixtureKind : byte
{
    /// <summary>The first kind.</summary>
    First,

    /// <summary>The second kind.</summary>
    Second,
}
