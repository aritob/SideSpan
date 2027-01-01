using System.Diagnostics;
using SideSpan.Core.Storage;

namespace SideSpan.Core.Streaming;

public interface IStreamHostController : IDisposable
{
    bool IsRunning { get; }
    bool StartedWithoutVdd { get; }
    int? ProcessId { get; }
    int BasePort { get; }
    int HttpsPort { get; }
    int WebUiPort { get; }
    string SunshineLogPath { get; }
    long CurrentLaunchLogOffset { get; }
    string? CurrentExePath { get; }
    DateTimeOffset? CurrentStartTimeUtc { get; }
    event EventHandler<int?>? UnexpectedExit;
    Task EnsureStartedForPairingAsync(CancellationToken ct = default);
    Task EnsureStartedForActiveVddAsync(string? outputName, CancellationToken ct = default);
    Task StopAsync(bool graceful = true, CancellationToken ct = default);
}

/// <summary>
/// Manages the lifecycle of the isolated private Sunshine instance.
/// - Attaches spawned private sunshine.exe to a Windows Job Object (JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE, P1-08)
/// - Snapshots log byte offset before each launch so output GUID verification reads ONLY this launch's log slice (P0-01)
/// - Sets WorkingDirectory to sunshine.exe's folder (required for HLSL shader compilation)
/// - Initializes DPAPI-backed credentials via POST /api/password (NEVER --creds)
/// - Raises UnexpectedExit immediately when Process.Exited fires unexpectedly.
/// </summary>
public sealed class StreamHostController : IStreamHostController
{
    private readonly AppPaths _paths;
    private readonly CredentialStore _credentialStore;
    private readonly SunshineHostSettings _settings;
    private readonly string? _explicitExePath;
    private readonly DiagnosticLogger? _logger;
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);

    private Process? _process;
    private ProcessJobObject? _jobObject;
    private bool _stoppingIntentionally;
    private bool _startedWithoutVdd;
    private string? _activeOutputName;
    private long _currentLaunchLogOffset;
    private string? _currentExePath;
    private DateTimeOffset? _currentStartTimeUtc;
    private bool _disposed;
    private string? _detectedEncoderCache;
    private bool _encoderDetectionAttempted;

    public StreamHostController(
        AppPaths paths,
        CredentialStore credentialStore,
        SunshineHostSettings? settings = null,
        string? explicitExePath = null,
        DiagnosticLogger? logger = null)
    {
        _paths = paths;
        _credentialStore = credentialStore;
        _settings = settings ?? new SunshineHostSettings();
        _explicitExePath = explicitExePath;
        _logger = logger;
    }

    public bool IsRunning => _process is { HasExited: false };
    public bool StartedWithoutVdd => IsRunning && _startedWithoutVdd;
    public int? ProcessId => IsRunning ? _process?.Id : null;
    public int BasePort => _settings.BasePort;
    public int HttpsPort => SunshineConfigBuilder.GetHttpsPort(_settings.BasePort);
    public int WebUiPort => SunshineConfigBuilder.GetWebUiPort(_settings.BasePort);
    public string SunshineLogPath => _paths.SunshineLogPath;
    public long CurrentLaunchLogOffset => Interlocked.Read(ref _currentLaunchLogOffset);
    public string? CurrentExePath => _currentExePath;
    public DateTimeOffset? CurrentStartTimeUtc => _currentStartTimeUtc;

    public event EventHandler<int?>? UnexpectedExit;

    /// <summary>
    /// Ensures private Sunshine is reachable on the Web API &amp; HTTP pair ports for first-time PIN pairing.
    /// Marks StartedWithoutVdd=true so a subsequent EnsureStartedForActiveVddAsync restarts it bound to the active VDD.
    /// </summary>
    public async Task EnsureStartedForPairingAsync(CancellationToken ct = default)
    {
        await _lifecycleLock.WaitAsync(ct);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (IsRunning)
                return;

            await StartProcessLockedAsync(outputName: _settings.OutputName, hasActiveVdd: false, ct);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task EnsureStartedForActiveVddAsync(string? outputName, CancellationToken ct = default)
    {
        await _lifecycleLock.WaitAsync(ct);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            bool outputChanged = !string.Equals(_activeOutputName ?? "", outputName ?? "", StringComparison.OrdinalIgnoreCase);
            bool needRestart = IsRunning && (_startedWithoutVdd || outputChanged);

            if (needRestart)
            {
                _logger?.Info("StreamHost", $"Restarting private Sunshine to bind active VDD (prevWithoutVdd={_startedWithoutVdd}, prevOut={_activeOutputName ?? "none"}, newOut={outputName ?? "none"}).");
                await StopProcessLockedAsync(graceful: false, ct);
            }

            if (IsRunning)
            {
                _logger?.Debug("StreamHost", $"Private Sunshine already running for active VDD (pid={_process!.Id}, output={_activeOutputName ?? "none"}).");
                return;
            }

            await StartProcessLockedAsync(outputName, hasActiveVdd: true, ct);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private async Task StartProcessLockedAsync(string? outputName, bool hasActiveVdd, CancellationToken ct)
    {
        string exePath = SunshineExecutableLocator.FindExecutable(_explicitExePath)
            ?? throw new FileNotFoundException("Could not locate sunshine.exe. Bundle it under runtime\\sunshine\\ or install Sunshine.");
        string fullExePath = Path.GetFullPath(exePath);

        string? preferredEncoder = _settings.Encoder;
        if (hasActiveVdd && string.IsNullOrWhiteSpace(preferredEncoder))
            preferredEncoder = DetectPreferredEncoderOnce(fullExePath);

        var effectiveSettings = _settings with
        {
            OutputName = string.IsNullOrWhiteSpace(outputName) ? null : outputName.Trim(),
            Encoder = preferredEncoder
        };
        SunshineConfigBuilder.WriteIsolatedConfigFiles(_paths, effectiveSettings);

        var creds = _credentialStore.GetOrCreate();
        string workDir = Path.GetDirectoryName(fullExePath) ?? AppContext.BaseDirectory;

        // P0-01: Rotate prior sunshine-private.log so this launch starts cleanly from byte 0.
        // Sunshine truncates & rewrites its log on startup, so byte-offset comparison alone can miss
        // lines 24-34 if the new log grows past the previous file's length.
        long preLaunchOffset = PrepareFreshLaunchLog(_paths.SunshineLogPath);
        Interlocked.Exchange(ref _currentLaunchLogOffset, preLaunchOffset);

        var psi = new ProcessStartInfo
        {
            FileName = fullExePath,
            Arguments = $"\"{_paths.SunshineConfigPath}\"",
            WorkingDirectory = workDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = false,
            RedirectStandardError = false
        };

        _stoppingIntentionally = false;
        var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        proc.Exited += OnProcessExited;

        if (!proc.Start())
            throw new InvalidOperationException("Failed to start private Sunshine process.");

        // P1-08: Assign to kill-on-close Job Object immediately after spawn.
        TryAttachToJobObject(proc);

        DateTimeOffset startUtc;
        try { startUtc = new DateTimeOffset(proc.StartTime.ToUniversalTime(), TimeSpan.Zero); }
        catch { startUtc = DateTimeOffset.UtcNow; }

        _process = proc;
        _startedWithoutVdd = !hasActiveVdd;
        _activeOutputName = effectiveSettings.OutputName;
        _currentExePath = fullExePath;
        _currentStartTimeUtc = startUtc;
        _logger?.Info("StreamHost", $"Started private Sunshine pid={proc.Id} basePort={BasePort} webUi={WebUiPort} addrFamily={effectiveSettings.AddressFamily} hasActiveVdd={hasActiveVdd} output={_activeOutputName ?? "discover"} logOffset={preLaunchOffset}");

        using var api = new SunshineApiClient(WebUiPort, useHttps: true, _logger);
        bool apiReady = await WaitForApiAsync(api, TimeSpan.FromSeconds(12), ct);
        if (!apiReady)
        {
            await StopProcessLockedAsync(graceful: false, CancellationToken.None);
            throw new InvalidOperationException($"Private Sunshine API on port {WebUiPort} did not become ready within 12s.");
        }

        var authProbe = await api.ProbeAuthAsync(creds, ct);
        if (authProbe.StatusCode == 307 || authProbe.StatusCode == 302 || authProbe.ErrorKind == SunshineApiErrorKind.Unauthorized)
        {
            var initRes = await api.InitializePasswordAsync(creds, ct);
            if (!initRes.Success)
            {
                await StopProcessLockedAsync(graceful: false, CancellationToken.None);
                throw new InvalidOperationException($"POST /api/password failed (status={initRes.StatusCode}, kind={initRes.ErrorKind}).");
            }

            var verify = await api.ProbeAuthAsync(creds, ct);
            if (!verify.Success)
            {
                await StopProcessLockedAsync(graceful: false, CancellationToken.None);
                throw new InvalidOperationException($"Private Sunshine post-init auth verify failed (status={verify.StatusCode}, kind={verify.ErrorKind}).");
            }
        }
        else if (!authProbe.Success)
        {
            await StopProcessLockedAsync(graceful: false, CancellationToken.None);
            throw new InvalidOperationException($"Private Sunshine auth probe failed (status={authProbe.StatusCode}, kind={authProbe.ErrorKind}).");
        }
    }

    private long PrepareFreshLaunchLog(string logPath)
    {
        try
        {
            string? dir = Path.GetDirectoryName(logPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            if (File.Exists(logPath))
            {
                string prevPath = Path.Combine(Path.GetDirectoryName(logPath)!, "sunshine-private.prev.log");
                File.Move(logPath, prevPath, overwrite: true);
            }
            return 0;
        }
        catch (IOException ex)
        {
            _logger?.Warn("StreamHost", $"Could not rotate previous Sunshine log before launch ({ex.Message}); attempting truncate.");
            try
            {
                using var fs = new FileStream(logPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
                fs.SetLength(0);
                return 0;
            }
            catch (IOException)
            {
                return SunshineOutputResolver.GetCurrentFileLength(logPath);
            }
        }
    }

    private void TryAttachToJobObject(Process proc)
    {
        try
        {
            _jobObject ??= new ProcessJobObject();
            if (!_jobObject.TryAssignProcess(proc, out int err))
                _logger?.Warn("StreamHost", $"AssignProcessToJobObject failed (Win32={err}); falling back to recovery marker PID guard.");
        }
        catch (Exception ex)
        {
            _logger?.Warn("StreamHost", $"Job Object initialization skipped: {ex.Message}; falling back to recovery marker PID guard.");
        }
    }

    public async Task StopAsync(bool graceful = true, CancellationToken ct = default)
    {
        await _lifecycleLock.WaitAsync(ct);
        try
        {
            await StopProcessLockedAsync(graceful, ct);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private async Task StopProcessLockedAsync(bool graceful, CancellationToken ct)
    {
        var proc = _process;
        if (proc == null)
            return;

        _stoppingIntentionally = true;
        try
        {
            if (!proc.HasExited)
            {
                if (graceful)
                {
                    try
                    {
                        var creds = _credentialStore.TryLoad();
                        if (creds != null)
                        {
                            using var api = new SunshineApiClient(WebUiPort, useHttps: true, _logger);
                            using var closeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                            closeCts.CancelAfter(TimeSpan.FromSeconds(2));
                            _ = await api.CloseActiveAppAsync(creds, closeCts.Token);
                        }
                    }
                    catch { /* proceed to process termination */ }
                }

                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                    using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    waitCts.CancelAfter(TimeSpan.FromSeconds(3));
                    try { await proc.WaitForExitAsync(waitCts.Token); } catch { }
                }
            }
            if (!proc.HasExited) throw new IOException("Private Sunshine is still running");
            _logger?.Info("StreamHost", $"Stopped private Sunshine pid={proc.Id}.");
        }
        finally
        {
            if (proc.HasExited)
            {
                proc.Exited -= OnProcessExited;
                proc.Dispose();
                _process = null;
                _activeOutputName = null;
                _currentExePath = null;
                _currentStartTimeUtc = null;
            }
            _stoppingIntentionally = false;
        }
    }

    private void OnProcessExited(object? sender, EventArgs e)
    {
        int? pid = null;
        try { pid = (sender as Process)?.Id; } catch { }

        if (_stoppingIntentionally)
            return;

        _logger?.Warn("StreamHost", $"Private Sunshine exited unexpectedly (pid={pid?.ToString() ?? "unknown"}).");
        UnexpectedExit?.Invoke(this, pid);
    }

    private string? DetectPreferredEncoderOnce(string sunshineExePath)
    {
        if (_encoderDetectionAttempted)
            return _detectedEncoderCache;
        _encoderDetectionAttempted = true;

        try
        {
            string? root = Path.GetDirectoryName(sunshineExePath);
            string? dxgiTool = root != null ? Path.Combine(root, "tools", "dxgi-info.exe") : null;
            if (dxgiTool == null || !File.Exists(dxgiTool))
                return null;

            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = dxgiTool,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                CreateNoWindow = true
            });
            if (p == null)
                return null;

            string output = p.StandardOutput.ReadToEnd();
            p.WaitForExit(1500);
            _detectedEncoderCache = SunshineConfigBuilder.ParsePreferredEncoderFromDxgiOutput(output);
            _logger?.Info("StreamHost", $"Auto-detected encoder preference: {_detectedEncoderCache ?? "auto"}");
            return _detectedEncoderCache;
        }
        catch (Exception ex)
        {
            _logger?.Warn("StreamHost", $"DXGI encoder probe skipped: {ex.Message}");
            return null;
        }
    }

    private static async Task<bool> WaitForApiAsync(SunshineApiClient api, TimeSpan timeout, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout && !ct.IsCancellationRequested)
        {
            if (await api.IsReachableAsync(ct))
                return true;
            await Task.Delay(80, ct);
        }
        return false;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        try { StopAsync(graceful: false).GetAwaiter().GetResult(); } catch { }
        _jobObject?.Dispose();
        _jobObject = null;
        _lifecycleLock.Dispose();
    }
}
