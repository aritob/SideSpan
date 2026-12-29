using SideSpan.Core.Display;
using SideSpan.Core.Network;
using SideSpan.Core.Storage;
using SideSpan.Core.Streaming;

namespace SideSpan.Core.Orchestration;

public enum HostState
{
    Idle,
    WaitingForMac,
    ActivatingDisplay,
    Streaming,
    Recovering,
    Faulted
}

public sealed record HostStateChangedEventArgs(HostState Previous, HostState Current, string Reason);

public sealed record CoordinatorOptions(
    string HostUuid,
    string? TargetMonitorDevicePath = null,
    string? MatchSubstring = null,
    string? SunshineOutputName = null,
    string Side = "right",
    uint Width = 2560,
    uint Height = 1600,
    uint RefreshHz = 60,
    TimeSpan? VddPollInterval = null,
    string? CachedVddMonitorPath = null,
    string? CachedVddSunshineOutputName = null,
    Action<string, string>? OnVddGuidResolved = null);

/// <summary>
/// Central orchestration state machine enforcing all 6 Phase 1 invariants:
/// 1) P0 gate: ack(vddActive:true, streamReady:true) ONLY AFTER VDD enabled + marker written + Sunshine started for active VDD.
/// 2) P0 patrol: periodic 500ms VDD liveness check -> broadcast vdd_lost x3, stop Sunshine, semantic restore, delete marker.
/// 3) P0 teardown order: stop Sunshine BEFORE deactivating VDD on bye/sleep/timeout/manual restore.
/// 4) P1 crash hook: UnexpectedExit on Sunshine immediately pushes vdd_lost("sunshine_exited") and restores display.
/// 5) P1 crash recovery: heals stale semantic recovery markers on StartAsync().
/// 6) Thread safety: serializes all lifecycle transitions with SemaphoreSlim.
/// </summary>
public sealed class SideSpanHostCoordinator : IDisposable
{
    private readonly IDisplayManager _displayManager;
    private readonly IStreamHostController _streamHost;
    private readonly IHeartbeatChannel _heartbeat;
    private readonly CoordinatorOptions _options;
    private readonly DiagnosticLogger? _logger;
    private readonly SemaphoreSlim _transitionLock = new(1, 1);
    private readonly object _stateLock = new();

    private HostState _state = HostState.Idle;
    private RecoveryMarker? _activeMarker;
    private string? _activeTargetPath;
    private string? _cachedMonitorPath;
    private string? _cachedOutputGuid;
    private long _lastHeartbeatSeq;
    private CancellationTokenSource? _patrolCts;
    private Task? _patrolTask;
    private Task? _activationTask;
    private bool _vddActive;
    private bool _streamReady;
    private bool _disposed;
    private uint _requestedWidth;
    private uint _requestedHeight;
    private uint _requestedFps;
    private int? _activeWidth;
    private int? _activeHeight;
    private int? _activeFps;

    public SideSpanHostCoordinator(
        IDisplayManager displayManager,
        IStreamHostController streamHost,
        IHeartbeatChannel heartbeat,
        CoordinatorOptions options,
        DiagnosticLogger? logger = null)
    {
        _displayManager = displayManager ?? throw new ArgumentNullException(nameof(displayManager));
        _streamHost = streamHost ?? throw new ArgumentNullException(nameof(streamHost));
        _heartbeat = heartbeat ?? throw new ArgumentNullException(nameof(heartbeat));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = logger;
        _cachedMonitorPath = options.CachedVddMonitorPath;
        _cachedOutputGuid = options.CachedVddSunshineOutputName;
        _requestedWidth = options.Width;
        _requestedHeight = options.Height;
        _requestedFps = options.RefreshHz;

        _heartbeat.HeartbeatReceived += OnHeartbeatReceivedAsync;
        _heartbeat.ByeReceived += OnByeReceivedAsync;
        _heartbeat.SleepReceived += OnSleepReceivedAsync;
        _heartbeat.HeartbeatTimedOut += OnHeartbeatTimedOutAsync;
        _streamHost.UnexpectedExit += OnSunshineUnexpectedExit;
    }

