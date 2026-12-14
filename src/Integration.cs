namespace GachaLauncher;

abstract class IntegrationSession(Candidate window)
{
    internal Candidate Window { get; } = window;
    protected nint H => Window.Handle;
    protected const uint Quiet = NoActivate | NoOwnerZ;
    const uint TaskbarMask = Tool | AppWindow;
    protected readonly uint initialStyle = Bits(window.Handle, Win32.Style);
    readonly uint initialExtended = Bits(window.Handle, Extended);
    readonly bool maximized = IsZoomed(window.Handle);
    bool changedTaskbar, changedPosition;
    protected virtual uint StyleMask => 0;

    public static IntegrationSession Attach(Candidate window, Profile profile, nint panel)
    {
        if (!window.Valid || GetWindow(window.Handle, 4) != 0 || IsHungAppWindow(window.Handle))
            throw new InvalidOperationException("The selected window is unavailable or busy.");
        IntegrationSession session = profile.Mode switch
        {
            Integration.Embed => new Embedding(window, panel),
            Integration.Dock => new Docking(window),
            _ => throw new ArgumentException("External windows stay independent.")
        };
        try
        {
            session.Prepare(profile.HideTaskbar);
            return session;
        }
        catch { session.Detach(); throw; }
    }

    private void Prepare(bool suppress)
    {
        CheckCompatibility();
        if (maximized) ShowWindowAsync(H, 9);
        Position(0, 0, 0, 0, 0, Quiet | NoMove | NoZ | NoSize | Hide);
        changedPosition = true;
        if (suppress)
        {
            changedTaskbar = true;
            ChangeBits(H, Extended, TaskbarMask, Tool);
        }
        Connect();
        // Parenting can change DPI. Preserve Windows' resulting size instead
        // of forcing dimensions captured in the previous DPI context.
        Position(0, 0, 0, 0, 0, Quiet | NoSize | NoZ | NoMove | FrameChanged);
    }
    protected virtual void CheckCompatibility() { }
    protected virtual void Connect() { }
    protected virtual void Disconnect() { }
    protected void Position(nint after, int x, int y, int width, int height, uint flags)
    {
        if (!SetWindowPos(H, after, x, y, width, height, flags))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
    }
    public void Detach() => DetachCore(true);
    public void DetachHidden() => DetachCore(false);
    void DetachCore(bool show)
    {
        if (!Window.Valid || !changedPosition) return;
        try
        {
            SetWindowPos(H, 0, 0, 0, 0, 0, Quiet | NoMove | NoZ | NoSize | Hide);
            Disconnect();
            if (StyleMask != 0) ChangeBits(H, Win32.Style, StyleMask, initialStyle);
            if (changedTaskbar) ChangeBits(H, Extended, TaskbarMask, initialExtended);
        }
        finally
        {
            var b = Window.Bounds;
            Position(0, b.Left, b.Top, b.Width, b.Height, Quiet | FrameChanged | NoZ | (show ? Show : Hide));
            // A cross-monitor move can synchronously trigger WM_DPICHANGED. Restore
            // the physical rectangle a second time once the destination DPI is active.
            if (Window.Valid && GetWindowRect(H, out var actual) && !actual.Equals(b))
                Position(0, b.Left, b.Top, b.Width, b.Height, Quiet | NoZ);
            if (show && maximized) ShowWindowAsync(H, 3);
            changedPosition = false;
        }
    }

    public void Conceal()
    {
        // IsWindowVisible also considers the parent. Clear the child's own
        // visibility even when the shared panel is hidden between tab switches.
        if (Window.Valid && (Bits(H, Win32.Style) & 0x10000000) != 0)
            Position(0, 0, 0, 0, 0, Quiet | Async | NoSize | NoMove | NoZ | Hide);
    }

    public abstract void Present(nint host, Rect viewport);
}

