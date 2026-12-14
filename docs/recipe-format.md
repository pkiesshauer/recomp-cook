# Writing a recipe

A recipe is a folder that tells Recomp Cook how to build one recomp project:

```
my-recipe/
  recipe.json   what it is, which tools and input files it needs, which settings the player can choose
  build.sh      the build steps, run on Windows in Git's bash with the tools the app downloads (see below)
  ...           anything else build.sh needs (patches, config files, a CMake toolchain file)
```

Start by copying `recipes/_template`. `recipes/sample-hello` is a small working example.

## Workflow

1. **Read the project's build instructions** and pin a commit that you have checked works.
2. **Write build.sh** and run it without game files (`--check`, then a full run that will stop at the input step). This gets the toolchain right.
3. **Test from the command line** while iterating. Passing a folder links it, so edits take effect without re-importing:
   ```powershell
   RecompCook.exe --run recipes\my-recipe --input D:\dumps --output D:\out --set BUILD_TYPE=debug
   ```
   Leave out `--input` for recipes without inputs.
   `--check` only runs the input and settings checks. The exit code is 0 for success.
4. **Pack it** for the player: `tools\pack-recipe.ps1 recipes\my-recipe` produces `dist\recipes\<id>-<version>.recipe`.
5. **The player does the first real run.** If it fails, they send you the bug report zip (`build.log` plus `run-info.txt` with settings, input hashes and the source commit). Fix the recipe, bump `version`, and send a new `.recipe`.

## recipe.json

Comments (`//`) and trailing commas are allowed.

