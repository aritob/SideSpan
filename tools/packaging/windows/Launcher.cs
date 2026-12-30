using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

[assembly: AssemblyTitle("SideSpan")]
[assembly: AssemblyProduct("SideSpan")]
[assembly: AssemblyDescription("通过网线，使 Mac 成为 Windows 的低延迟拓展屏")]
[assembly: AssemblyCompany("SideSpan Contributors")]
// AssemblyVersion / AssemblyFileVersion are injected at build time via LauncherVersion.g.cs from root VERSION.

internal static class Launcher
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            string exeDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location)
                            ?? AppDomain.CurrentDomain.BaseDirectory;
            string hostExe = Path.Combine(exeDir, "runtime", "host", "SideSpan.Host.exe");

            if (!File.Exists(hostExe))
            {
                MessageBoxW(
                    IntPtr.Zero,
                    "未找到主程序组件：\n" + hostExe + "\n\n请确认已完整解压或重新安装 SideSpan。",
                    "SideSpan 启动失败",
                    0x00000010); // MB_ICONERROR
                return 2;
            }

            string argLine = BuildArgumentString(args);
            bool waitForExit = ShouldWait(args);

            var psi = new ProcessStartInfo
            {
                FileName = hostExe,
                Arguments = argLine,
                WorkingDirectory = Path.GetDirectoryName(hostExe) ?? exeDir,
                UseShellExecute = false,
                CreateNoWindow = false
            };

            using (var proc = Process.Start(psi))
            {
                if (proc == null)
                    return 3;

                if (waitForExit)
                {
                    proc.WaitForExit();
                    return proc.ExitCode;
                }
            }
            return 0;
        }
        catch (Exception ex)
        {
            MessageBoxW(
                IntPtr.Zero,
                "启动 SideSpan 时发生异常：\n" + ex.Message,
                "SideSpan 启动失败",
                0x00000010);
            return 1;
        }
    }

    private static bool ShouldWait(string[] args)
    {
        if (args == null) return false;
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (string.Equals(a, "--recover-only", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(a, "--self-test", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(a, "--render-preview", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(a, "--preview-capture", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static string BuildArgumentString(string[] args)
    {
        if (args == null || args.Length == 0) return string.Empty;
        var sb = new StringBuilder();
        for (int i = 0; i < args.Length; i++)
        {
            if (i > 0) sb.Append(' ');
            sb.Append(QuoteArgument(args[i]));
        }
        return sb.ToString();
    }

    private static string QuoteArgument(string arg)
    {
        if (arg == null) return "\"\"";
        if (arg.Length > 0 && arg.IndexOfAny(new[] { ' ', '\t', '\n', '\v', '"' }) < 0)
            return arg;

        var sb = new StringBuilder();
        sb.Append('"');
        int backslashes = 0;
        for (int i = 0; i < arg.Length; i++)
        {
            char c = arg[i];
            if (c == '\\')
            {
                backslashes++;
            }
            else if (c == '"')
            {
                sb.Append('\\', backslashes * 2 + 1);
                sb.Append('"');
                backslashes = 0;
            }
            else
            {
                if (backslashes > 0)
                {
                    sb.Append('\\', backslashes);
                    backslashes = 0;
                }
                sb.Append(c);
            }
        }
        if (backslashes > 0)
            sb.Append('\\', backslashes * 2);
        sb.Append('"');
        return sb.ToString();
    }
}
