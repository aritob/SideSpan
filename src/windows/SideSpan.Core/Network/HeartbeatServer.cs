using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using SideSpan.Core.Storage;

namespace SideSpan.Core.Network;

public sealed record HeartbeatPacket(
    string Type,
    long Seq,
    string SessionId,
    bool WantStream,
    int? Width = null,
    int? Height = null,
    int? Fps = null);

public sealed record HeartbeatAckPayload(
    long Seq,
    bool VddActive,
    bool StreamReady,
    int SunshinePort,
    int HttpsPort,
    string HostUuid,
    string State,
    int? ActiveWidth = null,
    int? ActiveHeight = null,
    int? ActiveFps = null);

public sealed record HeartbeatMessageEvent(
    HeartbeatPacket Packet,
    IPEndPoint RemoteEndPoint,
    bool IsIPv6);

public interface IHeartbeatChannel
{
    event Func<HeartbeatMessageEvent, Task<HeartbeatAckPayload?>>? HeartbeatReceived;
    event Func<HeartbeatMessageEvent, Task>? ByeReceived;
    event Func<HeartbeatMessageEvent, Task>? SleepReceived;
    event Func<TimeSpan, Task>? HeartbeatTimedOut;
    Task BroadcastVddLostAsync(string reason, CancellationToken ct = default);
    Task PushAckToActivePeerAsync(HeartbeatAckPayload ack, CancellationToken ct = default);
}

/// <summary>
/// Dual-stack UDP heartbeat & session control server (default port 48995).
/// Explicitly binds TWO separate sockets (AF_INET and AF_INET6) instead of DualMode ::
/// to avoid the APIPA 169.254.x.x ACK drop observed in PLAN005 D2.
/// </summary>
public sealed class HeartbeatServer : IHeartbeatChannel, IDisposable
{
    public const int DefaultPort = 48995;

    private IPAddress? _bindV4;
    private IPAddress? _bindV6;
    private readonly int _port;
    private readonly TimeSpan _timeout;
    private readonly DiagnosticLogger? _logger;
    private readonly SemaphoreSlim _rebindLock = new(1, 1);

    private Socket? _sockV4;
    private Socket? _sockV6;
    private CancellationTokenSource? _cts;
    private Task? _v4Task;
    private Task? _v6Task;
    private Task? _watchdogTask;

    private IPEndPoint? _activePeerV4;
    private IPEndPoint? _activePeerV6;
    private readonly SemaphoreSlim _dispatch = new(1, 1);
    private readonly object _peerLock = new();
    private long _lastHeartbeatTicks;
    private string _activeSessionId = "";
    private bool _hasActiveSession;
    private long _activeHighestSeq;
    private readonly Dictionary<string, long> _closedSessions = new(StringComparer.Ordinal);

    private bool AcceptPacket(HeartbeatPacket packet, IPEndPoint peer, bool ipv6)
    {
        lock (_peerLock)
        {
            string id = packet.SessionId;
            if (packet.Type is "hb" or "bye" or "sleep" && string.IsNullOrWhiteSpace(id))
                return false;
            foreach (var expired in _closedSessions.Where(p => Stopwatch.GetElapsedTime(p.Value) >= TimeSpan.FromMinutes(5)).Select(p => p.Key).ToArray())
                _closedSessions.Remove(expired);
            if (_closedSessions.ContainsKey(id))
            {
                _logger?.Debug("Heartbeat", "Ignored packet from closed session.");
                return false;
            }
            if (packet.Type is "bye" or "sleep")
            {
                RecordClosedSessionLocked(id);
                return _hasActiveSession && id == _activeSessionId;
            }
            if (packet.Type != "hb") return true;
            if (_hasActiveSession && id == _activeSessionId && packet.Seq < _activeHighestSeq)
                return false;
            if (!packet.WantStream) return true;
            if (_hasActiveSession && id != _activeSessionId) MarkSessionClosed();
            _activeSessionId = id;
            _activeHighestSeq = packet.Seq;
            if (ipv6) _activePeerV6 = peer;
            else _activePeerV4 = peer;
            _lastHeartbeatTicks = Stopwatch.GetTimestamp();
            _hasActiveSession = true;
            return true;
        }
    }
    private bool _disposed;

