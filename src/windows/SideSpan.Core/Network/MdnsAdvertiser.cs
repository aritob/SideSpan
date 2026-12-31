using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using SideSpan.Core.Storage;

namespace SideSpan.Core.Network;

public sealed record MdnsServiceOptions(
    string? PreferredAdapterName,
    string HostName,
    string HostUuid,
    int HttpPort = 48989,
    int HttpsPort = 48984,
    int HeartbeatPort = 48995);

/// <summary>
/// Pure managed RFC 6762 / 6763 mDNS responder/announcer for _sidespan._udp.local.
/// Filters incoming packets using IPPacketInformation.Interface so Wi-Fi queries are strictly dropped.
/// TXT records carry non-sensitive discovery metadata only (ZERO passwords, PINs, or private keys).
/// </summary>
public sealed class MdnsAdvertiser : IDisposable
{
    public static string HostLabel(string name)
    {
        var label = new string(name.Take(63).Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').ToArray()).Trim('-');
        return label.Length == 0 ? "SideSpan" : label;
    }

    public const string ServiceType = "_sidespan._udp.local";
    private const int MdnsPort = 5353;
    private static readonly IPAddress MdnsV4 = IPAddress.Parse("224.0.0.251");
    private static readonly IPAddress MdnsV6 = IPAddress.Parse("ff02::fb");

    private readonly MdnsServiceOptions _options;
    private readonly DiagnosticLogger? _logger;
    private CancellationTokenSource? _cts;
    private Task? _loopTask;

    public MdnsAdvertiser(MdnsServiceOptions options, DiagnosticLogger? logger = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = logger;
    }

    public bool IsRunning => _loopTask is { IsCompleted: false };

    /// <summary>
    /// Interface guard used to drop multicast queries arriving on non-direct interfaces (e.g. Wi-Fi).
    /// </summary>
    public static bool ShouldAcceptPacket(int expectedIfIndex, int receivedIfIndex)
        => expectedIfIndex > 0 && receivedIfIndex == expectedIfIndex;

    public void Start()
    {
        if (IsRunning)
            return;

        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _loopTask = Task.Run(() => RunLoop(ct), ct);
    }

    public async Task StopAsync()
    {
        var cts = _cts;
        var task = _loopTask;
        if (cts == null || task == null)
            return;

        await cts.CancelAsync();
        try { await task; } catch (OperationCanceledException) { }
        cts.Dispose();
        _cts = null;
        _loopTask = null;
    }

    private string? _preferred;
    private int _revision;

    public void ReconfigureAdapter(string? preferredAdapterName)
    {
        Volatile.Write(ref _preferred, preferredAdapterName);
        Interlocked.Increment(ref _revision);
    }

    private void RunLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            int revision = Volatile.Read(ref _revision);
            var adapter = DirectAdapterSelector.FindDirectAdapter(revision == 0 ? _options.PreferredAdapterName : Volatile.Read(ref _preferred));
            if (adapter is not { IsUp: true })
            {
                for (int i = 0; i < 20 && revision == Volatile.Read(ref _revision) && !ct.IsCancellationRequested; i++)
                    ct.WaitHandle.WaitOne(100);
                continue;
            }
            Advertise(adapter, revision, ct);
        }
    }

    private void Advertise(DirectAdapterInfo adapter, int revision, CancellationToken ct)
    {
        string instanceName = $"{HostLabel(_options.HostName)}.{ServiceType}";
        string hostTarget = $"{HostLabel(_options.HostName)}.local";
        int ifIndexV4 = adapter.IfIndexV4;
        int ifIndexV6 = adapter.IfIndexV6 > 0 ? adapter.IfIndexV6 : adapter.IfIndexV4;

        using Socket? sockV4 = CreateV4Socket(ifIndexV4);
        using Socket? sockV6 = CreateV6Socket(ifIndexV6);

        string lastAddrKey = "";
        IPAddress? lastV4 = null;
        IPAddress? lastV6 = null;
        var swAnnounce = System.Diagnostics.Stopwatch.StartNew();

        bool changedAdapter = false;
        void RefreshAndAnnounce(bool force)
        {
            var current = DirectAdapterSelector.FindDirectAdapter(revision == 0 ? _options.PreferredAdapterName : Volatile.Read(ref _preferred));
            if (current is not { IsUp: true } || current.Name != adapter.Name ||
                current.IfIndexV4 != adapter.IfIndexV4 || current.IfIndexV6 != adapter.IfIndexV6)
            {
                changedAdapter = true;
                return;
            }

            string key = $"{current.IsUp}|{current.IPv4Address}|{current.IPv6LinkLocalAddress}";
            bool changed = key != lastAddrKey;
            if (changed)
            {
                lastAddrKey = key;
                lastV4 = current.IPv4Address;
                lastV6 = current.IPv6LinkLocalAddress;
                _logger?.Info("mDNS", $"Adapter '{current.Name}' up={current.IsUp} ipv4={lastV4?.ToString() ?? "none"} ipv6={lastV6?.ToString() ?? "none"}");

                if (current.IsUp && sockV4 != null && ifIndexV4 > 0)
                    TryRejoinV4(sockV4, ifIndexV4);
                if (current.IsUp && sockV6 != null && ifIndexV6 > 0)
                    TryRejoinV6(sockV6, ifIndexV6);
            }

            if ((changed || force) && current.IsUp && (lastV4 != null || lastV6 != null))
            {
                byte[] pkt = BuildAnnouncement(
                    instanceName, ServiceType, hostTarget,
                    _options.HttpPort, _options.HttpsPort, _options.HeartbeatPort,
                    _options.HostUuid, lastV4, lastV6);
                if (lastV4 != null) TrySend(sockV4, pkt, new IPEndPoint(MdnsV4, MdnsPort));
                if (lastV6 != null) TrySend(sockV6, pkt, new IPEndPoint(MdnsV6, MdnsPort));
                swAnnounce.Restart();
            }
        }

        RefreshAndAnnounce(force: true);
        byte[] buf = new byte[1500];

        while (!changedAdapter && revision == Volatile.Read(ref _revision) && !ct.IsCancellationRequested)
        {
            PollAndRespond(sockV4, buf, instanceName, hostTarget, ifIndexV4, isV6: false, () => (lastV4, lastV6));
            PollAndRespond(sockV6, buf, instanceName, hostTarget, ifIndexV6, isV6: true, () => (lastV4, lastV6));

            if (swAnnounce.ElapsedMilliseconds >= 1000)
                RefreshAndAnnounce(force: swAnnounce.ElapsedMilliseconds >= 2000);
        }
    }

    private Socket? CreateV4Socket(int ifIndex)
    {
        if (ifIndex <= 0)
            return null;
        try
        {
            var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            s.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            s.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.PacketInformation, true);
            s.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, IPAddress.HostToNetworkOrder(ifIndex));
            s.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 255);
            s.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastLoopback, true);
            s.Bind(new IPEndPoint(IPAddress.Any, MdnsPort));
            TryRejoinV4(s, ifIndex);
            return s;
        }
        catch (Exception ex)
        {
            _logger?.Warn("mDNS", $"IPv4 socket init failed: {ex.Message}");
            return null;
        }
    }

    private Socket? CreateV6Socket(int ifIndex)
    {
        if (ifIndex <= 0)
            return null;
        try
        {
            var s = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp);
            s.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            s.SetSocketOption(SocketOptionLevel.IPv6, SocketOptionName.PacketInformation, true);
            s.SetSocketOption(SocketOptionLevel.IPv6, SocketOptionName.MulticastInterface, ifIndex);
            s.SetSocketOption(SocketOptionLevel.IPv6, SocketOptionName.MulticastTimeToLive, 255);
            s.SetSocketOption(SocketOptionLevel.IPv6, SocketOptionName.MulticastLoopback, true);
            s.Bind(new IPEndPoint(IPAddress.IPv6Any, MdnsPort));
            TryRejoinV6(s, ifIndex);
            return s;
        }
        catch (Exception ex)
        {
            _logger?.Warn("mDNS", $"IPv6 socket init failed: {ex.Message}");
            return null;
        }
    }

    private static void TryRejoinV4(Socket sock, int ifIndex)
    {
        try { sock.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.DropMembership, new MulticastOption(MdnsV4, ifIndex)); } catch { }
        try
        {
            sock.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, IPAddress.HostToNetworkOrder(ifIndex));
            sock.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership, new MulticastOption(MdnsV4, ifIndex));
        }
        catch { }
    }

    private static void TryRejoinV6(Socket sock, int ifIndex)
    {
        try { sock.SetSocketOption(SocketOptionLevel.IPv6, SocketOptionName.DropMembership, new IPv6MulticastOption(MdnsV6, ifIndex)); } catch { }
        try
        {
            sock.SetSocketOption(SocketOptionLevel.IPv6, SocketOptionName.MulticastInterface, ifIndex);
            sock.SetSocketOption(SocketOptionLevel.IPv6, SocketOptionName.AddMembership, new IPv6MulticastOption(MdnsV6, ifIndex));
        }
        catch { }
    }

    private void PollAndRespond(
        Socket? sock,
        byte[] buf,
        string instanceName,
        string hostTarget,
        int expectedIfIndex,
        bool isV6,
        Func<(IPAddress? v4, IPAddress? v6)> getAddrs)
    {
        if (sock == null)
            return;

        try
        {
            if (!sock.Poll(100_000, SelectMode.SelectRead))
                return;

            EndPoint remoteEp = isV6 ? new IPEndPoint(IPAddress.IPv6Any, 0) : new IPEndPoint(IPAddress.Any, 0);
            SocketFlags flags = SocketFlags.None;
            int n = sock.ReceiveMessageFrom(buf, 0, buf.Length, ref flags, ref remoteEp, out IPPacketInformation pktInfo);
            if (n < 12)
                return;

            // Strict interface filter: drop multicast queries coming from Wi-Fi / non-target adapters!
            if (!ShouldAcceptPacket(expectedIfIndex, pktInfo.Interface))
                return;

            if (!IsMatchingQuery(buf, n, instanceName, hostTarget, out bool wantUnicast))
                return;

            var (v4, v6) = getAddrs();
            if (v4 == null && v6 == null)
                return;

            byte[] resp = BuildAnnouncement(
                instanceName, ServiceType, hostTarget,
                _options.HttpPort, _options.HttpsPort, _options.HeartbeatPort,
                _options.HostUuid, v4, v6);
            EndPoint targetEp = wantUnicast
                ? remoteEp
                : (isV6 ? new IPEndPoint(MdnsV6, MdnsPort) : new IPEndPoint(MdnsV4, MdnsPort));
            TrySend(sock, resp, targetEp);
        }
        catch (SocketException) { }
        catch (ObjectDisposedException) { }
    }

    public static bool IsMatchingQuery(byte[] buf, int length, string instanceName, string hostTarget, out bool wantUnicast)
    {
        wantUnicast = false;
        if (length < 12)
            return false;

        ushort hdrFlags = BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(2, 2));
        if ((hdrFlags & 0x8000) != 0)
            return false; // ignore responses

        ushort qdCount = BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(4, 2));
        int offset = 12;
        bool matched = false;

        for (int q = 0; q < qdCount && offset < length; q++)
        {
            string qname = ReadDnsName(buf, length, ref offset);
            if (offset + 4 > length)
                break;

            ushort qtype = BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(offset, 2));
            ushort qclass = BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(offset + 2, 2));
            offset += 4;

            if (qname.Equals(ServiceType, StringComparison.OrdinalIgnoreCase) ||
                qname.Equals(instanceName, StringComparison.OrdinalIgnoreCase) ||
                qname.Equals(hostTarget, StringComparison.OrdinalIgnoreCase) ||
                (qname.Equals("_services._dns-sd._udp.local", StringComparison.OrdinalIgnoreCase) && qtype == 12))
            {
                matched = true;
                if ((qclass & 0x8000) != 0)
                    wantUnicast = true;
            }
        }

        return matched;
    }

    public static byte[] BuildAnnouncement(
        string instanceName,
        string serviceType,
        string hostTarget,
        int httpPort,
        int httpsPort,
        int hbPort,
        string uuid,
        IPAddress? v4,
        IPAddress? v6)
    {
        using var ms = new MemoryStream();
        int anCount = 3; // PTR + SRV + TXT
        if (v4 != null) anCount++;
        if (v6 != null) anCount++;

        WriteU16(ms, 0);
        WriteU16(ms, 0x8400);
        WriteU16(ms, 0);
        WriteU16(ms, (ushort)anCount);
        WriteU16(ms, 0);
        WriteU16(ms, 0);

        // PTR
        WriteDnsName(ms, serviceType);
        WriteU16(ms, 12);
        WriteU16(ms, 1);
        WriteU32(ms, 120);
        byte[] ptrRdata = EncodeDnsName(instanceName);
        WriteU16(ms, (ushort)ptrRdata.Length);
        ms.Write(ptrRdata);

        // SRV
        WriteDnsName(ms, instanceName);
        WriteU16(ms, 33);
        WriteU16(ms, 0x8001);
        WriteU32(ms, 120);
        byte[] tgtBytes = EncodeDnsName(hostTarget);
        WriteU16(ms, (ushort)(6 + tgtBytes.Length));
        WriteU16(ms, 0);
        WriteU16(ms, 0);
        WriteU16(ms, (ushort)httpPort);
        ms.Write(tgtBytes);

        // TXT (strictly non-sensitive discovery metadata only)
        var txtItems = new[]
        {
            "ver=1",
            $"uuid={uuid}",
            $"port={httpPort}",
            $"https={httpsPort}",
            $"hb={hbPort}",
            "iface=eth",
            $"ipv4={v4?.ToString() ?? ""}",
            $"ipv6={StripScope(v6?.ToString() ?? "")}"
        };
        using var txtMs = new MemoryStream();
        foreach (var item in txtItems)
        {
            byte[] b = Encoding.UTF8.GetBytes(item);
            txtMs.WriteByte((byte)b.Length);
            txtMs.Write(b);
        }
        byte[] txtRdata = txtMs.ToArray();
        WriteDnsName(ms, instanceName);
        WriteU16(ms, 16);
        WriteU16(ms, 0x8001);
        WriteU32(ms, 120);
        WriteU16(ms, (ushort)txtRdata.Length);
        ms.Write(txtRdata);

        if (v4 != null)
        {
            WriteDnsName(ms, hostTarget);
            WriteU16(ms, 1);
            WriteU16(ms, 0x8001);
            WriteU32(ms, 60);
            WriteU16(ms, 4);
            ms.Write(v4.GetAddressBytes());
        }

        if (v6 != null)
        {
            var clean = IPAddress.Parse(StripScope(v6.ToString()));
            WriteDnsName(ms, hostTarget);
            WriteU16(ms, 28);
            WriteU16(ms, 0x8001);
            WriteU32(ms, 60);
            WriteU16(ms, 16);
            ms.Write(clean.GetAddressBytes());
        }

        return ms.ToArray();
    }

    private static void TrySend(Socket? sock, byte[] data, EndPoint ep)
    {
        if (sock == null) return;
        try { sock.SendTo(data, ep); } catch { }
    }

    private static string StripScope(string addr)
    {
        int i = addr.IndexOf('%');
        return i >= 0 ? addr[..i] : addr;
    }

    private static byte[] EncodeDnsName(string name)
    {
        using var ms = new MemoryStream();
        WriteDnsName(ms, name);
        return ms.ToArray();
    }

    private static void WriteDnsName(Stream s, string name)
    {
        foreach (var label in name.TrimEnd('.').Split('.'))
        {
            byte[] b = Encoding.UTF8.GetBytes(label);
            s.WriteByte((byte)b.Length);
            s.Write(b);
        }
        s.WriteByte(0);
    }

    private static string ReadDnsName(byte[] buf, int len, ref int offset)
    {
        var sb = new StringBuilder();
        int jumpedFrom = -1;
        int guard = 0;
        while (offset < len && guard++ < 64)
        {
            byte b = buf[offset];
            if (b == 0) { offset++; break; }
            if ((b & 0xC0) == 0xC0)
            {
                if (offset + 1 >= len) break;
                int ptr = ((b & 0x3F) << 8) | buf[offset + 1];
                if (jumpedFrom < 0) jumpedFrom = offset + 2;
                offset = ptr;
                continue;
            }
            offset++;
            if (offset + b > len) break;
            if (sb.Length > 0) sb.Append('.');
            sb.Append(Encoding.UTF8.GetString(buf, offset, b));
            offset += b;
        }
        if (jumpedFrom >= 0) offset = jumpedFrom;
        return sb.ToString();
    }

    private static void WriteU16(Stream s, ushort v)
    {
        Span<byte> b = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(b, v);
        s.Write(b);
    }

    private static void WriteU32(Stream s, uint v)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(b, v);
        s.Write(b);
    }

    public void Dispose()
    {
        try { StopAsync().GetAwaiter().GetResult(); } catch { }
    }
}
