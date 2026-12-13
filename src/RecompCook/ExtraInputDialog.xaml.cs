using System.IO;
using System.Linq;
using System.Windows;
using Microsoft.Win32;

namespace RecompCook;

/// <summary>For a launcher build: an optional extra file the recipe can use, such as a second disc for a mod.
/// The player chooses it or skips; launchers can't ask for it themselves.</summary>
public partial class ExtraInputDialog : Window
{
    readonly InputSpec spec;
    string? chosen;

    ExtraInputDialog(Recipe r, InputSpec spec, SettingSpec setting, string? path, string? problem)
    {
        InitializeComponent();
        this.spec = spec;
        TitleText.Text = setting.Label + "?";
        IntroText.Text = $"{r.Name} can be built with this. "
                         + (string.IsNullOrWhiteSpace(spec.Description) ? setting.Description : spec.Description);
        InputLabel.Text = spec.Label;
        PathBox.Text = path ?? "";
        if (!string.IsNullOrWhiteSpace(problem))
        {
            ProblemText.Text = problem;
            ProblemBox.Visibility = Visibility.Visible;
        }
        SkipText.Text = "Skip builds without it. You'll be asked again when the recipe gets an update.";
        GoButton.Content = $"Build with it";
        UpdateButton();
    }

    void UpdateButton() => GoButton.IsEnabled = File.Exists(PathBox.Text.Trim());

    void PathBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e) => UpdateButton();

    void Browse_Click(object sender, RoutedEventArgs e)
    {
        var types = string.Join(";", spec.FileTypes);
        var d = new OpenFileDialog { Title = spec.Label, Filter = $"{spec.Label} ({types})|{types}|All files (*.*)|*.*" };
        var dir = Path.GetDirectoryName(PathBox.Text.Trim());
        if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir)) d.InitialDirectory = dir;
        if (d.ShowDialog(this) == true) PathBox.Text = d.FileName;
    }

    void Go_Click(object sender, RoutedEventArgs e) { chosen = PathBox.Text.Trim(); Close(); }

    /// <summary>The chosen file, or null when the player skipped.</summary>
    public static string? Ask(Recipe r, InputSpec spec, SettingSpec setting, string? path, string? problem)
    {
        var d = new ExtraInputDialog(r, spec, setting, path, problem) { Topmost = true }; // the launcher's window is in front
        d.Loaded += (_, _) => d.Activate();
        d.ShowDialog();
        return d.chosen;
    }

    /// <summary>The bool setting that switches <paramref name="spec"/> on, such as JAPANESE_VOICES, when the
    /// input depends on exactly one.</summary>
    public static SettingSpec? SwitchFor(Recipe r, InputSpec spec) =>
        spec.When is { Count: 1 } w && w.Values.Single().Equals("true", System.StringComparison.OrdinalIgnoreCase)
            ? r.AllSettings().FirstOrDefault(s => s.Key == w.Keys.Single() && s.Type == "bool")
            : null;
}
