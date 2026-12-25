# Native release validation

The workflow validates actual Linux/Windows x64/ARM64 processes from one clean,
exact commit. It pins action identities and SDK 10.0.403/runtime 10.0.14.
Official SDK archive SHA-512 identities are checked before a
fresh isolated installation; a runner-global newer runtime cannot be selected.
Tracked LF checkout bytes must equal their Git blobs before any compiler runs.
All root projects use the complete Release analyzer policy; voxel coverage,
both wrapper tests, isolated candidate consumers, rooted trimmed execution and
actual NativeAOT execution are required. No skipped or failed TRX outcome passes.

Before package/runtime test gates, separate controlled and default child processes
capture actual Region/Arena and matched managed code generation, exact output,
worker identity, settings and exits. Instrumented timings are not performance
acceptance. An instrumented worker's floor failure remains exit 3 in its evidence;
the unchanged uninstrumented test floors still determine validation. Captures are
retained and printed in job logs even when a later floor fails.

A generated standalone worker outside the checkout also compares the exact signed
public 0.3.6 runtime with the current runtime, using identical compiled Region
workload/configuration bytes and the existing expert typed-pool reference. Eight
balanced process pairs in each controlled/default mode retain every raw result,
native worker identity, observed exit and whole-child wall time. This one baseline
scenario does not replace original workers or complete the new-feature
performance matrix.

Evidence lives outside the checkout. Each child retains arguments, declared
deadline, actual exit, complete streams and original compiler inputs. Source,
packages, caches, binaries, native runner/toolchain identities and length/SHA-256
manifests are uploaded even when validation fails.
retain.sh bundles the evidence and the exact source into one tar.gz; tar keeps hidden files,
executable modes and runtime FIFOs. Bootstrap failure retention records
missing native disposition/manifest honestly; it does not invent a passing gate.
The manifest and retrieved archive must reconcile completely before acceptance.
Remote-dependent fixtures use a retained per-consumer NuGet.config: NAM maps only
to the exact local candidate, while tooling/runtime prerequisites map to the
official HTTPS feed. Inherited feeds are cleared and no restore-source URL is
passed through filesystem normalization.
Native labels, publishing
success and ordinary JIT builds are not substitutes for native execution.

GitHub artifacts expire after 14 days. Required release evidence must be retrieved,
verified and retained in durable artifact storage before relying on a run. Reports
and references belong in central documentation; binaries do not. These workflow
requirements do not claim that an unexecuted matrix has passed or that NAM is
generally faster than the equivalent managed implementation.

## Scripts

- `install-dotnet.sh RID EVIDENCE_ROOT TOOL_ROOT` installs the exact pinned SDK into a new isolated root after
  verifying its official SHA-512.
- `validate.sh RID EVIDENCE_ROOT COMMIT` validates one exact commit on one native RID from the checkout root.
  Evidence stays outside the checkout.
- `test.sh EVIDENCE_ROOT` runs the tests of a checkout built in Release, at nice 19 and within 30 minutes in all;
  `validate.sh` calls it. The times of each run are in `EVIDENCE_ROOT/logs/test-times.tsv`.
- `retain.sh RID EVIDENCE_ROOT UPLOAD_ROOT COMMIT` bundles the evidence and the exact source into one tar.gz.
- `published-region/` is the standalone worker that compares the published 0.3.6 runtime with the candidate.
  The bounds (median at most 1.10 with tiering off, geometric mean at most 1.25 with default tiering) are checked in
  PublishedRegionComparisonTests.
