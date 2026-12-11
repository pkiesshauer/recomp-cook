using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace RecompCook;

/// <param name="Bin">Folders inside the unpacked tool that go on the build's PATH.</param>
/// <param name="Root">The folder the download wraps everything in, if it has one.</param>
/// <param name="Variable">Environment variable that tells the recipe where the tool is.</param>
public sealed record Tool(string Id, string Name, string Version, string From, string Url, string Sha256, long Bytes,
    string[] Bin, string Root = "", string? Variable = null);

/// <summary>
/// The tools for building without Docker. All are portable: unpacked into one folder, nothing is installed.
/// The list is fixed in the app, with a checksum for each download. A recipe can only pick from it by name.
/// </summary>
public static class Toolbox
{
    // Keep llvm-mingw at the version in the recipes' Dockerfiles, so both ways build the same thing.
    static readonly Tool Git = new("git", "Git for Windows", "2.56.1.2", "github.com/git-for-windows",
        "https://github.com/git-for-windows/git/releases/download/v2.56.1.windows.2/PortableGit-2.56.1.2-64-bit.7z.exe",
        "61c3b2828a05e801c8b0f70abfd6df3d8af8c25dfd117d96aadb28f6f326f391", 69576064, new[] { @"ucrt64\bin", @"usr\bin" });

    static readonly Tool[] Others =
    {
        new("llvm-mingw", "LLVM-MinGW compiler", "20261006", "github.com/mstorsjo",
            "https://github.com/mstorsjo/llvm-mingw/releases/download/20261006/llvm-mingw-20261006-ucrt-x86_64.zip",
            "317492c456aa27ee607a5919f1d2d38dcdc1112516a24d0bf4b00d078f52d17a", 190836485, new[] { "bin" },
            "llvm-mingw-20261006-ucrt-x86_64", "LLVM_MINGW_DIR"),
        new("cmake", "CMake", "4.5.1", "github.com/Kitware",
            "https://github.com/Kitware/CMake/releases/download/v4.5.1/cmake-4.5.1-windows-x86_64.zip",
            "bfe6eadb245dc8213e0d3feea316b520cb2aae92f5667ffd76059ba6b05c430c", 56581138, new[] { "bin" }, "cmake-4.5.1-windows-x86_64"),
        new("ninja", "Ninja", "1.13.2", "github.com/ninja-build",
            "https://github.com/ninja-build/ninja/releases/download/v1.13.2/ninja-win.zip",
            "07fc8261b42b20e71d1720b39068c2e14ffcee6396b76fb7a795fb460b78dc65", 291570, new[] { "" }),
        new("python", "Python", "3.13.17", "python.org",
            "https://www.python.org/ftp/python/3.13.17/python-3.13.17-embed-amd64.zip",
            "9e35319bffedab8b36ad44d8f377cb4f1733bcec257a0b6d04d94f01486ddb38", 11441267, new[] { "" }),
    };

    /// <summary>What a recipe needs. Git is always in it: it brings the shell that runs build.sh.</summary>
    public static List<Tool> For(Recipe r) =>
        Others.Where(t => r.Direct.Contains(t.Id)).Append(Git).ToList();

    public static bool Knows(string id) => id == Git.Id || Others.Any(t => t.Id == id);

    static string? home;

    /// <summary>
    /// Where tools and work files go. Not in the player's profile: some build tools can't handle an umlaut or a long path,
    /// and a user name can have either. Only this Windows user may write here, because programs are run from it.
    /// </summary>
    public static string Home => home ??= FindHome();

