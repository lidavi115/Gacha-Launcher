using Microsoft.Win32;

namespace GachaLauncher;

partial class Editor : Window
{
    readonly Profile original;
    Profile target;
    string windowExecutable = "", windowClass = "";

    internal Profile? Result { get; private set; }

    internal Editor(Profile p, bool adding)
    {
        InitializeComponent();
        original = target = p;
        SourceInitialized += (_, _) => Dark(this);
        Title = adding ? "Add launcher" : "Launcher settings";
        Remove.Visibility = adding ? Visibility.Collapsed : Visibility.Visible;
        Fill(p);
        windowExecutable = p.WindowExecutable;
        windowClass = p.WindowClass;
        ShowDetection();
        Auto.IsChecked = p.AutoStart;
        HideEntry.IsChecked = p.HideTaskbar;
        Always.IsChecked = p.Restore == RestorePolicy.Always;
        SelectedOnly.IsChecked = p.Restore == RestorePolicy.OnSelection;
        Never.IsChecked = p.Restore == RestorePolicy.Disabled;
        CloseOnExit.IsChecked = p.CloseOnExit;
        ReopenTray.IsChecked = p.ReopenTray;
        TrayIconRecovery.IsChecked = p.UseTrayIcon;
        DockMode.IsChecked = p.Mode == Integration.Dock;
        EmbedMode.IsChecked = p.Mode == Integration.Embed;
        ExternalMode.IsChecked = p.Mode == Integration.External;
    }

    void Fill(Profile p)
    {
        LabelBox.Text = p.Name;
        Exe.Text = p.Executable;
        target = p;
        ShortcutDetails.Text = $"Working directory  {p.WorkingDirectory}" +
            (p.Arguments.Length == 0 ? "" : $"\nArguments  {p.Arguments}");
    }

    internal static Profile? Pick(Window owner)
    {
        var dialog = new OpenFileDialog { Filter = "Launchers (*.exe, *.lnk)|*.exe;*.lnk", DereferenceLinks = false, Title = "Choose a launcher or shortcut" };
        if (dialog.ShowDialog(owner) != true) return null;
        try { return LauncherFiles.Import(dialog.FileName); }
        catch (Exception e) { MessageBox.Show(owner, e.Message, "Cannot import launcher"); return null; }
    }

    void Browse(object sender, RoutedEventArgs e)
    {
        if (Pick(this) is not { } p) return;
        Fill(p);
        ClearDetection(sender, e);
    }

    void ShowDetection()
    {
        ResetDetection.IsEnabled = windowExecutable.Length > 0;
        Detection.Text = windowExecutable.Length == 0 ? "Automatic detection" :
            "Selected window executable: " + windowExecutable + (windowClass.Length == 0 ? "" : "\nWindow class: " + windowClass);
    }

    void ClearDetection(object sender, RoutedEventArgs e)
    {
        windowExecutable = windowClass = "";
        ShowDetection();
    }

    void Identify(object sender, RoutedEventArgs e)
    {
        var list = new ListBox { Background = Background, Foreground = Foreground };
        System.Windows.Automation.AutomationProperties.SetName(list, "Open launcher windows");
        var ok = new Button { IsDefault = true, Content = "Use selected window", IsEnabled = false };
        var refresh = new Button { Content = "Refresh", Margin = new Thickness(8,0,0,0) };
        var detail = new TextBlock { Text = "Select the launcher's main window. Never select a game.",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,0,0,12) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0,12,0,0) };
        buttons.Children.Add(ok); buttons.Children.Add(refresh);
        buttons.Children.Add(new Button { Content = "Cancel", IsCancel = true, Margin = new Thickness(8,0,0,0) });
        var layout = new DockPanel { Margin = new Thickness(18) };
        DockPanel.SetDock(buttons, Dock.Bottom);
        DockPanel.SetDock(detail, Dock.Top);
        layout.Children.Add(buttons); layout.Children.Add(detail); layout.Children.Add(list);
        var picker = new Window { Title = "Identify launcher window", Owner = this, Width = 760, Height = 470,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = layout };
        picker.SourceInitialized += (_, _) => Dark(picker);
        async Task Scan()
        {
            refresh.IsEnabled = false;
            ok.IsEnabled = false;
            try
            {
                list.ItemsSource = await Task.Run(() => WindowFinder.Scan().OrderBy(w => Path.GetFileName(w.File)).ToArray());
                detail.Text = list.Items.Count == 0 ? "No eligible windows found. Open the launcher separately and click Refresh." :
                    "Select the launcher's main window. Never select a game.";
            }
            catch (Exception error) { detail.Text = error.Message; }
            finally { refresh.IsEnabled = true; }
        }
        picker.Loaded += async (_, _) => await Scan();
        refresh.Click += async (_, _) => await Scan();
        list.SelectionChanged += (_, _) => {
            ok.IsEnabled = list.SelectedItem is Candidate;
            if (list.SelectedItem is Candidate w) detail.Text = w.File;
        };
        ok.Click += (_, _) => {
            if (list.SelectedItem is not Candidate w || !w.Valid || Class(w.Handle) != w.ClassName)
            { detail.Text = "That window closed or changed. Click Refresh and select it again."; return; }
            picker.DialogResult = true;
        };
        if (picker.ShowDialog() != true || list.SelectedItem is not Candidate choice) return;
        windowExecutable = choice.File;
        // WPF embeds a fresh GUID in its class name on each start.
        windowClass = choice.ClassName.StartsWith("HwndWrapper[", StringComparison.Ordinal) ? "" : choice.ClassName;
        ShowDetection();
    }

    void Save(object sender, RoutedEventArgs e)
    {
        try
        {
            Result = LauncherFiles.Validate(original with {
                Restore = Always.IsChecked == true ? RestorePolicy.Always :
                    SelectedOnly.IsChecked == true ? RestorePolicy.OnSelection : RestorePolicy.Disabled,
                CloseOnExit = CloseOnExit.IsChecked == true,
                ReopenTray = ReopenTray.IsChecked == true,
                TrayIconRecovery = TrayIconRecovery.IsChecked == true,
                Name = LabelBox.Text.Trim(), Executable = target.Executable, Arguments = target.Arguments,
                WorkingDirectory = target.WorkingDirectory, Icon = target.Icon,
                WindowExecutable = windowExecutable, WindowClass = windowClass,
                Mode = EmbedMode.IsChecked == true ? Integration.Embed : ExternalMode.IsChecked == true ? Integration.External : Integration.Dock,
                AutoStart = Auto.IsChecked == true, HideTaskbar = HideEntry.IsChecked == true
            });
            DialogResult = true;
        }
        catch (Exception error) { MessageBox.Show(this, error.Message, "Check launcher settings"); }
    }

    void Delete(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, "Remove this launcher from the sidebar? Its installation will stay untouched.",
            "Remove launcher", MessageBoxButton.YesNo) == MessageBoxResult.Yes) DialogResult = true;
    }
}
