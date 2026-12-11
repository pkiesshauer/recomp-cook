using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;

namespace RecompCook;

public sealed class RunReport
{
    public Recipe Recipe { get; init; } = null!;
    public string InputPath { get; init; } = "";
    public string OutputDir { get; init; } = "";
    public IReadOnlyDictionary<string, string> Settings { get; init; } = new Dictionary<string, string>();
    public IReadOnlyList<MatchedInput> Inputs { get; init; } = Array.Empty<MatchedInput>();
    public IReadOnlyList<string> Log { get; init; } = Array.Empty<string>();
    public int ExitCode { get; init; }
    public bool Cancelled { get; init; }
    public bool Direct { get; init; }
    public string? Error { get; init; }
    public string? SourceCommit { get; init; }
    public DateTime Started { get; init; }
    public DateTime Finished { get; init; }
}

public static class ReportWriter
{
    public const string FolderName = "_recomp-report";

    /// <summary>Writes build.log and run-info.txt; returns the folder written to.</summary>
    public static string Write(RunReport r, AppPaths paths, string? folder = null)
    {
        string dir;
        try
        {
            dir = folder ?? Path.Combine(r.OutputDir, FolderName);
            Directory.CreateDirectory(dir);
        }
        catch
        {
            dir = Path.Combine(paths.Data, "last-report");
            Directory.CreateDirectory(dir);
        }

        File.WriteAllLines(Path.Combine(dir, "build.log"), r.Log);

        var sb = new StringBuilder();
        sb.AppendLine("Recomp Cook run report");
        sb.AppendLine($"App version:  {AppInfo.Version}");
        sb.AppendLine($"Windows:      {Environment.OSVersion.VersionString}");
        sb.AppendLine($"Built with:   {(r.Direct ? "portable tools, without Docker" : "Docker")}");
        sb.AppendLine($"Started:      {r.Started:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"Duration:     {(r.Finished - r.Started):hh\\:mm\\:ss}");
        sb.AppendLine($"Result:       {(r.Cancelled ? "Cancelled" : r.ExitCode == 0 ? "Success" : $"Failed (exit code {r.ExitCode})")}");
        if (r.Error != null) sb.AppendLine($"Error:        {r.Error}");
        sb.AppendLine();
        sb.AppendLine($"Recipe:       {r.Recipe.Name} ({r.Recipe.Id}) v{r.Recipe.Version}{(r.Recipe.IsLinked ? " [dev folder]" : "")}");
        if (r.Recipe.HasRepo)
        {
            sb.AppendLine($"Source repo:  {r.Recipe.Source.Repo}");
            sb.AppendLine($"Pinned:       {r.Recipe.Source.Commit}");
            sb.AppendLine($"Built from:   {r.SourceCommit ?? "(not reached)"}");
        }
        sb.AppendLine($"Input:        {r.InputPath}");
        sb.AppendLine($"Output:       {r.OutputDir}");
        sb.AppendLine();
        sb.AppendLine("Inputs:");
        foreach (var m in r.Inputs)
        {
            sb.AppendLine($"  {m.Spec.Id}: {(m.RelPath ?? "(none)")}" + (m.Variant != null ? $"  [{m.Variant.Label}]" : ""));
            foreach (var h in m.Hashes) sb.AppendLine($"      {h.Key}: {h.Value}");
        }
        sb.AppendLine();
        sb.AppendLine("Settings:");
        foreach (var kv in r.Settings) sb.AppendLine($"  {kv.Key}={kv.Value}");
        File.WriteAllText(Path.Combine(dir, "run-info.txt"), sb.ToString());
        return dir;
    }

    /// <summary>Zips a report folder onto the Desktop; returns the zip path.</summary>
    public static string ZipToDesktop(string reportDir, string recipeId)
    {
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        var zip = Path.Combine(desktop, $"recomp-report-{recipeId}-{DateTime.Now:yyyyMMdd-HHmm}.zip");
        if (File.Exists(zip)) File.Delete(zip);
        ZipFile.CreateFromDirectory(reportDir, zip);
        return zip;
    }
}
