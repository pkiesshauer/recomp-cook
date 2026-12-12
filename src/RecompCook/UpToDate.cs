using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace RecompCook;

/// <summary>
/// Whether a game is already built from exactly this: the recipe's build files, the runner scripts, the source it
/// names, the game files and the settings. A release that changes none of them (a new app, a new version number,
/// a README) then builds nothing. Steps inside build.sh skip themselves the same way (lib.sh's stage_* helpers).
/// </summary>
public static class UpToDate
{
    /// <summary>Recipe fields that don't change what's built.</summary>
    static readonly string[] Ignored = { "version", "tested", "notes", "name", "description" };

    public static string Fingerprint(Recipe r, IReadOnlyDictionary<string, string> settings,
        IEnumerable<MatchedInput> inputs, AppPaths paths)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Add(string s) => sha.AppendData(Encoding.UTF8.GetBytes(s + "\n"));
        void Files(string label, string dir)
        {
            foreach (var f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal))
            {
                var rel = Path.GetRelativePath(dir, f).Replace('\\', '/');
                if (label == "recipe" && rel == "recipe.json") continue;
                Add($"{label} {rel} {Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f)))}");
            }
        }

        Add("recomp-cook-build 1");
        Files("recipe", r.Dir);
        Files("runner", paths.Runner);
        Add($"recipe.json {string.Join(" ", RecipeJsonWithout(r))}");
        foreach (var kv in settings.Where(kv => kv.Key != BuiltIn.CleanBuild).OrderBy(kv => kv.Key, StringComparer.Ordinal))
            Add($"setting {kv.Key}={kv.Value}");
        foreach (var m in inputs.OrderBy(m => m.Spec.Id, StringComparer.Ordinal))
            // The path too: builds may write it into the game's settings, so the game finds a moved disc.
            Add($"input {m.Spec.Id} {m.FullPath} {(m.Hashes.TryGetValue("sha1", out var h) ? h : "-")}");
        return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
    }

    /// <summary>recipe.json without the fields that don't change the build, as its other fields' JSON text.</summary>
    static IEnumerable<string> RecipeJsonWithout(Recipe r)
    {
        var text = File.ReadAllText(Path.Combine(r.Dir, "recipe.json"));
        var doc = System.Text.Json.JsonDocument.Parse(text, new System.Text.Json.JsonDocumentOptions
        {
            CommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true,
        });
        return doc.RootElement.EnumerateObject()
            .Where(p => !Ignored.Contains(p.Name, StringComparer.OrdinalIgnoreCase))
            .OrderBy(p => p.Name, StringComparer.Ordinal)
            .Select(p => p.Name + "=" + p.Value.GetRawText());
    }

    static string Key(string output) => Path.GetFullPath(output).TrimEnd('\\', '/').ToLowerInvariant();

    /// <summary>
    /// True when the output was built from this fingerprint and what was built is still there. Never for a clean
    /// build, nor for a recipe folder the author is editing.
    /// </summary>
    public static bool IsCurrent(RecipeStore store, Recipe r, string output, string fingerprint,
        IReadOnlyDictionary<string, string> settings)
    {
        if (r.IsLinked) return false;
        if (settings.TryGetValue(BuiltIn.CleanBuild, out var clean) && clean == "true") return false;
        if (!store.State.For(r.Id).Builds.TryGetValue(Key(output), out var b)) return false;
        return b.Fingerprint == fingerprint && b.Items.Count > 0
            && b.Items.All(i => File.Exists(Path.Combine(output, i)) || Directory.Exists(Path.Combine(output, i)));
    }

    public static void Remember(RecipeStore store, Recipe r, string output, string fingerprint, IEnumerable<string> items)
    {
        var list = items.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var builds = store.State.For(r.Id).Builds;
        if (list.Count == 0) builds.Remove(Key(output)); // a recipe that doesn't say what it made can't be checked
        else builds[Key(output)] = new BuildRecord { Fingerprint = fingerprint, Items = list, Built = DateTime.Now };
        store.SaveState();
    }

    public static void Forget(RecipeStore store, Recipe r, string output)
    {
        if (store.State.For(r.Id).Builds.Remove(Key(output))) store.SaveState();
    }

    /// <summary>The recipe's settings program in this output folder, if it names one and it's there.</summary>
    public static string? SettingsProgram(Recipe r, string output)
    {
        if (string.IsNullOrWhiteSpace(r.SettingsProgram)) return null;
        var full = Path.GetFullPath(Path.Combine(output, r.SettingsProgram));
        var root = Path.GetFullPath(output).TrimEnd('\\') + "\\";
        return full.StartsWith(root, StringComparison.OrdinalIgnoreCase) && File.Exists(full) ? full : null;
    }
}

public static class GameSettings
{
    /// <summary>Starts the game's settings program from its own folder; waits for it to close when asked.</summary>
    public static void Open(string exe, bool wait)
    {
        try
        {
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe)
            {
                WorkingDirectory = Path.GetDirectoryName(exe)!, UseShellExecute = true,
            });
            if (wait) p?.WaitForExit();
        }
        catch { /* the game still starts */ }
    }
}
