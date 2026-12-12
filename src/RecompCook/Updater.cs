using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace RecompCook;

/// <summary>A newer release of a recipe, from the GitHub repository its recipe.json names in "updates".</summary>
/// <summary>A newer release of a recipe, from the GitHub repository its recipe.json names in "updates".
/// <paramref name="AppVersion"/> and <paramref name="AppNotes"/>: the newer Recomp Cook it brings, and what changed in
/// it since this one, when the release text names it.</summary>
public sealed record UpdateInfo(string Version, string Notes, string PackageUrl, string PackageName, long Size, string? Sha256,
    string? AppVersion = null, string? AppNotes = null);

/// <summary>
/// Updates a recipe from its repository's latest GitHub release: a .zip with the .recipe and, usually,
/// the RecompCook.exe it was tested with. A newer app replaces this one: Windows can't overwrite a running
/// program but can rename it, so this exe becomes RecompCook.exe.old and the new one starts in its place.
/// </summary>
public static class Updater
{
    public const string FinishArg = "--finish-update";
    static readonly Regex RepoName = new(@"^[A-Za-z0-9-]+/[A-Za-z0-9._-]+$");
    static readonly HttpClient Http = MakeClient();

    static HttpClient MakeClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("RecompCook/" + AppInfo.Version);
        return http;
    }

    public static bool IsRepo(string? s) => s != null && RepoName.IsMatch(s);

    /// <summary>For tests: another server that answers like api.github.com.</summary>
    static string Api => Environment.GetEnvironmentVariable("RECOMPCOOK_UPDATE_API")?.TrimEnd('/') ?? "https://api.github.com";

    public static bool IsNewer(string candidate, string current) =>
        System.Version.TryParse(candidate, out var a) && System.Version.TryParse(current, out var b) && Full(a) > Full(b);

    /// <summary>1.2 and 1.2.0.0 are the same version.</summary>
    static System.Version Full(System.Version v) =>
        new(v.Major, v.Minor, Math.Max(v.Build, 0), Math.Max(v.Revision, 0));

    /// <summary>Null when there's nothing newer, or nothing to check (no "updates", or a dev folder).</summary>
    public static async Task<UpdateInfo?> CheckAsync(Recipe r, CancellationToken ct)
    {
        if (r.IsLinked || !IsRepo(r.Updates)) return null;
        using var req = new HttpRequestMessage(HttpMethod.Get, $"{Api}/repos/{r.Updates}/releases/latest");
        req.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var res = await Http.SendAsync(req, ct);
        if (!res.IsSuccessStatusCode) return null; // no release yet, offline, rate limited: try again next start
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
        var root = doc.RootElement;
        var version = (root.GetProperty("tag_name").GetString() ?? "").TrimStart('v');
        if (!IsNewer(version, r.Version)) return null;
        foreach (var asset in root.GetProperty("assets").EnumerateArray())
        {
            var name = asset.GetProperty("name").GetString() ?? "";
            if (!name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) continue;
            string? sha = null;
            if (asset.TryGetProperty("digest", out var d) && d.GetString() is string digest && digest.StartsWith("sha256:"))
                sha = digest[7..];
            var notes = root.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "";
            var (appVersion, appNotes) = await AppNotesAsync(notes, ct);
            return new UpdateInfo(version, notes, asset.GetProperty("browser_download_url").GetString()!, name,
                asset.GetProperty("size").GetInt64(), sha, appVersion, appNotes);
        }
        return null;
    }

    /// <summary>A recipe release's text names the app it comes with, as "Recomp Cook 0.9.0 (https://github.com/owner/name/releases/tag/v0.9.0)".</summary>
    static readonly Regex AppLink = new(@"Recomp Cook (\d+(?:\.\d+){1,3}) \(https://github\.com/([A-Za-z0-9-]+/[A-Za-z0-9._-]+)/releases/tag/v\1\)");

    /// <summary>When the release brings a newer Recomp Cook: its version, and the notes of each app release since
    /// this one, newest first. Nulls when it doesn't, or the notes can't be read (the update works without them).</summary>
    static async Task<(string?, string?)> AppNotesAsync(string recipeNotes, CancellationToken ct)
    {
        var m = AppLink.Match(recipeNotes);
        if (!m.Success || !IsNewer(m.Groups[1].Value, AppInfo.Version)) return (null, null);
        var target = m.Groups[1].Value;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{Api}/repos/{m.Groups[2].Value}/releases?per_page=30");
            req.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var res = await Http.SendAsync(req, ct);
            if (!res.IsSuccessStatusCode) return (target, null);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
            var parts = doc.RootElement.EnumerateArray()
                .Select(rel => (Tag: (rel.GetProperty("tag_name").GetString() ?? "").TrimStart('v'),
                                Body: rel.TryGetProperty("body", out var bb) ? bb.GetString() ?? "" : ""))
                .Where(rel => IsNewer(rel.Tag, AppInfo.Version) && !IsNewer(rel.Tag, target))
                .OrderByDescending(rel => Full(System.Version.Parse(rel.Tag)))
                .Select(rel => $"Recomp Cook {rel.Tag}:\n{ShortNotes(rel.Body)}")
                .ToList();
            if (parts.Count == 0) return (target, null);
            var text = string.Join("\n\n", parts);
            return (target, text.Length > 1500 ? text[..1500] + "…" : text);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return (target, null); }
    }

    /// <summary>The release notes without the build footer (everything after a line with ---).</summary>
    public static string ShortNotes(string notes)
    {
        var lines = notes.Replace("\r\n", "\n").Split('\n');
        var cut = Array.FindIndex(lines, l => l.Trim() == "---");
        var text = string.Join("\n", cut < 0 ? lines : lines[..cut]).Trim();
        text = text.Replace("**", "").Replace("`", "");
        return text.Length > 1500 ? text[..1500] + "…" : text;
    }

    /// <summary>Downloads and unpacks the release into a new temporary folder, and returns that folder.</summary>
    public static async Task<string> DownloadAsync(UpdateInfo u, IProgress<double> progress, CancellationToken ct)
    {
        var dir = Path.Combine(Path.GetTempPath(), "recompcook-update-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var zip = Path.Combine(dir, "package.zip");
        using (var res = await Http.GetAsync(u.PackageUrl, HttpCompletionOption.ResponseHeadersRead, ct))
        {
            res.EnsureSuccessStatusCode();
            await using var src = await res.Content.ReadAsStreamAsync(ct);
            await using var dst = File.Create(zip);
            var buf = new byte[1 << 16];
            long done = 0;
            int n;
            while ((n = await src.ReadAsync(buf, ct)) > 0)
            {
                await dst.WriteAsync(buf.AsMemory(0, n), ct);
                done += n;
                if (u.Size > 0) progress.Report(100.0 * done / u.Size);
            }
        }
        if (new FileInfo(zip).Length != u.Size)
            throw new InvalidDataException("The download is incomplete. Try again.");
        if (u.Sha256 != null)
        {
            await using var f = File.OpenRead(zip);
            using var sha256 = SHA256.Create();
            var have = Convert.ToHexString(await sha256.ComputeHashAsync(f, ct)).ToLowerInvariant();
            if (have != u.Sha256.ToLowerInvariant())
                throw new InvalidDataException("The download doesn't match the release's checksum. Try again.");
        }
        var unpacked = Path.Combine(dir, "package");
        ZipFile.ExtractToDirectory(zip, unpacked);
        File.Delete(zip);
        return dir;
    }

    public static string? RecipeIn(string dir) =>
        Directory.GetFiles(Path.Combine(dir, "package"), "*.recipe").FirstOrDefault();

    /// <summary>The package's RecompCook.exe, when it is newer than this one.</summary>
    public static string? NewerAppIn(string dir)
    {
        var exe = Path.Combine(dir, "package", "RecompCook.exe");
        if (!File.Exists(exe)) return null;
        var v = FileVersionInfo.GetVersionInfo(exe).FileVersion;
        return v != null && IsNewer(v, AppInfo.Version) ? exe : null;
    }

    /// <summary>Puts the new exe in this one's place and starts it with FinishArg and the update folder.
    /// Throws, with this exe left in place, if the folder can't be written to.</summary>
    public static void ReplaceAndRestart(string newExe, string dir)
    {
        var self = Environment.ProcessPath ?? throw new InvalidOperationException("Can't tell where Recomp Cook is.");
        var old = self + ".old";
        if (File.Exists(old)) File.Delete(old);
        File.Move(self, old);
        try { File.Copy(newExe, self); }
        catch
        {
            try { if (File.Exists(self)) File.Delete(self); } catch { }
            File.Move(old, self);
            throw;
        }
        var start = new ProcessStartInfo(self) { UseShellExecute = false };
        start.ArgumentList.Add(FinishArg);
        start.ArgumentList.Add(dir);
        Process.Start(start);
    }

    /// <summary>Removes what an update left behind: the previous exe (once it has closed) and the download.</summary>
    public static void CleanUp(string? dir)
    {
        _ = Task.Run(async () =>
        {
            var old = (Environment.ProcessPath ?? "") + ".old";
            for (var i = 0; i < 30 && File.Exists(old); i++)
            {
                try { File.Delete(old); } catch { await Task.Delay(500); }
            }
            // The previous app may still be closing and holding the download for a moment: try for a while.
            if (dir != null && Path.GetFileName(dir).StartsWith("recompcook-update-"))
                for (var i = 0; i < 30 && Directory.Exists(dir); i++)
                {
                    try { Directory.Delete(dir, true); } catch { await Task.Delay(500); }
                }
            // Downloads left by an earlier update that couldn't clean up (more than a day old).
            try
            {
                foreach (var d in Directory.EnumerateDirectories(Path.GetTempPath(), "recompcook-update-*"))
                    if (!string.Equals(d.TrimEnd('\\'), dir?.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)
                        && Directory.GetLastWriteTimeUtc(d) < DateTime.UtcNow.AddDays(-1))
                        try { Directory.Delete(d, true); } catch { }
            }
            catch { }
        });
    }
}
