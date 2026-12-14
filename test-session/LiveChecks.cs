namespace GachaLauncher;

internal sealed class LiveChecks
{
    readonly Profile[] profiles;
    internal int Count => profiles.Length;

    public LiveChecks()
    {
        // Freeze the approved selectors for the entire session. Discard paths
        // unrelated to identification and never retain launch arguments.
        profiles = Configuration.Open().Load().Launchers
            .Where(p => p.AutoStart && p.Mode != Integration.External)
            .Take(32)
            .Select(p => p with { Arguments = "", WorkingDirectory = "", Icon = "", Name = "" })
            .ToArray();
    }

    internal async Task<string> Run(Integration? mode, CancellationToken stop)
    {
        if (Count == 0) return "Skipped: no enabled integrated profiles.";
        using var guard = new Mutex(true, @"Local\GachaLauncher.Host.v1", out bool free);
        if (!free) return "Skipped: Gacha Launcher is open. Leave it undisturbed.";
        var lines = new List<string>();
        try
        {
            foreach (var profile in profiles)
            {
                stop.ThrowIfCancellationRequested();
                var name = profile.Id.ToString("N")[..8];
                try
                {
                    var finder = new WindowFinder(profile);
                    var target = await Task.Run(finder.Find, stop);
                    if (target == null || !target.Valid)
                    {
                        lines.Add($"{name} skipped: no available window");
                        continue;
                    }
                    var h = target.Handle;
                    var dpi = DpiMode(GetWindowDpiAwarenessContext(h));
                    if (mode == null)
                    {
                        lines.Add($"{name} {dpi} {target.Bounds.Width}x{target.Bounds.Height}");
                        continue;
                    }
                    if (IsIconic(h) || IsZoomed(h) || !IsWindowEnabled(h) || IsHungAppWindow(h) ||
                        GetForegroundWindow() == h)
                    {
                        lines.Add($"{name} skipped: active, busy, minimized or maximized");
                        continue;
                    }
                    await Task.Delay(350, stop);
                    if (target != await Task.Run(finder.Find, stop) || !target.Valid ||
                        GetForegroundWindow() == h || !IsWindowEnabled(h))
                    {
                        lines.Add($"{name} skipped: window changed");
                        continue;
                    }
                    var result = await Exercise(profile with { Mode = mode.Value }, target, stop);
                    lines.Add($"{name} {dpi} {result}");
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    lines.Add($"{name} failed: {e.GetType().Name} ({e.HResult})");
                }
            }
            return string.Join("\n", lines);
        }
        finally { guard.ReleaseMutex(); }
    }

    static async Task<string> Exercise(Profile profile, Candidate target, CancellationToken stop)
    {
        var h = target.Handle;
        var originalDpi = GetWindowDpiAwarenessContext(h);
        uint style = Bits(h, Win32.Style), extended = Bits(h, Extended);
        var panel = new NativePanel();
        var host = new Window {
            Title = "Gacha Launcher · compatibility test", Width = 1450, Height = 920,
            ShowActivated = false, ShowInTaskbar = false, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterScreen, Content = panel
        };
        bool releasing = false;
        host.Closing += (_, e) => e.Cancel = !releasing;
        bool shown, hidden, centered;
        try
        {
            host.Show();
            await Task.Delay(200, stop);
            var parent = panel.Handle;
            var shell = new WindowInteropHelper(host).Handle;
            if (!GetWindowRect(parent, out var area) || target.Bounds.Width > area.Width ||
                target.Bounds.Height > area.Height) return "skipped: test panel too small";
            if (!target.Valid || !IsWindowVisible(h) || GetForegroundWindow() == h ||
                !IsWindowEnabled(h) || IsIconic(h)) return "skipped: window changed";
            var session = await Task.Run(() => IntegrationSession.Attach(target, profile, parent), stop);
            try
            {
                session.Present(shell, area);
                await Task.Delay(450, stop);
                session.Present(shell, area);
                await Task.Delay(250, stop);
                shown = target.Valid && IsWindowVisible(h) &&
                    GetParent(h) == (profile.Mode == Integration.Embed ? parent : 0) &&
                    AreDpiAwarenessContextsEqual(originalDpi, GetWindowDpiAwarenessContext(h));
                centered = GetWindowRect(h, out var r) &&
                    Math.Abs(r.Left + r.Right - area.Left - area.Right) <= 3 &&
                    Math.Abs(r.Top + r.Bottom - area.Top - area.Bottom) <= 3;
                session.Conceal();
                await Task.Delay(200, stop);
                hidden = !IsWindowVisible(h);
            }
            finally { await Task.Run(session.Detach); }
        }
        finally { releasing = true; host.Close(); }
        await Task.Delay(250, stop);
        bool restored = target.Valid && IsWindowVisible(h) && GetParent(h) == 0 &&
            Bits(h, Win32.Style) == style && Bits(h, Extended) == extended &&
            AreDpiAwarenessContextsEqual(originalDpi, GetWindowDpiAwarenessContext(h)) &&
            GetWindowRect(h, out var end) && end.Equals(target.Bounds);
        return $"{profile.Mode} shown={shown} centered={centered} hidden={hidden} restored={restored}";
    }
}
