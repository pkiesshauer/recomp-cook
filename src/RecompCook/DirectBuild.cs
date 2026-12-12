using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace RecompCook;

/// <summary>Runs a recipe's build.sh on Windows itself, with the tools from <see cref="Toolbox"/>.</summary>
public static class DirectBuild
{
    const long SpaceNeeded = 6_000_000_000;

    static string WorkRoot => Path.Combine(Toolbox.Home, "work");
    internal static string WorkDir(Recipe r) => Path.Combine(WorkRoot, r.Id);

    /// <summary>Changes whenever a file of the recipe does. Says which recipe the player agreed to run.</summary>
    public static string Fingerprint(Recipe r)
    {
        if (r.IsLinked) return "dev-folder"; // the author's own, edited all the time
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var f in Directory.GetFiles(r.Dir, "*", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal))
        {
            sha.AppendData(Encoding.UTF8.GetBytes(Path.GetRelativePath(r.Dir, f) + "\0"));
            sha.AppendData(SHA256.HashData(File.ReadAllBytes(f)));
        }
        return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
    }

    /// <summary>One direct build at a time: they share the tools, and each wants the whole processor anyway.</summary>
    static FileStream? Lock()
    {
        try { return new FileStream(Path.Combine(Toolbox.Home, "in-use"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose); }
        catch (IOException) { return null; }
    }

    public static async Task<int> RunAsync(RunRequest q, IEnumerable<KeyValuePair<string, string?>> variables,
        Action<double, string> setup, Action<string> phase, Action<string> log, Action<string> onLine, CancellationToken ct)
    {
        var r = q.Recipe;
        using var busy = Lock() ?? throw new InvalidDataException("Another build is running. Wait until it's done, then try again.");
        var work = WorkDir(r);
        var recipe = Path.Combine(Toolbox.Home, "recipe");
        var temp = Path.Combine(Toolbox.Home, "temp");

        var drive = new DriveInfo(Path.GetPathRoot(Toolbox.Home)!);
        if (!Directory.Exists(work) && drive.AvailableFreeSpace < SpaceNeeded)
            throw new InvalidDataException($"Drive {drive.Name[..2]} needs about {Cleanup.Text(SpaceNeeded)} of free space for the build. It has {Cleanup.Text(drive.AvailableFreeSpace)}.");

        await Toolbox.InstallAsync(r, setup, log, ct);
        phase("Starting the build…");
        await Files.PatientlyAsync(() =>
        {
            if (q.Settings.TryGetValue(BuiltIn.CleanBuild, out var clean) && clean == "true")
            {
                log("--> Clean build: clearing cached files");
                Files.Delete(work);
            }
            // Copies in a plain path: the recipe's own folder is wherever the app is.
            foreach (var d in new[] { recipe, temp }) Files.Delete(d);
            Directory.CreateDirectory(temp);
            Files.Copy(r.Dir, recipe);
            Files.Copy(q.RunnerDir, Path.Combine(recipe, ".recomp"));
            foreach (var sh in Directory.GetFiles(recipe, "*.sh", SearchOption.AllDirectories))
                File.WriteAllText(sh, File.ReadAllText(sh).Replace("\r\n", "\n"), new UTF8Encoding(false));
        }, ct);

        var tools = Toolbox.For(r);
        var git = Toolbox.DirOf(tools[^1]);
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var psi = new ProcessStartInfo(Path.Combine(git, @"usr\bin\bash.exe")) { WorkingDirectory = Toolbox.Home };
        foreach (var a in new[] { "--noprofile", "--norc", Slashes(Path.Combine(recipe, ".recomp", "direct.sh")) }) psi.ArgumentList.Add(a);

        // Nothing from the player's own setup: other compilers, Pythons or git settings must not change the result.
        var env = psi.Environment;
        var keep = new[] { "HTTP_PROXY", "HTTPS_PROXY", "NO_PROXY", "NUMBER_OF_PROCESSORS", "PROCESSOR_ARCHITECTURE" }
            .Select(k => (k, v: Environment.GetEnvironmentVariable(k))).Where(p => p.v != null).ToList();
        env.Clear();
        foreach (var (k, v) in keep) env[k] = v;
        env["SYSTEMROOT"] = env["WINDIR"] = windows;
        env["SYSTEMDRIVE"] = windows[..2];
        env["COMSPEC"] = Path.Combine(windows, @"System32\cmd.exe");
        env["PATHEXT"] = ".COM;.EXE;.BAT;.CMD";
        env["TEMP"] = env["TMP"] = env["HOME"] = env["USERPROFILE"] = temp;
        env["PATH"] = string.Join(';', tools.SelectMany(t => t.Bin.Select(b => Path.Combine(Toolbox.DirOf(t), b).TrimEnd('\\')))
            .Append(Path.Combine(windows, "System32")).Append(windows));
        foreach (var t in tools.Where(t => t.Variable != null)) env[t.Variable!] = Slashes(Toolbox.DirOf(t));
        env["LANG"] = "C.UTF-8";
        env["PYTHONUTF8"] = env["PYTHONNOUSERSITE"] = env["GIT_CONFIG_NOSYSTEM"] = "1";
        env["GIT_CONFIG_GLOBAL"] = "/dev/null";
        env["GIT_TERMINAL_PROMPT"] = "0";
        env["GIT_CONFIG_COUNT"] = "2";
        env["GIT_CONFIG_KEY_0"] = "core.autocrlf"; env["GIT_CONFIG_VALUE_0"] = "false";
        env["GIT_CONFIG_KEY_1"] = "core.longpaths"; env["GIT_CONFIG_VALUE_1"] = "true";
        foreach (var kv in variables) env[kv.Key] = kv.Value ?? "";
        env["RECOMP_DIRECT"] = "1";
        env["RECOMP_LIB"] = Slashes(Path.Combine(recipe, ".recomp", "lib.sh"));
        env["WORK"] = Slashes(work);
        env["OUT"] = Slashes(q.OutputDir);
        env["RECIPE"] = Slashes(recipe);

        using var job = new Job();
        log("> build.sh without Docker, in " + work);
        int code = await ProcessRunner.RunAsync(psi, onLine, ct, job.End, holdInput: true, started: p =>
        {
            job.Add(p); // direct.sh waits for this line before it starts anything
            p.StandardInput.WriteLine();
        });
        job.End(); // a compiler's helper left behind would keep files open
        return code;
    }

    public static string Slashes(string p) => Path.GetFullPath(p).Replace('\\', '/');

    // ───────────── Clean-up ─────────────

    /// <summary>This recipe's work files, and the tools too when no other recipe has work files here.</summary>
    static IEnumerable<string> Leftovers(Recipe r)
    {
        yield return WorkDir(r);
        yield return Path.Combine(Toolbox.Home, "recipe");
        yield return Path.Combine(Toolbox.Home, "temp");
        if (!Directory.Exists(WorkRoot) || Directory.GetDirectories(WorkRoot).All(d => Path.GetFileName(d) == r.Id))
            yield return Toolbox.ToolsDir;
    }

    public static Task<double> MeasureAsync(Recipe r) => Task.Run(() =>
    {
        try { return Leftovers(r).Sum(Files.Size); }
        catch { return 0; }
    });

    public static Task<bool> FreeAsync(Recipe r) => Task.Run(async () =>
    {
        try
        {
            using (var busy = Lock())
            {
                if (busy == null) return false;
                foreach (var d in Leftovers(r).ToList()) await Files.PatientlyAsync(() => Files.Delete(d), CancellationToken.None);
                if (Directory.Exists(WorkRoot) && !Directory.EnumerateFileSystemEntries(WorkRoot).Any()) Directory.Delete(WorkRoot);
            }
            return true;
        }
        catch { return false; }
    });
}

