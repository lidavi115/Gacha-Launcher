using System.Windows.Threading;
using System.Windows.Input;
using Microsoft.Win32;
using System.Windows.Media.Imaging;

namespace GachaLauncher;

partial class Shell : Window
{
    sealed class Tab(Profile p)
    {
        public Profile Profile = p;
        public readonly BitmapSource? SidebarIcon = LauncherFiles.Image(p);
        public readonly Lifecycle Life = new();
        public IntegrationSession? Session;
        public Candidate? External;
        public nint Claimed;
        public bool WasMinimized;
        public bool NativeFailed;
        public bool WaitingForExisting;
        public Task? Scaling;
        public CancellationTokenSource? Search;
        public Task? Work;
        public string? Error;
        public bool Busy => Work is { IsCompleted: false } && Session == null && External == null && Error == null;
    }

    readonly Configuration store;
    readonly Preferences preferences;
    readonly List<Tab> tabs;
    readonly DispatcherTimer watch = new() { Interval = TimeSpan.FromMilliseconds(450) };
    readonly DispatcherTimer fit = new(DispatcherPriority.Input);
    static readonly TimeSpan dragInterval = TimeSpan.FromMilliseconds(8);
    bool fitPending;
    bool captionDown, dragging, applyingFit;
    System.Drawing.Point cursorStart;
    Rect dragStart;
    nint lastMonitor;
    (int Width, int Height) measured;
    [DllImport("user32")] static extern bool GetCursorPos(out System.Drawing.Point point);
    [DllImport("user32")] static extern nint SetCapture(nint hwnd);
    [DllImport("user32")] static extern bool ReleaseCapture();
    Tab? active;
    nint host;
    bool closing, closed, dialog, ready, handoff;
    string? notice;
    Point dragOrigin;

    internal Shell(Configuration config, Preferences data)
    {
        InitializeComponent();
        UpdateAppIcon();
        KeyDown += (_, e) => {
            if (e.Key != Key.F1) return;
            e.Handled = true;
            OpenManual(this, e);
        };
        store = config;
        preferences = data;
        tabs = data.Launchers.Select(p => new Tab(p)).ToList();
        active = tabs.FirstOrDefault(t => t.Profile.Id == data.Selected) ?? tabs.FirstOrDefault();
        SourceInitialized += (_, _) => {
            host = new WindowInteropHelper(this).Handle;
            Dark(this);
            HwndSource.FromHwnd(host)?.AddHook(HostMessage);
        };
        Loaded += (_, _) => {
            RestoreLocation();
            ready = true;
            RenderTabs();
            foreach (var t in tabs.Where(t => t.Profile.AutoStart && t.Profile.Mode != Integration.Embed)) Begin(t);
            Refresh();
            watch.Start();
        };
        ContentRendered += StartNativeTabs;
        watch.Tick += (_, _) => MonitorTabs();
        fit.Tick += (_, _) => {
            if (!captionDown) fit.Stop();
            if (!fitPending && measured == MeasureLaunchers()) return;
            fitPending = false;
            FitWindows();
        };
        LocationChanged += (_, _) => {
            if (ready && WindowState == WindowState.Normal && MonitorFromWindow(host, 2) != lastMonitor)
            {
                lastMonitor = MonitorFromWindow(host, 2);
                MoveHiddenWindows();
                ScheduleFit();
            }
            Align();
        };
        SizeChanged += (_, _) => { if (ready) ScheduleFit(); Align(); };
        StateChanged += (_, _) => { ScheduleFit(); Align(); };
        DpiChanged += (_, _) => ScheduleFit();
        Activated += (_, _) => Dispatcher.BeginInvoke(Align);
        Closing += Shutdown;
    }

    void StartNativeTabs(object? sender, EventArgs e)
    {
        ContentRendered -= StartNativeTabs;
        if (closing) return;
        foreach (var t in tabs.Where(t => t.Profile.AutoStart && t.Profile.Mode == Integration.Embed)) Begin(t);
        Refresh();
    }

    void UpdateAppIcon()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        bool light = key?.GetValue("AppsUseLightTheme") is int value && value != 0;
        Icon = BitmapFrame.Create(new Uri(light ? "pack://application:,,,/Icons/rocket-black.ico" :
            "pack://application:,,,/Icons/rocket-white.ico", UriKind.Absolute));
        if (host != 0) WhiteCaptionIcon(host);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct WindowPosition
    {
        public nint Window, After;
        public int X, Y, Width, Height;
        public uint Flags;
    }

