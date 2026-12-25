namespace Supprocom.NativeAllocationManagement.Tests;

// Only ends a hang, so a busy machine fails no correct test; the suite's own limit is 30 minutes.
internal static class TestDeadline { internal static readonly TimeSpan Hang = TimeSpan.FromMinutes(5); }
