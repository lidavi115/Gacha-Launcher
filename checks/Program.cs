using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using System.Security.AccessControl;
using System.Security.Principal;
using GachaLauncher;
using static GachaLauncher.Win32;

static partial class Program
{
    [DllImport("user32")] static extern bool SetProcessDpiAwarenessContext(nint context);
    [DllImport("user32")] static extern nint MonitorFromPoint(System.Drawing.Point point, int flags);
    [DllImport("user32")] static extern int GetAwarenessFromDpiAwarenessContext(nint context);
    [DllImport("advapi32")] static extern bool OpenProcessToken(nint proc, uint rights, out nint token);
    [DllImport("advapi32")] static extern bool GetTokenInformation(nint token, int type, out int elevated, int size, out int used);
    static string? report;
    static int errors;
    [DllImport("user32")] static extern nint GetDC(nint hwnd);
    [DllImport("user32")] static extern int ReleaseDC(nint hwnd, nint dc);
    [DllImport("gdi32")] static extern uint GetPixel(nint dc, int x, int y);

    static int Colors(nint hwnd)
    {
        GetWindowRect(hwnd, out var r);
        var dc = GetDC(0);
        try
        {
            var colors = new HashSet<uint>();
            for (int x = 1; x < 8; x++)
                for (int y = 1; y < 6; y++)
                    colors.Add(GetPixel(dc, r.Left + x*r.Width/8, r.Top + y*r.Height/6));
            colors.Remove(uint.MaxValue);
            return colors.Count;
        }
        finally { ReleaseDC(0, dc); }
    }

    static async Task RenderTest(Profile profile, Window host, NativePanel panel)
    {
        var w = new WindowFinder(profile).Find() ?? throw new Exception("Open the launcher independently first.");
        if (IsZoomed(w.Handle) || !IsWindowEnabled(w.Handle)) throw new Exception("Busy or maximized window");
        bool minimized = IsIconic(w.Handle);
        try
        {
            if (minimized)
            {
                ShowWindowAsync(w.Handle, 4);
                await Task.Delay(750);
                if (!GetWindowRect(w.Handle, out var restored) || IsIconic(w.Handle)) throw new Exception("Restore launcher first");
                w = w with { Bounds = restored };
            }
            await RenderPass(profile, host, panel, w);
        }
        finally { if (minimized && w.Valid) ShowWindowAsync(w.Handle, 7); }
    }

    static async Task RenderPass(Profile profile, Window host, NativePanel panel, Candidate w)
    {
        var context = GetWindowDpiAwarenessContext(w.Handle);
        uint style = Bits(w.Handle, Win32.Style), ex = Bits(w.Handle, Extended);
        Say($"{profile.Name} {DpiMode(context)} {w.Bounds.Width}x{w.Bounds.Height} {w.ClassName}");
        var h = new WindowInteropHelper(host).Handle;
        host.Topmost = true; // Only the opt-in display test must stay unobscured.
        panel.Visibility = Visibility.Visible;
        host.Activate();
        await Task.Delay(500);
        GetWindowRect(panel.Handle, out var area);
        var dc = GetDC(0);
        try { Check(GetPixel(dc, area.Left+10, area.Top+10) == 0, "black native panel"); }
        finally { ReleaseDC(0, dc); }
        for (int i = 0; i < 3; i++)
        {
            panel.Visibility = Visibility.Hidden;
            var session = await Task.Run(() => IntegrationSession.Attach(w, profile with { Mode = Integration.Embed }, panel.Handle));
            try
            {
                for (int j = 0; j < 3; j++)
                {
                    panel.Visibility = Visibility.Visible;
                    session.Present(h, area);
                    await Task.Delay(450);
                    session.Present(h, area);
                    await Task.Delay(300);
                    var count = Colors(w.Handle);
                    GetWindowRect(w.Handle, out var rect);
                    bool hit = HitTest(w.Handle);
                    bool dpi = AreDpiAwarenessContextsEqual(context, GetWindowDpiAwarenessContext(w.Handle));
                    bool centered = Math.Abs(rect.Left+rect.Right-area.Left-area.Right)<=3 && Math.Abs(rect.Top+rect.Bottom-area.Top-area.Bottom)<=3;
                    Check(count > 3 && hit && dpi && centered && IsWindowVisible(w.Handle) && GetParent(w.Handle) == panel.Handle,
                        $"embed {i+1}, show {j+1}, colors {count}, hit {hit}, DPI preserved {dpi}, centered {centered}, size {rect.Width}x{rect.Height}");
                    session.Conceal();
                    panel.Visibility = Visibility.Hidden;
                    await Task.Delay(250);
                }
            }
            finally { await Task.Run(session.Detach); }
            await Task.Delay(450);
            bool released = IsWindowVisible(w.Handle) && GetParent(w.Handle) == 0 &&
                AreDpiAwarenessContextsEqual(context, GetWindowDpiAwarenessContext(w.Handle)) &&
                Bits(w.Handle, Win32.Style) == style && Bits(w.Handle, Extended) == ex &&
                GetWindowRect(w.Handle, out var end) && end.Equals(w.Bounds);
            Check(released, "released launcher with original DPI, styles and dimensions");
            if (!released) break;
        }
    }

