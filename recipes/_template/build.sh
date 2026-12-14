#!/usr/bin/env bash
source "$RECOMP_LIB"
TOTAL=5

step 1 $TOTAL "Downloading the project source"
fetch_source                       # -> $SRC at the pinned commit (or REPO_REF)

step 2 $TOTAL "Preparing your game file"
GAME="$(input_path game)"
info "Game version: $(input_variant game)"
cp "$GAME" "$SRC/baserom.z64"      # TODO: put it where the project expects it

step 3 $TOTAL "Recompiling the game code"
# TODO: run the project's recompile step, e.g.
# (cd "$SRC" && ./tools/recompiler config.toml)

step 4 $TOTAL "Compiling the PC version"
# TODO: adjust to the project's build system (llvm-mingw makes Windows programs)
cmake -S "$SRC" -B "$WORK/build" -G Ninja -DCMAKE_BUILD_TYPE="${BUILD_TYPE^}"
cmake --build "$WORK/build" -j "$JOBS"

step 5 $TOTAL "Copying the result to your output folder"
publish "$WORK/build/MyGame.exe"   # TODO: plus any DLLs/assets the game needs
done_ok
