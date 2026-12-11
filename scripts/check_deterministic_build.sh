#!/bin/bash
# DET-BUILD1: build Etch.Plugin (which builds Etch.Worker) from two copies of this tree at two different paths and
# compare the dll hashes. Same source + same arguments must give the same bytes (Deterministic, PathMap, no clock).
# usage: scripts/check_deterministic_build.sh <scratch dir> [extra dotnet build args...]
# env: ALTIUM_SYSTEM (default $HOME/altium-static/26.10.1.5/System); ETCH_SDK_ROOT (else DOTNET_ROOT, else the dotnet
# on PATH): a dotnet root that has the pinned SDK below. The SDK is pinned here, not in a repo global.json (DET-BUILD7):
# the scratch dir gets a global.json with rollForward disable, so both builds use exactly that SDK or none.
# Prints the SDK, one line per dll and a final DET_BUILD rc=<0|1> line; rc 1 = a dll differs between the two builds,
# rc 2 = usage, the pinned SDK is missing (sdk=missing) or a build failed.
set -u
[ $# -ge 1 ] || { echo "usage: $0 <scratch dir> [dotnet args...]"; echo "DET_BUILD rc=2"; exit 2; }
scratch=$1; shift
tree=$(cd "$(dirname "$0")/.." && pwd)
altium=${ALTIUM_SYSTEM:-$HOME/altium-static/26.10.1.5/System}
out=net8.0-windows
pinned_sdk=8.0.424
sdk_root=${ETCH_SDK_ROOT:-${DOTNET_ROOT:-}}
dotnet_exe=dotnet
if [ -n "$sdk_root" ]; then dotnet_exe=$sdk_root/dotnet; export DOTNET_ROOT=$sdk_root; fi
mkdir -p "$scratch" || { echo "DET_BUILD rc=2 scratch=$scratch"; exit 2; }
printf '{"sdk":{"version":"%s","rollForward":"disable"}}\n' "$pinned_sdk" > "$scratch/global.json"
sdk=$(cd "$scratch" && "$dotnet_exe" --version 2>/dev/null)
if [ "$sdk" != "$pinned_sdk" ]; then
  echo "the deterministic build needs .NET SDK $pinned_sdk; $dotnet_exe has: $("$dotnet_exe" --list-sdks 2>/dev/null | cut -d' ' -f1 | tr '\n' ' ')"
  echo "install it and set ETCH_SDK_ROOT to its dotnet root"
  echo "DET_BUILD rc=2 sdk=missing"; exit 2
fi
echo "sdk $sdk $dotnet_exe"
rc=0
for copy in a b-other-path; do
  d=$scratch/$copy
  rm -rf "$d"; mkdir -p "$d"
  rsync -a --exclude=/.git/ --exclude=bin/ --exclude=obj/ "$tree/" "$d/"
  (cd "$scratch" && "$dotnet_exe" build "$d/native/managed-plugin/src/Etch.Plugin/Etch.Plugin.csproj" -c Release -v q -nologo \
    -p:AltiumSystem="$altium" -p:EnableWindowsTargeting=true -p:NuGetAudit=false --ignore-failed-sources \
    -p:EtchBuildCommit=0000000000000000000000000000000000000000 -p:EtchBuildDirty=false -p:EtchBuildKind=unknown \
    "$@") > "$scratch/$copy.log" 2>&1 || { tail -3 "$scratch/$copy.log"; echo "DET_BUILD rc=2 build=$copy"; exit 2; }
done
for dll in Etch.Plugin.dll Etch.Worker.dll; do
  ha=$(shasum -a 256 "$scratch/a/native/managed-plugin/src/Etch.Plugin/bin/Release/$out/$dll" | cut -c1-64)
  hb=$(shasum -a 256 "$scratch/b-other-path/native/managed-plugin/src/Etch.Plugin/bin/Release/$out/$dll" | cut -c1-64)
  if [ "$ha" = "$hb" ]; then echo "same $dll $ha"; else echo "DIFF $dll $ha $hb"; rc=1; fi
done
echo "DET_BUILD rc=$rc"
exit $rc