    public HeartbeatServer(
        IPAddress? bindV4,
        IPAddress? bindV6,
        int port = DefaultPort,
        TimeSpan? timeout = null,
        DiagnosticLogger? logger = null)
    {
        if (bindV4 == null && bindV6 == null)
            throw new ArgumentException("At least one of bindV4 or bindV6 must be specified.");
        if (bindV4 != null && bindV4.AddressFamily != AddressFamily.InterNetwork)
            throw new ArgumentException($"bindV4 must be AF_INET, got {bindV4.AddressFamily}.", nameof(bindV4));
        if (bindV6 != null && bindV6.AddressFamily != AddressFamily.InterNetworkV6)
            throw new ArgumentException($"bindV6 must be AF_INET6, got {bindV6.AddressFamily}.", nameof(bindV6));

        _bindV4 = bindV4;
        _bindV6 = bindV6;
        _port = port;
        _timeout = timeout ?? TimeSpan.FromMilliseconds(4000);
        _logger = logger;
    }

    public int BoundPortV4 => (_sockV4?.LocalEndPoint as IPEndPoint)?.Port ?? 0;
    public int BoundPortV6 => (_sockV6?.LocalEndPoint as IPEndPoint)?.Port ?? 0;
    public bool IsRunning => _cts != null && !_cts.IsCancellationRequested;

    public event Func<HeartbeatMessageEvent, Task<HeartbeatAckPayload?>>? HeartbeatReceived;
    public event Func<HeartbeatMessageEvent, Task>? ByeReceived;
    public event Func<HeartbeatMessageEvent, Task>? SleepReceived;
    public event Func<TimeSpan, Task>? HeartbeatTimedOut;

    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (IsRunning)
            return;

        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        if (_bindV4 != null)
        {
            _sockV4 = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            _sockV4.Bind(new IPEndPoint(_bindV4, _port));
            _v4Task = Task.Run(() => ReceiveLoopAsync(_sockV4, isV6: false, ct), ct);
            _logger?.Info("Heartbeat", $"Bound AF_INET socket on {_sockV4.LocalEndPoint}");
        }

