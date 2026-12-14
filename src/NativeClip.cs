namespace GachaLauncher;

// Keep WS_VISIBLE, the launcher's ShowWindow sequence and its top-level DPI
// intact while it initializes. Only drawing outside the native panel is clipped.
sealed class NativeClip : IAsyncDisposable
{
    const uint Create = 0x8000, ShowEvent = 0x8002;
    const int EmptyRegion = 1;
    delegate void WinEvent(nint hook, uint kind, nint hwnd, int obj, int child, uint thread, uint time);
    [DllImport("user32")] static extern nint SetWinEventHook(uint first, uint last, nint module,
        WinEvent callback, uint process, uint thread, uint flags);
    [DllImport("user32")] static extern bool UnhookWinEvent(nint hook);
    [DllImport("user32")] static extern int GetWindowRgn(nint hwnd, nint region);
    [DllImport("user32")] static extern int GetWindowRgnBox(nint hwnd, out Rect bounds);
    [DllImport("user32")] static extern int SetWindowRgn(nint hwnd, nint region, bool redraw);
    [DllImport("gdi32")] static extern nint CreateRectRgn(int left, int top, int right, int bottom);
    [DllImport("gdi32")] static extern bool DeleteObject(nint handle);

    readonly object gate = new();
    readonly WindowFinder finder;
    readonly Dictionary<nint, (Candidate Window, nint Shape)> saved = new();
    readonly WinEvent callback;
    readonly nint hook;
    volatile bool finished;

    internal static NativeClip? Watch(Profile p) => p.Mode == Integration.Embed ? new(p, true) : null;
    internal static NativeClip? ForExit(Profile p) => p.Mode == Integration.Embed ? new(p, false) : null;

    NativeClip(Profile p, bool watch)
    {
        finder = new(p);
        callback = OnEvent;
        if (!watch) return; // Closing only covers the already registered main window.
        CrashRecovery.EnsureObserver();
        // Out of process, skip our own windows. Register and remove on the WPF thread.
        hook = SetWinEventHook(Create, ShowEvent, 0, callback, 0, 0, 2);
    }

    void OnEvent(nint source, uint kind, nint h, int obj, int child, uint thread, uint time)
    {
        if (finished || h == 0 || obj != 0 || child != 0 || kind is not (Create or ShowEvent) ||
            (Bits(h, Win32.Style) & Child) != 0) return;
        // SetWindowRgn can synchronously message the launcher. Keep the UI free.
        _ = Task.Run(() => {
            lock (gate)
            {
                if (!finished && finder.Opening(h, kind == Create) is { } w) Clip(w);
            }
        });
    }

    // Also cover a known hidden window before invoking its tray icon/shortcut,
    // and a main window discovered by enumeration if no event was delivered.
    internal void Cover(Candidate w)
    {
        lock (gate)
            if (!finished && w.Valid && GetParent(w.Handle) == 0 && Class(w.Handle) == w.ClassName)
                Clip(w);
    }

    internal void CoverBeforeDetach(Candidate w)
    {
        lock (gate)
            if (!finished && CrashRecovery.Owns(w)) Clip(w, managed: true);
    }

    void Clip(Candidate w, bool managed = false)
    {
        var h = w.Handle;
        if (!w.Valid || !IsWindowEnabled(h) || IsHungAppWindow(h) || GetWindow(h, 4) != 0 ||
            (!managed && (Bits(h, Win32.Style) & Child) != 0)) return;
        if (saved.TryGetValue(h, out var old))
        {
            if (CrashRecovery.HasClip(old.Window) && GetWindowRgnBox(h, out _) == EmptyRegion) return;
            // A launcher may replace its own shape during initialization.
            if (old.Shape != 0) DeleteObject(old.Shape);
            CrashRecovery.ClearClip(old.Window);
            saved.Remove(h);
        }
        nint shape = CreateRectRgn(0, 0, 0, 0);
        if (shape == 0) return;
        int type = GetWindowRgn(h, shape);
        if (type == 0) { DeleteObject(shape); shape = 0; } // Ordinary rectangular window
        if (type == EmptyRegion || !CrashRecovery.MarkClip(w))
        {
            if (shape != 0) DeleteObject(shape);
            return;
        }
        nint empty = CreateRectRgn(0, 0, 0, 0);
        if (empty != 0 && SetWindowRgn(h, empty, true) != 0)
        {
            saved[h] = (w, shape);
            return;
        }
        CrashRecovery.ClearClip(w);
        if (empty != 0) DeleteObject(empty);
        if (shape != 0) DeleteObject(shape);
    }

    internal static bool Unclip(nint h, nint shape)
    {
        // Windows takes ownership of a region only on successful SetWindowRgn.
        if (GetWindowRgnBox(h, out _) == EmptyRegion)
        {
            if (SetWindowRgn(h, shape, true) != 0) return true;
            if (shape != 0) DeleteObject(shape);
            return SetWindowRgn(h, 0, true) != 0;
        }
        if (shape != 0) DeleteObject(shape);
        return true;
    }

    public async ValueTask DisposeAsync()
    {
        finished = true;
        if (hook != 0) UnhookWinEvent(hook);
        GC.KeepAlive(callback);
        await Task.Run(() => {
            lock (gate)
            {
                foreach (var (w, shape) in saved.Values)
                {
                    if (CrashRecovery.HasClip(w))
                    {
                        if (Unclip(w.Handle, shape)) CrashRecovery.ClearClip(w);
                    }
                    else if (shape != 0) DeleteObject(shape);
                }
                saved.Clear();
            }
        });
    }
}
