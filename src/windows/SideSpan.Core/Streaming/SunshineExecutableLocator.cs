namespace SideSpan.Core.Streaming;

/// <summary>
/// Locates the Sunshine executable in deterministic order:
/// 1) Explicit override / SIDESPAN_SUNSHINE_EXE env var
/// 2) Bundled app-relative runtime\sunshine\sunshine.exe
/// 3) Standard per-user or machine-wide installed paths
/// </summary>
public static class SunshineExecutableLocator
{
    public static string? FindExecutable(string? explicitPath = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath) && File.Exists(explicitPath))
            return Path.GetFullPath(explicitPath);

        string? envPath = Environment.GetEnvironmentVariable("SIDESPAN_SUNSHINE_EXE");
        if (!string.IsNullOrWhiteSpace(envPath) && File.Exists(envPath))
            return Path.GetFullPath(envPath);

        string baseDir = AppContext.BaseDirectory;
        var candidates = new[]
        {
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "runtime", "sunshine", "sunshine.exe")),
            Path.Combine(baseDir, "runtime", "sunshine", "sunshine.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Sunshine", "sunshine.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Sunshine", "sunshine.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Sunshine", "sunshine.exe"),
        };

        return candidates.FirstOrDefault(File.Exists);
    }
}
