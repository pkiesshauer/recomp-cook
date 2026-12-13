using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace RecompCook;

/// <summary>
/// <c>--run … --launcher</c>: a build run by a game launcher (Quiver, RecompLauncher) as a game's setup step.
/// Prints only <c>progress 0.4 What it's doing</c> lines and, when it fails, what the player can do about it.
/// No folder paths: a launcher may send the last lines of a failed setup to its makers. Everything else is in the report.
/// </summary>
public static class LauncherMode
{
    // Share of the bar for what comes before the recipe's own steps.
    const double Checked = 0.05, ImageReady = 0.20;
    // Ninja and friends: "[123/4567] Compiling…"
    static readonly Regex CountRx = new(@"^\s*\[(\d+)/(\d+)\]", RegexOptions.Compiled);

    static readonly object Gate = new();
    static double fraction;
    static string text = "";
    static string printed = "";

    static void Report(double f, string t)
    {
        lock (Gate)
        {
            fraction = Math.Clamp(Math.Max(f, fraction), 0, 1); // never backwards
            text = t;
            var line = FormattableString.Invariant($"progress {fraction:0.000} {text}");
            if (line == printed) return;
            printed = line;
            Console.WriteLine(line);
        }
    }

    static int Fail(int code, string message)
    {
        lock (Gate) Console.Error.WriteLine(message);
        return code;
    }

    /// <summary>
    /// A wrong game file: tells the launcher which of its inputs to ask for again ("wrong-input &lt;id&gt; &lt;reason&gt;",
    /// recomplauncher.json's prepare step), then the reason on its own for any other launcher. Packages made by
    /// pack-quiver.ps1 call their one input "game".
    /// </summary>
    static int WrongInput(Recipe r, string reason, string? recipeInput = null)
    {
        lock (Gate) Console.WriteLine($"wrong-input game {reason}");
        return Fail(4, reason);
    }

    sealed class Texts : IProgress<string>
    {
        public void Report(string value) => LauncherMode.Report(0.02, value);
    }

