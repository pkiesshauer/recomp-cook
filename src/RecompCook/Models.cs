using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace RecompCook;

public static class AppInfo
{
    public static string Version =>
        Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.0.0";

    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = true,
    };
}

public sealed class Recipe
{
    public int SchemaVersion { get; set; } = 1;
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Version { get; set; } = "1.0.0";
    public string Description { get; set; } = "";
    public string? Tested { get; set; }
    public string? Notes { get; set; }
    public RecipeSource Source { get; set; } = new();
    public List<InputSpec> Inputs { get; set; } = new();
    public List<SettingSpec> Settings { get; set; } = new();
    /// <summary>Tools from the app's list that build.sh needs without Docker. Empty: this recipe only works with Docker.</summary>
    public List<string> Direct { get; set; } = new();
    /// <summary>The game's own settings program, relative to the output folder, offered before the first start.</summary>
    public string? SettingsProgram { get; set; }
    /// <summary>The GitHub repository ("owner/name") whose latest release has this recipe's updates.</summary>
    public string? Updates { get; set; }
    /// <summary>The slow parts of the build and what each depends on, for the overview of what Run will do.</summary>
    public List<BuildStep> Steps { get; set; } = new();
    /// <summary>How long a build takes when none of the steps has to run again, such as "about a minute".</summary>
    public string? QuickTime { get; set; }
    [JsonIgnore] public bool CanBuildDirect => Direct.Count > 0 && Direct.All(Toolbox.Knows);

    /// <summary>The player picks one file (a disc image) instead of a folder to search.
    /// Further inputs must be optional: they are looked for in the same folder as that file.</summary>
    [JsonIgnore] public bool PicksFile => Inputs.Count >= 1 && Inputs[0].Pick == "file" && Inputs.Skip(1).All(i => !i.Required || i.Pick == "file");
    /// <summary>Further inputs the player picks one by one, each in its own row, after the first.</summary>
    [JsonIgnore] public IEnumerable<InputSpec> ExtraFiles => PicksFile ? Inputs.Skip(1).Where(i => i.Pick == "file") : Enumerable.Empty<InputSpec>();
    [JsonIgnore] public string Dir { get; set; } = "";
    [JsonIgnore] public bool IsLinked { get; set; }
    [JsonIgnore] public string ImageTag => $"recomp-{Id}:{Version}".ToLowerInvariant();
    [JsonIgnore] public string ContainerName => $"recomp-{Id}";
    [JsonIgnore] public string CacheVolume => $"recomp-cache-{Id}";
    [JsonIgnore] public bool HasRepo => !string.IsNullOrWhiteSpace(Source.Repo);

    public IEnumerable<SettingSpec> AllSettings() => Settings.Concat(BuiltIn.For(this));

    public override string ToString() =>
        IsLinked ? $"{Name}   (v{Version}, dev folder)" : $"{Name}   (v{Version})";
}

/// <summary>A slow part of the build. It runs again when one of the things it depends on changed.</summary>
public sealed class BuildStep
{
    public string Id { get; set; } = "";
    public string Label { get; set; } = "";
    /// <summary>How long it takes, such as "5–15 minutes": shown until this PC has done it once.</summary>
    public string Time { get; set; } = "";
    /// <summary>Recipe files (paths in the recipe folder), "setting KEY", "input ID" (its checksum) and
    /// "recipe.json FIELD". build.sh must skip the step on exactly these.</summary>
    public List<string> DependsOn { get; set; } = new();
    /// <summary>The step's results are kept with the build files (the work folder or Docker volume), not in the
    /// output folder: they serve every output folder, and go when the build files are deleted.</summary>
    public bool InBuildFiles { get; set; }
    /// <summary>Only with these settings, like an input's "when".</summary>
    public Dictionary<string, string>? When { get; set; }

    public bool AppliesTo(IReadOnlyDictionary<string, string> settings) =>
        When == null || When.All(kv => settings.TryGetValue(kv.Key, out var v) && string.Equals(v, kv.Value, StringComparison.OrdinalIgnoreCase));
}

