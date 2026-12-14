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

public sealed record RunRequest(
    Recipe Recipe,
    string InputPath,
    string OutputDir,
    IReadOnlyDictionary<string, string> Settings,
    IReadOnlyList<MatchedInput> Inputs,
    string RunnerDir);

/// <summary>Runs a recipe's build.sh with the portable tools (see <see cref="DirectBuild"/>).</summary>
public sealed class BuildRunner
{
    static readonly Regex Ansi = new(@"\x1B\[[0-9;?]*[ -/]*[@-~]", RegexOptions.Compiled);
    static readonly Regex StepRx = new(@"^##step (\d+)/(\d+) ?(.*)$", RegexOptions.Compiled);

    readonly object gate = new();
    readonly List<string> log = new();

    public event Action<string>? Line;
    public event Action<string>? Phase;
    public event Action<int, int, string>? Step;
    /// <summary>How far the tool downloads are (0 to 1).</summary>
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

    void Handle(string raw)
    {
        var line = Ansi.Replace(raw, "");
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

    public async Task<int> RunAsync(RunRequest q, CancellationToken ct)
    {
        var r = q.Recipe;
        Emit($"Recomp Cook {AppInfo.Version}: {r.Name} v{r.Version}");
        int code = 1;
        try
        {
            Phase?.Invoke("Preparing the build tools…");
            code = await DirectBuild.RunAsync(q, Variables(q), (f, t) => Setup?.Invoke(f, t), t => Phase?.Invoke(t), Emit, Handle, ct);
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
        foreach (var m in q.Inputs.Where(m => m.RelPath != null && m.FullPath != null))
        {
            var name = "INPUT_" + m.Spec.Id.ToUpperInvariant();
            yield return Set(name, DirectBuild.Slashes(m.FullPath!));
            yield return Set(name + "_VARIANT", m.Variant?.Label);
            yield return Set(name + "_SHA1", m.Hashes.TryGetValue("sha1", out var sha1) ? sha1 : null);
            // Where the file lives on this PC, for programs that should find it after the build.
            yield return Set(name + "_HOST", m.FullPath);
        }
    }
}
