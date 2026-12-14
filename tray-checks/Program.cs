using System;
using System.Diagnostics;
using System.Drawing;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using GachaLauncher;
using static GachaLauncher.Win32;

static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        if (args is ["--icon"]) return Fixture();
        using var form = new Form { Text = "Tray fallback check", Width = 450, Height = 250 };
        int result = 1;
        form.Shown += async (_,_) => {
            try
            {
                using var process = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--icon") { UseShellExecute = false })!;
                var p = new Profile { Executable = Environment.ProcessPath! };
                await Task.Delay(1200);
                var w = new WindowFinder(p).Find() ?? throw new Exception("Test window missing");
                if (w.ProcessId != process.Id) throw new Exception("Unexpected test window");
                Console.WriteLine($"Located numeric tray icon: {TrayFallback.Available(w,default)}");
                if (TrayFallback.IsExit("Exit game") || !TrayFallback.IsExit("&Exit")) throw new Exception("Unsafe exit matching");
                if (args is not ["--exit-only"])
                {
                    ShowWindowAsync(w.Handle,0);
                    await Task.Delay(300);
                    form.Activate();
                    await Task.Delay(300);
                    if (IsWindowVisible(w.Handle)) throw new Exception("Fixture should be hidden");
                    Console.WriteLine($"Restore eligible: {TrayFallback.InFront(w)}");
                    var restored = await TrayFallback.Run(w,p,false,default);
                    await Task.Delay(600);
                    Console.WriteLine($"Restore invoked: {restored}, visible: {IsWindowVisible(w.Handle)}");
                    if (!restored || !IsWindowVisible(w.Handle)) return;
                }
                form.Activate();
                await Task.Delay(350);
                var ordinary = await Shell.RequestExit(w);
                Console.WriteLine($"Ordinary close: {ordinary}");
                if (!w.Valid || ordinary != "still open or awaiting confirmation") return;
                Console.WriteLine($"Exit eligible: {TrayFallback.InFront(w)}, foreground {Class(GetForegroundWindow())}");
                var sent = await TrayFallback.Run(w,p,true,default);
                Console.WriteLine($"Exit invoked: {sent}");
                if (!sent || !process.WaitForExit(3000) || process.ExitCode != 42) return;
                Console.WriteLine("PASS verified tray fallback on disposable process");
                result = 0;
            }
            catch(Exception e) { Console.WriteLine(e); }
            finally { form.Close(); }
        };
        Application.Run(form);
        return result;
    }

    static int Fixture()
    {
        using var form = new Form { Width = 500, Height = 300, Text = "Disposable launcher" };
        using var menu = new ContextMenuStrip();
        using var icon = new NotifyIcon { Text = "Disposable launcher", Icon = SystemIcons.Information,
            ContextMenuStrip = menu, Visible = true };
        int result = 1;
        form.FormClosing += (_, e) => { if (result == 1) e.Cancel = true; };
        icon.MouseClick += (_,e) => { if(e.Button == MouseButtons.Left) ShowWindowAsync(form.Handle,4); };
        menu.Items.Add("Exit game",null,(_,_) => { result = 2; form.Close(); });
        menu.Items.Add("Exit",null,(_,_) => { result = 42; form.Close(); });
        using var timer = new System.Windows.Forms.Timer { Interval = 18000 };
        timer.Tick += (_,_) => { result = 3; form.Close(); };
        timer.Start();
        Application.Run(form);
        return result;
    }
}
