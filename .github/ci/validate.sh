#!/usr/bin/env bash
# Validates one exact commit on one native RID from the checkout root. Evidence stays outside the checkout.
# Usage: validate.sh RID EVIDENCE_ROOT COMMIT
set -euo pipefail
rid=$1 ev=$2 commit=$3
if command -v cygpath >/dev/null; then ev=$(cygpath -u "$ev"); fi
ev=$(realpath -m "$ev") src=$(pwd -P)
case ${ev,,}/ in "${src,,}"/*) echo "Evidence must be outside the exact source checkout." >&2; exit 1 ;; esac
mkdir -p "$ev"/{logs,trx,tmp,build,cli-home,restore-cache}

export DOTNET_CLI_HOME=$ev/cli-home DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1
export DOTNET_GENERATE_ASPNET_CERTIFICATE=false DOTNET_CLI_USE_MSBUILD_SERVER=0 MSBUILDDISABLENODEREUSE=1
export UseSharedCompilation=false ContinuousIntegrationBuild=true UseArtifactsOutput=true ArtifactsPath=$ev/build
export NUGET_PACKAGES=$ev/restore-cache NAM_RUN_VOXEL_DEMO=1 NAM_RETAIN_PACKAGE_EVIDENCE=1 NAM_EVIDENCE_ROOT=$ev
export TMPDIR=$ev/tmp TMP=$ev/tmp TEMP=$ev/tmp
# Tests start this bash: on Windows a bare "bash" resolves to System32's WSL launcher before PATH.
export NAM_BASH=$BASH; if command -v cygpath >/dev/null; then NAM_BASH=$(cygpath -w "$BASH"); fi

# A runner or caller must not steer JIT or tiering: the gates set their own.
# Case-insensitive: Windows reads environment names that way.
for name in $(compgen -e | grep -iE '^(DOTNET|COMPlus)_(Tiered|Jit|TC_)' || true); do unset "$name"; done

passed=false
trap 'printf "{\"Passed\":%s,\"RequiredRid\":\"%s\",\"ExactRequestedCommit\":\"%s\"}\n" "$passed" "$rid" "$commit" >"$ev/disposition.json"' EXIT

code=0
# run NAME DEADLINE_SECONDS COMMAND...: retains both streams and the exit code in $ev/logs; sets $code.
run() {
  local name=$1 deadline=$2; shift 2
  code=0
  timeout -k 10 "$deadline" "$@" >"$ev/logs/$name.stdout.log" 2>"$ev/logs/$name.stderr.log" || code=$?
  printf '%s\t%s\t%s\n' "$name" "$code" "$*" >>"$ev/logs/commands.tsv"
  echo "$name: exit $code"
}
fail() { cat "$ev/logs/$1.stdout.log" "$ev/logs/$1.stderr.log"; echo "Required command $1 did not pass." >&2; exit 1; }
must() { run "$@"; [ "$code" -eq 0 ] || fail "$1"; }
# trx_clean TRX [TEST...]: every result passed (none failed, skipped or unexecuted), the counters agree,
# and each named test method ran exactly once.
trx_clean() {
  local trx=$1 results count name; shift
  results=$(grep -o '<UnitTestResult [^>]*' "$trx" || true)
  count=$(grep -c . <<<"$results" || true)
  if [ "$count" -eq 0 ] || [ "$(grep -c 'outcome="Passed"' <<<"$results")" -ne "$count" ] ||
    ! grep -q "<Counters total=\"$count\" executed=\"$count\" passed=\"$count\" failed=\"0\" error=\"0\" timeout=\"0\" aborted=\"0\" inconclusive=\"0\" passedButRunAborted=\"0\" notRunnable=\"0\" notExecuted=\"0\" " "$trx"; then
    echo "TRX outcomes failed reconciliation: $trx" >&2; exit 1
  fi
  for name; do
    [ "$(grep -c "testName=\"[^\"]*\.$name\"" <<<"$results")" -eq 1 ] || { echo "Required test $name did not run exactly once: $trx" >&2; exit 1; }
  done
}

[ "$(git rev-parse HEAD)" = "$commit" ] || { echo "Checkout does not equal the requested commit." >&2; exit 1; }
[ -z "$(git status --porcelain)" ] || { echo "Validation requires a clean source checkout." >&2; exit 1; }
# Every committed input is a plain or executable file whose checkout bytes equal its blob.
tree=$(git ls-tree -r "$commit")
if [ -z "$tree" ] || grep -qEv $'^100(644|755) blob [0-9a-f]{40}\t' <<<"$tree"; then echo "Unsupported committed input identity." >&2; exit 1; fi
[ "$(cut -d' ' -f3 <<<"$tree" | cut -f1)" = "$(cut -f2- <<<"$tree" | git hash-object --no-filters --stdin-paths)" ] ||
  { echo "Checkout bytes differ from the committed blobs." >&2; exit 1; }
git archive --format=tar.gz --output="$ev/source.tar.gz" "$commit"
must dotnet-identity 120 dotnet --info
grep -Eq "^[[:space:]]*RID:[[:space:]]+${rid}[[:space:]]*$" "$ev/logs/dotnet-identity.stdout.log" || { echo "The SDK did not run with RID $rid." >&2; exit 1; }
[ "$(dotnet --version)" = 10.0.403 ] || { echo "Exact SDK 10.0.403 is required." >&2; exit 1; }
# Exactly the canonical runtimes: no other framework or version may be selectable.
frameworks=(Microsoft.NETCore.App Microsoft.AspNetCore.App)
if [ "${rid#win-}" != "$rid" ]; then frameworks+=(Microsoft.WindowsDesktop.App); fi
dotnet --list-runtimes | tee "$ev/runtimes.txt"
[ "$(grep -c . "$ev/runtimes.txt")" -eq "${#frameworks[@]}" ] || { echo "Unexpected framework inventory." >&2; exit 1; }
for framework in "${frameworks[@]}"; do
  [ "$(grep -c "^$framework 10\.0\.14 \[" "$ev/runtimes.txt")" -eq 1 ] || { echo "Missing or noncanonical runtime: $framework" >&2; exit 1; }
done
if [ "${rid#win-}" = "$rid" ]; then
  must linux-native-toolchain 120 clang --version
  cp /etc/os-release "$ev/os-release.txt"
else
  must windows-native-toolchain 120 "/c/Program Files (x86)/Microsoft Visual Studio/Installer/vswhere.exe" -all -products '*' -format json -utf8
fi
cp /proc/cpuinfo "$ev/processor-identity.txt" # Git Bash provides it on Windows too

solution=Supprocom.NativeAllocationManagement.slnx
tests=Supprocom.NativeAllocationManagement.Tests/Supprocom.NativeAllocationManagement.Tests.csproj
must restore 900 dotnet restore $solution --force --no-cache --nologo -v minimal
must solution-build 900 dotnet build $solution -c Release --no-restore --nologo -v minimal --disable-build-servers
must unchanged-format 900 dotnet format whitespace $solution --no-restore --verify-no-changes --verbosity diagnostic

# Alone on the host, before the other test gates: code generation of the unchanged workers under JIT
# instrumentation (diagnosis only, not timing acceptance), then published 0.3.6 against the candidate.
NAM_RUN_JIT_CAPTURE=1 NAM_RUN_PUBLISHED_REGION=1 must host-alone 1800 dotnet test $tests -c Release --no-build --no-restore --nologo -v normal \
  --filter 'FullyQualifiedName~InstrumentedWorkersReconcileOutputAndExit|FullyQualifiedName~PublishedRegionComparisonTests' \
  --logger 'trx;LogFileName=host-alone.trx' --results-directory "$ev/trx" --disable-build-servers
trx_clean "$ev/trx/host-alone.trx" InstrumentedWorkersReconcileOutputAndExit CandidateRegionIsNotMateriallySlowerThanThePublishedRuntime
cat "$ev"/allocator-jit-*/*.jit.log "$ev/logs/host-alone.stdout.log"
must package-consumers 2400 dotnet test $tests -c Release --no-build --no-restore --nologo -v normal \
  --filter FullyQualifiedName~PackageSmokeTests --logger 'trx;LogFileName=package.trx' --results-directory "$ev/trx" --disable-build-servers
trx_clean "$ev/trx/package.trx"
must non-package-tests 1800 dotnet test $tests -c Release --no-build --no-restore --nologo -v normal \
  --filter 'FullyQualifiedName!~PackageSmokeTests&FullyQualifiedName!~PublishedRegionComparisonTests&FullyQualifiedName!~InstrumentedWorkersReconcileOutputAndExit' \
  --logger 'trx;LogFileName=non-package.trx' --results-directory "$ev/trx" --disable-build-servers
trx_clean "$ev/trx/non-package.trx" NativeRegionBeatsOptimizedTypedArrayPools NativeArenaBeatsOptimizedTypedArrayPools \
  WrapperTimeoutValidationRejectsUnsafeBounds WrapperTimeoutValidationReportsPlainErrorsForInvalidPlans RetentionKeepsOnlyDeadRuntimeEndpoints
[ -z "$(git status --porcelain)" ] || { echo "A producer mutated the exact source checkout." >&2; exit 1; }
passed=true
