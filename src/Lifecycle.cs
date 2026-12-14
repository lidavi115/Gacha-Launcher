namespace GachaLauncher;

enum LauncherState { Starting, Visible, HiddenByHost, Minimized, Tray, Dialog, Restarting, Exited, Waiting, Stopped }

partial class Shell
{
    sealed class Lifecycle
    {
        public LauncherState State = LauncherState.Starting;
        public bool Presented, Recovering, ShortcutUsed, Waking;
        public string LastRecovery = "none";
        public long LastMinimizeRestore;
        public int Attempts;
        public int TrayAttempts;
        public long NextTray;
        public long Next, StableSince;
        public Candidate? Last;
        public long CheckReturnAt;
        public Task<Candidate?>? Returning;
        public readonly SurfaceMonitor Surface = new();
        public void Reset()
        {
            Attempts = 0;
            TrayAttempts = 0;
            NextTray = 0;
            Next = StableSince = 0;
            Presented = Recovering = ShortcutUsed = false;
            LastRecovery = "none";
            LastMinimizeRestore = 0;
            Returning = null;
            CheckReturnAt = 0;
            State = LauncherState.Starting;
        }
    }

    static bool CanRecover(Tab t, bool selected) => t.Profile.Restore == RestorePolicy.Always ||
        (selected && t.Profile.Restore == RestorePolicy.OnSelection);

    void Transition(Tab t, LauncherState state)
    {
        if (t.Life.State == state) return;
        t.Life.State = state;
        store.Log(t.Profile, $"state {state}");
    }

    void HideManaged(Tab t)
    {
        if (!t.Life.Recovering) t.Life.Presented = false;
        t.Session?.Conceal();
        Transition(t, LauncherState.HiddenByHost);
    }