        if (_bindV6 != null)
        {
            _sockV6 = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp);
            _sockV6.DualMode = false; // Explicitly separate AF_INET6 socket (never DualMode ::)
            _sockV6.Bind(new IPEndPoint(_bindV6, _port));
            _v6Task = Task.Run(() => ReceiveLoopAsync(_sockV6, isV6: true, ct), ct);
            _logger?.Info("Heartbeat", $"Bound AF_INET6 socket on {_sockV6.LocalEndPoint}");
        }

        _watchdogTask = Task.Run(() => TimeoutWatchdogAsync(ct), ct);
    }

    /// <summary>
    /// Hot-rebinds independent AF_INET and AF_INET6 sockets when direct Ethernet addresses change
    /// (e.g. PC booted unplugged on loopback, then Gigabit cable plugged in later).
    /// </summary>
    public async Task RebindAsync(IPAddress? newBindV4, IPAddress? newBindV6, CancellationToken ct = default)
    {
        if (newBindV4 == null && newBindV6 == null)
            throw new ArgumentException("At least one of newBindV4 or newBindV6 must be specified.");
        if (newBindV4 != null && newBindV4.AddressFamily != AddressFamily.InterNetwork)
            throw new ArgumentException($"newBindV4 must be AF_INET, got {newBindV4.AddressFamily}.", nameof(newBindV4));
        if (newBindV6 != null && newBindV6.AddressFamily != AddressFamily.InterNetworkV6)
            throw new ArgumentException($"newBindV6 must be AF_INET6, got {newBindV6.AddressFamily}.", nameof(newBindV6));

        await _rebindLock.WaitAsync(ct);
        try
        {
            if (Equals(_bindV4, newBindV4) && Equals(_bindV6, newBindV6) && IsRunning)
                return;

            _logger?.Info("Heartbeat", $"Hot-rebinding sockets: v4={_bindV4}->{newBindV4}, v6={_bindV6}->{newBindV6}");
            await StopAsync();
            _bindV4 = newBindV4;
            _bindV6 = newBindV6;
            try
            {
                Start();
            }
            catch (SocketException ex) when (newBindV4 != null && newBindV6 != null)
            {
                // IPv6 link-local can be briefly tentative right after wake; fall back to IPv4 so we stay reachable
                _logger?.Warn("Heartbeat", $"Dual bind failed ({ex.SocketErrorCode}); retrying with IPv4 only.");
                await StopAsync();
                _bindV6 = null;
                Start();
            }
        }
        finally
        {
            _rebindLock.Release();
        }
    }

    public IPAddress? BoundAddressV4 => _bindV4;
    public IPAddress? BoundAddressV6 => _bindV6;

    public async Task StopAsync()
    {
        var cts = _cts;
        if (cts == null)
            return;

        await cts.CancelAsync();
        _sockV4?.Dispose();
        _sockV6?.Dispose();
        _sockV4 = null;
        _sockV6 = null;

        var tasks = new[] { _v4Task, _v6Task, _watchdogTask }.Where(t => t != null).Cast<Task>().ToArray();
        try { await Task.WhenAll(tasks); } catch { }

        cts.Dispose();
        _cts = null;
        _v4Task = null;
        _v6Task = null;
        _watchdogTask = null;
    }

    public async Task BroadcastVddLostAsync(string reason, CancellationToken ct = default)
    {
        IPEndPoint? peerV4, peerV6;
        byte[] bytes;
        lock (_peerLock)
        {
            peerV4 = _activePeerV4;
            peerV6 = _activePeerV6;
            bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { type = "vdd_lost", reason, sessionId = _activeSessionId }) + "\n");
        }

        for (int i = 0; i < 3; i++)
        {
            if (peerV4 != null && _sockV4 != null)
                await TrySendAsync(_sockV4, bytes, peerV4, ct);
            if (peerV6 != null && _sockV6 != null)
                await TrySendAsync(_sockV6, bytes, peerV6, ct);
            if (i < 2)
                await Task.Delay(20, ct);
        }

        _logger?.Warn("Heartbeat", $"Broadcast vdd_lost x3 (reason={reason})");
    }

    /// <summary>
    /// Immediately pushes a readiness ack to the last active peer without waiting for the next 1 Hz heartbeat tick.
    /// </summary>
    public async Task PushAckToActivePeerAsync(HeartbeatAckPayload ack, CancellationToken ct = default)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(SerializeAck(ack));

        IPEndPoint? peerV4, peerV6;
        lock (_peerLock)
        {
            peerV4 = _activePeerV4;
            peerV6 = _activePeerV6;
        }

        if (peerV4 != null && _sockV4 != null)
            await TrySendAsync(_sockV4, bytes, peerV4, ct);
        if (peerV6 != null && _sockV6 != null)
            await TrySendAsync(_sockV6, bytes, peerV6, ct);
    }

    public static string SerializeAck(HeartbeatAckPayload ack)
    {
        var dict = new Dictionary<string, object?>
        {
            ["type"] = "ack",
            ["seq"] = ack.Seq,
            ["vddActive"] = ack.VddActive,
            ["streamReady"] = ack.StreamReady,
            ["sunshinePort"] = ack.SunshinePort,
            ["httpsPort"] = ack.HttpsPort,
            ["hostUuid"] = ack.HostUuid,
            ["state"] = ack.State
        };
        if (ack.ActiveWidth.HasValue) dict["activeWidth"] = ack.ActiveWidth.Value;
        if (ack.ActiveHeight.HasValue) dict["activeHeight"] = ack.ActiveHeight.Value;
        if (ack.ActiveFps.HasValue) dict["activeFps"] = ack.ActiveFps.Value;
        return JsonSerializer.Serialize(dict) + "\n";
    }

    private async Task ReceiveLoopAsync(Socket sock, bool isV6, CancellationToken ct)
    {
        byte[] buffer = new byte[2048];
        EndPoint template = isV6 ? new IPEndPoint(IPAddress.IPv6Any, 0) : new IPEndPoint(IPAddress.Any, 0);

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var res = await sock.ReceiveFromAsync(buffer, SocketFlags.None, template, ct);
                if (res.ReceivedBytes <= 0 || res.RemoteEndPoint is not IPEndPoint remoteEp)
                    continue;

                string text = Encoding.UTF8.GetString(buffer, 0, res.ReceivedBytes).Trim();
                var packet = ParsePacket(text);
                if (packet == null)
                    continue;

                var evt = new HeartbeatMessageEvent(packet, remoteEp, isV6);

                await _dispatch.WaitAsync(ct);
                try
                {
                    if (!AcceptPacket(packet, remoteEp, isV6)) continue;
                    switch (packet.Type)
                    {
                        case "hb":
                            var handler = HeartbeatReceived;
                            if (handler != null)
                            {
                                var ack = await handler.Invoke(evt);
                                if (ack != null)
                                {
                                    await TrySendAsync(sock, Encoding.UTF8.GetBytes(SerializeAck(ack)), remoteEp, ct);
                                }
                            }
                            break;

                        case "bye":
                            if (!TryClose(packet.SessionId)) break;
                            if (ByeReceived != null)
                                await ByeReceived.Invoke(evt);
                            break;

                        case "sleep":
                            if (!TryClose(packet.SessionId)) break;
                            if (SleepReceived != null)
                                await SleepReceived.Invoke(evt);
                            break;
                    }
                }
                finally { _dispatch.Release(); }
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { }
            catch (Exception ex)
            {
                _logger?.Warn("Heartbeat", $"Receive loop error (v6={isV6}): {ex.Message}");
            }
        }
    }

    private async Task TimeoutWatchdogAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(200, ct);
            await _dispatch.WaitAsync(ct);
            try
            {
                bool timedOut = false;
                TimeSpan elapsed = TimeSpan.Zero;

                lock (_peerLock)
                {
                    if (_hasActiveSession)
                    {
                        long last = Interlocked.Read(ref _lastHeartbeatTicks);
                        elapsed = Stopwatch.GetElapsedTime(last);
                        if (elapsed >= _timeout)
                        {
                            MarkSessionClosed();
                            timedOut = true;
                        }
                    }
                }

                if (timedOut && HeartbeatTimedOut != null)
                {
                    try { await HeartbeatTimedOut.Invoke(elapsed); }
                    catch (Exception ex) { _logger?.Error("Heartbeat", "Timeout handler failed", ex); }
                }
            }
            finally { _dispatch.Release(); }
        }
    }

    private bool TryClose(string id)
    {
        lock (_peerLock)
        {
            if (string.IsNullOrWhiteSpace(id) || !_hasActiveSession || id != _activeSessionId) return false;
            MarkSessionClosed();
            return true;
        }
    }

    private void RecordClosedSessionLocked(string id)
    {
        if (!_closedSessions.ContainsKey(id) && _closedSessions.Count >= 128)
            _closedSessions.Remove(_closedSessions.MinBy(pair => pair.Value).Key);
        _closedSessions[id] = Stopwatch.GetTimestamp();
    }

    public void MarkSessionClosed()
    {
        lock (_peerLock)
        {
            if (_hasActiveSession && _activeSessionId.Length != 0)
            {
                RecordClosedSessionLocked(_activeSessionId);
            }
            _hasActiveSession = false;
            _activePeerV4 = _activePeerV6 = null;
        }
    }

    public static HeartbeatPacket? ParsePacket(string jsonLine)
    {
        if (string.IsNullOrWhiteSpace(jsonLine))
            return null;
        try
        {
            using var doc = JsonDocument.Parse(jsonLine);
            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var typeProp) || typeProp.ValueKind != JsonValueKind.String)
                return null;

            string type = typeProp.GetString()!.ToLowerInvariant();
            long seq = root.TryGetProperty("seq", out var seqProp) && seqProp.TryGetInt64(out long s) ? s : 0;
            string sid = root.TryGetProperty("sessionId", out var sidProp) && sidProp.ValueKind == JsonValueKind.String ? (sidProp.GetString() ?? "").Trim() : "";
            bool want = root.TryGetProperty("wantStream", out var wProp) && wProp.ValueKind == JsonValueKind.True;
            int? width = root.TryGetProperty("width", out var wp) && wp.TryGetInt32(out int wVal) && wVal >= 640 && wVal <= 7680 ? wVal : null;
            int? height = root.TryGetProperty("height", out var hp) && hp.TryGetInt32(out int hVal) && hVal >= 480 && hVal <= 4320 ? hVal : null;
            int? fps = root.TryGetProperty("fps", out var fp) && fp.TryGetInt32(out int fVal) && fVal >= 24 && fVal <= 240 ? fVal : null;
            return new HeartbeatPacket(type, seq, sid, want, width, height, fps);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static async Task TrySendAsync(Socket sock, byte[] payload, EndPoint ep, CancellationToken ct)
    {
        try { await sock.SendToAsync(payload, SocketFlags.None, ep, ct); }
        catch { }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        try { StopAsync().GetAwaiter().GetResult(); } catch { }
        _dispatch.Dispose();
        _rebindLock.Dispose();
    }
}
