#!/usr/bin/env bash
# smoke-pack.sh — the packages as an application takes them: a new program that references every package of dist/nupkg, restores them from there and nuget.org, and is compiled to WebAssembly GC.
#
#   bash build/smoke-pack.sh <version> [feed]   # after `bash build/pack.sh <version>`; `wasm-tools` on the PATH; feed: a folder with the packages of the layers below, for a version that nuget.org has not
#
# It checks what the tests of this repository cannot, because they reference the projects: that every dependency of a package is on nuget.org at the version it names, and that the sources under
# fable/ compile as a package.  The compiler is the tool of .config/dotnet-tools.json (FW_WASM names another).  The packages cache is the temporary folder's own, so a package of the same
# version from an earlier run cannot be what is tested.  SMOKE_RESTORE_TRIES (default 1): a release waits for packages that nuget.org does not list yet, 20 seconds a try.
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
VERSION="${1:?usage: smoke-pack.sh <version> [feed]}"
LAYERS="${2:+<add key=\"layers\" value=\"$(cd "$2" && pwd)\"/>}"
shopt -s nullglob
packages=("$ROOT"/dist/nupkg/*."$VERSION".nupkg)
(( ${#packages[@]} )) || { echo "no package of version $VERSION in dist/nupkg: bash build/pack.sh $VERSION" >&2; exit 1; }
DIR="$(mktemp -d)"; trap 'rm -rf "$DIR"' EXIT
# the cache beside the program, not inside: compiler 0.2.3 takes package sources under the project folder for the program's own (MathHelpers_acos "which this program does not compile")
export NUGET_PACKAGES="$DIR/packages"
mkdir "$DIR/app" && cp -r "$ROOT/.config" "$ROOT/global.json" "$DIR/app/"
cd "$DIR/app"
cat > nuget.config <<XML
<configuration><packageSources><clear/><add key="local" value="$ROOT/dist/nupkg"/>$LAYERS<add key="nuget.org" value="https://api.nuget.org/v3/index.json"/></packageSources></configuration>
XML
references=""
for p in "${packages[@]}"; do id="$(basename "$p" ".$VERSION.nupkg")"; references+="    <PackageReference Include=\"$id\" Version=\"[$VERSION]\" />"$'\n'; done
cat > Smoke.fsproj <<XML
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework><LangVersion>preview</LangVersion></PropertyGroup>
  <ItemGroup>
    <Compile Include="Smoke.fs" />
$references  </ItemGroup>
</Project>
XML
printf '[<EntryPoint>]\nlet main _ = 0\n' > Smoke.fs   # the module is named after the last source
for (( try = 1; ; try++ )); do
  dotnet restore --no-http-cache --nologo -v q && break
  (( try < ${SMOKE_RESTORE_TRIES:-1} )) || exit 1
  echo "not restorable yet (try $try of $SMOKE_RESTORE_TRIES)"; sleep 20
done
for p in "${packages[@]}"; do
  id="$(basename "$p" ".$VERSION.nupkg")"
  compgen -G "$NUGET_PACKAGES/${id,,}/${VERSION,,}/fable/*.fsproj" > /dev/null || { echo "$id: no sources under fable/" >&2; exit 1; }
done
dotnet build --no-restore -c Release --nologo -v q
[[ -n "${FW_WASM:-}" ]] || dotnet tool restore > /dev/null
${FW_WASM:-dotnet fsharp-wasm} "$DIR/app" --outDir "$DIR/out" --noCache
wasm-tools validate "$DIR/out/Smoke.wasm" --features all
echo "smoke: ${#packages[@]} packages of $VERSION restore and compile to WebAssembly GC"