sealed class Docking(Candidate window) : IntegrationSession(window)
{
    public override void Present(nint host, Rect viewport)
    {
        if (!Window.Valid || !GetWindowRect(H, out var current)) return;
        int x = viewport.Left + (viewport.Width - current.Width) / 2;
        int y = viewport.Top + (viewport.Height - current.Height) / 2;
        var previous = GetWindow(host, 3); // GW_HWNDPREV
        var foreground = GetForegroundWindow();
        if (foreground == H && GetWindow(H, 2) != host && IsWindowVisible(host))
        {
            // Bring the host up to its selected foreground launcher. Do not
            // lower that launcher to wherever the host was previously stacked.
            SetWindowPos(host, H, 0, 0, 0, 0, Quiet | Async | NoSize | NoMove);
            previous = H;
        }
        bool raise = previous != H && foreground == host && IsWindowEnabled(H);
        bool show = !IsWindowVisible(H);
        if (!raise && !show && x == current.Left && y == current.Top) return;
        // Host activation raises the selected launcher into the same group.
        // Background presentation retains the host's place among other apps.
        uint flags = Quiet | Async | NoSize;
        if (!raise && !show) flags |= NoZ;
        if (show) flags |= Show;
        if (previous == H) flags |= NoZ;
        nint after = raise ? 0 : previous;
        if (!raise && previous != H && previous != 0 && (Bits(previous, Extended) & Topmost) != 0)
        {
            // Inserting after a topmost window can confer topmost status.
            // Leave stacking alone until foreground activation can place it.
            flags |= NoZ;
        }
        Position(previous == H ? 0 : after, x, y, 0, 0, flags);
    }
}

sealed class Embedding(Candidate window, nint panel) : IntegrationSession(window)
{
    readonly nint originalContext = GetWindowDpiAwarenessContext(window.Handle);
    uint surfaceDpi = GetDpiForWindow(window.Handle);
    Rect surfaceBounds = window.Bounds;
    internal bool PendingDpi(uint dpi) => dpi != 0 && dpi != surfaceDpi &&
        AreDpiAwarenessContextsEqual(originalContext, -3);

    // A hidden v1 child inherits the host DPI before its renderer changes scale.
    // Reserve its last known size at the new scale without detaching it.
    internal (int Width, int Height) ReservedSize(uint dpi)
    {
        double ratio = surfaceDpi == 0 ? 1 : (double)dpi / surfaceDpi;
        return ((int)Math.Round(surfaceBounds.Width * ratio), (int)Math.Round(surfaceBounds.Height * ratio));
    }

    internal void RememberSize(Rect bounds) => surfaceBounds = bounds;
    Rect surfaceWork = WorkArea(window.Handle);
    public bool NeedsDpiChange(uint dpi) => PendingDpi(dpi) && Window.Valid &&
        !IsIconic(H) && IsWindowEnabled(H) && !IsHungAppWindow(H);

    // Per-monitor v1 launchers get WM_DPICHANGED only as top-level windows.
    // Let Windows deliver it normally while the launcher is hidden. Keep the
    // original attachment snapshot for final detachment.
    public async Task Rescale(uint dpi, Rect destination)
    {
        var before = surfaceBounds;
        if (!Window.Valid || GetParent(H) != panel || IsHungAppWindow(H))
            throw new InvalidOperationException("Launcher window changed.");
        Position(0, 0, 0, 0, 0, Quiet | NoMove | NoZ | NoSize | Hide);
        Disconnect();
        ChangeBits(H, Win32.Style, StyleMask, initialStyle);
        MoveTo(surfaceWork);
        // The child's reported DPI already changed even though v1 never
        // received a size notification. Re-establish its measured size on the
        // source display before asking Windows for the destination transition.
        if (!Window.Valid) throw new InvalidOperationException("Launcher closed while scaling.");
        Position(0, 0, 0, before.Width, before.Height, Quiet | NoMove | NoZ | Hide);
        MoveTo(destination);
        // Let asynchronous renderers finish their size transition before reparenting.
        var wait = Stopwatch.StartNew();
        Rect previous = default;
        int stable = 0;
        while (wait.ElapsedMilliseconds < 250 && Window.Valid && GetWindowRect(H, out var live))
        {
            stable = live.Equals(previous) ? stable + 1 : 0;
            if (stable >= 2 && GetDpiForWindow(H) == dpi &&
                (live.Width != before.Width || live.Height != before.Height)) break;
            previous = live;
            await Task.Delay(16).ConfigureAwait(false);
        }
        if (!Window.Valid || !GetWindowRect(H, out var updated))
            throw new InvalidOperationException("Launcher closed while scaling.");
        Connect();
        Position(0, 0, 0, 0, 0, Quiet | NoZ | NoMove | NoSize | FrameChanged | Hide);
        surfaceBounds = updated;
        repaint = true;
        primed = false;
        surfaceDpi = dpi;
        surfaceWork = destination;
    }

