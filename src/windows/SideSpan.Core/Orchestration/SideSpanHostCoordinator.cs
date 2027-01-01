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
    TimeSpan? GuidVerifyTimeout = null,
    string? CachedVddMonitorPath = null,
    string? CachedVddSunshineOutputName = null,
    Action<string, string>? OnVddGuidResolved = null,
    Func<string>? ResolveVirtualDisplaySide = null);

/// <summary>
/// Central orchestration state machine enforcing all Phase 1 + PLAN019 invariants:
/// 1) P0-01 anti-leak gate: ack(vddActive:true, streamReady:true) ONLY AFTER VDD active is re-verified AND
///    private Sunshine's CURRENT launch log slice explicitly proves the bound `{GUID}` matches the live VDD.
///    NEVER falls back to raw GDI names like \\.\DISPLAY19.
/// 2) P0 patrol: periodic 500ms VDD liveness check -> broadcast vdd_lost, stop Sunshine, restore display.
/// 3) P0 teardown order: clear _vddActive before restore (no patrol race), stop Sunshine BEFORE deactivating VDD,
///    keep recovery marker on disk if restore fails.
/// 4) P1-07/FB-007: ownership-aware multi-monitor restore and orphan VDD cleanup when no marker exists.
/// 5) P1 crash hook: UnexpectedExit on Sunshine immediately pushes vdd_lost("sunshine_exited") and restores display.
/// 6) P1 crash recovery: heals stale semantic recovery markers on StartAsync().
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
    private volatile bool _pendingStaleRecovery = true;
    private string? _activeTargetPath;
    private string? _cachedMonitorPath;
    private string? _cachedOutputGuid;
    private long _lastHeartbeatSeq;
    private string? _lastHeartbeatSessionId;
    private string? _suppressedSessionId;
    private CancellationTokenSource? _patrolCts;
    private Task? _patrolTask;
    private Task? _activationTask;
    private bool _vddActive;
    private bool _streamReady;
    private bool _disposed;
    private volatile bool _endingSession;
    private uint _requestedWidth;
    private uint _requestedHeight;
    private uint _requestedFps;
    private CancellationTokenSource? _activationCts;
    public string? ActiveTargetMonitorPath => Volatile.Read(ref _activeTargetPath);
    public string? ActiveMode => _activeWidth.HasValue ? $"{_activeWidth}×{_activeHeight} @ {_activeFps}Hz" : null;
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
    public event Action? DisplayActivated;

    public Task StartAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        try
        {
            var recovered = _displayManager.RecoverStaleMarkerIfAny();
            if (recovered != null)
                _logger?.Info("Coordinator", $"Startup stale recovery ok={recovered.Success} msg={recovered.Message}");
            _pendingStaleRecovery = recovered is { Success: false };
        }
        catch (Exception ex)
        {
            _logger?.Error("Coordinator", "Startup recovery failed", ex);
            _pendingStaleRecovery = true;
        }

        _activeMarker = _displayManager.TryReadRecoveryMarker();
        _pendingStaleRecovery |= _activeMarker != null;
        if (_pendingStaleRecovery)
            SetState(HostState.Faulted, "stale_recovery_failed");
        else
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

        _ = await TeardownSessionAsync("host_stopping", broadcastVddLost: _vddActive, allowOrphanCleanup: false, ct);
        SetState(HostState.Idle, "coordinator_stopped");
    }

    public Task<DisplayRestoreResult> RestorePrimaryAsync(CancellationToken ct = default)
        => TeardownSessionAsync("manual_restore", broadcastVddLost: _vddActive, allowOrphanCleanup: true, ct);

    /// <summary>
    /// Bounded synchronous teardown invoked from confirmed WM_ENDSESSION or process exit.
    /// </summary>
    public void EmergencyShutdownRestore(TimeSpan timeout)
    {
        lock (_stateLock) _endingSession = true;
        try
        {
            using var cts = new CancellationTokenSource(timeout);
            _ = TeardownSessionAsync("system_shutdown", broadcastVddLost: false, allowOrphanCleanup: false, cts.Token)
                .Wait(timeout);
        }
        catch (Exception ex)
        {
            _logger?.Warn("Coordinator", $"Emergency shutdown restore warning: {ex.Message}");
        }
    }

    public Task EnsurePairingHostReadyAsync(CancellationToken ct = default)
        => _streamHost.EnsureStartedForPairingAsync(ct);

    private Task<HeartbeatAckPayload?> OnHeartbeatReceivedAsync(HeartbeatMessageEvent evt)
    {
        if (_endingSession) return Task.FromResult<HeartbeatAckPayload?>(null);
        if (_pendingStaleRecovery)
            return Task.FromResult<HeartbeatAckPayload?>(BuildAck(evt.Packet.Seq, false, false) with { State = "faulted" });
        string sid = evt.Packet.SessionId;
        if (!evt.Packet.WantStream)
            return Task.FromResult<HeartbeatAckPayload?>(BuildAck(evt.Packet.Seq, vddActive: IsVddActive, streamReady: IsStreamReady));

        Interlocked.Exchange(ref _lastHeartbeatSeq, evt.Packet.Seq);
        if (Interlocked.Exchange(ref _lastHeartbeatSessionId, sid) != sid)
        {
            _requestedWidth = _requestedHeight = _requestedFps = 0;
        }

        // Suppress trailing in-flight heartbeats from a session that was just manually restored.
        // A deliberate reconnect from Mac generates a brand-new sessionId UUID and proceeds immediately.
        string? suppressed = Volatile.Read(ref _suppressedSessionId);
        if (!string.IsNullOrEmpty(suppressed))
        {
            if (string.Equals(suppressed, sid, StringComparison.Ordinal))
            {
                return Task.FromResult<HeartbeatAckPayload?>(BuildAck(evt.Packet.Seq, vddActive: false, streamReady: false));
            }
            if (!string.IsNullOrWhiteSpace(sid))
            {
                Volatile.Write(ref _suppressedSessionId, null);
            }
        }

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
            if (!_endingSession && !_pendingStaleRecovery && (_activationTask == null || _activationTask.IsCompleted))
            {
                _activationCts?.Dispose();
                _activationCts = new CancellationTokenSource();
                var token = _activationCts.Token;
                _activationTask = Task.Run(() => ActivateSessionBackgroundAsync(sid, token));
            }
        }

        return Task.FromResult<HeartbeatAckPayload?>(BuildAck(evt.Packet.Seq, vddActive: IsVddActive, streamReady: false));
    }

    private async Task ActivateSessionBackgroundAsync(string? triggerSessionId, CancellationToken token)
    {
        await _transitionLock.WaitAsync();
        try
        {
            if (_pendingStaleRecovery || _endingSession) return;
            string? suppressed = Volatile.Read(ref _suppressedSessionId);
            if (!string.IsNullOrEmpty(suppressed) && string.Equals(suppressed, triggerSessionId, StringComparison.Ordinal))
                return;

            if (IsVddActive && IsStreamReady && _streamHost.IsRunning)
                return;

            token.ThrowIfCancellationRequested();
            SetState(HostState.ActivatingDisplay, "mac_requested_stream");
            Volatile.Write(ref _vddActive, false);
            Volatile.Write(ref _streamReady, false);

            uint reqW = Volatile.Read(ref _requestedWidth);
            uint reqH = Volatile.Read(ref _requestedHeight);
            uint reqFps = Volatile.Read(ref _requestedFps);
            var enableOpts = new DisplayEnableOptions(
                TargetMonitorDevicePath: _options.TargetMonitorDevicePath,
                MatchSubstring: _options.MatchSubstring,
                Side: _options.ResolveVirtualDisplaySide?.Invoke() ?? _options.Side,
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

            // Capture in-memory recovery marker immediately (uses pre-activation snapshot if provided).
            var marker = enableRes.PreActivationMarker
                ?? _displayManager.CreateMarkerForTarget(enableRes.TargetEntry, sunshineManaged: true, sunshinePid: null);
            _activeMarker = marker;
            TryPersistMarkerBestEffort(marker);

            Volatile.Write(ref _activeTargetPath, enableRes.TargetEntry.MonitorDevicePath);
            _activeWidth = (int)enableRes.TargetEntry.Width;
            _activeHeight = (int)enableRes.TargetEntry.Height;
            _activeFps = enableRes.TargetEntry.RefreshHz > 0 ? (int)Math.Round(enableRes.TargetEntry.RefreshHz) : (int)enableOpts.RefreshHz;
            Volatile.Write(ref _vddActive, true);
            DisplayActivated?.Invoke();

            // P0-01: Choose initial GUID ONLY from explicit override or cached GUID matching MonitorDevicePath.
            // NEVER pass a GDI display name (e.g. \\.\DISPLAY19) to Sunshine.
            string? explicitGuid = SunshineOutputResolver.IsGuidDeviceId(_options.SunshineOutputName)
                ? _options.SunshineOutputName!.Trim()
                : null;
            string? cachedGuid = null;
            if (explicitGuid == null
                && !string.IsNullOrWhiteSpace(_cachedMonitorPath)
                && string.Equals(_cachedMonitorPath, enableRes.TargetEntry.MonitorDevicePath, StringComparison.OrdinalIgnoreCase)
                && SunshineOutputResolver.IsGuidDeviceId(_cachedOutputGuid))
            {
                cachedGuid = _cachedOutputGuid!.Trim();
            }

            string? initialGuid = explicitGuid ?? cachedGuid;
            await _streamHost.EnsureStartedForActiveVddAsync(initialGuid, token);
            if (!_streamHost.IsRunning)
            {
                _logger?.Error("Coordinator", "Private Sunshine did not stay running after activation; rolling back VDD.");
                await TeardownUnlockedAsync("sunshine_start_failed", broadcastVddLost: false, allowOrphanCleanup: false, CancellationToken.None);
                SetState(HostState.Faulted, "sunshine_start_failed");
                return;
            }

            // Update marker with verified private Sunshine PID / full path / start time (P1-08).
            marker = UpdateMarkerWithStreamHost(marker);
            _activeMarker = marker;
            TryPersistMarkerBestEffort(marker);

            // P0-01 HARD GATE: Strictly verify from THIS launch's incremental log slice that Sunshine
            // enumerated and bound the live virtual display's `{GUID}`.
            var verifyTimeout = _options.GuidVerifyTimeout ?? TimeSpan.FromSeconds(5);
            string? verifiedGuid = await VerifyOrRebindGuidAsync(
                enableRes.TargetEntry,
                initialGuid,
                allowRebind: explicitGuid == null,
                verifyTimeout, token);

            if (!SunshineOutputResolver.IsGuidDeviceId(verifiedGuid))
            {
                _logger?.Error("Coordinator", $"P0-01 HARD GATE blocked streamReady: could not verify live VDD GUID for '{enableRes.TargetEntry.SourceGdiName}' in current Sunshine launch log slice. Rolling back VDD.");
                await TeardownUnlockedAsync("vdd_guid_unverified", broadcastVddLost: false, allowOrphanCleanup: false, CancellationToken.None);
                SetState(HostState.Faulted, "vdd_guid_unverified");
                return;
            }

            // Update marker again in case Sunshine restarted during GUID rebind.
            marker = UpdateMarkerWithStreamHost(marker);
            _activeMarker = marker;
            TryPersistMarkerBestEffort(marker);

            _logger?.Info("Coordinator", $"P0-01 verified VDD GUID {verifiedGuid} for {enableRes.TargetEntry.SourceGdiName} in current launch log slice (offset={_streamHost.CurrentLaunchLogOffset}).");

            token.ThrowIfCancellationRequested();
            Volatile.Write(ref _streamReady, true);
            SetState(HostState.Streaming, "vdd_and_sunshine_ready");

            await _heartbeat.PushAckToActivePeerAsync(
                BuildAck(Interlocked.Read(ref _lastHeartbeatSeq), vddActive: true, streamReady: true));
        }
        catch (Exception ex)
        {
            _logger?.Error("Coordinator", "Activation failed; rolling back VDD if active.", ex);
            if (IsVddActive || _activeMarker != null || _streamHost.IsRunning)
            {
                try { await TeardownUnlockedAsync("activation_failed", broadcastVddLost: false, allowOrphanCleanup: false, CancellationToken.None); }
                catch (Exception rbEx) { _logger?.Error("Coordinator", "Rollback during activation failure failed", rbEx); }
            }
            Volatile.Write(ref _vddActive, false);
            Volatile.Write(ref _streamReady, false);
            if (ex is OperationCanceledException && token.IsCancellationRequested) return;
            SetState(HostState.Faulted, $"activation_exception:{ex.GetType().Name}");
        }
        finally
        {
            _transitionLock.Release();
        }
    }

    private async Task<string?> VerifyOrRebindGuidAsync(
        DisplayEntry targetEntry,
        string? initialGuid,
        bool allowRebind,
        TimeSpan timeout, CancellationToken token)
    {
        string gdiName = targetEntry.SourceGdiName;
        if (string.IsNullOrWhiteSpace(gdiName) || string.IsNullOrWhiteSpace(_streamHost.SunshineLogPath))
            return null;

        long firstOffset = _streamHost.CurrentLaunchLogOffset;
        if (SunshineOutputResolver.IsGuidDeviceId(initialGuid))
        {
            string? verifiedFirst = await WaitForVerifiedGuidAsync(
                _streamHost.SunshineLogPath, firstOffset, gdiName, initialGuid!, timeout, token);
            if (SunshineOutputResolver.IsGuidDeviceId(verifiedFirst))
                return verifiedFirst;

            if (!allowRebind)
                return null;

            _logger?.Warn("Coordinator", $"Initial GUID {initialGuid} did not match '{gdiName}' in current launch log slice; checking for fresh GUID to rebind.");
        }

        // Resolve fresh GUID strictly from THIS launch's log slice.
        string? freshGuid = await WaitForFreshGuidInSliceAsync(_streamHost.SunshineLogPath, firstOffset, gdiName, timeout, token);
        if (!SunshineOutputResolver.IsGuidDeviceId(freshGuid))
            return null;

        // Persist fresh GUID cache before rebinding.
        if (!string.Equals(freshGuid, _cachedOutputGuid, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(targetEntry.MonitorDevicePath, _cachedMonitorPath, StringComparison.OrdinalIgnoreCase))
        {
            _cachedMonitorPath = targetEntry.MonitorDevicePath;
            _cachedOutputGuid = freshGuid;
            _options.OnVddGuidResolved?.Invoke(targetEntry.MonitorDevicePath, freshGuid!);
        }

        // Restart private Sunshine bound explicitly to freshGuid, then re-verify in the NEW launch's log slice!
        _logger?.Info("Coordinator", $"Binding private Sunshine output_name {initialGuid ?? "discover"} -> {freshGuid} ({gdiName}) and re-verifying.");
        await _streamHost.EnsureStartedForActiveVddAsync(freshGuid, token);
        if (!_streamHost.IsRunning)
            return null;

        long secondOffset = _streamHost.CurrentLaunchLogOffset;
        return await WaitForVerifiedGuidAsync(_streamHost.SunshineLogPath, secondOffset, gdiName, freshGuid!, timeout, token);
    }

    private static async Task<string?> WaitForFreshGuidInSliceAsync(string logPath, long startOffset, string gdiName, TimeSpan timeout, CancellationToken token)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            string? guid = SunshineOutputResolver.TryResolveGuidFromLogSlice(logPath, startOffset, gdiName);
            if (SunshineOutputResolver.IsGuidDeviceId(guid))
                return guid;
            if (DateTime.UtcNow >= deadline)
                return null;
            await Task.Delay(100, token);
        }
    }

    private static async Task<string?> WaitForVerifiedGuidAsync(
        string logPath, long startOffset, string gdiName, string expectedGuid, TimeSpan timeout, CancellationToken token)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            string? verified = SunshineOutputResolver.TryVerifyBoundGuidInLogSlice(logPath, startOffset, gdiName, expectedGuid);
            if (SunshineOutputResolver.IsGuidDeviceId(verified))
                return verified;
            if (DateTime.UtcNow >= deadline)
                return null;
            await Task.Delay(100, token);
        }
    }

    private RecoveryMarker UpdateMarkerWithStreamHost(RecoveryMarker marker) => marker with
    {
        SunshinePid = _streamHost.ProcessId,
        PrivateSunshineExePath = _streamHost.CurrentExePath,
        PrivateSunshineStartTimeUtc = _streamHost.CurrentStartTimeUtc
    };

    private void TryPersistMarkerBestEffort(RecoveryMarker marker)
    {
        try
        {
            _displayManager.WriteRecoveryMarker(marker);
        }
        catch (Exception ex)
        {
            _logger?.Warn("Coordinator", $"Failed to persist recovery marker (in-memory marker still retained): {ex.Message}");
        }
    }

    private Task OnByeReceivedAsync(HeartbeatMessageEvent evt)
        => TeardownSessionAsync("mac_bye", broadcastVddLost: false, allowOrphanCleanup: false, CancellationToken.None);

    private Task OnSleepReceivedAsync(HeartbeatMessageEvent evt)
        => TeardownSessionAsync("mac_sleep", broadcastVddLost: false, allowOrphanCleanup: false, CancellationToken.None);

    private Task OnHeartbeatTimedOutAsync(TimeSpan elapsed)
        => TeardownSessionAsync($"heartbeat_timeout_{elapsed.TotalMilliseconds:F0}ms", broadcastVddLost: false, allowOrphanCleanup: false, CancellationToken.None);

    private void OnSunshineUnexpectedExit(object? sender, int? exitPid)
    {
        if (!IsVddActive && !IsStreamReady)
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                _ = await TeardownSessionAsync("sunshine_exited", broadcastVddLost: true, allowOrphanCleanup: false, CancellationToken.None);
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
                _ = await TeardownSessionAsync("display_gone", broadcastVddLost: true, allowOrphanCleanup: false, ct);
            }
        }
    }

    private async Task<DisplayRestoreResult> TeardownSessionAsync(
        string reason, bool broadcastVddLost, bool allowOrphanCleanup, CancellationToken ct)
    {
        lock (_stateLock)
        {
            if (reason == "manual_restore") _suppressedSessionId = _lastHeartbeatSessionId;
            _activationCts?.Cancel();
        }
        await _transitionLock.WaitAsync(ct);
        try
        {
            if (_pendingStaleRecovery)
            {
                if (reason == "manual_restore")
                {
                    var result = _displayManager.RecoverStaleMarkerIfAny();
                    // A failed teardown leaves a marker owned by this still-running host.
                    if (result == null && _activeMarker is { } marker && marker.OwnerPid == Environment.ProcessId)
                    {
                        result = _displayManager.RestoreFromMarker(marker, rescueWindows: true);
                        if (result.Success)
                            _displayManager.DeleteRecoveryMarker();
                    }
                    if (result is { Success: true } && _displayManager.TryReadRecoveryMarker() == null)
                    {
                        _activeMarker = null;
                        _pendingStaleRecovery = false;
                        SetState(HostState.WaitingForMac, "stale_recovered");
                        return result.ToRestoreResult();
                    }
                }
                return new DisplayRestoreResult(DisplayRestoreStatus.Failed, "上次异常退出残留的显示恢复未完成，请先点击「恢复主屏」重试后再连接", 0, false);
            }
            return await TeardownUnlockedAsync(reason, broadcastVddLost, allowOrphanCleanup, ct);
        }
        finally
        {
            _transitionLock.Release();
        }
    }

    private async Task<DisplayRestoreResult> TeardownUnlockedAsync(
        string reason, bool broadcastVddLost, bool allowOrphanCleanup, CancellationToken ct)
    {
        bool hadSessionWork = IsVddActive || IsStreamReady || _activeMarker != null || _streamHost.IsRunning;
        if (!hadSessionWork)
        {
            if (allowOrphanCleanup)
            {
                var orphanRes = _displayManager.TryDeactivateOrphanVirtualDisplay(matchSubstring: _options.MatchSubstring, knownSideSpanMonitorPath: _cachedMonitorPath, rescueWindows: true);
                if (orphanRes.Status == DisplayRestoreStatus.OrphanVddDeactivated)
                    SetState(HostState.WaitingForMac, $"recovered:{reason}:orphan");
                return orphanRes;
            }
            return new DisplayRestoreResult(DisplayRestoreStatus.NothingToRestore, "当前未检测到启用中的虚拟副屏，无需恢复。", 0, false);
        }

        SetState(HostState.Recovering, reason);
        Volatile.Write(ref _streamReady, false);

        if (reason == "manual_restore")
        {
            string? lastSid = Volatile.Read(ref _lastHeartbeatSessionId);
            if (!string.IsNullOrWhiteSpace(lastSid))
                Volatile.Write(ref _suppressedSessionId, lastSid);
        }

        if (broadcastVddLost)
        {
            await _heartbeat.BroadcastVddLostAsync(reason, ct);
        }

        // Stop Sunshine BEFORE deactivating VDD so next reconnect re-binds cleanly!
        await _streamHost.StopAsync(graceful: reason is "mac_bye" or "mac_sleep" or "manual_restore", ct);

        // Clear _vddActive BEFORE RestoreFromMarker to eliminate VddPatrolLoopAsync race logging false "VDD vanished unexpectedly".
        Volatile.Write(ref _vddActive, false);

        DisplayRestoreResult restoreResult;
        if (_activeMarker != null)
        {
            var res = _displayManager.RestoreFromMarker(_activeMarker, rescueWindows: true);
            restoreResult = res.ToRestoreResult();
            if (res.Success)
            {
                _displayManager.DeleteRecoveryMarker();
                _activeMarker = null;
            }
            else
            {
                _pendingStaleRecovery = true;
                _logger?.Error("Coordinator", $"Semantic restore failed during '{reason}'; keeping marker for retry: {res.Message}");
            }
        }
        else if (allowOrphanCleanup)
        {
            restoreResult = _displayManager.TryDeactivateOrphanVirtualDisplay(matchSubstring: _options.MatchSubstring, knownSideSpanMonitorPath: _cachedMonitorPath, rescueWindows: true);
        }
        else
        {
            restoreResult = new DisplayRestoreResult(DisplayRestoreStatus.NothingToRestore, "无会话显示标记，已停止串流。", 0, false);
        }

        Volatile.Write(ref _activeTargetPath, null);
        _activeWidth = null;
        _activeHeight = null;
        _activeFps = null;
        if (_pendingStaleRecovery)
            SetState(HostState.Faulted, "stale_recovery_failed");
        else
            SetState(restoreResult.IsOk ? HostState.WaitingForMac : HostState.Faulted, $"recovered:{reason}:{restoreResult.Status}");
        return restoreResult;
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