    public HostState State => _state;
    public bool IsVddActive => Volatile.Read(ref _vddActive);
    public bool IsStreamReady => Volatile.Read(ref _streamReady);
    public event EventHandler<HostStateChangedEventArgs>? StateChanged;

    public Task StartAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        // Invariant #4: heal any stale semantic marker left behind by a previous crashed run.
        var recovered = _displayManager.RecoverStaleMarkerIfAny();
        if (recovered != null)
            _logger?.Info("Coordinator", $"Startup stale recovery ok={recovered.Success} msg={recovered.Message}");

        SetState(HostState.WaitingForMac, "coordinator_started");

        _patrolCts = new CancellationTokenSource();
        var patrolCt = _patrolCts.Token;
        var interval = _options.VddPollInterval ?? TimeSpan.FromMilliseconds(500);
        _patrolTask = Task.Run(() => VddPatrolLoopAsync(interval, patrolCt), patrolCt);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        var patrolCts = _patrolCts;
        var patrolTask = _patrolTask;
        if (patrolCts != null)
        {
            await patrolCts.CancelAsync();
            if (patrolTask != null)
            {
                try { await patrolTask; } catch (OperationCanceledException) { }
            }
            patrolCts.Dispose();
            _patrolCts = null;
            _patrolTask = null;
        }

