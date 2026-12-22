
### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|------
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
NAM1024 | Supprocom.NativeAllocationManagement | Error | Native transfer view cannot escape
NAM1028 | Supprocom.NativeAllocationManagement | Error | Native builder ownership cannot be copied
NAM1029 | Supprocom.NativeAllocationManagement | Error | Inactive native builder cannot be used
NAM1030 | Supprocom.NativeAllocationManagement | Error | Native builder completion requires active ownership
NAM1031 | Supprocom.NativeAllocationManagement | Error | Native builder ownership must end
NAM1032 | Supprocom.NativeAllocationManagement | Error | Native builder acquisition requires one local owner
NAM1033 | Supprocom.NativeAllocationManagement | Error | Native builder parameter is not permitted
NAM1034 | Supprocom.NativeAllocationManagement | Error | Native builder completion requires a typed transfer destination
NAM1041 | Supprocom.NativeAllocationManagement | Error | Native builder write view cannot escape
NAM1042 | Supprocom.NativeAllocationManagement | Error | Native builder write authority must remain direct
NAM1043 | Supprocom.NativeAllocationManagement | Error | Exclusive native builder borrow cannot escape
NAM1044 | Supprocom.NativeAllocationManagement | Error | Exclusive native builder borrow requires scoped ref authority
NAM1045 | Supprocom.NativeAllocationManagement | Error | Native builder write state cannot escape
NAM1046 | Supprocom.NativeAllocationManagement | Error | Native builder write state requires direct authority
NAM1047 | Supprocom.NativeAllocationManagement | Error | Concurrent lease callback requires direct authority
NAM1048 | Supprocom.NativeAllocationManagement | Error | Concurrent lease state cannot contain native ownership
NAM1049 | Supprocom.NativeAllocationManagement | Error | Concurrent lease state cannot escape
