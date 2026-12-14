using System.Windows.Automation;

namespace GachaLauncher;

static class LauncherClose
{
    // Use the official window's accessible Close control when it exposes one.
    // The rectangle is a safety check only. No pointer or keyboard events.
    static bool Eligible(Candidate w) => w.Valid && IsWindowEnabled(w.Handle) &&
        IsWindowVisible(w.Handle) && !IsIconic(w.Handle) && !IsHungAppWindow(w.Handle) &&
        GetWindow(w.Handle, 4) == 0 && !HasPopup(w.Handle) &&
        (Bits(w.Handle, Win32.Style) & Child) == 0 && Class(w.Handle) == w.ClassName;

    static bool HasPopup(nint h)
    {
        var popup = GetWindow(h, 6);
        return popup != 0 && popup != h && IsWindowVisible(popup);
    }

    static bool TryInvoke(Candidate w, CancellationToken token)
    {
        if (!Eligible(w) || (Bits(w.Handle, Win32.Style) & Caption) == Caption ||
            !GetWindowRect(w.Handle, out var bounds)) return false;
        bool sent = false;
        try
        {
            var root = AutomationElement.FromHandle(w.Handle);
            var buttons = root.FindAll(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));
            InvokePattern? close = null;
            foreach (AutomationElement b in buttons)
            {
                if (token.IsCancellationRequested) return false;
                var c = b.Current;
                if (c.ProcessId != w.ProcessId || !c.IsEnabled || c.IsOffscreen) continue;
                var r = c.BoundingRectangle;
                if (r.IsEmpty || r.Width <= 0 || r.Height <= 0 || r.Left < bounds.Left + bounds.Width * .8 ||
                    r.Right > bounds.Right + 1 || r.Top < bounds.Top - 1 || r.Bottom > bounds.Top + bounds.Height * .17) continue;
                string id = c.AutomationId.Replace("_", "").ToLowerInvariant();
                if (id is not ("closebtn" or "btnclose" or "closebutton" or "buttonclose" or "partclosebutton" or "exitbtn" or "btnexit") &&
                    c.Name.Trim().ToLowerInvariant() is not ("close" or "exit" or "quit" or "schließen" or "beenden")) continue;
                if (close != null || !b.TryGetCurrentPattern(InvokePattern.Pattern, out var pattern)) return false;
                close = (InvokePattern)pattern;
            }
            if (close == null || !Eligible(w) || token.IsCancellationRequested) return false;
            sent = true;
            close.Invoke();
            return true;
        }
        catch (Exception) { return sent; } // A closing provider can disappear inside Invoke.
    }

    internal static async Task<string?> Send(Candidate w)
    {
        using var limit = new CancellationTokenSource(3000);
        var token = limit.Token;
        try
        {
            if (await Task.Run(() => TryInvoke(w, token), token).WaitAsync(token)) return null;
        }
        catch (OperationCanceledException) { return "close control did not respond"; }
        if (!Eligible(w)) return "busy or dialog open";
        return PostMessage(w.Handle, 0x0112, 0xF060, 0) ? null : "close request unavailable";
    }
}
