namespace GachaLauncher;

public partial class App : Application
{
    Mutex? singleton;
    bool ownsMutex;
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args is ["--watch-host", var parent] && int.TryParse(parent, out int pid) && pid > 0)
        {
            CrashRecovery.Watch(pid, () => Configuration.OpenStandard().Load());
            Shutdown();
            return;
        }
        bool elevated = GachaLauncher.Startup.IsAdministrator();
        bool handoff = elevated && e.Args.FirstOrDefault() == "--handoff";
        try
        {
            singleton = new Mutex(false, @"Local\GachaLauncher.Host.v1");
            try { ownsMutex = singleton.WaitOne(handoff ? 30000 : 0); }
            catch (AbandonedMutexException) { ownsMutex = true; }
        }
        catch (UnauthorizedAccessException) { /* Another elevated host owns the mutex. */ }
        if (!ownsMutex) { Shutdown(); return; }
        try
        {
            var store = elevated ? Configuration.Open() : Configuration.OpenStandard();
            var data = store.Load();
            if (!elevated && GachaLauncher.Startup.NeedsAdmin(data))
            {
                GachaLauncher.Startup.RestartElevated();
                Shutdown();
                return;
            }
            if (elevated) store.Save(data); // Migrate administrator-only profiles on first elevated use.
            var shell = new Shell(store, data);
            MainWindow = shell;
            MainWindow.Show();
            if (handoff && e.Args.Length == 2) shell.ResumeAction(e.Args[1]);
        }
        catch (UnauthorizedAccessException) when (!elevated)
        {
            GachaLauncher.Startup.RestartElevated();
            Shutdown();
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Gacha Launcher could not start", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (ownsMutex) singleton?.ReleaseMutex();
        singleton?.Dispose();
        base.OnExit(e);
    }
}
