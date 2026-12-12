using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace RecompCook;

public static class ProcessRunner
{
    /// <summary>Runs docker with the given arguments, streaming stdout+stderr lines.</summary>
    /// <param name="holdInput">Keeps docker's input open for as long as this app lives, so the container can tell when it's gone.</param>
    public static Task<int> DockerAsync(
        IEnumerable<string> args, Action<string> onLine, CancellationToken ct, Action? onCancel = null, bool holdInput = false)
    {
        var psi = new ProcessStartInfo("docker");
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["DOCKER_CLI_HINTS"] = "false";
        return RunAsync(psi, onLine, ct, onCancel, holdInput);
    }

    /// <summary>Runs a program without a window, streaming stdout+stderr lines.</summary>
    public static async Task<int> RunAsync(ProcessStartInfo psi, Action<string> onLine, CancellationToken ct,
        Action? onCancel = null, bool holdInput = false, Action<Process>? started = null)
    {
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        psi.RedirectStandardOutput = psi.RedirectStandardError = true;
        psi.RedirectStandardInput = holdInput;
        psi.StandardOutputEncoding = psi.StandardErrorEncoding = Encoding.UTF8;

        using var p = new Process { StartInfo = psi };
        p.OutputDataReceived += (_, e) => { if (e.Data != null) onLine(e.Data); };
        p.ErrorDataReceived += (_, e) => { if (e.Data != null) onLine(e.Data); };
        p.Start();
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        try { started?.Invoke(p); }
        catch { try { p.Kill(entireProcessTree: true); } catch { } throw; }

        using var reg = ct.Register(() => Task.Run(() =>
        {
            try { onCancel?.Invoke(); } catch { }
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
        }));
        await p.WaitForExitAsync();
        p.WaitForExit(); // flush remaining output events
        return p.ExitCode;
    }
}

public static class DockerStatus
{
    public enum State { Checking, Ok, NotInstalled, NotRunning, WrongMode }

    public static async Task<(State, string)> CheckAsync()
    {
        try
        {
            var lines = new List<string>();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            int code = await ProcessRunner.DockerAsync(
                new[] { "info", "--format", "{{.OSType}}" }, l => { lock (lines) lines.Add(l); }, cts.Token);
            if (cts.IsCancellationRequested)
                return (State.NotRunning, "Docker isn't responding. Restart Docker Desktop, then click 'Check again'.");
            if (code != 0)
                return (State.NotRunning, "Docker Desktop is installed but not running.");
            var os = lines.Select(l => l.Trim()).LastOrDefault(l => l.Length > 0);
            if (os != "linux")
                return (State.WrongMode, "Docker is set to Windows containers. Right-click the Docker icon in the taskbar and choose 'Switch to Linux containers…'.");
            return (State.Ok, "Docker is running.");
        }
        catch (Win32Exception)
        {
            return (State.NotInstalled, "Docker Desktop isn't installed. Install it from docker.com, restart the PC, then click 'Check again'.");
        }
    }

    /// <summary>Starts Docker Desktop and waits until it answers, for up to three minutes.</summary>
    public static async Task<(State, string)> StartAsync()
    {
        var exe = DesktopExe();
        if (exe == null) return (State.NotRunning, "Docker is installed but not running. Start it, then try again.");
        try { Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true }); }
        catch (Exception ex) { return (State.NotRunning, "Couldn't start Docker Desktop: " + ex.Message); }
        var until = DateTime.UtcNow.AddMinutes(3);
        while (DateTime.UtcNow < until)
        {
            await Task.Delay(3000);
            var (s, m) = await CheckAsync();
            if (s is State.Ok or State.WrongMode) return (s, m);
        }
        return (State.NotRunning, "Docker Desktop didn't finish starting. Open it from the Start menu, wait until it says it's running, then try again.");
    }

    public static string? DesktopExe()
    {
        foreach (var root in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"C:\Program Files" })
        {
            var p = Path.Combine(root, "Docker", "Docker", "Docker Desktop.exe");
            if (File.Exists(p)) return p;
        }
        return null;
    }
}

public sealed record RunRequest(
    Recipe Recipe,
    string InputPath,
    string OutputDir,
    IReadOnlyDictionary<string, string> Settings,
    IReadOnlyList<MatchedInput> Inputs,
    string RunnerDir,
    bool Direct = false);

