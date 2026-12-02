using Microsoft.Win32;

namespace TarkovVision.Core;

internal static class StartupEntry
{
    private const string RegistryPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "TarkovVision";
    internal const string TrayArgument = "--tray";

    internal static string Command(string path) => $"\"{path}\" {TrayArgument}";

    private static string CurrentCommand => Command(Application.ExecutablePath);

    internal static bool IsEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RegistryPath);
        return string.Equals(key?.GetValue(ValueName) as string, CurrentCommand, StringComparison.OrdinalIgnoreCase);
    }

    internal static void SetEnabled(bool enabled)
    {
        if (!enabled)
        {
            using var existing = Registry.CurrentUser.OpenSubKey(RegistryPath, writable: true);
            if (string.Equals(existing?.GetValue(ValueName) as string, CurrentCommand, StringComparison.OrdinalIgnoreCase))
                existing?.DeleteValue(ValueName, throwOnMissingValue: false);
            return;
        }

        string command = CurrentCommand;
        if (command.Length > 260)
            throw new InvalidOperationException(Language.Text(
                "Путь слишком длинный для автозапуска. Перемести программу в папку с более коротким путём.",
                "The path is too long for startup. Move the application to a shorter folder path."));
        using var key = Registry.CurrentUser.CreateSubKey(RegistryPath);
        key.SetValue(ValueName, command, RegistryValueKind.String);
    }
}