    public static async Task<int> RunAsync(string recipeArg, string? input, string output, Dictionary<string, string> sets, bool? route)
    {
        // Launchers read UTF-8, whatever this PC's own code page is.
        var utf8 = new System.Text.UTF8Encoding(false);
        Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = true });
        Console.SetError(new StreamWriter(Console.OpenStandardError(), utf8) { AutoFlush = true });
        try { return await BuildAsync(recipeArg, input, output, sets, route); }
        catch (Exception ex)
        {
            // Its message can hold folder paths, so it goes into a file.
            try { File.WriteAllText(Path.Combine(AppPaths.Init(launcher: true).Data, "last-error.txt"), ex.ToString()); } catch { }
            var why = ex is IOException or UnauthorizedAccessException
                ? "A file couldn't be read or written. Check that the disk isn't full and that no other program is using the game's files."
                : "Something unexpected went wrong.";
            return Fail(1, why + " The details are in last-error.txt in the " + AppPaths.LauncherFolder + " folder.");
        }
    }

    /// <summary>Launchers pass only the game file. A further file that switches on a mod (an input whose "when" is one
    /// bool setting, such as a Japanese disc) is asked for here: once, remembered for later builds, and again after a
    /// skip when the recipe updates. Returns the files to use; <paramref name="answered"/> gets the switches.</summary>
    static async Task<Dictionary<string, string>> AskExtraFilesAsync(Recipe r, RecipeStore store, string input,
        Dictionary<string, string> chosen, Dictionary<string, string> sets, Dictionary<string, string> answered)
    {
        var picked = new Dictionary<string, string>();
        var state = store.State.For(r.Id);
        foreach (var spec in r.ExtraFiles)
        {
            if (ExtraInputDialog.SwitchFor(r, spec) is not { } on || sets.ContainsKey(on.Key)) continue; // the launcher decides
            state.Files.TryGetValue(spec.Id, out var saved);
            if (!string.IsNullOrEmpty(saved) && File.Exists(saved)) { picked[spec.Id] = saved; answered[on.Key] = "true"; continue; }
            if (state.Skipped.TryGetValue(spec.Id, out var at) && at == r.Version) { answered[on.Key] = "false"; continue; }

            string? problem = string.IsNullOrEmpty(saved) ? null : $"The file chosen last time isn't there any more: {saved}";
            string? path = string.IsNullOrEmpty(saved) ? NextTo(spec, input) : saved;
            while (true)
            {
                Report(0.005, "Waiting for your answer in the Recomp Cook window");
                var file = ExtraInputDialog.Ask(r, spec, on, path, problem);
                if (file == null)
                {
                    state.Skipped[spec.Id] = r.Version;
                    state.Files.Remove(spec.Id);
                    answered[on.Key] = "false";
                    break;
                }
                if (string.Equals(Path.GetFullPath(file), input, StringComparison.OrdinalIgnoreCase))
                {
                    problem = $"That's your game file. Choose the other one: {spec.Label}.";
                    path = file;
                    continue;
                }
                Report(0.008, $"Checking {spec.Label}");
                var with = new Dictionary<string, string>(chosen) { [on.Key] = "true" };
                var check = await InputMatcher.MatchAsync(r, input, new Dictionary<string, string> { [spec.Id] = file },
                    SettingsFile.Effective(r, with, new Dictionary<string, string>()), new Texts(), CancellationToken.None);
                var mine = check.First(m => m.Spec == spec);
                if (mine.Ok && !mine.Skipped && mine.FullPath != null)
                {
                    state.Files[spec.Id] = file;
                    state.Skipped.Remove(spec.Id);
                    picked[spec.Id] = file;
                    answered[on.Key] = "true";
                    break;
                }
                problem = mine.Message;
                path = file;
            }
            store.SaveState();
        }
        return picked;
    }

    /// <summary>A likely file for <paramref name="spec"/> next to the game file, by its more specific patterns
    /// ("*musou*.iso", not just "*.iso").</summary>
    static string? NextTo(InputSpec spec, string input)
    {
        if (Path.GetDirectoryName(input) is not { } dir) return null;
        foreach (var m in spec.Match.Where(m => !System.Text.RegularExpressions.Regex.IsMatch(m, @"^\*\.[^*?/\\]+$")))
        {
            var rx = Glob.ToRegex(m);
            var hit = Directory.EnumerateFiles(dir).FirstOrDefault(f =>
                !string.Equals(Path.GetFullPath(f), input, StringComparison.OrdinalIgnoreCase) && rx.IsMatch(Path.GetFileName(f)));
            if (hit != null) return hit;
        }
        return null;
    }

    static async Task<int> BuildAsync(string recipeArg, string? input, string output, Dictionary<string, string> sets, bool? route)
    {
        Report(0, "Getting ready");
        // A launcher may take a long silence for a program that hangs.
        using var alive = new Timer(_ => { lock (Gate) Console.WriteLine(printed); }, null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));

        var paths = AppPaths.Init(launcher: true);
        RunnerFiles.Extract(paths);
        Recipe r;
        RecipeStore store;
        try
        {
            store = new RecipeStore(paths);
            r = File.Exists(recipeArg) || Directory.Exists(recipeArg)
                ? store.Import(recipeArg)
                : store.Find(recipeArg) ?? throw new ArgumentException("The recipe isn't there.");
        }
        catch (Exception ex) { return Fail(2, "This game's recipe couldn't be read" + (ex is IOException or UnauthorizedAccessException ? "." : ": " + ex.Message)); }

        var matches = new List<MatchedInput>();
        var answered = new Dictionary<string, string>(); // switches for further inputs, from the player's answers
        if (r.Inputs.Count > 0)
        {
            if (input == null) return Fail(2, "Choose your copy of the game first.");
            input = Path.GetFullPath(input);
            if (InputMatcher.PathProblem(r, input) is { } problem) return WrongInput(r, problem);
            var chosen = SettingsFile.Load(paths, r.Id);
            foreach (var kv in sets) chosen[kv.Key] = kv.Value;
            var picked = await AskExtraFilesAsync(r, store, input, chosen, sets, answered);
            foreach (var kv in answered) chosen[kv.Key] = kv.Value;
            matches = await InputMatcher.MatchAsync(r, input, picked, SettingsFile.Effective(r, chosen, new Dictionary<string, string>()), new Texts(), CancellationToken.None);
            var wrong = matches.FirstOrDefault(m => !m.Ok);
            if (wrong != null) return WrongInput(r, wrong.Message, wrong.Spec.Id);
        }

        var locked = new Dictionary<string, string>();
        foreach (var m in matches)
            foreach (var kv in m.Variant?.Set ?? new())
                locked[kv.Key] = kv.Value;
        var stored = SettingsFile.Load(paths, r.Id);
        foreach (var kv in sets) stored[kv.Key] = kv.Value;
        foreach (var kv in answered) stored[kv.Key] = kv.Value;
        var settings = SettingsFile.Effective(r, stored, locked);
        foreach (var s in r.AllSettings())
            if (s.Validate(settings[s.Key]) is { } err) return Fail(2, $"Setting '{s.Label}' {err}.");

        output = Path.GetFullPath(output);
        var fingerprint = UpToDate.Fingerprint(r, settings, matches, paths);
        if (UpToDate.IsCurrent(store, r, output, fingerprint, settings))
        {
            // An update that changed nothing the build uses: no Docker, no build.
            Report(1, "Already built from this recipe and your copy: nothing to do");
            return 0;
        }

        bool direct = route == true && r.CanBuildDirect;
        if (!direct)
        {
            var (state, message) = await DockerStatus.CheckAsync();
            if (state == DockerStatus.State.NotRunning && DockerStatus.DesktopExe() != null)
            {
                Report(0.01, "Starting Docker Desktop (this can take a minute or two)");
                (state, message) = await DockerStatus.StartAsync();
            }
            if (state != DockerStatus.State.Ok)
            {
                if (route != false && r.CanBuildDirect) direct = true;
                else if (state == DockerStatus.State.NotInstalled)
                    return Fail(3, "This game is built on your PC with Docker Desktop, which isn't installed. Install it from docker.com, restart the PC, then try again.");
                else return Fail(3, message);
            }
        }

        if (direct && !DirectDialog.Agreed(r, store))
        {
            Report(0.04, "Waiting for your answer in the Recomp Cook window");
            if (!DirectDialog.Ask(r, store)) return Fail(3, "The build was cancelled. Nothing was downloaded.");
        }

        Directory.CreateDirectory(output);
        var plan = BuildPlan.Make(store, r, settings, matches, paths, output, direct);
        UpToDate.Forget(store, r, output);

        var runner = new BuildRunner();
        double from = Checked, to = ImageReady;
        string doing = "Getting the build tools (slow the first time)";
        runner.Setup += (done, t) => Report(Math.Round(Checked + (ImageReady - Checked) * done, 3), t);
        Report(from, doing);
        runner.Step += (n, t, name) =>
        {
            double each = (1 - ImageReady) / Math.Max(t, 1);
            from = ImageReady + (n - 1) * each;
            to = from + each;
            doing = name;
            Report(from, doing);
        };
        runner.Line += l =>
        {
            var m = CountRx.Match(l);
            if (!m.Success || from < ImageReady) return;
            double done = double.Parse(m.Groups[1].Value), all = double.Parse(m.Groups[2].Value);
            if (all > 0 && done <= all) Report(Math.Round(from + (to - from) * done / all, 2), doing);
        };

        var started = DateTime.Now;
        int code = await runner.RunAsync(new RunRequest(r, input ?? "", output, settings, matches, paths.Runner, direct), CancellationToken.None);
        ReportWriter.Write(new RunReport
        {
            Recipe = r, InputPath = input ?? "", OutputDir = output, Settings = settings, Inputs = matches,
            Log = runner.Log, ExitCode = code, Cancelled = runner.Cancelled, Direct = direct, Error = runner.LastError,
            SourceCommit = runner.SourceCommit, Started = started, Finished = DateTime.Now,
        }, paths, Path.Combine(paths.Data, "report"));
        if (code == 0)
        {
            UpToDate.Remember(store, r, output, plan, runner.Published, DateTime.Now - started);
            Report(0.99, "Keep the build files? Answer in the Recomp Cook window");
            var size = await Cleanup.MeasureAsync(r, direct);
            var setup = UpToDate.SettingsProgram(r, output);
            var answer = KeepDialog.Ask(r.Name, size, direct, keepAfter: 60, hasSettings: setup != null);
            if (answer.Delete)
            {
                Report(0.99, "Deleting the build files");
                await Cleanup.FreeAsync(r, direct); // the game is ready either way
                UpToDate.ForgetBuildFiles(store, r, direct);
            }
            if (answer.OpenSettings && setup != null)
            {
                // The launcher starts the game when this program ends, so it waits for the settings to be closed.
                Report(0.99, "Waiting for the game's settings to be closed");
                GameSettings.Open(setup, wait: true);
            }
            Report(1, "Done");
            return 0;
        }
        Fail(code, runner.LastError ?? "The build failed.");
        return Fail(code > 0 ? code : 1, $"The full log is build.log in {AppPaths.LauncherFolder}\\report, inside this game's folder.");
    }
}
