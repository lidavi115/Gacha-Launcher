using System.Windows.Automation;

namespace GachaLauncher;

static class TrayFallback
{
    [StructLayout(LayoutKind.Sequential)]
    struct Identity
    {
        public int Size;
        public nint Owner;
        public uint Id;
        public Guid Guid;
    }

    [DllImport("shell32")] static extern int Shell_NotifyIconGetRect(ref Identity icon, out Rect bounds);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern nint FindWindowEx(nint parent, nint after, string? cls, string? title);
    static readonly SemaphoreSlim Gate = new(1);

    static bool SameProcess(Candidate w) =>
        string.Equals(ImagePath(w.ProcessId), w.File, StringComparison.OrdinalIgnoreCase);

    internal static bool InFront(Candidate w)
    {
        var pid = Pid(GetForegroundWindow());
        return pid == Environment.ProcessId || pid == w.ProcessId;
    }

    internal static bool Available(Candidate w, CancellationToken token) =>
        SameProcess(w) && Locate(w.ProcessId, token) != null;

    static Identity? Locate(int pid, CancellationToken token)
    {
        // Legacy numeric identifiers only. Never infer ownership from tooltip text.
        var owners = new HashSet<nint>();
        EnumWindows((h, _) => { if (Pid(h) == pid) owners.Add(h); return true; }, 0);
        nint message = 0;
        var seen = new HashSet<nint>();
        while ((message = FindWindowEx(-3, message, null, null)) != 0 && seen.Add(message))
            if (Pid(message) == pid) owners.Add(message);
        Identity? match = null;
        foreach (var owner in owners)
        for (uint id = 0; id <= 16; id++)
        {
            token.ThrowIfCancellationRequested();
            var icon = new Identity { Size = Marshal.SizeOf<Identity>(), Owner = owner, Id = id };
            if (Shell_NotifyIconGetRect(ref icon, out var r) < 0 || r.Width <= 0 || r.Height <= 0) continue;
            if (match != null) return null;
            match = icon;
        }
        return match;
    }

