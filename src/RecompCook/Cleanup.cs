using System;
using System.Globalization;
using System.Threading.Tasks;

namespace RecompCook;

/// <summary>What a recipe leaves behind between builds: its work folder and the tools (see <see cref="DirectBuild"/>).</summary>
public static class Cleanup
{
    /// <summary>About how many bytes the recipe's tools and work files take up; 0 when that's unknown.</summary>
    public static Task<double> MeasureAsync(Recipe r) => DirectBuild.MeasureAsync(r);

    public static string Text(double bytes) =>
        bytes >= 1e9 ? (bytes / 1e9).ToString("0.0", CultureInfo.CurrentCulture) + " GB"
                     : Math.Max(1, Math.Round(bytes / 1e6)).ToString(CultureInfo.CurrentCulture) + " MB";

    /// <summary>Deletes all of it. Returns false when something couldn't be deleted.</summary>
    public static Task<bool> FreeAsync(Recipe r) => DirectBuild.FreeAsync(r);
}
