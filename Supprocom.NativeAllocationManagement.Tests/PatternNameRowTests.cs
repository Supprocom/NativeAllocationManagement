using System.Collections.Immutable;
using System.Globalization;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Supprocom.NativeAllocationManagement.Analyzers;

namespace Supprocom.NativeAllocationManagement.Tests;

[ParallelTests]
public sealed class PatternNameRowTests
{
    private const string Usings = "using System; using System.Threading; using System.Collections.Generic; using System.Collections.Concurrent; using Supprocom.NativeAllocationManagement;";

    private static readonly ImmutableArray<DiagnosticAnalyzer> Analyzers = LoadAnalyzers();
    private static readonly MetadataReference[] References = LoadReferences();

    [Theory]
    [InlineData("TakeNullableTransfer", "silent", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = pool.RentTransferable(1, 1);\nif (held is { } taken) {\nheld = null;\ntaken.Dispose(); }")]
    [InlineData("TakeNullableTransferTyped", "silent", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = pool.RentTransferable(1, 1);\nif (held is NativeTransfer<int> taken) {\nheld = null;\ntaken.Dispose(); }")]
    [InlineData("TakeNullableTransferDefault", "silent", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = pool.RentTransferable(1, 1);\nif (held is { } taken) {\nheld = default;\ntaken.Dispose(); }")]
    [InlineData("TakeNullableTransferUsing", "atmost NAM1025@2", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = pool.RentTransferable(1, 1);\nif (held is { } taken) {\nheld = null;\nusing (taken) { _ = taken.Length; } }")]
    [InlineData("TakeNullableTransferNegated", "silent", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = pool.RentTransferable(1, 1);\nif (held is not { } taken) return;\nheld = null;\ntaken.Dispose();")]
    [InlineData("TakeReplace", "silent", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = pool.RentTransferable(1, 1);\nif (held is { } taken) {\nheld = pool.RentTransferable(1, 2);\ntaken.Dispose(); }\nheld?.Dispose();")]
    [InlineData("TakeInLoop", "silent", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = null;\nfor (int i = 0; i < n; i++) {\nif (held is { } old) { held = null; old.Dispose(); }\nheld = pool.RentTransferable(1, i); }\nheld?.Dispose();")]
    [InlineData("DisposeThenNull", "silent", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = pool.RentTransferable(1, 1);\nif (held is { } taken) {\ntaken.Dispose();\nheld = null; }")]
    [InlineData("TakeAndForget", "report NAM1025", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = pool.RentTransferable(1, 1);\nif (held is { } taken) {\nheld = null;\n_ = taken.Length; }")]
    [InlineData("TakeUseAfterDispose", "report NAM1022@6", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = pool.RentTransferable(1, 1);\nif (held is { } taken) {\nheld = null;\ntaken.Dispose();\n_ = taken.Length; }")]
    [InlineData("LeaseReplaced", "silent", "using NativePool<int> pool = new();\nPooled<int> lease = pool.Rent(4, 0);\nif (lease is var old) {\nlease = pool.Rent(4, 0);\nold.Dispose(); }\nlease.Dispose();")]
    [InlineData("LeaseReplacedAndLeaked", "report NAM1003", "using NativePool<int> pool = new();\nPooled<int> lease = pool.Rent(4, 0);\nif (lease is var old) {\nlease = pool.Rent(4, 0); }\nlease.Dispose();")]
    [InlineData("BuilderLocalTaken", "atmost NAM1031@1 NAM1031@3", "NativeBuilder<int>? held = new(4);\nif (held is { } taken) {\nheld = null;\ntaken.Dispose(); }")]
    [InlineData("OwnerThroughPattern", "silent", "NativePool<int> pool = new();\nif (pool is { } p) {\nusing Pooled<int> l = p.Rent(4, 0); _ = l.Length; }\npool.Dispose();")]
    [InlineData("OwnerDisposedThroughPattern", "silent", "NativePool<int> pool = new();\nif (pool is { } p) { p.Dispose(); }")]
    [InlineData("SwitchPattern", "silent", "using NativePool<int> pool = new();\nPooled<int> lease = pool.Rent(4, 0);\nswitch (lease) { case { Length: > 2 } big: big.Dispose(); break; case var small: small.Dispose(); break; }")]
    [InlineData("SwitchExpressionRead", "silent", "using NativePool<int> pool = new();\nPooled<int> lease = pool.Rent(4, 0);\nint k = lease switch { { Length: > 2 } big => big.Length, var small => small.Capacity };\nlease.Dispose(); _ = k;")]
    [InlineData("TransferIsNullCheck", "atmost NAM1025@2 NAM1026@2", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = c ? pool.RentTransferable(1, 1) : null;\nif (held is null) return;\nheld.Value.Dispose();")]
    [InlineData("TransferPatternElseBranch", "atmost NAM1026@2", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = c ? pool.RentTransferable(1, 1) : null;\nif (held is { } t) { t.Dispose(); } else { Console.WriteLine(); }")]
    [InlineData("PropertyPatternOnTransfer", "silent", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = pool.RentTransferable(1, 1);\nif (held is { Length: > 0 }) { Console.WriteLine(); }\nheld?.Dispose();")]
    [InlineData("FieldTakenAndDisposed", "silent", "sealed class Owner : IDisposable { private NativeTransfer<int>? _t; public void Dispose() { if (_t is { } t) {\n_t = null;\nt.Dispose(); } } }")]
    [InlineData("FieldLazyWorkspace", "atmost NAM1039@2", "sealed class Owner : IDisposable { private NativeWorkspace<int>? _w; public int Get() { if (_w is { } w) return w.Id > 0 ? 1 : 0;\n_w = new NativeWorkspace<int>(4);\nreturn 0; } public void Dispose() => _w?.Dispose(); }")]
    [InlineData("FieldPoolPattern", "silent", "sealed class Owner : IDisposable { private NativePool<int>? _p; public void Use() { if (_p is { } p) { using Pooled<int> l = p.Rent(4, 0); _ = l.Length; } }\npublic void Dispose() { if (_p is { } p) { _p = null; p.Dispose(); } } }")]
    [InlineData("UsingExisting", "silent", "using NativePool<int> pool = new();\nPooled<int> lease = pool.Rent(4, 0);\nusing (lease) { _ = lease.Length; }")]
    [InlineData("ParameterPattern", "atmost NAM1040@1", "static class Sample { static int F(NativeWorkspace<int>? w) => w is { } x ? x.Id > 0 ? 1 : 0 : 0; }")]
    [InlineData("TransferQueueTryDequeue", "silent", "static class Sample { static void F(ConcurrentQueue<NativeTransfer<int>> q) { while (q.TryDequeue(out NativeTransfer<int> t)) {\nif (t is { Length: > 0 } x) { x.Dispose(); } else { t.Dispose(); } } } }")]
    [InlineData("ConditionalAnd", "silent", "using NativePool<int> pool = new();\nPooled<int> lease = pool.Rent(4, 0);\nif (c && lease is var b && b.Length > 1) { _ = b.Length; }\nlease.Dispose();")]
    [InlineData("DoubleNameUseAfter", "report NAM1004@5", "using NativePool<int> pool = new();\nPooled<int> lease = pool.Rent(4, 0);\nif (lease is var b) {\nlease.Dispose();\n_ = b.AsSpan(); }")]
    [InlineData("ExhaustiveSwitch", "silent", "NativeConcurrentPool<int> pool = new();\nConcurrentPooled<int> lease = pool.Rent(4, 0);\n_ = n switch { > 0 and var len => len, _ => 0 };\nlease.Dispose(); pool.Dispose();")]
    [InlineData("ExhaustiveBoolSwitch", "silent", "NativeConcurrentPool<int> pool = new();\nConcurrentPooled<int> lease = pool.Rent(4, 0);\n_ = c switch { true => 1, false => 0 };\nlease.Dispose(); pool.Dispose();")]
    [InlineData("NestedSwitchInnerExhaustive", "silent", "NativeConcurrentPool<int> pool = new();\nConcurrentPooled<int> lease = pool.Rent(4, 0);\n_ = c switch { true => n switch { 1 => 2, _ => 3 }, false => 0 };\nlease.Dispose(); pool.Dispose();")]
    [InlineData("NestedSwitchInnerOpen", "report NAM1003@2", "NativeConcurrentPool<int> pool = new();\nConcurrentPooled<int> lease = pool.Rent(4, 0);\n_ = c switch { true => n switch { 1 => 2 }, false => 0 };\nlease.Dispose(); pool.Dispose();")]
    [InlineData("QueueEnqueueNamed", "silent", "using NativeConcurrentPool<byte> pool = new(); ConcurrentQueue<NativeTransfer<byte>> q = new();\nNativeTransfer<byte>? a = pool.RentTransferable(1, (byte)1);\nq.Enqueue(item: NativeTransfer<byte>.Move(ref a));\nif (q.TryDequeue(out NativeTransfer<byte> last)) { last.Dispose(); }")]
    [InlineData("LoopTakeAtStart", "silent", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = null;\nwhile (n-- > 0) {\nif (held is { } old) {\nheld = null;\nold.Dispose(); }\nheld = pool.RentTransferable(1, n); }\nif (held is { } last) { last.Dispose(); }")]
    [InlineData("LoopTakeTyped", "silent", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = null;\nfor (int i = 0; i < n; i++) {\nif (held is NativeTransfer<int> old) {\nheld = null;\nold.Dispose(); }\nheld = pool.RentTransferable(1, i); }\nheld?.Dispose();")]
    [InlineData("LoopReplaceDirect", "silent", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = null;\nfor (int i = 0; i < n; i++) {\nNativeTransfer<int>? next = pool.RentTransferable(1, i);\nif (held is { } old) { old.Dispose(); }\nheld = NativeTransfer<int>.Move(ref next); }\nheld?.Dispose();")]
    [InlineData("NullStartTake", "silent", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = null;\nif (c) { held = pool.RentTransferable(1, 1); }\nif (held is { } t) {\nheld = null;\nt.Dispose(); }")]
    [InlineData("TakeInTryFinally", "silent", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = null;\ntry { held = pool.RentTransferable(1, 1); }\nfinally { if (held is { } t) { held = null; t.Dispose(); } }")]
    [InlineData("DisposeInFinallyPattern", "silent", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = null;\ntry { held = pool.RentTransferable(1, 1); }\nfinally { if (held is { } t) { t.Dispose(); } }")]
    [InlineData("HandOffThroughPattern", "silent", "static class Sample { static void Take(NativeTransfer<int> t) => t.Dispose(); static void Run(NativeConcurrentPool<int> pool) {\nNativeTransfer<int>? held = pool.RentTransferable(1, 1);\nif (held is { } t) { Take(NativeTransfer<int>.Move(ref held)); } } }")]
    [InlineData("ReadThenDisposeSource", "silent", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = pool.RentTransferable(1, 1);\nif (held is { } t) { _ = t.Length; }\nheld?.Dispose();")]
    [InlineData("ChainTake", "silent", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = pool.RentTransferable(1, 1);\nif (held is { } x && x is var y) {\nheld = null;\ny.Dispose(); }")]
    [InlineData("TakeOnOneBranch", "silent", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = pool.RentTransferable(1, 1);\nif (held is { } t) {\nif (c) {\nheld = null;\nt.Dispose(); }\nelse { held?.Dispose(); } }")]
    [InlineData("TakeOnOneBranchLeak", "report NAM1025", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = pool.RentTransferable(1, 1);\nif (held is { } t) {\nif (c) {\nheld = null;\nt.Dispose(); }\n}")]
    [InlineData("ReplaceForgetOld", "report NAM1025", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = pool.RentTransferable(1, 1);\nif (held is { } t) {\nheld = pool.RentTransferable(1, 2);\n_ = t.Length; }\nheld?.Dispose();")]
    [InlineData("ReplaceForgetNew", "report NAM1025", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = pool.RentTransferable(1, 1);\nif (held is { } t) {\nheld = pool.RentTransferable(1, 2);\nt.Dispose(); }")]
    [InlineData("UseSourceAfterTakenDisposed", "report NAM1022@5", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = pool.RentTransferable(1, 1);\nif (held is { } t) {\nt.Dispose();\n_ = held.Value.Length; }")]
    [InlineData("LeaseSwapTwo", "silent", "using NativePool<int> pool = new();\nPooled<int> lease = pool.Rent(4, 0);\nif (lease is var old) {\nlease = pool.Rent(8, 0);\nold.AsSpan().CopyTo(lease.AsSpan());\nold.Dispose(); }\nlease.Dispose();")]
    [InlineData("GrowInLoop", "atmost NAM1003@2 NAM1003@4 NAM1004@5 NAM1002@6 NAM1004@7", "using NativePool<int> pool = new();\nPooled<int> lease = pool.Rent(4, 0);\nfor (int i = 0; i < n; i++) {\nPooled<int> bigger = pool.Rent(8, 0);\nlease.Dispose();\nlease = bigger; }\nlease.Dispose();")]
    [InlineData("LeaseIsVarInLoop", "silent", "using NativePool<int> pool = new();\nPooled<int> lease = pool.Rent(4, 0);\nwhile (n-- > 0) { if (lease is var v && v.Length > n) { break; } }\nlease.Dispose();")]
    [InlineData("LeaseNotPattern", "silent", "using NativePool<int> pool = new();\nPooled<int> lease = pool.Rent(4, 0);\nif (lease is not { Length: > 3 } v) { lease.Dispose(); return; }\nv.Dispose();")]
    [InlineData("LeaseWhenClause", "silent", "using NativePool<int> pool = new();\nPooled<int> lease = pool.Rent(4, 0);\nswitch (lease) {\ncase var v when c: v.Dispose(); break;\ndefault: lease.Dispose(); break; }")]
    [InlineData("LeaseSwitchExprArms", "silent", "using NativePool<int> pool = new();\nPooled<int> lease = pool.Rent(4, 0);\nint k = lease switch { { Length: 1 } => 1, var v when c => v.Length, _ => 0 };\nlease.Dispose(); _ = k;")]
    [InlineData("TuplePattern", "silent", "using NativePool<int> pool = new();\nPooled<int> lease = pool.Rent(4, 0);\nif ((n, 1) is (var q, 1)) { _ = q; }\nlease.Dispose();")]
    [InlineData("UsingVarThenPattern", "silent", "using NativePool<int> pool = new();\nusing Pooled<int> lease = pool.Rent(4, 0);\nif (lease is { } v) { _ = v.AsSpan(); }")]
    [InlineData("UsingStatementEarlyReturn", "silent", "using NativePool<int> pool = new();\nPooled<int> lease = pool.Rent(4, 0);\nusing (lease) { if (c) { return; } _ = lease.AsSpan(); }")]
    [InlineData("UsingExistingTransfer", "atmost NAM1025@2", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int> t = pool.RentTransferable(1, 1);\nusing (t) { _ = t.Length; }")]
    [InlineData("WorkspaceField", "atmost NAM1039@1 NAM1039@2", "sealed class O : IDisposable { private NativeWorkspace<int>? _w = new(4); public void Reset() { if (_w is { } w) {\n_w = new NativeWorkspace<int>(8);\nw.Dispose(); } } public void Dispose() => _w?.Dispose(); }")]
    [InlineData("TransferFieldSwap", "atmost NAM1026@4", "sealed class O : IDisposable { private NativeTransfer<int>? _t; public void Set(NativeConcurrentPool<int> pool) { if (_t is { } old) {\n_t = null;\nold.Dispose(); }\n_t = pool.RentTransferable(1, 1); } public void Dispose() { if (_t is { } t) { _t = null; t.Dispose(); } } }")]
    [InlineData("ArenaPattern", "silent", "using NativeArena arena = new();\nif (arena is { } a) { ArenaLease<int> l = a.Scratch<int>(2, 0); _ = l.Length; }")]
    [InlineData("ObjectPattern", "silent", "sealed class H { public object? V; public void F(NativePool<int>? p) { if (V is NativePool<int> q) { q.Dispose(); V = null; } } }")]
    [InlineData("ListOfTransfers", "atmost NAM1025@1 NAM1022@1 NAM1022@1", "static class S { static void F(List<NativeTransfer<int>> all) { foreach (NativeTransfer<int> t in all) { if (t is var u) { u.Dispose(); } } } }")]
    [InlineData("OutThenPattern", "atmost NAM1021@3", "static class S { static void F(ConcurrentQueue<NativeTransfer<int>> q) { NativeTransfer<int>? last = null; while (q.TryDequeue(out NativeTransfer<int> t)) {\nif (last is { } o) { last = null; o.Dispose(); }\nlast = t; }\nlast?.Dispose(); } }")]
    [InlineData("BuilderField", "silent", "sealed class O : IDisposable { private NativeBuilder<int>? _b; public void Dispose() { if (_b is { } b) { _b = null; b.Dispose(); } } }")]
    [InlineData("NullableHasValue", "silent", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = pool.RentTransferable(1, 1);\nif (held.HasValue) { held.Value.Dispose(); }")]
    [InlineData("CoalesceAssign", "atmost NAM1026@3", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = null;\nheld ??= pool.RentTransferable(1, 1);\nheld?.Dispose();")]
    [InlineData("StackPushLoop", "silent", "using NativeConcurrentPool<int> pool = new();\nConcurrentStack<NativeTransfer<int>> s = new();\nfor (int i = 0; i < n; i++) { NativeTransfer<int>? t = pool.RentTransferable(1, i); s.Push(NativeTransfer<int>.Move(ref t)); }\nwhile (s.TryPop(out NativeTransfer<int> x)) { x.Dispose(); }")]
    [InlineData("SwitchThrowOpenEnum", "report NAM1003@2", "NativeConcurrentPool<int> pool = new();\nConcurrentPooled<int> lease = pool.Rent(4, 0);\n_ = (DayOfWeek)n switch { DayOfWeek.Monday => 1, DayOfWeek.Friday => 2 };\nlease.Dispose(); pool.Dispose();")]
    [InlineData("ScopedValueSomePaths", "silent", "NativeArena arena = new();\nif (c) { scoped ArenaLease<int> v = arena.ScratchScoped<int>(2, static w => w.Fill(1)); _ = v.Length; }\narena.Reset(); arena.Dispose();")]
    [InlineData("ScopedValueLoopReset", "silent", "NativeArena arena = new();\nfor (int i = 0; i < n; i++) { if (c) { scoped ArenaLease<int> v = arena.ScratchScoped<int>(2, static w => w.Fill(1)); _ = v.Length; }\narena.Reset(); }\narena.Dispose();")]
    [InlineData("MoveThenTakenRead", "report NAM1022|NAM1025", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = pool.RentTransferable(1, 1);\nif (held is { } t) {\nNativeTransfer<int> m = NativeTransfer<int>.Move(ref held);\n_ = t.Length;\nm.Dispose(); }")]
    [InlineData("MoveThenDispose", "silent", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = pool.RentTransferable(1, 1);\nif (held is { } t) {\nNativeTransfer<int> m = NativeTransfer<int>.Move(ref held);\nm.Dispose(); }")]
    [InlineData("LeaseTakenLeakInBranch", "report NAM1003", "using NativePool<int> pool = new();\nPooled<int> lease = pool.Rent(4, 0);\nif (lease is var old) {\nlease = pool.Rent(8, 0);\nif (c) { old.Dispose(); } }\nlease.Dispose();")]
    [InlineData("LeaseOldUsedAfterDispose", "report NAM1004@6", "using NativePool<int> pool = new();\nPooled<int> lease = pool.Rent(4, 0);\nif (lease is var old) {\nlease = pool.Rent(8, 0);\nold.Dispose();\n_ = old.AsSpan(); }\nlease.Dispose();")]
    [InlineData("ArenaLeaseReplaced", "silent", "using NativeArena arena = new();\nArenaLease<int> l = arena.Scratch<int>(2, 0);\nif (l is var old) {\nl = arena.Scratch<int>(2, 0);\n_ = old.Length; }\n_ = l.Length;")]
    [InlineData("ConcurrentLeaseReplaced", "silent", "using NativeConcurrentPool<int> pool = new();\nConcurrentPooled<int> lease = pool.Rent(4, 0);\nif (lease is var old) {\nlease = pool.Rent(4, 0);\nold.Dispose(); }\nlease.Dispose();")]
    [InlineData("BuilderTakenLeak", "report NAM1031", "NativeBuilder<int>? held = new(4);\nif (held is { } taken) {\nheld = null;\n_ = taken.Count; }")]
    [InlineData("LoopTakeLeak", "report NAM1025", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = null;\nfor (int i = 0; i < n; i++) {\nif (held is { } old) {\nheld = null;\n_ = old.Length; }\nheld = pool.RentTransferable(1, i); }\nheld?.Dispose();")]
    [InlineData("PlainNoPattern", "silent", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = pool.RentTransferable(1, 1);\nheld?.Dispose();\nheld = null;")]
    [InlineData("PlainOverwrite", "report NAM1025@3", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = pool.RentTransferable(1, 1);\nheld = null;")]
    [InlineData("UsingTransferRead", "atmost NAM1025@2", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int> t = pool.RentTransferable(1, 1);\nusing (t) { }")]
    [InlineData("UsingTransferUseAfter", "atmost NAM1025@2", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int> t = pool.RentTransferable(1, 1);\nusing (t) { }\n_ = t.Length;")]
    [InlineData("UsingBuilder", "atmost NAM1031@1", "NativeBuilder<int> b = new(4);\nusing (b) { _ = b.Count; }")]
    [InlineData("LeaseNewForgotten", "report NAM1003", "using NativePool<int> pool = new();\nPooled<int> lease = pool.Rent(4, 0);\nif (lease is var old) {\nlease = pool.Rent(4, 0);\nold.Dispose(); }")]
    [InlineData("BuilderNewForgotten", "report NAM1031@3", "NativeBuilder<int>? held = new(4);\nif (held is { } taken) {\nheld = new(4);\ntaken.Dispose(); }")]
    [InlineData("BuilderDisposedWithoutUsing", "silent", "NativeBuilder<int> b = new(4);\nb.Dispose();")]
    [InlineData("ParameterTake", "silent", "static class Sample { static void F(NativeTransfer<int>? held) { if (held is { } taken) {\nheld = null;\ntaken.Dispose(); } } }")]
    [InlineData("ParameterForget", "report NAM1025", "static class Sample { static void F(NativeTransfer<int>? held) { if (held is { } taken) {\nheld = null;\n_ = taken.Length; } } }")]
    [InlineData("ParameterReplaceForget", "report NAM1026@2", "static class Sample { static void F(NativeTransfer<int>? held, NativeConcurrentPool<int> pool) { if (held is { } taken) {\nheld = pool.RentTransferable(1, 1);\ntaken.Dispose(); } } }")]
    [InlineData("LocalTakenNested", "silent", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = pool.RentTransferable(1, 1);\nif (held is { } a) {\nif (held is { } b) {\nheld = null;\nb.Dispose(); } }")]
    [InlineData("BuilderPatternOnly", "atmost NAM1031@1", "NativeBuilder<int>? held = new(4);\nif (held is { } taken) {\ntaken.Dispose(); }")]
    [InlineData("OverwriteAfterTheIf", "report NAM1025@4", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = pool.RentTransferable(1, 1);\nif (held is { } t) { _ = t.Length; }\nheld = null;")]
    [InlineData("ReplaceAfterTheIf", "report NAM1025@4", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = pool.RentTransferable(1, 1);\nif (held is { } t) { _ = t.Length; }\nheld = pool.RentTransferable(1, 2);\nheld?.Dispose();")]
    [InlineData("DisposedThenReplaceAfterTheIf", "silent", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = pool.RentTransferable(1, 1);\nif (held is { } t) { t.Dispose(); }\nheld = pool.RentTransferable(1, 2);\nheld?.Dispose();")]
    [InlineData("TakeTwice", "silent", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = pool.RentTransferable(1, 1);\nif (held is { } a) { held = null; a.Dispose(); }\nheld = pool.RentTransferable(1, 2);\nif (held is { } b) { held = null; b.Dispose(); }")]
    [InlineData("TakeAndCondition", "silent", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = pool.RentTransferable(1, 1);\nif (held is { } t && c) {\nheld = null;\nt.Dispose(); } else { held?.Dispose(); }")]
    [InlineData("SwitchTake", "silent", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = pool.RentTransferable(1, 1);\nswitch (held) { case { } t:\nheld = null;\nt.Dispose(); break; }")]
    [InlineData("TakeThenFinally", "silent", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = pool.RentTransferable(1, 1);\nif (held is { } t) {\nheld = null;\ntry { Console.WriteLine(t.Length); } finally { t.Dispose(); } }")]
    [InlineData("TakeInWhile", "silent", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = pool.RentTransferable(1, 1);\nwhile (held is { } t) {\nheld = null;\nt.Dispose(); }")]
    [InlineData("ForgetAfterTheIf", "report NAM1025", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = pool.RentTransferable(1, 1);\nif (held is { } t) { _ = t.Length; }")]
    [InlineData("LeaseOverwriteAfterTheIf", "report NAM1003@4", "using NativePool<int> pool = new();\nPooled<int> lease = pool.Rent(4, 0);\nif (lease is { Length: > 2 } b) { _ = b.Length; }\nlease = pool.Rent(8, 0);\nlease.Dispose();")]
    [InlineData("RefParameterTake", "atmost NAM1027@1", "static class Sample { static void F(ref NativeTransfer<int>? held) { if (held is { } t) {\nheld = null;\nt.Dispose(); } } }")]
    [InlineData("ReturnTheName", "atmost NAM1025@1", "static class Sample { static NativeTransfer<int>? F(NativeTransfer<int>? held) { if (held is { } t) {\nreturn t; } return null; } }")]
    [InlineData("TakeThenPassOn", "atmost NAM1021@5", "using NativeConcurrentPool<int> pool = new(); ConcurrentQueue<NativeTransfer<int>> q = new();\nNativeTransfer<int>? held = pool.RentTransferable(1, 1);\nif (held is { } t) {\nheld = null;\nNativeTransfer<int>? u = t;\nq.Enqueue(NativeTransfer<int>.Move(ref u)); }")]
    [InlineData("NegatedOverwriteForget", "report NAM1025", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = pool.RentTransferable(1, 1);\nif (held is not { } t) { return; }\nheld = null;\n_ = t.Length;")]
    [InlineData("BlockScoped", "report NAM1025@4", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = pool.RentTransferable(1, 1);\n{ if (held is not { } t) { return; } }\nheld = null;")]
    [InlineData("HasValueOverwrite", "report NAM1025@4", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = pool.RentTransferable(1, 1);\nif (held.HasValue) { _ = held.Value.Length; }\nheld = null;")]
    [InlineData("HasValueDisposed", "silent", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = pool.RentTransferable(1, 1);\nif (held.HasValue) { held.Value.Dispose(); }\nheld = null;")]
    [InlineData("TestedWithoutBranch", "report NAM1025", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = pool.RentTransferable(1, 1);\nbool b = held is { } t;\nheld = null;")]
    [InlineData("TwoLoops", "report NAM1022", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = pool.RentTransferable(1, 1);\nif (held is { } t) {\nwhile (n-- > 0) { held?.Dispose(); _ = t.Length; }\nwhile (n-- > 0) { held = null; _ = held?.Length; _ = t.Length; } }")]
    [InlineData("DisposeOneBranchThenNull", "report NAM1025", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = pool.RentTransferable(1, 1);\nif (held is { } t) {\nif (c) { t.Dispose(); }\nheld = null; }")]
    [InlineData("LoopDropsAfterHasValue", "report NAM1025", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = pool.RentTransferable(1, 1);\nif (held.HasValue) {\nwhile (n-- > 0) { held = null; }\nif (held is { } t) { t.Dispose(); } }")]
    [InlineData("BoolBuiltName", "report NAM1003@5", "using NativePool<int> pool = new();\nPooled<int> lease = pool.Rent(4, 0);\nbool m = lease is { Length: > 2 } b;\nif (m) { }\nlease = pool.Rent(8, 0);\nlease.Dispose();")]
    [InlineData("TakenDisposedOnOneBranchRead", "report NAM1025", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = pool.RentTransferable(1, 1);\nif (held is { } t) {\nheld = null;\nif (c) { t.Dispose(); }\n_ = t.Length; }")]
    [InlineData("SiblingBlockSameName", "report NAM1025@4", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = pool.RentTransferable(1, 1);\n{ if (held is not { } t) { return; } }\n{ int t = n; held = null; _ = t; }")]
    [InlineData("ConditionalAccessThenNameEnds", "report NAM1022@7", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = pool.RentTransferable(1, 1);\nif (held is { } t) {\n_ = held?.Length;\nt.Dispose();\nif (held.HasValue) {\nt.Dispose();\n}\n}")]
    [InlineData("ReadThenDisposeName", "silent", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = pool.RentTransferable(1, 1);\nif (held is { } t) {\n_ = held?.Length;\nt.Dispose();\n}")]
    [InlineData("NameRefilledOnOnePathDisposedTwice", "report NAM1022@9", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = pool.RentTransferable(1, 1);\nif (held is { } t) {\nt.Dispose();\nif (held is { } u) {\nwhile (n-- > 0) {\nheld = pool.RentTransferable(1, 2);\n}\nu.Dispose();\n}\n}")]
    [InlineData("LeaseNameRefilledOnOnePath", "report NAM1004@7", "using NativePool<int> pool = new();\nPooled<int> lease = pool.Rent(4, 0);\nif (lease is { } t) {\nt.Dispose();\nif (c) { lease = pool.Rent(8, 0); }\n_ = c;\nt.Dispose();\n}\nlease.Dispose();")]
    [InlineData("LoopRefill", "report NAM1025", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = null;\nfor (int i = 0; i < n; i++) { held = pool.RentTransferable(1, i); }\nheld?.Dispose();")]
    [InlineData("DisposedAndEmptiedOnOnePath", "silent", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = pool.RentTransferable(1, 1);\nif (held is { } t) {\nif (c) { t.Dispose(); held = null; } }\nheld?.Dispose();")]
    [InlineData("VarPatternStored", "silent", "using NativePool<int> pool = new();\nPooled<int> lease = pool.Rent(4, 0);\nbool m = lease is var old;\nlease = pool.Rent(8, 0);\nold.Dispose();\nlease.Dispose();")]
    [InlineData("ReadThroughQuestionMarkAfterName", "report NAM1022@5", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = pool.RentTransferable(1, 1);\nif (held is { } t) {\nt.Dispose();\n_ = held?.Length;\n}")]
    [InlineData("ReadThroughQuestionMarkAfterTheIf", "report NAM1022@6", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = pool.RentTransferable(1, 1);\nif (held is { } t) {\nt.Dispose();\n}\n_ = held?.Length;")]
    [InlineData("ReadThroughQuestionMarkAfterEitherPath", "report NAM1022@6", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = pool.RentTransferable(1, 1);\nif (held is { } t && c) {\nt.Dispose();\n}\n_ = held?.Length;")]
    [InlineData("ReadThroughQuestionMarkAfterRefill", "silent", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = pool.RentTransferable(1, 1);\nif (held is { } t) {\nt.Dispose();\n}\nheld = pool.RentTransferable(1, 1);\n_ = held?.Length;\nheld?.Dispose();")]
    [InlineData("ReadThroughQuestionMarkAfterNull", "silent", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = pool.RentTransferable(1, 1);\nif (held is { } t) {\nt.Dispose();\n}\nheld = null;\n_ = held?.Length;")]
    [InlineData("LeaseNameOrTheNewLease", "report NAM1004", "using NativePool<int> pool = new();\nPooled<int> lease = pool.Rent(4, 0);\nif (lease is { } t) {\nif (c) {\nlease = pool.Rent(8, 0);\n}\nt.Dispose();\nlease.Dispose();\n}")]
    [InlineData("EarlierNameNeverReadAgain", "report NAM1004", "using NativePool<int> pool = new();\nPooled<int> lease = pool.Rent(4, 0);\nif (lease is { } a) { } else { lease.Dispose(); }\nif (lease is { } t) {\nif (c) {\nlease = pool.Rent(8, 0);\n}\nt.Dispose();\nlease.Dispose();\n}")]
    [InlineData("OuterNameKeepsTheValue", "report NAM1004", "using NativePool<int> pool = new();\nPooled<int> lease = pool.Rent(4, 0);\nif (lease is { } outer) {\nswitch (lease) { case { } inner:\ninner.Dispose();\nlease = pool.Rent(8, 0);\nbreak; }\nouter.Dispose();\nlease.Dispose();\n}")]
    [InlineData("NeverPresentValueIsNotReadAsDisposed", "atmost NAM1022@8", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = null;\nif (held is { } t1) {\nheld = pool.RentTransferable(1, 2);\n}\nwhile (held is { } t5) {\nif (held is { } t6 && c) {\nt6.Dispose();\n}\n}\n_ = held?.Length;")]
    [InlineData("LoopAfterReturnedName", "atmost NAM1025@11 NAM1025@11 NAM1022@15", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = pool.RentTransferable(1, 1);\ntry {\nif (held is { } t1) {\nreturn;\n}\n} finally {\nheld?.Dispose();\n}\nswitch (held) { case { } t3:\nheld = pool.RentTransferable(1, 2);\nwhile (held is { } t4) {\nheld = null;\n}\n_ = t3.Length;\nbreak; }\nif (held is { } t5) {\nheld = pool.RentTransferable(1, 2);\n}\nif (held is { } t7 && c) {\n}")]
    [InlineData("SecondNameDisposedAfterFirstInLoop", "report NAM1022@10", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = pool.RentTransferable(1, 1);\nwhile (held is { } t1) {\nif (held is { } t2) {\nif (n > 1) {\nheld = null;\n} else {\nt1.Dispose();\n}\nt2.Dispose();\n}\n}")]
    [InlineData("SecondLeaseNameReadAfterFirstDisposed", "report NAM1004@10", "using NativePool<int> pool = new();\nPooled<int> lease = pool.Rent(4, 0);\nif (lease is { } t6 && c) {\nif (lease is { } t7) {\nif (lease is { } t8 && c) {\n} else {\nt6.Dispose();\nlease = pool.Rent(8, 0);\n}\n_ = t7.Length;\n}\nt6.Dispose();\n}")]
    [InlineData("FirstNameDisposedAfterSecondName", "report NAM1022@7", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = pool.RentTransferable(1, 1);\nif (held is { } t1) {\nif (held is { } t2 && c) {\nheld = null;\nt2.Dispose();\nt1.Dispose();\n}\n}")]
    [InlineData("LoopReadsThenEmpties", "report NAM1025", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = pool.RentTransferable(1, 1);\nif (held is { } t1) {\nif (held is { } t2) {\n_ = held?.Length;\n}\n}\nwhile (n-- > 0) {\n_ = held?.Length;\nheld = null;\n}")]
    [InlineData("StoredVarPatternName", "report NAM1022@5", "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = pool.RentTransferable(1, 1);\nbool m = held is var t;\nheld?.Dispose();\n_ = t?.Length;")]
    public async Task RowMatchesExpectation(string name, string expectation, string body)
    {
        ArgumentNullException.ThrowIfNull(expectation);
        ArgumentNullException.ThrowIfNull(body);
        (Diagnostic? error, ImmutableArray<Diagnostic> diagnostics) = await AnalyzeRowAsync(body).ConfigureAwait(true);
        string[] found = error is not null
            ? ["does not compile: " + error]
            : [.. diagnostics
                .OrderBy(static diagnostic => diagnostic.Location.SourceSpan.Start)
                .Select(static diagnostic => $"{diagnostic.Id}@{diagnostic.Location.GetLineSpan().StartLinePosition.Line}")];
        string[] rule = expectation.Split(' ', 2);
        bool ok = error is null && rule[0] switch
        {
            "silent" => found.Length == 0,
            "report" => rule[1].Split('|').Any(want => found.Any(f => string.Equals(f, want, StringComparison.Ordinal) || f.StartsWith(want + "@", StringComparison.Ordinal))),
            "atmost" => found.GroupBy(static f => f, StringComparer.Ordinal).All(group => group.Count() <= rule[1].Split(' ').Count(want => string.Equals(want, group.Key, StringComparison.Ordinal))),
            _ => throw new InvalidDataException(expectation),
        };
        Assert.True(ok, $"{name}: expected {expectation}; reported {(found.Length == 0 ? "nothing" : string.Join(' ', found))}");
    }

    [Fact]
    public async Task TheReportNamesThePatternsName()
    {
        const string body = "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = pool.RentTransferable(1, 1);\nif (held is { } taken) {\nheld = null;\n_ = taken.Length; }";
        (Diagnostic? error, ImmutableArray<Diagnostic> diagnostics) = await AnalyzeRowAsync(body).ConfigureAwait(true);
        Assert.Null(error);
        string messages = string.Join('\n', diagnostics.Select(static diagnostic => diagnostic.GetMessage(CultureInfo.InvariantCulture)));
        Assert.Contains("'taken'", messages, StringComparison.Ordinal);
        Assert.DoesNotContain("'held'", messages, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheReportNamesTheVariableAfterTheIf()
    {
        const string body = "using NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? held = pool.RentTransferable(1, 1);\nif (held is { } t) { _ = t.Length; }\nheld = null;";
        (Diagnostic? error, ImmutableArray<Diagnostic> diagnostics) = await AnalyzeRowAsync(body).ConfigureAwait(true);
        Assert.Null(error);
        string messages = string.Join('\n', diagnostics.Select(static diagnostic => diagnostic.GetMessage(CultureInfo.InvariantCulture)));
        Assert.Contains("'held'", messages, StringComparison.Ordinal);
        Assert.DoesNotContain("'t'", messages, StringComparison.Ordinal);
    }

    private static async Task<(Diagnostic? Error, ImmutableArray<Diagnostic> Diagnostics)> AnalyzeRowAsync(string body)
    {
        string source = body.Contains("class ", StringComparison.Ordinal)
            ? Usings + "\n" + body
            : Usings + " static class Sample { static void Run(bool c, int n) {\n" + body + "\n} }";
        CSharpCompilation compilation = CSharpCompilation.Create(
            "row",
            [CSharpSyntaxTree.ParseText(source)],
            References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        Diagnostic? error = compilation.GetDiagnostics().FirstOrDefault(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        if (error is not null)
        {
            return (error, []);
        }

        ImmutableArray<Diagnostic> diagnostics = await compilation.WithAnalyzers(Analyzers).GetAnalyzerDiagnosticsAsync().ConfigureAwait(true);
        return (null, [.. diagnostics.Where(static diagnostic => diagnostic.Severity >= DiagnosticSeverity.Warning)]);
    }

    private static ImmutableArray<DiagnosticAnalyzer> LoadAnalyzers()
    {
        Assembly assembly = typeof(NativeAllocationAnalyzer).Assembly;
        Type?[] types;
        try
        {
            types = assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException partial)
        {
            types = partial.Types;
        }

        return [.. types
            .Where(static type => type is { IsAbstract: false } && typeof(DiagnosticAnalyzer).IsAssignableFrom(type))
            .Select(static type => (DiagnosticAnalyzer)Activator.CreateInstance(type!)!)];
    }

    private static MetadataReference[] LoadReferences()
    {
        string trustedPlatformAssemblies = (string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!;
        return [.. trustedPlatformAssemblies
            .Split(Path.PathSeparator)
            .Where(static path => !path.Contains("CodeAnalysis", StringComparison.Ordinal))
            .Append(typeof(NativePool<>).Assembly.Location)
            .Select(static path => MetadataReference.CreateFromFile(path))];
    }
}