        await TeardownSessionAsync("host_stopping", broadcastVddLost: _vddActive, ct);
        SetState(HostState.Idle, "coordinator_stopped");
    }

    public Task RestorePrimaryAsync(CancellationToken ct = default)
        => TeardownSessionAsync("manual_restore", broadcastVddLost: _vddActive, ct);

    public Task EnsurePairingHostReadyAsync(CancellationToken ct = default)
        => _streamHost.EnsureStartedForPairingAsync(ct);

    /// <summary>
    /// Non-blocking heartbeat handler: NEVER stalls the UDP receive loop waiting for VDD + Sunshine cold start.
    /// Returns ack(vddActive, streamReady:false) immediately while background activation runs, preventing
    /// slow Sunshine startup (&gt;4s) from triggering our own heartbeat timeout watchdog.
    /// </summary>
    private Task<HeartbeatAckPayload?> OnHeartbeatReceivedAsync(HeartbeatMessageEvent evt)
    {
        Interlocked.Exchange(ref _lastHeartbeatSeq, evt.Packet.Seq);
        if (!evt.Packet.WantStream)
            return Task.FromResult<HeartbeatAckPayload?>(BuildAck(evt.Packet.Seq, vddActive: IsVddActive, streamReady: IsStreamReady));

        if (evt.Packet.Width.HasValue && evt.Packet.Height.HasValue)
        {
            Volatile.Write(ref _requestedWidth, (uint)evt.Packet.Width.Value);
            Volatile.Write(ref _requestedHeight, (uint)evt.Packet.Height.Value);
        }
        if (evt.Packet.Fps.HasValue)
            Volatile.Write(ref _requestedFps, (uint)evt.Packet.Fps.Value);

        if (IsVddActive && IsStreamReady && _streamHost.IsRunning && !_streamHost.StartedWithoutVdd)
            return Task.FromResult<HeartbeatAckPayload?>(BuildAck(evt.Packet.Seq, vddActive: true, streamReady: true));

        lock (_stateLock)
        {
            if (_activationTask == null || _activationTask.IsCompleted)
            {
                _activationTask = Task.Run(ActivateSessionBackgroundAsync);
            }
        }

        return Task.FromResult<HeartbeatAckPayload?>(BuildAck(evt.Packet.Seq, vddActive: IsVddActive, streamReady: false));
    }

    private async Task ActivateSessionBackgroundAsync()
    {
        await _transitionLock.WaitAsync();
        try
        {
            if (IsVddActive && IsStreamReady && _streamHost.IsRunning)
                return;

            SetState(HostState.ActivatingDisplay, "mac_requested_stream");
            Volatile.Write(ref _vddActive, false);
            Volatile.Write(ref _streamReady, false);

            uint reqW = Volatile.Read(ref _requestedWidth);
            uint reqH = Volatile.Read(ref _requestedHeight);
            uint reqFps = Volatile.Read(ref _requestedFps);
            var enableOpts = new DisplayEnableOptions(
                TargetMonitorDevicePath: _options.TargetMonitorDevicePath,
                MatchSubstring: _options.MatchSubstring,
                Side: _options.Side,
                Width: reqW > 0 ? reqW : _options.Width,
                Height: reqH > 0 ? reqH : _options.Height,
                RefreshHz: reqFps > 0 ? reqFps : _options.RefreshHz);

            var enableRes = _displayManager.EnsureVirtualDisplayActive(enableOpts);
            if (!enableRes.Success || enableRes.TargetEntry == null)
            {
                _logger?.Error("Coordinator", $"Failed to enable virtual display: {enableRes.Message}");
                SetState(HostState.Faulted, $"display_enable_failed:{enableRes.ValidateCode}/{enableRes.ApplyCode}");
                return;
            }

            _activeTargetPath = enableRes.TargetEntry.MonitorDevicePath;
            _activeWidth = (int)enableRes.TargetEntry.Width;
            _activeHeight = (int)enableRes.TargetEntry.Height;
            _activeFps = enableRes.TargetEntry.RefreshHz > 0 ? (int)Math.Round(enableRes.TargetEntry.RefreshHz) : (int)enableOpts.RefreshHz;
            Volatile.Write(ref _vddActive, true);

            // Persist semantic crash recovery marker (ZERO raw AdapterLuid bytes!)
            var marker = _displayManager.CreateMarkerForTarget(enableRes.TargetEntry, sunshineManaged: true, sunshinePid: null);
            _displayManager.WriteRecoveryMarker(marker);
            _activeMarker = marker;

            // Prefer explicit override -> persisted cache matching MonitorDevicePath -> log JSON lookup -> GDI fallback
            string? cachedMatch = null;
            if (!string.IsNullOrWhiteSpace(_cachedMonitorPath)
                && string.Equals(_cachedMonitorPath, enableRes.TargetEntry.MonitorDevicePath, StringComparison.OrdinalIgnoreCase)
                && SunshineOutputResolver.IsGuidDeviceId(_cachedOutputGuid))
            {
                cachedMatch = _cachedOutputGuid;
            }

            string? resolvedOutput = SunshineOutputResolver.ResolveForActiveVirtualDisplay(
                enableRes.TargetEntry,
                _streamHost.SunshineLogPath,
                _options.SunshineOutputName ?? cachedMatch);
            await _streamHost.EnsureStartedForActiveVddAsync(resolvedOutput);
            if (!_streamHost.IsRunning)
            {
                _logger?.Error("Coordinator", "Private Sunshine did not stay running after activation; rolling back VDD.");
                await TeardownUnlockedAsync("sunshine_start_failed", broadcastVddLost: false, CancellationToken.None);
                SetState(HostState.Faulted, "sunshine_start_failed");
                return;
            }

            // Sunshine 2026+ requires the display's {GUID} device_id; GDI names like \\.\DISPLAY19
            // silently fall back to the primary monitor. If no explicit override was set, verify
            // against Sunshine's freshly logged device_id JSON and rebind once if needed.
            if (string.IsNullOrWhiteSpace(_options.SunshineOutputName))
            {
                string? freshGuid = await WaitForSunshineGuidAsync(
                    enableRes.TargetEntry.SourceGdiName,
                    _streamHost.SunshineLogPath,
                    TimeSpan.FromSeconds(2));
                if (SunshineOutputResolver.IsGuidDeviceId(freshGuid))
                {
                    if (!string.Equals(freshGuid, _cachedOutputGuid, StringComparison.OrdinalIgnoreCase) ||
                        !string.Equals(enableRes.TargetEntry.MonitorDevicePath, _cachedMonitorPath, StringComparison.OrdinalIgnoreCase))
                    {
                        _cachedMonitorPath = enableRes.TargetEntry.MonitorDevicePath;
                        _cachedOutputGuid = freshGuid;
                        _options.OnVddGuidResolved?.Invoke(enableRes.TargetEntry.MonitorDevicePath, freshGuid!);
                    }

                    if (!string.Equals(freshGuid, resolvedOutput, StringComparison.OrdinalIgnoreCase))
                    {
                        _logger?.Info("Coordinator", $"Rebinding private Sunshine output_name {resolvedOutput ?? "auto"} -> {freshGuid} ({enableRes.TargetEntry.SourceGdiName}).");
                        await _streamHost.EnsureStartedForActiveVddAsync(freshGuid);
                        if (!_streamHost.IsRunning)
                        {
                            _logger?.Error("Coordinator", "Private Sunshine did not stay running after GUID rebind; rolling back VDD.");
                            await TeardownUnlockedAsync("sunshine_rebind_failed", broadcastVddLost: false, CancellationToken.None);
                            SetState(HostState.Faulted, "sunshine_rebind_failed");
                            return;
                        }
                    }
                }
            }

            marker = marker with { SunshinePid = _streamHost.ProcessId };
            _displayManager.WriteRecoveryMarker(marker);
            _activeMarker = marker;

            Volatile.Write(ref _streamReady, true);
            SetState(HostState.Streaming, "vdd_and_sunshine_ready");

            // Push ready ack immediately instead of making Mac wait up to 1s for the next heartbeat tick
            await _heartbeat.PushAckToActivePeerAsync(
                BuildAck(Interlocked.Read(ref _lastHeartbeatSeq), vddActive: true, streamReady: true));
        }
        catch (Exception ex)
        {
            _logger?.Error("Coordinator", "Activation failed; rolling back VDD if active.", ex);
            if (IsVddActive || _activeMarker != null || _streamHost.IsRunning)
            {
                try { await TeardownUnlockedAsync("activation_failed", broadcastVddLost: false, CancellationToken.None); }
                catch (Exception rbEx) { _logger?.Error("Coordinator", "Rollback during activation failure failed", rbEx); }
            }
            Volatile.Write(ref _vddActive, false);
            Volatile.Write(ref _streamReady, false);
            SetState(HostState.Faulted, $"activation_exception:{ex.GetType().Name}");
        }
        finally
        {
            _transitionLock.Release();
        }
    }

    private static async Task<string?> WaitForSunshineGuidAsync(string gdiName, string? logPath, TimeSpan timeout)
    {
        if (string.IsNullOrWhiteSpace(logPath) || string.IsNullOrWhiteSpace(gdiName))
            return null;

        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            string? guid = SunshineOutputResolver.TryResolveGuidFromLog(logPath, gdiName);
            if (SunshineOutputResolver.IsGuidDeviceId(guid))
                return guid;
            if (DateTime.UtcNow >= deadline)
                return null;
            await Task.Delay(100);
        }
    }

    private Task OnByeReceivedAsync(HeartbeatMessageEvent evt)
        => TeardownSessionAsync("mac_bye", broadcastVddLost: false, CancellationToken.None);

    private Task OnSleepReceivedAsync(HeartbeatMessageEvent evt)
        => TeardownSessionAsync("mac_sleep", broadcastVddLost: false, CancellationToken.None);

    private Task OnHeartbeatTimedOutAsync(TimeSpan elapsed)
        => TeardownSessionAsync($"heartbeat_timeout_{elapsed.TotalMilliseconds:F0}ms", broadcastVddLost: false, CancellationToken.None);

    private void OnSunshineUnexpectedExit(object? sender, int? exitPid)
    {
        if (!IsVddActive && !IsStreamReady)
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                await TeardownSessionAsync("sunshine_exited", broadcastVddLost: true, CancellationToken.None);
            }
            catch (Exception ex)
            {
                _logger?.Error("Coordinator", "Error handling Sunshine unexpected exit", ex);
            }
        });
    }

    private async Task VddPatrolLoopAsync(TimeSpan interval, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(interval, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (!IsVddActive)
                continue;

            bool stillActive;
            try
            {
                stillActive = _displayManager.IsVirtualDisplayActive(_activeTargetPath ?? _options.TargetMonitorDevicePath, _options.MatchSubstring);
            }
            catch (Exception ex)
            {
                _logger?.Warn("Coordinator", $"VDD patrol query error: {ex.Message}");
                continue;
            }

            if (!stillActive)
            {
                _logger?.Warn("Coordinator", $"VDD vanished unexpectedly (path={_activeTargetPath})! Pushing vdd_lost and tearing down.");
                await TeardownSessionAsync("display_gone", broadcastVddLost: true, ct);
            }
        }
    }

    private async Task TeardownSessionAsync(string reason, bool broadcastVddLost, CancellationToken ct)
    {
        await _transitionLock.WaitAsync(ct);
        try
        {
            await TeardownUnlockedAsync(reason, broadcastVddLost, ct);
        }
        finally
        {
            _transitionLock.Release();
        }
    }

    private async Task TeardownUnlockedAsync(string reason, bool broadcastVddLost, CancellationToken ct)
    {
        bool hadWork = IsVddActive || IsStreamReady || _activeMarker != null || _streamHost.IsRunning;
        if (!hadWork)
            return;

        SetState(HostState.Recovering, reason);
        Volatile.Write(ref _streamReady, false);

        if (broadcastVddLost)
        {
            await _heartbeat.BroadcastVddLostAsync(reason, ct);
        }

        // Invariant #2: stop Sunshine BEFORE deactivating VDD so next reconnect re-binds cleanly!
        await _streamHost.StopAsync(graceful: reason is "mac_bye" or "mac_sleep" or "manual_restore", ct);

        if (_activeMarker != null)
        {
            var res = _displayManager.RestoreFromMarker(_activeMarker, rescueWindows: true);
            if (res.Success)
                _displayManager.DeleteRecoveryMarker();
            else
                _logger?.Error("Coordinator", $"Semantic restore failed during '{reason}': {res.Message}");
            _activeMarker = null;
        }

        Volatile.Write(ref _vddActive, false);
        _activeTargetPath = null;
        _activeWidth = null;
        _activeHeight = null;
        _activeFps = null;
        SetState(HostState.WaitingForMac, $"recovered:{reason}");
    }

    private HeartbeatAckPayload BuildAck(long seq, bool vddActive, bool streamReady) => new(
        Seq: seq,
        VddActive: vddActive,
        StreamReady: streamReady,
        SunshinePort: _streamHost.BasePort,
        HttpsPort: _streamHost.HttpsPort,
        HostUuid: _options.HostUuid,
        State: _state.ToString().ToLowerInvariant(),
        ActiveWidth: vddActive ? _activeWidth : null,
        ActiveHeight: vddActive ? _activeHeight : null,
        ActiveFps: vddActive ? _activeFps : null);

    private void SetState(HostState next, string reason)
    {
        HostState prev;
        lock (_stateLock)
        {
            prev = _state;
            if (prev == next)
                return;
            _state = next;
        }
        _logger?.Info("Coordinator", $"State {prev} -> {next} ({reason})");
        StateChanged?.Invoke(this, new HostStateChangedEventArgs(prev, next, reason));
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        _heartbeat.HeartbeatReceived -= OnHeartbeatReceivedAsync;
        _heartbeat.ByeReceived -= OnByeReceivedAsync;
        _heartbeat.SleepReceived -= OnSleepReceivedAsync;
        _heartbeat.HeartbeatTimedOut -= OnHeartbeatTimedOutAsync;
        _streamHost.UnexpectedExit -= OnSunshineUnexpectedExit;

        try { StopAsync().GetAwaiter().GetResult(); } catch { }
        _transitionLock.Dispose();
    }
}
