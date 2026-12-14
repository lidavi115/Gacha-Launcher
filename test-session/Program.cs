using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace GachaLauncher;

internal static class Program
{
    [DllImport("kernel32")]
    static extern bool GetNamedPipeClientSessionId(SafePipeHandle handle, out uint id);

    [STAThread]
    static int Main(string[] args)
    {
        if (args is not [var key, var duration] || !Guid.TryParseExact(key, "N", out var id) ||
            !int.TryParse(duration, out int minutes) || minutes is < 1 or > 60) return 2;
        using var identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)) return 3;
        using var one = new Mutex(true, @"Local\GachaLauncher.Compatibility.v1", out bool first);
        if (!first) return 4;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(minutes));
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Startup += async (_, _) =>
        {
            try
            {
                using var server = OpenChannel(id, identity.User!);
                var checks = new LiveChecks();
                await Serve(server, checks, minutes, timeout.Token);
                app.Shutdown();
            }
            catch (OperationCanceledException) { app.Shutdown(); }
            catch (Exception) { app.Shutdown(5); }
        };
        return app.Run();
    }

    static NamedPipeServerStream OpenChannel(Guid key, SecurityIdentifier user)
    {
        var acl = new PipeSecurity();
        acl.SetAccessRuleProtection(true, false);
        acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        acl.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize,
            AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create("GachaLauncher.Tests." + key.ToString("N"),
            PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 256, 16384, acl);
    }

    // Exactly one byte per request. A client cannot supply an executable,
    // working directory, PID, window handle, argument or result path.
    static async Task Serve(NamedPipeServerStream pipe, LiveChecks checks, int minutes, CancellationToken stop)
    {
        using var self = Process.GetCurrentProcess();
        var expires = DateTimeOffset.UtcNow.AddMinutes(minutes);
        var timer = Stopwatch.StartNew();
        var lifetime = TimeSpan.FromMinutes(minutes);
        while (!stop.IsCancellationRequested && timer.Elapsed < lifetime && DateTimeOffset.UtcNow < expires)
        {
            await pipe.WaitForConnectionAsync(stop);
            try
            {
                if (!GetNamedPipeClientSessionId(pipe.SafePipeHandle, out uint session) || session != self.SessionId) continue;
                var command = new byte[1];
                using var read = CancellationTokenSource.CreateLinkedTokenSource(stop);
                read.CancelAfter(2000);
                if (await pipe.ReadAsync(command, read.Token) != 1) continue;
                if (timer.Elapsed >= lifetime || DateTimeOffset.UtcNow >= expires) return;
                string result = command[0] switch
                {
                    0 => $"Ready · PID {Environment.ProcessId} · expires {expires.ToLocalTime():HH:mm:ss} · {checks.Count} profiles",
                    1 => await checks.Run(null, stop),
                    2 => await checks.Run(Integration.Dock, stop),
                    3 => await checks.Run(Integration.Embed, stop),
                    4 => "Stopped",
                    _ => "Invalid request"
                };
                using var write = CancellationTokenSource.CreateLinkedTokenSource(stop);
                write.CancelAfter(2000);
                bool stopping = command[0] == 4;
                try
                {
                    await pipe.WriteAsync(Encoding.UTF8.GetBytes(result + "\n.\n"), write.Token);
                    // Wait for consumption before disconnecting a byte-mode pipe.
                    await pipe.ReadExactlyAsync(command.AsMemory(), write.Token);
                }
                catch (Exception ex) when (ex is IOException or OperationCanceledException) { }
                if (stopping) return;
            }
            catch (IOException) { }
            catch (OperationCanceledException) when (!stop.IsCancellationRequested) { }
            finally { if (pipe.IsConnected) pipe.Disconnect(); }
        }
    }
}
