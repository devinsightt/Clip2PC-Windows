using System.IO;
using System.Text;
using System.Text.Json;

namespace Clip2PC.Services;

public sealed class AppSettingsData
{
    public string DeviceId { get; set; } = string.Empty;
    public bool IsPhoneConnectionEnabled { get; set; } = true;
    public bool IsSinglePhoneModeEnabled { get; set; } = true;
    public bool IsPeerPcConnectionEnabled { get; set; } = true;
    public bool IsPcClipboardSyncEnabled { get; set; } = true;
    public bool IsAutoSyncEnabled { get; set; } = true;
    public string? ManualPeerEndpoint { get; set; }
    public string? SelectedPeerIp { get; set; }
    public string? SelectedPeerDeviceId { get; set; }
}

public sealed class AppSettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private static readonly object SaveLock = new();
    private readonly string _settingsPath;

    public static string DefaultSettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".clip2pc",
        "settings.json");

    public string SettingsPath => _settingsPath;

    public AppSettingsService(string? settingsPath = null)
    {
        _settingsPath = string.IsNullOrWhiteSpace(settingsPath) ? DefaultSettingsPath : settingsPath;
    }

    public AppSettingsData LoadSettings(Func<string?, bool>? isLocalAddressCheck = null) =>
        LoadFromPath(_settingsPath, isLocalAddressCheck);

    public void SaveSettings(AppSettingsData settings) =>
        SaveToPath(settings, _settingsPath);

    public static AppSettingsData Load(Func<string?, bool>? isLocalAddressCheck = null) =>
        LoadFromPath(DefaultSettingsPath, isLocalAddressCheck);

    public static void Save(AppSettingsData settings) =>
        SaveToPath(settings, DefaultSettingsPath);

    private static AppSettingsData LoadFromPath(string targetPath, Func<string?, bool>? isLocalAddressCheck)
    {
        AppSettingsData settings;
        bool needsSave = false;

        if (!File.Exists(targetPath) &&
            string.Equals(targetPath, DefaultSettingsPath, StringComparison.OrdinalIgnoreCase))
        {
            TryMigrateLegacySettings(targetPath);
        }

        try
        {
            if (File.Exists(targetPath))
            {
                string json = File.ReadAllText(targetPath, Encoding.UTF8);
                settings = JsonSerializer.Deserialize<AppSettingsData>(json, JsonOptions) ?? new AppSettingsData();
            }
            else
            {
                settings = new AppSettingsData();
                needsSave = true;
            }
        }
        catch
        {
            settings = new AppSettingsData();
            needsSave = true;
        }

        if (string.IsNullOrWhiteSpace(settings.DeviceId))
        {
            settings.DeviceId = Guid.NewGuid().ToString("N");
            needsSave = true;
        }

        if (CleanupStaleSelfPeers(settings, isLocalAddressCheck ?? NetworkHelper.IsLocalAddress))
            needsSave = true;

        if (needsSave)
            SaveToPath(settings, targetPath);

        return settings;
    }

    private static void TryMigrateLegacySettings(string targetPath)
    {
        try
        {
            var candidates = new List<FileInfo>();
            string realLocalAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

            string legacyUnpackaged = Path.Combine(realLocalAppData, "Clip2PC", "settings.json");
            if (File.Exists(legacyUnpackaged))
                candidates.Add(new FileInfo(legacyUnpackaged));

            // Also check Sparse MSIX LocalCache virtualization path if previously launched packaged
            string packagesDir = Path.Combine(realLocalAppData, "Packages");
            if (Directory.Exists(packagesDir))
            {
                foreach (string pkgDir in Directory.EnumerateDirectories(packagesDir, "Clip2PC*"))
                {
                    string virtualized = Path.Combine(pkgDir, "LocalCache", "Local", "Clip2PC", "settings.json");
                    if (File.Exists(virtualized))
                        candidates.Add(new FileInfo(virtualized));
                }
            }

            foreach (FileInfo fi in candidates.OrderByDescending(c => c.LastWriteTimeUtc))
            {
                if (fi.Length == 0)
                    continue;

                try
                {
                    string json = File.ReadAllText(fi.FullName, Encoding.UTF8);
                    AppSettingsData? parsed = JsonSerializer.Deserialize<AppSettingsData>(json, JsonOptions);
                    if (parsed is not null)
                    {
                        SaveToPath(parsed, targetPath);
                        return;
                    }
                }
                catch
                {
                    // Skip unreadable/corrupt legacy file and try next
                }
            }
        }
        catch
        {
            // Non-fatal migration fallback
        }
    }

    public static bool CleanupStaleSelfPeers(AppSettingsData settings, Func<string?, bool> isLocalAddressCheck)
    {
        bool changed = false;

        if (!string.IsNullOrWhiteSpace(settings.SelectedPeerIp) && isLocalAddressCheck(settings.SelectedPeerIp))
        {
            settings.SelectedPeerIp = null;
            changed = true;
        }

        if (!string.IsNullOrWhiteSpace(settings.ManualPeerEndpoint) && isLocalAddressCheck(settings.ManualPeerEndpoint))
        {
            settings.ManualPeerEndpoint = null;
            changed = true;
        }

        if (!string.IsNullOrWhiteSpace(settings.SelectedPeerDeviceId) &&
            !string.IsNullOrWhiteSpace(settings.DeviceId) &&
            string.Equals(settings.SelectedPeerDeviceId, settings.DeviceId, StringComparison.OrdinalIgnoreCase))
        {
            settings.SelectedPeerDeviceId = null;
            changed = true;
        }

        return changed;
    }

    private static void SaveToPath(AppSettingsData settings, string targetPath)
    {
        lock (SaveLock)
        {
            string tmpPath = targetPath + ".tmp";
            try
            {
                string? dir = Path.GetDirectoryName(targetPath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);

                byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(settings, JsonOptions));

                using (var fs = new FileStream(
                    tmpPath,
                    FileMode.Create,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 4096,
                    FileOptions.WriteThrough))
                {
                    fs.Write(bytes, 0, bytes.Length);
                    fs.Flush(flushToDisk: true);
                }

                File.Move(tmpPath, targetPath, overwrite: true);
            }
            catch
            {
                try
                {
                    if (File.Exists(tmpPath))
                        File.Delete(tmpPath);
                }
                catch
                {
                    // Ignore cleanup error
                }
            }
        }
    }
}
