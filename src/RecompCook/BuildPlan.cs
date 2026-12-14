using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace RecompCook;

/// <summary>One of the recipe's slow steps: whether Run does it again, and why.</summary>
/// <summary><paramref name="Unsure"/>: the app hasn't noted what was done before (an older version built it), so the
/// step may or may not run again.</summary>
public sealed record StepPlan(BuildStep Step, string Key, bool Redo, IReadOnlyList<string> Reasons, bool Unsure = false);

/// <summary>
/// What Run will do, before it starts: nothing (already built), a quick build, or one that redoes slow steps such as
/// compiling the game. It compares the fingerprint's parts with those of the last good build: the output folder's
/// for most steps, the build files' for steps kept there (<see cref="BuildStep.InBuildFiles"/>).
/// </summary>
public sealed class BuildPlan
{
    public string Fingerprint { get; init; } = "";
    public IReadOnlyDictionary<string, string> Parts { get; init; } = new Dictionary<string, string>();
    public string Route { get; init; } = "";
    public bool Built { get; init; }
    public bool First { get; init; }
    public bool Clean { get; init; }
    public IReadOnlyList<StepPlan> Steps { get; init; } = Array.Empty<StepPlan>();
    /// <summary>Other changes since the last build; they need no slow step.</summary>
    public IReadOnlyList<string> Other { get; init; } = Array.Empty<string>();
    public string? Time { get; init; }
    public bool Measured { get; init; }

    public IEnumerable<StepPlan> Redo => Steps.Where(s => s.Redo);
    public bool Unsure => Steps.Any(s => s.Unsure);
    public string TimesKey => Route + "|" + string.Join(",", Redo.Select(s => s.Step.Id));

    public static BuildPlan Make(RecipeStore store, Recipe r, IReadOnlyDictionary<string, string> settings,
        IEnumerable<MatchedInput> inputs, AppPaths paths, string output)
    {
        var parts = UpToDate.Parts(r, settings, inputs, paths);
        var fingerprint = UpToDate.Fingerprint(parts);
        const string route = "direct"; // the key the build records are kept under (Docker builds used "docker")
        var state = store.State.For(r.Id);
        bool clean = settings.TryGetValue(BuiltIn.CleanBuild, out var c) && c == "true";

        if (UpToDate.IsCurrent(store, r, output, fingerprint, settings))
            return new BuildPlan { Fingerprint = fingerprint, Parts = parts, Route = route, Built = true };

        state.Builds.TryGetValue(UpToDate.Key(output), out var inOutput);
        state.BuildFiles.TryGetValue(route, out var inFiles);
        // Build files deleted outside the app: what was kept there is gone.
        if (inFiles != null && !Directory.Exists(DirectBuild.WorkDir(r))) inFiles = null;

        var steps = new List<StepPlan>();
        foreach (var step in r.Steps.Where(s => s.AppliesTo(settings)))
        {
            var key = StepKey(step, parts);
            var record = step.InBuildFiles ? inFiles : inOutput;
            var reasons = new List<string>();
            bool unsure = false;
            bool anyBuild = state.Builds.Count > 0 || state.BuildFiles.Count > 0;
            if (clean) reasons.Add("Clean build is ticked");
            else if (record == null && step.InBuildFiles && Directory.Exists(DirectBuild.WorkDir(r)))
            {
                // Built before, but by a version that didn't note what the build files hold.
                unsure = true;
                reasons.Add("Recomp Cook hasn't noted yet what the build files hold");
            }
            else if (record == null)
                reasons.Add(step.InBuildFiles ? (anyBuild ? "the build files were deleted" : "first build") : "not built in this folder yet");
            else if (record.Parts == null)
            {
                unsure = true;
                reasons.Add("built by an older Recomp Cook, which didn't note this");
            }
            else if (!record.Steps.TryGetValue(step.Id, out var was))
            {
                // Left out last time, most likely by its "when": say which setting brought it back.
                var why = Changes(r, record.Parts, parts, (step.When ?? new()).Keys.Select(k => "setting " + k)).ToList();
                reasons.AddRange(why.Count > 0 ? why : new[] { "not done in the last build" });
            }
            else if (was != key)
            {
                var changed = Changes(r, record.Parts, parts, step.DependsOn.Select(PartName)).ToList();
                reasons.AddRange(changed.Count > 0 ? changed : new[] { "something it depends on changed" });
            }
            steps.Add(new StepPlan(step, key, reasons.Count > 0, reasons, unsure));
        }

        // Changes that no slow step depends on: they still need a build, a quick one.
        var stepParts = r.Steps.SelectMany(s => s.DependsOn.Select(PartName)).ToHashSet(StringComparer.Ordinal);
        var other = inOutput?.Parts == null ? new List<string>()
            : Changes(r, inOutput.Parts, parts, parts.Keys.Concat(inOutput.Parts.Keys).Distinct().Where(k => !stepParts.Contains(k))).ToList();

        var plan = new BuildPlan
        {
            Fingerprint = fingerprint, Parts = parts, Route = route, Clean = clean, Steps = steps, Other = other,
            First = inOutput == null && steps.All(s => s.Redo && !s.Unsure),
        };
        // Not known which steps run: a range from the quick build to the slowest of them.
        var unsureSteps = steps.Where(s => s.Unsure).ToList();
        if (unsureSteps.Count > 0)
        {
            var longest = steps.Where(s => s.Redo).Select(s => s.Step.Time).FirstOrDefault(t => t.Length > 0);
            var sure = steps.Where(s => s.Redo && !s.Unsure).Select(s => s.Step.Time).FirstOrDefault(t => t.Length > 0) ?? r.QuickTime;
            return Copy(plan, sure != null && longest != null && sure != longest ? $"{sure}, or {longest} if needed" : longest ?? sure, measured: false);
        }
        // How long: as last time on this PC for the same steps, else the slowest step's estimate.
        if (state.Times.TryGetValue(plan.TimesKey, out var secs))
            return Copy(plan, Duration(secs), measured: true);
        var slowest = plan.Redo.Select(s => s.Step.Time).FirstOrDefault(t => t.Length > 0);
        return Copy(plan, slowest ?? r.QuickTime, measured: false);
    }