    nint HostMessage(nint hwnd, int message, nint w, nint l, ref bool handled)
    {
        // A normal caption press activates and raises the black host before the
        // foreign window can respond. Keep a plain click out of the move loop.
        if (!dialog && !closing && ready && message is 0x0021 or 0x00A1)
        {
            var current = active?.Session as Docking;
            nint launcher = current?.Window.Valid == true ? current.Window.Handle : 0;
            bool docked = launcher != 0 && IsWindowVisible(launcher) && IsWindowEnabled(launcher);
            if (docked && message == 0x0021 && (l & 0xffff) == 2 && ((l >> 16) & 0xffff) == 0x00A1)
            {
                handled = true;
                return 3; // WM_MOUSEACTIVATE: MA_NOACTIVATE
            }
            if (message == 0x00A1 && w == 2 && GetCursorPos(out cursorStart) && GetWindowRect(hwnd, out dragStart))
            {
                // Use the same free drag in every mode, outside the system snap loop.
                if (docked && GetForegroundWindow() != hwnd && GetForegroundWindow() != launcher)
                {
                    SetForegroundWindow(launcher);
                    if (GetForegroundWindow() == launcher)
                        SetWindowPos(hwnd, launcher, 0, 0, 0, 0, NoSize | NoMove | NoActivate);
                }
                captionDown = true;
                ScheduleFit();
                dragging = false;
                SetCapture(hwnd);
                handled = true;
            }
        }
        if (captionDown && message == 0x0200 && (w & 1) != 0 && GetCursorPos(out var cursor))
        {
            int dx = cursor.X - cursorStart.X, dy = cursor.Y - cursorStart.Y;
            dragging |= Math.Abs(dx) >= 4 || Math.Abs(dy) >= 4;
            if (dragging)
                SetWindowPos(hwnd, 0, dragStart.Left + dx, dragStart.Top + dy, 0, 0, NoSize | NoZ | NoActivate);
            handled = true;
        }
        if (captionDown && message is 0x0202 or 0x0215 or 0x001F)
        {
            captionDown = false;
            if (message != 0x0215) ReleaseCapture();
            dragging = false;
            // One final sample on the next tick, even if the pointer stopped.
            ScheduleFit(true);
        }
        // WM_DISPLAYCHANGE and SPI_SETWORKAREA (e.g. taskbar moved).
        if (message == 0x007E || (message == 0x001A && w == 0x002F))
        {
            checkReachability = true;
            ScheduleFit();
        }
        if (message == 0x001A) Dispatcher.BeginInvoke(UpdateAppIcon);
        if (message == 0x0046 && l != 0 && captionDown)
        {
            // Size from measured windows, not the speculative WM_DPICHANGED
            // rectangle. Anchor the center horizontally so a size change alone
            // cannot move the majority of the host back across the seam.
            var move = Marshal.PtrToStructure<WindowPosition>(l);
            if (!applyingFit) move.Flags |= NoSize;
            if (dragging && (applyingFit || (move.Flags & NoMove) == 0) &&
                GetCursorPos(out var pointer) && GetWindowRect(hwnd, out var currentRect))
            {
                int width = applyingFit ? move.Width : currentRect.Width;
                move.Flags &= ~NoMove;
                move.X = dragStart.Left + pointer.X - cursorStart.X + (dragStart.Width - width) / 2;
                move.Y = dragStart.Top + pointer.Y - cursorStart.Y;
            }
            Marshal.StructureToPtr(move, l, false);
        }
        if (message == 0x00A3 && w == 2) handled = true; // WM_NCLBUTTONDBLCLK, HTCAPTION
        if (message == 0x0112 && (w & 0xFFF0) is 0xF000 or 0xF030) handled = true; // size or maximize
        if (message == 0x0046 && l != 0 && !dialog && !closing && active?.Session is Docking dock)
        {
            // WM_WINDOWPOSCHANGING: keep the host immediately behind its already
            // foreground launcher during title-bar activation, before either repaints.
            var pos = Marshal.PtrToStructure<WindowPosition>(l);
            nint launcher = dock.Window.Handle;
            if (pos.After == 0 && (pos.Flags & (NoZ | Win32.Hide)) == 0 && dock.Window.Valid &&
                IsWindowVisible(launcher) && Win32.GetWindow(hwnd, 3) == launcher &&
                GetForegroundWindow() == launcher)
            {
                pos.After = launcher;
                Marshal.StructureToPtr(pos, l, false);
            }
        }
        return 0;
    }

    bool checkReachability = true;
    void RestoreLocation()
    {
        if (preferences.X is int x && preferences.Y is int y)
            SetWindowPos(host, 0, x, y, 0, 0, NoSize | NoZ | NoActivate);
        FitWindows();
    }

    void ScheduleFit(bool immediate = false)
    {
        if (closing) return;
        fitPending = true;
        var interval = captionDown || immediate ? dragInterval : TimeSpan.FromMilliseconds(180);
        if (fit.IsEnabled && fit.Interval <= interval) return;
        fit.Stop();
        fit.Interval = interval;
        fit.Start();
    }