| Field | Meaning |
|---|---|
| `schemaVersion` | Always `1`. |
| `id` | Lowercase, `a-z 0-9 . _ -`. Names the work folder and the settings file. |
| `name`, `description`, `notes` | Shown in the app. `notes` is highlighted; use it for "dump the US 1.0 version" kinds of hints. |
| `version` | Bump it whenever you change the recipe. A new version rebuilds the image. |
| `tested` | Date you last confirmed it works. Shown to the player. |
| `source.repo`, `source.commit` | Optional. Used by `fetch_source`. Pin a full SHA. |
| `direct` | Required. The build tools build.sh needs (see [Build tools](#build-tools)). |
| `updates` | Optional. The GitHub repository the recipe is released from, as `"owner/name"`. The app checks its latest release at start, and offers to update when its tag (`v1.2.3`) is newer than the recipe's `version`. The release needs a `.zip` that holds the `.recipe` and, optionally, a `RecompCook.exe`; a newer exe replaces the running app. Dev folders are never updated. When the release text names the app it brings as `Recomp Cook 0.9.0 (https://github.com/owner/name/releases/tag/v0.9.0)`, as the release workflows write it, and that app is newer, the update dialog also shows the notes of each app release since the running one. |
| `steps` | Optional (app 0.9.0). The slow parts of the build, for the overview of what **Run** will do. Each has `id`, `label`, `time` (an estimate such as `"5–15 minutes"`, shown until this PC has done it), `dependsOn` and optionally `when` (like an input's) and `inBuildFiles`. See "What Run will do" below. |
| `quickTime` | Optional. How long a build takes when none of the `steps` runs, such as `"about 30 seconds"`. |
| `settingsProgram` | Optional. The game's own settings program, relative to the output folder, for example `"Game/Game-Setup.exe"`. After a build the app offers to open it before the game starts. |
| `inputs[]` | Files the player must provide (see below). |
| `settings[]` | Choices the player can make (see below). |

### Inputs

Leave `inputs` empty (`[]`) for a recipe that builds a tool from source alone, such as `recipes/psxrecomp`. The app then hides the game files folder, and the container gets no `/input` mount.

```jsonc
{
  "id": "rom",                       // build.sh: input_path rom / input_variant rom
  "label": "Game ROM",
  "description": "Your own dump, .z64 format.",
  "match": ["*.z64", "**/baserom*"], // no '/' = match file name anywhere; with '/' = match the relative path
  "required": true,
  "variants": [                       // the exact files it accepts
    { "label": "US 1.0", "sha1": "…", "set": { "GAME_REGION": "us" } }
  ]
  // or, instead of variants: "anyFile": true
}
```

- The app searches the whole input folder, including subfolders.
- For a game that is one file, such as a PS2 `.iso`, add `"pick": "file"`: the player then picks the file itself instead of a folder, and only that file is mounted, at `/input/<file name>`. It must be the first input. Further inputs are either `"required": false` (since app 0.6.3), and then looked for in the same folder as the picked file and mounted at `/input/<file name>`; or `"pick": "file"` too (since app 0.8.0), and then get their own row in the window (`--input-<id>` on the command line) and are mounted at `/input/<id>/<file name>`. A picked further input left empty is looked for next to the game file as well. An input can depend on settings with `"when": {"KEY": "value"}`: it is used, shown and checked only while every named setting has that value. An optional input whose file is the wrong version is left out with a note, not an error. The default is `"pick": "folder"`, which PS1 discs need (`.cue` plus `.bin`). App versions before 0.2.0 ignore `pick` and ask for a folder, so `match` still has to find the right file.
- Every input needs `variants` or `"anyFile": true` (since app 0.6.1; the app refuses the recipe otherwise). With `variants`, a file is accepted only if a hash matches (`sha1`, `md5` and/or `sha256`). A wrong file gets a plain error before anything is built, naming the versions it has to be; the command line also prints the hashes it found. Use the label to say which version, such as `USA (SLUS-21662)`.
- A recipe for one game always lists its file under `variants`, so a player can't use another disc by accident. `"anyFile": true` is for recipes that take any file of a kind, such as the generic PS1 recipe or `sample-hello`.
- For a disc in several files (`.cue` plus `.bin`), the `.cue` is a small text file that depends on file names. Hash the `.bin` with the game data, as an input of its own if needed.
- `set` fixes setting values when that variant is found. The control is locked and labelled "Set automatically from your game file".
- Inside the container the file is at `$INPUT_<ID>`, for example `/input/sub/game.z64`. Use `input_path <id>` to read it.
- `$INPUT_<ID>_HOST` holds the file's real path on the player's PC (for example `D:\Games\Foo\Foo.cue`). It's useful when the built program has to find the file later, and should never be used to read it.
- When several files match, earlier patterns in `match` win, then files in shallower folders, then by name. So `["*.cue", "*.bin"]` picks the .cue over its .bin.
- Inputs are matched in the order listed, and a file taken by one input isn't offered to the next. List narrow inputs (a BIOS) before broad ones (a disc's `*.bin`).

### Settings

```jsonc
{ "key": "RENDERER", "label": "Graphics", "description": "…", "type": "choice", "default": "vulkan",
  "options": [ { "value": "vulkan", "label": "Vulkan" }, { "value": "d3d12", "label": "DirectX 12" } ] }
{ "key": "WIDESCREEN", "label": "Widescreen patch", "type": "bool", "default": "false" }
{ "key": "EXE_NAME", "label": "Program name", "type": "text", "default": "game", "pattern": "^[A-Za-z0-9_-]{1,32}$", "advanced": true }
```

- Keys are `UPPER_CASE` and reach build.sh as environment variables.
- `advanced: true` puts the setting under the collapsed "Advanced" section.
- Every recipe automatically gets `CLEAN_BUILD` (wipes `/work`), plus `REPO_REF` if it has a `source`. `REPO_REF` overrides the pinned commit, so a player can test a fix you name without a new recipe.
- The player's choices are saved to `RecompCook-data\settings\<id>.env`, which can also be edited by hand.
- Only put build-time choices here. In-game options belong in the game's own menu.

## build.sh

```bash
#!/usr/bin/env bash
source "$RECOMP_LIB"        # always first: strict mode, error trap, helpers
TOTAL=4
step 1 $TOTAL "Downloading the project source"
fetch_source                # clone repo at REPO_REF or the pinned commit into $SRC (cached in /work)
...
publish "$WORK/build/Game.exe" some.dll
done_ok
```

| Helper | Does |
|---|---|
| `step N TOTAL "text"` | Updates the progress bar and status line. |
| `info "text"`, `warn "text"` | Log lines (`warn` is highlighted). |
| `fail "text"` | Stops with that message as the error the player sees. Write it for the player. |
| `input_path ID`, `input_variant ID` | Path and recognized version label of an input. |
| `fetch_source [dir]` | Clone or update the source, check out the ref, init submodules. Prints the commit for the report. |
| `publish FILE…`, `publish_dir DIR` | Copy results into the player's output folder, and tell the app what's there (see [Updates](#updates)). |
| `stage_key`, `stage_fresh`, `stage_start`, `stage_done` | Skip a step whose inputs haven't changed (see [Updates](#updates)). |

Any command that fails stops the build with "A build command failed (exit code N): <command>", so check for expected problems first and use `fail` with a clear message.

Paths: `$OUT` (the output folder), `$WORK` (`C:/ProgramData/RecompCook/work/<id>`, kept between runs), `$RECIPE` (this folder, read-only), and the game files through `input_path`. `$JOBS` is the CPU thread count.

## What Run will do

Before a build, the ready check says in one line what **Run** will do: *Already built*, *Quick build*, *Long build (compile the game)* or *First build*, with how long it takes and the main reason. **Details** lists every step.

- It comes from the fingerprint (see Updates). The app keeps the fingerprint's parts for each build, so it can tell what changed: a setting (`Japanese voices: off → on`), a game file, or a file of the recipe.
- `steps` says which parts each slow step depends on. An entry in `dependsOn` is a recipe file (`"port_sources.py"`), `"setting KEY"`, `"input ID"` (its checksum, not its path) or `"recipe.json FIELD"` (for example `"recipe.json source"`). A change to anything else needs only the quick build.
- `"inBuildFiles": true` means the step's results are kept with the build files (the work folder), not in the output folder. They then serve every output folder, and the step runs again when the build files are deleted.
- `build.sh` must skip each step on exactly the things listed (its `stage_key`), or the overview and the build disagree.
- Times: as long as the same build took on this PC last time, otherwise the step's `time`.
- When the app hasn't noted yet what the build files hold (built by an older version), it says it doesn't know, and gives the range.

## Updates

An update should rebuild only what it changed, so it doesn't feel like the first build again.

**The whole build.** After a good build the app stores a fingerprint of everything that decides the result: the recipe's files (from `recipe.json` all but `version`, `tested`, `notes`, `name` and `description`), the runner scripts, the settings, and each game file's path and hash. It also stores what `publish` put in the output folder. When the next run has the same fingerprint and those files are still there, it builds nothing and says so: a release that only changes the version number, a README or the app starts the game at once. The clean build setting always builds. Hashing a 2.5 GB disc takes a while, so the app remembers file hashes by path, size and date. A file the recipe writes itself (not with `publish`) can still be checked: print `##published <path in the output folder>` to stderr for it.

**Single steps.** When something did change, steps whose own inputs didn't can skip themselves. Untouched files then keep their dates, so the compile after them (ninja, make) redoes only what changed. In build.sh:

```bash
KEY=$(stage_key translate 1 "$SOURCE_KEY" "$INPUT_GAME_SHA1" @"$RECIPE/script.py")
if stage_fresh translate "$KEY" && [[ -d "$SRC/generated" ]]; then
    info "Your game and the tools are as in the last build: the translated code is kept"
else
    stage_start translate          # a failed run won't count as done
    ...                            # the slow step
    stage_done translate "$KEY"
fi
```

- `stage_key` hashes values and, for arguments that start with `@`, files' contents. Include the key of the step before, so a step that ran makes every later one run too. Raise the number in it when you change the step's commands.
- `INPUT_<ID>_SHA1` is each game file's SHA-1.
- `fetch_source` resets `$SRC` and deletes files git doesn't track, which includes anything generated into it. Skip it as one of the stages too, as the Orochi recipe does.
- The stamps are in `$WORK/.recomp-stages`. A clean build deletes `$WORK`, and with it the stamps.

## Build tools

A recipe runs on Windows itself, with portable tools the app downloads. Name the ones it needs in recipe.json:

```jsonc
"direct": ["llvm-mingw", "cmake", "ninja", "python"]
```

Only tools from the app's own list work (`src/RecompCook/Toolbox.cs`, with a pinned version, address and checksum each). Git for Windows is always there and brings bash, git, curl and the usual Unix commands. A recipe without `direct` (made for the Docker route of app versions before 0.11.0) isn't loaded.

`$RECOMP_DIRECT` is always `1`. Things to know:

- Paths look like `C:/ProgramData/RecompCook/work/<id>`: plain and without spaces. `$OUT` and the game file's path can contain spaces and umlauts.
- The compiler is in `$LLVM_MINGW_DIR`. Programs it builds are Windows programs and run straight away, so tools a build makes and then runs need no second build.
- `ln -s` and `unzip` don't work. `python3` is an exported bash function: call it from bash (scripts included), not from CMake.
- File names ignore upper and lower case. A fix-up header `Windows.h` that includes `windows.h` includes itself.
- llvm-mingw's C++ library (libc++) doesn't pull in C headers such as `<cstdlib>` by itself the way GCC's does. Code that forgets an include fails; pass `-include cstdlib ...` in `CMAKE_CXX_FLAGS` for that.
- There's no package manager. Build libraries a project needs in the work folder (and pass, for example, `-DZLIB_ROOT`).
- GNU `tar` reads `C:/...` as a network address: `cd` into the folder and use a relative name.
- Python checks certificates with Windows' own list, and a broken download mirror fails there sooner than in curl. Fetch pinned files with curl and a checksum, retrying.
- MSVC-only projects: check whether they publish release binaries the recipe can download instead.
- Programs that keep saves beside the exe: don't delete the output folder on a rebuild; copy over it, and remove only what is pure build output.
- There is no sandbox. The player agrees to each new version of a recipe before it runs.

## Launchers (Quiver)

- Put a `recomplauncher.json` in the recipe folder, written for the finished game folder: `start`, `config` and `settings`, with paths like `{install}/settings.ini`. Have build.sh copy it into the game folder, so a finished game shows its settings in Quiver.
- `tools\pack-quiver.ps1` adds the part that asks for the game file and runs the build. It supports recipes whose first input is `"pick": "file"`; further inputs must be optional or picked files. Quiver passes only the game file, so the others have to be in the same folder; its help text says so for optional inputs without a `when`.
- The launcher runs `RecompCook.exe --run <recipe> --input <file> --output <folder> --launcher`. That prints only `progress 0.40 text` lines, and on failure a message without folder paths. A wrong game file also prints `wrong-input game <reason>`, so the launcher asks for the file again. After a successful build it asks whether to keep the build files, and keeps them after 60 seconds without an answer. With a `settingsProgram` it also offers to open the game's settings, and waits until they're closed, since the launcher starts the game when the build ends.
- The launcher runs the build again at the first Play after an update. When nothing that matters changed (see [Updates](#updates)), that takes only the time to check the game file. Exit codes: 2 wrong arguments or recipe, 3 the player said no to running the recipe, 4 wrong game file, otherwise the build's own.
- Write step names and `fail` messages without folder paths, since a launcher may pass them on.
- Put readmes, licences and build info in `docs/`. Quiver takes loose files that a build changed for saves.

## Notes

- Game files, and anything built from them, stay on the player's machine. Never put them in a recipe or a report.