    static BuildPlan Copy(BuildPlan p, string? time, bool measured) => new()
    {
        Fingerprint = p.Fingerprint, Parts = p.Parts, Route = p.Route, Built = p.Built, First = p.First, Clean = p.Clean,
        Steps = p.Steps, Other = p.Other, Time = time, Measured = measured,
    };

    /// <summary>"port_sources.py" → "recipe port_sources.py"; "setting X", "input X" and "recipe.json X" as they are.</summary>
    public static string PartName(string dependsOn) =>
        dependsOn.StartsWith("setting ") || dependsOn.StartsWith("input ") || dependsOn.StartsWith("recipe.json ")
            ? dependsOn : "recipe " + dependsOn.Replace('\\', '/');

    static string StepKey(BuildStep step, IReadOnlyDictionary<string, string> parts) =>
        UpToDate.Hash(step.DependsOn.Select(PartName).Distinct()
            .Select(n => new KeyValuePair<string, string>(n, parts.TryGetValue(n, out var v) ? v : "-")));

    /// <summary>What differs between two sets of parts, among <paramref name="names"/>, in words.</summary>
    static IEnumerable<string> Changes(Recipe r, IReadOnlyDictionary<string, string>? before,
        IReadOnlyDictionary<string, string> now, IEnumerable<string> names)
    {
        if (before == null) yield break;
        var recipeFiles = new List<string>();
        bool runner = false;
        foreach (var n in names.Distinct().OrderBy(n => n, StringComparer.Ordinal))
        {
            before.TryGetValue(n, out var was);
            now.TryGetValue(n, out var isNow);
            if (was == isNow) continue;
            var (kind, name) = n.IndexOf(' ') is var i and > 0 ? (n[..i], n[(i + 1)..]) : (n, "");
            switch (kind)
            {
                case "recipe": recipeFiles.Add(name); break;
                case "runner": runner = true; break;
                case "recipe.json": recipeFiles.Add("recipe.json (" + name + ")"); break;
                case "app": yield return "a new Recomp Cook"; break;
                case "setting":
                    var s = r.AllSettings().FirstOrDefault(x => x.Key == name);
                    yield return $"{s?.Label ?? name}: {Show(s, was)} → {Show(s, isNow)}";
                    break;
                case "input":
                    var label = r.Inputs.FirstOrDefault(x => x.Id == name)?.Label ?? name;
                    yield return was == null ? $"{label}: added" : isNow == null ? $"{label}: not used now" : $"{label}: a different file";
                    break;
                case "input-path":
                    var l2 = r.Inputs.FirstOrDefault(x => x.Id == name)?.Label ?? name;
                    if (was != null && isNow != null && before.GetValueOrDefault("input " + name) == now.GetValueOrDefault("input " + name))
                        yield return $"{l2}: moved";
                    break;
            }
        }
        if (recipeFiles.Count > 0)
            yield return "the recipe changed: " + string.Join(", ", recipeFiles.Take(4)) + (recipeFiles.Count > 4 ? $" and {recipeFiles.Count - 4} more" : "");
        if (runner) yield return "Recomp Cook's build scripts changed";
    }

