#!/usr/bin/env bash
# Runs the tests of a checkout that is already built in Release, all of them under one time limit.
# Usage: test.sh EVIDENCE_ROOT
# Logs, TRX files and the times of each run are written below EVIDENCE_ROOT.
# Every run is made; the exit code is 1 if any of them or its TRX check failed.
set -euo pipefail
limit=30m # for the three test runs together
self=$(realpath "${BASH_SOURCE[0]}")
ev=$1
if command -v cygpath >/dev/null; then ev=$(cygpath -u "$ev"); fi
ev=$(realpath -m "$ev")
mkdir -p "$ev"/{logs,trx}

# timed NAME START EXIT_CODE: one line of $ev/logs/test-times.tsv; SECONDS counts from START.
timed() { printf '%s\tstart %s\tend %s\t%s s\texit %s\n' "$1" "$2" "$(date -u +%FT%TZ)" "$SECONDS" "$3" | tee -a "$ev/logs/test-times.tsv"; }

# The script restarts itself under the limit.
if [ "${2-}" != --within-limit ]; then
  start=$(date -u +%FT%TZ) SECONDS=0 code=0
  timeout -k 10 "$limit" nice -n 19 "$BASH" "$self" "$ev" --within-limit || code=$?
  timed total "$start" "$code"
  if [ "$code" -eq 124 ] || [ "$code" -eq 137 ]; then echo "The tests did not finish within $limit." >&2; fi
  exit "$code"
fi

cd "${self%/.github/ci/*}"
export NAM_EVIDENCE_ROOT=$ev NAM_RUN_VOXEL_DEMO=1
# Tests start this bash: on Windows a bare "bash" resolves to System32's WSL launcher before PATH.
export NAM_BASH=$BASH; if command -v cygpath >/dev/null; then NAM_BASH=$(cygpath -w "$BASH"); fi
tests=Supprocom.NativeAllocationManagement.Tests/Supprocom.NativeAllocationManagement.Tests.csproj

failed=0
# run NAME TRX FILTER: one test run; both streams are kept in $ev/logs.
run() {
  local name=$1 trx=$2 filter=$3 start code=0
  start=$(date -u +%FT%TZ) SECONDS=0
  echo "$name: started $start"
  dotnet test $tests -c Release --no-build --no-restore --nologo -v normal --filter "$filter" \
    --logger "trx;LogFileName=$trx" --results-directory "$ev/trx" --disable-build-servers \
    >"$ev/logs/$name.stdout.log" 2>"$ev/logs/$name.stderr.log" || code=$?
  printf '%s\t%s\tdotnet test --filter %s\n' "$name" "$code" "$filter" >>"$ev/logs/commands.tsv"
  timed "$name" "$start" "$code"
  if [ "$code" -ne 0 ]; then
    cat "$ev/logs/$name.stdout.log" "$ev/logs/$name.stderr.log"
    echo "Required command $name did not pass." >&2
    failed=1
  fi
}

# trx_clean TRX [TEST...]: every result passed (none failed, skipped or unexecuted), the counters agree,
# and each named test method ran exactly once.
trx_clean() {
  local trx=$1 results count name; shift
  results=$(grep -o '<UnitTestResult [^>]*' "$trx" || true)
  count=$(grep -c . <<<"$results" || true)
  if [ "$count" -eq 0 ] || [ "$(grep -c 'outcome="Passed"' <<<"$results")" -ne "$count" ] ||
    ! grep -q "<Counters total=\"$count\" executed=\"$count\" passed=\"$count\" failed=\"0\" error=\"0\" timeout=\"0\" aborted=\"0\" inconclusive=\"0\" passedButRunAborted=\"0\" notRunnable=\"0\" notExecuted=\"0\" " "$trx"; then
    echo "TRX outcomes failed reconciliation: $trx" >&2; return 1
  fi
  for name; do
    [ "$(grep -c "testName=\"[^\"]*\.$name\"" <<<"$results")" -eq 1 ] || { echo "Required test $name did not run exactly once: $trx" >&2; return 1; }
  done
}

# Alone on the host, before the other test gates: code generation of the unchanged workers under JIT
# instrumentation (diagnosis only, not timing acceptance), then published 0.3.6 against the candidate.
NAM_RUN_JIT_CAPTURE=1 NAM_RUN_PUBLISHED_REGION=1 run host-alone host-alone.trx \
  'FullyQualifiedName~InstrumentedWorkersReconcileOutputAndExit|FullyQualifiedName~PublishedRegionComparisonTests'
trx_clean "$ev/trx/host-alone.trx" InstrumentedWorkersReconcileOutputAndExit CandidateRegionIsNotMateriallySlowerThanThePublishedRuntime || failed=1
cat "$ev"/allocator-jit-*/*.jit.log "$ev/logs/host-alone.stdout.log" || failed=1
run package-consumers package.trx FullyQualifiedName~PackageSmokeTests
trx_clean "$ev/trx/package.trx" || failed=1
run non-package-tests non-package.trx \
  'FullyQualifiedName!~PackageSmokeTests&FullyQualifiedName!~PublishedRegionComparisonTests&FullyQualifiedName!~InstrumentedWorkersReconcileOutputAndExit'
trx_clean "$ev/trx/non-package.trx" NativeRegionBeatsOptimizedTypedArrayPools NativeArenaBeatsOptimizedTypedArrayPools \
  WrapperTimeoutValidationRejectsUnsafeBounds WrapperTimeoutValidationReportsPlainErrorsForInvalidPlans RetentionKeepsOnlyDeadRuntimeEndpoints \
  CanonicalPressureProfilesAddCompleteEqualCycles || failed=1
exit "$failed"
