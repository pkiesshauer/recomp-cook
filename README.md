# Recomp Cook

A small Windows app that builds console recomp projects, so the player doesn't have to set up compilers, SDKs or build tools.

- **The recipe author** (you) writes and tests one **recipe** per project: a Dockerfile with the build environment, a build script, and a list of the input files and settings it needs.
- **The player** opens `RecompCook.exe`, drops in a `.recipe` file, picks the folder with their own game files and an output folder, and clicks **Run**.

It builds inside Docker when Docker Desktop is installed. Otherwise, recipes that support it are built directly on Windows, with portable tools the app downloads.

No game files are included or downloaded. The player provides their own, and those files and everything built from them stay on the player's PC.

## Download

`RecompCook.exe` is on the [Releases](../../releases) page. GitHub Actions builds it from this repository's source; the release lists its SHA-256.

Recipes live in their own repositories, one per game, and each game's release bundles a matching `RecompCook.exe` for the [Quiver](https://quiverlauncher.com) launcher:

- [warriors-orochi-recomp-cook](https://github.com/pkiesshauer/warriors-orochi-recomp-cook): Warriors Orochi (PS2, USA)

## For the player

1. Some recipes need **Docker Desktop**. The **Ready check** tells you if yours does: install it from docker.com (default options, uses WSL 2) and restart the PC. Most recipes work without it.
2. Put `RecompCook.exe` in a folder of its own, for example `C:\Recomp Cook\`. It keeps its data next to itself in `RecompCook-data`. Coming from Recomp Builder (the old name)? Put it in the same folder: it takes over your recipes and settings, and `RecompBuilder.exe` can be deleted.
   The first time, Windows SmartScreen may warn about an unknown app: click **More info**, then **Run anyway**.
3. Drag the `.recipe` file you were sent onto the window, or click **Add recipe…**.
4. **Your game files**: the folder with your game dump. Subfolders are fine. Some recipes (PS2 games) ask for **Your game file** instead: pick the `.iso` itself. This row is hidden for recipes that don't need game files.
   **Put the result in**: an empty folder where the finished result should go.
5. Pick settings if there are any, check that the **Ready check** is all green, and click **Run**.
   The first run downloads the build environment and can take a while. Later runs are faster.
   Without Docker, the app first shows which tools it will download and from where. Nothing is installed. If you have Docker, **Build without Docker** in the Ready check switches.
   When it's done, the app asks whether to **keep the build files** (the next build is faster) or **delete them** (frees several GB, with Docker only inside Docker; the next build downloads the tools again). Your game, saves and settings stay either way.
6. If something fails, click **Save bug report** and send the zip from your Desktop to whoever made the recipe.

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

Add `--direct` to build without Docker.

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

1. The app checks Docker, matches and hashes the input files, and validates settings.
2. `docker build` builds the recipe's Dockerfile into the image `recomp-<id>:<version>`, cached after the first run.
3. `docker run --rm` mounts:
   - the input folder read-only at `/input`
   - the output folder at `/output`
   - a cache volume at `/work`
   - the runner scripts and the recipe folder

   It then runs `build.sh` with the settings as environment variables. The container is removed when it finishes.
4. After a successful build the player chooses to keep or delete what the recipe left in Docker: its images, its `/work` volume and its entries in Docker's build cache. Nothing else in Docker is touched. From the command line, `--free-space` deletes them; the default is to keep.
   Deleting makes room inside Docker. Docker Desktop's disk file on Windows doesn't shrink by itself.
5. The full log and `run-info.txt` (settings, input hashes, source commit) are written to `<output>\_recomp-report\`.

Without Docker, steps 2 and 3 are different:

- The tools are downloaded from their own projects, checked against the checksums in the app, and unpacked into `C:\ProgramData\RecompCook`. Only the player's Windows account can write there. All recipes share them.
- `build.sh` runs in Git for Windows' bash, in the same folder, with a clean environment: the player's own compilers, Python and git settings play no part.
- It isn't sandboxed. Before a recipe first runs, and again when it changes, the app says so and asks.
- When the app ends, for whatever reason, Windows ends the build with it.
- Deleting the build files gives the space back to Windows. The tools go too, unless another recipe still has work files there.

## Licence

MIT, see [LICENSE](LICENSE). Recipes in other repositories have their own licences, usually that of the project they build.

The tools the app downloads for building without Docker keep their own licences: llvm-mingw, CMake, Ninja, Python and Git for Windows.
