using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace RecompCook;

/// <summary>Before a recipe first runs, and again when it changes: what gets downloaded, where it goes, and that there's no sandbox.</summary>
public partial class DirectDialog : Window
{
    bool agreed;

    DirectDialog(Recipe r)
    {
        InitializeComponent();
        var missing = Toolbox.For(r).Where(t => !Toolbox.Has(t)).ToList();
        if (missing.Count > 0)
        {
            IntroText.Text = $"To build {r.Name}, Recomp Cook downloads these tools ({Cleanup.Text(missing.Sum(t => (double)t.Bytes))}) from the projects that make them, and checks that each one is the right file:";
            foreach (var t in missing)
            {
                int row = ToolsGrid.RowDefinitions.Count;
                ToolsGrid.RowDefinitions.Add(new RowDefinition());
                void Cell(int column, string text, bool soft = false)
                {
                    var b = new TextBlock { Text = text, Margin = new Thickness(column == 0 ? 0 : 16, 2, 0, 2) };
                    if (soft) b.Foreground = new SolidColorBrush(Color.FromRgb(0x6B, 0x72, 0x80));
                    Grid.SetRow(b, row);
                    Grid.SetColumn(b, column);
                    ToolsGrid.Children.Add(b);
                }
                Cell(0, $"{t.Name} {t.Version}");
                Cell(1, t.From, soft: true);
                Cell(2, Cleanup.Text(t.Bytes));
            }
            PlaceText.Text = $"Nothing is installed: they're unpacked into {Toolbox.Home}. The build needs about 5 GB there, and you can delete it all afterwards.";
        }
        else
        {
            IntroText.Text = $"The build tools are already there. Recomp Cook will use them to build {r.Name}.";
            ToolsBox.Visibility = Visibility.Collapsed;
            PlaceText.Text = $"The work files go into {Toolbox.Home}. You can delete them afterwards.";
        }
        TrustText.Text = "A recipe runs on this PC like any program you start: it can do anything you can. Only go on if you trust where this recipe came from."
                         + (r.HasRepo ? $"\nIt builds the code from {r.Source.Repo}" : "");
        GoButton.Content = missing.Count > 0 ? "Download and build" : "Build";
    }

    void Go_Click(object sender, RoutedEventArgs e) { agreed = true; Close(); }

    /// <summary>Already agreed to for exactly this recipe, and nothing more to download.</summary>
    public static bool Agreed(Recipe r, RecipeStore store) =>
        store.State.For(r.Id).DirectAllowed == DirectBuild.Fingerprint(r) && Toolbox.For(r).All(Toolbox.Has);

    public static bool Ask(Recipe r, RecipeStore store, Window? owner = null)
    {
        var d = new DirectDialog(r);
        if (owner != null)
        {
            d.Owner = owner;
            d.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        else
        {
            d.Topmost = true; // the launcher's window is in front
            d.Loaded += (_, _) => d.Activate();
        }
        d.ShowDialog();
        if (!d.agreed) return false;
        store.State.For(r.Id).DirectAllowed = DirectBuild.Fingerprint(r);
        store.SaveState();
        return true;
    }
}
