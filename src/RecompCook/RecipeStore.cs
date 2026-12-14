using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RecompCook;

public static class RecipeLoader
{
    static readonly Regex IdRx = new(@"^[a-z0-9][a-z0-9_.-]{0,62}$");
    static readonly Regex VersionRx = new(@"^[A-Za-z0-9][A-Za-z0-9_.-]{0,62}$");
    static readonly Regex InputIdRx = new(@"^[a-z0-9_]{1,40}$");
    static readonly Regex KeyRx = new(@"^[A-Z][A-Z0-9_]{0,62}$");
    static readonly Regex HexRx = new(@"^[0-9a-fA-F]+$");

    public static Recipe Load(string dir)
    {
        var file = Path.Combine(dir, "recipe.json");
        if (!File.Exists(file)) throw new InvalidDataException("No recipe.json found in " + dir);
        Recipe? r;
        try { r = JsonSerializer.Deserialize<Recipe>(File.ReadAllText(file), AppInfo.Json); }
        catch (JsonException ex) { throw new InvalidDataException($"recipe.json is not valid JSON: {ex.Message}"); }
        if (r == null) throw new InvalidDataException("recipe.json is empty.");
        r.Dir = Path.GetFullPath(dir);
        var errors = Validate(r);
        if (errors.Count > 0)
            throw new InvalidDataException($"Recipe '{r.Id}' has problems:\n- " + string.Join("\n- ", errors));
        return r;
    }