/// <summary>Runs a recipe: builds its image and runs the build container, or runs it without Docker.</summary>
public sealed class BuildRunner
{
    static readonly Regex Ansi = new(@"\x1B\[[0-9;?]*[ -/]*[@-~]", RegexOptions.Compiled);
    static readonly Regex StepRx = new(@"^##step (\d+)/(\d+) ?(.*)$", RegexOptions.Compiled);

    readonly object gate = new();
    readonly List<string> log = new();
    string? buildError;

    public event Action<string>? Line;
    public event Action<string>? Phase;
    public event Action<int, int, string>? Step;
    /// <summary>How far the tool downloads are (0 to 1), when building without Docker.</summary>
    public event Action<double, string>? Setup;

    public string? LastError { get; private set; }
    public string? SourceCommit { get; private set; }
    /// <summary>The names build.sh published into the output folder.</summary>
    public List<string> Published { get; } = new();
    public bool Cancelled { get; private set; }
    public IReadOnlyList<string> Log { get { lock (gate) return log.ToList(); } }

    void Emit(string s)
    {
        lock (gate) log.Add(s);
        Line?.Invoke(s);
    }

    void Handle(string raw, bool fromContainer)
    {
        var line = Ansi.Replace(raw, "");
        if (!fromContainer)
        {
            if (line.StartsWith("ERROR:") || line.Contains("failed to solve")) buildError ??= line.Trim();
            Emit(line);
            return;
        }
        if (line.StartsWith("##"))
        {
            var m = StepRx.Match(line);
            if (m.Success)
            {
                int n = int.Parse(m.Groups[1].Value), t = int.Parse(m.Groups[2].Value);
                Step?.Invoke(n, t, m.Groups[3].Value);
                Emit($"=== Step {n}/{t}: {m.Groups[3].Value}");
                return;
            }
            if (line.StartsWith("##error ")) { LastError ??= line[8..]; Emit("ERROR: " + line[8..]); return; }
            if (line.StartsWith("##warn ")) { Emit("WARNING: " + line[7..]); return; }
            if (line.StartsWith("##source ")) { SourceCommit = line[9..].Trim(); Emit("Source commit: " + SourceCommit); return; }
            if (line.StartsWith("##published ")) { lock (Published) Published.Add(line[12..].Trim()); return; }
            if (line == "##done") return;
        }
        Emit(line);
    }

    public static string MountPath(string p)
    {
        var f = Path.GetFullPath(p);
        return f.Length > 3 ? f.TrimEnd('\\', '/') : f;
    }

    public async Task<int> RunAsync(RunRequest q, CancellationToken ct)
    {
        var r = q.Recipe;
        Emit($"Recomp Cook {AppInfo.Version}: {r.Name} v{r.Version}");
        if (q.Direct) return await RunDirectAsync(q, ct);

        // 1. Build (or reuse cached) image with the toolchain.
        Phase?.Invoke("Preparing the build environment (the first time this can take a while)…");
        await ProcessRunner.DockerAsync(new[] { "rm", "-f", r.ContainerName }, _ => { }, CancellationToken.None);
        Emit($"> docker build -t {r.ImageTag} \"{r.Dir}\"");
        var buildArgs = new[] { "build", "--progress=plain", "-t", r.ImageTag, r.Dir };
        int code = await ProcessRunner.DockerAsync(buildArgs, l => Handle(l, false), ct);
        if (ct.IsCancellationRequested) return Cancel();
        if (code != 0 && buildError?.Contains("already exists") == true)
        {
            // An earlier, cancelled build finished saving the same image at the same moment. Retrying uses the cache.
            Emit("Retrying: another build of this image finished at the same time.");
            buildError = null;
            code = await ProcessRunner.DockerAsync(buildArgs, l => Handle(l, false), ct);
            if (ct.IsCancellationRequested) return Cancel();
        }
        if (code != 0)
        {
            LastError = "Setting up the build environment failed"
                        + (buildError != null ? $": {buildError}" : ". Check your internet connection, or the recipe may need fixing.");
            Emit("ERROR: " + LastError);
            return code;
        }

        // 2. Run the build container.
        Phase?.Invoke("Starting the build…");
        var args = new List<string>
        {
            "run", "--rm", "-i", "-e", "RECOMP_WATCH=1", "--name", r.ContainerName,
            "-v", $"{MountPath(q.OutputDir)}:/output",
            "-v", $"{r.CacheVolume}:/work",
            "-v", $"{MountPath(q.RunnerDir)}:/recomp:ro",
            "-v", $"{MountPath(r.Dir)}:/recipe:ro",
        };
        if (!string.IsNullOrEmpty(q.InputPath))
        {
            // A picked file is shared on its own, not the folder around it.
            var target = r.PicksFile ? "/input/" + Path.GetFileName(q.InputPath) : "/input";
            args.Add("-v");
            args.Add($"{MountPath(q.InputPath)}:{target}:ro");
            // Optional extra inputs found next to a picked file are shared one by one as well.
            if (r.PicksFile)
                foreach (var m in q.Inputs.Where(m => m.FullPath != null && m.Spec != r.Inputs[0]))
                {
                    args.Add("-v");
                    args.Add($"{MountPath(m.FullPath!)}:/input/{Path.GetFileName(m.FullPath)}:ro");
                }
        }
        foreach (var kv in Variables(q)) { args.Add("-e"); args.Add($"{kv.Key}={kv.Value ?? ""}"); }
        args.Add(r.ImageTag);
        args.Add("bash");
        args.Add("/recomp/entrypoint.sh");

        Emit($"> docker run {r.ImageTag}");
        code = await ProcessRunner.DockerAsync(args, l => Handle(l, true), ct, () => KillContainer(r.ContainerName), holdInput: true);
        if (ct.IsCancellationRequested) return Cancel();
        if (code != 0 && LastError == null)
        {
            LastError = code switch
            {
                125 => "Docker couldn't start the build container. See the log for details.",
                137 => "The build was stopped by the system, most likely because it ran out of memory.",
                _ => $"The build failed (exit code {code}).",
            };
            Emit("ERROR: " + LastError);
        }
        return code;
    }

