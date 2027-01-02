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
    private readonly HashSet<string> _protectedPaths = new(StringComparer.OrdinalIgnoreCase);
    private string? _lastReason;
    private bool _needsTargetReview;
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

        RecoverHistory("coordinator_started");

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
        if (!_pendingStaleRecovery) SetState(HostState.Idle, "coordinator_stopped");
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

    public async Task EnsurePairingHostReadyAsync(CancellationToken ct = default)
    {
        await _transitionLock.WaitAsync(ct);
        try
        {
            if (_pendingStaleRecovery || _endingSession)
                throw new InvalidOperationException("显示恢复尚未完成。");
            await _streamHost.EnsureStartedForPairingAsync(ct);
        }
        finally { _transitionLock.Release(); }
    }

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
            if (_pendingStaleRecovery || _endingSession || _activeMarker != null) return;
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
            if (enableRes.PreExistingTargetPath is { } existing)
                _protectedPaths.Add(existing);
            if (enableRes.NeedsTargetReview)
            {
                _needsTargetReview = true;
                BlockTargetReview();
                return;
            }
            if (enableRes.BlockedBy is { } conflict)
            {
                BlockRecovery(conflict, enableRes.SnapshotSaveFailed ? "snapshot_save_failed" : null);
                return;
            }
            _activeMarker = enableRes.PreActivationMarker;
            if (_activeMarker is { OwnedVddActivation: false } user)
                _protectedPaths.Add(user.TargetMonitorDevicePath);
            if (!enableRes.Success || enableRes.TargetEntry == null || _activeMarker == null)
            {
                if (_activeMarker != null)
                    await TeardownUnlockedAsync("display_enable_failed", false, false, CancellationToken.None);
                if (!_pendingStaleRecovery)
                    SetState(HostState.Faulted, $"display_enable_failed:{enableRes.ValidateCode}/{enableRes.ApplyCode}");
                return;
            }
            var marker = _activeMarker;
            if (marker.OwnedVddActivation) _protectedPaths.Remove(marker.TargetMonitorDevicePath);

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
                if (!_pendingStaleRecovery) SetState(HostState.Faulted, "sunshine_start_failed");
                return;
            }

            // Update marker with verified private Sunshine PID / full path / start time (P1-08).
            marker = PersistStreamHost(marker);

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
                if (!_pendingStaleRecovery) SetState(HostState.Faulted, "vdd_guid_unverified");
                return;
            }

            // Update marker again in case Sunshine restarted during GUID rebind.
            marker = PersistStreamHost(marker);

            _logger?.Info("Coordinator", $"P0-01 verified VDD GUID {verifiedGuid} for {enableRes.TargetEntry.SourceGdiName} in current launch log slice (offset={_streamHost.CurrentLaunchLogOffset}).");

            token.ThrowIfCancellationRequested();
            Volatile.Write(ref _streamReady, true);
            SetState(HostState.Streaming, "vdd_and_sunshine_ready");

            await _heartbeat.PushAckToActivePeerAsync(
                BuildAck(Interlocked.Read(ref _lastHeartbeatSeq), vddActive: true, streamReady: true));
        }
        catch (Exception ex)
        {
            _logger?.Error("Coordinator", $"Activation failed ({ex.GetType().Name})");
            if (IsVddActive || _activeMarker != null || _streamHost.IsRunning)
            {
                try { await TeardownUnlockedAsync("activation_failed", broadcastVddLost: false, allowOrphanCleanup: false, CancellationToken.None); }
                catch (Exception rbEx) { _logger?.Error("Coordinator", "Rollback during activation failure failed", rbEx); }
            }
            Volatile.Write(ref _vddActive, false);
            Volatile.Write(ref _streamReady, false);
            if (_pendingStaleRecovery || (ex is OperationCanceledException && token.IsCancellationRequested)) return;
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

    private RecoveryMarker PersistStreamHost(RecoveryMarker marker)
    {
        var updated = UpdateMarkerWithStreamHost(marker);
        _displayManager.WriteRecoveryMarker(updated, marker);
        return _activeMarker = updated;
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

            try
            {
                if (!_displayManager.IsVirtualDisplayActive(_activeTargetPath ?? _options.TargetMonitorDevicePath, _options.MatchSubstring))
                    await TeardownSessionAsync("display_gone", true, false, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _logger?.Warn("Coordinator", $"Patrol failed ({ex.GetType().Name})");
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
                if (reason != "manual_restore")
                    return new(DisplayRestoreStatus.Failed, "显示恢复尚未完成。", 0, false);
                if (_activeMarker == null && !_streamHost.IsRunning) return RecoverHistory(reason);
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
        try
        {
            if (_activeMarker == null && !_streamHost.IsRunning && !IsVddActive && !IsStreamReady)
            {
                if (!allowOrphanCleanup) return Nothing();
                var record = _displayManager.TryReadRecoveryMarker();
                if (record.State != MarkerState.Missing) return BlockRecovery(record);
                var orphan = _displayManager.TryDeactivateOrphanVirtualDisplay(matchSubstring: _options.MatchSubstring,
                    knownSideSpanMonitorPath: _cachedMonitorPath, rescueWindows: true, protectedPaths: _protectedPaths);
                if (orphan.Status == DisplayRestoreStatus.OrphanVddDeactivated)
                    SetState(HostState.WaitingForMac, $"recovered:{reason}:orphan");
                return orphan;
            }

            Volatile.Write(ref _streamReady, false);
            Volatile.Write(ref _vddActive, false);
            SetState(HostState.Recovering, reason);
            if (broadcastVddLost)
            {
                try { await _heartbeat.BroadcastVddLostAsync(reason, ct); }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    _logger?.Warn("Coordinator", $"Lost notification failed ({ex.GetType().Name})");
                }
            }
            await _streamHost.StopAsync(graceful: reason is "mac_bye" or "mac_sleep" or "manual_restore", ct);
            if (_streamHost.IsRunning) return BlockRecovery();
            if (_activeMarker == null) return RecoverHistory(reason);
            var recordBefore = _displayManager.TryReadRecoveryMarker();
            if (!recordBefore.Matches(_activeMarker)) return BlockRecovery(recordBefore);
            return FinishRecovery(_displayManager.RestoreFromMarker(_activeMarker), reason);
        }
        catch (Exception ex)
        {
            _logger?.Error("Coordinator", $"Teardown failed ({ex.GetType().Name})");
            return BlockRecovery();
        }
    }

    private static DisplayRestoreResult Nothing() =>
        new(DisplayRestoreStatus.NothingToRestore, "当前无需恢复。", 0, false);

    private DisplayRestoreResult RecoverHistory(string reason)
    {
        try { return FinishRecovery(_displayManager.RecoverStaleMarkerIfAny(), reason); }
        catch (Exception ex)
        {
            _logger?.Error("Coordinator", $"Recovery failed ({ex.GetType().Name})");
            return BlockRecovery();
        }
    }

    private DisplayRestoreResult FinishRecovery(SemanticRestoreResult? result, string reason)
    {
        if (result?.ProtectedTarget is { } path) _protectedPaths.Add(path);
        var record = _displayManager.TryReadRecoveryMarker();
        if (result is { Success: false } || record.State != MarkerState.Missing) return BlockRecovery(record);
        DisplayRestoreResult? review = null;
        if (_needsTargetReview)
        {
            try { review = _displayManager.ReviewActiveTargets(_protectedPaths, _options.MatchSubstring); }
            catch (Exception ex)
            {
                _logger?.Warn("Coordinator", $"Target review failed ({ex.GetType().Name})");
                return BlockTargetReview();
            }
            if (!review.IsOk) return BlockTargetReview();
            var after = _displayManager.TryReadRecoveryMarker();
            if (after.State != MarkerState.Missing) return BlockRecovery(after);
            _needsTargetReview = false;
        }
        _activeMarker = null;
        Volatile.Write(ref _activeTargetPath, null);
        _activeWidth = _activeHeight = _activeFps = null;
        _pendingStaleRecovery = false;
        SetState(HostState.WaitingForMac, $"recovered:{reason}:{result?.Status}");
        return review ?? result?.ToRestoreResult() ?? Nothing();
    }

    private DisplayRestoreResult BlockTargetReview()
    {
        BlockRecovery(reason: "target_review_required");
        return new(DisplayRestoreStatus.TargetUnverified, "无法确认活动显示路径，请点击「恢复主屏」复查。", 0, false);
    }

    private DisplayRestoreResult BlockRecovery(MarkerRead? record = null, string? reason = null)
    {
        _pendingStaleRecovery = true;
        Volatile.Write(ref _streamReady, false);
        Volatile.Write(ref _vddActive, false);
        record ??= new(MarkerState.Valid);
        SetState(HostState.Faulted, reason ?? record.Reason);
        return new(DisplayRestoreStatus.Failed, record.Message, 0, false);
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
            if (prev == next && _lastReason == reason)
                return;
            _lastReason = reason;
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
