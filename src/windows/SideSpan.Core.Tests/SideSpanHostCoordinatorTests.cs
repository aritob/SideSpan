using System.Net;
using SideSpan.Core.Display;
using SideSpan.Core.Network;
using SideSpan.Core.Orchestration;
using SideSpan.Core.Streaming;
using Xunit;

namespace SideSpan.Core.Tests;

public sealed class SideSpanHostCoordinatorTests
{
    private sealed class FakeDisplayManager : IDisplayManager
    {
        public bool EnableSucceeds { get; set; } = true;
        public bool IsActive { get; set; }
        public int EnableCalls { get; private set; }
        public int RestoreCalls { get; private set; }
        public int StaleRecoverCalls { get; private set; }
        public RecoveryMarker? StoredMarker { get; set; }
        public List<string> OrderLog { get; } = [];

        public static DisplayEntry MakeTarget(string path = @"\\?\DISPLAY#MTT1337#TEST") => new(
            0, true, true, @"\\.\DISPLAY19", "adapter", path, "VDD", 0x9436, 0x1337,
            0, 256, 1, 0, 0, 0, 2560, 1600, 2560, 0, 60, 1, 1, 1, 0, false, 168, 168);

        public IReadOnlyList<DisplayEntry> EnumerateActive() => IsActive ? [MakeTarget()] : [];
        public IReadOnlyList<DisplayEntry> EnumerateAll() => [MakeTarget()];
        public bool IsVirtualDisplayActive(string? monitorDevicePath = null, string? matchSubstring = null) => IsActive;

        public DisplayEnableResult EnsureVirtualDisplayActive(DisplayEnableOptions options)
        {
            EnableCalls++;
            OrderLog.Add("display_enable");
            if (!EnableSucceeds)
                return new DisplayEnableResult(false, false, 87, -1, null, "failed");
            IsActive = true;
            return new DisplayEnableResult(true, false, 0, 0, MakeTarget(), "ok");
        }

        public RecoveryMarker CreateMarkerForTarget(DisplayEntry target, bool sunshineManaged, int? sunshinePid)
            => new("PRIMARY", ["PRIMARY"], target.MonitorDevicePath, target.EdidManufactureId, target.EdidProductCodeId, 100, "test", DateTimeOffset.UtcNow, sunshineManaged, sunshinePid);

        public SemanticRestoreResult RestoreFromMarker(RecoveryMarker marker, bool rescueWindows = true)
        {
            RestoreCalls++;
            OrderLog.Add("display_restore");
            IsActive = false;
            return new SemanticRestoreResult(true, 0, 0, 50, false, 165.04, [], "ok");
        }

        public RecoveryMarker? TryReadRecoveryMarker() => StoredMarker;
        public void WriteRecoveryMarker(RecoveryMarker marker) { StoredMarker = marker; OrderLog.Add("marker_write"); }
        public void DeleteRecoveryMarker() { StoredMarker = null; OrderLog.Add("marker_delete"); }

        public SemanticRestoreResult? RecoverStaleMarkerIfAny()
        {
            if (StoredMarker == null) return null;
            StaleRecoverCalls++;
            StoredMarker = null;
            return new SemanticRestoreResult(true, 0, 0, 40, false, 165.04, [], "stale_recovered");
        }
    }

    private sealed class FakeStreamHost(List<string> orderLog) : IStreamHostController
    {
        public bool IsRunning { get; set; }
        public bool StartedWithoutVdd { get; set; }
        public bool StayRunningOnStart { get; set; } = true;
        public int StartDelayMs { get; set; }
        public Exception? StartException { get; set; }
        public int? ProcessId => IsRunning ? 4321 : null;
        public int BasePort => 48989;
        public int HttpsPort => 48984;
        public int WebUiPort => 48990;
        public string SunshineLogPath => "";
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
            orderLog.Add("sunshine_start");
            if (StartDelayMs > 0)
                await Task.Delay(StartDelayMs, ct);
            if (StartException != null)
                throw StartException;
            StartedWithoutVdd = false;
            IsRunning = StayRunningOnStart;
        }

