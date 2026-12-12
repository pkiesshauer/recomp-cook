# Recomp Cook: what changed

Each section is one release; the newest is at the top. A release's text on GitHub is its section here.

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