    void Observe(Tab t)
    {
        var life = t.Life;
        if (t.Scaling is { IsCompleted: false } || t.Busy || life.Waking) return;
        if (t.External is { Valid: false })
        {
            t.External = null;
            t.Claimed = 0;
            t.Error = "The external window closed.";
            RenderTabs();
            Refresh();
            return;
        }
        if (t.Session is { } session)
        {
            var w = session.Window;
            var h = w.Handle;
            if (!CrashRecovery.Owns(w))
            {
                t.Session = null;
                t.Claimed = 0;
                t.WasMinimized = false;
                life.Recovering = true;
                life.StableSince = 0;
                life.Next = 0;
                Transition(t, ImagePath(w.ProcessId) == w.File ? LauncherState.Restarting : LauncherState.Exited);
                t.Error = "The main window closed. Waiting for the launcher to return.";
                ScheduleFit();
                RenderTabs();
                Refresh();
            }
            else if (!IsWindowEnabled(h) || IsHungAppWindow(h))
            {
                Transition(t, LauncherState.Dialog);
                return;
            }
            else if (t != active || WindowState == WindowState.Minimized)
            {
                HideManaged(t);
                return;
            }
            else if (IsIconic(h) || (life.Presented && (Bits(h, Win32.Style) & 0x10000000) == 0))
            {
                if (life.State != LauncherState.Stopped)
                    Transition(t, IsIconic(h) ? LauncherState.Minimized : LauncherState.Tray);
                life.StableSince = 0;
                life.Recovering = true;
            }
            else
            {
                if (life.Presented)
                {
                    if (life.StableSince == 0) life.StableSince = Environment.TickCount64;
                    if (session is Embedding && !captionDown && !fit.IsEnabled)
                    {
                        bool reopen = t.Profile.ReopenTray && !store.ReadOnlyProfiles;
                        // A blank renderer can still report a visible, normal HWND.
                        // Don't consume the blank signal while a game has focus.
                        bool allowRefresh = !reopen || (CanRecover(t, true) && life.Attempts < t.Profile.RetryLimit &&
                            TrayFallback.InFront(w));
                        if (life.Surface.NeedsRefresh(w, allowRefresh))
                        {
                            bool useShortcut = reopen && !life.ShortcutUsed && life.Surface.HasRendered;
                            if (useShortcut)
                            {
                                life.Attempts++;
                                life.StableSince = 0;
                                life.Recovering = true;
                                store.Log(t.Profile, "blank native surface: reopen configured launcher");
                            }
                            else store.Log(t.Profile, "blank native surface: resume renderer");
                            RestoreWindow(t, refresh: !useShortcut);
                            return;
                        }
                        // A nonblack sample after reattachment allows a new wake
                        // even for two launches within 30 seconds.
                        // Keep the separate retry budget for repeated failures.
                        if (reopen && life.Surface.HasRendered) life.ShortcutUsed = false;
                    }
                    if (Environment.TickCount64 - life.StableSince >= 30000)
                    {
                        life.Attempts = 0;
                        life.TrayAttempts = 0;
                        life.ShortcutUsed = false;
                    }
                    life.Next = 0;
                    life.Recovering = false;
                    Transition(t, LauncherState.Visible);
                }
                return;
            }
        }
        if (!life.Recovering) return;
        // Wait until the user returns from the game before touching Explorer
        // or showing the launcher. Game startup can change foreground quickly.
        if (t.Profile.UseTrayIcon && t == active && CanRecover(t, true) && life.Last is { } last &&
            (!last.Valid || !IsWindowVisible(last.Handle) || IsIconic(last.Handle)))
        {
            if (!TrayFallback.InFront(last))
            {
                life.NextTray = Environment.TickCount64 + 1500;
                return;
            }
            if (life.TrayAttempts < 2)
            {
                if (Environment.TickCount64 < life.NextTray) return;
                life.Waking = true;
                t.Search = new();
                t.Work = WakeTray(t, last, t.Search.Token);
                return;
            }
        }
        if (!CanRecover(t, t == active) || life.Attempts >= t.Profile.RetryLimit)
        {
            if (life.State != LauncherState.Stopped && t.Session == null)
            {
                t.Error = life.Attempts >= t.Profile.RetryLimit ? "Recovery paused after repeated attempts. Check for an update or tray icon." :
                    "Automatic restoration is paused for this tab.";
                Refresh();
            }
            Transition(t, LauncherState.Stopped);
            if (t.Session == null && CanRecover(t, t == active)) FindLateReturn(t);
            return;
        }
        long now = Environment.TickCount64;
        if (t.Session != null && !t.Profile.ReopenTray && IsIconic(t.Session.Window.Handle) && life.LastMinimizeRestore != 0 &&
            now - life.LastMinimizeRestore < 30000)
        {
            Transition(t, LauncherState.Stopped);
            return;
        }
        if (life.State == LauncherState.Stopped && t.Session != null) return;
        if (life.Next == 0) life.Next = t.Session != null && life.Attempts == 0 ? now : now + t.Profile.RetrySeconds * 1000L;
        if (now < life.Next) return;
        life.Next = now + t.Profile.RetrySeconds * 1000L;
        life.Attempts++;
        if (t.Session != null)
        {
            RestoreWindow(t);
            return;
        }
        Transition(t, LauncherState.Waiting);
        life.LastRecovery = "window search";
        Begin(t, recovery: true);
        Refresh();
    }

