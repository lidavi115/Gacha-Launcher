namespace GachaLauncher;

// Only sample unobstructed points inside the native client. Never store
// pixel data or read the desktop DC.
sealed class SurfaceMonitor
{
    [DllImport("user32")] static extern nint GetDC(nint hwnd);
    [DllImport("user32")] static extern int ReleaseDC(nint hwnd, nint dc);
    [DllImport("gdi32")] static extern uint GetPixel(nint dc, int x, int y);
    [DllImport("user32")] static extern nint WindowFromPhysicalPoint(System.Drawing.Point point);
    [DllImport("user32")] static extern bool IsChild(nint parent, nint child);
    long due, cooldown;
    int blank;
    bool armed;
    internal bool HasRendered { get; private set; }

    internal void Reset(bool afterShortcut = false)
    {
        // A reattached renderer can be black from its very first frame.
        // Allow one refresh after a grace period without relaunching it again.
        due = afterShortcut ? Environment.TickCount64 + 1500 : 0;
        cooldown = blank = 0;
        armed = afterShortcut;
        HasRendered = false;
    }

    internal bool NeedsRefresh(Candidate w, bool allowRefresh)
    {
        long now = Environment.TickCount64;
        if (now < due || now < cooldown) return false;
        due = now + 1500;
        bool? black = IsBlack(w.Handle);
        if (black == false) HasRendered = armed = true;
        if (black != true || !armed || !allowRefresh) { blank = 0; return false; }
        if (++blank < 2) return false;
        armed = false;
        blank = 0;
        cooldown = now + 30000;
        return true;
    }

    internal static bool? IsBlack(nint hwnd)
    {
        if (!IsWindowVisible(hwnd) || IsIconic(hwnd) || !GetWindowRect(hwnd, out var r)) return null;
        var dc = GetDC(hwnd);
        if (dc == 0) return null;
        try
        {
            for (int row = 1; row <= 3; row++)
            for (int col = 1; col <= 5; col++)
            {
                int x = col * r.Width / 6, y = row * r.Height / 4;
                var at = WindowFromPhysicalPoint(new(r.Left + x, r.Top + y));
                if (at != hwnd && !IsChild(hwnd, at)) return null;
                var pixel = GetPixel(dc, x, y);
                if (pixel == uint.MaxValue) return null;
                if (pixel != 0) return false;
            }
            return true;
        }
        finally { ReleaseDC(hwnd, dc); }
    }
}
