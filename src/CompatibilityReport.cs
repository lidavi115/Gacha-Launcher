namespace GachaLauncher;

partial class Shell
{
    // Collect only host and managed window geometry on explicit user request.
    void CopyCompatibility(object sender, RoutedEventArgs e)
    {
        static string Bounds(Rect r) => $"{r.Width}x{r.Height} at ({r.Left},{r.Top})";
        static string DescribeWindow(nint h)
        {
            if (!GetWindowRect(h, out var r)) return "unavailable";
            var mode = DpiMode(GetWindowDpiAwarenessContext(h));
            var style = Bits(h, Extended);
            return $"{Bounds(r)}, DPI {GetDpiForWindow(h)} ({mode}), visible={IsWindowVisible(h)}, " +
                $"minimized={IsIconic(h)}, enabled={IsWindowEnabled(h)}, toolWindow={(style & Tool) != 0}, appWindow={(style & AppWindow) != 0}";
        }
        try
        {
            var version = typeof(Shell).Assembly.GetName().Version?.ToString(3);
            var lines = new List<string> {
                $"Gacha Launcher {version}, Windows {Environment.OSVersion.Version}, admin={Startup.IsAdministrator()}",
                $"Host {DescribeWindow(host)}",
                $"Work area {Bounds(WorkArea(host))}, mixed DPI hosting={MixedDpi(Panel.Handle)}"
            };
            var origin = Viewport.PointToScreen(new Point());
            var end = Viewport.PointToScreen(new Point(Viewport.ActualWidth, Viewport.ActualHeight));
            lines.Add($"Viewport {end.X-origin.X:F0}x{end.Y-origin.Y:F0} at ({origin.X:F0},{origin.Y:F0})");
            foreach (var t in tabs)
            {
                var p = t.Profile;
                var w = t.Session?.Window ?? t.External;
                lines.Add($"{(t == active ? "* " : "")}{p.Name} | {p.Mode} | {t.Life.State} | restore={p.Restore}, tray={p.UseTrayIcon}, shortcut={p.ReopenTray}, attempts={t.Life.Attempts}");
                lines.Add($"  Last recovery: {t.Life.LastRecovery}, shortcut used this cycle={t.Life.ShortcutUsed}");
                if (w is { Valid: true })
                    lines.Add($"  {DescribeWindow(w.Handle)}, attached to panel={GetParent(w.Handle) == Panel.Handle}, hung={IsHungAppWindow(w.Handle)}, scaling={t.Scaling is { IsCompleted: false }}");
                else lines.Add(t.Busy ? "  Searching" : "  No attached window");
            }
            Clipboard.SetText(string.Join(Environment.NewLine, lines));
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Could not copy compatibility report");
        }
    }
}