public sealed class RecipeSource
{
    public string? Repo { get; set; }
    public string? Commit { get; set; }
}

public sealed class InputSpec
{
    public string Id { get; set; } = "";
    public string Label { get; set; } = "";
    public string Description { get; set; } = "";
    public List<string> Match { get; set; } = new();
    public bool Required { get; set; } = true;
    /// <summary>"folder" (search a folder for it) or "file" (the player picks the file itself).</summary>
    public string Pick { get; set; } = "folder";
    /// <summary>The kinds of file accepted, such as "*.iso", for the file picker and messages.</summary>
    [JsonIgnore] public IEnumerable<string> FileTypes => Match
        .Select(m => m[(m.LastIndexOfAny(new[] { '/', '\\' }) + 1)..])
        .Select(n => n.Contains('.') ? "*" + n[n.LastIndexOf('.')..] : n)
        .Distinct(StringComparer.OrdinalIgnoreCase);
    public List<InputVariant> Variants { get; set; } = new();
    /// <summary>Accept any matching file. Without it an input must list its exact versions in Variants.</summary>
    public bool AnyFile { get; set; }
    /// <summary>Settings this input depends on, such as {"JAPANESE_VOICES": "true"}: otherwise it isn't used at all.</summary>
    public Dictionary<string, string>? When { get; set; }

    public bool AppliesTo(IReadOnlyDictionary<string, string>? settings) =>
        When == null || settings == null || When.All(kv => settings.TryGetValue(kv.Key, out var v) && string.Equals(v, kv.Value, StringComparison.OrdinalIgnoreCase));
}

public sealed class InputVariant
{
    public string Label { get; set; } = "";
    public string? Sha1 { get; set; }
    public string? Md5 { get; set; }
    public string? Sha256 { get; set; }
    public Dictionary<string, string>? Set { get; set; }

    public IEnumerable<string> Algorithms()
    {
        if (Sha1 != null) yield return "sha1";
        if (Md5 != null) yield return "md5";
        if (Sha256 != null) yield return "sha256";
    }

    public bool Matches(IReadOnlyDictionary<string, string> h) =>
        Algorithms().Any()
        && Eq(h, "sha1", Sha1) && Eq(h, "md5", Md5) && Eq(h, "sha256", Sha256);

    static bool Eq(IReadOnlyDictionary<string, string> h, string algo, string? expected) =>
        expected == null || (h.TryGetValue(algo, out var got) && string.Equals(got, expected.Trim(), StringComparison.OrdinalIgnoreCase));
}

public sealed class SettingSpec
{
    public string Key { get; set; } = "";
    public string Label { get; set; } = "";
    public string Description { get; set; } = "";
    public string Type { get; set; } = "choice"; // choice | bool | text
    public string Default { get; set; } = "";
    public List<SettingOption> Options { get; set; } = new();
    public string? Pattern { get; set; }
    public bool Advanced { get; set; }

    /// <summary>Returns null if valid, otherwise a short reason.</summary>
    public string? Validate(string? value)
    {
        value ??= "";
        if (value.IndexOfAny(new[] { '\r', '\n', '\0' }) >= 0) return "must be a single line";
        switch (Type)
        {
            case "bool":
                return value is "true" or "false" ? null : "must be true or false";
            case "choice":
                return Options.Any(o => o.Value == value)
                    ? null
                    : $"must be one of: {string.Join(", ", Options.Select(o => o.Value))}";
            case "text":
                return Pattern != null && !Regex.IsMatch(value, Pattern) ? "has a value that isn't allowed" : null;
            default:
                return $"has unknown type '{Type}'";
        }
    }
}

public sealed class SettingOption
{
    public string Value { get; set; } = "";
    public string Label { get; set; } = "";
    [JsonIgnore] public string Display => string.IsNullOrEmpty(Label) ? Value : Label;
}

