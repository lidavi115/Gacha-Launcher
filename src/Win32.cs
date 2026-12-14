using System.Text;

namespace GachaLauncher;

internal static class Win32
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct Rect
    {
        public int Left, Top, Right, Bottom;
        public readonly int Width => Right - Left;
        public readonly int Height => Bottom - Top;
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct MonitorInfo
    {
        public int Size;
        public Rect Monitor, Work;
        public int Flags;
    }
    internal const int Style = -16, Extended = -20;
    internal const uint Child = 0x40000000, Popup = 0x80000000, Caption = 0x00C00000,
        Frame = 0x40000, Tool = 0x80, AppWindow = 0x40000, Topmost = 8, NoActivateStyle = 0x08000000;
    internal const uint NoSize = 1, NoMove = 2, NoZ = 4, NoActivate = 16, FrameChanged = 32,
        Show = 64, Hide = 128, NoOwnerZ = 512, Async = 0x4000;
    internal delegate bool EnumCallback(nint hwnd, nint state);
    [DllImport("user32")] internal static extern bool EnumWindows(EnumCallback callback, nint state);
    [DllImport("user32")] internal static extern bool IsWindow(nint hwnd);
    [DllImport("user32")] internal static extern bool GetClientRect(nint hwnd, out Rect bounds);
    [DllImport("user32")] internal static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32")] internal static extern bool IsWindowEnabled(nint hwnd);
    [DllImport("user32")] internal static extern bool IsIconic(nint hwnd);
    [DllImport("user32")] internal static extern bool IsZoomed(nint hwnd);
    [DllImport("user32")] internal static extern bool IsHungAppWindow(nint hwnd);
    [DllImport("user32")] internal static extern nint GetForegroundWindow();
    [DllImport("user32")] internal static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32")] internal static extern nint GetWindow(nint hwnd, uint cmd);
    [DllImport("user32")] internal static extern nint GetParent(nint hwnd);
    [DllImport("user32", SetLastError=true)] internal static extern nint SetParent(nint hwnd, nint parent);
    [DllImport("user32")] internal static extern bool GetWindowRect(nint hwnd, out Rect rect);
    [DllImport("user32")] internal static extern bool ShowWindowAsync(nint hwnd, int cmd);
    [DllImport("user32", SetLastError=true)] internal static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32", EntryPoint="GetWindowLongW", SetLastError=true)]
    internal static extern uint Bits(nint hwnd, int index);
    [DllImport("user32", EntryPoint="SetWindowLongW", SetLastError=true)]
    static extern uint SetBits(nint hwnd, int index, uint value);
    [DllImport("user32")] internal static extern uint GetWindowThreadProcessId(nint hwnd, out int pid);
    [DllImport("user32", CharSet=CharSet.Unicode)] static extern int GetClassName(nint hwnd, StringBuilder name, int size);
    [DllImport("user32")] internal static extern nint GetWindowDpiAwarenessContext(nint hwnd);
    [DllImport("user32")] internal static extern int SetThreadDpiHostingBehavior(int behavior);
    [DllImport("user32")] internal static extern int GetWindowDpiHostingBehavior(nint hwnd);
    internal static bool MixedDpi(nint hwnd) =>
        OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17134) && GetWindowDpiHostingBehavior(hwnd) == 1;
    internal static string DpiMode(nint context)
    {
        string[] names = ["unaware", "system", "per-monitor", "per-monitor-v2", "unaware-gdi-scaled"];
        for (int i = 0; i < names.Length; i++)
            if (AreDpiAwarenessContextsEqual(context, -1 - i)) return names[i];
        return "unknown";
    }
    [DllImport("user32")] internal static extern bool AreDpiAwarenessContextsEqual(nint a, nint b);
    [DllImport("user32")] internal static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("user32")] internal static extern nint MonitorFromWindow(nint hwnd, int flags);
    [DllImport("user32")] internal static extern nint MonitorFromRect(ref Rect rect, int flags);
    [DllImport("user32", CharSet=CharSet.Unicode)] internal static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
    [DllImport("user32", CharSet=CharSet.Unicode)] internal static extern nint CreateWindowEx(int ex, string cls, string name, uint style, int x, int y, int w, int h, nint parent, nint menu, nint instance, nint param);
    [DllImport("user32")] internal static extern bool DestroyWindow(nint hwnd);
    [DllImport("user32")] internal static extern bool PostMessage(nint hwnd, int message, nint w, nint l);
    [DllImport("dwmapi")] internal static extern int DwmSetWindowAttribute(nint hwnd, int attr, ref int value, int size);
    [DllImport("dwmapi")] internal static extern int DwmGetWindowAttribute(nint hwnd, int attr, out int value, int size);
    [DllImport("kernel32")] internal static extern nint OpenProcess(uint rights, bool inherit, int pid);
    [DllImport("kernel32", CharSet=CharSet.Unicode)] static extern bool QueryFullProcessImageName(nint process, uint flags, StringBuilder file, ref int length);
    [DllImport("kernel32")] internal static extern bool CloseHandle(nint handle);

    internal static int Pid(nint hwnd) { GetWindowThreadProcessId(hwnd, out int pid); return pid; }
    internal static string Class(nint hwnd)
    {
        var s = new StringBuilder(256);
        GetClassName(hwnd, s, s.Capacity);
        return s.ToString();
    }
    internal static string? ImagePath(int pid)
    {
        var handle = OpenProcess(0x1000, false, pid); // PROCESS_QUERY_LIMITED_INFORMATION
        if (handle == 0) return null;
        try
        {
            int length = 32768;
            var buffer = new StringBuilder(length);
            return QueryFullProcessImageName(handle, 0, buffer, ref length) ? buffer.ToString() : null;
        }
        finally { CloseHandle(handle); }
    }

    internal static void ChangeBits(nint hwnd, int index, uint mask, uint desired)
    {
        var before = Bits(hwnd, index);
        var value = (before & ~mask) | (desired & mask);
        if (value != before && SetBits(hwnd, index, value) == 0 && Marshal.GetLastPInvokeError() != 0)
            throw new Win32Exception(Marshal.GetLastPInvokeError());
    }
    internal static Rect WorkArea(nint hwnd)
    {
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(MonitorFromWindow(hwnd, 2), ref info)) throw new Win32Exception();
        return info.Work;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct ThemeOptions { public uint Flags, Mask; }
    [DllImport("uxtheme.dll")]
    static extern int SetWindowThemeAttribute(nint hwnd, int attribute, ref ThemeOptions options, int size);
    [DllImport("user32.dll")] static extern nint SendMessage(nint hwnd, uint message, nint wparam, nint lparam);
    [DllImport("user32.dll")] static extern int GetSystemMetricsForDpi(int index, uint dpi);
    static readonly Dictionary<int, nint> CaptionIcons = new();

    internal static void WhiteCaptionIcon(nint hwnd)
    {
        int size = GetSystemMetricsForDpi(49, GetDpiForWindow(hwnd));
        if (size <= 0) size = 16;
        if (!CaptionIcons.TryGetValue(size, out var icon))
        {
            using var stream = Application.GetResourceStream(new Uri("pack://application:,,,/Icons/rocket-white.ico")).Stream;
            using var source = new System.Drawing.Icon(stream, size, size);
            using var bitmap = new System.Drawing.Bitmap(size, size);
            using var graphics = System.Drawing.Graphics.FromImage(bitmap);
            graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            graphics.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
            int inset = Math.Max(1, (int)Math.Round(size * 0.06));
            using var image = source.ToBitmap();
            graphics.DrawImage(image, inset, inset, size - inset * 2, size - inset * 2);
            icon = bitmap.GetHicon();
            CaptionIcons.Add(size, icon); // Shared caption handles live for the process lifetime.
        }
        SendMessage(hwnd, 0x0080, 0, icon); // WM_SETICON, ICON_SMALL.
    }

    internal static void Dark(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        int value = 1;
        DwmSetWindowAttribute(hwnd, 20, ref value, sizeof(int));
        var options = new ThemeOptions { Flags = 0, Mask = 2 };
        SetWindowThemeAttribute(hwnd, 1, ref options, Marshal.SizeOf<ThemeOptions>());
        WhiteCaptionIcon(hwnd);
        if (window.Owner is { } owner)
        {
            var parent = new WindowInteropHelper(owner).Handle;
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            double scale = GetDpiForWindow(parent) / 96.0;
            if (scale > 0 && GetMonitorInfo(MonitorFromWindow(parent, 2), ref info))
            {
                window.MaxHeight = Math.Min(window.MaxHeight, info.Work.Height / scale - 16);
                window.Width = Math.Min(window.Width, info.Work.Width / scale - 16);
            }
        }
    }
}