/// <summary>A Windows job: everything started inside it ends when <see cref="End"/> is called or when this app is gone, however it went.</summary>
sealed class Job : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    struct Limits
    {
        public long ProcessTime, JobTime;
        public uint Flags;
        public UIntPtr MinWorkingSet, MaxWorkingSet;
        public uint ActiveProcesses;
        public UIntPtr Affinity;
        public uint Priority, Scheduling;
        public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes;
        public UIntPtr ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern IntPtr CreateJobObjectW(IntPtr security, string? name);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool SetInformationJobObject(IntPtr job, int kind, ref Limits limits, int size);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [DllImport("kernel32.dll")] static extern bool TerminateJobObject(IntPtr job, uint code);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);

    readonly object gate = new();
    IntPtr handle;

    public Job()
    {
        handle = CreateJobObjectW(IntPtr.Zero, null);
        var limits = new Limits { Flags = 0x2000 }; // kill on close
        if (handle == IntPtr.Zero || !SetInformationJobObject(handle, 9, ref limits, Marshal.SizeOf<Limits>())) throw new Win32Exception();
    }

    public void Add(Process p) { if (!AssignProcessToJobObject(handle, p.Handle)) throw new Win32Exception(); }
    public void End() { lock (gate) if (handle != IntPtr.Zero) TerminateJobObject(handle, 1); }
    public void Dispose() { lock (gate) { CloseHandle(handle); handle = IntPtr.Zero; } }
}
