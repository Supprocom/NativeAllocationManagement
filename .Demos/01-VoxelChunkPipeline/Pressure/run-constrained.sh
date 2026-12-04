#!/usr/bin/env bash
# Docker pressure matrix for the voxel pipeline demo. Options are --kebab-case versions of the
# variables below, plus --setup-only, --skip-build, --skip-image-build, --enforce, --validate-timeouts-only.
set -euo pipefail
here=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
repo='' image='' output='' compilation_output=''
profiles=50,100,200,500,1000,10000 cap_bytes=268435456 deadline_ms=6000 retention=20
inactivity=120 absolute=0 compilation_timeout=120 compilation_pairs=6 samples=6 gc_percent=90
validate_only=0 setup_only=0 skip_build=0 skip_image=0 enforce=0
longest_operation=60 # seconds; the harness bounds every internal operation by this

die() { echo "$*" >&2; exit 1; }

while [ $# -gt 0 ]; do
  case $1 in
    --repo-root) repo=$2; shift ;;
    --image) image=$2; shift ;;
    --output-path) output=$2; shift ;;
    --compilation-output-path) compilation_output=$2; shift ;;
    --profiles) profiles=$2; shift ;;
    --cap-bytes) cap_bytes=$2; shift ;;
    --deadline-milliseconds) deadline_ms=$2; shift ;;
    --retention-depth) retention=$2; shift ;;
    --inactivity-timeout-seconds) inactivity=$2; shift ;;
    --absolute-fail-safe-timeout-seconds) absolute=$2; shift ;;
    --compilation-timeout-seconds) compilation_timeout=$2; shift ;;
    --compilation-pairs) compilation_pairs=$2; shift ;;
    --samples-per-profile) samples=$2; shift ;;
    --gc-heap-hard-limit-percent) gc_percent=$2; shift ;;
    --validate-timeouts-only) validate_only=1 ;;
    --setup-only) setup_only=1 ;;
    --skip-build) skip_build=1 ;;
    --skip-image-build) skip_image=1 ;;
    --enforce) enforce=1 ;;
    *) die "Unknown option: $1" ;;
  esac
  shift
done

