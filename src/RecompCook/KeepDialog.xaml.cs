using System;
using System.Windows;
using System.Windows.Threading;

namespace RecompCook;

/// <summary>After a successful build: keep the build tools for next time, or delete them?</summary>
public partial class KeepDialog : Window
{
    bool delete;

    KeepDialog(string game, double bytes, bool direct)
    {
        InitializeComponent();
        TitleText.Text = $"{game} is ready. Keep the build files?";
        SizeText.Text = $"The tools and work files from this build take up {(bytes > 0 ? "about " + Cleanup.Text(bytes) : "several GB")}{(direct ? "" : " in Docker")}.";
        DeleteText.Text = direct ? "You get the space back right away." : "Docker can use the space for other things.";
        DockerHint.Visibility = direct ? Visibility.Collapsed : Visibility.Visible;
    }

    void Keep_Click(object sender, RoutedEventArgs e) => Close();
    void Delete_Click(object sender, RoutedEventArgs e) { delete = true; Close(); }

    /// <summary>True to delete. Closing the window keeps them.</summary>
    /// <param name="keepAfter">Seconds until it answers "keep" by itself, for a launcher that waits to start the game.</param>
    public static bool AskDelete(string game, double bytes, bool direct, Window? owner = null, int keepAfter = 0)
    {
        var d = new KeepDialog(game, bytes, direct);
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
            timer.Start();
        }
        d.ShowDialog();
        return d.delete;
    }
}
