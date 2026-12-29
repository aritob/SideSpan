using Microsoft.Win32;

namespace SideSpan.Core.Storage;

/// <summary>
/// Manages per-user Run-key auto-start safely with proper executable quoting (prevents trailing backslash escape bugs).
/// Supports injecting a custom HKCU subkey path for isolated unit testing.
/// </summary>
public sealed class StartupRegistryHelper
{
    public const string DefaultRunSubKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string DefaultValueName = "SideSpan";

    private readonly string _subKeyPath;
    private readonly string _valueName;

    public StartupRegistryHelper(string subKeyPath = DefaultRunSubKey, string valueName = DefaultValueName)
    {
        _subKeyPath = subKeyPath;
        _valueName = valueName;
    }

    public static string FormatQuotedCommand(string executablePath, string? arguments = null)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
            throw new ArgumentException("Executable path cannot be empty.", nameof(executablePath));

        string trimmed = executablePath.Trim();
        // Strip surrounding quotes if caller passed them, then normalize trailing backslashes so closing quote isn't escaped
        if (trimmed.Length >= 2 && trimmed.StartsWith('"') && trimmed.EndsWith('"'))
            trimmed = trimmed[1..^1];

        string fullPath = Path.GetFullPath(trimmed).TrimEnd('\\');
        // Safety guard against root drive edge case (e.g. C:) or embedded quotes
        fullPath = fullPath.Replace("\"", "");
        string quoted = $"\"{fullPath}\"";
        return string.IsNullOrWhiteSpace(arguments) ? quoted : $"{quoted} {arguments.Trim()}";
    }

    public bool IsEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(_subKeyPath, writable: false);
        return key?.GetValue(_valueName) is string val && !string.IsNullOrWhiteSpace(val);
    }

    public string? GetCommand()
    {
        using var key = Registry.CurrentUser.OpenSubKey(_subKeyPath, writable: false);
        return key?.GetValue(_valueName) as string;
    }

    public void SetEnabled(bool enabled, string executablePath, string? arguments = "--minimized")
    {
        using var key = Registry.CurrentUser.CreateSubKey(_subKeyPath, writable: true);
        if (enabled)
            key.SetValue(_valueName, FormatQuotedCommand(executablePath, arguments), RegistryValueKind.String);
        else
            key.DeleteValue(_valueName, throwOnMissingValue: false);
    }
}
