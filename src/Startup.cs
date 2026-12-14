using System.Security.Principal;

namespace GachaLauncher;

internal static class Startup
{
    [DllImport("advapi32")] static extern bool OpenProcessToken(nint process, uint rights, out nint token);
    [DllImport("advapi32")] static extern bool GetTokenInformation(nint token, int kind, out int elevated, int size, out int used);

    internal static bool IsAdministrator()
    {
        using var id = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
    }

    internal static bool RequiresElevation(int pid)
    {
        var process = OpenProcess(0x1000, false, pid);
        if (process == 0) return true;
        nint token = 0;
        try
        {
            return !OpenProcessToken(process, 8, out token) ||
                   !GetTokenInformation(token, 20, out int elevated, sizeof(int), out _) || elevated != 0;
        }
        finally
        {
            if (token != 0) CloseHandle(token);
            CloseHandle(process);
        }
    }

    internal static bool NeedsAdmin(Profile p)
    {
        var candidate = new WindowFinder(p).Find();
        return candidate == null || (p.Mode != Integration.External && RequiresElevation(candidate.ProcessId));
    }

    internal static bool NeedsAdmin(Preferences data) => data.Launchers.Any(p => p.AutoStart && NeedsAdmin(p));

    internal static bool RestartElevated(string action = "")
    {
        try
        {
            var exe = Environment.ProcessPath ?? throw new InvalidOperationException("Application path unavailable.");
            using var next = Process.Start(new ProcessStartInfo(exe)
            {
                UseShellExecute = true, Verb = "runas", WorkingDirectory = Path.GetDirectoryName(exe)!,
                Arguments = "--handoff " + action
            });
            return next != null;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { return false; }
        catch (Exception ex) { MessageBox.Show(ex.Message, "Could not restart Gacha Launcher"); return false; }
    }
}