        public Task StopAsync(bool graceful = true, CancellationToken ct = default)
        {
            StopCalls++;
            orderLog.Add("sunshine_stop");
            IsRunning = false;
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

        public Task<HeartbeatAckPayload?> SendHbAsync(long seq, bool wantStream)
            => HeartbeatReceived!.Invoke(new HeartbeatMessageEvent(new HeartbeatPacket("hb", seq, "s1", wantStream), new IPEndPoint(IPAddress.Loopback, 1234), false));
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

    [Fact]
    public async Task P0Gate_AckWaitsUntilVddAndSunshineAreBothReady()
    {
        var disp = new FakeDisplayManager();
        var host = new FakeStreamHost(disp.OrderLog);
        var hb = new FakeHeartbeat();
        using var coord = new SideSpanHostCoordinator(disp, host, hb, new CoordinatorOptions("HOST-UUID", VddPollInterval: TimeSpan.FromSeconds(10)));
        await coord.StartAsync();

        var ack = await WaitForStreamingAckAsync(hb);
        Assert.NotNull(ack);
        Assert.True(ack.VddActive);
        Assert.True(ack.StreamReady);
        Assert.Equal(HostState.Streaming, coord.State);
        Assert.Equal(@"\\.\DISPLAY19", host.LastOutputName);
        Assert.Equal(["display_enable", "marker_write", "sunshine_start", "marker_write"], disp.OrderLog);
    }

    [Fact]
    public async Task P0Gate_NeverReportsReadyWhenDisplayOrSunshineFails()
    {
        var disp = new FakeDisplayManager { EnableSucceeds = false };
        var host = new FakeStreamHost(disp.OrderLog);
        var hb = new FakeHeartbeat();
        using var coord = new SideSpanHostCoordinator(disp, host, hb, new CoordinatorOptions("HOST-UUID", VddPollInterval: TimeSpan.FromSeconds(10)));
        await coord.StartAsync();

        var ack = await hb.SendHbAsync(1, wantStream: true);
        await WaitUntilAsync(() => coord.State == HostState.Faulted);
        Assert.NotNull(ack);
        Assert.False(ack!.VddActive);
        Assert.False(ack.StreamReady);
        Assert.Equal(0, host.StartCalls);
        Assert.Equal(HostState.Faulted, coord.State);

        // Now display succeeds but Sunshine fails to stay up -> rollback VDD & ack false/false
        disp.EnableSucceeds = true;
        host.StayRunningOnStart = false;
        var ack2 = await hb.SendHbAsync(2, wantStream: true);
        await WaitUntilAsync(() => coord.State == HostState.Faulted && disp.RestoreCalls > 0);
        Assert.False(ack2!.VddActive);
        Assert.False(ack2.StreamReady);
        Assert.False(disp.IsActive);
        Assert.Null(disp.StoredMarker);
    }

    [Fact]
    public async Task SlowActivation_DoesNotBlockHeartbeatOrSelfTimeout()
    {
        var disp = new FakeDisplayManager();
        var host = new FakeStreamHost(disp.OrderLog) { StartDelayMs = 1200 };
        using var hbServer = new HeartbeatServer(
            bindV4: IPAddress.Loopback,
            bindV6: null,
            port: 0,
            timeout: TimeSpan.FromMilliseconds(500));

        using var coord = new SideSpanHostCoordinator(disp, host, hbServer, new CoordinatorOptions("HOST-UUID", VddPollInterval: TimeSpan.FromSeconds(10)));
        await coord.StartAsync();
        hbServer.Start();

        using var udp = new System.Net.Sockets.UdpClient(System.Net.Sockets.AddressFamily.InterNetwork);
        var ep = new IPEndPoint(IPAddress.Loopback, hbServer.BoundPortV4);
        bool sawNotReady = false;
        bool sawReady = false;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        long seq = 1;

        while (sw.ElapsedMilliseconds < 3000 && !sawReady)
        {
            byte[] payload = System.Text.Encoding.UTF8.GetBytes($$"""{"type":"hb","seq":{{seq++}},"sessionId":"slow-1","wantStream":true}""" + "\n");
            await udp.SendAsync(payload, ep);
            using var cts = new CancellationTokenSource(300);
            var recv = await udp.ReceiveAsync(cts.Token);
            string json = System.Text.Encoding.UTF8.GetString(recv.Buffer);
            if (json.Contains("\"streamReady\":false")) sawNotReady = true;
            if (json.Contains("\"vddActive\":true") && json.Contains("\"streamReady\":true")) sawReady = true;
            if (!sawReady) await Task.Delay(150);
        }

        Assert.True(sawNotReady, "Expected immediate non-blocking ack(streamReady:false) during slow activation.");
        Assert.True(sawReady, "Slow activation should finish without self-timeout teardown.");
        Assert.Equal(1, disp.EnableCalls);
        Assert.Equal(0, disp.RestoreCalls);
        Assert.Equal(HostState.Streaming, coord.State);
        await hbServer.StopAsync();
    }

    [Fact]
    public async Task ActivationException_RollsBackAlreadyEnabledVddAndDeletesMarker()
    {
        var disp = new FakeDisplayManager();
        var host = new FakeStreamHost(disp.OrderLog) { StartException = new InvalidOperationException("API timeout") };
        var hb = new FakeHeartbeat();
        using var coord = new SideSpanHostCoordinator(disp, host, hb, new CoordinatorOptions("HOST-UUID", VddPollInterval: TimeSpan.FromSeconds(10)));
        await coord.StartAsync();

        var ack = await hb.SendHbAsync(1, wantStream: true);
        await WaitUntilAsync(() => coord.State == HostState.Faulted && disp.RestoreCalls == 1);

        Assert.False(ack!.StreamReady);
        Assert.Equal(1, disp.EnableCalls);
        Assert.Equal(1, disp.RestoreCalls);
        Assert.False(disp.IsActive);
        Assert.Null(disp.StoredMarker);
        Assert.Equal(HostState.Faulted, coord.State);
    }

    [Fact]
    public async Task Startup_RecoversStaleMarker()
    {
        var disp = new FakeDisplayManager
        {
            StoredMarker = new RecoveryMarker("PRI", ["PRI"], "VDD", 1, 2, 99999, "dead", DateTimeOffset.UtcNow, true, null)
        };
        var host = new FakeStreamHost(disp.OrderLog);
        var hb = new FakeHeartbeat();
        using var coord = new SideSpanHostCoordinator(disp, host, hb, new CoordinatorOptions("HOST-UUID", VddPollInterval: TimeSpan.FromSeconds(10)));
        await coord.StartAsync();

        Assert.Equal(1, disp.StaleRecoverCalls);
        Assert.Null(disp.StoredMarker);
    }

    [Fact]
    public async Task UnexpectedSunshineExit_ImmediatelyPushesVddLostAndRestores()
    {
        var disp = new FakeDisplayManager();
        var host = new FakeStreamHost(disp.OrderLog);
        var hb = new FakeHeartbeat();
        using var coord = new SideSpanHostCoordinator(disp, host, hb, new CoordinatorOptions("HOST-UUID", VddPollInterval: TimeSpan.FromSeconds(10)));
        await coord.StartAsync();
        await WaitForStreamingAckAsync(hb);

        host.TriggerUnexpectedExit(4321);
        await WaitUntilAsync(() => !disp.IsActive && hb.VddLostReasons.Count > 0);

        Assert.Contains("sunshine_exited", hb.VddLostReasons);
        Assert.False(disp.IsActive);
        Assert.Null(disp.StoredMarker);
        Assert.Equal(HostState.WaitingForMac, coord.State);
    }

    [Fact]
    public async Task VddPatrol_DetectsVanishedDisplayAndStopsSunshine()
    {
        var disp = new FakeDisplayManager();
        var host = new FakeStreamHost(disp.OrderLog);
        var hb = new FakeHeartbeat();
        using var coord = new SideSpanHostCoordinator(disp, host, hb, new CoordinatorOptions("HOST-UUID", VddPollInterval: TimeSpan.FromMilliseconds(40)));
        await coord.StartAsync();
        await WaitForStreamingAckAsync(hb);

        disp.IsActive = false; // Simulate driver drop / unplug
        await WaitUntilAsync(() => hb.VddLostReasons.Count > 0);

        Assert.Contains("display_gone", hb.VddLostReasons);
        Assert.False(host.IsRunning);
        Assert.Null(disp.StoredMarker);
    }

    [Fact]
    public async Task ByeSleepTimeoutAndManualRestore_StopSunshineBeforeDeactivatingVdd()
    {
        var disp = new FakeDisplayManager();
        var host = new FakeStreamHost(disp.OrderLog);
        var hb = new FakeHeartbeat();
        using var coord = new SideSpanHostCoordinator(disp, host, hb, new CoordinatorOptions("HOST-UUID", VddPollInterval: TimeSpan.FromSeconds(10)));
        await coord.StartAsync();

        await WaitForStreamingAckAsync(hb, 1);
        disp.OrderLog.Clear();
        await hb.SendByeAsync();
        Assert.Equal(["sunshine_stop", "display_restore", "marker_delete"], disp.OrderLog);

        await WaitForStreamingAckAsync(hb, 10);
        await hb.SendSleepAsync();
        Assert.False(disp.IsActive);

        await WaitForStreamingAckAsync(hb, 20);
        await hb.SendTimeoutAsync();
        Assert.False(disp.IsActive);

        await WaitForStreamingAckAsync(hb, 30);
        await coord.RestorePrimaryAsync();
        Assert.False(disp.IsActive);
        Assert.Contains("manual_restore", hb.VddLostReasons);
    }

    [Fact]
    public async Task PushedReadyAck_AndCachedGuidAvoidsRebind_AndEncoderParser()
    {
        var disp = new FakeDisplayManager();
        var host = new FakeStreamHost(disp.OrderLog);
        var hb = new FakeHeartbeat();
        using var coord = new SideSpanHostCoordinator(
            disp, host, hb,
            new CoordinatorOptions(
                "HOST-UUID",
                VddPollInterval: TimeSpan.FromSeconds(10),
                CachedVddMonitorPath: @"\\?\DISPLAY#MTT1337#TEST",
                CachedVddSunshineOutputName: "{5eb52002-659f-5729-bdd8-9cdc4efd1bf5}"));
        await coord.StartAsync();

        var ack = await WaitForStreamingAckAsync(hb);
        Assert.True(ack.StreamReady);
        Assert.Equal("{5eb52002-659f-5729-bdd8-9cdc4efd1bf5}", host.LastOutputName);
        Assert.Single(hb.PushedAcks);
        Assert.True(hb.PushedAcks[0].StreamReady);

        // Stale cache with different MonitorDevicePath must NOT be used
        var disp2 = new FakeDisplayManager();
        var host2 = new FakeStreamHost(disp2.OrderLog);
        var hb2 = new FakeHeartbeat();
        using var coord2 = new SideSpanHostCoordinator(
            disp2, host2, hb2,
            new CoordinatorOptions(
                "HOST-UUID",
                VddPollInterval: TimeSpan.FromSeconds(10),
                CachedVddMonitorPath: @"\\?\DISPLAY#OTHER#OLD",
                CachedVddSunshineOutputName: "{00000000-0000-0000-0000-000000000000}"));
        await coord2.StartAsync();
        await WaitForStreamingAckAsync(hb2);
        Assert.Equal(@"\\.\DISPLAY19", host2.LastOutputName);

        // Encoder parser branches
        Assert.Equal("nvenc", SunshineConfigBuilder.ParsePreferredEncoderFromDxgiOutput("Device Vendor ID : 0x000010DE\nDevice Name : NVIDIA GeForce RTX 4060"));
        Assert.Null(SunshineConfigBuilder.ParsePreferredEncoderFromDxgiOutput("Device Vendor ID : 0x00008086\nDevice Name : Intel(R) UHD Graphics"));
        Assert.Null(SunshineConfigBuilder.ParsePreferredEncoderFromDxgiOutput(""));
    }
}
