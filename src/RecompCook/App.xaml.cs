using System;
using System.Windows;

namespace RecompCook;

public partial class App : Application
{
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        if (e.Args.Length > 0 && e.Args[0] == "--run")
        {
            int code;
            try { code = await Cli.RunAsync(e.Args); }
            catch (Exception ex) { Console.Error.WriteLine("Error: " + ex); code = 1; }
            Shutdown(code);
            return;
        }

        DispatcherUnhandledException += (_, ex) =>
        {
            MessageBox.Show("Something unexpected went wrong:\n\n" + ex.Exception.Message,
                "Recomp Cook", MessageBoxButton.OK, MessageBoxImage.Error);
            ex.Handled = true;
        };
        ShutdownMode = ShutdownMode.OnMainWindowClose;
        // Started by an update (Updater.ReplaceAndRestart): install the downloaded recipe, then tidy up.
        var finished = e.Args.Length == 2 && e.Args[0] == Updater.FinishArg ? e.Args[1] : null;
        MainWindow = new MainWindow(finished);
        MainWindow.Show();
    }
}
