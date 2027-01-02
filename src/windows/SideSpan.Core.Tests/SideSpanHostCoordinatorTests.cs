using System.Net;
using System.Text.Json;
using SideSpan.Core.Display;
using SideSpan.Core.Network;
using SideSpan.Core.Orchestration;
using SideSpan.Core.Streaming;
using Xunit;

namespace SideSpan.Core.Tests;

public sealed class SideSpanHostCoordinatorTests : IDisposable
{
    private const string VddPath = @"\\?\DISPLAY#MTT1337#TEST";
    private const string VddGuid = "{5eb52002-659f-5729-bdd8-9cdc4efd1bf5}";
    private const string StaleGuid = "{aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee}";

    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"sidespan-coord-test-{Guid.NewGuid():N}");

    public SideSpanHostCoordinatorTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private sealed class FakeDisplayManager : IDisplayManager
    {
        public DisplayEnableOptions? LastOptions { get; private set; }
        public bool EnableSucceeds { get; set; } = true;
        public bool ThrowRestore, FailDelete;
        public RecoveryMarker? FailedEnable;
        public DisplayEnableResult? BlockedEnable;
        public bool RestoreSucceeds { get; set; } = true;
        public bool ThrowOnStaleRecovery { get; set; }
        public bool IsActive { get; set; }
        public bool HasOrphanVdd { get; set; }
        public int EnableCalls { get; private set; }
        public int RestoreCalls { get; private set; }
        public int OrphanCleanupCalls { get; private set; }
        public int StaleRecoverCalls { get; private set; }
        public RecoveryMarker? StoredMarker { get; set; }
        public List<string> OrderLog { get; } = [];

        public static DisplayEntry MakeTarget(string path = VddPath, string gdi = @"\\.\DISPLAY19") => new(
            0, true, true, gdi, "adapter", path, "VDD by MTT", 0x9436, 0x1337,
            0, 256, 1, 0, 0, 0, 2560, 1600, 2560, 0, 60, 1, 1, 1, 0, false, 168, 168);

        public IReadOnlyList<DisplayEntry> EnumerateActive() => IsActive ? [MakeTarget()] : [];
        public IReadOnlyList<DisplayEntry> EnumerateAll() => [MakeTarget()];
        public bool IsVirtualDisplayActive(string? monitorDevicePath = null, string? matchSubstring = null) => IsActive;

        public DisplayEnableResult EnsureVirtualDisplayActive(DisplayEnableOptions options)
        {
            LastOptions = options;
            EnableCalls++;
            OrderLog.Add("display_enable");
            if (BlockedEnable != null) return BlockedEnable;
            if (FailedEnable != null)
            {
                StoredMarker = FailedEnable;
                IsActive = true;
                return new(false, false, 87, -1, null, "verification failed", false, FailedEnable);
            }
            if (!EnableSucceeds)
                return new DisplayEnableResult(false, false, 87, -1, null, "failed");
            IsActive = true;
            var target = MakeTarget();
            var pre = StoredMarker = CreateMarkerForTarget(target, sunshineManaged: true, sunshinePid: null);
            return new DisplayEnableResult(true, false, 0, 0, target, "ok", WasOwnedBySession: true, PreActivationMarker: pre);
        }

        public RecoveryMarker CreateMarkerForTarget(DisplayEntry target, bool sunshineManaged, int? sunshinePid)
            => new("PRIMARY", ["PRIMARY"], target.MonitorDevicePath, target.EdidManufactureId, target.EdidProductCodeId, Environment.ProcessId, System.Diagnostics.Process.GetCurrentProcess().ProcessName, DateTimeOffset.UtcNow, sunshineManaged, sunshinePid, OwnedVddActivation: true);

        public SemanticRestoreResult RestoreFromMarker(RecoveryMarker marker, bool rescueWindows = true)
        {
            RestoreCalls++;
            OrderLog.Add("display_restore");
            if (ThrowRestore) throw new InvalidOperationException();
            if (!RestoreSucceeds)
                return new SemanticRestoreResult(false, 0, 87, 50, true, 165.04, [], "restore_failed", DisplayRestoreStatus.Failed, false);
            IsActive = !marker.OwnedVddActivation;
            DeleteRecoveryMarker();
            return new SemanticRestoreResult(true, 0, 0, 50, false, 165.04, [], "ok", DisplayRestoreStatus.Restored, true);
        }

        public DisplayRestoreResult ReviewActiveTargets(HashSet<string> protectedPaths, string? matchSubstring)
            => throw new NotSupportedException("Use the real display manager for target review tests");

        public DisplayRestoreResult TryDeactivateOrphanVirtualDisplay(string? exactTargetPath = null, string? matchSubstring = null, string? knownSideSpanMonitorPath = null, bool rescueWindows = true, HashSet<string>? protectedPaths = null)
        {
            if (protectedPaths is { Count: > 0 } &&
                DisplayManager.CheckOrphanProtection(Snapshot([Physical, .. EnumerateActive()]), protectedPaths) is { } blocked)
                return blocked;
            OrphanCleanupCalls++;
            if (!HasOrphanVdd)
                return new DisplayRestoreResult(DisplayRestoreStatus.NothingToRestore, "当前未检测到启用中的虚拟副屏，无需恢复。", 0, false);
            HasOrphanVdd = false;
            return new DisplayRestoreResult(DisplayRestoreStatus.OrphanVddDeactivated, "已关闭残留虚拟副屏。", 0, true);
        }

        public MarkerRead TryReadRecoveryMarker() => new(StoredMarker == null ? MarkerState.Missing : MarkerState.Valid, StoredMarker);
        public void WriteRecoveryMarker(RecoveryMarker marker, RecoveryMarker expected) { StoredMarker = marker; OrderLog.Add("marker_write"); }
        public void DeleteRecoveryMarker() { if (FailDelete) throw new IOException(); StoredMarker = null; OrderLog.Add("marker_delete"); }

        public SemanticRestoreResult? RecoverStaleMarkerIfAny()
        {
            if (StoredMarker == null) return null;
            StaleRecoverCalls++;
            if (ThrowOnStaleRecovery) throw new IOException("Injected startup recovery failure");
            if (StoredMarker.OwnerPid == Environment.ProcessId) return null;
            if (!RestoreSucceeds) return RestoreFromMarker(StoredMarker);
            StoredMarker = null;
            return new SemanticRestoreResult(true, 0, 0, 40, false, 165.04, [], "stale_recovered", DisplayRestoreStatus.Restored, true);
        }
    }

    private sealed class FakeStreamHost : IStreamHostController
    {
        private readonly List<string> _orderLog;
        private readonly string _logPath;

        public string? ConfigOverride { get; init; }

        public FakeStreamHost(List<string> orderLog, string logPath)
        {
            _orderLog = orderLog;
            _logPath = logPath;
        }

        public bool IsRunning { get; set; }
        public bool StartedWithoutVdd { get; set; }
        public bool StayRunningOnStart { get; set; } = true;
        public int StartDelayMs { get; set; }
        public Exception? StartException { get; set; }
        public bool EmitGuidInLog { get; set; } = true;
        public string LogGuidToEmit { get; set; } = VddGuid;
        public string LogGdiToEmit { get; set; } = @"\\\\.\\DISPLAY19";
        public int? ProcessId => IsRunning ? 4321 : null;
        public int BasePort => 48989;
        public int HttpsPort => 48984;
        public int WebUiPort => 48990;
        public string SunshineLogPath => _logPath;
        public long CurrentLaunchLogOffset { get; private set; }
        public string? CurrentExePath => @"C:\fake\sunshine.exe";
        public DateTimeOffset? CurrentStartTimeUtc => DateTimeOffset.UtcNow;
        public string? LastOutputName { get; private set; }
        public int StartCalls { get; private set; }
        public int StopCalls { get; private set; }
        public event EventHandler<int?>? UnexpectedExit;

        public Task EnsureStartedForPairingAsync(CancellationToken ct = default)
        {
            StartedWithoutVdd = true;
            IsRunning = true;
            return Task.CompletedTask;
        }

        public async Task EnsureStartedForActiveVddAsync(string? outputName, CancellationToken ct = default)
        {
            StartCalls++;
            LastOutputName = outputName;
            _orderLog.Add("sunshine_start");
            CurrentLaunchLogOffset = File.Exists(_logPath) ? new FileInfo(_logPath).Length : 0;

            if (StartDelayMs > 0)
                await Task.Delay(StartDelayMs, ct);
            if (StartException != null)
                throw StartException;

            StartedWithoutVdd = false;
            IsRunning = StayRunningOnStart;

            if (IsRunning && EmitGuidInLog)
            {
                string configLine = string.IsNullOrWhiteSpace(outputName) ? "" : $"Info: config: 'output_name' = {outputName}\n";
                if (ConfigOverride != null)
                    configLine = ConfigOverride;
                string slice = $"{configLine}Info: Currently available display devices:\n[{{\n  \"device_id\": \"{LogGuidToEmit}\",\n  \"display_name\": \"{LogGdiToEmit}\",\n}}]\n";
                File.AppendAllText(_logPath, slice);
            }
        }

        public bool IgnoreStop { get; set; }
        public Task StopAsync(bool graceful = true, CancellationToken ct = default)
        {
            StopCalls++;
            _orderLog.Add("sunshine_stop");
            if (!IgnoreStop) IsRunning = false;
            return Task.CompletedTask;
        }

        public void TriggerUnexpectedExit(int pid)
        {
            IsRunning = false;
            UnexpectedExit?.Invoke(this, pid);
        }

        public void Dispose() { }
    }

    private sealed class FakeHeartbeat : IHeartbeatChannel
    {
        public List<string> VddLostReasons { get; } = [];
        public List<HeartbeatAckPayload> PushedAcks { get; } = [];
        public event Func<HeartbeatMessageEvent, Task<HeartbeatAckPayload?>>? HeartbeatReceived;
        public event Func<HeartbeatMessageEvent, Task>? ByeReceived;
        public event Func<HeartbeatMessageEvent, Task>? SleepReceived;
        public event Func<TimeSpan, Task>? HeartbeatTimedOut;

        public Task<HeartbeatAckPayload?> SendHbAsync(long seq, bool wantStream, string sessionId = "s1", int? width = null, int? height = null, int? fps = null)
            => HeartbeatReceived!.Invoke(new HeartbeatMessageEvent(new HeartbeatPacket("hb", seq, sessionId, wantStream, width, height, fps), new IPEndPoint(IPAddress.Loopback, 1234), false));
        public Task SendByeAsync()
            => ByeReceived!.Invoke(new HeartbeatMessageEvent(new HeartbeatPacket("bye", 0, "s1", false), new IPEndPoint(IPAddress.Loopback, 1234), false));
        public Task SendSleepAsync()
            => SleepReceived!.Invoke(new HeartbeatMessageEvent(new HeartbeatPacket("sleep", 0, "s1", false), new IPEndPoint(IPAddress.Loopback, 1234), false));
        public Task SendTimeoutAsync()
            => HeartbeatTimedOut!.Invoke(TimeSpan.FromSeconds(4));

        public Task BroadcastVddLostAsync(string reason, CancellationToken ct = default)
        {
            VddLostReasons.Add(reason);
            return Task.CompletedTask;
        }

        public Task PushAckToActivePeerAsync(HeartbeatAckPayload ack, CancellationToken ct = default)
        {
            PushedAcks.Add(ack);
            return Task.CompletedTask;
        }
    }

    private string NewLogPath() => Path.Combine(_tempDir, $"sunshine-{Guid.NewGuid():N}.log");

    private static async Task<HeartbeatAckPayload> WaitForStreamingAckAsync(FakeHeartbeat hb, long startSeq = 1, int timeoutMs = 3000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        long seq = startSeq;
        HeartbeatAckPayload? last = null;
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            last = await hb.SendHbAsync(seq++, wantStream: true);
            if (last is { VddActive: true, StreamReady: true })
                return last;
            await Task.Delay(20);
        }
        return last!;
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 3000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs && !predicate())
            await Task.Delay(15);
    }

    [Theory]
    [InlineData("bye", true)]
    [InlineData("bye", false)]
    [InlineData("timeout", true)]
    [InlineData("timeout", false)]
    [InlineData("gone", true)]
    [InlineData("gone", false)]
    [InlineData("manual", true)]
    [InlineData("delete", false)]
    public async Task RuntimeFailureKeepsSnapshotAndPatrol(string trigger, bool throws)
    {
        var display = new FakeDisplayManager();
        var hb = new FakeHeartbeat();
        using var coord = new SideSpanHostCoordinator(display, new FakeStreamHost(display.OrderLog, NewLogPath()), hb,
            new CoordinatorOptions("HOST", VddPollInterval: TimeSpan.FromMilliseconds(40)));
        await coord.StartAsync();
        await hb.SendHbAsync(1, true, "A");
        await WaitUntilAsync(() => coord.IsStreamReady);
        Assert.True(coord.IsStreamReady);
        var original = display.StoredMarker;
        Assert.NotNull(original);
        display.ThrowRestore = throws;
        display.FailDelete = trigger == "delete";
        display.RestoreSucceeds = display.FailDelete;
        if (trigger == "gone") display.IsActive = false;
        else if (trigger == "timeout") await hb.SendTimeoutAsync();
        else if (trigger == "manual") Assert.False((await coord.RestorePrimaryAsync()).IsOk);
        else await hb.SendByeAsync();
        await WaitUntilAsync(() => coord.State == HostState.Faulted);
        Assert.Equal(HostState.Faulted, coord.State);
        foreach (var id in new[] { "A", "B" })
        {
            var ack = await hb.SendHbAsync(2, true, id);
            Assert.False(ack!.VddActive || ack.StreamReady);
        }
        Assert.False((await coord.RestorePrimaryAsync()).IsOk);
        Assert.Same(original, display.StoredMarker);
        Assert.Equal(1, display.EnableCalls);
        display.ThrowRestore = display.FailDelete = false;
        display.RestoreSucceeds = true;
        Assert.True((await coord.RestorePrimaryAsync()).IsOk);
        Assert.Null(display.StoredMarker);
        int count = display.RestoreCalls;
        int lost = hb.VddLostReasons.Count(s => s == "display_gone");
        await hb.SendHbAsync(1, true, "C");
        await WaitUntilAsync(() => coord.IsStreamReady);
        Assert.True(coord.IsStreamReady);
        display.IsActive = false;
        await WaitUntilAsync(() => coord.State == HostState.WaitingForMac);
        Assert.Equal(count + 1, display.RestoreCalls);
        Assert.Equal(lost + 1, hb.VddLostReasons.Count(s => s == "display_gone"));
        await coord.StopAsync();
        Assert.Equal(HostState.Idle, coord.State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailedActivationRollsBackBeforeRetry(bool owned)
    {
        var display = new FakeDisplayManager { RestoreSucceeds = false };
        var target = FakeDisplayManager.MakeTarget();
        var original = display.FailedEnable = display.CreateMarkerForTarget(target, true, null) with
        {
            OwnedVddActivation = owned, ModifiedPreExistingTarget = !owned,
            PreExistingTargetMode = owned ? null : DisplayModeSnapshot.From(target)
        };
        var hb = new FakeHeartbeat();
        using var coord = new SideSpanHostCoordinator(display, new FakeStreamHost(display.OrderLog, NewLogPath()), hb, new CoordinatorOptions("HOST"));
        await coord.StartAsync();
        await hb.SendHbAsync(1, true, "A");
        await WaitUntilAsync(() => coord.State == HostState.Faulted);
        Assert.Equal(1, display.RestoreCalls);
        Assert.False((await hb.SendHbAsync(2, true, "B"))!.StreamReady);
        Assert.Same(original, display.StoredMarker);
        Assert.False((await coord.RestorePrimaryAsync()).IsOk);
        display.RestoreSucceeds = true;
        Assert.True((await coord.RestorePrimaryAsync()).IsOk);
        Assert.Null(display.StoredMarker);
        Assert.Equal(!owned, display.IsActive);
        if (!owned)
        {
            for (int i = 0; i < 2; i++)
                Assert.Equal(DisplayRestoreStatus.SkippedNotOwned, (await coord.RestorePrimaryAsync()).Status);
            Assert.Equal(0, display.OrphanCleanupCalls);
        }
    }

    [Fact]
    public async Task TruncatedMarkerBlocksStartup()
    {
        var path = Path.Combine(_tempDir, "broken.json");
        File.WriteAllText(path, "{");
        var hb = new FakeHeartbeat();
        using var coord = new SideSpanHostCoordinator(new DisplayManager(new RecoveryMarkerStore(path)),
            new FakeStreamHost([], NewLogPath()), hb, new CoordinatorOptions("HOST"));
        await coord.StartAsync();
        Assert.Equal(HostState.Faulted, coord.State);
        Assert.False((await coord.RestorePrimaryAsync()).IsOk);
        Assert.Equal("{", File.ReadAllText(path));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("{")]
    [InlineData("[]")]
    public async Task CorruptHistoryNeverFallsThroughToOrphanCleanup(string json)
    {
        var path = Path.Combine(_tempDir, "record.json");
        File.WriteAllText(path, json);
        var store = new RecoveryMarkerStore(path);
        var manager = new DisplayManager(store);
        for (int restart = 0; restart < 2; restart++)
        {
            Assert.Equal(MarkerState.Damaged, store.TryRead().State);
            Assert.Equal(1, manager.RecoverOnly());
            var hb = new FakeHeartbeat();
            using var coord = new SideSpanHostCoordinator(manager, new FakeStreamHost([], NewLogPath()), hb, new CoordinatorOptions("HOST"));
            await coord.StartAsync();
            for (int i = 0; i < 3; i++)
                Assert.Equal("faulted", (await hb.SendHbAsync(i, true, "A"))!.State);
            Assert.False((await coord.RestorePrimaryAsync()).IsOk);
            Assert.NotNull(manager.EnsureVirtualDisplayActive(new()).BlockedBy);
            await coord.StopAsync();
            Assert.Equal(json, File.ReadAllText(path));
        }
    }

    [Fact]
    public async Task LockedHistoryRecoversOnlyAfterUnlock()
    {
        var path = Path.Combine(_tempDir, "record.json");
        var store = new RecoveryMarkerStore(path);
        var primary = FakeDisplayManager.MakeTarget("primary") with { FriendlyName = "LCD", IsPrimary = true };
        var manager = new DisplayManager(store) { Query = _ => new([primary], [], []), Rescue = () => [] };
        Assert.Equal(MarkerState.Missing, store.TryRead().State);
        Assert.Equal(0, manager.RecoverOnly());
        var marker = DisplayManager.BuildMarkerFromSnapshot([], FakeDisplayManager.MakeTarget("absent-test-target"), true, false, null)
            with { OwnerPid = int.MaxValue };
        store.WriteAtomic(marker);
        var bytes = File.ReadAllBytes(path);
        using var coord = new SideSpanHostCoordinator(manager, new FakeStreamHost([], NewLogPath()), new FakeHeartbeat(), new CoordinatorOptions("HOST"));
        using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Equal(MarkerState.Unreadable, store.TryRead().State);
            Assert.Equal(1, manager.RecoverOnly());
            await coord.StartAsync();
            Assert.Equal(HostState.Faulted, coord.State);
            Assert.False((await coord.RestorePrimaryAsync()).IsOk);
        }
        Assert.Equal(bytes, File.ReadAllBytes(path));
        Assert.True((await coord.RestorePrimaryAsync()).IsOk);
        Assert.Equal(MarkerState.Missing, store.TryRead().State);
        Assert.Equal(HostState.WaitingForMac, coord.State);
    }

    [Fact]
    public void SnapshotIdentityAndLegacySelection()
    {
        var target = FakeDisplayManager.MakeTarget();
        var marker = DisplayManager.BuildMarkerFromSnapshot([], target, true, false, null);
        var store = new RecoveryMarkerStore(Path.Combine(_tempDir, "record.json"));
        Assert.Equal(MarkerState.Unreadable, RecoveryMarkerStore.Read(() => throw new UnauthorizedAccessException()).State);
        store.WriteAtomic(marker);
        var manager = new DisplayManager(store);
        Assert.Equal(0, manager.RecoverOnly());
        Assert.NotNull(manager.EnsureVirtualDisplayActive(new()).BlockedBy);
        var changed = marker with { TargetMonitorDevicePath = "other" };
        Assert.Throws<IOException>(() => store.WriteAtomic(changed));
        Assert.Throws<IOException>(() => store.WriteAtomic(changed, marker));
        Assert.True(store.TryRead().Matches(marker));
        store.WriteAtomic(marker with { SunshinePid = 123 }, marker);
        Assert.Throws<IOException>(() => store.Delete(marker));
        Assert.Throws<IOException>(() => store.WriteAtomic(marker, marker));
        Assert.Equal(123, store.TryRead().Marker!.SunshinePid);
        var legacy = marker with { TargetMonitorDevicePath = "" };
        var node = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(legacy))!.AsObject();
        node.Remove("OwnedVddActivation");
        File.WriteAllText(store.MarkerPath, node.ToJsonString());
        Assert.True(store.TryRead().Marker!.OwnedVddActivation);
        Assert.NotNull(DisplayManager.ResolveLegacyTarget(legacy, [target, target]));
        Assert.Null(DisplayManager.ResolveLegacyTarget(legacy, [target, FakeDisplayManager.MakeTarget("other")]));
        Assert.False(RecoveryMarkerStore.IsValid(legacy with { TargetEdidMfg = 0, TargetEdidProd = 0 }));
        Assert.False(RecoveryMarkerStore.IsValid(marker with { OwnedVddActivation = false, ModifiedPreExistingTarget = true }));
        Assert.False(RecoveryMarkerStore.IsValid(marker with { PreExistingTargetMode = DisplayModeSnapshot.From(target) }));
        var bad = new RecoveryMarkerStore(Path.Combine(store.MarkerPath, "child"));
        Assert.Equal(MarkerState.Unreadable, bad.TryRead().State);
        Assert.ThrowsAny<IOException>(() => bad.WriteAtomic(marker));
    }

    [Theory]
    [InlineData("all_failed")]
    [InlineData("missing")]
    [InlineData("throws")]
    [InlineData("save_failed")]
    public void PreExistingRollbackVerifiesLiveMode(string fault)
    {
        var store = new RecoveryMarkerStore(Path.Combine(_tempDir, "test.json"));
        var primary = FakeDisplayManager.MakeTarget("main") with { FriendlyName = "LCD", IsPrimary = true };
        var user = FakeDisplayManager.MakeTarget() with { PathIndex = 1, SourceId = 1, Rotation = 2, Scaling = 3 };
        var paths = new Windows.Win32.Devices.Display.DISPLAYCONFIG_PATH_INFO[2];
        paths[1].sourceInfo.id = 1;
        int calls = 0;
        bool recovering = false;
        var current = user;
        var manager = new DisplayManager(store)
        {
            Query = _ =>
            {
                if (fault == "save_failed") Directory.CreateDirectory(store.MarkerPath + ".lock");
                if (calls > 0 && !recovering)
                {
                    if (fault == "throws") throw new InvalidOperationException();
                    return new([primary], [paths[0]], []);
                }
                return new([primary, current], paths, []);
            },
            Apply = (_, _, _) =>
            {
                calls++;
                Assert.Equal(MarkerState.Valid, store.TryRead().State);
                if (!recovering && fault == "all_failed") return (87, -1);
                current = recovering ? user : user with { Rotation = 1, Scaling = 1 };
                return (0, 0);
            }
        };
        var result = manager.EnsureVirtualDisplayActive(new());
        Assert.False(result.Success);
        if (fault == "save_failed")
        {
            Assert.Equal(0, calls);
            Assert.NotNull(result.BlockedBy);
            return;
        }
        var marker = result.PreActivationMarker!;
        Assert.True(store.TryRead().Matches(marker));
        Assert.False(marker.OwnedVddActivation);
        Assert.True(marker.ModifiedPreExistingTarget);
        Assert.True(marker.PreExistingTargetMode!.Matches(user));
        recovering = true;
        var before = calls;
        Assert.True(manager.RestoreFromMarker(marker, false).Success);
        Assert.Equal(before + (fault == "all_failed" ? 0 : 1), calls);
        Assert.Equal(user, current);
        Assert.Equal(MarkerState.Missing, store.TryRead().State);
    }

    [Fact]
    public async Task StopMustBeConfirmedAndSnapshotUnchangedBeforeRestoring()
    {
        var display = new FakeDisplayManager();
        var hb = new FakeHeartbeat();
        var stream = new FakeStreamHost(display.OrderLog, NewLogPath()) { IgnoreStop = true };
        using var coord = new SideSpanHostCoordinator(display, stream, hb, new CoordinatorOptions("HOST"));
        await coord.StartAsync();
        await hb.SendHbAsync(1, true, "A");
        await WaitUntilAsync(() => coord.IsStreamReady);
        Assert.True(coord.IsStreamReady);
        var original = display.StoredMarker!;
        await hb.SendByeAsync();
        Assert.Equal(HostState.Faulted, coord.State);
        Assert.Equal(0, display.RestoreCalls);
        stream.IgnoreStop = false;
        display.StoredMarker = original with { StartedAtUtc = original.StartedAtUtc.AddSeconds(1) };
        Assert.False((await coord.RestorePrimaryAsync()).IsOk);
        Assert.Equal(0, display.RestoreCalls);
        display.StoredMarker = original;
        Assert.True((await coord.RestorePrimaryAsync()).IsOk);
        Assert.Equal(1, display.RestoreCalls);
    }

    [Fact]
    public void DeleteRetryChecksOriginalModeBeforeReapplying()
    {
        var store = new RecoveryMarkerStore(Path.Combine(_tempDir, "mode.json"));
        var target = FakeDisplayManager.MakeTarget() with { PathIndex = 1, SourceId = 1 };
        var marker = DisplayManager.BuildMarkerFromSnapshot([target], target, false, false, null)
            with { ModifiedPreExistingTarget = true, PreExistingTargetMode = DisplayModeSnapshot.From(target) };
        store.WriteAtomic(marker);
        var primary = FakeDisplayManager.MakeTarget("primary") with { FriendlyName = "LCD", IsPrimary = true };
        var current = target with { Rotation = 2 };
        int applies = 0;
        var manager = new DisplayManager(store)
        {
            Query = _ => new([primary, current], new Windows.Win32.Devices.Display.DISPLAYCONFIG_PATH_INFO[2], []),
            Apply = (_, _, _) => { applies++; current = target; return (0, 0); }
        };
        using (File.Open(store.MarkerPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.Throws<IOException>(() => manager.RestoreFromMarker(marker, false));
        Assert.True(store.TryRead().Matches(marker));
        Assert.True(manager.RestoreFromMarker(marker, false).Success);
        Assert.Equal(1, applies);
    }

    private static DisplayEntry Unknown => FakeDisplayManager.MakeTarget("") with
    {
        FriendlyName = "", EdidManufactureId = 0, EdidProductCodeId = 0, PathIndex = 1
    };

    private static DisplayEntry Physical => FakeDisplayManager.MakeTarget("panel") with
    {
        IsPrimary = true, FriendlyName = "Panel", PositionX = 0
    };

    private static DisplaySnapshot Snapshot(params DisplayEntry[] entries) =>
        new(entries, new Windows.Win32.Devices.Display.DISPLAYCONFIG_PATH_INFO[entries.Length], []);

    [Theory]
    [InlineData("mixed")]
    [InlineData("only")]
    [InlineData("physical_unknown")]
    [InlineData("after")]
    public void UnknownIdentityCannotCompleteRestore(string scenario)
    {
        var store = new RecoveryMarkerStore(Path.Combine(_tempDir, "restore.json"));
        var target = FakeDisplayManager.MakeTarget() with { PathIndex = 1 };
        var marker = DisplayManager.BuildMarkerFromSnapshot([Physical], target, true, false, null);
        store.WriteAtomic(marker);
        var original = File.ReadAllBytes(store.MarkerPath);
        int calls = 0, rescues = 0;
        var live = scenario switch
        {
            "only" => Snapshot(Unknown),
            "physical_unknown" => Snapshot(Unknown, target),
            "after" => Snapshot(Physical, target),
            _ => Snapshot(Physical, Unknown)
        };
        var dm = new DisplayManager(store)
        {
            Query = _ => live,
            Apply = (_, _, _) => { calls++; live = Snapshot(Physical, Unknown); return (0, 0); },
            Rescue = () => { rescues++; return []; }
        };
        Assert.False(dm.RestoreFromMarker(marker, false).Success);
        Assert.Equal(original, File.ReadAllBytes(store.MarkerPath));
        Assert.NotNull(dm.EnsureVirtualDisplayActive(new()).BlockedBy);
        Assert.Equal(scenario == "after" ? 1 : 0, calls);
        Assert.Equal(0, rescues);
        live = Snapshot(Physical);
        Assert.True(dm.RestoreFromMarker(marker, false).Success);
        Assert.Equal(MarkerState.Missing, store.TryRead().State);
        Assert.Equal(scenario == "after" ? 1 : 0, calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SnapshotWriteBlockedProtectsExistingTarget(bool sameMode)
    {
        var store = new RecoveryMarkerStore(Path.Combine(_tempDir, "save.json"));
        var target = FakeDisplayManager.MakeTarget() with { PathIndex = 1, Width = sameMode ? 2560u : 1920u };
        int calls = 0;
        var dm = new DisplayManager(store)
        {
            Query = _ => Snapshot(Physical, target),
            Apply = (_, _, _) => { calls++; return (0, 0); }
        };
        using var claim = File.Open(store.MarkerPath + ".lock", FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        var blocked = dm.EnsureVirtualDisplayActive(new());
        Assert.NotNull(blocked.BlockedBy);
        Assert.Null(blocked.PreActivationMarker);
        var display = new FakeDisplayManager { BlockedEnable = blocked, IsActive = true, HasOrphanVdd = true };
        var hb = new FakeHeartbeat();
        using var coord = new SideSpanHostCoordinator(display, new FakeStreamHost(display.OrderLog, NewLogPath()), hb, new CoordinatorOptions("HOST"));
        await coord.StartAsync();
        await hb.SendHbAsync(1, true, "A");
        await WaitUntilAsync(() => coord.State == HostState.Faulted);
        Assert.Equal(HostState.Faulted, coord.State);
        Assert.False((await hb.SendHbAsync(2, true, "B"))!.VddActive);
        Assert.True((await coord.RestorePrimaryAsync()).IsOk);
        Assert.Equal(DisplayRestoreStatus.SkippedNotOwned, (await coord.RestorePrimaryAsync()).Status);
        Assert.Equal(0, display.OrphanCleanupCalls);
        Assert.Equal(0, display.RestoreCalls);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task UnverifiedHistoryBlocksAckUntilPhysicalOnlyRetry()
    {
        var store = new RecoveryMarkerStore(Path.Combine(_tempDir, "history.json"));
        var marker = DisplayManager.BuildMarkerFromSnapshot([Physical], FakeDisplayManager.MakeTarget(), true, false, null)
            with { OwnerPid = int.MaxValue };
        store.WriteAtomic(marker);
        var bytes = File.ReadAllBytes(store.MarkerPath);
        var live = Snapshot(Physical, Unknown);
        int calls = 0;
        var manager = new DisplayManager(store)
        {
            Query = _ => live, Apply = (_, _, _) => { calls++; return (0, 0); }, Rescue = () => []
        };
        var hb = new FakeHeartbeat();
        using var coord = new SideSpanHostCoordinator(manager, new FakeStreamHost([], NewLogPath()), hb, new CoordinatorOptions("HOST"));
        await coord.StartAsync();
        Assert.Equal(HostState.Faulted, coord.State);
        Assert.False((await coord.RestorePrimaryAsync()).IsOk);
        var ack = await hb.SendHbAsync(1, true, "A");
        Assert.False(ack!.VddActive || ack.StreamReady);
        Assert.Equal(bytes, File.ReadAllBytes(store.MarkerPath));
        live = Snapshot(Physical, Unknown with { IsActive = false });
        Assert.True((await coord.RestorePrimaryAsync()).IsOk);
        Assert.Equal(HostState.WaitingForMac, coord.State);
        Assert.Equal(0, calls);
        Assert.Equal(MarkerState.Missing, store.TryRead().State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OrphanSnapshotProtectsUntilConfirmedOff(bool unknownAfter)
    {
        var store = new RecoveryMarkerStore(Path.Combine(_tempDir, "orphan.json"));
        var target = FakeDisplayManager.MakeTarget() with { PathIndex = 1 };
        var live = Snapshot(Physical, Unknown);
        int calls = 0;
        var dm = new DisplayManager(store)
        {
            Query = _ => live,
            Apply = (_, _, _) => { calls++; live = unknownAfter ? Snapshot(Physical, Unknown) : Snapshot(Physical); return (0, 0); }
        };
        HashSet<string> paths = [VddPath];
        DisplayRestoreResult Check() => dm.TryDeactivateOrphanVirtualDisplay(rescueWindows: false, protectedPaths: paths);
        Assert.Equal(DisplayRestoreStatus.TargetUnverified, Check().Status);
        Assert.Contains(VddPath, paths);
        live = Snapshot(Physical, target);
        Assert.Equal(DisplayRestoreStatus.SkippedNotOwned, Check().Status);
        Assert.Equal(DisplayRestoreStatus.SkippedNotOwned, Check().Status);
        live = Snapshot(Physical);
        Assert.Equal(DisplayRestoreStatus.NothingToRestore, Check().Status);
        Assert.Empty(paths);
        live = Snapshot(Unknown, target);
        Assert.False(Check().IsOk);
        Assert.Equal(0, calls);
        live = Snapshot(Physical, target);
        Assert.Equal(!unknownAfter, Check().IsOk);
        live = Snapshot(Physical);
        Assert.True(Check().IsOk);
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData("lock", true)]
    [InlineData("lock", false)]
    [InlineData("denied", true)]
    [InlineData("denied", false)]
    [InlineData("conflict", true)]
    [InlineData("conflict", false)]
    public async Task SnapshotWriteBlockedEndToEnd(string fault, bool sameMode)
    {
        var store = new RecoveryMarkerStore(Path.Combine(_tempDir, "record.json"));
        var user = FakeDisplayManager.MakeTarget() with
        {
            PathIndex = 1, SourceId = 1, Width = sameMode ? 2560u : 1920u, PositionX = -2560
        };
        var current = user;
        var other = DisplayManager.BuildMarkerFromSnapshot([Physical], FakeDisplayManager.MakeTarget("other"), true, false, null);
        int calls = 0, saves = 0;
        bool unknown = false, inject = true;
        byte[]? competing = null;
        using var claim = fault == "lock" ? File.Open(store.MarkerPath + ".lock", FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None) : null;
        var dm = new DisplayManager(store)
        {
            Query = _ => Snapshot(Physical, unknown ? Unknown : current),
            CreateSnapshot = marker =>
            {
                saves++;
                if (inject && fault == "denied") throw new UnauthorizedAccessException();
                if (inject && fault == "conflict")
                {
                    store.WriteAtomic(other);
                    competing = File.ReadAllBytes(store.MarkerPath);
                }
                store.WriteAtomic(marker);
            },
            Apply = (_, _, _) =>
            {
                calls++;
                current = calls == 1 ? user with { Width = 2560, PositionX = 2560 } : user;
                return (0, 0);
            },
            Rescue = () => []
        };
        var stream = new FakeStreamHost([], NewLogPath());
        var hb = new FakeHeartbeat();
        using var coord = new SideSpanHostCoordinator(dm, stream, hb, new CoordinatorOptions("HOST"));
        var reasons = new System.Collections.Concurrent.ConcurrentQueue<string>();
        coord.StateChanged += (_, change) => reasons.Enqueue(change.Reason);
        await coord.StartAsync();
        await hb.SendHbAsync(1, true, "A");
        await WaitUntilAsync(() => reasons.Contains("snapshot_save_failed"));
        Assert.Contains("snapshot_save_failed", reasons);
        var ack = await hb.SendHbAsync(2, true, "B");
        Assert.False(ack!.VddActive || ack.StreamReady);
        Assert.Equal(1, saves);
        if (fault == "conflict")
        {
            Assert.False((await coord.RestorePrimaryAsync()).IsOk);
            Assert.False((await coord.RestorePrimaryAsync()).IsOk);
            Assert.Equal(competing, File.ReadAllBytes(store.MarkerPath));
            store.Delete(other); // simulated competing owner completes its own recovery
        }
        Assert.True((await coord.RestorePrimaryAsync()).IsOk);
        unknown = true;
        Assert.Equal(DisplayRestoreStatus.TargetUnverified, (await coord.RestorePrimaryAsync()).Status);
        unknown = false;
        for (int i = 0; i < 2; i++)
            Assert.Equal(DisplayRestoreStatus.SkippedNotOwned, (await coord.RestorePrimaryAsync()).Status);
        Assert.Equal(0, stream.StartCalls);
        Assert.Equal(0, calls);
        Assert.Equal(user, current);
        Assert.Equal(MarkerState.Missing, store.TryRead().State);
        claim?.Dispose();
        inject = false;
        await hb.SendHbAsync(1, true, "C");
        await WaitUntilAsync(() => coord.IsStreamReady);
        Assert.True(coord.IsStreamReady);
        Assert.False(store.TryRead().Marker!.OwnedVddActivation);
        Assert.True((await coord.RestorePrimaryAsync()).IsOk);
        Assert.Equal(user, current);
        Assert.Equal(sameMode ? 0 : 2, calls);
        Assert.Equal(DisplayRestoreStatus.SkippedNotOwned, (await coord.RestorePrimaryAsync()).Status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void UnknownIdentityOnlyBlocksActiveCandidates(bool active)
    {
        var store = new RecoveryMarkerStore(Path.Combine(_tempDir, "candidate.json"));
        var target = FakeDisplayManager.MakeTarget() with { PathIndex = 1 };
        var dm = new DisplayManager(store)
        {
            Query = flags => flags == Windows.Win32.Devices.Display.QUERY_DISPLAY_CONFIG_FLAGS.QDC_ONLY_ACTIVE_PATHS
                ? Snapshot(Physical, target) : Snapshot(Physical, target, Unknown with { IsActive = active, PathIndex = 2 }),
            Apply = (_, _, _) => throw new InvalidOperationException("Unexpected application")
        };
        var result = dm.EnsureVirtualDisplayActive(new());
        Assert.Equal(!active, result.Success);
        Assert.Equal(active, result.NeedsTargetReview);
        if (active) Assert.Equal(VddPath, result.PreExistingTargetPath);
        Assert.Equal(active ? MarkerState.Missing : MarkerState.Valid, store.TryRead().State);
    }

    [Theory]
    [InlineData("active", false, false)]
    [InlineData("active", true, true)]
    [InlineData("all", false, true)]
    [InlineData("all", true, false)]
    [InlineData("throw_active", true, false)]
    [InlineData("throw_all", true, true)]
    [InlineData("unavailable", false, false)]
    [InlineData("unavailable", false, true)]
    [InlineData("switch", false, true)]
    [InlineData("switch", false, false)]
    public async Task BeforeSnapshotFailurePreservesOwnership(string fault, bool retryDuringFault, bool cached)
    {
        var store = new RecoveryMarkerStore(Path.Combine(_tempDir, "before.json"));
        var user = FakeDisplayManager.MakeTarget() with
        {
            PathIndex = 1, SourceId = 1, Width = 1920, Height = 1080, PositionX = -1080, Rotation = 2, Scaling = 3
        };
        var other = Physical with { PathIndex = 2, SourceId = 2, MonitorDevicePath = "second", IsPrimary = false };
        var current = user;
        bool failing = true, removed = false;
        int applies = 0, rescues = 0;
        var dm = new DisplayManager(store)
        {
            Query = flags =>
            {
                if (removed) return Snapshot(Physical, other);
                bool all = flags == Windows.Win32.Devices.Display.QUERY_DISPLAY_CONFIG_FLAGS.QDC_ALL_PATHS;
                if (failing && fault == (all ? "throw_all" : "throw_active")) throw new IOException();
                var screen = failing ? fault switch
                {
                    "active" when !all => Unknown,
                    "all" when all => Unknown,
                    "switch" when all => user with { MonitorDevicePath = "alternate" },
                    "unavailable" when all => user with { TargetAvailable = false },
                    _ => current
                } : current;
                var snapshot = Snapshot(Physical, screen, other);
                snapshot.Paths[1].sourceInfo.id = 1;
                snapshot.Paths[2].sourceInfo.id = 2;
                return snapshot;
            },
            Apply = (paths, _, _) =>
            {
                applies++;
                if (paths.Length == 2) { removed = true; return (0, 0); }
                Assert.Equal(3, paths.Length);
                Assert.Contains(paths, p => p.sourceInfo.id == 2);
                current = applies == 1 ? user with { Width = 2560, Height = 1600, Rotation = 1, Scaling = 1, PositionX = 2560 } : user;
                return (0, 0);
            },
            Rescue = () => { rescues++; return []; },
            RescueMonitor = _ => { rescues++; return []; }
        };
        var stream = new FakeStreamHost([], NewLogPath());
        var hb = new FakeHeartbeat();
        using var coord = new SideSpanHostCoordinator(dm, stream, hb,
            new CoordinatorOptions("HOST", CachedVddMonitorPath: cached ? VddPath : null));
        await coord.StartAsync();
        await hb.SendHbAsync(1, true, "A");
        await WaitUntilAsync(() => coord.State == HostState.Faulted);
        Assert.Equal(HostState.Faulted, coord.State);
        if (retryDuringFault)
        {
            var blocked = await coord.RestorePrimaryAsync();
            Assert.False(blocked.IsOk);
            Assert.Equal(HostState.Faulted, coord.State);
            var ack = await hb.SendHbAsync(2, true, "B");
            Assert.False(ack!.VddActive || ack.StreamReady);
        }
        failing = false;
        var first = await coord.RestorePrimaryAsync();
        var second = await coord.RestorePrimaryAsync();
        Assert.True(first.Status == DisplayRestoreStatus.SkippedNotOwned &&
            second.Status == DisplayRestoreStatus.SkippedNotOwned,
            $"{first.Status} -> {second.Status}, persisted={second.PersistedToDatabase}, Apply={applies}, rescue={rescues}");
        Assert.Equal(HostState.WaitingForMac, coord.State);
        Assert.Equal(0, applies);
        Assert.Equal(0, rescues);
        Assert.Equal(0, stream.StartCalls);
        Assert.Empty(hb.PushedAcks);
        Assert.Equal(MarkerState.Missing, store.TryRead().State);
        await hb.SendHbAsync(1, true, "C");
        await WaitUntilAsync(() => coord.IsStreamReady);
        Assert.True(coord.IsStreamReady);
        Assert.Equal(VddPath, coord.ActiveTargetMonitorPath);
        Assert.False(store.TryRead().Marker!.OwnedVddActivation);
        Assert.True((await coord.RestorePrimaryAsync()).IsOk);
        Assert.Equal(user, current);
        Assert.Equal(DisplayRestoreStatus.SkippedNotOwned, (await coord.RestorePrimaryAsync()).Status);
        Assert.Equal(2, applies);
        Assert.Equal(MarkerState.Missing, store.TryRead().State);
    }

    [Theory]
    [InlineData("conflict")]
    [InlineData("corrupt")]
    [InlineData("locked")]
    public async Task BeforeSnapshotReviewChecksDiskFirstAndReleasesPhysicalOnly(string fault)
    {
        var store = new RecoveryMarkerStore(Path.Combine(_tempDir, "review.json"));
        var other = DisplayManager.BuildMarkerFromSnapshot([Physical], FakeDisplayManager.MakeTarget("other"), true, false, null);
        int queries = 0, mutations = 0;
        bool unknown = true;
        var dm = new DisplayManager(store)
        {
            Query = _ => { queries++; return unknown ? Snapshot(Physical, Unknown) : Snapshot(Physical); },
            Apply = (_, _, _) => { mutations++; return (0, 0); },
            Rescue = () => { mutations++; return []; },
            RescueMonitor = _ => { mutations++; return []; }
        };
        var hb = new FakeHeartbeat();
        var stream = new FakeStreamHost([], NewLogPath());
        using var coord = new SideSpanHostCoordinator(dm, stream, hb, new CoordinatorOptions("HOST"));
        await coord.StartAsync();
        await hb.SendHbAsync(1, true, "A");
        await WaitUntilAsync(() => coord.State == HostState.Faulted);
        Assert.Equal(HostState.Faulted, coord.State);
        Assert.Equal(MarkerState.Missing, store.TryRead().State);
        int before = queries;
        if (fault == "corrupt") File.WriteAllText(store.MarkerPath, "{");
        else store.WriteAtomic(other);
        var bytes = File.ReadAllBytes(store.MarkerPath);
        using (var held = fault == "locked" ? File.Open(store.MarkerPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None) : null)
        {
            Assert.False((await coord.RestorePrimaryAsync()).IsOk);
            Assert.Equal(HostState.Faulted, coord.State);
            Assert.Equal(before, queries);
        }
        Assert.Equal(bytes, File.ReadAllBytes(store.MarkerPath));
        File.Delete(store.MarkerPath); // simulate external owner resolving the record
        Assert.Equal(DisplayRestoreStatus.TargetUnverified, (await coord.RestorePrimaryAsync()).Status);
        unknown = false;
        Assert.Equal(DisplayRestoreStatus.NothingToRestore, (await coord.RestorePrimaryAsync()).Status);
        Assert.Equal(HostState.WaitingForMac, coord.State);
        Assert.Equal(0, mutations);
        Assert.Equal(0, stream.StartCalls);
    }

    [Fact]
    public void DeadOwnerMarkerBlocksActivationBeforeTopologyChanges()
    {
        var path = Path.Combine(_tempDir, "recovery-marker.json");
        var store = new RecoveryMarkerStore(path);
        var marker = DisplayManager.BuildMarkerFromSnapshot([], FakeDisplayManager.MakeTarget(), true, false, null)
            with { OwnerPid = int.MaxValue };
        store.WriteAtomic(marker);
        var before = File.ReadAllBytes(path);
        var manager = new DisplayManager(store);
        Assert.False(manager.EnsureVirtualDisplayActive(new DisplayEnableOptions()).Success);
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task StartupRecoveryExceptionBlocksConnectionsUntilRetryAndKeepsPatrolRunning()
    {
        var display = new FakeDisplayManager { ThrowOnStaleRecovery = true };
        var original = display.CreateMarkerForTarget(FakeDisplayManager.MakeTarget(), false, null) with { OwnerPid = 0 };
        display.StoredMarker = original;
        var hb = new FakeHeartbeat();
        using var coord = new SideSpanHostCoordinator(display, new FakeStreamHost(display.OrderLog, NewLogPath()), hb,
            new CoordinatorOptions("HOST", VddPollInterval: TimeSpan.FromMilliseconds(40)));
        await coord.StartAsync();
        Assert.Equal(HostState.Faulted, coord.State);
        var ack = await hb.SendHbAsync(1, true, "blocked");
        Assert.Equal("faulted", ack!.State);
        Assert.False(ack.VddActive || ack.StreamReady);
        Assert.Equal(0, display.EnableCalls);
        Assert.Same(original, display.StoredMarker);

        display.ThrowOnStaleRecovery = false;
        Assert.True((await coord.RestorePrimaryAsync()).IsOk);
        Assert.Null(display.StoredMarker);
        Assert.Equal(HostState.WaitingForMac, coord.State);
        await hb.SendHbAsync(1, true, "fresh");
        await WaitUntilAsync(() => coord.IsStreamReady);
        display.IsActive = false;
        await WaitUntilAsync(() => hb.VddLostReasons.Contains("display_gone") && coord.State == HostState.WaitingForMac);
    }

    [Fact]
    public async Task FailedDisconnectPreservesCurrentOwnerMarkerUntilManualRecoverySucceeds()
    {
        var display = new FakeDisplayManager { RestoreSucceeds = false };
        var hb = new FakeHeartbeat();
        using var coord = new SideSpanHostCoordinator(display, new FakeStreamHost(display.OrderLog, NewLogPath()), hb,
            new CoordinatorOptions("HOST"));
        await coord.StartAsync();
        Assert.True((await WaitForStreamingAckAsync(hb)).StreamReady);
        var original = display.StoredMarker!;
        Assert.Equal(Environment.ProcessId, original.OwnerPid);
        await hb.SendByeAsync();
        Assert.Equal(HostState.Faulted, coord.State);
        var ack = await hb.SendHbAsync(1, true, "blocked");
        Assert.Equal("faulted", ack!.State);
        Assert.False(ack.VddActive || ack.StreamReady);
        Assert.False((await coord.RestorePrimaryAsync()).IsOk);
        Assert.Same(original, display.StoredMarker);
        Assert.Equal(1, display.EnableCalls);
        Assert.Equal(2, display.RestoreCalls);
        Assert.DoesNotContain("marker_delete", display.OrderLog);

        display.RestoreSucceeds = true;
        Assert.True((await coord.RestorePrimaryAsync()).IsOk);
        Assert.Equal(3, display.RestoreCalls);
        Assert.Null(display.StoredMarker);
        Assert.Equal(HostState.WaitingForMac, coord.State);
        await hb.SendHbAsync(1, true, "fresh");
        await WaitUntilAsync(() => coord.IsStreamReady);
        Assert.Equal(2, display.EnableCalls);
    }

    [Fact]
    public async Task FailedRecoveryPreservesMarkerAcrossRestartUntilManualRetry()
    {
        var display = new FakeDisplayManager { RestoreSucceeds = false };
        display.StoredMarker = display.CreateMarkerForTarget(FakeDisplayManager.MakeTarget(), false, null) with { OwnerPid = 0 };
        var original = System.Text.Json.JsonSerializer.Serialize(display.StoredMarker);
        for (int pass = 0; pass < 2; pass++)
        {
            var hb = new FakeHeartbeat();
            using var coordinator = new SideSpanHostCoordinator(display, new FakeStreamHost(display.OrderLog, NewLogPath()), hb, new CoordinatorOptions("HOST"));
            await coordinator.StartAsync();
            for (int seq = 1; seq < 4; seq++)
            {
                var ack = await hb.SendHbAsync(seq, true);
                Assert.Equal("faulted", ack!.State);
                Assert.False(ack.StreamReady || ack.VddActive);
            }
            Assert.Equal(HostState.Faulted, coordinator.State);
            Assert.False((await coordinator.RestorePrimaryAsync()).IsOk);
            Assert.Equal(0, display.EnableCalls);
            Assert.Equal(original, System.Text.Json.JsonSerializer.Serialize(display.StoredMarker));
            if (pass == 0) continue;
            display.RestoreSucceeds = true;
            Assert.True((await coordinator.RestorePrimaryAsync()).IsOk);
            Assert.Null(display.StoredMarker);
            Assert.Equal(HostState.WaitingForMac, coordinator.State);
            await hb.SendHbAsync(1, true, "fresh");
            await WaitUntilAsync(() => coordinator.IsStreamReady);
            Assert.Equal(VddPath, coordinator.ActiveTargetMonitorPath);
        }
    }

    [Fact]
    public void UiUsesOnlyLiveTargetAndFallsBackToCacheWhenIdle()
    {
        var a = FakeDisplayManager.MakeTarget("A") with { Width = 1920, Height = 1080, FriendlyName = "First" };
        var b = FakeDisplayManager.MakeTarget("B") with { RefreshHz = 120, FriendlyName = "Second" };
        foreach (var screens in new[] { new[] { a, b }, new[] { b, a } })
            Assert.Equal(b, DisplayManager.SelectDisplayForUi(screens, "B", "A", _ => true));
        Assert.Null(DisplayManager.SelectDisplayForUi([a], "B", null, _ => true));
        Assert.Null(DisplayManager.SelectDisplayForUi([a, b with { IsActive = false }], "B", null, _ => true));
        Assert.Equal(a, DisplayManager.SelectDisplayForUi([b, a], null, "A", _ => true));
    }

    [Fact]
    public async Task ConfirmedEndSessionCannotReactivateFromLateHeartbeat()
    {
        var display = new FakeDisplayManager();
        var host = new FakeStreamHost(display.OrderLog, NewLogPath());
        var hb = new FakeHeartbeat();
        using var coord = new SideSpanHostCoordinator(display, host, hb, new CoordinatorOptions("HOST"));
        await coord.StartAsync();
        await hb.SendHbAsync(1, true, "initial");
        await WaitUntilAsync(() => coord.IsStreamReady);
        coord.EmergencyShutdownRestore(TimeSpan.FromSeconds(2));
        Assert.Null(await hb.SendHbAsync(2, true, "initial"));
        Assert.Null(await hb.SendHbAsync(1, true, "retry"));
        Assert.False(display.IsActive);
        Assert.False(host.IsRunning);
        Assert.Equal(1, display.RestoreCalls);
    }

    [Fact]
    public async Task NextSessionResetsModeAndReadsLatestSide()
    {
        var display = new FakeDisplayManager();
        var host = new FakeStreamHost(display.OrderLog, NewLogPath());
        var hb = new FakeHeartbeat();
        string side = "left";
        using var coord = new SideSpanHostCoordinator(display, host, hb,
            new CoordinatorOptions("HOST", ResolveVirtualDisplaySide: () => side));
        await coord.StartAsync();
        bool notifiedBeforeReady = false;
        coord.DisplayActivated += () => notifiedBeforeReady = display.IsActive && !coord.IsStreamReady;
        await hb.SendHbAsync(1, true, "s1", 1920, 1080, 30);
        await WaitUntilAsync(() => coord.IsStreamReady);
        Assert.True(coord.IsStreamReady);
        Assert.True(notifiedBeforeReady);
        Assert.Equal(("left", 1920u, 30u), (display.LastOptions!.Side, display.LastOptions.Width, display.LastOptions.RefreshHz));
        Assert.Equal("2560×1600 @ 60Hz", coord.ActiveMode);
        await hb.SendByeAsync();
        side = "right";
        await hb.SendHbAsync(2, true, "s2");
        await WaitUntilAsync(() => coord.IsStreamReady);
        Assert.True(coord.IsStreamReady);
        Assert.Equal(("right", 2560u, 60u), (display.LastOptions.Side, display.LastOptions.Width, display.LastOptions.RefreshHz));
    }

    [Fact]
    public async Task ByeInterruptsGuidWaitAndRestoresDisplay()
    {
        var display = new FakeDisplayManager();
        var host = new FakeStreamHost(display.OrderLog, NewLogPath()) { EmitGuidInLog = false };
        var hb = new FakeHeartbeat();
        using var coord = new SideSpanHostCoordinator(display, host, hb,
            new CoordinatorOptions("HOST", GuidVerifyTimeout: TimeSpan.FromSeconds(15)));
        await coord.StartAsync();
        await hb.SendHbAsync(1, true);
        await WaitUntilAsync(() => host.StartCalls > 0);
        await hb.SendByeAsync().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(coord.IsStreamReady);
        Assert.False(display.IsActive);
        Assert.Equal(1, display.RestoreCalls);
    }

    [Fact]
    public async Task P0Gate_DiscoversGuidFromFreshLogSlice_RebindsAndVerifies()
    {
        var disp = new FakeDisplayManager();
        var host = new FakeStreamHost(disp.OrderLog, NewLogPath());
        var hb = new FakeHeartbeat();
        string? savedGuid = null;
        using var coord = new SideSpanHostCoordinator(disp, host, hb, new CoordinatorOptions(
            "HOST-UUID",
            VddPollInterval: TimeSpan.FromSeconds(10),
            GuidVerifyTimeout: TimeSpan.FromMilliseconds(500),
            OnVddGuidResolved: (_, g) => savedGuid = g));
        await coord.StartAsync();

        var ack = await WaitForStreamingAckAsync(hb);
        Assert.NotNull(ack);
        Assert.True(ack.VddActive);
        Assert.True(ack.StreamReady);
        Assert.Equal(HostState.Streaming, coord.State);
        Assert.Equal(2, host.StartCalls); // 1st discover -> 2nd bind & re-verify
        Assert.Equal(VddGuid, host.LastOutputName);
        Assert.Equal(VddGuid, savedGuid);
    }

    [Theory]
    [InlineData(false, "")]
    [InlineData(true, "")]
    [InlineData(false, "config: 'output_name' = \n")]
    [InlineData(true, "config: 'output_name' = \n")]
    [InlineData(false, "config: 'output_name' = {b7c2e725-91c7-5461-bcd9-f9fa76829aaf}\n")]
    [InlineData(true, "config: 'output_name' = {b7c2e725-91c7-5461-bcd9-f9fa76829aaf}\n")]
    public async Task P001_InvalidConfigNeverPushesReady(bool cached, string config)
    {
        var logPath = NewLogPath();
        // Pre-populate STALE log from a previous session containing VddGuid!
        File.WriteAllText(logPath, $"Info: config: 'output_name' = {VddGuid}\n\"device_id\": \"{VddGuid}\", \"display_name\": \"\\\\\\\\.\\\\DISPLAY19\"\n");

        var disp = new FakeDisplayManager();
        var host = new FakeStreamHost(disp.OrderLog, logPath) { ConfigOverride = config };
        var hb = new FakeHeartbeat();
        using var coord = new SideSpanHostCoordinator(disp, host, hb, new CoordinatorOptions(
            "HOST-UUID",
            VddPollInterval: TimeSpan.FromSeconds(10),
            CachedVddMonitorPath: cached ? VddPath : null,
            CachedVddSunshineOutputName: cached ? VddGuid : null,
            GuidVerifyTimeout: TimeSpan.FromMilliseconds(250)));
        await coord.StartAsync();

        var ack = await hb.SendHbAsync(1, wantStream: true);
        await WaitUntilAsync(() => coord.State == HostState.Faulted && disp.RestoreCalls > 0);

        Assert.False(ack!.StreamReady);
        Assert.False(coord.IsStreamReady);
        Assert.False(disp.IsActive); // VDD rolled back!
        Assert.False(host.IsRunning); // Private Sunshine stopped!
        Assert.Equal(HostState.Faulted, coord.State);
        Assert.Empty(hb.PushedAcks);
    }

    [Fact]
    public async Task P001_HardGate_BlocksStreamReadyWhenNoGuidInCurrentLaunchLogSlice()
    {
        var logPath = NewLogPath();
        // Pre-populate STALE log from a previous session containing VddGuid!
        File.WriteAllText(logPath, $"Info: config: 'output_name' = {VddGuid}\n\"device_id\": \"{VddGuid}\", \"display_name\": \"\\\\\\\\.\\\\DISPLAY19\"\n");

        var disp = new FakeDisplayManager();
        var host = new FakeStreamHost(disp.OrderLog, logPath) { EmitGuidInLog = false };
        var hb = new FakeHeartbeat();
        using var coord = new SideSpanHostCoordinator(disp, host, hb, new CoordinatorOptions(
            "HOST-UUID",
            VddPollInterval: TimeSpan.FromSeconds(10),
            GuidVerifyTimeout: TimeSpan.FromMilliseconds(250)));
        await coord.StartAsync();

        var ack = await hb.SendHbAsync(1, wantStream: true);
        await WaitUntilAsync(() => coord.State == HostState.Faulted && disp.RestoreCalls > 0);

        Assert.False(ack!.StreamReady);
        Assert.False(coord.IsStreamReady);
        Assert.False(disp.IsActive); // VDD rolled back!
        Assert.False(host.IsRunning); // Private Sunshine stopped!
        Assert.Equal(HostState.Faulted, coord.State);
        Assert.Empty(hb.PushedAcks);
    }

    [Fact]
    public async Task P001_HardGate_BlocksStaleCachedGuidWhenLogDoesNotMatch()
    {
        var logPath = NewLogPath();
        var disp = new FakeDisplayManager();
        var host = new FakeStreamHost(disp.OrderLog, logPath) { LogGuidToEmit = StaleGuid, EmitGuidInLog = false };
        var hb = new FakeHeartbeat();
        using var coord = new SideSpanHostCoordinator(disp, host, hb, new CoordinatorOptions(
            "HOST-UUID",
            VddPollInterval: TimeSpan.FromSeconds(10),
            GuidVerifyTimeout: TimeSpan.FromMilliseconds(250),
            CachedVddMonitorPath: VddPath,
            CachedVddSunshineOutputName: VddGuid));
        await coord.StartAsync();

        await hb.SendHbAsync(1, wantStream: true);
        await WaitUntilAsync(() => coord.State == HostState.Faulted && disp.RestoreCalls > 0);

        Assert.False(coord.IsStreamReady);
        Assert.False(disp.IsActive);
        Assert.Equal(HostState.Faulted, coord.State);
    }

    [Fact]
    public async Task P0Gate_NeverReportsReadyWhenDisplayOrSunshineFails()
    {
        var disp = new FakeDisplayManager { EnableSucceeds = false };
        var host = new FakeStreamHost(disp.OrderLog, NewLogPath());
        var hb = new FakeHeartbeat();
        using var coord = new SideSpanHostCoordinator(disp, host, hb, new CoordinatorOptions(
            "HOST-UUID", VddPollInterval: TimeSpan.FromSeconds(10), GuidVerifyTimeout: TimeSpan.FromMilliseconds(300)));
        await coord.StartAsync();

        var ack = await hb.SendHbAsync(1, wantStream: true);
        await WaitUntilAsync(() => coord.State == HostState.Faulted);
        Assert.False(ack!.VddActive);
        Assert.False(ack.StreamReady);
        Assert.Equal(0, host.StartCalls);

        disp.EnableSucceeds = true;
        host.StayRunningOnStart = false;
        var ack2 = await hb.SendHbAsync(2, wantStream: true);
        await WaitUntilAsync(() => coord.State == HostState.Faulted && disp.RestoreCalls > 0);
        Assert.False(ack2!.StreamReady);
        Assert.False(disp.IsActive);
        Assert.Null(disp.StoredMarker);
    }

    [Fact]
    public async Task SlowActivation_DoesNotBlockHeartbeatOrSelfTimeout()
    {
        var disp = new FakeDisplayManager();
        var host = new FakeStreamHost(disp.OrderLog, NewLogPath()) { StartDelayMs = 800 };
        using var hbServer = new HeartbeatServer(
            bindV4: IPAddress.Loopback,
            bindV6: null,
            port: 0,
            timeout: TimeSpan.FromMilliseconds(500));

        using var coord = new SideSpanHostCoordinator(disp, host, hbServer, new CoordinatorOptions(
            "HOST-UUID",
            VddPollInterval: TimeSpan.FromSeconds(10),
            GuidVerifyTimeout: TimeSpan.FromMilliseconds(500),
            CachedVddMonitorPath: VddPath,
            CachedVddSunshineOutputName: VddGuid));
        await coord.StartAsync();
        hbServer.Start();

        using var udp = new System.Net.Sockets.UdpClient(System.Net.Sockets.AddressFamily.InterNetwork);
        var ep = new IPEndPoint(IPAddress.Loopback, hbServer.BoundPortV4);
        bool sawNotReady = false;
        bool sawReady = false;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        long seq = 1;

        while (sw.ElapsedMilliseconds < 3500 && !sawReady)
        {
            byte[] payload = System.Text.Encoding.UTF8.GetBytes($$"""{"type":"hb","seq":{{seq++}},"sessionId":"slow-1","wantStream":true}""" + "\n");
            await udp.SendAsync(payload, ep);
            using var cts = new CancellationTokenSource(300);
            var recv = await udp.ReceiveAsync(cts.Token);
            string json = System.Text.Encoding.UTF8.GetString(recv.Buffer);
            if (json.Contains("\"streamReady\":false")) sawNotReady = true;
            if (json.Contains("\"vddActive\":true") && json.Contains("\"streamReady\":true")) sawReady = true;
            if (!sawReady) await Task.Delay(120);
        }

        Assert.True(sawNotReady);
        Assert.True(sawReady);
        Assert.Equal(1, disp.EnableCalls);
        Assert.Equal(0, disp.RestoreCalls);
        await hbServer.StopAsync();
    }

    [Fact]
    public async Task RestoreFailure_KeepsMarkerOnDisk()
    {
        var disp = new FakeDisplayManager { RestoreSucceeds = false };
        var host = new FakeStreamHost(disp.OrderLog, NewLogPath());
        var hb = new FakeHeartbeat();
        using var coord = new SideSpanHostCoordinator(disp, host, hb, new CoordinatorOptions(
            "HOST-UUID",
            VddPollInterval: TimeSpan.FromSeconds(10),
            GuidVerifyTimeout: TimeSpan.FromMilliseconds(500),
            CachedVddMonitorPath: VddPath,
            CachedVddSunshineOutputName: VddGuid));
        await coord.StartAsync();
        await WaitForStreamingAckAsync(hb);

        var res = await coord.RestorePrimaryAsync();
        Assert.Equal(DisplayRestoreStatus.Failed, res.Status);
        Assert.NotNull(disp.StoredMarker);
        Assert.Equal(HostState.Faulted, coord.State);
    }

    [Fact]
    public async Task ManualRestore_WithoutMarker_HandlesOrphanAndNothingToRestoreHonestly()
    {
        var disp = new FakeDisplayManager { HasOrphanVdd = false };
        var host = new FakeStreamHost(disp.OrderLog, NewLogPath());
        var hb = new FakeHeartbeat();
        using var coord = new SideSpanHostCoordinator(disp, host, hb, new CoordinatorOptions("HOST-UUID", VddPollInterval: TimeSpan.FromSeconds(10)));
        await coord.StartAsync();

        var none = await coord.RestorePrimaryAsync();
        Assert.Equal(DisplayRestoreStatus.NothingToRestore, none.Status);

        disp.HasOrphanVdd = true;
        var orphan = await coord.RestorePrimaryAsync();
        Assert.Equal(DisplayRestoreStatus.OrphanVddDeactivated, orphan.Status);
        Assert.False(disp.HasOrphanVdd);
    }

    [Fact]
    public async Task ManualRestore_SuppressesSameSessionTrailingHeartbeats_AllowsNewSession()
    {
        var disp = new FakeDisplayManager();
        var host = new FakeStreamHost(disp.OrderLog, NewLogPath());
        var hb = new FakeHeartbeat();
        using var coord = new SideSpanHostCoordinator(disp, host, hb, new CoordinatorOptions(
            "HOST-UUID",
            VddPollInterval: TimeSpan.FromSeconds(10),
            GuidVerifyTimeout: TimeSpan.FromMilliseconds(500),
            CachedVddMonitorPath: VddPath,
            CachedVddSunshineOutputName: VddGuid));
        await coord.StartAsync();

        await WaitForStreamingAckAsync(hb, 1); // uses sessionId = "s1"
        var r1 = await coord.RestorePrimaryAsync();
        Assert.Equal(DisplayRestoreStatus.Restored, r1.Status);
        Assert.False(disp.IsActive);

        // Trailing in-flight heartbeat from SAME session "s1" must NOT re-activate VDD!
        var staleAck = await hb.SendHbAsync(10, wantStream: true, sessionId: "s1");
        Assert.False(staleAck!.VddActive);
        Assert.False(staleAck.StreamReady);
        await Task.Delay(80);
        Assert.False(disp.IsActive);
        var r2 = await coord.RestorePrimaryAsync();
        Assert.Equal(DisplayRestoreStatus.NothingToRestore, r2.Status);

        // Deliberate reconnect with a NEW sessionId "s2" proceeds immediately!
        _ = await hb.SendHbAsync(1, wantStream: true, sessionId: "s2");
        await WaitUntilAsync(() => coord.State == HostState.Streaming);
        Assert.True(disp.IsActive);
        Assert.Equal(HostState.Streaming, coord.State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TargetSelectionAndRecoveryAgreeAcrossEnumerationOrder(bool reverse)
    {
        var primary = FakeDisplayManager.MakeTarget("primary") with { IsPrimary = true };
        var a = FakeDisplayManager.MakeTarget("A") with { IsActive = false, PathIndex = 0 };
        var b = a with { MonitorDevicePath = "B", SourceId = 1, PathIndex = 1 };
        var paths = new Windows.Win32.Devices.Display.DISPLAYCONFIG_PATH_INFO[2];
        paths[0].sourceInfo.adapterId.LowPart = 1;
        paths[1].sourceInfo.adapterId.LowPart = 1;
        paths[1].sourceInfo.id = 1;
        var snapshot = new DisplaySnapshot(reverse ? [b, a] : [a, b], paths, []);
        var selected = DisplayTopology.SelectTargetCandidate([paths[0]], snapshot, _ => true)!;
        Assert.Equal("B", selected.MonitorDevicePath);
        var marker = DisplayManager.BuildMarkerFromSnapshot([primary], selected, true, true, null);
        var (built, _, target) = DisplayTopology.BuildExtendTopologyWithTargetMode([paths[0]], [], snapshot,
            e => e.MonitorDevicePath == marker.TargetMonitorDevicePath, "right", 2560, 1600, 60);
        Assert.Equal("B", target.MonitorDevicePath);
        Assert.Equal(1u, built[1].sourceInfo.id);
        var extra = primary with { MonitorDevicePath = "physical", IsPrimary = false };
        var live = new[] { primary, a with { IsActive = true }, b with { IsActive = true }, extra };
        Assert.Equal([0, 1, 3], DisplayManager.SelectKeepIndicesForRestore(live, marker).KeepIndices);
    }

    [Fact]
    public void RestoresPathPropertiesAndReadsOldMarker()
    {
        var screen = FakeDisplayManager.MakeTarget() with { Rotation = 2, Scaling = 3 };
        var original = DisplayModeSnapshot.From(screen);
        var marker = DisplayManager.BuildMarkerFromSnapshot([], screen, false, false, null) with
            { ModifiedPreExistingTarget = true, PreExistingTargetMode = original };
        var json = System.Text.Json.JsonSerializer.Serialize(marker);
        var restored = System.Text.Json.JsonSerializer.Deserialize<RecoveryMarker>(json)!.PreExistingTargetMode!;
        Assert.True(restored.Matches(screen));
        Assert.False(restored.Matches(screen with { Rotation = 1 }));
        Assert.False(restored.Matches(screen with { Scaling = 1 }));
        var old = System.Text.Json.JsonSerializer.Deserialize<RecoveryMarker>(
            json.Replace(",\"Rotation\":2,\"Scaling\":3", ""))!.PreExistingTargetMode!;
        Assert.Null(old.Rotation);
        Assert.Null(old.Scaling);
        Assert.True(old.Matches(screen with { Rotation = 1, Scaling = 1 }));
        foreach (var mode in new[] { restored, old })
        {
            var snapshot = new DisplaySnapshot([screen], [default], []);
            var (paths, _, _) = DisplayTopology.BuildExtendTopologyWithTargetMode([], [], snapshot,
                _ => true, "right", mode.Width, mode.Height, 60, mode);
            Assert.Equal(mode.Rotation ?? 1, (uint)paths[0].targetInfo.rotation);
            Assert.Equal(mode.Scaling ?? 1, (uint)paths[0].targetInfo.scaling);
        }
    }

    [Fact]
    public void SelectKeepIndices_PreservesThirdPhysicalMonitorAndRespectsOwnership()
    {
        var primary = new DisplayEntry(0, true, true, @"\\.\DISPLAY1", "a", "PRI", "Internal", 1, 2, 0, 1, 0, 0, 0, 0, 2560, 1600, 0, 0, 165, 1, 1, 1, 0, true, 168, 168);
        var vdd = FakeDisplayManager.MakeTarget(VddPath, @"\\.\DISPLAY19");
        var thirdPhys = new DisplayEntry(2, true, true, @"\\.\DISPLAY2", "a", "EXT3", "Dell U2723QE", 3, 4, 1, 2, 0, 0, 0, 0, 3840, 2160, 5120, 0, 60, 1, 1, 1, 0, false, 144, 144);
        var other = vdd with { MonitorDevicePath = "other" };
        Assert.Null(DisplayManager.SelectOrphan([vdd, other], null, VddPath));
        Assert.Null(DisplayManager.SelectOrphan([other], null, VddPath));
        Assert.Equal(vdd, DisplayManager.SelectOrphan([vdd, other], VddPath, null));
        var live = new[] { primary, vdd, thirdPhys };

        var ownedMarker = new RecoveryMarker("PRI", ["PRI"], VddPath, 0x9436, 0x1337, 1, "host", DateTimeOffset.UtcNow, true, 2, OwnedVddActivation: true);
        var (keep, found, skipped) = DisplayManager.SelectKeepIndicesForRestore(live, ownedMarker);
        Assert.True(found);
        Assert.False(skipped);
        Assert.Equal([0, 2], keep); // Both primary and mid-session 3rd physical monitor preserved!

        var notOwnedMarker = ownedMarker with { OwnedVddActivation = false };
        var (keep2, found2, skipped2) = DisplayManager.SelectKeepIndicesForRestore(live, notOwnedMarker);
        Assert.True(found2);
        Assert.True(skipped2);
        Assert.Equal([0, 1, 2], keep2);
    }

    [Fact]
    public void LegacyRecoveryMarkerJson_DefaultsOwnedVddActivationTrue()
    {
        const string legacyJson = """
            {
              "PrimaryMonitorDevicePath": "PRI",
              "ActiveDevicePathsBefore": ["PRI"],
              "TargetMonitorDevicePath": "VDD",
              "TargetEdidMfg": 1,
              "TargetEdidProd": 2,
              "OwnerPid": 123,
              "OwnerProcessName": "SideSpan.Host",
              "StartedAtUtc": "2026-01-01T00:00:00+00:00",
              "SunshineManaged": true,
              "SunshinePid": 456
            }
            """;
        var marker = JsonSerializer.Deserialize<RecoveryMarker>(legacyJson);
        Assert.NotNull(marker);
        Assert.True(marker!.OwnedVddActivation);
        Assert.Null(marker.PrivateSunshineExePath);
    }

    [Fact]
    public async Task UnexpectedSunshineExit_And_VddPatrol_And_ByeSleepTimeout()
    {
        var disp = new FakeDisplayManager();
        var host = new FakeStreamHost(disp.OrderLog, NewLogPath());
        var hb = new FakeHeartbeat();
        using var coord = new SideSpanHostCoordinator(disp, host, hb, new CoordinatorOptions(
            "HOST-UUID",
            VddPollInterval: TimeSpan.FromMilliseconds(40),
            GuidVerifyTimeout: TimeSpan.FromMilliseconds(500),
            CachedVddMonitorPath: VddPath,
            CachedVddSunshineOutputName: VddGuid));
        await coord.StartAsync();
        await WaitForStreamingAckAsync(hb);

        host.TriggerUnexpectedExit(4321);
        await WaitUntilAsync(() => !disp.IsActive && hb.VddLostReasons.Contains("sunshine_exited"));
        Assert.Contains("sunshine_exited", hb.VddLostReasons);

        await WaitForStreamingAckAsync(hb, 10);
        disp.IsActive = false;
        await WaitUntilAsync(() => hb.VddLostReasons.Contains("display_gone"));
        Assert.False(host.IsRunning);

        await WaitForStreamingAckAsync(hb, 20);
        disp.OrderLog.Clear();
        await hb.SendByeAsync();
        Assert.Equal(["sunshine_stop", "display_restore", "marker_delete"], disp.OrderLog);

        await WaitForStreamingAckAsync(hb, 30);
        await hb.SendSleepAsync();
        Assert.False(disp.IsActive);

        await WaitForStreamingAckAsync(hb, 40);
        await hb.SendTimeoutAsync();
        Assert.False(disp.IsActive);
    }
}