    async Task WakeTray(Tab t, Candidate last, CancellationToken token)
    {
        try
        {
            t.Life.TrayAttempts++;
            t.Life.NextTray = Environment.TickCount64 + 5000;
            if (!await Task.Run(() => TrayFallback.Available(last, token), token))
            {
                store.Log(t.Profile, "tray restore unavailable: no unique supported icon");
                t.Life.TrayAttempts = 2;
                return;
            }
            if (t != active || !TrayFallback.InFront(last)) { t.Life.TrayAttempts--; return; }
            await using var clip = NativeClip.Watch(t.Profile);
            if (t.Session is { } session)
            {
                if (!CrashRecovery.Owns(last)) return;
                await Task.Run(() => {
                    clip?.CoverBeforeDetach(last);
                    session.DetachHidden();
                });
                CrashRecovery.Forget(last);
                t.Session = null;
                t.Claimed = 0;
            }
            if (clip != null && last.Valid) await Task.Run(() => clip.Cover(last), token);
            token.ThrowIfCancellationRequested();
            t.Error = null;
            t.Life.Presented = false;
            Refresh();
            bool sent = await TrayFallback.Run(last, t.Profile, false, token,
                detail => store.Log(t.Profile, detail));
            store.Log(t.Profile, sent ? "tray restore invoked" : "tray restore not invoked");
            if (sent)
            {
                t.Life.LastRecovery = "tray icon";
                await Integrate(t, false, token, true, waitOnly: true, wakingClip: clip);
            }
            else
                t.Error = "The launcher is in the tray. Restore it from its tray icon or try Reconnect.";
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { store.Log(t.Profile, $"tray restore failed {e.GetType().Name} {e.HResult}"); }
        finally
        {
            t.Life.Waking = false;
            t.Search?.Dispose();
            t.Search = null;
            if (!closing) { ScheduleFit(true); Refresh(); }
        }
    }

    void FindLateReturn(Tab t)
    {
        var life = t.Life;
        if (life.Last is not { } last) return;
        if (life.Returning == null)
        {
            if (Environment.TickCount64 < life.CheckReturnAt) return;
            life.CheckReturnAt = Environment.TickCount64 + 4000;
            life.Returning = Task.Run(new WindowFinder(t.Profile).Find);
            return;
        }
        if (!life.Returning.IsCompleted) return;
        var result = life.Returning;
        life.Returning = null;
        if (!result.IsCompletedSuccessfully || result.Result is not { Valid: true } found ||
            !string.Equals(last.File, found.File, StringComparison.OrdinalIgnoreCase) ||
            IsIconic(found.Handle) || !IsWindowEnabled(found.Handle) ||
            (last.ClassName != found.ClassName && !(last.ClassName.StartsWith("HwndWrapper[") &&
                found.ClassName.StartsWith("HwndWrapper[")))) return;
        t.Error = null;
        life.LastRecovery = "returning window";
        t.Search = new();
        t.Work = Integrate(t, false, t.Search.Token, true, waitOnly: true, returning: found);
        RenderTabs();
        Refresh();
    }

    void RestoreWindow(Tab t, bool refresh = false)
    {
        if (t.Life.Waking || t.Session is not { } session || !CrashRecovery.Owns(session.Window) ||
            !IsWindowEnabled(session.Window.Handle) || IsHungAppWindow(session.Window.Handle)) return;
        if (t.Profile.UseTrayIcon && !TrayFallback.InFront(session.Window)) return;
        if (t.Profile.UseTrayIcon && !refresh && (!IsWindowVisible(session.Window.Handle) || IsIconic(session.Window.Handle)))
        {
            if (t.Life.TrayAttempts < 2)
            {
                t.Life.Waking = true;
                t.Search = new();
                t.Work = WakeTray(t, session.Window, t.Search.Token);
                return;
            }
        }
        t.Life.Waking = true;
        t.Search = new();
        t.Work = Wake(t, session, t.Search.Token, refresh);
    }

    async Task Wake(Tab t, IntegrationSession session, CancellationToken token, bool refresh)
    {
        var w = session.Window;
        var life = t.Life;
        bool shortcut = !refresh && t.Profile.ReopenTray && !life.ShortcutUsed && !store.ReadOnlyProfiles;
        try
        {
            bool minimized = IsIconic(w.Handle);
            if (shortcut)
            {
                await using var clip = NativeClip.Watch(t.Profile);
                if (t == active) Describe(t.Profile.Name, "Restoring the launcher…", null, "\uE73F");
                // Let the launcher handle its wake-up as an independent window.
                // Showing a hidden child alone can leave a dormant GPU surface.
                token.ThrowIfCancellationRequested();
                await Task.Run(() => {
                    clip?.CoverBeforeDetach(w);
                    session.DetachHidden();
                });
                CrashRecovery.Forget(w);
                t.Session = null;
                t.Claimed = 0;
                if (clip != null) await Task.Run(() => clip.Cover(w), token);
                token.ThrowIfCancellationRequested();
                if (w.Valid && !IsWindowVisible(w.Handle))
                {
                    life.ShortcutUsed = true;
                    life.LastRecovery = "shortcut";
                    store.Log(t.Profile, "tray wake via configured launcher");
                    await Task.Run(() => {
                        token.ThrowIfCancellationRequested();
                        using var process = LauncherProcess.Start(t.Profile);
                    }, token);
                    // Some single-instance shortcuts acknowledge activation but
                    // leave the original main window hidden.
                    await Task.Delay(1200, token);
                    var finder = new WindowFinder(t.Profile);
                    if (w.Valid && !IsWindowVisible(w.Handle) &&
                        await Task.Run(() => finder.Find() == null, token))
                    {
                        token.ThrowIfCancellationRequested();
                        if (w.Valid && !IsWindowVisible(w.Handle) && IsWindowEnabled(w.Handle) &&
                            !IsHungAppWindow(w.Handle) && Win32.GetWindow(w.Handle, 4) == 0 &&
                            Class(w.Handle) == w.ClassName)
                            ShowWindowAsync(w.Handle, t.Profile.UseTrayIcon && (IsIconic(w.Handle) || IsZoomed(w.Handle)) ? 9 : 4);
                    }
                }
                life.Presented = false;
                life.Recovering = true;
                await Integrate(t, false, token, true, waitOnly: true, wakingClip: clip);
                return;
            }
            life.LastRecovery = refresh ? "renderer refresh" : "in place";
            if (session is Embedding embedded && t == active)
            {
                if (refresh && t.Profile.ReopenTray) embedded.ResetSurface();
                Message.Visibility = Visibility.Collapsed;
                Panel.Visibility = Visibility.Visible;
                // Keep the 0.3.1 minimize/restore sequence inside the native
                // panel. No top-level move, frame changes or forced dimensions.
                if (!minimized)
                {
                    // A minimized native child can leave a small title bar inside
                    // the panel. Shortcut profiles never need that synthetic minimize.
                    ShowWindowAsync(w.Handle, t.Profile.UseTrayIcon || t.Profile.ReopenTray ? 0 : 7);
                    await Task.Delay(100, token);
                }
            }
            if (!CrashRecovery.Owns(w)) return;
            ShowWindowAsync(w.Handle, t.Profile.UseTrayIcon && (IsIconic(w.Handle) || IsZoomed(w.Handle)) ? 9 : 4);
            for (int i = 0; i < 15 && w.Valid && (!IsWindowVisible(w.Handle) || IsIconic(w.Handle)); i++)
                await Task.Delay(60, token);
            life.Presented = true;
            life.Recovering = !w.Valid || !IsWindowVisible(w.Handle) || IsIconic(w.Handle);
            if (minimized && !life.Recovering) life.LastMinimizeRestore = Environment.TickCount64;
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            life.Recovering = true;
            t.Error = e.Message;
            store.Log(t.Profile, $"wake failed {e.HResult}");
        }
        finally
        {
            if (token.IsCancellationRequested && t.Session == null && w.Valid && !IsWindowVisible(w.Handle)) ShowWindowAsync(w.Handle, t.Profile.UseTrayIcon && (IsIconic(w.Handle) || IsZoomed(w.Handle)) ? 9 : 4);
            life.Waking = false;
            t.Search?.Dispose();
            t.Search = null;
            if (!closing) { ScheduleFit(true); Refresh(); }
        }
    }

    // A close request belongs only to a successfully detached, verified main
    // window. Never send it to a replacement, updater, game or owned dialog.
    internal static async Task<string?> RequestExit(Candidate w)
    {
        if (!w.Valid || !IsWindowEnabled(w.Handle) || IsHungAppWindow(w.Handle) ||
            Win32.GetWindow(w.Handle, 4) != 0 || (Bits(w.Handle, Win32.Style) & Child) != 0 ||
            !string.Equals(ImagePath(w.ProcessId), w.File, StringComparison.OrdinalIgnoreCase))
            return "busy or window changed";
        try
        {
            using var process = Process.GetProcessById(w.ProcessId);
            if (await LauncherClose.Send(w) is { } problem) return problem;
            using var timeout = new CancellationTokenSource(5000);
            try { await process.WaitForExitAsync(timeout.Token); return null; }
            catch (OperationCanceledException) { return w.Valid && IsWindowVisible(w.Handle) ? "still open or awaiting confirmation" : "still running, check the tray"; }
        }
        catch (ArgumentException) { return null; }
        catch (Exception) { return "could not confirm exit"; }
    }
}