# int VALUE DIGITS: a decimal integer of at most DIGITS digits (9 fits an int, 18 a long).
int() { [[ $1 =~ ^[0-9]{1,$2}$ ]] || die "Not an integer: $1"; }
for value in "$deadline_ms" "$retention" "$inactivity" "$compilation_timeout" "$compilation_pairs" "$samples" "$gc_percent"; do int "$value" 9; done
int "$cap_bytes" 18; int "$absolute" 18
even() { [ "$1" -gt 0 ] && [ $(($1 % 2)) -eq 0 ]; }
even "$compilation_pairs" || die "The compilation pair count must be positive and even."
even "$samples" || die "The sample count must be positive and even."
pairs=0 count=0
IFS=, read -ra items <<<"$profiles"
for item in "${items[@]}"; do
  item=${item//[[:space:]]/}
  [ -n "$item" ] || continue
  int "$item" 9
  count=$((count + 1))
  pairs=$((pairs + $( [ "$item" -eq 10000 ] && echo 6 || echo "$samples")))
done
[ "$count" -gt 0 ] || die "At least one pressure profile is required."
# Per pair: 4 warm-up, 6 preparation and 1 measured pass for each of two implementations; verification adds 2*(4+2).
minimum=$(((pairs * 22 + 12) * longest_operation + 300))
[ "$inactivity" -gt "$longest_operation" ] || die "The inactivity timeout must exceed the 60-second internal operation bound."
if [ "$absolute" -eq 0 ]; then absolute=$minimum
elif [ "$absolute" -lt "$minimum" ]; then die "The absolute fail-safe is below the derived minimum of $minimum seconds."; fi
if [ $validate_only -eq 1 ]; then
  printf '{"InactivityTimeoutSeconds":%s,"LongestHarnessOperationSeconds":%s,"AbsoluteFailSafeTimeoutSeconds":%s,"MinimumAbsoluteFailSafeTimeoutSeconds":%s,"Valid":true}\n' \
    "$inactivity" "$longest_operation" "$absolute" "$minimum"
  exit 0
fi

repo=$(cd "${repo:-$here/../../..}" && pwd)
commit=$(git -C "$repo" rev-parse HEAD)
short=${commit:0:12}
image=${image:-nam-voxel-pressure:$short}
output=${output:-$repo/artifacts/voxel-pressure-$short.json}
compilation_output=${compilation_output:-$repo/artifacts/voxel-compilation-$short.json}

# bounded SECONDS COMMAND...: stdout on success (a warning on stderr is not a value); both streams and a failure on
# error or timeout.
bounded() {
  local seconds=$1 result err; shift
  err=$(mktemp)
  result=$(timeout -k 5 "$seconds" "$@" 2>"$err") || { echo "$* failed or exceeded ${seconds}s." >&2; echo "$result" >&2; cat "$err" >&2; rm -f "$err"; exit 1; }
  rm -f "$err"
  printf '%s\n' "$result"
}

cpus=$(bounded 30 docker info --format '{{.NCPU}}')
[ "$cpus" -ge 2 ] || die "The matrix requires at least two Docker-visible CPUs."
cpuset=0-$((cpus - 1))

harness=$repo/Harness/bin/Release/net10.0/VoxelChunkPipeline.Harness.dll
if [ $skip_build -eq 0 ]; then
  for project in SharedContract/SharedContract Supprocom.NativeAllocationManagement/Supprocom.NativeAllocationManagement \
      Supprocom.NativeAllocationManagement.Analyzers/Supprocom.NativeAllocationManagement.Analyzers Harness/Harness; do
    bounded 60 dotnet build "$repo/$project.csproj" -c Release --no-restore >/dev/null
  done
fi
bounded "$compilation_timeout" dotnet "$harness" --compile-gate --repo "$repo" --output "$compilation_output" \
  --warmup-pairs 1 --pairs "$compilation_pairs" --compile-timeout-ms 30000
if [ $skip_build -eq 0 ]; then
  for project in SafeCSharp/SafeCSharp NAM/NAM; do
    bounded 60 dotnet publish "$repo/$project.csproj" -c Release -r linux-x64 --self-contained false >/dev/null
  done
fi

# Every shipped binary's ProductVersion (the informational version, a NUL-terminated UTF-8 string in its
# metadata) must end in +HEAD. Another string ending in +HEAD would also pass: nothing else embeds one.
for binary in Harness/bin/Release/net10.0/VoxelChunkPipeline.Harness.dll \
    SafeCSharp/bin/Release/net10.0/linux-x64/publish/VoxelChunkPipeline.SafeCSharp.dll \
    SafeCSharp/bin/Release/net10.0/linux-x64/publish/VoxelChunkPipeline.SharedContract.dll \
    NAM/bin/Release/net10.0/linux-x64/publish/VoxelChunkPipeline.NAM.dll \
    NAM/bin/Release/net10.0/linux-x64/publish/VoxelChunkPipeline.SharedContract.dll \
    NAM/bin/Release/net10.0/linux-x64/publish/Supprocom.NativeAllocationManagement.dll; do
  [ -f "$repo/$binary" ] || die "The required binary $binary does not exist."
  [ "$(tr '\0' '\n' <"$repo/$binary" | grep -ac "+$commit\$")" -gt 0 ] || die "The binary $binary does not match HEAD $commit."
done

if [ $skip_image -eq 0 ]; then bounded 180 docker build --file "$here/Dockerfile" --tag "$image" "$here" >/dev/null; fi
if [ $setup_only -eq 1 ]; then
  echo "Setup completed for image $image. Run the matrix with --skip-build --skip-image-build."
  exit 0
fi

activity=$output.activity
args=("$harness" --pressure-matrix --repo "$repo" --image "$image" --output "$output" --activity "$activity"
  --profiles "$profiles" --safe-cpuset "$cpuset" --nam-cpuset "$cpuset" --cap-bytes "$cap_bytes"
  --deadline-ms "$deadline_ms" --retention "$retention" --progress-every 4 --seed 17 --pids-limit 128
  --samples-per-profile "$samples" --inactivity-timeout-seconds "$inactivity"
  --absolute-fail-safe-timeout-seconds "$absolute" --gc-hard-limit-percent "$gc_percent")
[ $enforce -eq 1 ] && args+=(--enforce)

# Watchdog: stop the harness after $inactivity seconds without a checkpoint or activity write, or after $absolute seconds.
mkdir -p "$(dirname "$output")"
rm -f "$activity"
out=$(mktemp) err=$(mktemp)
started=$(date +%s) quiet_since=$SECONDS begin=$SECONDS latest=0 reason=
set -m # the harness gets its own process group, so a timeout stops all of its children
dotnet "${args[@]}" </dev/null >"$out" 2>"$err" &
pid=$!
while kill -0 "$pid" 2>/dev/null; do
  for file in "$output" "$activity"; do
    if [ -e "$file" ]; then
      written=$(stat -c %Y "$file")
      if [ "$written" -ge "$started" ] && [ "$written" -gt "$latest" ]; then latest=$written quiet_since=$SECONDS; fi
    fi
  done
  if [ $((SECONDS - quiet_since)) -gt "$inactivity" ]; then reason=InactivityTimeout; break; fi
  if [ $((SECONDS - begin)) -gt "$absolute" ]; then reason=AbsoluteFailSafeTimeout; break; fi
  sleep 1
done
if [ -n "$reason" ]; then
  kill -KILL -- "-$pid" 2>/dev/null || true
  wait "$pid" 2>/dev/null || true
  cp "$out" "$output.timeout.stdout.log"; cp "$err" "$output.timeout.stderr.log"
  hash=null
  if [ -f "$output" ] && [ "$(stat -c %Y "$output")" -ge "$started" ]; then hash=\"$(sha256sum "$output" | cut -d' ' -f1)\"; fi
  printf '{"Reason":"%s","InactivityTimeoutSeconds":%s,"AbsoluteFailSafeTimeoutSeconds":%s,"ElapsedSeconds":%s,"StandardOutput":"%s","StandardError":"%s","LatestCheckpointSha256":%s}\n' \
    "$reason" "$inactivity" "$absolute" $((SECONDS - begin)) "$output.timeout.stdout.log" "$output.timeout.stderr.log" "$hash" >"$output.timeout.json.tmp"
  mv "$output.timeout.json.tmp" "$output.timeout.json" # readers never see a partial record
  rm -f "$activity"
  die "dotnet stopped at $reason. Timeout evidence is $output.timeout.json. The checkpoint was not changed."
fi
status=0
wait "$pid" || status=$?
rm -f "$activity"
[ "$status" -eq 0 ] || { echo "The harness exited $status." >&2; cat "$out" "$err" >&2; exit 1; }
cat "$out"
