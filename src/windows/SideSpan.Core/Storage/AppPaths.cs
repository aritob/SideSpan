namespace SideSpan.Core.Storage;

/// <summary>
/// Centralized isolated data paths under %LOCALAPPDATA%\SideSpan\ (or an injected root for tests).
/// Never points to the system default Sunshine configuration directory.
/// </summary>
public sealed class AppPaths
{
    public AppPaths(string? rootDirectory = null)
    {
        RootDirectory = string.IsNullOrWhiteSpace(rootDirectory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SideSpan")
            : Path.GetFullPath(rootDirectory);

        ConfigDirectory = Path.Combine(RootDirectory, "config");
        SunshineDirectory = Path.Combine(RootDirectory, "sunshine");
        SunshineCredentialsDirectory = Path.Combine(SunshineDirectory, "credentials");
        LogsDirectory = Path.Combine(RootDirectory, "logs");
        StateDirectory = Path.Combine(RootDirectory, "state");

        CredentialsFilePath = Path.Combine(ConfigDirectory, "credentials.dpapi.json");
        SettingsFilePath = Path.Combine(ConfigDirectory, "settings.json");
        RecoveryMarkerPath = Path.Combine(StateDirectory, "recovery-marker.json");
        SunshineConfigPath = Path.Combine(SunshineDirectory, "sunshine.conf");
        SunshineAppsPath = Path.Combine(SunshineDirectory, "apps.json");
        SunshineStatePath = Path.Combine(SunshineDirectory, "sunshine_state.json");
        SunshineCredentialsFilePath = Path.Combine(SunshineDirectory, "sunshine_creds.json");
        SunshineLogPath = Path.Combine(LogsDirectory, "sunshine-private.log");
    }

    public string RootDirectory { get; }
    public string ConfigDirectory { get; }
    public string SunshineDirectory { get; }
    public string SunshineCredentialsDirectory { get; }
    public string LogsDirectory { get; }
    public string StateDirectory { get; }

    public string CredentialsFilePath { get; }
    public string SettingsFilePath { get; }
    public string RecoveryMarkerPath { get; }
    public string SunshineConfigPath { get; }
    public string SunshineAppsPath { get; }
    public string SunshineStatePath { get; }
    public string SunshineCredentialsFilePath { get; }
    public string SunshineLogPath { get; }

    public void EnsureDirectories()
    {
        Directory.CreateDirectory(RootDirectory);
        Directory.CreateDirectory(ConfigDirectory);
        Directory.CreateDirectory(SunshineDirectory);
        Directory.CreateDirectory(SunshineCredentialsDirectory);
        Directory.CreateDirectory(LogsDirectory);
        Directory.CreateDirectory(StateDirectory);
    }
}