    public static List<string> Validate(Recipe r)
    {
        var e = new List<string>();
        if (r.SchemaVersion != 1) e.Add($"schemaVersion {r.SchemaVersion} isn't supported by this app version (expected 1).");
        if (!IdRx.IsMatch(r.Id)) e.Add("id must be lowercase letters, digits, '.', '_' or '-'.");
        if (string.IsNullOrWhiteSpace(r.Name)) e.Add("name is missing.");
        if (!VersionRx.IsMatch(r.Version)) e.Add("version must be letters, digits, '.', '_' or '-'.");
        if (!r.CanBuildDirect) e.Add("\"direct\" doesn't list the build tools from Recomp Cook's list (recipes made for Docker need a new version).");
        if (!File.Exists(Path.Combine(r.Dir, "build.sh"))) e.Add("build.sh is missing.");
        if (r.HasRepo && string.IsNullOrWhiteSpace(r.Source.Commit)) e.Add("source.commit must be set when source.repo is.");
        var stepIds = new HashSet<string>();
        foreach (var s in r.Steps)
        {
            if (!InputIdRx.IsMatch(s.Id.Replace('-', '_'))) e.Add($"step id '{s.Id}' must be lowercase letters, digits, '-' or '_'.");
            if (!stepIds.Add(s.Id)) e.Add($"step '{s.Id}' is defined twice.");
            if (string.IsNullOrWhiteSpace(s.Label)) e.Add($"step '{s.Id}' needs a label.");
            if (s.DependsOn.Count == 0) e.Add($"step '{s.Id}' needs \"dependsOn\": what makes it run again.");
            foreach (var d in s.DependsOn)
            {
                if (d.StartsWith("setting ") && !r.AllSettings().Any(x => x.Key == d[8..])) e.Add($"step '{s.Id}' depends on unknown setting '{d[8..]}'.");
                else if (d.StartsWith("input ") && !r.Inputs.Any(x => x.Id == d[6..])) e.Add($"step '{s.Id}' depends on unknown input '{d[6..]}'.");
                else if (!d.StartsWith("setting ") && !d.StartsWith("input ") && !d.StartsWith("recipe.json ") && !File.Exists(Path.Combine(r.Dir, d)))
                    e.Add($"step '{s.Id}' depends on '{d}', which isn't a file in the recipe.");
            }
            foreach (var key in (s.When ?? new()).Keys)
                if (!r.Settings.Any(x => x.Key == key)) e.Add($"step '{s.Id}': \"when\" names unknown setting '{key}'.");
        }
        if (r.Updates != null && !Updater.IsRepo(r.Updates)) e.Add("updates must be a GitHub repository as owner/name.");

        var keys = new HashSet<string>();
        foreach (var s in r.Settings)
        {
            if (!KeyRx.IsMatch(s.Key)) e.Add($"setting key '{s.Key}' must be UPPER_CASE.");
            else if (BuiltIn.IsReserved(s.Key)) e.Add($"setting key '{s.Key}' is reserved.");
            if (!keys.Add(s.Key)) e.Add($"setting '{s.Key}' is defined twice.");
            if (s.Type is not ("choice" or "bool" or "text")) e.Add($"setting '{s.Key}': type must be choice, bool or text.");
            if (s.Type == "choice" && s.Options.Count == 0) e.Add($"setting '{s.Key}' has no options.");
            if (s.Type == "bool" && s.Default == "") s.Default = "false";
            if (string.IsNullOrWhiteSpace(s.Label)) s.Label = s.Key;
            var err = s.Validate(s.Default);
            if (err != null) e.Add($"setting '{s.Key}': default '{s.Default}' {err}.");
        }

        var ids = new HashSet<string>();
        foreach (var i in r.Inputs)
        {
            if (!InputIdRx.IsMatch(i.Id)) e.Add($"input id '{i.Id}' must be lowercase letters, digits or '_'.");
            if (!ids.Add(i.Id)) e.Add($"input '{i.Id}' is defined twice.");
            if (i.Match.Count == 0) e.Add($"input '{i.Id}' needs at least one 'match' pattern.");
            if (i.Pick is not ("folder" or "file")) e.Add($"input '{i.Id}': pick must be folder or file.");
            if (i.Pick == "file" && i != r.Inputs[0] && r.Inputs[0].Pick != "file")
                e.Add($"input '{i.Id}': pick \"file\" works for further inputs only when the first input is picked as a file too.");
            if (r.Inputs[0].Pick == "file" && i != r.Inputs[0] && i.Required && i.Pick != "file")
                e.Add($"input '{i.Id}': with a picked game file, further inputs must be optional (looked for next to it) or picked as files too.");
            foreach (var key in (i.When ?? new()).Keys)
                if (!r.Settings.Any(s => s.Key == key)) e.Add($"input '{i.Id}': \"when\" names unknown setting '{key}'.");
            if (string.IsNullOrWhiteSpace(i.Label)) i.Label = i.Id;
            if (i.Variants.Count == 0 && !i.AnyFile)
                e.Add($"input '{i.Id}' would accept any file: list the exact versions it takes under \"variants\", each with a hash, or set \"anyFile\": true if any file is fine.");
            if (i.Variants.Count > 0 && i.AnyFile)
                e.Add($"input '{i.Id}' has both \"variants\" and \"anyFile\": keep one.");
            foreach (var v in i.Variants)
            {
                if (!v.Algorithms().Any()) e.Add($"input '{i.Id}' variant '{v.Label}' has no sha1/md5/sha256.");
                foreach (var h in new[] { v.Sha1, v.Md5, v.Sha256 })
                    if (h != null && !HexRx.IsMatch(h.Trim())) e.Add($"input '{i.Id}' variant '{v.Label}' has a hash that isn't hex.");
                foreach (var kv in v.Set ?? new())
                {
                    var spec = r.Settings.FirstOrDefault(s => s.Key == kv.Key);
                    if (spec == null) e.Add($"input '{i.Id}' variant '{v.Label}' sets unknown setting '{kv.Key}'.");
                    else if (spec.Validate(kv.Value) is { } err) e.Add($"input '{i.Id}' variant '{v.Label}': {kv.Key} {err}.");
                }
            }
        }
        return e;
    }
}

public sealed class RecipeStore
{
    readonly AppPaths paths;
    public AppState State { get; }
    public List<Recipe> Recipes { get; } = new();
    public List<string> LoadErrors { get; } = new();

    public RecipeStore(AppPaths paths)
    {
        this.paths = paths;
        State = LoadState();
        Reload();
    }

    AppState LoadState()
    {
        try
        {
            if (File.Exists(paths.StateFile))
                return JsonSerializer.Deserialize<AppState>(File.ReadAllText(paths.StateFile), AppInfo.Json) ?? new();
        }
        catch { /* corrupt state: start fresh */ }
        return new AppState();
    }

    public void SaveState()
    {
        try { File.WriteAllText(paths.StateFile, JsonSerializer.Serialize(State, AppInfo.Json)); }
        catch { /* not fatal */ }
    }

    public void Reload()
    {
        Recipes.Clear();
        LoadErrors.Clear();
        var byId = new Dictionary<string, Recipe>();
        foreach (var dir in Directory.GetDirectories(paths.Recipes))
            TryAdd(dir, linked: false);
        foreach (var dir in State.LinkedFolders.ToList())
            TryAdd(dir, linked: true);
        Recipes.AddRange(byId.Values.OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase));

