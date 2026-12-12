#!/usr/bin/env bash
# Recomp Cook runner library.
# Every recipe's build.sh starts with:   source "$RECOMP_LIB"
#
# Use these instead of fixed paths, so the recipe also works without Docker (RECOMP_DIRECT=1), where they
# are ordinary Windows folders such as C:/ProgramData/RecompCook/work/my-game:
#   input_path ID   the user's game file, in /input (read-only)
#   $OUT      /output: where finished files go (use `publish`)
#   $WORK     /work: cache that survives between runs (cleared by CLEAN_BUILD=true); $SRC is $WORK/src
#   $RECIPE   /recipe: the recipe folder (read-only)
#
# Messages starting with "##" are read by the Recomp Cook app:
#   ##step N/T text   progress     ##warn text   warning
#   ##error text      failure      ##source sha  source commit used
#   ##published name  something publish put in the output folder (the app checks it's still there)
# All messages go to stderr so they also work inside $(...).

set -Eeuo pipefail

export WORK="${WORK:-/work}" OUT="${OUT:-/output}" RECIPE="${RECIPE:-/recipe}"
export SRC="$WORK/src"
export JOBS="${JOBS:-$(nproc)}"

step()  { echo "##step $1/$2 $3" >&2; }
info()  { echo "--> $*" >&2; }
warn()  { echo "##warn $*" >&2; }
fail()  { echo "##error $*" >&2; exit 1; }
done_ok() { echo "##done" >&2; }

_recomp_on_err() {
    local rc=$?
    echo "##error A build command failed (exit code $rc): ${BASH_COMMAND}" >&2
    exit "$rc"
}
trap _recomp_on_err ERR

# input_path ID  -> prints the path of the matched input file
input_path() {
    local var="INPUT_${1^^}"
    local p="${!var:-}"
    [[ -n "$p" && -e "$p" ]] || fail "The input '$1' was not found."
    printf '%s' "$p"
}

# input_variant ID -> prints the recognized version label (empty if the recipe has no hash list)
input_variant() {
    local var="INPUT_${1^^}_VARIANT"
    printf '%s' "${!var:-}"
}

# fetch_source [dir]
# Clones RECIPE_REPO into $SRC (or dir) and checks out REPO_REF if set, else RECIPE_COMMIT.
# Reuses the cached clone on later runs.
fetch_source() {
    local dest="${1:-$SRC}"
    local repo="${RECIPE_REPO:-}"
    local ref="${REPO_REF:-}"
    [[ -n "$ref" ]] || ref="${RECIPE_COMMIT:-}"
    [[ -n "$repo" ]] || fail "This recipe has no source repository set."
    [[ -n "$ref" ]] || fail "This recipe has no source commit pinned."
    command -v git >/dev/null || fail "git is not installed in this recipe's Dockerfile."

    if [[ -d "$dest/.git" ]] && [[ "$(git -C "$dest" remote get-url origin 2>/dev/null)" == "$repo" ]]; then
        info "Reusing downloaded source in $dest"
    else
        rm -rf "$dest"
        info "Cloning $repo"
        git clone --quiet "$repo" "$dest"
    fi

    info "Checking out $ref"
    if git -C "$dest" fetch --quiet origin "$ref" 2>/dev/null; then
        git -C "$dest" -c advice.detachedHead=false checkout --quiet --force FETCH_HEAD
    else
        git -C "$dest" fetch --quiet --tags origin
        git -C "$dest" -c advice.detachedHead=false checkout --quiet --force "$ref" \
            || fail "Couldn't find source version '$ref'."
    fi
    git -C "$dest" clean -fdxq
    git -C "$dest" submodule sync --quiet --recursive
    git -C "$dest" submodule update --quiet --init --recursive --force
    echo "##source $(git -C "$dest" rev-parse HEAD)" >&2
}

# publish FILE_OR_DIR...  -> copies into the output folder
publish() {
    mkdir -p "$OUT"
    local f
    for f in "$@"; do
        [[ -e "$f" ]] || fail "Expected build result is missing: $f"
        cp -r "$f" "$OUT/"
        info "Saved $(basename "$f")"
        echo "##published $(basename "$f")" >&2
    done
}

# publish_dir DIR  -> copies the contents of DIR into the output folder
publish_dir() {
    [[ -d "$1" ]] || fail "Expected build result folder is missing: $1"
    mkdir -p "$OUT"
    cp -r "$1"/. "$OUT/"
    info "Saved contents of $(basename "$1")"
    local f
    for f in "$1"/* "$1"/.[!.]*; do [[ -e "$f" ]] && echo "##published $(basename "$f")" >&2; done
    return 0
}

# Stages: steps whose inputs are the same as in the last good build can be skipped, so an update rebuilds
# only what it changed. A step that changes nothing also keeps its files' dates, so the compiler's own
# check (ninja) finds nothing to do after it.
#   key=$(stage_key VALUE... @FILE...)  a key for these values and files' contents. Pass the key of the
#                                       stage before, so a stage that runs makes every later one run too.
#   stage_fresh NAME "$key"             true if NAME last finished with this key (never with CLEAN_BUILD=true)
#   stage_start NAME                    forgets NAME's mark before running it, so a stage that fails runs again
#   stage_done NAME "$key"              marks NAME as finished with this key
STAGES="$WORK/.recomp-stages"
stage_key() {
    local a
    for a in "$@"; do
        if [[ "$a" == @* ]]; then
            [[ -f "${a#@}" ]] || fail "stage_key: ${a#@} is missing."
            printf 'file %s %s\n' "$(basename "${a#@}")" "$(sha256sum < "${a#@}" | cut -c1-64)"
        else
            printf 'value %s\n' "$a"
        fi
    done | sha256sum | cut -c1-64
}
stage_fresh() { [[ "${CLEAN_BUILD:-false}" != "true" && -f "$STAGES/$1" && "$(cat "$STAGES/$1")" == "$2" ]]; }
stage_start() { rm -f "$STAGES/$1"; }
stage_done()  { mkdir -p "$STAGES"; printf '%s' "$2" > "$STAGES/$1"; }
