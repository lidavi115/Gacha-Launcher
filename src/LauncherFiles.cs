using System.Windows.Media.Imaging;

namespace GachaLauncher;

static class LauncherFiles
{
    public static string Local(string path, bool exe = true)
    {
        if (!Path.IsPathFullyQualified(path) || path.Length < 3 || !char.IsAsciiLetter(path[0]) ||
            path[1] != ':' || path.AsSpan(2).Contains(':') || path.Contains('"') ||
            new DriveInfo(path[..3]).DriveType != DriveType.Fixed)
            throw new ArgumentException("Choose a full path on a local fixed drive.");
        path = Path.GetFullPath(path);
        if (exe && (!Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(path)))
            throw new FileNotFoundException("Choose an existing .exe file.", path);
        return path;
    }

    public static Profile Validate(Profile p)
    {
        var exe = Local(p.Executable);
        if (string.Equals(exe, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Choose a launcher other than Gacha Launcher.");
        var dir = string.IsNullOrWhiteSpace(p.WorkingDirectory) ? Path.GetDirectoryName(exe)! : Local(p.WorkingDirectory, false);
        if (!Directory.Exists(dir)) throw new DirectoryNotFoundException("The working directory is missing. Click Browse and choose the installed launcher executable or an updated shortcut.");
        if (string.IsNullOrWhiteSpace(p.Name)) throw new ArgumentException("Enter a launcher name.");
        if (p.WindowExecutable.Length > 0)
        {
            try { Local(p.WindowExecutable); }
            catch (FileNotFoundException)
            {
                throw new ArgumentException("The identified launcher moved. Identify its open window again or choose Use automatic detection.");
            }
        }
        if (p.Icon.Length > 0 && !File.Exists(Local(p.Icon, false))) p = p with { Icon = "" };
        return p with { Executable = exe, WorkingDirectory = dir };
    }

    public static Profile Import(string file)
    {
        var shortcut = file.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase);
        var exe = file;
        string arguments = "", directory = "", icon = "";
        if (shortcut)
        {
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true)!)!;
            dynamic link = shell.CreateShortcut(file);
            try
            {
                exe = Environment.ExpandEnvironmentVariables(link.TargetPath);
                arguments = link.Arguments;
                directory = Environment.ExpandEnvironmentVariables(link.WorkingDirectory);
                var resource = Environment.ExpandEnvironmentVariables((string)link.IconLocation);
                var location = resource.Split(',')[0].Trim('"');
                if (location.Length > 0 && File.Exists(location)) icon = location;
            }
            finally { Marshal.ReleaseComObject(link); Marshal.ReleaseComObject(shell); }
        }
        exe = Local(exe);
        var label = shortcut ? Path.GetFileNameWithoutExtension(file) : FileVersionInfo.GetVersionInfo(exe).ProductName;
        return new Profile { Name = string.IsNullOrWhiteSpace(label) ? Path.GetFileNameWithoutExtension(exe) : label,
            Executable = exe, WorkingDirectory = directory.Length == 0 ? Path.GetDirectoryName(exe)! : directory,
            Arguments = arguments, Icon = icon, Mode = Integration.Embed };
    }

    public static Image SidebarImage(BitmapSource source)
    {
        // Equalize visible area for near-square icons. Limit enlargement for
        // logos with intentional transparent cutouts and keep aspect ratio.
        var bitmap = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        int stride = bitmap.PixelWidth * 4;
        var pixels = new byte[stride * bitmap.PixelHeight];
        bitmap.CopyPixels(pixels, stride, 0);
        int filled = 0;
        for (int i = 3; i < pixels.Length; i += 4)
            if (pixels[i] >= 128) filled++;
        double scale = Math.Clamp(Math.Sqrt(0.975 * pixels.Length / (4 * Math.Max(1, filled))), 1, 1.125);
        var image = new Image { Width = 32, Height = 32, Source = source,
            RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = new ScaleTransform(scale, scale) };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
        return image;
    }

    public static BitmapSource? Image(Profile p)
    {
        nint icon = 0;
        try
        {
            var path = string.IsNullOrEmpty(p.Icon) || !File.Exists(Local(p.Icon, false)) ? Local(p.Executable) : p.Icon;
            if (path.EndsWith(".ico", StringComparison.OrdinalIgnoreCase))
                return new IconBitmapDecoder(new Uri(path), BitmapCreateOptions.IgnoreImageCache,
                    BitmapCacheOption.OnLoad).Frames.MaxBy(frame => frame.PixelWidth);
            // Ask for enough pixels for high-DPI displays before WPF filters down to 32 DIPs.
            if (PrivateExtractIcons(path, 0, 128, 128, out icon, 0, 1, 0) != 1)
                ExtractIconEx(path, 0, out icon, 0, 1);
            return icon == 0 ? null : Imaging.CreateBitmapSourceFromHIcon(icon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
        }
        catch { return null; }
        finally { if (icon != 0) DestroyIcon(icon); }
    }

    [DllImport("user32", CharSet = CharSet.Unicode)]
    static extern uint PrivateExtractIcons(string file, int index, int width, int height, out nint icon, nint ids, uint count, uint flags);
    [DllImport("shell32", CharSet = CharSet.Unicode)]
    static extern uint ExtractIconEx(string file, int index, out nint large, nint small, uint count);
    [DllImport("user32")] static extern bool DestroyIcon(nint icon);
}
