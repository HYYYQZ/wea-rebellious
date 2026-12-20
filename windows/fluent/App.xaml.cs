using System;
using System.Threading;
using System.Windows;
using Wea.App;

namespace Wea.Fluent
{
    public partial class App : Application
    {
        private readonly CancellationTokenSource shortcutShutdown = new();

        private ConsoleInstance instance;
        private RegisteredWaitHandle wakeRegistration;

        protected override async void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            var request = WindowsShortcutRequest.Parse(e.Args);
            if (e.Args.Length > 0 && e.Args[0] == WindowsShortcutRequest.Switch && request == null)
            {
                Shutdown();
                return;
            }
            if (request != null && await WindowsShortcutPipe.TryForwardAsync(request))
            {
                Shutdown();
                return;
            }
            try
            {
                instance = new ConsoleInstance();
                if (!instance.TryOwn())
                {
                    // The winning process may not have created its wake event
                    // or existing shortcut listener yet. Never start a spare console.
                    for (int n = 0; n < 5 && !Dispatcher.HasShutdownStarted; n++)
                    {
                        if (request != null ? await WindowsShortcutPipe.TryForwardAsync(request) : instance.Signal())
                            break;
                        await System.Threading.Tasks.Task.Delay(100);
                    }
                    Shutdown();
                    return;
                }
            }
            catch (Exception error) when (error is System.ComponentModel.Win32Exception or UnauthorizedAccessException or InvalidOperationException)
            {
                System.Diagnostics.Debug.WriteLine("Console ownership unavailable: " + error.GetType().Name);
                Shutdown();
                return;
            }
            ShutdownMode = ShutdownMode.OnMainWindowClose;
            var main = new MainWindow();
            MainWindow = main;
            main.Show();
            try
            {
                wakeRegistration = ThreadPool.RegisterWaitForSingleObject(instance.CreateWake(), (state, timedOut) =>
                {
                    if (!Dispatcher.HasShutdownStarted)
                        _ = Dispatcher.BeginInvoke(new Action(main.RestoreFromTray));
                }, null, Timeout.Infinite, false);
            }
            catch (System.ComponentModel.Win32Exception error)
            {
                System.Diagnostics.Debug.WriteLine("Console wake unavailable: " + error.GetType().Name);
            }
            _ = WindowsShortcutPipe.ListenAsync(r =>
            {
                if (!Dispatcher.HasShutdownStarted)
                    _ = Dispatcher.BeginInvoke(new Action(()=>_ = main.OpenWindowsAppShortcutAsync(r)));
            }, shortcutShutdown.Token);
            if (request != null) await main.OpenWindowsAppShortcutAsync(request);
        }

        protected override void OnExit(ExitEventArgs e)
        {
            wakeRegistration?.Unregister(null);
            shortcutShutdown.Cancel();
            shortcutShutdown.Dispose();
            instance?.Dispose();
            base.OnExit(e);
        }
    }
}
