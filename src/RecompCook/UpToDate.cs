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
    static readonly string[] Ignored = { "version", "tested", "notes", "name", "description", "steps", "quickTime", "updates" };

    /// <summary>What a build is made from, by name: "recipe FILE", "runner FILE", "recipe.json FIELD",
    /// "setting KEY", "input ID" (its checksum) and "input-path ID". The fingerprint is their hash; keeping them
    /// as well tells what changed since a build (<see cref="BuildPlan"/>).</summary>
    public static SortedDictionary<string, string> Parts(Recipe r, IReadOnlyDictionary<string, string> settings,
        IEnumerable<MatchedInput> inputs, AppPaths paths)
    {
        var parts = new SortedDictionary<string, string>(StringComparer.Ordinal) { ["app"] = "recomp-cook-build 2" };
        void Files(string label, string dir)
        {
            foreach (var f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(dir, f).Replace('\\', '/');
                if (label == "recipe" && rel == "recipe.json") continue;
                parts[$"{label} {rel}"] = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f)));
            }
        }
        Files("recipe", r.Dir);
        Files("runner", paths.Runner);
        foreach (var (name, value) in RecipeJsonWithout(r)) parts["recipe.json " + name] = value;
        foreach (var kv in settings.Where(kv => kv.Key != BuiltIn.CleanBuild))
            parts["setting " + kv.Key] = kv.Value;
        foreach (var m in inputs.Where(m => !m.Skipped))
        {
            parts["input " + m.Spec.Id] = m.Hashes.TryGetValue("sha1", out var h) ? h : "-";
            // The path too: builds may write it into the game's settings, so the game finds a moved disc.
            parts["input-path " + m.Spec.Id] = m.FullPath ?? "-";
        }
        return parts;
    }

    public static string Fingerprint(IReadOnlyDictionary<string, string> parts) => Hash(parts);

    public static string Fingerprint(Recipe r, IReadOnlyDictionary<string, string> settings,
        IEnumerable<MatchedInput> inputs, AppPaths paths) => Hash(Parts(r, settings, inputs, paths));

    public static string Hash(IEnumerable<KeyValuePair<string, string>> parts)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var kv in parts.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            sha.AppendData(Encoding.UTF8.GetBytes($"{kv.Key}\t{kv.Value}\n"));
        return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
    }

    /// <summary>recipe.json without the fields that don't change the build, as its other fields' JSON text.</summary>
    static IEnumerable<(string Name, string Value)> RecipeJsonWithout(Recipe r)
    {
        var text = File.ReadAllText(Path.Combine(r.Dir, "recipe.json"));
        using var doc = System.Text.Json.JsonDocument.Parse(text, new System.Text.Json.JsonDocumentOptions
        {
            CommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true,
        });
        return doc.RootElement.EnumerateObject()
            .Where(p => !Ignored.Contains(p.Name, StringComparer.OrdinalIgnoreCase))
            .Select(p => (p.Name, p.Value.GetRawText()))
            .ToList();
    }

    internal static string Key(string output) => Path.GetFullPath(output).TrimEnd('\\', '/').ToLowerInvariant();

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

    /// <summary>After a good build: what the output folder and the build files now hold, and how long it took.</summary>
    public static void Remember(RecipeStore store, Recipe r, string output, BuildPlan plan, IEnumerable<string> items, TimeSpan took)
    {
        var state = store.State.For(r.Id);
        var list = items.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var parts = new Dictionary<string, string>(plan.Parts);
        var steps = plan.Steps.ToDictionary(s => s.Step.Id, s => s.Key);
        if (list.Count == 0) state.Builds.Remove(Key(output)); // a recipe that doesn't say what it made can't be checked
        else state.Builds[Key(output)] = new BuildRecord
        {
            Fingerprint = plan.Fingerprint, Items = list, Built = DateTime.Now, Parts = parts,
            Steps = plan.Steps.Where(s => !s.Step.InBuildFiles).ToDictionary(s => s.Step.Id, s => s.Key),
        };
        state.BuildFiles[plan.Route] = new BuildRecord
        {
            Fingerprint = plan.Fingerprint, Built = DateTime.Now, Parts = parts,
            Steps = plan.Steps.Where(s => s.Step.InBuildFiles).ToDictionary(s => s.Step.Id, s => s.Key),
        };
        // A time is only worth keeping when it's known which steps it was for.
        if (!plan.Clean && !plan.Unsure && !plan.Built) state.Times[plan.TimesKey] = Math.Round(took.TotalSeconds);
        store.SaveState();
    }

    /// <summary>The build files were deleted: steps kept there have to run again.</summary>
    public static void ForgetBuildFiles(RecipeStore store, Recipe r, bool direct)
    {
        if (store.State.For(r.Id).BuildFiles.Remove(direct ? "direct" : "docker")) store.SaveState();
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
