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
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) => AppLog.Write("Fatal: " + e.ExceptionObject);
        TaskScheduler.UnobservedTaskException += (_, e) => { AppLog.Write("Task: " + e.Exception); e.SetObserved(); };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        Notifications.Initialize();
        MainWindowInstance = new MainWindow();
        MainWindowInstance.Activate();
        // A .flow file passed on the command line (double-click / "Open with").
        var path = Environment.GetCommandLineArgs().Skip(1).FirstOrDefault(a => a.EndsWith(".flow", StringComparison.OrdinalIgnoreCase));
        _ = MainWindowInstance.StartupAsync(path);
    }
}
