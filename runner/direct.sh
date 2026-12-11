#!/usr/bin/env bash
# Runs a recipe's build.sh without Docker, in the bash of the portable Git that Recomp Cook downloads.
# The app sets WORK, OUT, RECIPE, RECOMP_LIB, RECOMP_DIRECT=1, the INPUT_ values and a PATH with only its own tools.

# Wait until the app has tied this process to itself, so that nothing started here can outlive it.
read -r _ || exit 143
set -Eeuo pipefail

echo "==> Runner: recipe ${RECIPE_ID:-?} ${RECIPE_VERSION:-?} on Windows without Docker, $(nproc) CPU threads"

# Recipes call it python3, as on Linux.
python3() { python.exe -X utf8 "$@"; }
export -f python3

mkdir -p "$WORK"
cd "$WORK"
exec bash "$RECIPE/build.sh" </dev/null