        void TryAdd(string dir, bool linked)
        {
            try
            {
                var r = RecipeLoader.Load(dir);
                r.IsLinked = linked;
                byId[r.Id] = r; // a linked dev folder overrides an installed copy
            }
            catch (Exception ex) { LoadErrors.Add($"Skipped recipe in {dir}: {ex.Message}"); }
        }
    }

    public Recipe? Find(string id) => Recipes.FirstOrDefault(r => r.Id == id);

    public static bool LooksLikeRecipe(string path)
    {
        if (Directory.Exists(path)) return File.Exists(Path.Combine(path, "recipe.json"));
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext is ".recipe" or ".zip" || Path.GetFileName(path).Equals("recipe.json", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// A .recipe/.zip is installed (copied) into the data folder.
    /// A folder (or its recipe.json) is linked in place, which is handy while writing recipes.
    /// </summary>
    public Recipe Import(string path)
    {
        path = Path.GetFullPath(path);
        if (File.Exists(path) && Path.GetFileName(path).Equals("recipe.json", StringComparison.OrdinalIgnoreCase))
            path = Path.GetDirectoryName(path)!;

        if (Directory.Exists(path))
        {
            var r = RecipeLoader.Load(path); // validate first
            if (!State.LinkedFolders.Contains(path, StringComparer.OrdinalIgnoreCase)) State.LinkedFolders.Add(path);
            SaveState();
            Reload();
            return Find(r.Id)!;
        }

        if (!File.Exists(path)) throw new FileNotFoundException("File not found: " + path);

        var tmp = Path.Combine(Path.GetTempPath(), "recomp-import-" + Guid.NewGuid().ToString("N"));
        try
        {
            try { ZipFile.ExtractToDirectory(path, tmp); }
            catch (InvalidDataException) { throw new InvalidDataException("This file isn't a recipe package (it's not a valid zip)."); }

            var root = tmp;
            if (!File.Exists(Path.Combine(root, "recipe.json")))
            {
                var subs = Directory.GetDirectories(tmp);
                if (subs.Length == 1 && File.Exists(Path.Combine(subs[0], "recipe.json"))) root = subs[0];
                else throw new InvalidDataException("This file doesn't look like a recipe (no recipe.json inside).");
            }
            var r = RecipeLoader.Load(root);
            var target = Path.Combine(paths.Recipes, r.Id);
            if (Directory.Exists(target)) Directory.Delete(target, true);
            CopyDir(root, target);
            foreach (var sh in Directory.GetFiles(target, "*.sh", SearchOption.AllDirectories))
                File.WriteAllText(sh, File.ReadAllText(sh).Replace("\r\n", "\n"));
            Reload();
            return Find(r.Id) ?? throw new InvalidDataException("The recipe was copied but couldn't be loaded.");
        }
        finally
        {
            try { Directory.Delete(tmp, true); } catch { }
        }
    }

    /// <summary>Adds the .recipe files next to the app that are new or newer than the installed ones,
    /// so unzipping a release and starting the app is enough. Returns the ids it added.</summary>
    public List<string> ImportBesideApp(string appDir)
    {
        var added = new List<string>();
        foreach (var file in Directory.GetFiles(appDir, "*.recipe"))
        {
            try
            {
                Recipe? peek;
                using (var zip = ZipFile.OpenRead(file))
                {
                    var entry = zip.GetEntry("recipe.json") ?? throw new InvalidDataException("no recipe.json");
                    using var s = entry.Open();
                    peek = JsonSerializer.Deserialize<Recipe>(s, AppInfo.Json);
                }
                if (peek == null) continue;
                var have = Find(peek.Id);
                if (have != null && (have.IsLinked || !Updater.IsNewer(peek.Version, have.Version))) continue;
                added.Add(Import(file).Id);
            }
            catch (Exception ex) { LoadErrors.Add($"Skipped {Path.GetFileName(file)}: {ex.Message}"); }
        }
        return added;
    }

    public void Remove(Recipe r)
    {
        if (r.IsLinked)
            State.LinkedFolders.RemoveAll(f => string.Equals(Path.GetFullPath(f), r.Dir, StringComparison.OrdinalIgnoreCase));
        else if (Directory.Exists(r.Dir) && r.Dir.StartsWith(paths.Recipes, StringComparison.OrdinalIgnoreCase))
            Directory.Delete(r.Dir, true);
        SaveState();
        Reload();
    }

    static void CopyDir(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var f in Directory.GetFiles(from)) File.Copy(f, Path.Combine(to, Path.GetFileName(f)), true);
        foreach (var d in Directory.GetDirectories(from)) CopyDir(d, Path.Combine(to, Path.GetFileName(d)));
    }
}
