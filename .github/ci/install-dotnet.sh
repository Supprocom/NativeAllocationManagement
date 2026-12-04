#!/usr/bin/env bash
# Installs the exact pinned SDK into a new isolated root after verifying its official SHA-512.
# Usage: install-dotnet.sh RID EVIDENCE_ROOT TOOL_ROOT   (GITHUB_ENV/GITHUB_PATH are written when set)
set -euo pipefail
rid=$1 ev=$2 tools=$3
version=10.0.403
if command -v cygpath >/dev/null; then ev=$(cygpath -u "$ev") tools=$(cygpath -u "$tools"); fi
case $rid in
  linux-x64) sha=b7b3d8461cf98b07d2552ce9199702fa3ad010ac2671a5f8cd5136f7534e50f6855ba7bbb02b11494563f1d04156276a31cda1103b900e5eecd0d9473dc7b9c5 ;;
  linux-arm64) sha=0966aa2b70f4677b8319be9df447a78a0dcd6164836425b55a68fd714f4023feb87b4cac21b9a996b79472ad54487cd0adcd2a9dfd570e2b2a1d26423a2baa9b ;;
  win-x64) sha=7a114c318fa7f1d9822991b534b2814d0e78386ceda816b371f5141acefe741d87ccb606ede06cadac8f9ac5070e32b708a67bbd1619ff5e5a7858a27874ef48 ;;
  win-arm64) sha=f78ecd8b48e24fd72ee604687b75f1bbb81505e8343f7d52e4baf9ea32372557eb30e88facaaad195bf2646fcce117fd941e49da0d5bdee1d60d63d836968429 ;;
  *) echo "Unknown RID: $rid" >&2; exit 1 ;;
esac
# The SDK must run on its native OS and architecture, never under emulation. On Windows the registry
# names the machine's architecture even to an emulated process.
if command -v cygpath >/dev/null; then
  os=win arch=$(tr -d '\0' <'/proc/registry/HKEY_LOCAL_MACHINE/SYSTEM/CurrentControlSet/Control/Session Manager/Environment/PROCESSOR_ARCHITECTURE')
else os=linux arch=$(uname -m); fi
case $arch in AMD64 | x86_64) arch=x64 ;; ARM64 | aarch64) arch=arm64 ;; esac
[ "$os-$arch" = "$rid" ] || { echo "The requested SDK must execute on its native OS and architecture, not $os-$arch." >&2; exit 1; }
ext=tar.gz; [ "${rid#win-}" = "$rid" ] || ext=zip
archive=$ev/tools/dotnet-sdk-$version-$rid.$ext
if [ -e "$tools" ] || [ -e "$archive" ]; then echo "The SDK root and archive must be new." >&2; exit 1; fi
mkdir -p "$ev/tools" "$tools"
curl -fsSL --retry 3 -o "$archive" "https://builds.dotnet.microsoft.com/dotnet/Sdk/$version/${archive##*/}"
echo "$sha  $archive" | sha512sum -c - || { echo "SDK archive differs from its pinned official SHA-512." >&2; exit 1; }
if [ "$ext" = zip ]; then # bsdtar ships with Windows and reads zip; Git's GNU tar does not
  "$(cygpath -u "$SYSTEMROOT")/System32/tar.exe" -xf "$(cygpath -w "$archive")" -C "$(cygpath -w "$tools")"
else
  tar -xzf "$archive" -C "$tools"
fi
native=$tools; if command -v cygpath >/dev/null; then native=$(cygpath -w "$tools"); fi
if [ -n "${GITHUB_ENV:-}" ]; then
  printf 'DOTNET_ROOT=%s\nDOTNET_MULTILEVEL_LOOKUP=0\nDOTNET_CLI_UI_LANGUAGE=en-US\n' "$native" >>"$GITHUB_ENV"
  echo "$native" >>"$GITHUB_PATH"
fi
"$tools/dotnet" --version
