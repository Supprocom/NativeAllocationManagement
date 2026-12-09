
### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|------
NAM1052 | Supprocom.NativeAllocationManagement | Error | Owner memory is used after its storage ended
NAM1056 | Supprocom.NativeAllocationManagement | Error | Native object handle cannot be boxed or cast to object
NAM1057 | Supprocom.NativeAllocationManagement | Error | Native handle belongs to a different allocator
NAM1058 | Supprocom.NativeAllocationManagement | Error | Thread-confined owner holder must be sealed and marked [NativeThreadConfined]
NAM1059 | Supprocom.NativeAllocationManagement | Error | Thread-confined value cannot be captured or used across suspension
NAM1060 | Supprocom.NativeAllocationManagement | Error | Thread-confined value cannot escape or be converted
NAM1061 | Supprocom.NativeAllocationManagement | Error | Thread-confined type cannot be static or used in a finalizer

### Removed Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|------
NAM1017 | Supprocom.NativeAllocationManagement | Warning | Deferred pool return has live generation state
NAM1047 | Supprocom.NativeAllocationManagement | Error | Concurrent lease callback requires direct authority
NAM1048 | Supprocom.NativeAllocationManagement | Error | Concurrent lease state cannot contain native ownership
NAM1049 | Supprocom.NativeAllocationManagement | Error | Concurrent lease state cannot escape
