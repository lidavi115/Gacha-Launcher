namespace GachaLauncher;

// Window properties disappear with their HWND. A replacement HWND (even with
// the same numeric value) cannot inherit a previous window's recovery record.
internal static class CrashRecovery
{
    const string Marker = "GachaLauncher.Managed.v1";
    const string Clipped = "GachaLauncher.Clipped.v1";
    const uint Styles = Child | Popup | Caption | Win32.Frame;
    const uint Extras = AppWindow | Tool;
    [DllImport("user32", CharSet=CharSet.Unicode)] static extern bool SetProp(nint h, string name, nint value);
    [DllImport("user32", CharSet=CharSet.Unicode)] static extern nint GetProp(nint h, string name);
    [DllImport("user32", CharSet=CharSet.Unicode)] static extern nint RemoveProp(nint h, string name);
    static Process? observer;

    internal static void EnsureObserver()
    {
        if (Application.Current is App && (observer == null || observer.HasExited))
        {
            observer?.Dispose();
            observer = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, $"--watch-host {Environment.ProcessId}")
                { UseShellExecute = false, CreateNoWindow = true }) ?? throw new InvalidOperationException("Cannot start recovery helper.");
        }
    }

    internal static bool MarkClip(Candidate w) => w.Valid && GetProp(w.Handle, Clipped) == 0 &&
        SetProp(w.Handle, Clipped, Environment.ProcessId);
    internal static bool HasClip(Candidate w) => w.Valid && GetProp(w.Handle, Clipped) == Environment.ProcessId;
    internal static void ClearClip(Candidate w)
    {
        if (HasClip(w)) RemoveProp(w.Handle, Clipped);
    }

    internal static void Record(Candidate window)
    {
        EnsureObserver();
        var h = window.Handle;
        long saved = (Bits(h, Win32.Style) & Styles) | ((Bits(h, Extended) & Extras) >> 3);
        if (!window.Valid || !SetProp(h, Marker, (nint)(((long)Environment.ProcessId << 32) | saved)))
            throw new InvalidOperationException("Cannot register the launcher for recovery.");
    }

    internal static bool Owns(Candidate w) => w.Valid && ((long)GetProp(w.Handle, Marker) >> 32) == Environment.ProcessId;
    internal static void Forget(Candidate w)
    {
        if (Owns(w)) RemoveProp(w.Handle, Marker);
    }

    internal static void Watch(int pid, Func<Preferences> load)
    {
        try
        {
            using var parent = Process.GetProcessById(pid);
            if (pid == Environment.ProcessId || !string.Equals(ImagePath(pid), Environment.ProcessPath, StringComparison.OrdinalIgnoreCase)
                || parent.SessionId != Process.GetCurrentProcess().SessionId) return;
            parent.WaitForExit();
            var finders = load().Launchers.Where(p => p.Mode != Integration.External)
                .Select(p => new WindowFinder(p)).ToArray();
            Recover(finders, pid);
        }
        catch (Exception) { /* A closed host or unavailable store leaves no safe target. */ }
    }

    // Both the host and its observer can disappear together. A subsequent
    // startup must repair surviving windows before visible-only discovery.
    internal static bool Recover(WindowFinder[] finders, int expected = 0)
    {
            bool hung = false;
            EnumWindows((h, _) => {
                int owner = (int)((long)GetProp(h, Marker) >> 32);
                int clipOwner = (int)GetProp(h, Clipped);
                int pid = owner != 0 ? owner : clipOwner;
                if (pid <= 0 || pid == Environment.ProcessId || (expected != 0 && pid != expected)) return true;
                if (expected == 0)
                {
                    try { using var other = Process.GetProcessById(pid); if (!other.HasExited) return true; }
                    catch (ArgumentException) { }
                    catch (Win32Exception) { return true; }
                }
                if (ImagePath(Pid(h)) is string file && finders.Any(f => f.Matches(file)))
                {
                    if (IsHungAppWindow(h)) { hung = true; return true; }
                    if (clipOwner == pid && NativeClip.Unclip(h, 0)) RemoveProp(h, Clipped);
                    if (owner == pid) Restore(h, pid);
                }
                return true;
            }, 0);
            return hung;
    }

    internal static void Restore(nint h, int pid)
    {
        var record = (long)GetProp(h, Marker);
        if ((record >> 32) != pid || IsHungAppWindow(h)) return;
        try
        {
            if ((Bits(h, Win32.Style) & Child) != 0) SetParent(h, 0);
            ChangeBits(h, Win32.Style, Styles, (uint)record);
            ChangeBits(h, Extended, Extras, (uint)record << 3);
            if (SetWindowPos(h, 0, 0, 0, 0, 0, NoSize | NoMove | NoZ | NoActivate | FrameChanged | Show | Async))
                RemoveProp(h, Marker);
        }
        catch (Win32Exception) { }
    }
}
