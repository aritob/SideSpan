using System.Runtime.InteropServices;

namespace SideSpan.Host.Services;

/// <summary>
/// Creates and removes Windows .lnk shortcuts via native COM IShellLinkW / IPersistFile
/// (zero external PowerShell / WScript.Shell spawn).
/// </summary>
public static class ShortcutHelper
{
    public static string StartMenuShortcutPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "SideSpan.lnk");

    public static string DesktopShortcutPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "SideSpan.lnk");

    public static (bool Ok, string Message) CreateStartMenuShortcut(bool isolated = false)
        => CreateShortcut(StartMenuShortcutPath, "开始菜单", isolated);

    public static (bool Ok, string Message) CreateDesktopShortcut(bool isolated = false)
        => CreateShortcut(DesktopShortcutPath, "桌面", isolated);

    public static void RemoveAllShortcuts()
    {
        TryDelete(StartMenuShortcutPath);
        TryDelete(DesktopShortcutPath);
    }

    private static (bool Ok, string Message) CreateShortcut(string lnkPath, string label, bool isolated)
    {
        if (isolated)
            return (true, $"隔离预览模式：将在{label}创建 SideSpan.lnk。");

        try
        {
            string targetExe = AppLayout.LauncherExePath;
            string workDir = AppLayout.AppRoot;
            string? dir = Path.GetDirectoryName(lnkPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var link = (IShellLinkW)new ShellLinkCoClass();
            link.SetPath(targetExe);
            link.SetWorkingDirectory(workDir);
            link.SetDescription("通过网线，使 Mac 成为 Windows 的低延迟拓展屏");
            link.SetIconLocation(targetExe, 0);

            var file = (IPersistFile)link;
            file.Save(lnkPath, true);
            return (true, $"已在{label}创建或刷新 SideSpan 快捷方式。");
        }
        catch (Exception ex)
        {
            return (false, $"创建{label}快捷方式失败：{ex.Message}");
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    [ComImport]
    [Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLinkCoClass { }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszFile, int cchMaxPath, nint pfd, uint fFlags);
        void GetIDList(out nint ppidl);
        void SetIDList(nint pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszName, int cchMaxName);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszDir, int cchMaxPath);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszArgs, int cchMaxPath);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out short pwHotkey);
        void SetHotkey(short wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszIconPath, int cchIconPath, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
        void Resolve(nint hwnd, uint fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("0000010b-0000-0000-C000-000000000046")]
    private interface IPersistFile
    {
        void GetClassID(out Guid pClassID);
        [PreserveSig] int IsDirty();
        void Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);
        void Save([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, [MarshalAs(UnmanagedType.Bool)] bool fRemember);
        void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string pszFileName);
        void GetCurFile([Out, MarshalAs(UnmanagedType.LPWStr)] out string ppszFileName);
    }
}
