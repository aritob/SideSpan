namespace SideSpan.Host.Services;

/// <summary>
/// Resolves SideSpan's install/portable layout ({AppRoot}\SideSpan.exe + runtime\host\, runtime\sunshine\, runtime\mac\)
/// while remaining compatible with direct development runs from bin\Release\.
/// </summary>
public static class AppLayout
{
    public static string HostDirectory => AppContext.BaseDirectory;

    public static string AppRoot
    {
        get
        {
            string baseDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppContext.BaseDirectory));
            try
            {
                var di = new DirectoryInfo(baseDir);
                if (di.Parent != null &&
                    di.Parent.Parent != null &&
                    string.Equals(di.Name, "host", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(di.Parent.Name, "runtime", StringComparison.OrdinalIgnoreCase))
                {
                    return di.Parent.Parent.FullName;
                }

                string parent2 = Path.GetFullPath(Path.Combine(baseDir, "..", ".."));
                if (File.Exists(Path.Combine(parent2, "SideSpan.exe")) ||
                    Directory.Exists(Path.Combine(parent2, "runtime", "sunshine")))
                {
                    return parent2;
                }
            }
            catch { }
            return baseDir;
        }
    }

    public static string LauncherExePath
    {
        get
        {
            string rootLauncher = Path.Combine(AppRoot, "SideSpan.exe");
            if (File.Exists(rootLauncher))
                return rootLauncher;
            return Environment.ProcessPath ?? Path.Combine(HostDirectory, "SideSpan.Host.exe");
        }
    }

    public static string? UninstallerExePath
    {
        get
        {
            string candidate = Path.Combine(AppRoot, "unins000.exe");
            return File.Exists(candidate) ? candidate : null;
        }
    }

    public static bool IsInstalledEdition => UninstallerExePath != null;

    public static string? FindBundledMacDmgPath()
    {
        // 1. Packaged layout: {AppRoot}\runtime\mac\SideSpan-*-x86_64.dmg
        string bundledDir = Path.Combine(AppRoot, "runtime", "mac");
        string? found = PickNewestDmg(bundledDir);
        if (found != null) return found;

        // 2. Fallback: {HostDirectory}\runtime\mac\
        string hostMacDir = Path.Combine(HostDirectory, "runtime", "mac");
        found = PickNewestDmg(hostMacDir);
        if (found != null) return found;

        // 3. Development run fallback: walk upward looking for dist\SideSpan-*-x86_64.dmg
        try
        {
            var cur = new DirectoryInfo(AppRoot);
            for (int i = 0; i < 6 && cur != null; i++, cur = cur.Parent)
            {
                string distDir = Path.Combine(cur.FullName, "dist");
                found = PickNewestDmg(distDir);
                if (found != null) return found;
            }
        }
        catch { }

        return null;
    }

    private static string? PickNewestDmg(string directory)
    {
        if (!Directory.Exists(directory)) return null;
        try
        {
            return Directory.GetFiles(directory, "SideSpan-*-x86_64.dmg")
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }
}
