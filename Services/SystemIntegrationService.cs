using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using Microsoft.Win32;

namespace Clip2PC.Services;

public static class SystemIntegrationService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AppRunValueName = "Clip2PC";

    private const string ExplorerShellKeyPath = @"Software\Classes\*\shell\Clip2PC";
    private const string ExplorerShellCommandKeyPath = @"Software\Classes\*\shell\Clip2PC\command";

    private const string ExplorerPcShellKeyPath = @"Software\Classes\*\shell\Clip2PC_PC";
    private const string ExplorerPcShellCommandKeyPath = @"Software\Classes\*\shell\Clip2PC_PC\command";

    private const string WsRuleName = "Clip2PC WebSocket (TCP 8888)";
    private const string UdpInRuleName = "Clip2PC Discovery (UDP 8889)";
    private const string UdpOutRuleName = "Clip2PC Discovery Out (UDP 8889)";

    public static bool IsStartWithWindowsEnabled()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            return key?.GetValue(AppRunValueName) is string val && !string.IsNullOrWhiteSpace(val);
        }
        catch
        {
            return false;
        }
    }

    public static bool SetStartWithWindows(bool enabled)
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true)
                                    ?? Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
            if (key is null)
                return false;

            if (enabled)
            {
                string? exePath = Environment.ProcessPath;
                if (string.IsNullOrWhiteSpace(exePath))
                    return false;

                key.SetValue(AppRunValueName, $"\"{exePath}\" --minimized", RegistryValueKind.String);
            }
            else
            {
                key.DeleteValue(AppRunValueName, throwOnMissingValue: false);
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static void RegisterShellIntegrations()
    {
        // When installed via Inno Setup (unins000.exe present), respect the user's installer [Tasks] choices.
        if (File.Exists(Path.Combine(AppContext.BaseDirectory, "unins000.exe")))
            return;

        RegisterExplorerContextMenu();
        EnsureSendToShortcut();
    }

    public static void RegisterExplorerContextMenu()
    {
        try
        {
            string? exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath))
                return;

            using RegistryKey? shellKey = Registry.CurrentUser.CreateSubKey(ExplorerShellKeyPath, writable: true);
            if (shellKey is not null)
            {
                shellKey.SetValue(null, "Send to Phone (Clip2PC)", RegistryValueKind.String);
                shellKey.SetValue("Icon", $"\"{exePath}\",0", RegistryValueKind.String);
            }

            using RegistryKey? cmdKey = Registry.CurrentUser.CreateSubKey(ExplorerShellCommandKeyPath, writable: true);
            cmdKey?.SetValue(null, $"\"{exePath}\" \"%1\"", RegistryValueKind.String);

            using RegistryKey? pcShellKey = Registry.CurrentUser.CreateSubKey(ExplorerPcShellKeyPath, writable: true);
            if (pcShellKey is not null)
            {
                pcShellKey.SetValue(null, "Send to PC (Clip2PC Windows)", RegistryValueKind.String);
                pcShellKey.SetValue("Icon", $"\"{exePath}\",0", RegistryValueKind.String);
            }

            using RegistryKey? pcCmdKey = Registry.CurrentUser.CreateSubKey(ExplorerPcShellCommandKeyPath, writable: true);
            pcCmdKey?.SetValue(null, $"\"{exePath}\" --send-pc \"%1\"", RegistryValueKind.String);
        }
        catch
        {
            // Non-fatal if HKCU registry write is restricted
        }
    }

    public static void EnsureSendToShortcut()
    {
        try
        {
            string? exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath))
                return;

            string sendToDir = Environment.GetFolderPath(Environment.SpecialFolder.SendTo);
            if (string.IsNullOrWhiteSpace(sendToDir))
                return;

            Directory.CreateDirectory(sendToDir);
            CreateShortcutFile(
                Path.Combine(sendToDir, "Send to Phone (Clip2PC).lnk"),
                exePath,
                arguments: null,
                "Send file to connected phone via Clip2PC");
            CreateShortcutFile(
                Path.Combine(sendToDir, "Send to PC (Clip2PC Windows).lnk"),
                exePath,
                arguments: "--send-pc",
                "Send file to peer Windows PC via Clip2PC");
        }
        catch
        {
            // Non-fatal if WScript.Shell or SendTo folder is unavailable
        }
    }

    private static void CreateShortcutFile(string shortcutPath, string exePath, string? arguments, string description)
    {
        Type? shellType = Type.GetTypeFromProgID("WScript.Shell");
        if (shellType is null)
            return;

        object? shell = Activator.CreateInstance(shellType);
        if (shell is null)
            return;

        object? shortcut = shellType.InvokeMember(
            "CreateShortcut",
            BindingFlags.InvokeMethod,
            null,
            shell,
            [shortcutPath]);

        if (shortcut is null)
            return;

        Type scType = shortcut.GetType();
        scType.InvokeMember("TargetPath", BindingFlags.SetProperty, null, shortcut, [exePath]);
        if (!string.IsNullOrWhiteSpace(arguments))
            scType.InvokeMember("Arguments", BindingFlags.SetProperty, null, shortcut, [arguments]);
        scType.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, shortcut, [Path.GetDirectoryName(exePath) ?? string.Empty]);
        scType.InvokeMember("Description", BindingFlags.SetProperty, null, shortcut, [description]);
        scType.InvokeMember("IconLocation", BindingFlags.SetProperty, null, shortcut, [$"{exePath},0"]);
        scType.InvokeMember("Save", BindingFlags.InvokeMethod, null, shortcut, null);
    }

    public static bool AreFirewallRulesConfigured()
    {
        return RuleExists(WsRuleName) && RuleExists(UdpInRuleName);
    }

    private static bool RuleExists(string ruleName)
    {
        try
        {
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "netsh",
                    Arguments = $"advfirewall firewall show rule name=\"{ruleName}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                }
            };
            proc.Start();
            proc.WaitForExit(2000);
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    public static async Task<(bool Success, string Message)> AddFirewallRulesAsync()
    {
        // Use profile=any with remoteip=localsubnet so Wi-Fi and Windows Mobile Hotspot
        // (which often defaults to the Public network profile) both work securely on local subnets.
        string cmdArgs = string.Join(" & ",
            $"netsh advfirewall firewall delete rule name=\"{WsRuleName}\" >nul 2>&1",
            $"netsh advfirewall firewall delete rule name=\"{UdpInRuleName}\" >nul 2>&1",
            $"netsh advfirewall firewall delete rule name=\"{UdpOutRuleName}\" >nul 2>&1",
            $"netsh advfirewall firewall add rule name=\"{WsRuleName}\" dir=in action=allow protocol=TCP localport=8888 remoteip=localsubnet profile=any",
            $"netsh advfirewall firewall add rule name=\"{UdpInRuleName}\" dir=in action=allow protocol=UDP localport=8889 remoteip=localsubnet profile=any",
            $"netsh advfirewall firewall add rule name=\"{UdpOutRuleName}\" dir=out action=allow protocol=UDP localport=8889 remoteip=localsubnet profile=any");

        try
        {
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = $"/c {cmdArgs}",
                    Verb = "runas",
                    UseShellExecute = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                }
            };

            proc.Start();
            await proc.WaitForExitAsync();

            if (proc.ExitCode == 0)
                return (true, "Firewall rules active (8888/8889)");

            return (false, $"netsh exited with code {proc.ExitCode}");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return (false, "UAC prompt was cancelled");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }
}
