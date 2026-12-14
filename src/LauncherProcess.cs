namespace GachaLauncher;

sealed class RecoveryDeferred(string message) : Exception(message);

static class LauncherProcess
{
    internal static Process Start(Profile p)
    {
        p = LauncherFiles.Validate(p);
        return Process.Start(new ProcessStartInfo(p.Executable, p.Arguments)
        {
            WorkingDirectory = p.WorkingDirectory,
            UseShellExecute = false
        }) ?? throw new InvalidOperationException("Windows could not start this launcher.");
    }

    public static async Task<Candidate?> Acquire(Profile profile, bool explicitReopen, CancellationToken token,
        bool reuseOnly = false, bool recovery = false, bool trayFallback = false, nint selectedWindow = 0, bool waitOnly = false,
        NativeClip? clip = null, Action? waiting = null)
    {
        var finder = new WindowFinder(profile);
        token.ThrowIfCancellationRequested();
        if (!recovery && !waitOnly && profile.Mode != Integration.External &&
            CrashRecovery.Recover([finder]) && finder.Find() == null)
            throw new InvalidOperationException("The previous launcher window is unresponsive. Exit the launcher from its tray icon, then reconnect.");
        var candidate = finder.Find();
        if (candidate != null) clip?.Cover(candidate);
        if (reuseOnly && candidate == null && !recovery) return null;
        bool alreadyRunning = candidate == null && !waitOnly && !reuseOnly && !explicitReopen && !trayFallback && finder.Running();
        if (alreadyRunning && !recovery)
        {
            // Give an existing process time to finish opening or react to an
            // asynchronous restore. Avoid a full startup timeout for tray-only apps.
            for (int i = 0; i < 10 && candidate == null; i++)
            {
                await Task.Delay(350, token).ConfigureAwait(false);
                candidate = finder.Find();
            }
            alreadyRunning = candidate == null && !profile.ReopenTray && finder.Running();
            if (alreadyRunning) waiting?.Invoke();
        }
        if (candidate == null && !waitOnly && !reuseOnly && !alreadyRunning)
        {
            token.ThrowIfCancellationRequested();
            if (finder.Find() == null)
            {
                var foreground = GetForegroundWindow();
                if (recovery && foreground != selectedWindow && Pid(foreground) != Environment.ProcessId)
                    throw new RecoveryDeferred("Return to Gacha Launcher to resume automatic startup.");
                token.ThrowIfCancellationRequested();
                using var process = Start(profile);
            }
        }
        var timer = Stopwatch.StartNew();
        int consistent = 0;
        while (timer.Elapsed.TotalSeconds < (recovery ? Math.Min(profile.Timeout, 10) : profile.Timeout))
        {
            await Task.Delay(350, token).ConfigureAwait(false);
            var next = finder.Find();
            if (next != null) clip?.Cover(next);
            consistent = next != null && next == candidate ? consistent + 1 : 0;
            if (consistent >= 3 && !IsHungAppWindow(next!.Handle) && (!recovery || IsWindowEnabled(next.Handle)))
            {
                if (reuseOnly && profile.Mode != Integration.External && Startup.RequiresElevation(next.ProcessId))
                    throw new UnauthorizedAccessException("This launcher now requires administrator access. Reconnect to continue.");
                return next;
            }
            candidate = next;
        }
        return null;
    }
}
