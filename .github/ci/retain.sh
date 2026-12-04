#!/usr/bin/env bash
# Bundles the evidence and the exact source into one tar.gz; tar keeps hidden files, modes and runtime FIFOs.
# Usage: retain.sh RID EVIDENCE_ROOT UPLOAD_ROOT COMMIT
set -euo pipefail
rid=$1 ev=$2 upload=$3 commit=$4
if command -v cygpath >/dev/null; then ev=$(cygpath -u "$ev") upload=$(cygpath -u "$upload"); fi
case $ev/ in "$PWD"/*) echo "Evidence must stay outside the source checkout." >&2; exit 1 ;; esac
[ "$(git rev-parse HEAD)" = "$commit" ] || { echo "Retention source does not equal the requested commit." >&2; exit 1; }
mkdir -p "$ev" "$upload"
git archive --format=tar.gz --output="$ev/retention-source.tar.gz" "$commit"
git status --porcelain >"$ev/retention-source-status.txt"
if [ -n "$(find "$ev" \( -type l -o ! \( -type f -o -type d -o -type p -o -type s \) \) -print -quit)" ]; then
  echo "Evidence must not contain links or unexpected special files." >&2; exit 1
fi
# Regular files only: hashing a runtime pipe left by a killed process would block.
(cd "$ev" && find . -type f -print0 | sort -z | xargs -0 -r sha256sum) >"$ev.manifest"
mv "$ev.manifest" "$ev/MANIFEST.sha256"
tar -czf "$upload/nam-$rid.tar.gz" -C "$ev" .
(cd "$upload" && sha256sum "nam-$rid.tar.gz" | tee bundle.sha256)
