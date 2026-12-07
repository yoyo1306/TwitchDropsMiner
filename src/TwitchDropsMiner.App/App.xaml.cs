using Microsoft.UI.Xaml;
using TwitchDropsMiner.Core;

namespace TwitchDropsMiner.App;

public partial class App : Application
{
    public static MainWindow? MainWindowInstance { get; private set; }

    public App()
    {
        InitializeComponent();
        AppPaths.EnsureInitialized();

        UnhandledException += App_UnhandledException;
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            AppPaths.AppendLog($"UNOBSERVED_TASK\t{e.Exception}");
            e.SetObserved();
        };
    }

    private void App_UnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        AppPaths.AppendLog($"UI_UNHANDLED\t{e.Message}\t{e.Exception}");
        e.Handled = true;
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        MainWindowInstance = new MainWindow(Program.StartupCli);
        MainWindowInstance.Activate();
    }
}
