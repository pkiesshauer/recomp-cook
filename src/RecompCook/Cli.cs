using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace RecompCook;

/// <summary>
/// Headless mode for recipe authors:
///   RecompCook.exe --run &lt;recipe id | folder | .recipe&gt; --input PATH --output DIR [--set KEY=VALUE]... [--check]
/// </summary>
public static class Cli
{
    [DllImport("kernel32.dll")] static extern bool AttachConsole(int pid);

    const string Usage =
        "Usage: RecompCook.exe --run <recipe id | recipe folder | file.recipe> [--input <folder or file>] [--input-<id> <file>]... --output <dir> [--set KEY=VALUE]... [--check] [--direct | --docker] [--free-space] [--launcher]";

    sealed class LineProgress : IProgress<string>
    {
        string? last;
        public void Report(string value) { if (value != last) { last = value; Console.WriteLine("    " + value); } }
    }

    public static async Task<int> RunAsync(string[] args)
    {
        if (!Console.IsOutputRedirected) AttachConsole(-1);

        string? recipeArg = null, input = null, output = null;
        bool checkOnly = false, launcher = false, freeSpace = false;
        bool? route = null; // true: without Docker
        var sets = new Dictionary<string, string>();
        var files = new Dictionary<string, string>(); // --input-<id> <file>: further inputs picked as files
        try
        {
            for (int i = 1; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--input": input = args[++i]; break;
                    case "--output": output = args[++i]; break;
                    case "--check": checkOnly = true; break;
                    case "--launcher": launcher = true; break;
                    case "--direct": route = true; break;
                    case "--docker": route = false; break;
                    case "--free-space": freeSpace = true; break;
                    case var a when a.StartsWith("--input-") && a.Length > 8:
                        files[a[8..]] = args[++i];
                        break;
                    case "--set":
                        var kv = args[++i];
                        int eq = kv.IndexOf('=');
                        if (eq <= 0) throw new ArgumentException("--set needs KEY=VALUE");
                        sets[kv[..eq]] = kv[(eq + 1)..];
                        break;
                    default:
                        if (recipeArg != null || args[i].StartsWith("--")) throw new ArgumentException("Unexpected argument: " + args[i]);
                        recipeArg = args[i];
                        break;
                }
            }
        }
        catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException)
        {
            Console.Error.WriteLine(ex.Message);
            Console.Error.WriteLine(Usage);
            return 2;
        }
        if (recipeArg == null || (output == null && !checkOnly))
        {
            Console.Error.WriteLine(Usage);
            return 2;
        }

        if (launcher)
        {
            if (output == null) { Console.Error.WriteLine(Usage); return 2; }
            return await LauncherMode.RunAsync(recipeArg, input, output, sets, route);
        }

        var paths = AppPaths.Init();
        RunnerFiles.Extract(paths);
        var store = new RecipeStore(paths);
        Recipe r;
        try
        {
            r = File.Exists(recipeArg) || Directory.Exists(recipeArg)
                ? store.Import(recipeArg)
                : store.Find(recipeArg) ?? throw new ArgumentException($"No installed recipe with id '{recipeArg}'.");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("Recipe error: " + ex.Message);
            return 2;
        }
        Console.WriteLine($"Recipe:  {r.Name} v{r.Version}  ({r.Dir})");

        bool direct = route == true;
        if (direct)
        {
            if (!r.CanBuildDirect) { Console.Error.WriteLine("This recipe only works with Docker."); return 2; }
            var tools = Toolbox.For(r);
            Console.WriteLine("Docker:  not used. Tools: " + string.Join(", ", tools.Select(t => $"{t.Name} {t.Version}{(Toolbox.Has(t) ? "" : " (to download)")}")));
        }
        else
        {
            var (ds, dm) = await DockerStatus.CheckAsync();
            Console.WriteLine("Docker:  " + dm);
            if (ds != DockerStatus.State.Ok)
            {
                // Never by itself: it downloads tools and runs the recipe without a sandbox.
                if (r.CanBuildDirect) Console.WriteLine("This recipe also works without Docker: add --direct.");
                return 3;
            }
        }

        var matches = new List<MatchedInput>();
        if (r.Inputs.Count == 0)
        {
            input = "";
            Console.WriteLine("Inputs:  none needed");
        }
        else
        {
            if (input == null) { Console.Error.WriteLine("This recipe needs --input " + (r.PicksFile ? "<the game file>." : "<folder with the game files>.")); return 2; }
            input = Path.GetFullPath(input);
            if (InputMatcher.PathProblem(r, input) is { } problem) { Console.Error.WriteLine($"{problem} ({input})"); return 2; }
            Console.WriteLine("Inputs:");
            var chosen = SettingsFile.Load(paths, r.Id);
            foreach (var kv in sets) chosen[kv.Key] = kv.Value;
            matches = await InputMatcher.MatchAsync(r, input, files, SettingsFile.Effective(r, chosen, new Dictionary<string, string>()), new LineProgress(), CancellationToken.None);
            foreach (var m in matches.Where(m => !m.Skipped))
            {
                Console.WriteLine($"  [{(m.Ok ? "ok" : "!!")}] {m.Message}");
                if (m.Detail != null) Console.WriteLine("       " + m.Detail);
            }
            if (matches.Any(m => !m.Ok)) return 4;
        }

        var locked = new Dictionary<string, string>();
        foreach (var m in matches)
            foreach (var kv in m.Variant?.Set ?? new())
                locked[kv.Key] = kv.Value;
        var stored = SettingsFile.Load(paths, r.Id);
        foreach (var kv in sets) stored[kv.Key] = kv.Value;
        var settings = SettingsFile.Effective(r, stored, locked);
        Console.WriteLine("Settings:");
        bool bad = false;
        foreach (var s in r.AllSettings())
        {
            var err = s.Validate(settings[s.Key]);
            Console.WriteLine($"  {s.Key}={settings[s.Key]}{(err != null ? "   <-- " + err : "")}");
            bad |= err != null;
        }
        if (bad) return 2;

        output = Path.GetFullPath(output!);
        var plan = BuildPlan.Make(store, r, settings, matches, paths, output, direct);
        Console.WriteLine("Plan:");
        foreach (var line in plan.Details(r).Split('\n')) Console.WriteLine("  " + line.TrimEnd('\r'));
        if (checkOnly) { Console.WriteLine("Check passed."); return 0; }
        if (plan.Built)
        {
            Console.WriteLine("Already built from this recipe, game file and settings: nothing to do. Add --set CLEAN_BUILD=true to build anyway.");
            Console.WriteLine("RESULT: SUCCESS (up to date)");
            return 0;
        }
        Directory.CreateDirectory(output);
        UpToDate.Forget(store, r, output);

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
        var runner = new BuildRunner();
        runner.Line += Console.WriteLine;
        runner.Phase += p => Console.WriteLine("==> " + p);
        var started = DateTime.Now;
        int code = await runner.RunAsync(new RunRequest(r, input ?? "", output, settings, matches, paths.Runner, direct), cts.Token);
        var dir = ReportWriter.Write(new RunReport
        {
            Recipe = r, InputPath = input ?? "", OutputDir = output, Settings = settings, Inputs = matches,
            Log = runner.Log, ExitCode = code, Cancelled = runner.Cancelled, Direct = direct, Error = runner.LastError,
            SourceCommit = runner.SourceCommit, Started = started, Finished = DateTime.Now,
        }, paths);
        if (code == 0) UpToDate.Remember(store, r, output, plan, runner.Published, DateTime.Now - started);
        Console.WriteLine(code == 0 ? "RESULT: SUCCESS" : $"RESULT: FAILED: {runner.LastError}");
        Console.WriteLine("Report:  " + dir);
        if (code == 0 && freeSpace)
        {
            var size = await Cleanup.MeasureAsync(r, direct);
            Console.WriteLine(await Cleanup.FreeAsync(r, direct) ? $"Deleted: about {Cleanup.Text(size)} of build files" : "Some build files couldn't be deleted.");
            UpToDate.ForgetBuildFiles(store, r, direct);
        }
        return code == 0 ? 0 : code > 0 ? code : 1;
    }
}
