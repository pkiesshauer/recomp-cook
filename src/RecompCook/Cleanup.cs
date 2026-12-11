using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace RecompCook;

/// <summary>
/// What a recipe leaves behind between builds. Without Docker that's in <see cref="DirectBuild"/>; with Docker: its image (the build tools), its /work volume (source and half-built
/// files), and the build cache, which keeps the tools even when the image is deleted.
/// Only this recipe's own items are removed, never a general prune: the player may use Docker for other things.
/// </summary>
public static class Cleanup
{
    static async Task<(int Code, List<string> Lines)> Docker(params string[] args)
    {
        var lines = new List<string>();
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        int code = await ProcessRunner.DockerAsync(args, l => { lock (lines) lines.Add(l); }, cts.Token);
        return (code, lines);
    }

    static string Repository(Recipe r) => r.ImageTag[..r.ImageTag.LastIndexOf(':')];

    /// <summary>About how many bytes the recipe's tools and work files take up; 0 when that's unknown.</summary>
    public static async Task<double> MeasureAsync(Recipe r, bool direct)
    {
        if (direct) return await DirectBuild.MeasureAsync(r);
        try
        {
            var (code, lines) = await Docker("system", "df", "-v", "--format", "{{json .}}");
            var json = lines.FirstOrDefault(l => l.StartsWith('{'));
            if (code != 0 || json == null) return 0;
            using var doc = JsonDocument.Parse(json);
            double Largest(string list, string key, string name, string size) =>
                doc.RootElement.GetProperty(list).EnumerateArray()
                    .Where(e => e.GetProperty(key).GetString() == name)
                    .Select(e => Bytes(e.GetProperty(size).GetString())).DefaultIfEmpty(0).Max();
            // Versions of one recipe mostly share their tools, so only the largest counts.
            return Largest("Images", "Repository", Repository(r), "Size") + Largest("Volumes", "Name", r.CacheVolume, "Size");
        }
        catch { return 0; }
    }

    /// <summary>Docker's "4.61GB" in bytes.</summary>
    static double Bytes(string? text)
    {
        var m = Regex.Match(text ?? "", @"^([\d.]+)\s*([kMGT]?)B$");
        if (!m.Success) return 0;
        return double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)
               * Math.Pow(1000, " kMGT".IndexOf(m.Groups[2].Value.Length == 0 ? ' ' : m.Groups[2].Value[0]));
    }

    public static string Text(double bytes) =>
        bytes >= 1e9 ? (bytes / 1e9).ToString("0.0", CultureInfo.CurrentCulture) + " GB"
                     : Math.Max(1, Math.Round(bytes / 1e6)).ToString(CultureInfo.CurrentCulture) + " MB";

    /// <summary>Deletes all of it. Returns false when something couldn't be deleted.</summary>
    public static async Task<bool> FreeAsync(Recipe r, bool direct)
    {
        if (direct) return await DirectBuild.FreeAsync(r);
        try
        {
            var (code, tags) = await Docker("images", "--filter", "reference=" + Repository(r), "--format", "{{.Repository}}:{{.Tag}}");
            bool ok = code == 0;

            // The image's history has the same commands as the cache entries behind it, and has to be read first.
            var commands = new HashSet<string>();
            foreach (var tag in tags.Where(t => t.StartsWith(Repository(r) + ":")))
            {
                foreach (var made in (await Docker("history", "--no-trunc", "--format", "{{.CreatedBy}}", tag)).Lines)
                {
                    var m = Regex.Match(made, @"^RUN (?:\|\d+ .*? )?(/bin/(?:ba)?sh .*?)(?: # buildkit)?$");
                    if (m.Success) commands.Add(m.Groups[1].Value.Trim());
                }
                ok &= (await Docker("image", "rm", tag)).Code == 0;
            }

            var (_, volumes) = await Docker("volume", "ls", "--format", "{{.Name}}");
            if (volumes.Contains(r.CacheVolume)) ok &= (await Docker("volume", "rm", r.CacheVolume)).Code == 0;

            // An entry can only go once the ones built on it are gone, hence the rounds.
            for (int round = 0; round < 20 && commands.Count > 0; round++)
            {
                var before = await CacheIds(commands);
                if (before.Count == 0) break;
                foreach (var id in before) await Docker("buildx", "prune", "-f", "--filter", "id=" + id);
                if ((await CacheIds(commands)).Count == before.Count) break; // something else still uses them
            }
            return ok;
        }
        catch { return false; }
    }

    static async Task<List<string>> CacheIds(HashSet<string> commands)
    {
        const string ran = "mount / from exec ";
        var ids = new List<string>();
        string id = "";
        foreach (var line in (await Docker("buildx", "du", "--verbose")).Lines)
        {
            int colon = line.IndexOf(':');
            if (colon < 0) continue;
            var value = line[(colon + 1)..].Trim();
            if (line.StartsWith("ID:")) id = value;
            else if (line.StartsWith("Description:") && value.StartsWith(ran) && commands.Contains(value[ran.Length..].Trim())) ids.Add(id);
        }
        return ids;
    }
}
