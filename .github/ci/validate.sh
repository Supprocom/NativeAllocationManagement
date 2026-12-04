#!/usr/bin/env bash
# Validates one exact commit on one native RID from the checkout root. Evidence stays outside the checkout.
# Usage: validate.sh RID EVIDENCE_ROOT COMMIT
set -euo pipefail
rid=$1 ev=$2 commit=$3
if command -v cygpath >/dev/null; then ev=$(cygpath -u "$ev"); fi
case $ev/ in "$PWD"/*) echo "Evidence must be outside the exact source checkout." >&2; exit 1 ;; esac
mkdir -p "$ev"/{logs,trx,tmp,build,cli-home,restore-cache}

export DOTNET_CLI_HOME=$ev/cli-home DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1
export DOTNET_GENERATE_ASPNET_CERTIFICATE=false DOTNET_CLI_USE_MSBUILD_SERVER=0 MSBUILDDISABLENODEREUSE=1
export UseSharedCompilation=false ContinuousIntegrationBuild=true UseArtifactsOutput=true ArtifactsPath=$ev/build
export NUGET_PACKAGES=$ev/restore-cache NAM_RUN_VOXEL_DEMO=1 NAM_RETAIN_PACKAGE_EVIDENCE=1 NAM_EVIDENCE_ROOT=$ev
export TMPDIR=$ev/tmp TMP=$ev/tmp TEMP=$ev/tmp

# A runner or caller must not steer JIT or tiering: the gates set their own.
for name in $(compgen -e | grep -E '^(DOTNET|COMPlus)_(Tiered|Jit|TC_)' || true); do unset "$name"; done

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
# Every test result must have passed: none failed, skipped or unexecuted.
trx_clean() {
  local results passed
  results=$(grep -o '<UnitTestResult [^>]*' "$1" || true)
  passed=$(grep -c 'outcome="Passed"' <<<"$results" || true)
  if [ "$passed" -eq 0 ] || [ "$passed" -ne "$(grep -c . <<<"$results")" ]; then echo "TRX outcomes failed reconciliation: $1" >&2; exit 1; fi
}

[ "$(git rev-parse HEAD)" = "$commit" ] || { echo "Checkout does not equal the requested commit." >&2; exit 1; }
[ -z "$(git status --porcelain)" ] || { echo "Validation requires a clean source checkout." >&2; exit 1; }
if git ls-files --eol | grep -q 'w/crlf'; then echo "Checkout bytes differ from the LF blobs." >&2; exit 1; fi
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
  cp /proc/cpuinfo "$ev/processor-identity.txt"
  cp /etc/os-release "$ev/os-release.txt"
else
  must windows-native-toolchain 120 "/c/Program Files (x86)/Microsoft Visual Studio/Installer/vswhere.exe" -all -products '*' -format json -utf8
  echo "$PROCESSOR_IDENTIFIER $PROCESSOR_ARCHITECTURE $NUMBER_OF_PROCESSORS" >"$ev/processor-identity.txt"
fi

solution=Supprocom.NativeAllocationManagement.slnx
tests=Supprocom.NativeAllocationManagement.Tests/Supprocom.NativeAllocationManagement.Tests.csproj
must restore 900 dotnet restore $solution --force --no-cache --nologo -v minimal
must solution-build 900 dotnet build $solution -c Release --no-restore --nologo -v minimal --disable-build-servers
must unchanged-format 900 dotnet format whitespace $solution --no-restore --verify-no-changes --verbosity diagnostic

# Code generation of the unchanged workers, for diagnosis only: instrumentation is not timing acceptance.
# A worker below its floor exits 3 and is still captured; the test gates below decide.
worker=$ev/build/bin/Supprocom.NativeAllocationManagement.Performance/release/Supprocom.NativeAllocationManagement.Performance.dll
jit='MeasureRegion MeasureArena MeasureArrayPools ProbeNewLease ProbeNewAccess LeaseInitialized Initialize EnterBorrow Read Reserve'
for tiering in controlled default; do
  for kind in Probe Region Arena; do
    name=jit-$tiering-$kind log=$ev/logs/jit-$tiering-$kind.jit.log
    args=(--allocator-regression-worker --kind "$kind") method=Measure$kind
    if [ "$kind" = Probe ]; then args=(--region-jit-probe) method=NativeRegionJitProbe:ProbeNewLease; fi
    tier=()
    if [ "$tiering" = controlled ]; then tier=(DOTNET_TieredCompilation=0 DOTNET_TieredPGO=0); fi
    run "$name" 120 env "${tier[@]}" DOTNET_JitDisasm="$jit" DOTNET_JitStdOutFile="$log" dotnet "$worker" "${args[@]}"
    stdout=$ev/logs/$name.stdout.log
    if [ "$kind" = Probe ]; then expected=0; [ "$(tr -d '[:space:]' <"$stdout")" = 28 ] || fail "$name"
    elif grep -q '"Passed":true' "$stdout"; then expected=0; else expected=3; fi
    if [ "$code" -ne "$expected" ] || [ -s "$ev/logs/$name.stderr.log" ] || ! grep -q "$method" "$log"; then fail "$name"; fi
    cat "$log"
  done
done

# Published 0.3.5 against the candidate, alone on the host, before the other test gates.
NAM_RUN_PUBLISHED_REGION=1 must published-region 1800 dotnet test $tests -c Release --no-build --no-restore --nologo -v normal \
  --filter FullyQualifiedName~PublishedRegionComparisonTests --logger 'trx;LogFileName=published-region.trx' --results-directory "$ev/trx" --disable-build-servers
trx_clean "$ev/trx/published-region.trx"
cat "$ev/logs/published-region.stdout.log"
must package-consumers 2400 dotnet test $tests -c Release --no-build --no-restore --nologo -v normal \
  --filter FullyQualifiedName~PackageSmokeTests --logger 'trx;LogFileName=package.trx' --results-directory "$ev/trx" --disable-build-servers
trx_clean "$ev/trx/package.trx"
must non-package-tests 1800 dotnet test $tests -c Release --no-build --no-restore --nologo -v normal \
  --filter 'FullyQualifiedName!~PackageSmokeTests&FullyQualifiedName!~PublishedRegionComparisonTests' \
  --logger 'trx;LogFileName=non-package.trx' --results-directory "$ev/trx" --disable-build-servers
trx_clean "$ev/trx/non-package.trx"
[ -z "$(git status --porcelain)" ] || { echo "A producer mutated the exact source checkout." >&2; exit 1; }
passed=true