    int Cancel()
    {
        Cancelled = true;
        Emit("Cancelled.");
        return -1;
    }

    /// <summary>What build.sh gets to know about this run.</summary>
    static IEnumerable<KeyValuePair<string, string?>> Variables(RunRequest q)
    {
        static KeyValuePair<string, string?> Set(string k, string? v) => new(k, v);
        var r = q.Recipe;
        yield return Set("RECIPE_ID", r.Id);
        yield return Set("RECIPE_VERSION", r.Version);
        yield return Set("RECIPE_REPO", r.Source.Repo);
        yield return Set("RECIPE_COMMIT", r.Source.Commit);
        foreach (var kv in q.Settings) yield return Set(kv.Key, kv.Value);
        foreach (var m in q.Inputs.Where(m => m.ContainerPath != null))
        {
            var name = "INPUT_" + m.Spec.Id.ToUpperInvariant();
            yield return Set(name, q.Direct ? DirectBuild.Slashes(m.FullPath!) : m.ContainerPath);
            yield return Set(name + "_VARIANT", m.Variant?.Label);
            yield return Set(name + "_SHA1", m.Hashes.TryGetValue("sha1", out var sha1) ? sha1 : null);
            // Where the file lives on this PC, for programs that should find it after the build.
            yield return Set(name + "_HOST", m.FullPath);
        }
    }

    async Task<int> RunDirectAsync(RunRequest q, CancellationToken ct)
    {
        int code = 1;
        try
        {
            Phase?.Invoke("Preparing the build tools…");
            code = await DirectBuild.RunAsync(q, Variables(q), (f, t) => Setup?.Invoke(f, t), t => Phase?.Invoke(t), Emit, l => Handle(l, true), ct);
            if (ct.IsCancellationRequested) return Cancel();
            if (code != 0) LastError ??= $"The build failed (exit code {code}).";
        }
        catch (Exception) when (ct.IsCancellationRequested) { return Cancel(); }
        catch (InvalidDataException ex) { LastError = ex.Message; } // written for the player
        catch (Exception ex)
        {
            // Its own message can hold folder paths, which a launcher might pass on. The log has it.
            Emit(ex.ToString());
            LastError = ex is IOException or UnauthorizedAccessException
                ? "A file couldn't be read or written. Check that the disk isn't full and that no virus scanner is blocking the build tools."
                : "The build tools couldn't be started. A virus scanner may be blocking them.";
        }
        if (code != 0 && LastError != null) Emit("ERROR: " + LastError);
        return code;
    }

    public static void KillContainer(string name)
    {
        try
        {
            var psi = new ProcessStartInfo("docker")
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            psi.ArgumentList.Add("kill");
            psi.ArgumentList.Add(name);
            using var p = Process.Start(psi);
            p?.WaitForExit(15000);
        }
        catch { }
    }
}