/// <summary>Settings every recipe gets automatically.</summary>
public static class BuiltIn
{
    public const string CleanBuild = "CLEAN_BUILD";
    public const string RepoRef = "REPO_REF";

    public static IEnumerable<SettingSpec> For(Recipe r)
    {
        yield return new SettingSpec
        {
            Key = CleanBuild, Label = "Clean build", Type = "bool", Default = "false", Advanced = true,
            Description = "Throw away cached build files and start from scratch. Slower, but fixes some odd errors.",
        };
        if (r.HasRepo)
            yield return new SettingSpec
            {
                Key = RepoRef, Label = "Source version override", Type = "text", Default = "", Advanced = true,
                Pattern = @"^[A-Za-z0-9._/\-]{0,100}$",
                Description = "Leave empty to use the tested version. Only change this if you were asked to.",
            };
    }

    public static bool IsReserved(string key) =>
        key is CleanBuild or RepoRef or "LANG" or "TEMP" or "TMP" or "JOBS" or "PATH" or "HOME" or "WORK" or "SRC" or "OUT" or "RECIPE"
        || key.StartsWith("RECIPE_") || key.StartsWith("INPUT_") || key.StartsWith("RECOMP_");
}

public sealed class AppState
{
    public string? LastRecipe { get; set; }
    public List<string> LinkedFolders { get; set; } = new();
    public Dictionary<string, RecipeState> Recipes { get; set; } = new();

    public RecipeState For(string id)
    {
        if (!Recipes.TryGetValue(id, out var s)) Recipes[id] = s = new RecipeState();
        return s;
    }
}

public sealed class RecipeState
{
    public string? Input { get; set; }
    /// <summary>Files picked for the further inputs, by input id.</summary>
    public Dictionary<string, string> Files { get; set; } = new();
    /// <summary>Launcher builds: further inputs the player skipped, with the recipe version they were asked at.</summary>
    public Dictionary<string, string> Skipped { get; set; } = new();
    public string? Output { get; set; }
    /// <summary>"docker" or "direct" when the player chose one; otherwise Docker when it's there.</summary>
    public string? Route { get; set; }
    /// <summary>The recipe (see <see cref="DirectBuild.Fingerprint"/>) the player agreed to run without Docker.</summary>
    public string? DirectAllowed { get; set; }
    /// <summary>What was last built into each output folder (key: the folder's full path, lower case).</summary>
    public Dictionary<string, BuildRecord> Builds { get; set; } = new();
    /// <summary>What the build files hold, by route ("docker" or "direct"), for steps kept there.</summary>
    public Dictionary<string, BuildRecord> BuildFiles { get; set; } = new();
    /// <summary>Seconds the last build took on this PC, by route and the steps that ran ("direct|compile,jp-voices").</summary>
    public Dictionary<string, double> Times { get; set; } = new();
}

public sealed class BuildRecord
{
    public string Fingerprint { get; set; } = "";
    /// <summary>What build.sh published into the output folder, by name.</summary>
    public List<string> Items { get; set; } = new();
    /// <summary>What the fingerprint was made from (see <see cref="UpToDate.Parts"/>), to tell what changed since.</summary>
    public Dictionary<string, string>? Parts { get; set; }
    /// <summary>The key each step was done with.</summary>
    public Dictionary<string, string> Steps { get; set; } = new();
    public DateTime Built { get; set; }
}

public sealed class AppPaths
{
    public string Data { get; private init; } = "";
    public string Recipes => Path.Combine(Data, "recipes");
    public string Settings => Path.Combine(Data, "settings");
    public string Runner => Path.Combine(Data, "runner");
    public const string LauncherFolder = "RecompCook-cache";
    public string StateFile => Path.Combine(Data, "state.json");
    public string HashFile => Path.Combine(Data, "file-hashes.json");

    /// <summary>Takes over the folder from before the app was renamed; uses it in place if it can't be moved.</summary>
    static string DataFolder(string parent, string name, string oldName)
    {
        var now = Path.Combine(parent, name);
        var old = Path.Combine(parent, oldName);
        if (Directory.Exists(now) || !Directory.Exists(old)) return now;
        try { Directory.Move(old, now); return now; }
        catch { return old; }
    }