    static string Elevation(int pid)
    {
        nint proc = OpenProcess(0x1000, false, pid);
        nint token = 0;
        try { return OpenProcessToken(proc, 8, out token) && GetTokenInformation(token, 20, out int elevated, 4, out _)
            ? (elevated == 0 ? "standard" : "elevated") : "unknown"; }
        finally { if (token != 0) CloseHandle(token); if (proc != 0) CloseHandle(proc); }
    }

    static void Say(string line)
    {
        Console.WriteLine(line);
        if (report != null) File.AppendAllText(report, line + Environment.NewLine);
    }
    static void Check(bool condition, string what)
    {
        if (!condition) errors++;
        Say((condition ? "PASS " : "FAIL ") + what);
    }

    [STAThread]
    static int Main(string[] args)
    {
        SetProcessDpiAwarenessContext(-4);
        if (args is ["--lifecycle-fixture"]) return LifecycleFixture();
        if (args is ["--wake-fixture", var signal] && Guid.TryParseExact(signal, "N", out var signalId))
        {
            using var wake = EventWaitHandle.OpenExisting("GachaFixture." + signalId.ToString("N"));
            return wake.Set() ? 0 : 1;
        }
        if (args is ["--orphan-fixture", var target] && int.TryParse(target, out int fixturePid))
        {
            var fixture = WindowFinder.Scan().Single(w => w.ProcessId == fixturePid && w.File == Environment.ProcessPath);
            CrashRecovery.Record(fixture);
            _ = IntegrationSession.Attach(fixture, new Profile(), 0);
            Thread.Sleep(1200);
            return 0; // Intentionally exit without detaching this disposable test window.
        }
        if (args is [] or ["--mixed"] or ["--lifecycle"])
        {
            var path = typeof(Shell).Assembly.Location;
            Say("Loaded SHA256 " + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path))));
        }
        if (args is ["--profile-check", var key] && Guid.TryParseExact(key, "N", out var testId))
        {
            // Test only a disposable profile beside the checker, never the real store.
            var path = Path.Combine(AppContext.BaseDirectory, "test-" + testId.ToString("N"));
            using var identity = WindowsIdentity.GetCurrent();
            if (Startup.IsAdministrator())
            {
                var dir = new DirectoryInfo(path);
                if (dir.Exists) return 1;
                var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
                var acl = new DirectorySecurity();
                acl.SetAccessRuleProtection(true, false);
                acl.SetOwner(admins);
                acl.AddAccessRule(new FileSystemAccessRule(admins, FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
                dir.Create(acl);
                var store = new Configuration(path, identity.User);
                store.Save(new Preferences { Launchers = [new Profile { Name = "Disposable", Executable = Environment.ProcessPath! }] });
                return 0;
            }
            var standard = new Configuration(path, identity.User, true);
            var prefs = standard.Load();
            Check(prefs.Launchers.Single().Name == "Disposable", "standard process can read the protected profile");
            prefs.X = -300;
            standard.Save(prefs);
            Check(standard.Load().X == -300, "standard layout saved");
            try
            {
                using var test = File.Open(Path.Combine(path, "launchers.json"), FileMode.Open, FileAccess.Write);
                Check(false, "standard process must not be able to write launch instructions");
            }
            catch (UnauthorizedAccessException) { Check(true, "standard process denied profile writes"); }
            return errors;
        }
        if (args.FirstOrDefault() == "--edit-fixture") return EditFixture(int.Parse(args[1]));
        bool mixed = args.FirstOrDefault() == "--mixed";
        if (args.FirstOrDefault() == "--fixture")
        {
            var fixture = new Window { Title = "Disposable launcher fixture", Width = 480, Height = 320,
                Content = new System.Windows.Controls.TextBox { Text = "Launcher input test" } };
            var lifetime = new DispatcherTimer { Interval = TimeSpan.FromSeconds(75) };
            lifetime.Tick += (_, _) => fixture.Close();
            lifetime.Start();
            var fixtureApp = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose, MainWindow = fixture };
            new Window { Title = "Background fixture", Width = 465, Height = 310 }.Show();
            return fixtureApp.Run(fixture);
        }

        bool tabs = args.FirstOrDefault() == "--tabs";
        bool render = args.FirstOrDefault() == "--render";
        bool live = (tabs || render || args.FirstOrDefault() == "--live") && args.Length > 1;
        if (live) report = Path.Combine(AppContext.BaseDirectory, "live.log");
        var app = new Application();
        app.Resources = new ResourceDictionary { Source = new Uri("/GachaLauncher;component/Theme.xaml", UriKind.Relative) };
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        var panel = new NativePanel();
        var host = new Window { Title = "Gacha Launcher · compatibility check", Width = live ? 1500 : 780,
            Height = live ? 920 : 510, WindowStartupLocation = WindowStartupLocation.CenterScreen, Content = panel };
        host.ContentRendered += async (_, _) => {
            try
            {
                var h = new WindowInteropHelper(host).Handle;
                Say($"Host {Elevation(Environment.ProcessId)}, DPI {GetDpiForWindow(h)}, {DateTime.Now:s}");
                if (live)
                {
                    Configuration.Open().Load();
                    Say("Protected configuration accessible");
                    var profiles = args.Skip(1).Select(LauncherFiles.Import).ToArray();
                    if (render)
                    {
                        foreach (var profile in profiles)
                        {
                            try { await RenderTest(profile, host, panel); }
                            catch (Exception ex) { Say("ERROR " + ex.Message); errors++; }
                        }
                        return;
                    }
                    var tasks = profiles.Select(p => Task.Run(() => LauncherProcess.Acquire(p with { Timeout = 35 }, false, default))).ToArray();
                    await Task.WhenAll(tasks);
                    if (tabs)
                    {
                        host.Hide();
                        await CheckSidebar(profiles, tasks.Select(t => t.Result ?? throw new Exception("Missing window")).ToArray(), panel.Handle);
                        return;
                    }
                    for (int i = 0; i < tasks.Length; i++)
                    {
                        var p = profiles[i];
                        Say(p.Name);
                        if (tasks[i].Result is { } w) await Exercise(w, p, panel.Handle, h);
                        else Check(false, "stable window detection");
                    }
                }
                else if (args is ["--lifecycle"])
                    await LifecycleTests(Directory.CreateTempSubdirectory("launcher-life-").FullName,
                        new Profile { Executable = Environment.ProcessPath!, Name = "Fixture", CloseOnExit = false });
                else if (mixed) await MixedChecks(host, panel);
                else
                {
                    var p = new Profile { Executable = Environment.ProcessPath!, Name = "Fixture", Arguments = "--fixture", CloseOnExit = false };
                    var folder = Directory.CreateTempSubdirectory("launcher-check-");
                    var store = new Configuration(folder.FullName);
                    Check(store.Load().Launchers.Count == 0, "empty startup");
                    store.Save(new Preferences { Launchers = [p], Selected = p.Id });
                    Check(store.Load().Launchers.Single() == p && store.Load().Selected == p.Id, "JSON round trip");
                    foreach (var bad in new[] { "relative.exe", @"\\host\share\file.exe", @"C:\file.cmd", @"C:\a.exe:other.exe" })
                    {
                        try { LauncherFiles.Local(bad); Check(false, "reject unsupported path"); }
                        catch (Exception ex) when (ex is IOException or ArgumentException) { Check(true, "reject unsupported path"); }
                    }
                    var shell = new Shell(store, new Preferences());
                    shell.Show();
                    var editor = new Editor(p, true) { Owner = shell };
                    editor.Show();
                    await Task.Delay(180);
                    Check(shell.IsVisible && editor.IsVisible, "empty shell and profile editor");
                    editor.Close();
                    var shellHandle = new WindowInteropHelper(shell).Handle;
                    var flags = Bits(shellHandle, Win32.Style);
                    Check((flags & (Win32.Frame | 0x10000)) == 0 && (flags & 0x20000) != 0, "fixed window with minimize only");
                    PostMessage(shellHandle, 0x00A3, 2, 0);
                    PostMessage(shellHandle, 0x0112, 0xF030, 0);
                    await Task.Delay(150);
                    Check(!IsZoomed(shellHandle), "title double-click and maximize blocked");
                    shell.Close();
                    using var proc = Process.Start(new ProcessStartInfo(p.Executable, "--fixture") { UseShellExecute = false })!;
                    try
                    {
                        var w = await Task.Run(() => LauncherProcess.Acquire(p with { Timeout = 8 }, false, default));
                        if (w == null || w.ProcessId != proc.Id) throw new InvalidOperationException("Could not detect the fixture.");
                        Check(new WindowFinder(p).Matches(w.File), "executable match");
                        var missing = p with { Executable = Path.Combine(folder.FullName, "Missing.exe"), Id = Guid.NewGuid() };
                        Check(!Startup.NeedsAdmin(new Preferences()), "empty startup without elevation");
                        Check(!Startup.NeedsAdmin(new Preferences { Launchers = [p, missing with { AutoStart = false }] }),
                            "reuse existing standard launcher and ignore disabled launcher");
                        Check(Startup.NeedsAdmin(new Preferences { Launchers = [p, missing] }), "one missing launcher requires elevation");
                        Check(await LauncherProcess.Acquire(missing, false, default, true) == null, "standard session cannot launch a missing executable");
                        await Exercise(w, p, panel.Handle, h);
                        var second = WindowFinder.Scan().Single(c => c.ProcessId == proc.Id && c.Handle != w.Handle);
                        var testShell = new Shell(store, new Preferences { Launchers = [
                            p with { WindowClass = w.ClassName },
                            p with { Id = Guid.NewGuid(), WindowClass = second.ClassName }
                        ] });
                        testShell.Show();
                        await Task.Delay(2600);
                        var testHandle = new WindowInteropHelper(testShell).Handle;
                        var view = (System.Windows.Controls.Grid)testShell.FindName("Viewport");
                        bool Snug()
                        {
                            GetWindowRect(w.Handle, out var bounds);
                            var delta = view.PointToScreen(new Point(view.ActualWidth, view.ActualHeight)) - view.PointToScreen(new Point());
                            return Math.Abs(delta.X - bounds.Width) <= 1 && Math.Abs(delta.Y - bounds.Height) <= 1;
                        }
                        Check(Snug(), "fit to smaller live window");
                        Check(!IsWindowVisible(second.Handle), "second fixture docked and hidden");
                        var rail = (System.Windows.Controls.StackPanel)testShell.FindName("Tabs");
                        async Task SelectFixture(int index, Candidate visible, Candidate hidden)
                        {
                            var row = (System.Windows.Controls.Grid)rail.Children[index];
                            var button = (System.Windows.Controls.Button)row.Children[0];
                            button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                            await Task.Delay(350);
                            Check(IsWindowVisible(visible.Handle) && !IsWindowVisible(hidden.Handle),
                                $"fresh shell selected fixture {index + 1}");
                        }
                        await SelectFixture(1, second, w);
                        await SelectFixture(0, w, second);
                        GetWindowRect(testHandle, out var initial);
                        SetWindowPos(testHandle, 0, 0, 0, initial.Width + 200, initial.Height + 120, NoMove | NoZ | NoActivate);
                        await Task.Delay(650);
                        Check(Snug(), "remove excess space after enlargement");
                        bool stable = true;
                        for (int click = 0; click < 15; click++)
                        {
                            PostMessage(testHandle, 0x00A1, 2, 0);
                            PostMessage(testHandle, 0x0202, 0, 0);
                            await Task.Delay(30);
                            stable &= IsWindowVisible(w.Handle) && GetWindow(testHandle, 3) == w.Handle;
                        }
                        Check(stable, "launcher above host through rapid caption presses");
                        // Pause past the first fit. Change only the inner window,
                        // without sending any more motion to the captured host.
                        PostMessage(testHandle, 0x00A1, 2, 0);
                        await Task.Delay(260);
                        GetWindowRect(w.Handle, out var originalSize);
                        foreach (var extra in new[] { 70, 0 })
                        {
                            SetWindowPos(w.Handle, 0, 0, 0, originalSize.Width + extra, originalSize.Height + extra,
                                NoMove | NoZ | NoActivate);
                            var timer = Stopwatch.StartNew();
                            bool visible = true;
                            do
                            {
                                await Task.Delay(1);
                                visible &= IsWindowVisible(w.Handle);
                            } while (!Snug() && timer.ElapsedMilliseconds < 300);
                            Check(Snug() && visible && timer.ElapsedMilliseconds < 150,
                                $"paused drag fit (+{extra}px) after {timer.ElapsedMilliseconds}ms, visible={visible}");
                        }
                        PostMessage(testHandle, 0x0202, 0, 0);
                        await Task.Delay(180);
                        var homeMonitor = MonitorFromWindow(testHandle, 2);
                        var homeDpi = GetDpiForWindow(testHandle);
                        var work = WorkArea(testHandle);
                        async Task CheckBoundaries()
                        {
                            // The rail offsets the content center from the host center.
                            // Stop in that narrow band, rather than jumping past it.
                            var screen = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
                            if (!GetMonitorInfo(homeMonitor, ref screen)) return;
                            foreach (var boundary in new[] { screen.Monitor.Right, screen.Monitor.Left })
                            {
                                int adjacentX = boundary == screen.Monitor.Right ? boundary + 1 : boundary - 1;
                                if (MonitorFromPoint(new(adjacentX, 300), 0) == 0) continue;
                                Say($"Testing boundary {boundary}");
                                PostMessage(testHandle, 0x00A1, 2, 0);
                                await Task.Delay(40);
                                bool snugAcross = true;
                                foreach (int offset in new[] { -120, -60, -36, -18, -5, 5, 18, 36, 60, 120, 60, 36, 18, 5, -5, -18 })
                                {
                                    GetWindowRect(testHandle, out var currentHost);
                                    SetWindowPos(testHandle, 0, boundary + offset - currentHost.Width / 2, 200,
                                        0, 0, NoSize | NoZ | NoActivate);
                                    await Task.Delay(260);
                                    GetWindowRect(testHandle, out var shellBounds);
                                    GetWindowRect(w.Handle, out var childBounds);
                                    Say($"Offset {offset}: centers {(shellBounds.Left+shellBounds.Right)/2-boundary}/{(childBounds.Left+childBounds.Right)/2-boundary}, DPI {GetDpiForWindow(testHandle)}/{GetDpiForWindow(w.Handle)}/{GetDpiForWindow(second.Handle)}, snug {Snug()}");
                                    snugAcross &= Snug();
                                }
                                Check(snugAcross, "snug throughout slow crossing in both directions");
                                await Task.Delay(700);
                                GetWindowRect(w.Handle, out var inner);
                                GetWindowRect(testHandle, out var outer);
                                Say($"Seam host {outer.Width}x{outer.Height}, visible {inner.Width}x{inner.Height}, DPI host/visible/hidden {GetDpiForWindow(testHandle)}/{GetDpiForWindow(w.Handle)}/{GetDpiForWindow(second.Handle)}");
                                Check(Snug() && IsWindowVisible(w.Handle), "snug while paused at sidebar offset");
                                PostMessage(testHandle, 0x0202, 0, 0);
                                await Task.Delay(650);
                                Check(Snug() && IsWindowVisible(w.Handle), "snug after releasing at sidebar offset");
                                SetWindowPos(testHandle, 0, initial.Left, initial.Top, 0, 0, NoSize | NoZ | NoActivate);
                                await Task.Delay(850);
                            }
                        }
                        await CheckBoundaries();
                        int edgeX = work.Right - initial.Width + 90;
                        SetWindowPos(testHandle, 0, edgeX, initial.Top, initial.Width + 40, initial.Height, NoZ | NoActivate);
                        await Task.Delay(750);
                        GetWindowRect(testHandle, out var edge);
                        Check(edge.Left == edgeX && edge.Top == initial.Top && Snug(), "fit preserves position across monitor edge");
                        SetWindowPos(testHandle, 0, initial.Left, initial.Top, 0, 0, NoSize | NoZ | NoActivate);
                        for (int x = -8000; x <= 10000; x += 640)
                        {
                            var monitor = MonitorFromPoint(new System.Drawing.Point(x, 500), 0);
                            if (monitor == 0 || monitor == homeMonitor) continue;
                            async Task DragTo(int left, int top)
                            {
                                int events = 0;
                                GetWindowRect(testHandle, out var before);
                                var last = before;
                                nint Count(nint hwnd, int msg, nint wp, nint lp, ref bool handled)
                                {
                                    // A DPI-dependent border can change client dimensions
                                    // and emit WM_SIZE without changing the outer rectangle.
                                    if (msg == 0x0047 && GetWindowRect(hwnd, out var now))
                                    {
                                        if (now.Width != last.Width || now.Height != last.Height) events++;
                                        last = now;
                                    }
                                    return 0;
                                }
                                var source = HwndSource.FromHwnd(testHandle)!;
                                source.AddHook(Count);
                                var from = GetDpiForWindow(testHandle);
                                PostMessage(testHandle, 0x00A1, 2, 0);
                                await Task.Delay(50);
                                SetWindowPos(testHandle, 0, left, top, 0, 0, NoSize | NoZ | NoActivate);
                                await Task.Delay(900);
                                var to = GetDpiForWindow(testHandle);
                                GetWindowRect(testHandle, out var held);
                                Check(Snug() && (from == to || events > 0),
                                    $"held {from} to {to} DPI: {events} outer resizes, {before.Width}x{before.Height} to {held.Width}x{held.Height}");
                                Check(GetDpiForWindow(second.Handle) == to, "hidden window scaled before release");
                                events = 0;
                                PostMessage(testHandle, 0x0202, 0, 0);
                                await Task.Delay(1100);
                                source.RemoveHook(Count);
                                Check(events == 0 && Snug(), $"stable on release ({events} physical resizes)");
                            }
                            await DragTo(x - 300, 300);
                            uint otherDpi = GetDpiForWindow(testHandle);
                            await DragTo(initial.Left, initial.Top);
                            Check(Snug() && GetDpiForWindow(testHandle) == homeDpi, $"fit on return to {homeDpi} DPI");
                            if (otherDpi != homeDpi) break;
                        }
                        testShell.Close();
                        await Task.Delay(600);
                        // Reuse the same processes with a native active tab and a docked background tab.
                        testShell = new Shell(store, new Preferences { Launchers = [
                            p with { WindowClass = w.ClassName, Mode = Integration.Embed },
                            p with { Id = Guid.NewGuid(), WindowClass = second.ClassName }
                        ] });
                        testShell.Show();
                        await Task.Delay(2600);
                        testHandle = new WindowInteropHelper(testShell).Handle;
                        view = (System.Windows.Controls.Grid)testShell.FindName("Viewport");
                        Check(GetParent(w.Handle) != 0 && !IsWindowVisible(second.Handle), "native tab with hidden docked tab");
                        GetWindowRect(testHandle, out initial);
                        homeMonitor = MonitorFromWindow(testHandle, 2);
                        await CheckBoundaries();
                        testShell.Close();
                        await Task.Delay(600);
                    }
                    finally
                    {
                        foreach (var item in WindowFinder.Scan().Where(c => c.ProcessId == proc.Id))
                            PostMessage(item.Handle, 0x0010, 0, 0);
                    }
                }
            }
            catch (Exception e) { Say("ERROR " + e); errors++; }
            finally
            {
                Say("Finished, failures = " + errors);
                app.Shutdown(errors);
                Dispatcher.CurrentDispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
            }
        };
        return app.Run(host);
    }

    static async Task CheckSidebar(Profile[] profiles, Candidate[] windows, nint panel)
    {
        var before = windows.Select(w => (min: IsIconic(w.Handle), ex: Bits(w.Handle, Extended),
            context: GetWindowDpiAwarenessContext(w.Handle), style: Bits(w.Handle, Win32.Style))).ToArray();
        var data = new Preferences { Selected = profiles.Last().Id };
        for (int i = 0; i < profiles.Length; i++)
        {
            bool native = Embedding.CanHost(panel, windows[i].Handle);
            data.Launchers.Add(profiles[i] with { Arguments = "", Mode = native ? Integration.Embed : Integration.Dock });
        }
        var config = new Configuration(Directory.CreateTempSubdirectory("launcher-tabs-").FullName);
        var shell = new Shell(config, data) { Topmost = true };
        var closed = new TaskCompletionSource();
        shell.Closed += (_, _) => closed.TrySetResult();
        shell.Show();
        try
        {
            await Task.Delay(3800);
            Check(IsWindowVisible(windows.Last().Handle) && windows.Count(w => IsWindowVisible(w.Handle)) == 1, "remembered selection");
            var tabList = (System.Windows.Controls.StackPanel)shell.FindName("Tabs");
            var viewport = (System.Windows.Controls.Grid)shell.FindName("Viewport");
            var hwnd = new WindowInteropHelper(shell).Handle;
            GetWindowRect(hwnd, out var home);
            async Task SwitchAll()
            {
              GetWindowRect(hwnd, out var initial);
              Say($"Switching at {GetDpiForWindow(hwnd)} DPI");
              for (int i = 0; i < windows.Length; i++)
              {
                var row = (System.Windows.Controls.Grid)tabList.Children[i];
                var button = (System.Windows.Controls.Button)row.Children[0];
                button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                await Task.Delay(800);
                var w = windows[i];
                var p = data.Launchers[i];
                var origin = viewport.PointToScreen(new Point());
                var far = viewport.PointToScreen(new Point(viewport.ActualWidth, viewport.ActualHeight));
                GetWindowRect(w.Handle, out var rect);
                GetWindowRect(hwnd, out var size);
                Say($"{p.Name} {p.Mode} {rect.Width}x{rect.Height} in {far.X-origin.X}x{far.Y-origin.Y}");
                Check(IsWindowVisible(w.Handle) && windows.Count(c => IsWindowVisible(c.Handle)) == 1, "only selected launcher visible");
                Check(Math.Abs(origin.X + far.X - rect.Left - rect.Right) <= 3 &&
                    Math.Abs(origin.Y + far.Y - rect.Top - rect.Bottom) <= 3, "centered in viewport");
                Check((GetParent(w.Handle) != 0) == (p.Mode == Integration.Embed), "selected mode");
                Check(size.Width == initial.Width && size.Height == initial.Height, "stable host dimensions");
                Check(AreDpiAwarenessContextsEqual(before[i].context, GetWindowDpiAwarenessContext(w.Handle)), "DPI mode preserved");
                Check(Colors(w.Handle) > 3 && HitTest(w.Handle), "visible content and center hit test");
              }
            }
            await SwitchAll();
            var homeDpi = GetDpiForWindow(hwnd);
            var homeMonitor = MonitorFromWindow(hwnd, 2);
            for (int x = -8000; x < 10000; x += 640)
            {
                var monitor = MonitorFromPoint(new(x, 500), 0);
                if (monitor == 0 || monitor == homeMonitor) continue;
                var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
                if (!GetMonitorInfo(monitor, ref info)) continue;
                SetWindowPos(hwnd, 0, info.Work.Left+10, info.Work.Top+10, 0, 0, NoSize | NoZ | NoActivate);
                await Task.Delay(1500);
                if (GetDpiForWindow(hwnd) != homeDpi) { await SwitchAll(); break; }
            }
            SetWindowPos(hwnd, 0, home.Left, home.Top, 0, 0, NoSize | NoZ | NoActivate);
            await Task.Delay(1500);
            await SwitchAll();
            shell.WindowState = WindowState.Minimized;
            await Task.Delay(600);
            Check(!windows.Any(c => IsWindowVisible(c.Handle)), "hide on host minimize");
            shell.WindowState = WindowState.Normal;
            await Task.Delay(800);
            Check(IsWindowVisible(windows.Last().Handle), "show on host restore");
        }
        finally
        {
            shell.Close();
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Task.Delay(800);
        }
        for (int i = 0; i < windows.Length; i++)
        {
            nint h = windows[i].Handle;
            Check(GetParent(h) == 0 && IsWindowVisible(h) && IsIconic(h) == before[i].min && Bits(h, Extended) == before[i].ex &&
                Bits(h, Win32.Style) == before[i].style && AreDpiAwarenessContextsEqual(before[i].context, GetWindowDpiAwarenessContext(h)),
                "released " + profiles[i].Name);
        }
    }

    static async Task Exercise(Candidate w, Profile p, nint panel, nint host)
    {
        nint h = w.Handle;
        bool minimized = IsIconic(h);
        if (minimized)
        {
            ShowWindowAsync(h, 4);
            await Task.Delay(800);
            if (IsIconic(h) || !GetWindowRect(h, out var restored)) { Check(false, "restore minimized launcher"); return; }
            w = w with { Bounds = restored };
            Check(true, "restore minimized launcher");
        }
        try { await Modes(w, p, panel, host); }
        finally { if (minimized && w.Valid) ShowWindowAsync(h, 7); }
    }

    static async Task Modes(Candidate w, Profile p, nint panel, nint host)
    {
        nint h = w.Handle;
        var originalDpi = GetDpiForWindow(h);
        uint style = Bits(h, Win32.Style), ex = Bits(h, Extended);
        Say($"{w.File} PID {w.ProcessId} {Elevation(w.ProcessId)} {w.ClassName} {w.Bounds.Width}x{w.Bounds.Height} " +
            $"DPI {GetDpiForWindow(h)} awareness {GetAwarenessFromDpiAwarenessContext(GetWindowDpiAwarenessContext(h))} " +
            $"style {style:X8} ex {ex:X8}");
        if (!IsWindowEnabled(h) || IsIconic(h) || IsZoomed(h)) { Say("Skipped busy or minimized/maximized window"); return; }
        foreach (var mode in new[]{ Integration.Dock, Integration.Embed })
        {
            if (mode == Integration.Embed && !Embedding.CanHost(panel, h))
            { Say("Skipped native embedding due to DPI mismatch"); continue; }
            IntegrationSession? session = null;
            try
            {
                session = await Task.Run(() => IntegrationSession.Attach(w, p with { Mode = mode }, panel));
                GetWindowRect(panel, out var area);
                session.Present(host, area);
                await Task.Delay(450);
                session.Present(host, area);
                await Task.Delay(250);
                GetWindowRect(h, out var placed);
                Say($"{mode} {placed.Left},{placed.Top} {placed.Width}x{placed.Height} panel {area.Left},{area.Top} {area.Width}x{area.Height}");
                Check(IsWindowVisible(h) && GetParent(h) == (mode == Integration.Dock ? 0 : panel), mode + " visibility and parent");
                Check(Math.Abs(placed.Left - area.Left - (area.Width - placed.Width)/2) < 2 &&
                      Math.Abs(placed.Top - area.Top - (area.Height - placed.Height)/2) < 2, mode + " centered");
                var ratio = (double)GetDpiForWindow(h) / originalDpi;
                bool samePixels = placed.Width == w.Bounds.Width && placed.Height == w.Bounds.Height;
                bool scaled = Math.Abs(placed.Width - ratio * w.Bounds.Width) < 2 && Math.Abs(placed.Height - ratio * w.Bounds.Height) < 2;
                Check(samePixels || scaled, mode + " native dimensions");
                Check((Bits(h, Extended) & (Tool | AppWindow)) == Tool, mode + " taskbar style");
                session.Conceal();
                await Task.Delay(300);
                Check(!IsWindowVisible(h), mode + " hide");
                session.Present(host, area);
                await Task.Delay(300);
                Check(IsWindowVisible(h), mode + " show");
            }
            catch (Exception e) { Say("ERROR " + e); errors++; }
            finally { if (session != null) await Task.Run(session.Detach); }
            await Task.Delay(400);
            GetWindowRect(h, out var end);
            if (!end.Equals(w.Bounds)) Say($"Restore rect {end.Left},{end.Top} {end.Width}x{end.Height} expected {w.Bounds.Left},{w.Bounds.Top} {w.Bounds.Width}x{w.Bounds.Height}");
            Check(GetParent(h) == 0 && IsWindowVisible(h) && Bits(h, Extended) == ex &&
                Bits(h, Win32.Style) == style && end.Equals(w.Bounds), mode + " restore styles, parent, position and size");
        }
    }
}



