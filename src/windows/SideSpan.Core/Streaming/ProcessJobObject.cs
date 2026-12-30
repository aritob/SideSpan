using System.Diagnostics;
using System.Runtime.InteropServices;
using SideSpan.Core.Storage;

namespace SideSpan.Core.Streaming;

/// <summary>
/// Windows Job Object configured with JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE.
/// Ensures orphaned private Sunshine processes are immediately terminated by the kernel
/// if SideSpan.Host crashes or is forcefully terminated.
/// </summary>
public sealed class ProcessJobObject : IDisposable
{
    private const uint JobObjectLimitKillOnJobClose = 0x00002000;
    private const int JobObjectExtendedLimitInformation = 9;
    private const uint ProcessQueryLimitedInformation = 0x1000;

    private nint _jobHandle;
    private bool _disposed;

    public ProcessJobObject(string? name = null)
    {
        _jobHandle = CreateJobObjectW(nint.Zero, name);
        if (_jobHandle == nint.Zero)
            throw new InvalidOperationException($"CreateJobObjectW failed: Win32={Marshal.GetLastWin32Error()}");

        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
        info.BasicLimitInformation.LimitFlags = JobObjectLimitKillOnJobClose;

        int size = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
        nint ptr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(info, ptr, false);
            if (!SetInformationJobObject(_jobHandle, JobObjectExtendedLimitInformation, ptr, (uint)size))
            {
                int err = Marshal.GetLastWin32Error();
                CloseHandle(_jobHandle);
                _jobHandle = nint.Zero;
                throw new InvalidOperationException($"SetInformationJobObject failed: Win32={err}");
            }
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    public bool IsValid => _jobHandle != nint.Zero && !_disposed;

    public bool TryAssignProcess(Process process, out int win32Error)
    {
        ArgumentNullException.ThrowIfNull(process);
        if (!IsValid)
        {
            win32Error = -1;
            return false;
        }

        if (AssignProcessToJobObject(_jobHandle, process.Handle))
        {
            win32Error = 0;
            return true;
        }

        win32Error = Marshal.GetLastWin32Error();
        return false;
    }

    /// <summary>
    /// Safely queries the full image path of a running process via QueryFullProcessImageNameW.
    /// </summary>
    public static string? TryGetProcessImagePath(int pid)
    {
        if (pid <= 0) return null;
        nint hProc = OpenProcess(ProcessQueryLimitedInformation, false, (uint)pid);
        if (hProc == nint.Zero) return null;
        try
        {
            int cap = 1024;
            char[] buf = new char[cap];
            uint size = (uint)cap;
            if (!QueryFullProcessImageNameW(hProc, 0, buf, ref size))
                return null;
            return new string(buf, 0, (int)size);
        }
        finally
        {
            CloseHandle(hProc);
        }
    }

    /// <summary>
    /// Terminates a recorded private Sunshine process ONLY when both its normalized full executable path
    /// and optional start time match (never kills a user's default Sunshine instance).
    /// </summary>
    public static bool TryTerminateMatchingProcess(
        int pid,
        string? expectedFullPath,
        DateTimeOffset? expectedStartTimeUtc,
        DiagnosticLogger? logger = null)
    {
        if (pid <= 0 || string.IsNullOrWhiteSpace(expectedFullPath))
            return false;

        try
        {
            string? actualPath = TryGetProcessImagePath(pid);
            if (string.IsNullOrWhiteSpace(actualPath))
                return false;

            string normExpected = Path.GetFullPath(expectedFullPath);
            string normActual = Path.GetFullPath(actualPath);
            if (!string.Equals(normExpected, normActual, StringComparison.OrdinalIgnoreCase))
            {
                logger?.Warn("ProcessGuard", $"Refusing to kill PID {pid}: path mismatch (actual='{normActual}', expected='{normExpected}').");
                return false;
            }

            using var proc = Process.GetProcessById(pid);
            if (proc.HasExited)
                return false;

            if (expectedStartTimeUtc.HasValue)
            {
                DateTimeOffset actualStart = new DateTimeOffset(proc.StartTime.ToUniversalTime(), TimeSpan.Zero);
                var delta = (actualStart - expectedStartTimeUtc.Value.ToUniversalTime()).Duration();
                if (delta > TimeSpan.FromSeconds(3))
                {
                    logger?.Warn("ProcessGuard", $"Refusing to kill PID {pid}: start time mismatch (delta={delta.TotalSeconds:F1}s).");
                    return false;
                }
            }

            proc.Kill(entireProcessTree: true);
            proc.WaitForExit(2000);
            logger?.Info("ProcessGuard", $"Terminated verified orphaned private Sunshine PID={pid} ({normActual}).");
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (Exception ex)
        {
            logger?.Warn("ProcessGuard", $"Failed inspecting/killing orphaned PID {pid}: {ex.Message}");
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_jobHandle != nint.Zero)
        {
            CloseHandle(_jobHandle);
            _jobHandle = nint.Zero;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateJobObjectW(nint lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(nint hJob, int jobObjectInfoClass, nint lpJobObjectInfo, uint cbJobObjectInfoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(nint hJob, nint hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(nint hProcess, uint dwFlags, [Out] char[] lpExeName, ref uint lpdwSize);
}
