using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using TwitchDropsMiner.Core;
using WinRT;

namespace TwitchDropsMiner.App;

public static class Program
{
    private const string MutexName = @"Local\TwitchDropsMiner.App.SingleInstance";
    private const string ActivateEventName = @"Local\TwitchDropsMiner.App.ActivateEvent";

    private static Mutex? _singleInstanceMutex;
    private static EventWaitHandle? _activateEvent;

    public static CliOptions StartupCli { get; private set; } = new();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr hWnd, string lpText, string lpCaption, uint uType);

    [STAThread]
    public static void Main(string[] args)
    {
        StartupCli = CliOptions.Parse(args);
        if (StartupCli.ShowVersion)
        {
            MessageBoxW(IntPtr.Zero, $"Twitch Drops Miner v{Constants.AppVersion}", "Twitch Drops Miner", 0x40);
            return;
        }

        ComWrappersSupport.InitializeComWrappers();

        _singleInstanceMutex = new Mutex(initiallyOwned: true, MutexName, out bool createdNew);
        if (!createdNew)
        {
            try
            {
                using EventWaitHandle evt = EventWaitHandle.OpenExisting(ActivateEventName);
                evt.Set();
            }
            catch
            {
                // Existing instance may be starting up or shutting down.
            }
            return;
        }

        _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
        StartActivationListener(_activateEvent);

        Application.Start(_p =>
        {
            var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            _ = new App();
        });

        try { _activateEvent.Dispose(); } catch { }
        try { _singleInstanceMutex.ReleaseMutex(); } catch { }
        _singleInstanceMutex.Dispose();
    }

    private static void StartActivationListener(EventWaitHandle activateEvent)
    {
        var listener = new Thread(() =>
        {
            while (true)
            {
                try
                {
                    if (!activateEvent.WaitOne()) break;
                    App.MainWindowInstance?.BringToForegroundFromBackground();
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch
                {
                    break;
                }
            }
        })
        {
            IsBackground = true,
            Name = "TwitchDropsMiner.SingleInstanceListener"
        };
        listener.Start();
    }
}
