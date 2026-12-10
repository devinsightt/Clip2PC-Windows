using System.IO;
using System.Text.Json;

namespace Clip2PC.Services;

public sealed class AppSettingsData
{
    public string DeviceId { get; set; } = string.Empty;
    public bool IsPhoneConnectionEnabled { get; set; } = true;
    public bool IsSinglePhoneModeEnabled { get; set; } = true;
    public bool IsPeerPcConnectionEnabled { get; set; } = true;
    public bool IsPcClipboardSyncEnabled { get; set; } = true;
    public string? ManualPeerEndpoint { get; set; }
    public string? SelectedPeerIp { get; set; }
}

public static class AppSettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private static string SettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Clip2PC",
        "settings.json");

    public static AppSettingsData Load(Func<string?, bool>? isLocalAddressCheck = null)
    {
        AppSettingsData settings;
        bool needsSave = false;

        try
        {
            if (File.Exists(SettingsPath))
            {
                string json = File.ReadAllText(SettingsPath);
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
            Save(settings);

        return settings;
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

        return changed;
    }

    public static void Save(AppSettingsData settings)
    {
        try
        {
            string? dir = Path.GetDirectoryName(SettingsPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            string json = JsonSerializer.Serialize(settings, JsonOptions);
            File.WriteAllText(SettingsPath, json);
        }
        catch
        {
            // Non-fatal if settings write fails
        }
    }
}
