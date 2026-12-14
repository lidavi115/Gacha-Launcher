using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GachaLauncher;

enum Integration { Dock, Embed, External }
enum RestorePolicy { Always, OnSelection, Disabled }

sealed record Profile
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Name { get; init; } = "";
    public string Executable { get; init; } = "";
    public string Arguments { get; init; } = "";
    public string WorkingDirectory { get; init; } = "";
    public string Icon { get; init; } = "";
    public bool AutoStart { get; init; } = true;
    public bool HideTaskbar { get; init; } = true;
    public Integration Mode { get; init; }
    public string WindowExecutable { get; init; } = "";
    public string WindowClass { get; init; } = "";
    public int Timeout { get; init; } = 60;
    public RestorePolicy Restore { get; init; } = RestorePolicy.Always;
    public int RetrySeconds { get; init; } = 5;
    public int RetryLimit { get; init; } = 3;
    public bool CloseOnExit { get; init; } = true;
    public bool ReopenTray { get; init; }
    public bool? TrayIconRecovery { get; init; }
    [JsonIgnore]
    public bool UseTrayIcon => TrayIconRecovery ?? TrayDefaults.Contains(
        Path.GetFileName(Path.GetDirectoryName(Executable)) ?? "");

    // Apply defaults only to profiles without an explicit user choice.
    static readonly HashSet<string> TrayDefaults = LoadDefaults();
    static HashSet<string> LoadDefaults()
    {
        using var stream = typeof(Profile).Assembly.GetManifestResourceStream("RecoveryDefaults.json");
        return new(stream == null ? [] : JsonSerializer.Deserialize<string[]>(stream) ?? [],
            StringComparer.OrdinalIgnoreCase);
    }
}

sealed class Preferences
{
    public List<Profile> Launchers { get; set; } = [];
    public Guid? Selected { get; set; }
    public int? X { get; set; }
    public int? Y { get; set; }
}

sealed class Configuration
{
    private readonly string directory;
    private readonly SecurityIdentifier? user;
    public bool ReadOnlyProfiles { get; }
    private string LayoutFile => Path.Combine(directory, "layout.json");
    private sealed record Layout(Guid? Selected, int? X, int? Y, Guid[] Order);
    private static readonly JsonSerializerOptions Format = new() {
        WriteIndented = true, Converters = { new JsonStringEnumConverter() }
    };

    internal Configuration(string path, SecurityIdentifier? owner = null, bool readOnly = false)
    {
        directory = path;
        user = owner;
        ReadOnlyProfiles = readOnly;
    }

