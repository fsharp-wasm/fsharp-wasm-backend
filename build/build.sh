#!/usr/bin/env bash
# build.sh — compile a demo of this repository to WebAssembly GC:  dist/<Name>.wasm
#
#   bash build/build.sh [--module server|canvas|api|api-web|probe] [--out dist]
#
#   server (default)  demos/ghost-todo         -> GhostTodo.wasm        the Ghost Todo, run by a host (fsharp-wasm-edge).  Its strings cross the host boundary in the
#                     Exports ABI (WASMGC_STRING_ABI=exports): the module imports no `wasm:js-string`, so it also runs where a module is precompiled
#                     without the JS String Builtins (Cloudflare Workers, Vercel Edge).
#   canvas            demos/ghost-todo-canvas -> GhostTodoCanvas.wasm   the client with widgets on a canvas, run by a browser (runtime/boot.js, which compiles it with
#                     the JS String Builtins).  Its glue is the npm package @fsharp-wasm/runtime (`npm install` once).
#   api               demos/api-todo/server     -> ApiTodo.wasm         a typed API (FSharp.Wasm.Api) on a host, Exports ABI as above.
#   probe             demos/probe               -> Probe.wasm           outbound requests and random bytes, for the checks of a host.  Exports ABI.
#   api-web           demos/api-todo/web        -> dist/api-web/        its page in a browser.  Both need FSharp.Wasm.Api, which no release has yet: eval "$(bash ../fsharp-wasm-core/tools/fw/latest.sh --export)"
# The compiler is the .NET tool of .config/dotnet-tools.json (FSharp.Wasm.Cli, command `fsharp-wasm`), restored here; FW_WASM names another (tools/fw/latest.sh sets it for a checkout of the compiler).
# `wasm-tools` must be on the PATH.
set -euo pipefail

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
OUT="$ROOT/dist"
MODULE=server
HOSTED=
PAGE=
while [[ $# -gt 0 ]]; do
  case $1 in
    --out) mkdir -p "$2"; OUT="$(cd "$2" && pwd)"; shift 2 ;;
    --module) MODULE="$2"; shift 2 ;;
    *) echo "unknown argument: $1" >&2; exit 1 ;;
  esac
done
case $MODULE in
  server)  PROJECT="$ROOT/demos/ghost-todo";        NAME=GhostTodo;       HOSTED=1 ;;
  canvas)  PROJECT="$ROOT/demos/ghost-todo-canvas"; NAME=GhostTodoCanvas; PAGE=canvas ;;
  api)     PROJECT="$ROOT/demos/api-todo/server";   NAME=ApiTodo;         HOSTED=1 ;;
  api-web) PROJECT="$ROOT/demos/api-todo/web";      NAME=ApiTodoWeb;      PAGE=api-web ;;
  probe)   PROJECT="$ROOT/demos/probe";             NAME=Probe;           HOSTED=1 ;;
  *) echo "unknown module: $MODULE (server, canvas, api, api-web or probe)" >&2; exit 1 ;;
esac
[[ -z "${HOSTED:-}" ]] || export WASMGC_STRING_ABI=exports
command -v wasm-tools >/dev/null || { echo "wasm-tools not found (cargo install wasm-tools)" >&2; exit 1; }

WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT
cd "$ROOT"
dotnet tool restore > /dev/null
# the compiler wants the reference assemblies of the project references on disk
dotnet build "$PROJECT" -c Release --nologo -v q > /dev/null
${FW_WASM:-dotnet fsharp-wasm} "$PROJECT" --outDir "$WORK" --noCache
wasm-tools validate "$WORK/$NAME.wasm" --features all
if [[ -n $HOSTED ]]; then
  if wasm-tools print "$WORK/$NAME.wasm" | grep -q 'import "wasm:js-string"'; then
    echo "$NAME.wasm imports wasm:js-string: the compiler did not take WASMGC_STRING_ABI=exports (revision 73131d3 or later needed)" >&2
    exit 1
  fi
  ABI="string ABI: exports"
else
  ABI="string ABI: JS String Builtins"
fi
mkdir -p "$OUT"
cp "$WORK/$NAME.wasm" "$OUT/$NAME.wasm"
echo "built: $OUT/$NAME.wasm ($(wc -c < "$OUT/$NAME.wasm") bytes, $ABI)"
if [[ -n $PAGE ]]; then
  # the page and what it loads, as one directory that any static host can serve (and the host of fsharp-wasm-edge packs): index.html, the module, runtime/*.js
  HTML="$PROJECT/web/index.html"; [[ -f $HTML ]] || HTML="$PROJECT/index.html"
  PAGE="$OUT/$PAGE"
  rm -rf "$PAGE" && mkdir -p "$PAGE/runtime"
  cp "$HTML" "$PAGE/index.html"
  cp "$OUT/$NAME.wasm" "$PAGE/$NAME.wasm"
  [[ -d "$ROOT/node_modules/@fsharp-wasm/runtime/runtime" ]] || { echo "the glue is missing: run `npm install` once" >&2; exit 1; }
  cp "$ROOT"/node_modules/@fsharp-wasm/runtime/runtime/*.js "$PAGE/runtime/"
  echo "page:  $PAGE ($(ls "$PAGE/runtime" | wc -l) runtime modules)"
fi
