using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace RecompCook;

public sealed class MatchedInput
{
    public InputSpec Spec { get; init; } = null!;
    public string? FullPath { get; init; }
    public string? RelPath { get; init; }
    public InputVariant? Variant { get; init; }
    public bool Ok { get; init; }
    public string Message { get; init; } = "";
    /// <summary>Technical detail for the command line, such as the hashes of rejected files.</summary>
    public string? Detail { get; init; }
    public IReadOnlyDictionary<string, string> Hashes { get; init; } = new Dictionary<string, string>();
    /// <summary>Not used with the current settings (its "when" doesn't hold): nothing to show or pass on.</summary>
    public bool Skipped { get; init; }
    public string? ContainerPath => RelPath == null ? null : "/input/" + RelPath.Replace('\\', '/');
}

public static class InputMatcher
{
    static readonly ConcurrentDictionary<string, Dictionary<string, string>> HashCache = new();
    static string? hashFile;

    /// <summary>Keeps file hashes between runs, by path, size and time, so a 2.5 GB disc isn't read again on every update.</summary>
    public static void UseHashFile(string file)
    {
        hashFile = file;
        try
        {
            var saved = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string>>>(File.ReadAllText(file));
            foreach (var kv in saved ?? new()) HashCache.TryAdd(kv.Key, kv.Value);
        }
        catch { /* none yet, or unreadable: hash again */ }
    }

    static void SaveHashes()
    {
        if (hashFile == null) return;
        try
        {
            // Only files that still exist as they were, at most 100.
            var keep = HashCache.Where(kv => StillThere(kv.Key)).Take(100).ToDictionary(kv => kv.Key, kv => kv.Value);
            File.WriteAllText(hashFile, System.Text.Json.JsonSerializer.Serialize(keep));
        }
        catch { /* not fatal */ }
    }

    static bool StillThere(string key)
    {
        var p = key.Split('|');
        if (p.Length != 3) return false;
        var fi = new FileInfo(p[0]);
        return fi.Exists && fi.Length.ToString() == p[1] && fi.LastWriteTimeUtc.Ticks.ToString() == p[2];
    }

    /// <summary>Why this path can't be used as the recipe's input, or null if it can.</summary>
    public static string? PathProblem(Recipe recipe, string path)
    {
        if (recipe.PicksFile)
        {
            if (File.Exists(path)) return null;
            return Directory.Exists(path)
                ? $"Choose the game file itself ({string.Join(", ", recipe.Inputs[0].FileTypes)}), not the folder it is in."
                : "That game file doesn't exist.";
        }
        if (Directory.Exists(path)) return null;
        return File.Exists(path) ? "Choose the folder your game files are in, not a single file." : "That game files folder doesn't exist.";
    }

