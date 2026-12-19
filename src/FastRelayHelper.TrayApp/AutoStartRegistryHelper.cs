using Microsoft.Win32;
using Serilog;

namespace FastRelayHelper.TrayApp;

public static class AutoStartRegistryHelper
{
    private const string RunRegistryKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AppValueName = "FastRelayHelper";

    public static bool IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegistryKeyPath, writable: false);
            if (key?.GetValue(AppValueName) is not string configuredValue ||
                string.IsNullOrWhiteSpace(configuredValue))
            {
                return false;
            }

            var currentExe = ResolveExecutablePath();
            var unquotedConfigured = configuredValue.Trim().Trim('"');
            return string.Equals(unquotedConfigured, currentExe, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Не удалось прочитать статус автозапуска из реестра HKCU.");
            return false;
        }
    }

    public static bool TrySetEnabled(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunRegistryKeyPath, writable: true);
            if (key is null)
            {
                return false;
            }

            if (enabled)
            {
                var quotedExePath = $"\"{ResolveExecutablePath()}\"";
                key.SetValue(AppValueName, quotedExePath, RegistryValueKind.String);
                Log.Information("Автозапуск с Windows включён: {Command}.", quotedExePath);
            }
            else
            {
                key.DeleteValue(AppValueName, throwOnMissingValue: false);
                Log.Information("Автозапуск с Windows отключён.");
            }

            return true;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Не удалось изменить параметр автозапуска в реестре HKCU.");
            return false;
        }
    }

    private static string ResolveExecutablePath()
    {
        var processPath = Environment.ProcessPath;
        return !string.IsNullOrWhiteSpace(processPath)
            ? Path.GetFullPath(processPath)
            : Path.GetFullPath(Application.ExecutablePath);
    }
}
