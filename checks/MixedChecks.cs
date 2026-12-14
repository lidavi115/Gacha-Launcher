using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using GachaLauncher;
using static GachaLauncher.Win32;

static partial class Program
{
    [DllImport("user32")] static extern nint SetThreadDpiAwarenessContext(nint context);
    [DllImport("user32")] static extern nint WindowFromPhysicalPoint(System.Drawing.Point point);
    [DllImport("user32")] static extern nint ChildWindowFromPointEx(nint parent, System.Drawing.Point point, uint flags);
    [DllImport("user32")] static extern bool ScreenToClient(nint window, ref System.Drawing.Point point);
    [DllImport("user32")] static extern nint GetAncestor(nint window, uint flags);
    [DllImport("user32")] static extern nint SendMessageW(nint h, uint msg, nint w, nint l);
    [DllImport("user32")] static extern bool IsChild(nint parent, nint child);
    delegate nint EditProc(nint hwnd, uint msg, nint w, nint l, nuint id, nuint data);
    [DllImport("comctl32")] static extern bool SetWindowSubclass(nint edit, EditProc proc, nuint id, nuint data);
    [DllImport("comctl32")] static extern nint DefSubclassProc(nint edit, uint msg, nint w, nint l);
    static readonly EditProc FitTestEdit = (hwnd, msg, w, l, id, data) =>
    {
        // Model a v1 top-level program that honors the suggested DPI rectangle.
        // This runs only inside our own disposable EDIT fixture process.
        if (msg == 0x02E0 && l != 0)
        {
            var r = Marshal.PtrToStructure<Win32.Rect>(l);
            Console.WriteLine($"Test control received DPI {w & 65535}, suggested {r.Width}x{r.Height}");
            SetWindowPos(hwnd, 0, r.Left, r.Top, r.Width, r.Height, NoZ | NoActivate);
            return 0;
        }
        return DefSubclassProc(hwnd, msg, w, l);
    };
    static int EditFixture(int context)
    {
        var old = SetThreadDpiAwarenessContext(context);
        if (old == 0) return 1;
        var edit = CreateWindowEx(0, "EDIT", "Test input", 0x10cf0004, 100, 100, 480, 320, 0, 0, 0, 0);
        if (edit == 0) return 2;
        if (context == -3 && !SetWindowSubclass(edit, FitTestEdit, 1, 0)) return 3;
        var lifetime = Stopwatch.StartNew();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        timer.Tick += (_, _) => {
            if (!IsWindow(edit) || lifetime.Elapsed.TotalSeconds > 35)
                Dispatcher.CurrentDispatcher.InvokeShutdown();
        };
        timer.Start();
        Dispatcher.Run();
        return 0;
    }

    static bool HitTest(nint h)
    {
        if (!GetWindowRect(h, out var r)) return false;
        var hit = WindowFromPhysicalPoint(new(r.Left + r.Width / 2, r.Top + r.Height / 2));
        return hit == h || IsChild(h, hit);
    }

