using Microsoft.Win32;

namespace ComicOrganizer.Avalonia.Services;

/// <summary>
/// Windows 開機自動啟動管理（操作目前使用者機碼 <c>HKCU\Software\Microsoft\Windows\CurrentVersion\Run</c>，免管理員權限）。
/// </summary>
public sealed class WindowsStartupService
{
    public const string DefaultRunRegistrySubKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string DefaultValueName = "ComicOrganizer";
    public const string TrayStartupArg = "--tray";

    private readonly string _registrySubKey;
    private readonly string _valueName;

    public WindowsStartupService(
        string registrySubKey = DefaultRunRegistrySubKey,
        string valueName = DefaultValueName)
    {
        _registrySubKey = string.IsNullOrWhiteSpace(registrySubKey) ? DefaultRunRegistrySubKey : registrySubKey;
        _valueName = string.IsNullOrWhiteSpace(valueName) ? DefaultValueName : valueName;
    }

    /// <summary>組裝寫入 Windows Run 機碼的標準開機命令（含雙引號與 --tray 參數）。</summary>
    public static string BuildStartupCommand(string executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            throw new ArgumentException("Executable path cannot be empty.", nameof(executablePath));
        }

        string trimmed = executablePath.Trim().Trim('"');
        return $"\"{trimmed}\" {TrayStartupArg}";
    }

    public static string? ResolveCurrentExecutablePath()
    {
        string? processPath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(processPath)
            && !string.Equals(Path.GetFileNameWithoutExtension(processPath), "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            return processPath;
        }

        string candidate = Path.Combine(AppContext.BaseDirectory, "ComicOrganizer.Avalonia.exe");
        return File.Exists(candidate) ? candidate : processPath;
    }

    public bool IsEnabled()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(_registrySubKey, writable: false);
            var raw = key?.GetValue(_valueName) as string;
            return !string.IsNullOrWhiteSpace(raw);
        }
        catch
        {
            return false;
        }
    }

    public bool TrySetEnabled(bool enabled, string? executablePathOverride, out string? errorMessage)
    {
        errorMessage = null;
        if (!OperatingSystem.IsWindows())
        {
            errorMessage = "開機自動啟動僅支援 Windows 作業系統。";
            return false;
        }

        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(_registrySubKey, writable: true);
            if (key == null)
            {
                errorMessage = "無法存取 Windows 使用者啟動機碼。";
                return false;
            }

            if (enabled)
            {
                string? exePath = !string.IsNullOrWhiteSpace(executablePathOverride)
                    ? executablePathOverride
                    : ResolveCurrentExecutablePath();
                if (string.IsNullOrWhiteSpace(exePath))
                {
                    errorMessage = "找不到主程式執行檔路徑，無法設定開機自動啟動。";
                    return false;
                }

                key.SetValue(_valueName, BuildStartupCommand(exePath), RegistryValueKind.String);
            }
            else
            {
                if (key.GetValue(_valueName) != null)
                {
                    key.DeleteValue(_valueName, throwOnMissingValue: false);
                }
            }

            return true;
        }
        catch (Exception ex)
        {
            errorMessage = $"更新 Windows 開機啟動設定失敗：{ex.Message}";
            return false;
        }
    }
}
