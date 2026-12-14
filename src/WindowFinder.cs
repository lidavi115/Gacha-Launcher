using System.Text.RegularExpressions;

namespace GachaLauncher;

record Candidate(nint Handle, int ProcessId, string File, string ClassName, Rect Bounds)
{
    public override string ToString() => $"{Path.GetFileName(File)}    {Bounds.Width} × {Bounds.Height}    PID {ProcessId}    {ClassName}";
    public bool Valid => IsWindow(Handle) && Pid(Handle) == ProcessId;
}

sealed class WindowFinder(Profile profile)
{
    static bool Equal(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    readonly Dictionary<string, bool> cache = new(StringComparer.OrdinalIgnoreCase);

    internal bool Matches(string path)
    {
        if (profile.WindowExecutable.Length != 0) return Equal(path, profile.WindowExecutable);
        if (Equal(profile.Executable, path)) return true;
        if (cache.TryGetValue(path, out var result)) return result;
        return cache[path] = IsVersionedHost(path);
    }

    private bool IsVersionedHost(string path)
    {
        // Never follow arbitrary descendants of a launcher. Only a sibling product
        // inside a direct numeric version directory can be an inferred host.
        var dir = Path.GetDirectoryName(path);
        if (dir is null || !Equal(Path.GetDirectoryName(dir), Path.GetDirectoryName(profile.Executable))
            || !Version.TryParse(Path.GetFileName(dir), out _)
            || Regex.IsMatch(Path.GetFileName(path), "update|patch|helper|worker|report|monitor|install|crash|safe.?mode", RegexOptions.IgnoreCase))
            return false;
        try
        {
            var a = FileVersionInfo.GetVersionInfo(profile.Executable);
            var b = FileVersionInfo.GetVersionInfo(path);
            return !string.IsNullOrWhiteSpace(a.ProductName) && !string.IsNullOrWhiteSpace(a.CompanyName)
                && Equal(a.ProductName, b.ProductName) && Equal(a.CompanyName, b.CompanyName);
        }
        catch (Exception e) when (e is IOException or Win32Exception or UnauthorizedAccessException) { return false; }
    }

    // A create notification can precede WS_VISIBLE. Only the temporary native
    // clip uses that exception. Discovery still requires a normally shown window.
    static Candidate? Inspect(nint h, Func<string, bool>? match, Dictionary<int, string?>? paths, bool creating)
    {
        int pid = Pid(h);
        if (pid == 0 || pid == Environment.ProcessId || (!creating && !IsWindowVisible(h)) || GetWindow(h, 4) != 0 ||
            (Bits(h, Win32.Style) & Child) != 0 || (Bits(h, Extended) & (Tool | NoActivateStyle | Topmost)) != 0 ||
            !GetWindowRect(h, out var r) || (!IsIconic(h) && (r.Width < 320 || r.Height < 200)) ||
            DwmGetWindowAttribute(h, 14, out var cloaked, 4) == 0 && cloaked != 0) return null;
        var cls = Class(h);
        if (cls is "" or "#32770" or "Progman" or "WorkerW" or "Shell_TrayWnd") return null;
        if (paths == null || !paths.TryGetValue(pid, out var file))
        {
            file = ImagePath(pid);
            if (paths != null) paths[pid] = file;
        }
        return file != null && (match == null || match(file)) ? new(h, pid, file, cls, r) : null;
    }

    internal Candidate? Opening(nint h, bool creating)
    {
        var w = Inspect(h, Matches, null, creating);
        return profile.WindowClass.Length == 0 || w?.ClassName == profile.WindowClass ? w : null;
    }

    public static List<Candidate> Scan(Func<string, bool>? match = null)
    {
        var paths = new Dictionary<int, string?>();
        var windows = new List<Candidate>();
        EnumWindows((h, _) => {
            if (Inspect(h, match, paths, false) is { } w) windows.Add(w);
            return true;
        }, 0);
        return windows;
    }

    internal Candidate? Find()
    {
        var candidates = Scan(Matches).Where(c => profile.WindowClass.Length == 0 || c.ClassName == profile.WindowClass)
            .OrderByDescending(c => (long)c.Bounds.Width * c.Bounds.Height).ToArray();
        if (candidates.Length > 1 && candidates[0].Bounds.Width * candidates[0].Bounds.Height ==
            candidates[1].Bounds.Width * candidates[1].Bounds.Height) return null;
        return candidates.FirstOrDefault();
    }

    internal bool Running()
    {
        using var current = Process.GetCurrentProcess();
        foreach (var proc in Process.GetProcesses())
        {
            using (proc)
            {
                try
                {
                    if (proc.SessionId == current.SessionId && ImagePath(proc.Id) is string path &&
                        (Equal(path, profile.Executable) || Matches(path))) return true;
                }
                catch (Exception e) when (e is Win32Exception or InvalidOperationException) { }
            }
        }
        return false;
    }
}