    (int Width, int Height) MeasureLaunchers()
    {
        // Windows changes a window's monitor and its DPI at different points.
        // During that overlap the hidden windows can already be scaled for
        // the next screen. Never mix dimensions from two scales in one fit.
        var hostDpi = GetDpiForWindow(host);
        var selected = active?.Session?.Window;
        bool liveSelection = selected is { Valid: true } && !IsIconic(selected.Handle);
        int width = 0, height = 0;
        foreach (var t in tabs)
        {
            if (t.Session?.Window is not { Valid: true } window) continue;
            if (t.Scaling is { IsCompleted: false }) continue;
            if (t.Session is Embedding pending && pending.PendingDpi(hostDpi))
            {
                var reserved = pending.ReservedSize(hostDpi);
                width = Math.Max(width, reserved.Width);
                height = Math.Max(height, reserved.Height);
                continue;
            }
            if (liveSelection && t != active && LayoutDpi(window.Handle, hostDpi) != hostDpi) continue;
            var b = !IsIconic(window.Handle) && GetWindowRect(window.Handle, out var live)
                ? live : window.Bounds;
            if (t == active && t.Session is Embedding native && !IsIconic(window.Handle) &&
                GetDpiForWindow(window.Handle) == hostDpi && b.Width > 0 && b.Height > 0)
                native.RememberSize(b);
            width = Math.Max(width, b.Width);
            height = Math.Max(height, b.Height);
        }
        return (width, height);
    }

    static uint LayoutDpi(nint hwnd, uint hostDpi)
    {
        // Unaware and system-aware windows report a constant DPI even when
        // Windows bitmap-scales them. Their physical bounds are still usable.
        var context = GetWindowDpiAwarenessContext(hwnd);
        return AreDpiAwarenessContextsEqual(context, -3) || AreDpiAwarenessContextsEqual(context, -4)
            ? GetDpiForWindow(hwnd) : hostDpi;
    }

    bool MoveHiddenWindows()
    {
        bool moved = false;
        var work = WorkArea(host);
        // Hidden top-level windows also need to receive the new monitor's DPI.
        foreach (var t in tabs)
        {
            if (t.Life.Waking || t.Session is not Docking dock || !dock.Window.Valid) continue;
            var h = dock.Window.Handle;
            if (!IsWindowVisible(h) && !IsIconic(h) && MonitorFromWindow(h, 2) != lastMonitor && GetWindowRect(h, out var b))
                moved |= SetWindowPos(h, 0, work.Left + (work.Width - b.Width)/2, work.Top + (work.Height - b.Height)/2,
                    0, 0, NoActivate | NoSize | NoZ | Async);
        }
        return moved;
    }