    /// <summary><paramref name="path"/> is a folder to search, or the file itself when the recipe picks a file.
    /// <paramref name="picked"/>: files the player chose for further inputs, by id; an input without one is looked
    /// for next to the game file. <paramref name="settings"/> decide which inputs are used (their "when").</summary>
    public static async Task<List<MatchedInput>> MatchAsync(
        Recipe recipe, string path, IReadOnlyDictionary<string, string>? picked, IReadOnlyDictionary<string, string>? settings,
        IProgress<string>? progress, CancellationToken ct)
    {
        progress?.Report("Looking at your game files…");
        var files = new List<(string Full, string Rel)>();
        var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
        string? PickedFor(InputSpec spec)
        {
            if (!recipe.PicksFile) return null;
            if (spec == recipe.Inputs[0]) return Path.GetFullPath(path);
            return spec.Pick == "file" && picked != null && picked.TryGetValue(spec.Id, out var p) && !string.IsNullOrWhiteSpace(p)
                ? Path.GetFullPath(p.Trim()) : null;
        }
        var pickedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (recipe.PicksFile)
        {
            files.Add((Path.GetFullPath(path), Path.GetFileName(path)));
            pickedFiles.Add(Path.GetFullPath(path));
            // A further input picked on its own is shared in a folder named after it, so names can't collide.
            foreach (var spec in recipe.ExtraFiles)
                if (PickedFor(spec) is { } p && File.Exists(p) && pickedFiles.Add(p))
                    files.Add((p, spec.Id + "/" + Path.GetFileName(p)));
            // Inputs without a picked file (such as a second disc) are looked for next to the game file.
            if (recipe.Inputs.Count > 1 && Path.GetDirectoryName(Path.GetFullPath(path)) is { } dir)
                foreach (var f in Directory.EnumerateFiles(dir))
                    if (!pickedFiles.Contains(Path.GetFullPath(f)))
                        files.Add((Path.GetFullPath(f), Path.GetFileName(f)));
        }
        else foreach (var f in Directory.EnumerateFiles(path, "*", opts))
        {
            ct.ThrowIfCancellationRequested();
            files.Add((f, Path.GetRelativePath(path, f).Replace('\\', '/')));
            if (files.Count >= 50_000) break;
        }

        var results = new List<MatchedInput>();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var spec in recipe.Inputs)
        {
            if (!spec.AppliesTo(settings))
            {
                results.Add(new MatchedInput { Spec = spec, Ok = true, Skipped = true, Message = $"{spec.Label}: not used with these settings." });
                continue;
            }
            var mine = PickedFor(spec);
            if (mine != null && !File.Exists(mine))
            {
                results.Add(new MatchedInput { Spec = spec, Ok = false, Message = $"{spec.Label}: the file you chose doesn't exist ({mine})." });
                continue;
            }
            // What the player sees: the name of a picked file, or the path found in a folder.
            string Shown(string rel) => mine != null ? Path.GetFileName(rel) : rel;
            var patterns = spec.Match.Select(m => (Glob: m.Replace('\\', '/'), Rx: Glob.ToRegex(m))).ToList();
            // Earlier patterns win (e.g. "*.cue" before "*.bin"), then shallower, then by name.
            int Rank((string Full, string Rel) f) => patterns.FindIndex(p => p.Rx.IsMatch(p.Glob.Contains('/') ? f.Rel : Path.GetFileName(f.Full)));
            // A picked file is for its own input only; an input without one looks at the files next to the game file.
            var candidates = files
                .Where(f => !used.Contains(f.Full))
                .Where(f => !recipe.PicksFile || (mine != null ? string.Equals(f.Full, mine, StringComparison.OrdinalIgnoreCase) : !pickedFiles.Contains(f.Full)))
                .Where(f => Rank(f) >= 0)
                .OrderBy(Rank)
                .ThenBy(f => f.Rel.Count(c => c == '/'))
                .ThenBy(f => f.Rel, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (candidates.Count == 0)
            {
                results.Add(new MatchedInput
                {
                    Spec = spec,
                    Ok = !spec.Required,
                    Message = !spec.Required ? $"{spec.Label}: not provided (optional)."
                        : spec.Pick == "file" && spec != recipe.Inputs[0] ? $"Choose your {spec.Label} ({string.Join(", ", spec.FileTypes)})."
                        : $"{spec.Label}: no matching file found (looking for {string.Join(", ", spec.Match)}).",
                });
                continue;
            }

            if (spec.Variants.Count == 0)
            {
                var c = candidates[0];
                var h = await HashAsync(c.Full, new[] { "sha1" }, progress, ct);
                used.Add(c.Full);
                results.Add(new MatchedInput
                {
                    Spec = spec, FullPath = c.Full, RelPath = c.Rel, Ok = true, Hashes = h,
                    Message = $"{spec.Label}: {Shown(c.Rel)}" + (candidates.Count > 1 ? $" (first of {candidates.Count} matching files)" : ""),
                });
                continue;
            }

            var algos = spec.Variants.SelectMany(v => v.Algorithms()).Append("sha1").Distinct().ToArray();
            MatchedInput? found = null;
            var tried = new List<string>();
            foreach (var c in candidates)
            {
                var h = await HashAsync(c.Full, algos, progress, ct);
                var v = spec.Variants.FirstOrDefault(v => v.Matches(h));
                if (v != null)
                {
                    used.Add(c.Full);
                    found = new MatchedInput
                    {
                        Spec = spec, FullPath = c.Full, RelPath = c.Rel, Variant = v, Ok = true, Hashes = h,
                        Message = $"{spec.Label}: {Shown(c.Rel)}, recognized as {v.Label}",
                    };
                    break;
                }
                tried.Add($"{Shown(c.Rel)} (SHA-1 {h["sha1"]})");
            }
            if (found == null && !spec.Required)
            {
                // An optional input in the wrong version is left out, not an error.
                results.Add(new MatchedInput
                {
                    Spec = spec, Ok = true,
                    Message = $"{spec.Label}: not found (optional). " + (tried.Count == 1 ? $"{Path.GetFileName(candidates[0].Rel)} isn't" : $"None of {tried.Count} files is")
                              + $" {string.Join(" or ", spec.Variants.Select(v => v.Label))}.",
                    Detail = "Checked: " + string.Join("; ", tried.Take(5)),
                });
                continue;
            }
            var which = tried.Count == 1
                ? $"{Path.GetFileName(candidates[0].Rel)} isn't"
                : $"None of the {tried.Count} files that could be it is";
            results.Add(found ?? new MatchedInput
            {
                Spec = spec,
                Ok = false,
                Message = $"{spec.Label}: {which} the right version. It has to be: {string.Join(" or ", spec.Variants.Select(v => v.Label))}. "
                          + "Other regions, and changed or damaged copies, don't work.",
                Detail = "Checked: " + string.Join("; ", tried.Take(5)),
            });
        }
        return results;
    }

