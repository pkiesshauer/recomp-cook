using System;
using System.Windows;
using System.Windows.Threading;

namespace RecompCook;

/// <param name="Delete">Delete the build files.</param>
/// <param name="OpenSettings">Open the game's settings program before the game starts.</param>
public readonly record struct KeepAnswer(bool Delete, bool OpenSettings);

/// <summary>After a successful build: keep the build tools for next time, or delete them?</summary>
public partial class KeepDialog : Window
{
    bool delete;

    KeepDialog(string game, double bytes, bool direct, bool hasSettings)
    {
        InitializeComponent();
        TitleText.Text = $"{game} is ready. Keep the build files?";
        SizeText.Text = $"The tools and work files from this build take up {(bytes > 0 ? "about " + Cleanup.Text(bytes) : "several GB")}{(direct ? "" : " in Docker")}.";
        DeleteText.Text = direct ? "You get the space back right away." : "Docker can use the space for other things.";
        DeleteTools.Text = direct ? ", and downloads the build tools again" : "";
        SettingsBox.Visibility = hasSettings ? Visibility.Visible : Visibility.Collapsed;
        // Ticking it stops the countdown: the player is answering.
        SettingsBox.Checked += (_, _) => Answering?.Invoke();
        DockerHint.Visibility = direct ? Visibility.Collapsed : Visibility.Visible;
    }

    event Action? Answering;

    void Keep_Click(object sender, RoutedEventArgs e) => Close();
    void Delete_Click(object sender, RoutedEventArgs e) { delete = true; Close(); }

    /// <summary>Closing the window keeps them.</summary>
    /// <param name="keepAfter">Seconds until it answers "keep" by itself, for a launcher that waits to start the game.</param>
    /// <param name="hasSettings">Offer to open the game's settings program first.</param>
    public static KeepAnswer Ask(string game, double bytes, bool direct, Window? owner = null, int keepAfter = 0, bool hasSettings = false)
    {
        var d = new KeepDialog(game, bytes, direct, hasSettings);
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
        if (keepAfter > 0)
        {
            var left = keepAfter;
            void Show() => d.KeepButton.Content = $"Keep them ({left})";
            Show();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            timer.Tick += (_, _) => { if (--left <= 0) d.Close(); else Show(); };
            d.Closed += (_, _) => timer.Stop();
            d.Answering += () => { timer.Stop(); d.KeepButton.Content = "Keep them"; };
            timer.Start();
        }
        d.ShowDialog();
        return new KeepAnswer(d.delete, d.SettingsBox.IsChecked == true && hasSettings);
    }
}