    static string FindHome()
    {
        var me = WindowsIdentity.GetCurrent().User!;
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var parent = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        var own = Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(me.Value)))[..8].ToLowerInvariant();
        foreach (var name in new[] { "RecompCook", "RecompCook-" + own })
        {
            var dir = new DirectoryInfo(Path.Combine(parent, name));
            if (!dir.Exists)
            {
                var security = new DirectorySecurity();
                security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                foreach (var who in new[] { me, system, admins })
                    security.AddAccessRule(new FileSystemAccessRule(who, FileSystemRights.FullControl,
                        InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
                dir.Create(security);
                return dir.FullName;
            }
            // Another Windows user's folder, or one somebody prepared for us, isn't used.
            var owner = dir.GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier));
            if (me.Equals(owner) || admins.Equals(owner)) return dir.FullName;
        }
        throw new IOException("The folder for the build tools belongs to another Windows user.");
    }

    public static string ToolsDir => Path.Combine(Home, "tools");
    static string Unpacked(Tool t) => Path.Combine(ToolsDir, t.Id + "-" + t.Version);
    public static string DirOf(Tool t) => Path.Combine(Unpacked(t), t.Root);
    /// <summary>Written last, so a tool that was only half unpacked doesn't count. (Renaming the folder instead fails
    /// while a virus scanner still looks at the new files.)</summary>
    static string Ready(Tool t) => Path.Combine(Unpacked(t), ".recomp-cook-ready");
    public static bool Has(Tool t) => File.Exists(Ready(t));

    /// <summary>Downloads, checks and unpacks whatever is missing.</summary>
    public static async Task InstallAsync(Recipe r, Action<double, string> progress, Action<string> log, CancellationToken ct)
    {
        var missing = For(r).Where(t => !Has(t)).ToList();
        if (missing.Count == 0) return;
        Directory.CreateDirectory(ToolsDir);

        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("RecompCook");
        double all = missing.Sum(t => t.Bytes), before = 0;
        foreach (var t in missing)
        {
            var file = Path.Combine(ToolsDir, "download" + Path.GetExtension(t.Url));
            var dir = Unpacked(t);
            await Files.PatientlyAsync(() => Files.Delete(dir), ct); // an earlier run may not have finished
            log($"Downloading {t.Name} {t.Version} from {t.Url}");
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    var sum = await DownloadAsync(http, t, file, done => progress((before + done) / all,
                        $"Downloading the build tools: {t.Name} ({(before + done) / 1e6:0} of {all / 1e6:0} MB)"), ct);
                    if (sum == t.Sha256) break;
                    throw new InvalidDataException($"The download of {t.Name} isn't the file it should be, so it wasn't used. Try again later, or check whether something changes your downloads.");
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && attempt < 3
                                           && ex is HttpRequestException or IOException or OperationCanceledException)
                {
                    log($"Trying again: {ex.Message}");
                    await Task.Delay(3000 * attempt, ct);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or OperationCanceledException)
                {
                    throw new InvalidDataException($"{t.Name} couldn't be downloaded. Check your internet connection, then try again.", ex);
                }
            }
            before += t.Bytes;
            progress(before / all, $"Unpacking {t.Name}");
            log($"Checksum is right. Unpacking {t.Name}");
            if (t.Url.EndsWith(".exe"))
            {
                // Git for Windows' own self-extracting archive.
                var lines = new List<string>();
                var psi = new System.Diagnostics.ProcessStartInfo(file);
                psi.ArgumentList.Add("-y");
                psi.ArgumentList.Add("-o" + dir);
                int code = await ProcessRunner.RunAsync(psi, l => { lock (lines) lines.Add(l); }, ct);
                ct.ThrowIfCancellationRequested();
                if (code != 0) throw new IOException($"{t.Name} couldn't be unpacked (code {code}).");
            }
            else await Task.Run(() => ZipFile.ExtractToDirectory(file, dir), ct);
            // The embeddable Python ignores the folder of the script it runs while this file is there.
            if (t.Id == "python")
                foreach (var pth in Directory.GetFiles(dir, "*._pth")) File.Delete(pth);
            if (!Directory.Exists(Path.Combine(dir, t.Root, t.Bin[0]))) throw new IOException($"{t.Name} was unpacked, but something is missing.");
            File.WriteAllText(Ready(t), t.Sha256);
            await Files.PatientlyAsync(() => Files.Delete(file), ct);
        }
    }

    static async Task<string> DownloadAsync(HttpClient http, Tool t, string file, Action<double> progress, CancellationToken ct)
    {
        // Give up when nothing arrives for a minute, however long the whole download takes.
        using var quiet = CancellationTokenSource.CreateLinkedTokenSource(ct);
        quiet.CancelAfter(TimeSpan.FromMinutes(1));
        using var answer = await http.GetAsync(t.Url, HttpCompletionOption.ResponseHeadersRead, quiet.Token);
        answer.EnsureSuccessStatusCode();
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var from = await answer.Content.ReadAsStreamAsync(quiet.Token);
        await using var to = File.Create(file);
        var buffer = new byte[1 << 17];
        long done = 0, shown = 0;
        int n;
        while ((n = await from.ReadAsync(buffer, quiet.Token)) > 0)
        {
            quiet.CancelAfter(TimeSpan.FromMinutes(1));
            sha.AppendData(buffer, 0, n);
            await to.WriteAsync(buffer.AsMemory(0, n), quiet.Token);
            done += n;
            if (done > t.Bytes) break; // not the file we know
            if (done - shown > 2_000_000) { shown = done; progress(done); }
        }
        return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
    }
}

public static class Files
{
    /// <summary>Tries for a while: virus scanners hold new files for a moment.</summary>
    public static async Task PatientlyAsync(Action what, CancellationToken ct)
    {
        for (int attempt = 1; ; attempt++)
        {
            try { await Task.Run(what, ct); return; }
            catch (Exception ex) when (attempt < 20 && ex is IOException or UnauthorizedAccessException) { await Task.Delay(500, ct); }
        }
    }

    /// <summary>Deletes a file or folder, read-only files (git makes them) included. Links are removed, not followed.</summary>
    public static void Delete(string path)
    {
        if (File.Exists(path)) { File.SetAttributes(path, FileAttributes.Normal); File.Delete(path); return; }
        if (!Directory.Exists(path)) return;
        foreach (var f in new DirectoryInfo(path).EnumerateFileSystemInfos())
        {
            if (f is DirectoryInfo && (f.Attributes & FileAttributes.ReparsePoint) == 0) Delete(f.FullName);
            else
            {
                if ((f.Attributes & FileAttributes.ReadOnly) != 0) f.Attributes &= ~FileAttributes.ReadOnly;
                f.Delete();
            }
        }
        Directory.Delete(path);
    }

    public static double Size(string path) => !Directory.Exists(path) ? 0 :
        new DirectoryInfo(path).EnumerateFiles("*", new EnumerationOptions
        {
            RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint,
        }).Sum(f => (double)f.Length);

    public static void Copy(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var d in Directory.GetDirectories(from)) Copy(d, Path.Combine(to, Path.GetFileName(d)));
        foreach (var f in Directory.GetFiles(from)) File.Copy(f, Path.Combine(to, Path.GetFileName(f)), true);
    }
}