    static async Task<Dictionary<string, string>> HashAsync(
        string path, string[] algos, IProgress<string>? progress, CancellationToken ct)
    {
        var fi = new FileInfo(path);
        var key = $"{fi.FullName}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}";
        if (HashCache.TryGetValue(key, out var cached) && algos.All(cached.ContainsKey)) return cached;

        var hashers = algos.ToDictionary(a => a, a => IncrementalHash.CreateHash(a switch
        {
            "sha1" => HashAlgorithmName.SHA1,
            "md5" => HashAlgorithmName.MD5,
            "sha256" => HashAlgorithmName.SHA256,
            _ => throw new ArgumentException("Unknown hash " + a),
        }));
        try
        {
            var buf = new byte[1 << 20];
            long done = 0;
            int lastPct = -1;
            bool big = fi.Length > (64L << 20);
            if (big) progress?.Report($"Checking {fi.Name}…");
            await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20,
                FileOptions.SequentialScan | FileOptions.Asynchronous);
            int n;
            while ((n = await fs.ReadAsync(buf, ct)) > 0)
            {
                foreach (var h in hashers.Values) h.AppendData(buf, 0, n);
                done += n;
                if (big)
                {
                    int pct = (int)(done * 100 / fi.Length);
                    if (pct != lastPct) { lastPct = pct; progress?.Report($"Checking {fi.Name}… {pct}%"); }
                }
            }
            var result = hashers.ToDictionary(kv => kv.Key, kv => Convert.ToHexString(kv.Value.GetHashAndReset()).ToLowerInvariant());
            HashCache[key] = result;
            if (big) SaveHashes();
            return result;
        }
        finally
        {
            foreach (var h in hashers.Values) h.Dispose();
        }
    }
}

public static class Glob
{
    /// <summary>* = within one folder, ** = any depth, ? = one character. Case-insensitive.</summary>
    public static Regex ToRegex(string glob)
    {
        var g = glob.Replace('\\', '/');
        var sb = new StringBuilder("^");
        for (int i = 0; i < g.Length; i++)
        {
            char c = g[i];
            if (c == '*')
            {
                if (i + 1 < g.Length && g[i + 1] == '*')
                {
                    i++;
                    if (i + 1 < g.Length && g[i + 1] == '/') { i++; sb.Append("(?:.*/)?"); }
                    else sb.Append(".*");
                }
                else sb.Append("[^/]*");
            }
            else if (c == '?') sb.Append("[^/]");
            else sb.Append(Regex.Escape(c.ToString()));
        }
        sb.Append('$');
        return new Regex(sb.ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }
}
