using FlowCut.App.Services;
using Microsoft.UI.Xaml;

namespace FlowCut.App;

public partial class App : Application
{
    public static MainWindow? MainWindowInstance { get; private set; }

    public App()
    {
        InitializeComponent();
        // Last-chance autosave so a crash never loses more than the current edit.
        UnhandledException += (_, e) =>
        {
            try { MainWindowInstance?.EmergencyAutosave(); } catch { }
            AppLog.Write("Unhandled: " + e.Exception);
            // Keep the app alive through a non-fatal UI glitch rather than losing the user's work to a crash.
            e.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) => AppLog.Write("Fatal: " + e.ExceptionObject);
        TaskScheduler.UnobservedTaskException += (_, e) => { AppLog.Write("Task: " + e.Exception); e.SetObserved(); };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        // The installer runs "FlowCut.exe --install-fonts" so fonts are ready before the first real launch.
        if (Environment.GetCommandLineArgs().Contains("--install-fonts"))
        {
            FontInstaller.InstallBundled();
            Environment.Exit(0); // no window was opened; leave at once so setup never waits on us
            return;
        }
        // Zip users (or anyone missing a font): install in the background; new fonts show up after a restart.
        _ = Task.Run(FontInstaller.InstallBundled);
        Notifications.Initialize();
        ShaderHost.Install();
        MainWindowInstance = new MainWindow();
        MainWindowInstance.Activate();
        // A .flow file passed on the command line (double-click / "Open with").
        var path = Environment.GetCommandLineArgs().Skip(1).FirstOrDefault(a => a.EndsWith(".flow", StringComparison.OrdinalIgnoreCase));
        _ = MainWindowInstance.StartupAsync(path);
    }
}