    static string Show(SettingSpec? s, string? v) =>
        v == null ? "new" : s?.Type == "bool" ? (v == "true" ? "on" : "off")
        : s?.Options.FirstOrDefault(o => o.Value == v)?.Label is { Length: > 0 } l ? l : v.Length == 0 ? "empty" : v;

    static string Duration(double secs) =>
        secs < 90 ? $"about {Math.Max(10, Math.Round(secs / 10) * 10):0} seconds"
        : $"about {Math.Round(secs / 60):0} minutes";

    /// <summary>One line for the ready check.</summary>
    public string Headline
    {
        get
        {
            if (Built) return "Already built: Run has nothing to do.";
            var time = Time != null ? ", " + Time : "";
            var slow = Redo.Where(s => s.Step.InBuildFiles && !s.Unsure).ToList();
            if (First) return $"First build{time}.";
            if (Redo.Any(s => s.Unsure))
                return $"Build{time}. Not known yet whether \"{string.Join("\" and \"", Redo.Where(s => s.Unsure).Select(s => s.Step.Label))}\" is needed: Recomp Cook notes it from this build on.";
            var why = Redo.SelectMany(s => s.Reasons).Concat(Other).FirstOrDefault();
            var kind = slow.Count > 0 ? $"Long build ({string.Join(", ", slow.Select(s => s.Step.Label.ToLower(CultureInfo.CurrentCulture)))})"
                : "Quick build";
            return $"{kind}{time}" + (why != null ? $": {why}." : ".");
        }
    }

    /// <summary>The full list, for the Details button.</summary>
    public string Details(Recipe r)
    {
        var b = new StringBuilder();
        b.AppendLine(Headline).AppendLine();
        if (Built) { b.AppendLine("This folder was built from this recipe, these files and these settings, and nothing is missing."); return b.ToString(); }
        foreach (var s in Steps)
        {
            b.AppendLine((s.Unsure ? "? " : s.Redo ? "↻ " : "✔ ") + s.Step.Label + (s.Redo ? (s.Step.Time.Length > 0 ? $" ({s.Step.Time})" : "") : ": kept"));
            foreach (var why in s.Reasons) b.AppendLine("     because " + why);
        }
        foreach (var skipped in r.Steps.Where(x => Steps.All(s => s.Step != x)))
            b.AppendLine("– " + skipped.Label + ": not needed with these settings");
        b.AppendLine("↻ Put the game folder together and copy it" + (r.QuickTime != null ? $" ({r.QuickTime})" : ""));
        foreach (var o in Other) b.AppendLine("     because " + o);
        b.AppendLine();
        b.AppendLine(Time == null ? "" : Measured ? $"Time: {Time}, as the same build took on this PC last time." : $"Time: {Time}, the recipe's estimate.");
        b.AppendLine("Your saves and the game's own settings stay as they are.");
        return b.ToString().TrimEnd();
    }
}
