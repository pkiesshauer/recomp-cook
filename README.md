# Recomp Cook

A small Windows app that builds console recomp projects, so the player doesn't have to set up compilers, SDKs or build tools.

- **The recipe author** (you) writes and tests one **recipe** per project: a build script, the build tools it needs, and a list of the input files and settings.
- **The player** opens `RecompCook.exe`, drops in a `.recipe` file, picks the folder with their own game files and an output folder, and clicks **Run**.

It builds directly on Windows, with portable build tools the app downloads: nothing to install. (Versions before 0.11.0 could also build in Docker; that is gone.)

No game files are included or downloaded. The player provides their own, and those files and everything built from them stay on the player's PC.

## Download

`RecompCook.exe` is on the [Releases](../../releases) page. GitHub Actions builds it from this repository's source; the release lists its SHA-256.

Recipes live in their own repositories, one per game, and each game's release bundles a matching `RecompCook.exe` for the [Quiver](https://quiverlauncher.com) launcher:

- [warriors-orochi-recomp-cook](https://github.com/pkiesshauer/warriors-orochi-recomp-cook): Warriors Orochi (PS2, USA)
- [ps2-any-game-recomp-cook](https://github.com/pkiesshauer/ps2-any-game-recomp-cook): try any PS2 game with ps2-native-recomp (experimental)

## For the player

1. Put `RecompCook.exe` in a folder of its own, for example `C:\Recomp Cook\`. It keeps its data next to itself in `RecompCook-data`. Coming from Recomp Builder (the old name)? Put it in the same folder: it takes over your recipes and settings, and `RecompBuilder.exe` can be deleted.
   The first time, Windows SmartScreen may warn about an unknown app: click **More info**, then **Run anyway**.
2. Drag the `.recipe` file you were sent onto the window, or click **Add recipe…**.
3. **Your game files**: the folder with your game dump. Subfolders are fine. Some recipes (PS2 games) ask for **Your game file** instead: pick the `.iso` itself. This row is hidden for recipes that don't need game files.
   **Put the result in**: an empty folder where the finished result should go.
4. Pick settings if there are any, check that the **Ready check** is all green, and click **Run**.
   The first run downloads the build environment and can take a while. Later runs are faster.
   The first time, the app shows which tools it will download and from where. Nothing is installed.
   When it's done, the app asks whether to **keep the build files** (the next build is faster) or **delete them** (frees several GB; the next build downloads the tools again). Your game, saves and settings stay either way.
5. If something fails, click **Save bug report** and send the zip from your Desktop to whoever made the recipe.

## For recipe authors

```
runner/              scripts shared by all recipes (embedded into the exe)
recipes/_template/   copy this to start a new recipe
recipes/sample-hello test recipe: any .txt file → hello.exe (no game files needed)
src/RecompCook/      the WPF app (C#, .NET 6)
tools/               publish.ps1 (build the exe), pack-recipe.ps1 (make a .recipe), pack-quiver.ps1 (make a Quiver package)
docs/                recipe-format.md: how to write recipes
```

Build the app (requires the .NET 6 SDK or newer):

```powershell
.\tools\publish.ps1
```

The output is `dist\app\RecompCook.exe`, a single self-contained file.

Test a recipe from the command line:

```powershell
dist\app\RecompCook.exe --run recipes\sample-hello --input C:\some\folder-with-a-txt --output C:\some\out
```

Pack a recipe to send:

```powershell
.\tools\pack-recipe.ps1 recipes\sample-hello
```

Make a package for the Quiver launcher (Recomp Cook, the recipe and a setup file; no game code):

```powershell
.\tools\pack-quiver.ps1 recipes\my-game -GameFolder "My Game"
```

In Quiver: **Add your own app** > **A folder you fill yourself**, unzip the package into that folder, press **Play** and choose the `.iso`.

See [docs/recipe-format.md](docs/recipe-format.md) for the full format.

## How a run works

1. The app matches and hashes the input files, and validates settings.
2. The tools the recipe names are downloaded from their own projects, checked against the checksums in the app, and unpacked into `C:\ProgramData\RecompCook`. Only the player's Windows account can write there. All recipes share them.
3. `build.sh` runs in Git for Windows' bash with a clean environment: the player's own compilers, Python and git settings play no part. Its work folder is `C:\ProgramData\RecompCook\work\<id>`, kept between runs.
   It isn't sandboxed. Before a recipe first runs, and again when it changes, the app says so and asks.
   When the app ends, for whatever reason, Windows ends the build with it.
4. After a successful build the player chooses to keep or delete the build files. Deleting gives the space back right away; the tools go too, unless another recipe still has work files there. From the command line, `--free-space` deletes them; the default is to keep.
5. The full log and `run-info.txt` (settings, input hashes, source commit) are written to `<output>\_recomp-report\`.

## Licence

MIT, see [LICENSE](LICENSE). Recipes in other repositories have their own licences, usually that of the project they build.

The build tools the app downloads keep their own licences: llvm-mingw, CMake, Ninja, Python and Git for Windows.
