
### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|------
NAM1052 | Supprocom.NativeAllocationManagement | Error | Owner memory is used after its storage ended
NAM1056 | Supprocom.NativeAllocationManagement | Error | Native object handle cannot be boxed or cast to object
NAM1057 | Supprocom.NativeAllocationManagement | Error | Native handle belongs to a different allocator

### Removed Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|------
NAM1017 | Supprocom.NativeAllocationManagement | Warning | Deferred pool return has live generation state
NAM1047 | Supprocom.NativeAllocationManagement | Error | Concurrent lease callback requires direct authority
NAM1048 | Supprocom.NativeAllocationManagement | Error | Concurrent lease state cannot contain native ownership
NAM1049 | Supprocom.NativeAllocationManagement | Error | Concurrent lease state cannot escape