    /// <summary>Portable: keeps data next to the exe, falls back to LocalAppData if that isn't writable.</summary>
    /// <param name="launcher">Run by a game launcher, inside the game's own folder. Quiver backs up what changes there as
    /// saves, in at most 8 places, and skips folders with "cache" in their name.</param>
    public static AppPaths Init(bool launcher = false)
    {
        string data = launcher
            ? Path.Combine(AppContext.BaseDirectory, LauncherFolder)
            : DataFolder(AppContext.BaseDirectory, "RecompCook-data", "RecompBuilder-data");
        try
        {
            Directory.CreateDirectory(data);
            var probe = Path.Combine(data, ".write-test");
            File.WriteAllText(probe, "");
            File.Delete(probe);
        }
        catch
        {
            data = DataFolder(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RecompCook", "RecompBuilder");
        }
        var p = new AppPaths { Data = data };
        foreach (var d in new[] { p.Data, p.Recipes, p.Settings, p.Runner }) Directory.CreateDirectory(d);
        InputMatcher.UseHashFile(p.HashFile);
        return p;
    }
}

/// <summary>Writes the runner scripts embedded in the exe to disk so they can be mounted into containers.</summary>
public static class RunnerFiles
{
    public static void Extract(AppPaths p)
    {
        var asm = typeof(RunnerFiles).Assembly;
        foreach (var name in asm.GetManifestResourceNames().Where(n => n.StartsWith("runner.")))
        {
            using var s = asm.GetManifestResourceStream(name)!;
            using var rd = new StreamReader(s);
            var text = rd.ReadToEnd().Replace("\r\n", "\n");
            File.WriteAllText(Path.Combine(p.Runner, name["runner.".Length..]), text, new UTF8Encoding(false));
        }
    }
}

public static class SettingsFile
{
    public static string PathFor(AppPaths p, string id) => Path.Combine(p.Settings, id + ".env");

    public static Dictionary<string, string> Load(AppPaths p, string id)
    {
        var d = new Dictionary<string, string>();
        var f = PathFor(p, id);
        if (!File.Exists(f)) return d;
        foreach (var raw in File.ReadAllLines(f))
        {
            var l = raw.Trim();
            if (l.Length == 0 || l.StartsWith('#')) continue;
            int i = l.IndexOf('=');
            if (i <= 0) continue;
            d[l[..i].Trim()] = l[(i + 1)..].Trim();
        }
        return d;
    }

    public static void Save(AppPaths p, Recipe r, IReadOnlyDictionary<string, string> values)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# Settings for {r.Name}.");
        sb.AppendLine("# Recomp Cook keeps this file up to date; you can also edit it by hand.");
        foreach (var s in r.AllSettings())
        {
            sb.AppendLine();
            sb.AppendLine($"# {s.Label}: {s.Description}");
            if (s.Type == "choice") sb.AppendLine($"# Allowed: {string.Join(" | ", s.Options.Select(o => o.Value))}");
            if (s.Type == "bool") sb.AppendLine("# Allowed: true | false");
            values.TryGetValue(s.Key, out var v);
            sb.AppendLine($"{s.Key}={v ?? s.Default}");
        }
        File.WriteAllText(PathFor(p, r.Id), sb.ToString());
    }

    /// <summary>Locked (from a recognized game file) beats stored beats default.</summary>
    public static Dictionary<string, string> Effective(
        Recipe r, IReadOnlyDictionary<string, string> stored, IReadOnlyDictionary<string, string>? locked)
    {
        var d = new Dictionary<string, string>();
        foreach (var s in r.AllSettings())
        {
            if (locked != null && locked.TryGetValue(s.Key, out var l)) d[s.Key] = l;
            else if (stored.TryGetValue(s.Key, out var st)) d[s.Key] = st;
            else d[s.Key] = s.Default;
        }
        return d;
    }
}
