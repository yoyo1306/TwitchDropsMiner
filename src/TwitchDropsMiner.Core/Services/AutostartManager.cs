using Microsoft.Win32;

namespace TwitchDropsMiner.Core.Services;

public static class AutostartManager
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "TwitchDropsMiner";

    public static bool IsEnabled()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            string? value = key?.GetValue(ValueName) as string;
            if (string.IsNullOrWhiteSpace(value)) return false;

            string exe = AppPaths.AppExePath;
            return value.Contains(exe, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public static void SetEnabled(bool enabled, bool startInTray)
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            if (key is null) return;

            if (!enabled)
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
                return;
            }

            string exe = AppPaths.AppExePath;
            string cmd = startInTray ? $"\"{exe}\" --tray" : $"\"{exe}\"";
            key.SetValue(ValueName, cmd, RegistryValueKind.String);
        }
        catch
        {
            // Non-fatal
        }
    }
}
