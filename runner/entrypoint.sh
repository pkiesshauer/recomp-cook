#!/usr/bin/env bash
# Container entrypoint used by Recomp Cook for every recipe.
set -Eeuo pipefail

echo "==> Runner: recipe ${RECIPE_ID:-?} ${RECIPE_VERSION:-?} on $(uname -m), ${JOBS:-$(nproc)} CPU threads"

# Tolerate Windows line endings in scripts.
sed 's/\r$//' /recomp/lib.sh > /tmp/recomp-lib.sh
sed 's/\r$//' /recipe/build.sh > /tmp/recipe-build.sh
export RECOMP_LIB=/tmp/recomp-lib.sh

mkdir -p /work
if [[ "${CLEAN_BUILD:-false}" == "true" ]]; then
    echo "--> Clean build: clearing cached files"
    find /work -mindepth 1 -delete
fi

cd /work
if [[ "${RECOMP_WATCH:-}" != 1 ]]; then
    exec bash /tmp/recipe-build.sh
fi

# The app holds our input open. When it closes (the app was ended, or crashed), stop:
# this script is the container's first process, so everything else ends with it.
trap 'echo "##error The app closed, so the build was stopped."; exit 143' TERM
exec 3<&0
bash /tmp/recipe-build.sh </dev/null 3<&- &
build=$!
( cat <&3 >/dev/null; kill -TERM $$ ) &
exec 3<&-
code=0
wait "$build" || code=$?
exit "$code"
