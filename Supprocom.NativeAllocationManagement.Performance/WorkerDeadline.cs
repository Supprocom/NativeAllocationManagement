namespace Supprocom.NativeAllocationManagement.Performance;

// Only ends a hang of a worker process or thread; it says nothing about speed.
internal static class WorkerDeadline { internal static readonly TimeSpan Hang = TimeSpan.FromMinutes(5); }