    int pendingMoves;
    async Task Rescale(Tab tab, Embedding embedded, uint dpi, Rect work)
    {
        // Avoid reparenting repeatedly when a drag briefly crosses the seam.
        await Task.Delay(75);
        if (closing || dialog || tab != active || tab.Session != embedded || GetDpiForWindow(host) != dpi ||
            !embedded.NeedsDpiChange(dpi))
        {
            if (!closing && tab != active && tab.Session == embedded && embedded.Window.Valid)
                HideManaged(tab);
            ScheduleFit(true);
            return;
        }
        try
        {
            // Rescale temporarily hides the child. This is not a tray event.
            tab.Life.Presented = false;
            if (tab == active && !dialog) Panel.HoldFrame(embedded.Window.Handle);
            var change = Task.Run(() => embedded.Rescale(dpi, work));
            if (await Task.WhenAny(change, Task.Delay(2000)) != change && tab == active && !closing)
            {
                Panel.ReleaseFrame();
                Describe(tab.Profile.Name, "Waiting for the launcher to finish changing displays. You can switch tabs.", null, "\uE73F");
            }
            await change;
            store.Log(tab.Profile, $"native rescaled {dpi}");
        }
        catch (Exception e)
        {
            store.Log(tab.Profile, $"scale failed {e.HResult}");
            try { await Task.Run(embedded.Detach); }
            catch (Exception restore) { store.Log(tab.Profile, $"restore failed {restore.HResult}"); }
            CrashRecovery.Forget(embedded.Window);
            tab.Session = null;
            tab.Claimed = 0;
            tab.NativeFailed = true;
            tab.Error = "The launcher could not adapt to this display. " + e.Message;
            if (!closing) { RenderTabs(); Refresh(); }
        }
        finally
        {
            if (!closing) _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () => {
                if (closing) return;
                ScheduleFit(true);
                Align();
                if (tab == active) Panel.ReleaseFrameSoon();
            });
        }
    }

    void FitWindows()
    {
        if (closing || WindowState != WindowState.Normal || !GetWindowRect(host, out var r)) return;
        lastMonitor = MonitorFromWindow(host, 2);
        var dpi = GetDpiForWindow(host);
        var work = WorkArea(host);
        if (!dialog && active is { } t && !t.Life.Waking && t.Scaling is not { IsCompleted: false } &&
            t.Session is Embedding embedded && embedded.NeedsDpiChange(dpi))
            t.Scaling = Rescale(t, embedded, dpi, work);
        if (active?.Scaling is { IsCompleted: false }) return;
        // Cross-process moves complete asynchronously. Never grow the host using
        // old-monitor dimensions in the same pass that requests the move.
        if (pendingMoves < 3 && MoveHiddenWindows())
        {
            pendingMoves++;
            ScheduleFit();
            return;
        }
        pendingMoves = 0;
        var scale = VisualTreeHelper.GetDpi(this);
        int width = r.Width, height = r.Height;
        measured = MeasureLaunchers();
        if (measured.Width > 0 && Viewport.ActualWidth > 0 && GetClientRect(host, out var client))
        {
            // ActualWidth can still describe the previous WPF layout during WM_DPICHANGED.
            int rail = (int)Math.Round(Viewport.TranslatePoint(new Point(), this).X * scale.DpiScaleX);
            width = measured.Width + r.Width - client.Width + rail;
            height = measured.Height + r.Height - client.Height;
        }
        width = Math.Min(width, work.Width);
        height = Math.Min(height, work.Height);
        // A window may intentionally straddle monitors. Only recover its position
        // if the saved monitor is gone or the title bar is entirely unreachable.
        var title = r;
        title.Top += (int)Math.Round(8 * scale.DpiScaleY);
        title.Bottom = title.Top + (int)Math.Round(20 * scale.DpiScaleY);
        bool recover = MonitorFromRect(ref title, 0) == 0;
        if (checkReachability && !captionDown)
        {
            // A sliver on a remaining monitor is insufficient to grab the title.
            // Check the usable area only at startup or after a display change.
            checkReachability = false;
            var monitor = MonitorFromRect(ref title, 2);
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (GetMonitorInfo(monitor, ref info))
            {
                var area = info.Work;
                int span = Math.Min(title.Right, area.Right) - Math.Max(title.Left, area.Left);
                recover |= span < 160 * scale.DpiScaleX || title.Top < area.Top || title.Bottom > area.Bottom;
            }
        }
        if (!captionDown && recover)
            SetWindowPos(host, 0, Math.Clamp(r.Left, work.Left, work.Right - width),
                Math.Clamp(r.Top, work.Top, work.Bottom - height), width, height, NoZ | NoActivate);
        else if (width != r.Width || height != r.Height)
        {
            applyingFit = true;
            try
            {
                if (captionDown)
                    SetWindowPos(host, 0, r.Left + (r.Width - width)/2, r.Top, width, height, NoZ | NoActivate);
                else SetWindowPos(host, 0, 0, 0, width, height, NoMove | NoZ | NoActivate);
            }
            finally { applyingFit = false; }
        }
        Align();
    }

    void Persist()
    {
        preferences.Selected = active?.Profile.Id;
        preferences.Launchers = tabs.Select(t => t.Profile).ToList();
        try { store.Save(preferences); }
        catch (Exception e) { MessageBox.Show(this, e.Message, "Could not save your launchers"); }
    }

    void RenderTabs()
    {
        var focusedTab = Tabs.IsKeyboardFocusWithin ? (Keyboard.FocusedElement as Button)?.Tag as Tab : null;
        Tabs.Children.Clear();
        foreach (var t in tabs)
        {
            var icon = t.SidebarIcon;
            var button = new Button { Tag = t, Width = 46, Height = 46, Padding = new Thickness(0),
                ToolTip = t.Profile.Name + (t.Error != null ? " · Needs attention" : t.Busy ? " · Starting" : ""),
                Background = t == active ? new SolidColorBrush(Color.FromRgb(45,63,60)) : Brushes.Transparent,
                Content = icon != null ? LauncherFiles.SidebarImage(icon) : new TextBlock { Text = t.Profile.Name[..1], FontSize = 18 }
            };
            System.Windows.Automation.AutomationProperties.SetName(button, t.Profile.Name);
            System.Windows.Automation.AutomationProperties.SetItemStatus(button,
                t.Error != null ? "Needs attention" : t.Busy ? "Starting" : t == active ? "Selected" : "");
            button.Click += (_, _) => SelectTab(t);
            button.PreviewKeyDown += (_, e) => {
                if (Keyboard.Modifiers != ModifierKeys.Control || e.Key is not (Key.Up or Key.Down)) return;
                e.Handled = true;
                MoveTab(t, tabs.IndexOf(t) + (e.Key == Key.Up ? -1 : 1));
            };
            button.PreviewMouseLeftButtonDown += (_, e) => dragOrigin = e.GetPosition(this);
            button.PreviewMouseMove += (_, e) => {
                if (e.LeftButton == MouseButtonState.Pressed && (e.GetPosition(this) - dragOrigin).Length > 8)
                    DragDrop.DoDragDrop(button, t.Profile.Id.ToString(), DragDropEffects.Move);
            };
            button.AllowDrop = true;
            button.Drop += (_, e) => {
                if (!Guid.TryParse(e.Data.GetData(DataFormats.Text) as string, out var id)) return;
                var source = tabs.Find(item => item.Profile.Id == id);
                if (source == null || source == t) return;
                MoveTab(source, tabs.IndexOf(t));
            };
            var row = new Grid { Height = 56 };
            row.Children.Add(button);
            if (t == active) row.Children.Add(new Border { Background = (Brush)FindResource("Accent"), Width = 3,
                Height = 25, HorizontalAlignment = HorizontalAlignment.Left, CornerRadius = new CornerRadius(2) });
            if (t.Error != null || t.Busy) row.Children.Add(new Border { Background = t.Error != null ? Brushes.Salmon : Brushes.Gold,
                Width = 8, Height = 8, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0,0,10,6), CornerRadius = new CornerRadius(4), IsHitTestVisible = false });
            Tabs.Children.Add(row);
            if (t == focusedTab) button.Focus();
        }
    }

    void MoveTab(Tab source, int index)
    {
        if (index < 0 || index >= tabs.Count || !tabs.Remove(source)) return;
        tabs.Insert(index, source);
        RenderTabs();
        Persist();
    }

    void SelectTab(Tab t)
    {
        if (t != active) Panel.ReleaseFrame();
        if (t != active && active?.Scaling is not { IsCompleted: false } && active?.Session is { } previous &&
            IsWindowEnabled(previous.Window.Handle)) HideManaged(active);
        active = t;
        ScheduleFit(true);
        if (t.Session == null && t.External == null && !t.Busy && t.Error == null) Begin(t);
        if (t.External is { Valid: true } external) ActivateExternal(external);
        if (t.Life.Recovering && t.Profile.Restore == RestorePolicy.OnSelection)
            t.Life.Next = Environment.TickCount64;
        Persist();
        RenderTabs();
        Refresh();
    }

    static void ActivateExternal(Candidate w)
    {
        if (IsIconic(w.Handle) || !IsWindowVisible(w.Handle)) ShowWindowAsync(w.Handle, 9);
        SetForegroundWindow(w.Handle);
    }

    void Begin(Tab t, bool reopen = false, bool recovery = false)
    {
        if (closing || t.Busy || t.Session != null) return;
        if (!recovery && store.ReadOnlyProfiles && (reopen || !t.Profile.AutoStart) && Startup.NeedsAdmin(t.Profile))
        {
            Elevate(t.Profile.Id.ToString());
            return;
        }
        if (!recovery) t.Life.Reset();
        t.Error = null;
        t.NativeFailed = false;
        t.WaitingForExisting = false;
        t.External = null;
        t.Search = new();
        t.Work = Integrate(t, reopen, t.Search.Token, recovery);
        RenderTabs();
    }

    async Task Integrate(Tab t, bool reopen, CancellationToken token, bool recovery, bool waitOnly = false,
        Candidate? returning = null, NativeClip? wakingClip = null)
    {
        var p = t.Profile;
        var panel = Panel.Handle;
        try
        {
            await using var startupClip = wakingClip == null ? NativeClip.Watch(p) : null;
            store.Log(p, "search");
            var trayFallback = recovery && !waitOnly && p.ReopenTray && !t.Life.ShortcutUsed && t.Life.Attempts == 2;
            var selected = active?.Session?.Window.Handle ?? 0;
            var candidate = await Task.Run(() => LauncherProcess.Acquire(p, reopen, token, store.ReadOnlyProfiles,
                recovery, trayFallback, selected, waitOnly, wakingClip ?? startupClip,
                () => Dispatcher.BeginInvoke(() => {
                    if (closing || token.IsCancellationRequested || !t.Busy) return;
                    t.WaitingForExisting = true;
                    if (active == t) Refresh();
                })), token);
            token.ThrowIfCancellationRequested();
            if (candidate == null) throw new TimeoutException("No matching window found. Check the tray or identify the main window in advanced settings.");
            if (returning != null && (candidate.Handle != returning.Handle || candidate.ProcessId != returning.ProcessId))
                throw new InvalidOperationException("The returning launcher window changed. Waiting for it to settle.");
            if (tabs.Any(other => other != t && other.Claimed == candidate.Handle))
                throw new InvalidOperationException("Another tab is already using this window.");
            t.Claimed = candidate.Handle;
            if (p.Mode == Integration.External) t.External = candidate;
            else
            {
                if (IsIconic(candidate.Handle))
                {
                    t.WasMinimized = true;
                    ShowWindowAsync(candidate.Handle, 9);
                    await Task.Delay(350, token);
                    if (IsIconic(candidate.Handle) || !GetWindowRect(candidate.Handle, out var restored)) throw new InvalidOperationException("Restore this launcher from its tray first.");
                    candidate = candidate with { Bounds = restored };
                }
                // Let the independent launcher process its destination DPI
                // before SetParent and before taking the attachment snapshot.
                if (MonitorFromWindow(candidate.Handle, 2) != MonitorFromWindow(host, 2))
                {
                    var work = WorkArea(host);
                    SetWindowPos(candidate.Handle, 0,
                        work.Left + Math.Max(0, (work.Width - candidate.Bounds.Width) / 2),
                        work.Top + Math.Max(0, (work.Height - candidate.Bounds.Height) / 2),
                        0, 0, NoSize | NoZ | NoActivate | NoOwnerZ | Async);
                }
                Rect lastBounds = default;
                uint lastDpi = 0;
                int stable = 0;
                for (int i = 0; i < 12; i++)
                {
                    await Task.Delay(100, token);
                    if (!candidate.Valid || !GetWindowRect(candidate.Handle, out var bounds))
                        throw new InvalidOperationException("Launcher changed before attachment.");
                    uint dpi = GetDpiForWindow(candidate.Handle);
                    stable = bounds.Equals(lastBounds) && dpi == lastDpi ? stable + 1 : 0;
                    lastBounds = bounds;
                    lastDpi = dpi;
                    if (stable >= 3) break;
                }
                candidate = candidate with { Bounds = lastBounds };
                store.Log(p, $"attachment settled {lastBounds.Width}x{lastBounds.Height}, DPI {lastDpi}");
                IntegrationSession item;
                try
                {
                    if (p.Mode == Integration.Embed)
                    {
                        var mode = DpiMode(GetWindowDpiAwarenessContext(candidate.Handle));
                        store.Log(p, $"native DPI {mode}, mixed hosting {MixedDpi(panel)}, clipped before attachment {CrashRecovery.HasClip(candidate)}");
                    }
                    CrashRecovery.Record(candidate);
                    try { item = await Task.Run(() => IntegrationSession.Attach(candidate, p, panel), token); }
                    catch { CrashRecovery.Forget(candidate); throw; }
                }
                catch (Exception e) when (p.Mode == Integration.Embed && e is not OperationCanceledException)
                {
                    t.NativeFailed = true;
                    throw;
                }
                if (token.IsCancellationRequested) { await Task.Run(item.Detach); CrashRecovery.Forget(candidate); return; }
                t.Session = item;
                t.Life.Last = candidate;
                t.Life.Surface.Reset(afterShortcut: item is Embedding && recovery && t.Life.ShortcutUsed);
                t.Life.Recovering = t.Life.Presented = false;
                t.Life.Next = 0;
                Transition(t, LauncherState.Starting);
                ScheduleFit();
            }
            store.Log(p, "ready " + p.Mode);
        }
        catch (OperationCanceledException) { }
        catch (RecoveryDeferred e)
        {
            t.Life.Attempts--;
            t.Life.Next = Environment.TickCount64 + Math.Max(5, p.RetrySeconds) * 1000L;
            t.Error = e.Message;
        }
        catch (Exception e)
        {
            if (recovery) t.Life.Next = Environment.TickCount64 + p.RetrySeconds * 1000L;
            t.Error = e.Message;
            store.Log(p, $"failure {e.GetType().Name} {e.HResult}");
        }
        finally
        {
            if (t.Session == null && t.External == null) t.Claimed = 0;
            t.Search?.Dispose();
            t.Search = null;
            if (!closing) { RenderTabs(); Refresh(); }
        }
    }

    void MonitorTabs()
    {
        if (closing || dialog) return;
        foreach (var t in tabs) Observe(t);
        if (!fit.IsEnabled && WindowState == WindowState.Normal && measured != MeasureLaunchers()) ScheduleFit();
        Align();
    }

    void Align()
    {
        if (!ready || closing || active?.Life.Waking == true || active?.Scaling is { IsCompleted: false } || active?.Session is not { } s || !s.Window.Valid) return;
        try
        {
            if (!CrashRecovery.Owns(s.Window)) return;
            if (WindowState == WindowState.Minimized || dialog) { HideManaged(active); return; }
            if (s is Embedding native && native.NeedsDpiChange(GetDpiForWindow(host)))
            {
                ScheduleFit(true);
                return;
            }
            if (IsIconic(s.Window.Handle) || (active.Life.Presented && (Bits(s.Window.Handle, Win32.Style) & 0x10000000) == 0))
            {
                if (CanRecover(active, true) && active.Life.State != LauncherState.Stopped)
                    Describe(active.Profile.Name, "Restoring the launcher…", null, "\uE73F");
                else Describe(active.Profile.Name, "The launcher is minimized or in the tray.", "Restore", "\uE73F");
                return;
            }
            var origin = Viewport.PointToScreen(new Point());
            var far = Viewport.PointToScreen(new Point(Viewport.ActualWidth, Viewport.ActualHeight));
            Rect area = new() { Left = (int)origin.X, Top = (int)origin.Y, Right = (int)far.X, Bottom = (int)far.Y };
            if (!GetWindowRect(s.Window.Handle, out var current)) return;
            // Keep the horizontal center fixed during a docked size change.
            // Shifting it across a display boundary can reverse the DPI change.
            if (s is Docking && (captionDown || fit.IsEnabled || applyingFit))
                area.Bottom = Math.Max(area.Bottom, area.Top + current.Height);
            if (!captionDown && !fit.IsEnabled && !applyingFit &&
                (current.Width > area.Width + 1 || current.Height > area.Height + 1))
            {
                HideManaged(active);
                Describe("More space needed", "Move to a larger monitor or use external mode to keep the launcher's original size.", "Use external mode", "\uE740");
                return;
            }
            notice = null;
            Message.Visibility = Visibility.Collapsed;
            Panel.Visibility = s is Embedding ? Visibility.Visible : Visibility.Hidden;
            s.Present(host, area);
            active.Life.Presented = (Bits(s.Window.Handle, Win32.Style) & 0x10000000) != 0;
        }
        catch (Exception e) { Describe("Window unavailable", e.Message, "Use external mode", "\uE7BA"); }
    }

    void Describe(string heading, string detail, string? action, string glyph)
    {
        Panel.Visibility = Visibility.Hidden;
        Message.Visibility = Visibility.Visible;
        Glyph.Text = glyph;
        Heading.Text = heading;
        Detail.Text = detail;
        notice = action;
        ActionButton.Content = action;
        ActionButton.Visibility = action == null ? Visibility.Collapsed : Visibility.Visible;
        EditButton.Visibility = active == null ? Visibility.Collapsed : Visibility.Visible;
    }

    void Refresh()
    {
        if (active == null) Describe("Add your first launcher", "Choose an installed launcher or a Windows shortcut.\nYour games and sign-ins stay with the original launcher.", "+   Add launcher", "\uE7FC");
        else if (active.Life.Waking) Describe(active.Profile.Name, "Restoring the launcher…", null, "\uE73F");
        else if (active.Session != null) { Align(); Dispatcher.BeginInvoke(Align); }
        else if (active.Error != null) Describe(active.Profile.Name, active.Error,
            active.NativeFailed ? "Use simulated docking" : "Reconnect", "\uE7BA");
        else if (active.External != null) Describe(active.Profile.Name, "This launcher runs in its own window.", "Show launcher", "\uE8A7");
        else if (active.Busy && active.WaitingForExisting)
            Describe(active.Profile.Name, "The launcher is running without a visible window. Open it from the tray or use Reconnect to run its shortcut once.", "Reconnect", "\uE895");
        else if (active.Busy) Describe(active.Profile.Name, "Waiting for the launcher window…", null, "\uE895");
        else Describe(active.Profile.Name, "Automatic startup is off.", "Start launcher", "\uE768");
    }

    async void Act(object sender, RoutedEventArgs e)
    {
        if (active == null) { Add(sender, e); return; }
        var tab = active;
        if (tab.Busy && tab.WaitingForExisting)
        {
            tab.WaitingForExisting = false;
            tab.Search?.Cancel();
            Refresh();
            if (tab.Work != null) await tab.Work;
            if (!closing && tabs.Contains(tab) && tab.Session == null && tab.External == null)
            {
                Begin(tab, reopen: true);
                Refresh();
            }
        }
        else if (tab.External is { Valid: true } w) ActivateExternal(w);
        else if (tab.NativeFailed) await Update(tab, tab.Profile with { Mode = Integration.Dock });
        else if (tab.Session != null && notice == "Restore") { tab.Life.Reset(); RestoreWindow(tab); }
        else if (tab.Session != null) await Update(tab, tab.Profile with { Mode = Integration.External });
        else { Begin(tab, tab.Error != null); Refresh(); }
    }

    void Elevate(string action)
    {
        Persist();
        if (Startup.RestartElevated(action)) { handoff = true; Close(); }
    }

    internal void ResumeAction(string action)
    {
        _ = Dispatcher.BeginInvoke(() => {
            if (action == "add") Edit(true);
            else if (action == "manage") Edit(active == null);
            else if (Guid.TryParse(action, out var id) && tabs.Find(t => t.Profile.Id == id) is { } tab)
                SelectTab(tab);
        });
    }

    void OpenManual(object sender, RoutedEventArgs e)
    {
        if (dialog || closing) return;
        dialog = true;
        try
        {
            Align();
            new Manual { Owner = this }.ShowDialog();
        }
        finally { dialog = false; Refresh(); }
    }

    void Add(object sender, RoutedEventArgs e) => Edit(true);
    void Manage(object sender, RoutedEventArgs e) => Edit(active == null);

    async void Edit(bool adding)
    {
        if (dialog || closing) return;
        if (store.ReadOnlyProfiles) { Elevate(adding ? "add" : "manage"); return; }
        dialog = true;
        var old = active;
        try
        {
            Align();
            var p = adding ? Editor.Pick(this) : old?.Profile;
            if (p == null) return;
            var editor = new Editor(p, adding) { Owner = this };
            if (editor.ShowDialog() != true) return;
            if (editor.Result is { } value && tabs.Any(t => t.Profile.Id != value.Id &&
                string.Equals(t.Profile.Executable, value.Executable, StringComparison.OrdinalIgnoreCase)))
            {
                MessageBox.Show(this, "That launcher has already been added.", "Duplicate launcher");
                return;
            }
            await Update(adding ? null : old, editor.Result);
        }
        finally { dialog = false; Refresh(); }
    }

    async Task Update(Tab? old, Profile? value)
    {
        if (store.ReadOnlyProfiles) { Elevate("manage"); return; }
        IsEnabled = false;
        try
        {
            bool running = old?.Session != null || old?.External != null || old?.Busy == true || old?.NativeFailed == true;
            int index = old == null ? tabs.Count : tabs.IndexOf(old);
            if (old != null)
            {
                await Release(old);
                tabs.Remove(old);
            }
            if (value != null)
            {
                active = new Tab(value);
                tabs.Insert(index, active);
                if (value.AutoStart || running) Begin(active);
            }
            else active = tabs.ElementAtOrDefault(Math.Max(0, index - 1));
            Persist();
            RenderTabs();
            Refresh();
        }
        finally { IsEnabled = true; }
    }

    async Task Release(Tab t, NativeClip? exitClip = null)
    {
        t.Search?.Cancel();
        if (t.Work != null) await t.Work;
        if (t.Scaling != null) await t.Scaling;
        if (t.Session is not { } session || !CrashRecovery.Owns(session.Window)) return;
        if (closing && IsHungAppWindow(session.Window.Handle)) return;
        t.Session = null;
        try
        {
            await Task.Run(() => {
                exitClip?.CoverBeforeDetach(session.Window);
                session.Detach();
            });
            CrashRecovery.Forget(session.Window);
            if (t.WasMinimized && (!closing || !t.Profile.CloseOnExit || handoff) && session.Window.Valid) ShowWindowAsync(session.Window.Handle, 7);
            store.Log(t.Profile, "detached");
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Could not restore " + t.Profile.Name); }
    }

    async void Shutdown(object? sender, CancelEventArgs e)
    {
        if (closed) return;
        e.Cancel = true;
        if (closing) return;
        closing = true;
        // Detaching native child windows can expose an unpainted host surface.
        // Hide the host while the async launcher shutdown completes.
        Hide();
        watch.Stop();
        fit.Stop();
        if (WindowState == WindowState.Normal && GetWindowRect(host, out var r))
        { preferences.X = r.Left; preferences.Y = r.Top; }
        Persist();
        IsEnabled = false;
        var results = await Task.WhenAll(tabs.Select(async t => {
            var w = t.Session?.Window;
            bool request = !handoff && t.Profile.CloseOnExit && w != null && CrashRecovery.Owns(w)
                && IsWindowEnabled(w.Handle) && !IsHungAppWindow(w.Handle);
            await using var exitClip = request ? NativeClip.ForExit(t.Profile) : null;
            await Release(t, exitClip);
            if (handoff || !t.Profile.CloseOnExit || t.Profile.Mode == Integration.External) return null;
            var target = w ?? t.Life.Last;
            if (target == null || ImagePath(target.ProcessId) != target.File) return null;
            var reason = w == null ? "no main window, check the tray" :
                request && !CrashRecovery.Owns(w) ? await RequestExit(w) : "busy or dialog open";
            store.Log(t.Profile, "ordinary close result: " + (reason ?? "exited"));
            return reason == null ? null : $"{t.Profile.Name} ({reason})";
        }));
        if (results.Any(r => r != null))
            MessageBox.Show("These launchers may still be running. Use their own menus or tray controls to exit.\n\n" +
                string.Join("\n", results.Where(r => r != null)), "Gacha Launcher · Exit");
        closed = true;
        _ = Dispatcher.BeginInvoke(Close);
    }
}
