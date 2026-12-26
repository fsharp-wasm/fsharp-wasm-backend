#!/usr/bin/env bash
# pack.sh — NuGet packages of the portable server layer (every project of src/ that says IsPackable): dist/nupkg/<PackageId>.<version>.nupkg
#
#   bash build/pack.sh [version] [--pinned]    # default version: 0.1.0-preview (Directory.Build.props)
#
# The packages name fsharp-wasm-core at one version, FwVersion: a release packs at its own version (a release of the core comes first), --pinned leaves FwVersion at what Directory.Build.targets names,
# and an environment that sets FwVersion (tools/fw/latest.sh of the core) wins over both.  Nothing is published by this script.
set -euo pipefail
# The libraries ask for the lowest FSharp.Core they work with, not the one of the SDK that packs them (as in the other layers).
FSCORE=(-p:FSharpCoreImplicitPackageVersion=10.0.100)
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
OUT="$ROOT/dist/nupkg"
VERSION="${1:-0.1.0-preview}"
FW=()
[[ -n "${FwVersion:-}" || "${2:-}" == --pinned || $# -eq 0 ]] || FW=("-p:FwVersion=$VERSION")
rm -rf "$OUT"; mkdir -p "$OUT"
for proj in $(grep -l '<IsPackable>true' "$ROOT"/src/*/*.fsproj | sort); do
  dotnet pack "$proj" -c Release -p:Version="$VERSION" "${FW[@]}" "${FSCORE[@]}" -o "$OUT" --nologo -v q
done
ls -1 "$OUT"
