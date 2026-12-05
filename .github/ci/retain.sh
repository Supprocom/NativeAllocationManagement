#!/usr/bin/env bash
# Bundles the evidence and the exact source into one tar.gz; tar keeps hidden files, modes and runtime FIFOs.
# Usage: retain.sh RID EVIDENCE_ROOT UPLOAD_ROOT COMMIT
set -euo pipefail
rid=$1 ev=$2 upload=$3 commit=$4
die() { echo "$*" >&2; exit 1; }
if command -v cygpath >/dev/null; then ev=$(cygpath -u "$ev") upload=$(cygpath -u "$upload"); fi
ev=$(realpath -m "$ev") upload=$(realpath -m "$upload") src=$(pwd -P)
for path in "$ev" "$upload"; do
  case ${path,,}/ in "${src,,}"/*) die "Generated retention payloads must stay outside the source checkout." ;; esac
done
case ${upload,,}/ in "${ev,,}"/*) die "Upload must use a new directory outside the evidence." ;; esac
[ ! -e "$upload" ] || die "Upload must use a new directory outside the evidence."
[ "$(git rev-parse HEAD)" = "$commit" ] || die "Retention source does not equal the requested commit."
mkdir -p "$ev"
if [ -e "$ev/retention-source.tar.gz" ] || [ -e "$ev/MANIFEST.sha256" ]; then die "Existing retention output must not be overwritten."; fi
# Only a killed .NET process's debugger FIFOs and diagnostics socket, directly under tmp/, may be special,
# and only once that process has exited. Links and every other special file fail.
specials=$(find "$ev" ! -type f ! -type d)
while IFS= read -r entry; do
  [ -n "$entry" ] || continue
  relative=${entry#"$ev"/}
  if [ ! -L "$entry" ] && { { [[ $relative =~ ^tmp/clr-debug-pipe-([1-9][0-9]*)-[0-9]+-(in|out)$ ]] && [ -p "$entry" ]; } ||
    { [[ $relative =~ ^tmp/dotnet-diagnostic-([1-9][0-9]*)-[0-9]+-socket$ ]] && [ -S "$entry" ]; }; }; then
    ! kill -0 "${BASH_REMATCH[1]}" 2>/dev/null || die "A runtime endpoint still has an active process: $relative"
  else
    die "Unexpected special or linked evidence entry: $relative"
  fi
done <<<"$specials"
git archive --format=tar.gz --output="$ev/retention-source.tar.gz" "$commit"
git status --porcelain >"$ev/retention-source-status.txt"
# Regular files only: hashing a runtime pipe left by a killed process would block.
# GNU sha256sum on Windows defaults to binary mode ("hash *path"); the manifest uses the text form everywhere.
(cd "$ev" && find . -type f -print0 | sort -z | xargs -0 -r sha256sum | sed 's/^\([0-9a-f]\{64\}\) \*/\1  /') >"$ev.manifest"
mv "$ev.manifest" "$ev/MANIFEST.sha256"
mkdir -p "$upload"
tar --warning=no-file-ignored -czf "$upload/nam-$rid.tar.gz" -C "$ev" . # skips the dead sockets checked above
(cd "$upload" && sha256sum "nam-$rid.tar.gz" | sed 's/^\([0-9a-f]\{64\}\) \*/\1  /' | tee bundle.sha256)