sealed class NativePanel : HwndHost
{
    [DllImport("user32")] static extern nint GetFocus();
    [DllImport("user32")] static extern nint SetFocus(nint hwnd);
    [DllImport("user32")] static extern bool IsChild(nint parent, nint child);
    [DllImport("user32")] static extern nint WindowFromPhysicalPoint(System.Drawing.Point point);
    [DllImport("user32")] static extern bool GetCursorPos(out System.Drawing.Point point);

    void FocusClickedWindow()
    {
        if (!GetCursorPos(out var point)) return;
        var target = WindowFromPhysicalPoint(point);
        if (!IsChild(Handle, target)) return;
        // Let the client focus its own edit control first. Only repair focus
        // left behind on the host after an actual click in an embedded child.
        Dispatcher.BeginInvoke(() => {
            var panel = Handle;
            if (panel == 0 || !IsChild(panel, target) || !IsWindowVisible(target) ||
                !IsWindowEnabled(target) || IsHungAppWindow(target)) return;
            var owner = GetParent(panel);
            var focus = GetFocus();
            if (GetForegroundWindow() == owner && (focus == owner || focus == panel || focus == 0))
                SetFocus(target);
        });
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Paint
    {
        public nint Dc;
        public int Erase;
        public Rect Bounds;
        public int Restore, IncUpdate;
        public long Reserved1, Reserved2, Reserved3, Reserved4;
    }
    [DllImport("user32")] static extern nint BeginPaint(nint hwnd, out Paint paint);
    [DllImport("user32")] static extern bool EndPaint(nint hwnd, ref Paint paint);
    [DllImport("user32")] static extern int FillRect(nint dc, ref Rect rect, nint brush);
    [DllImport("gdi32")] static extern nint GetStockObject(int index);
    [DllImport("user32")] static extern nint GetDC(nint hwnd);
    [DllImport("user32")] static extern int ReleaseDC(nint hwnd, nint dc);
    [DllImport("user32")] static extern bool InvalidateRect(nint hwnd, nint rect, bool erase);
    [DllImport("gdi32")] static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32")] static extern nint CreateCompatibleBitmap(nint dc, int width, int height);
    [DllImport("gdi32")] static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32")] static extern bool DeleteObject(nint obj);
    [DllImport("gdi32")] static extern bool DeleteDC(nint dc);
    [DllImport("gdi32")] static extern bool BitBlt(nint dest, int x, int y, int width, int height,
        nint source, int sx, int sy, uint operation);

    nint frameDC, bitmap, original;
    int frameWidth, frameHeight;
    int generation;

    // Keep only the visible launcher's client pixels in memory during the
    // brief v1 reparent. Never capture the desktop or write a frame to disk.
    internal void HoldFrame(nint child)
    {
        if (GetParent(child) != Handle || !IsWindowVisible(child) ||
            !GetClientRect(child, out var size) || size.Width <= 0 || size.Height <= 0) return;
        ReleaseFrame();
        var source = GetDC(child);
        if (source == 0) return;
        try
        {
            frameWidth = size.Width;
            frameHeight = size.Height;
            frameDC = CreateCompatibleDC(source);
            bitmap = CreateCompatibleBitmap(source, frameWidth, frameHeight);
            if (frameDC == 0 || bitmap == 0 || (original = SelectObject(frameDC, bitmap)) == 0 ||
                !BitBlt(frameDC, 0, 0, frameWidth, frameHeight, source, 0, 0, 0x00CC0020))
                ReleaseFrame();
        }
        finally { ReleaseDC(child, source); }
    }

    internal async void ReleaseFrameSoon()
    {
        if (frameDC == 0) return;
        int token = generation;
        await Task.Delay(80);
        if (token == generation) ReleaseFrame();
    }

    internal void ReleaseFrame()
    {
        generation++;
        if (original != 0) SelectObject(frameDC, original);
        if (bitmap != 0) DeleteObject(bitmap);
        if (frameDC != 0)
        {
            DeleteDC(frameDC);
            if (Handle != 0) InvalidateRect(Handle, 0, false);
        }
        original = bitmap = frameDC = 0;
    }

    protected override nint WndProc(nint hwnd, int msg, nint w, nint l, ref bool handled)
    {
        if (msg == 0x0210 && (w & 0xffff) == 0x0201) FocusClickedWindow(); // WM_PARENTNOTIFY
        if (msg == 0x0014) { handled = true; return 1; } // erase in WM_PAINT only
        if (msg != 0x000F) return base.WndProc(hwnd, msg, w, l, ref handled);
        handled = true;
        var dc = BeginPaint(hwnd, out var paint);
        try
        {
            FillRect(dc, ref paint.Bounds, GetStockObject(4)); // BLACK_BRUSH
            if (frameDC != 0 && GetClientRect(hwnd, out var area))
                BitBlt(dc, (area.Width - frameWidth)/2, (area.Height - frameHeight)/2,
                    frameWidth, frameHeight, frameDC, 0, 0, 0x00CC0020);
        }
        finally { EndPaint(hwnd, ref paint); }
        return 0;
    }

    protected override HandleRef BuildWindowCore(HandleRef owner)
    {
        // SS_BLACKRECT uses a theme color. Paint pure black, excluding child windows.
        // DPI_HOSTING_BEHAVIOR_MIXED belongs only on this native container.
        // Restore the UI thread's default before creating any more WPF handles.
        int previous = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17134) ? SetThreadDpiHostingBehavior(1) : -1;
        try
        {
            var handle = CreateWindowEx(0, "STATIC", "", Child | 0x16000000, 0, 0, 1, 1, owner.Handle, 0, 0, 0);
            if (handle == 0) throw new Win32Exception();
            return new HandleRef(this, handle);
        }
        finally { if (previous >= 0) SetThreadDpiHostingBehavior(previous); }
    }
    protected override void DestroyWindowCore(HandleRef handle)
    {
        ReleaseFrame();
        DestroyWindow(handle.Handle);
    }
}
