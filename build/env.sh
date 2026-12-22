# source build/env.sh — the environment of a build in this repository: the shared one of the core, tools/fw/env.sh (the layers under lib/ and their variables).
#
# The core is the submodule lib/fsharp-wasm-core, or the checkout FSHARP_WASM_CORE_DIR names (CI checks it out next to the repository):
#   git submodule update --init            # the layers this repository stands on, under lib/
source "${FSHARP_WASM_CORE_DIR:-$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)/lib/fsharp-wasm-core}/tools/fw/env.sh"