    static async Task MixedChecks(Window host, NativePanel panel)
    {
        var h = new WindowInteropHelper(host).Handle;
        host.Topmost = true;
        Check(MixedDpi(panel.Handle) && !MixedDpi(h), "mixed hosting scoped to panel");
        GetWindowRect(h, out var home);
        var homeDpi = GetDpiForWindow(h);
        // Retry an obscured fixture on the same host after the other DPI
        // modes, so a new process doesn't repeat the same startup occlusion.
        var modes = new Queue<int>(new[] { -1, -2, -3, -4 });
        var repeated = new HashSet<int>();
        while (modes.TryDequeue(out var context))
        {
            bool obscured = false;
            using var proc = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, $"--edit-fixture {context}") { UseShellExecute = false })!;
            Candidate? w = null;
            for (int tries = 0; tries < 40 && w == null; tries++)
            {
                await Task.Delay(100);
                w = WindowFinder.Scan().SingleOrDefault(c => c.ProcessId == proc.Id && c.ClassName == "Edit");
            }
            if (w == null) { Check(false, "fixture unavailable " + context); continue; }
            var edit = w.Handle;
            var style = Bits(edit, Win32.Style);
            var ex = Bits(edit, Extended);
            var initialDpi = GetDpiForWindow(edit);
            Say($"Fixture {DpiMode(GetWindowDpiAwarenessContext(edit))} {w.Bounds.Width}x{w.Bounds.Height}");
            IntegrationSession? session = null;
            try
            {
                var panelHandle = panel.Handle;
                session = await Task.Run(() => IntegrationSession.Attach(w, new Profile { Mode = Integration.Embed }, panelHandle));
                async Task Inspect()
                {
                    await Task.Delay(320);
                    uint dpi = GetDpiForWindow(h);
                    if (session is Embedding embedded && embedded.NeedsDpiChange(dpi))
                    {
                        var work = WorkArea(h);
                        bool visibleBefore = IsWindowVisible(edit);
                        if (visibleBefore)
                        {
                            panel.HoldFrame(edit);
                            session.Conceal();
                            await Task.Delay(65);
                            GetClientRect(panelHandle, out var bounds);
                            var dc = GetDC(panelHandle);
                            var pixel = GetPixel(dc, bounds.Width/2, bounds.Height/2);
                            ReleaseDC(panelHandle, dc);
                            Check(!IsWindowVisible(edit) && pixel != 0 && pixel != uint.MaxValue,
                                $"v1 frame visible while child hidden (pixel {pixel:X})");
                        }
                        var elapsed = Stopwatch.StartNew();
                        await Task.Run(() => embedded.Rescale(dpi, work));
                        Say($"v1 rescale completed in {elapsed.ElapsedMilliseconds}ms");
                        panel.ReleaseFrameSoon();
                    }
                    GetWindowRect(panelHandle, out var area);
                    session.Present(h, area);
                    await Task.Delay(220);
                    session.Present(h, area);
                    await Task.Delay(150);
                    GetWindowRect(edit, out var r);
                    Say($"Host {GetDpiForWindow(h)} DPI, child {GetDpiForWindow(edit)} DPI, {r.Width}x{r.Height}, offset {r.Left-area.Left},{r.Top-area.Top} in {area.Width}x{area.Height}");
                    Check(AreDpiAwarenessContextsEqual(GetWindowDpiAwarenessContext(edit), context), "DPI preserved");
                    if (context == -3)
                        Check(Math.Abs(r.Width - w.Bounds.Width * (double)dpi / initialDpi) <= 2 &&
                            Math.Abs(r.Height - w.Bounds.Height * (double)dpi / initialDpi) <= 2, "v1 accepted new DPI dimensions");
                    for (int corner = 0; corner < 4; corner++)
                    {
                        if (HitTest(edit)) break;
                        var other = WindowFromPhysicalPoint(new(r.Left + r.Width/2, r.Top + r.Height/2));
                        Say($"Center covered by {Class(other)}. Rechecking at another position.");
                        var work = WorkArea(h);
                        GetWindowRect(h, out var bounds);
                        var left = (corner & 1) == 0 ? work.Left : Math.Max(work.Left, work.Right - bounds.Width);
                        var top = (corner & 2) == 0 ? work.Top : Math.Max(work.Top, work.Bottom - bounds.Height);
                        SetWindowPos(h, -1, left, top, 0, 0, NoSize | NoActivate);
                        await Task.Delay(250);
                        GetWindowRect(edit, out r);
                        GetWindowRect(panelHandle, out area);
                    }
                    var center = new System.Drawing.Point(r.Left + r.Width/2, r.Top + r.Height/2);
                    var hit = WindowFromPhysicalPoint(center);
                    var local = center;
                    // Skip invisible, disabled and transparent children. Verify routing
                    // inside the host independently of other desktop applications.
                    Check(GetParent(edit) == panelHandle && IsWindowVisible(edit) &&
                        ScreenToClient(panelHandle, ref local) &&
                        ChildWindowFromPointEx(panelHandle, local, 7) == edit, "visible child and panel center hit test");
                    if (hit != 0 && GetAncestor(hit, 2) != h && hit != edit && !IsChild(edit, hit))
                    {
                        obscured = true;
                        Say($"Desktop center covered by {Class(hit)}");
                    }
                    else
                        Check(hit == edit || IsChild(edit, hit), "desktop center hit test");
                    Check(Math.Abs(r.Left+r.Right-area.Left-area.Right)<=3 && Math.Abs(r.Top+r.Bottom-area.Top-area.Bottom)<=3, "centered");
                    // Send test messages only to the disposable EDIT control we own.
                    if (!w.Valid || Class(edit) != "Edit") throw new Exception("Test window changed");
                    SendMessageW(edit, 0xB1, 0, -1);
                    SendMessageW(edit, 0x0201, 1, 0x00080008);
                    SendMessageW(edit, 0x0202, 0, 0x00080008);
                    var selection = (int)SendMessageW(edit, 0xB0, 0, 0);
                    Check((selection & 65535) == (selection >> 16), "mouse messages set caret");
                    var len = SendMessageW(edit, 14, 0, 0);
                    SendMessageW(edit, 0x102, 'A', 1);
                    Check(SendMessageW(edit, 14, 0, 0) == len + 1, "character input");
                }
                await Inspect();
                for (int x = -8000; x < 10000; x += 640)
                {
                    var monitor = MonitorFromPoint(new(x, 500), 0);
                    if (monitor == 0 || monitor == MonitorFromWindow(h, 2)) continue;
                    SetWindowPos(h, 0, x-300, 300, 0, 0, NoSize | NoZ | NoActivate);
                    await Task.Delay(200);
                    if (GetDpiForWindow(h) != homeDpi) { await Inspect(); break; }
                }
                SetWindowPos(h, 0, home.Left, home.Top, 0, 0, NoSize | NoZ | NoActivate);
                await Inspect();
            }
            catch (Exception e) { Check(false, e.Message); }
            finally
            {
                if (session != null) await Task.Run(session.Detach);
                await Task.Delay(220);
                Check(GetParent(edit) == 0 && Bits(edit, Win32.Style) == style && Bits(edit, Extended) == ex &&
                    AreDpiAwarenessContextsEqual(context, GetWindowDpiAwarenessContext(edit)), "clean release");
                if (w.Valid) PostMessage(edit, 0x10, 0, 0);
            }
            if (obscured)
            {
                if (repeated.Add(context)) modes.Enqueue(context);
                else Say($"BLOCKED desktop center hit test for DPI context {context}");
            }
        }
    }
}
