using System.Diagnostics.CodeAnalysis;

namespace Supprocom.NativeAllocationManagement.Tests;

/// <summary>A native object compiled by the bundled generator under this project's analyzer settings; the build proves it is warning-free.</summary>
[NativeObject]
[SuppressMessage("Design", "CA1051:Do not declare visible instance fields", Justification = "The fields describe the generated data struct.")]
public sealed partial class NativeObjectFixture
{
    public int Id;
    public long Total;
    public double Weight;
    public NativeObjectFixtureKind Kind;
}

/// <summary>An enum field of the fixture.</summary>
public enum NativeObjectFixtureKind : byte
{
    /// <summary>The first kind.</summary>
    First,

    /// <summary>The second kind.</summary>
    Second,
}