    static AutomationElement? Button(Identity icon, nint bar, out nint parent)
    {
        parent = 0;
        if (Shell_NotifyIconGetRect(ref icon, out var r) < 0 || r.Width <= 0 || r.Height <= 0) return null;
        int x = r.Left + r.Width / 2, y = r.Top + r.Height / 2;
        foreach (var window in new[] { bar, FindWindowEx(0,0,"TopLevelWindowForOverflowXamlIsland",null) })
        {
            if (window == 0 || Pid(window) != Pid(bar) || !IsWindowVisible(window) ||
                !GetWindowRect(window,out var bounds) || x < bounds.Left || x >= bounds.Right ||
                y < bounds.Top || y >= bounds.Bottom) continue;
            var shell = AutomationElement.FromHandle(window);
            var icons = shell.FindAll(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.AutomationIdProperty, "NotifyItemIcon"));
            var hit = icons.Cast<AutomationElement>().SingleOrDefault(e =>
                e.Current.ProcessId == Pid(bar) && e.Current.IsEnabled && !e.Current.IsOffscreen &&
                e.Current.BoundingRectangle.Contains(x,y));
            if (hit != null) { parent = window; return hit; }
        }
        return null;
    }

    static bool Invoke(AutomationElement element)
    {
        if (!element.TryGetCurrentPattern(InvokePattern.Pattern, out var pattern)) return false;
        ((InvokePattern)pattern).Invoke();
        return true;
    }

    static HashSet<nint> Visible(int pid)
    {
        var result = new HashSet<nint>();
        EnumWindows((h, _) => {
            if (Pid(h) == pid && IsWindowVisible(h)) result.Add(h);
            return true;
        }, 0);
        return result;
    }

    internal static bool IsExit(string label) => label.Replace("&","").Trim().ToLowerInvariant() is
        "exit" or "quit" or "beenden" or "quitter" or "salir" or "esci" or "退出" or "終了" or "종료";

    static bool ExitMenu(Candidate w, HashSet<nint> before, CancellationToken token)
    {
        var items = new PropertyCondition(AutomationElement.ControlTypeProperty,ControlType.MenuItem);
        for (int i = 0; i < 15; i++)
        {
            if (token.WaitHandle.WaitOne(80) || !SameProcess(w)) return false;
            var choices = new List<AutomationElement>();
            foreach (var h in Visible(w.ProcessId).Except(before))
            {
                if (h == w.Handle || !IsWindowEnabled(h)) continue;
                var root = AutomationElement.FromHandle(h);
                foreach (AutomationElement item in root.FindAll(TreeScope.Descendants, items))
                {
                    var c = item.Current;
                    if (c.ProcessId == w.ProcessId && c.IsEnabled && !c.IsOffscreen && IsExit(c.Name))
                        choices.Add(item);
                }
            }
            if (choices.Count > 0)
                return choices.Count == 1 && !token.IsCancellationRequested && SameProcess(w) &&
                    (!w.Valid || IsWindowEnabled(w.Handle)) && Invoke(choices[0]);
        }
        return false;
    }

    static bool Try(Candidate w, Profile profile, bool exit, CancellationToken token, Action<string>? log)
    {
        bool Skip(string reason) { log?.Invoke("tray action skipped: " + reason); return false; }
        var bar = FindWindowEx(0,0,"Shell_TrayWnd",null);
        if (bar == 0) return Skip("Windows taskbar unavailable");
        // Shutdown is explicitly requested by the user. Releasing windows can
        // change foreground ownership before their tray exit is requested.
        bool Allowed() => exit || InFront(w);
        if (!SameProcess(w)) return Skip("launcher process changed or inaccessible");
        if (!Allowed()) return Skip("another application has focus");
        if (Locate(w.ProcessId, token) is not { } icon) return Skip("no unique supported tray icon");
        int explorer = Pid(bar);
        var foreground = GetForegroundWindow();
        var button = Button(icon, bar, out var parent);
        AutomationElement? opened = null;
        try
        {
            if (button == null)
            {
                var shell = AutomationElement.FromHandle(bar);
                var buttons = shell.FindAll(TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.AutomationIdProperty, "SystemTrayIcon"));
                var more = buttons.Cast<AutomationElement>().SingleOrDefault(b =>
                    b.Current.Name.ToLowerInvariant() is "show hidden icons" or "ausgeblendete symbole einblenden");
                if (more == null) return Skip("hidden-icons control unavailable or unsupported");
                token.ThrowIfCancellationRequested();
                if (!Allowed()) return Skip("focus changed before opening hidden icons");
                if (!Invoke(more)) return Skip("hidden-icons control cannot be invoked");
                opened = more;
                for (int i = 0; i < 10 && button == null; i++)
                {
                    if (token.WaitHandle.WaitOne(80)) return false;
                    button = Button(icon, bar, out parent);
                }
            }
            if (button == null) return Skip("tray icon accessibility element unavailable");
            if (!SameProcess(w) || Pid(icon.Owner) != w.ProcessId) return Skip("tray icon ownership changed");
            if (w.Valid && (!IsWindowEnabled(w.Handle) || IsHungAppWindow(w.Handle)))
                return Skip("launcher busy or modal dialog open");
            if (!exit && (new WindowFinder(profile).Find() != null ||
                (w.Valid && IsWindowVisible(w.Handle) && !IsIconic(w.Handle))))
                return Skip("a launcher window is already visible");
            var before = Visible(w.ProcessId);
            if (exit && before.Any(h => h != w.Handle && (GetWindow(h,4) == w.Handle || Class(h) == "#32770")))
                return Skip("launcher has another owned window or dialog");
            if (!exit && !InFront(w) && Pid(GetForegroundWindow()) != explorer)
                return Skip("focus changed before tray activation");
            button = Button(icon, bar, out parent);
            if (button == null) return Skip("tray icon moved or disappeared");
            token.ThrowIfCancellationRequested();
            if (!exit) return Invoke(button) || Skip("tray icon has no Invoke action");
            if (!TrayContext.Show(parent,button.Current.Name,explorer,token))
                return Skip("tray context menu could not be opened");
            return ExitMenu(w, before, token) || Skip("no unique accessible Exit command in the launcher menu");
        }
        finally
        {
            if (opened != null)
            {
                Thread.Sleep(150);
                var flyout = FindWindowEx(0,0,"TopLevelWindowForOverflowXamlIsland",null);
                var current = GetForegroundWindow();
                if (Pid(current) == explorer && (current == bar || current == flyout ||
                    Class(current) == "Windows.UI.Core.CoreWindow") && Pid(foreground) == Environment.ProcessId)
                    SetForegroundWindow(foreground);
                if (flyout != 0 && IsWindowVisible(flyout) && Pid(GetForegroundWindow()) == explorer &&
                    (opened.Current.Name.EndsWith(" Hide",StringComparison.OrdinalIgnoreCase) ||
                     opened.Current.Name.EndsWith(" Ausblenden",StringComparison.OrdinalIgnoreCase))) Invoke(opened);
            }
        }
    }

    internal static async Task<bool> Run(Candidate w, Profile p, bool exit, CancellationToken cancellation,
        Action<string>? log = null)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(5000);
        var token = limit.Token;
        try
        {
            return await Task.Run(async () => {
                await Gate.WaitAsync(token);
                try { return Try(w,p,exit,token,log); }
                finally { Gate.Release(); }
            },token).WaitAsync(token);
        }
        catch (OperationCanceledException)
        {
            log?.Invoke("tray action cancelled or timed out");
            return false;
        }
        catch (Exception e)
        {
            log?.Invoke($"tray action failed: {e.GetType().Name} {e.HResult}");
            return false;
        }
    }
}