    static string Root(SecurityIdentifier sid) => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "GachaLauncher-" + sid.Value);

    public static Configuration OpenStandard()
    {
        using var id = WindowsIdentity.GetCurrent();
        return new(Root(id.User!), id.User, true);
    }

    public static Configuration Open()
    {
        using var id = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator))
            throw new UnauthorizedAccessException("Please start GachaLauncher.exe with administrator privileges.");
        var root = Root(id.User!);
        var dir = new DirectoryInfo(root);
        var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var acl = new DirectorySecurity();
        acl.SetAccessRuleProtection(true, false);
        acl.SetOwner(admins);
        foreach (var sid in new[] { admins, system })
            acl.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        if (!dir.Exists) dir.Create(acl);
        dir.Refresh(); // DirectoryInfo caches missing attributes until refreshed.
        // Reject pre-created folders, writable grants and links before trusting launch instructions.
        var actual = dir.GetAccessControl();
        if (dir.Attributes.HasFlag(FileAttributes.ReparsePoint) || !actual.AreAccessRulesProtected ||
            !admins.Equals(actual.GetOwner(typeof(SecurityIdentifier))) ||
            actual.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
                .Any(r => !admins.Equals(r.IdentityReference) && !system.Equals(r.IdentityReference)))
            throw new UnauthorizedAccessException("Unsafe configuration directory. Check permissions on " + root);
        return new(root, id.User);
    }

    private string FileName => Path.Combine(directory, "launchers.json");
    public Preferences Load()
    {
        Preferences? data;
        try
        {
            if (File.GetAttributes(FileName).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("Configuration links are not supported.");
            // File.Exists masks access denied on older admin-only profiles.
            data = JsonSerializer.Deserialize<Preferences>(File.ReadAllText(FileName), Format);
        }
        catch (FileNotFoundException) { return new(); }
        catch (DirectoryNotFoundException) { return new(); }
        if (data?.Launchers is null || data.Launchers.Any(p => p is null || !Enum.IsDefined(p.Mode)
            || !Enum.IsDefined(p.Restore) || p.RetrySeconds is < 1 or > 300 || p.RetryLimit is < 1 or > 10
            || p.Timeout is < 5 or > 600 || string.IsNullOrWhiteSpace(p.Name) || p.Executable is null ||
            p.Icon is null || p.WorkingDirectory is null || p.WindowClass is null || p.WindowExecutable is null || p.Arguments is null)
            || data.Launchers.DistinctBy(p => p.Id).Count() != data.Launchers.Count)
            throw new InvalidDataException("Invalid launcher configuration.");
        if (user != null) ReadLayout(data);
        return data;
    }

    void ReadLayout(Preferences data)
    {
        // The layout is untrusted. Only accept coordinates and a permutation
        // of existing IDs. Never take launch instructions from it.
        try
        {
            if (File.GetAttributes(LayoutFile).HasFlag(FileAttributes.ReparsePoint)) return;
            using var stream = File.OpenRead(LayoutFile);
            if (stream.Length > 65536) return;
            var layout = JsonSerializer.Deserialize<Layout>(stream);
            if (layout?.Order == null || layout.Order.Length != data.Launchers.Count) return;
            var profiles = data.Launchers.ToDictionary(p => p.Id);
            if (!profiles.Keys.ToHashSet().SetEquals(layout.Order)) return;
            data.Launchers = layout.Order.Select(id => profiles[id]).ToList();
            if (layout.Selected is Guid id && profiles.ContainsKey(id)) data.Selected = id;
            data.X = layout.X is >= -1000000 and <= 1000000 ? layout.X : null;
            data.Y = layout.Y is >= -1000000 and <= 1000000 ? layout.Y : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
    }

    public void Save(Preferences data)
    {
        var layout = new Layout(data.Selected, data.X, data.Y, data.Launchers.Select(p => p.Id).ToArray());
        if (ReadOnlyProfiles)
        {
            if (data.Launchers.Count == 0) return;
            using var stream = new FileStream(LayoutFile, FileMode.Truncate, FileAccess.Write, FileShare.None);
            JsonSerializer.Serialize(stream, layout);
            return;
        }
        if (user != null) Write(LayoutFile, layout, FileSystemRights.Read | FileSystemRights.Write);
        Write(FileName, data, FileSystemRights.Read);
    }

    void Write<T>(string target, T data, FileSystemRights rights)
    {
        var temp = Path.Combine(directory, Path.GetRandomFileName());
        using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, data, Format);
            stream.Flush(true);
        }
        if (user != null)
        {
            var file = new FileInfo(temp);
            var security = file.GetAccessControl();
            security.SetOwner(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
            security.AddAccessRule(new FileSystemAccessRule(user, rights, AccessControlType.Allow));
            file.SetAccessControl(security);
        }
        File.Move(temp, target, true);
    }

    public void Log(Profile p, string state)
    {
        if (ReadOnlyProfiles) return;
        try
        {
            var file = Path.Combine(directory, "events.log");
            if (File.Exists(file) && new FileInfo(file).Length >= 256 * 1024) File.Move(file, file + ".1", true);
            File.AppendAllText(file, $"{DateTimeOffset.Now:O} {p.Id} {state}\n");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
