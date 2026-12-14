# Recomp Cook: what changed

Each section is one release; the newest is at the top. A release's text on GitHub is its section here.

## 0.11.1

- **New icon.** Recomp Cook has its own icon now, a chef's hat whose sides run down into circuit wiring. It shows on the program file, in the title bar and on the taskbar.

## 0.11.0

- **No more Docker.** Recomp Cook now always builds with its own portable build tools, which it downloads the first time (you see the list first; nothing is installed). Docker Desktop isn't needed or used any more, and the Ready check no longer asks about it.
- If you built with Docker before, the first build after this update builds everything once more with the tools. Afterwards you can free the space Docker used: delete the `recomp-…` images and volumes in Docker Desktop, or uninstall Docker Desktop if nothing else needs it.
- For recipe authors: recipes no longer have a Dockerfile, and `direct` (the tools a recipe needs) is required. A recipe without it isn't loaded. `--docker` is gone from the command line; `--direct` is still accepted and does nothing.

## 0.10.0

- **Mods in launcher builds (Quiver).** A launcher only gives Recomp Cook the game file, so a mod that needs a second file (such as the Japanese voices, from your Musou Orochi disc) couldn't be made there. Now Recomp Cook asks during the launcher's build, in a small window: choose the file (it's filled in when it's next to the game file) or **Skip**. The file is checked before the build goes on.
- The answer is kept for the launcher's later builds, such as updates, so the mod stays. **Skip** asks again when the recipe gets an update.
- **Result in the game folder itself.** Recomp Cook makes the game's own folder inside the folder you choose under **Put the result in**. When you choose that game folder itself (for example `…\Warriors Orochi`), it now asks whether to use the folder above instead. Before, it built a second copy inside it, which the launcher or your shortcut never starts.

## 0.9.1

- **The update dialog shows what's new in Recomp Cook too,** when an update brings a newer app: the notes of every app version since yours, not just the recipe's. They come from the app's releases on GitHub; without them the update works as before.

## 0.9.0

- **What Run will do.** The ready check now says in one line what a build will do, before you click Run: *Already built*, *Quick build, about 30 seconds: Japanese voices: off → on*, or *Long build (compile the game), 5–15 minutes: …*. **Details** lists each step, whether it's kept or done again, and why.
- Times come from this PC: how long the same kind of build took last time. Before that, the recipe's estimate.
- Right after this update, the app doesn't know yet what the existing build files hold, so the first overview gives a range ("about a minute, or 5–15 minutes if needed"). From the next build on it's exact.
- It's based on the fingerprint: the app now keeps what each build was made from, and recipes say which parts each slow step depends on (`steps` in recipe.json).
- The warning that the output folder already has files is no longer shown for a folder this recipe built before.
- Fixed: after restarting the app with a file row's setting already on (for example Japanese voices), the row (Japanese disc image) was missing.
- After an update, the downloaded release is removed reliably. Before, it could stay in the Temp folder when the previous app was still closing. Downloads left behind earlier are removed after a day.

## 0.8.0

- **More than one file to pick.** After the game file, a recipe can ask for further files, each with its own row and **Browse…** button under Files and folders (`"pick": "file"` on a further input). If the row is left empty, the file is still looked for next to the game file, and the row then shows the file that was found.
- **Files that depend on a setting.** An input with `"when": {"SETTING": "value"}` is used only while that setting has that value. Its row is shown only then. While it is shown, a required file has to be chosen before **Run** is possible; otherwise it isn't asked for or checked at all.
- On the command line, such a file is given with `--input-<id> <file>`, for example `--input-jpdisc D:\Games\musou.iso`.
- With Docker, a file picked this way is shared with the build on its own, in a folder named after its input.
- Recipes that use these need this version. The update button installs it together with such a recipe.

## 0.7.0

- **Updates.** A recipe can name the GitHub repository it is released from (`"updates": "owner/name"` in recipe.json). When the app starts, it checks that repository's latest release, and shows **Update available** with an **Update** button when it is newer.
- Clicking **Update** shows the release notes, downloads the release, checks its size and checksum, and installs the new recipe. If the release brings a newer Recomp Cook, the app replaces itself and restarts, with no installer or script. The previous version is renamed to `RecompCook.exe.old` and removed after the restart.
- If the app's folder can't be written to (Program Files, for example), the update says so, and nothing changes.
- A `.recipe` file next to `RecompCook.exe` is added on its own when it's new or newer than the installed one. Unzipping a release and opening the app is enough.
- Without internet, or when GitHub can't be reached, nothing is shown and nothing changes.

## 0.6.3

- A recipe whose game is one picked file (a disc image) can now have more inputs, as long as they are optional. They are looked for in the same folder as the picked file. For example, the Warriors Orochi recipe uses this for a second disc that provides Japanese voices.
- If an optional input is the wrong version, it is left out with a note instead of stopping the build.
- With Docker, each file found this way is shared with the build on its own, next to the picked file.
- `tools/pack-quiver.ps1` packs such recipes too. Quiver's help text for the game file then says which optional files can go in the same folder.
- Release text now comes from CHANGELOG.md. A release without a section there is refused.

## 0.6.2

- Updates build only what changed. The app remembers what each game folder was built from: the recipe, the settings and your game files. If nothing that matters changed, the game starts right away. Otherwise recipes can skip steps whose inputs are unchanged (`stage_key`, `stage_fresh`, `stage_start` and `stage_done` in `lib.sh`).
- Large game files are only checked once: their checksums are remembered by path, size and date.
- The "Keep the build files?" question explains what keeping them saves. It can also open the game's settings program before the first start (`settingsProgram` in recipe.json). The main window has a "Game settings" button.
- In launcher mode (Quiver), a wrong game file and an up-to-date game are found before Docker is needed.

## 0.6.1

- A wrong game file gets a plain message saying which version is needed, and the exit code 4.
- Every recipe input either names the exact files it accepts (checksums) or says `anyFile` on purpose.

## 0.6.0

- First release on GitHub, built by GitHub Actions.
