using System.Diagnostics;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using GachaLauncher;
using static GachaLauncher.Win32;

static partial class Program
{
    // Commands are private to the disposable test application.
    static int LifecycleFixture()
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var deadline = new DispatcherTimer { Interval = TimeSpan.FromSeconds(95) };
        deadline.Tick += (_, _) => app.Shutdown();
        deadline.Start();
        void Open()
        {
            var window = new Window { Width = 520, Height = 350, Title = "Lifecycle fixture", ShowActivated = false,
                Background = System.Windows.Media.Brushes.White };
            // Model a suspended renderer which only resumes on restore.
            bool blank = false, suspended = false;
            bool ignore = false, replacing = false, tray = false, requireSystemClose = false;
            window.Closing += (_, e) => {
                if (ignore || tray) { e.Cancel = true; if (tray) ShowWindowAsync(new WindowInteropHelper(window).Handle, 0); }
            };
            window.Closed += (_, _) => { if (!replacing) app.Shutdown(); };
            window.Show();
            ((HwndSource)PresentationSource.FromVisual(window)!).AddHook(
                (nint hwnd, int message, nint command, nint data, ref bool handled) => {
                    if (message == 5 && blank) // WM_SIZE
                    {
                        if (command == 1) suspended = true;
                        if (command == 0 && suspended)
                        {
                            blank = suspended = false;
                            window.Background = System.Windows.Media.Brushes.White;
                        }
                    }
                    if (message == 0x0112 && (command & 0xFFF0) == 0xF060) requireSystemClose = false;
                    if (message == 0x0010 && requireSystemClose) { handled = true; return 0; }
                    if (message != 0x8051) return 0;
                    handled = true;
                    window.Dispatcher.BeginInvoke(async () => {
                        ignore = command == 5;
                        tray = command == 6;
                        switch (command)
                        {
                            case 1: ShowWindowAsync(hwnd, 0); break;
                            case 2: ShowWindowAsync(hwnd, 7); break;
                            case 3:
                                replacing = true;
                                window.Close();
                                await Task.Delay(1500);
                                Open();
                                break;
                            case 4:
                                var popup = new Window { Owner = window, Width = 260, Height = 140, Title = "Fixture dialog" };
                                var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
                                timer.Tick += (_, _) => { timer.Stop(); popup.Close(); };
                                timer.Start();
                                popup.ShowDialog();
                                break;
                            case 7: requireSystemClose = false; window.Close(); break;
                            case 8: requireSystemClose = true; break;
                            case 9:
                                blank = true;
                                window.Background = System.Windows.Media.Brushes.Black;
                                break;
                            case 10:
                                ignore = true;
                                window.WindowStyle = WindowStyle.None;
                                var button = new System.Windows.Controls.Button {
                                    Content = "×", HorizontalAlignment = HorizontalAlignment.Right,
                                    VerticalAlignment = VerticalAlignment.Top, Width = 36, Height = 28
                                };
                                System.Windows.Automation.AutomationProperties.SetAutomationId(button, "CloseBtn");
                                button.Click += (_, _) => { ignore = false; window.Close(); };
                                window.Content = button;
                                break;
                        }
                    });
                    return 0;
                });
        }
        Open();
        return app.Run();
    }
    static async Task LifecycleTests(string folder, Profile profile)
    {
        var store = new Configuration(folder);
        using var proc = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--lifecycle-fixture") { UseShellExecute = false })!;
        async Task<bool> WaitUntil(Func<bool> done, int ms = 5000)
        {
            var time = Stopwatch.StartNew();
            while (!done() && time.ElapsedMilliseconds < ms) await Task.Delay(60);
            return done();
        }
        Candidate? Find()
        {
            Candidate? result = null;
            EnumWindows((h, _) => {
                if (Pid(h) != proc.Id || !IsWindowVisible(h) || GetWindow(h, 4) != 0 ||
                    !GetWindowRect(h, out var r) || r.Width < 320) return true;
                result = new Candidate(h, proc.Id, Environment.ProcessPath!, Class(h), r);
                return false;
            }, 0);
            return result;
        }
        if (!await WaitUntil(() => Find() != null)) throw new Exception("Lifecycle fixture unavailable");
        var w = Find()!;
        bool Send(int command) => w.Valid && PostMessage(w.Handle, 0x8051, command, 0);
        bool Presented() => w.Valid && IsWindowVisible(w.Handle) && !IsIconic(w.Handle) && CrashRecovery.Owns(w);
        async Task<bool> RestoredAfter(int command, string state)
        {
            // A successful immediate restore may complete between two samples.
            // Require the host to have observed a new transition before checking visibility.
            int Count() => System.IO.File.ReadLines(System.IO.Path.Combine(folder, "events.log"))
                .Count(line => line.EndsWith(" state " + state, StringComparison.Ordinal));
            int before = Count();
            return Send(command) && await WaitUntil(() => Count() > before) && await WaitUntil(Presented);
        }
        var p = profile with { RetrySeconds = 1, RetryLimit = 3, CloseOnExit = true, Timeout = 6 };
        store.Save(new Preferences { Launchers = [p] });
        Check(store.Load().Launchers.Single() == p, "lifecycle settings persist");
        var shell = new Shell(store, store.Load());
        try
        {
            await Task.Delay(350);
            var before = Bits(w.Handle, Extended);
            using var orphan = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, $"--orphan-fixture {proc.Id}") { UseShellExecute = false })!;
            var observer = Task.Run(() => CrashRecovery.Watch(orphan.Id, store.Load));
            Check(await WaitUntil(() => !IsWindowVisible(w.Handle)), "second host hid its disposable window");
            await observer.WaitAsync(TimeSpan.FromSeconds(8));
            bool restored = await WaitUntil(() => IsWindowVisible(w.Handle) && Bits(w.Handle, Extended) == before);
            Check(restored && Bits(w.Handle, Extended) == before &&
                !CrashRecovery.Owns(w), $"crash recovery restores hidden window and taskbar style ({restored}, {before:X} to {Bits(w.Handle, Extended):X})");
            var disabled = new Shell(store, new Preferences { Launchers = [p with {
                Restore = RestorePolicy.Disabled, CloseOnExit = false }] });
            disabled.Show();
            Check(await WaitUntil(Presented), "attached with automatic restoration disabled");
            await Task.Delay(750);
            Send(1);
            await Task.Delay(2200);
            Check(!IsWindowVisible(w.Handle), "disabled policy leaves a tray window hidden");
            var restore = (System.Windows.Controls.Button)disabled.FindName("ActionButton");
            restore.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            Check(await WaitUntil(Presented), "manual restore works with automatic recovery disabled");
            disabled.Close();
            Check(await WaitUntil(() => !CrashRecovery.Owns(w)) && !proc.HasExited, "leave running detaches without closing");
            await Task.Delay(300);
            var selective = new Shell(store, new Preferences { Launchers = [
                p with { Restore = RestorePolicy.OnSelection, CloseOnExit = false, RetryLimit = 1 },
                p with { Id = Guid.NewGuid(), Name = "Unstarted", AutoStart = false, CloseOnExit = false }
            ] });
            selective.Show();
            Check(await WaitUntil(Presented), "attached with selected-only recovery");
            // A deliberately hidden tab should remain hidden. Use the actual
            // shell minimize action so no second launcher is started.
            selective.WindowState = WindowState.Minimized;
            await Task.Delay(1700);
            Check(!IsWindowVisible(w.Handle), "host minimization does not trigger restoration");
            selective.WindowState = WindowState.Normal;
            Check(await WaitUntil(Presented), "host restore presents the same tab");
            await Task.Delay(750);
            Check(await RestoredAfter(1, "Tray"), "selection allows recovery");
            await Task.Delay(650);
            Send(1);
            await Task.Delay(2300);
            Check(!IsWindowVisible(w.Handle), "retry limit stops repeated restoration");
            Send(3);
            Check(await WaitUntil(() => !w.Valid), "hidden window destroyed after retry limit");
            Check(await WaitUntil(() => Find() is { } returned && CrashRecovery.Owns(returned), 10000),
                "late launcher return reattached without another launch");
            w = Find() ?? throw new Exception("Missing late replacement");
            selective.Close();
            await WaitUntil(() => !CrashRecovery.Owns(w));
            await Task.Delay(350);
            var id = Guid.NewGuid().ToString("N");
            using var wake = new EventWaitHandle(false, EventResetMode.ManualReset, "GachaFixture." + id);
            var alias = System.IO.Path.Combine(AppContext.BaseDirectory, $"Fixture-{id}.exe");
            System.IO.File.Copy(Environment.ProcessPath!, alias);
            try
            {
                foreach (var useShortcut in new[] { false, true })
                {
                    var native = new Shell(store, new Preferences { Launchers = [p with {
                        Mode = Integration.Embed, CloseOnExit = false, ReopenTray = useShortcut,
                        Executable = alias, WindowExecutable = Environment.ProcessPath!, Arguments = "--wake-fixture " + id
                    }] });
                    native.Topmost = true;
                    native.Show();
                    bool Embedded() => Presented() && GetParent(w.Handle) != 0;
                    Check(await WaitUntil(Embedded), "native lifecycle fixture attached");
                    await Task.Delay(700);
                    var viewport = (System.Windows.Controls.Grid)native.FindName("Viewport");
                    bool Fits()
                    {
                        GetWindowRect(w.Handle, out var actual);
                        var span = viewport.PointToScreen(new Point(viewport.ActualWidth, viewport.ActualHeight)) - viewport.PointToScreen(new Point());
                        return Math.Abs(span.X - actual.Width) <= 1 && Math.Abs(span.Y - actual.Height) <= 1;
                    }
                    Check(viewport.Background is System.Windows.Media.SolidColorBrush brush &&
                        brush.Color == System.Windows.Media.Colors.Black && Fits(), "black viewport and snug native fit");
                    if (!useShortcut)
                    {
                        await Task.Delay(2500);
                        Send(9);
                        Check(await WaitUntil(() => SurfaceMonitor.IsBlack(w.Handle) == true), "native fixture turned black without hiding");
                        Check(await WaitUntil(() => SurfaceMonitor.IsBlack(w.Handle) == false, 8000) &&
                            System.IO.File.ReadLines(System.IO.Path.Combine(folder, "events.log")).Any(s => s.EndsWith("blank native surface: resume renderer")),
                            "persistent black content refreshed without detaching");
                    }
                    var parent = GetParent(w.Handle);
                    int TrayEvents() => System.IO.File.ReadLines(System.IO.Path.Combine(folder, "events.log"))
                        .Count(line => line.EndsWith(" state Tray", StringComparison.Ordinal));
                    int previousEvents = TrayEvents();
                    Send(1);
                    bool stayedInside = true;
                    bool hidden = await WaitUntil(() => {
                        stayedInside &= GetParent(w.Handle) == parent;
                        return TrayEvents() > previousEvents;
                    });
                    Check(hidden, "native child independently hidden");
                    if (useShortcut)
                    {
                        Check(await WaitUntil(() => wake.WaitOne(0), 4000), "configured shortcut runs for a surviving hidden child");
                        wake.Reset();
                    }
                    Check(await WaitUntil(() => {
                        stayedInside &= GetParent(w.Handle) == parent;
                        return Embedded();
                    }, 7000), $"native launcher restored after tray wake, shortcut={useShortcut}");
                    if (!useShortcut) Check(stayedInside, "no standalone window during native wake");
                    await Task.Delay(650);
                    Check(Fits(), "snug fit preserved after native recovery");
                    Check(!wake.WaitOne(0), "no extra shortcut activation");
                    native.Close();
                    await WaitUntil(() => !CrashRecovery.Owns(w));
                    await Task.Delay(350);
                }
            }
            finally { System.IO.File.Delete(alias); }
            shell.Show();
            Check(await WaitUntil(Presented), "lifecycle fixture attached");
            await Task.Delay(600);
            Send(4);
            Check(await WaitUntil(() => !IsWindowEnabled(w.Handle)) && await Shell.RequestExit(w) != null,
                "modal dialog blocks exit request");
            await WaitUntil(() => IsWindowEnabled(w.Handle));
            Check(await RestoredAfter(1, "Tray"), "hidden tray window restored");
            await Task.Delay(650);
            Check(await RestoredAfter(2, "Minimized"), "minimized launcher restored");
            await Task.Delay(700);
            Send(2);
            await Task.Delay(1700);
            Check(IsIconic(w.Handle), "second minimize remains minimized");
            ((System.Windows.Controls.Button)shell.FindName("ActionButton")).RaiseEvent(
                new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            Check(await WaitUntil(Presented), "manual restore after repeated minimize");
            Send(3);
            Check(await WaitUntil(() => !w.Valid), "updater destroyed the old window");
            Check(await WaitUntil(() => (Find() is { } next && CrashRecovery.Owns(next)), 7500),
                "reattached replacement window after updater handoff");
            w = Find() ?? throw new Exception("Missing replacement");
            Send(5);
            await Task.Delay(200);
            Check(await Shell.RequestExit(w) != null && w.Valid, "ignored close never kills the launcher");
            Send(6);
            await Task.Delay(150);
            Check(await Shell.RequestExit(w) != null && w.Valid && !proc.HasExited, "tray-only close leaves process alive");
            Send(8);
            await Task.Delay(250);
            shell.Close();
            Check(await WaitUntil(() => proc.HasExited), "host exit sends the title-bar close command");
            using var custom = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--lifecycle-fixture") { UseShellExecute = false })!;
            Candidate? customWindow = null;
            if (!await WaitUntil(() => (customWindow = WindowFinder.Scan().SingleOrDefault(c => c.ProcessId == custom.Id)) != null))
                throw new Exception("No custom close fixture");
            var target = customWindow!;
            try
            {
                PostMessage(target.Handle, 0x8051, 10, 0);
                Check(await WaitUntil(() => (Bits(target.Handle, Win32.Style) & Caption) == 0),
                    "custom Close fixture installed its borderless frame");
                await Task.Delay(600);
                PostMessage(target.Handle, 0x112, 0xF060, 0);
                await Task.Delay(350);
                var result = target.Valid ? await Shell.RequestExit(target) : "fixture exited on system close";
                Check(result == null && custom.HasExited,
                    $"accessible custom Close button exits a launcher that ignores system Close ({result ?? "confirmed"})");
            }
            finally { if (target.Valid) PostMessage(target.Handle, 0x8051, 7, 0); }
        }
        finally
        {
            if (shell.IsVisible && shell.IsEnabled) shell.Close();
            Send(7);
            await Task.Delay(350);
        }
    }
}