    void MoveTo(Rect work)
    {
        if (!Window.Valid || !GetWindowRect(H, out var b))
            throw new InvalidOperationException("Launcher window changed.");
        Position(0, work.Left + (work.Width - b.Width) / 2, work.Top + (work.Height - b.Height) / 2,
            0, 0, Quiet | NoSize | NoZ | FrameChanged | Hide);
    }
    internal static bool CanHost(nint panel, nint hwnd)
    {
        var context = GetWindowDpiAwarenessContext(hwnd);
        return IsWindow(panel) && context != 0 &&
            (AreDpiAwarenessContextsEqual(GetWindowDpiAwarenessContext(panel), context) || MixedDpi(panel));
    }
    bool primed;
    bool repaint;
    [DllImport("user32")] static extern bool RedrawWindow(nint hwnd, nint bounds, nint region, uint flags);
    internal void ResetSurface() => primed = false;
    protected override uint StyleMask => Child | Popup | Caption | Win32.Frame;
    protected override void CheckCompatibility()
    {
        if (!CanHost(panel, H))
            throw new InvalidOperationException("Windows cannot host this DPI mode. Select simulated docking in Settings.");
    }
    protected override void Connect()
    {
        ChangeBits(H, Win32.Style, StyleMask, Child);
        Reparent(panel);
        if (!AreDpiAwarenessContextsEqual(originalContext, GetWindowDpiAwarenessContext(H)))
            throw new InvalidOperationException("The launcher changed DPI mode during embedding. Select simulated docking in Settings.");
    }
    protected override void Disconnect()
    {
        if (GetParent(H) == panel) Reparent(0);
    }
    void Reparent(nint to)
    {
        if (SetParent(H, to) == 0 && Marshal.GetLastPInvokeError() != 0)
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        // Until WS_CHILD is cleared, SetParent(NULL) may report the desktop as parent.
        if (to != 0 && GetParent(H) != to) throw new InvalidOperationException("Windows declined the change of parent.");
    }

    public override void Present(nint host, Rect viewport)
    {
        if (!Window.Valid || !GetWindowRect(H, out var current) || !GetWindowRect(panel, out var area)) return;
        int x = (area.Width - current.Width) / 2;
        int y = (area.Height - current.Height) / 2;
        // Some layered launchers retain an empty surface across SetParent.
        // Give the new child a real size transition on first display only.
        if (!primed && (Bits(H, Extended) & 0x80000) != 0)
        {
            if (!IsWindowVisible(panel)) return;
            primed = true;
            Position(0, x, y, current.Width - 2, current.Height - 2, Quiet | Async | NoZ | FrameChanged | Show);
            Position(0, x, y, current.Width, current.Height, Quiet | Async | NoZ | Show);
            return;
        }
        if (IsWindowVisible(H) && current.Left == area.Left + x && current.Top == area.Top + y)
        {
            if (repaint)
            {
                repaint = false;
                RedrawWindow(H, 0, 0, 0x0081); // Invalidate client and children without forcing synchronous paint.
            }
            return;
        }
        Position(0, x, y, 0, 0, Quiet | Async | NoSize | NoZ | Show);
    }
}
