using System.Net;
using System.Net.Sockets;
using System.Text;
using SideSpan.Core.Network;
using Xunit;

namespace SideSpan.Core.Tests;

public sealed class HeartbeatServerTests
{
    [Fact]
    public async Task ProbeDoesNotStealPushOrPreventOwnerTimeout()
    {
        using var server = new HeartbeatServer(IPAddress.Loopback, null, 0, TimeSpan.FromMilliseconds(450));
        var timeout = new TaskCompletionSource<TimeSpan>();
        server.HeartbeatTimedOut += elapsed => { timeout.TrySetResult(elapsed); return Task.CompletedTask; };
        server.HeartbeatReceived += evt => Task.FromResult<HeartbeatAckPayload?>(
            new(evt.Packet.Seq, false, false, 48989, 48984, "HOST", "waitingformac"));
        server.Start();
        using var owner = new UdpClient(AddressFamily.InterNetwork);
        using var probe = new UdpClient(AddressFamily.InterNetwork);
        var endpoint = new IPEndPoint(IPAddress.Loopback, server.BoundPortV4);
        await owner.SendAsync("""{"type":"hb","sessionId":"owner","wantStream":true}"""u8.ToArray(), endpoint);
        await owner.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(2));
        var ping = """{"type":"hb","sessionId":"probe","wantStream":false}"""u8.ToArray();
        await probe.SendAsync(ping, endpoint);
        Assert.Contains("HOST", Encoding.UTF8.GetString((await probe.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(2))).Buffer));
        await server.BroadcastVddLostAsync("test");
        Assert.Contains("owner", Encoding.UTF8.GetString((await owner.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(2))).Buffer));
        for (int i = 0; i < 10 && !timeout.Task.IsCompleted; i++)
        {
            await probe.SendAsync(ping, endpoint);
            await Task.Delay(100);
        }
        Assert.True(timeout.Task.IsCompletedSuccessfully);
        await server.StopAsync();
    }

    [Fact]
    public async Task SeparateV4AndV6Sockets_BothAckHeartbeat()
    {
        using var server = new HeartbeatServer(
            bindV4: IPAddress.Loopback,
            bindV6: IPAddress.IPv6Loopback,
            port: 0,
            timeout: TimeSpan.FromSeconds(5));

        server.HeartbeatReceived += evt => Task.FromResult<HeartbeatAckPayload?>(
            new HeartbeatAckPayload(evt.Packet.Seq, true, true, 48989, 48984, "TEST-UUID", "streaming"));

        server.Start();
        Assert.True(server.BoundPortV4 > 0);
        Assert.True(server.BoundPortV6 > 0);

        // IPv4 probe
        using (var c4 = new UdpClient(AddressFamily.InterNetwork))
        {
            byte[] hb = Encoding.UTF8.GetBytes("""{"type":"hb","seq":7,"sessionId":"s1","wantStream":true}""" + "\n");
            await c4.SendAsync(hb, new IPEndPoint(IPAddress.Loopback, server.BoundPortV4));
            using var cts = new CancellationTokenSource(2000);
            var recv = await c4.ReceiveAsync(cts.Token);
            string json = Encoding.UTF8.GetString(recv.Buffer);
            Assert.Contains("\"type\":\"ack\"", json);
            Assert.Contains("\"seq\":7", json);
            Assert.Contains("\"vddActive\":true", json);
            Assert.Contains("\"streamReady\":true", json);
        }

        // IPv6 probe
        using (var c6 = new UdpClient(AddressFamily.InterNetworkV6))
        {
            byte[] hb = Encoding.UTF8.GetBytes("""{"type":"hb","seq":8,"sessionId":"s2","wantStream":true}""" + "\n");
            await c6.SendAsync(hb, new IPEndPoint(IPAddress.IPv6Loopback, server.BoundPortV6));
            using var cts = new CancellationTokenSource(2000);
            var recv = await c6.ReceiveAsync(cts.Token);
            string json = Encoding.UTF8.GetString(recv.Buffer);
            Assert.Contains("\"type\":\"ack\"", json);
            Assert.Contains("\"seq\":8", json);
        }

        await server.StopAsync();
    }

    [Fact]
    public async Task ByeSleepAndTimeout_FireExpectedEvents()
    {
        var byeTcs = new TaskCompletionSource<string>();
        var sleepTcs = new TaskCompletionSource<string>();
        var timeoutTcs = new TaskCompletionSource<TimeSpan>();

        using var server = new HeartbeatServer(
            bindV4: IPAddress.Loopback,
            bindV6: null,
            port: 0,
            timeout: TimeSpan.FromMilliseconds(350));

        server.HeartbeatReceived += evt => Task.FromResult<HeartbeatAckPayload?>(
            new HeartbeatAckPayload(evt.Packet.Seq, false, false, 48989, 48984, "UUID", "waitingformac"));
        server.ByeReceived += evt => { byeTcs.TrySetResult(evt.Packet.SessionId); return Task.CompletedTask; };
        server.SleepReceived += evt => { sleepTcs.TrySetResult(evt.Packet.SessionId); return Task.CompletedTask; };
        server.HeartbeatTimedOut += elapsed => { timeoutTcs.TrySetResult(elapsed); return Task.CompletedTask; };

        server.Start();
        using var client = new UdpClient(AddressFamily.InterNetwork);
        var ep = new IPEndPoint(IPAddress.Loopback, server.BoundPortV4);

        await client.SendAsync(Encoding.UTF8.GetBytes("""{"type":"hb","wantStream":true,"sessionId":"bye-1"}"""), ep);
        await client.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(2));
        await client.SendAsync(Encoding.UTF8.GetBytes("""{"type":"bye","sessionId":"stale"}"""), ep);
        await client.SendAsync(Encoding.UTF8.GetBytes("""{"type":"bye","sessionId":"bye-1"}""" + "\n"), ep);
        Assert.Equal("bye-1", await byeTcs.Task.WaitAsync(TimeSpan.FromSeconds(2)));

        await client.SendAsync(Encoding.UTF8.GetBytes("""{"type":"hb","wantStream":true,"sessionId":"sleep-1"}"""), ep);
        await client.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(2));
        await client.SendAsync(Encoding.UTF8.GetBytes("""{"type":"sleep","sessionId":"stale"}"""), ep);
        await client.SendAsync(Encoding.UTF8.GetBytes("""{"type":"sleep","sessionId":"sleep-1"}""" + "\n"), ep);
        Assert.Equal("sleep-1", await sleepTcs.Task.WaitAsync(TimeSpan.FromSeconds(2)));

        await client.SendAsync(Encoding.UTF8.GetBytes("""{"type":"hb","seq":1,"sessionId":"to-1","wantStream":true}""" + "\n"), ep);
        var elapsed = await timeoutTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(elapsed >= TimeSpan.FromMilliseconds(300));

        await server.StopAsync();
    }

    [Fact]
    public async Task BroadcastVddLost_SendsThreePackets()
    {
        using var server = new HeartbeatServer(bindV4: IPAddress.Loopback, bindV6: null, port: 0, timeout: TimeSpan.FromSeconds(5));
        server.HeartbeatReceived += evt => Task.FromResult<HeartbeatAckPayload?>(
            new HeartbeatAckPayload(evt.Packet.Seq, true, true, 48989, 48984, "UUID", "streaming"));
        server.Start();

        using var client = new UdpClient(AddressFamily.InterNetwork);
        var ep = new IPEndPoint(IPAddress.Loopback, server.BoundPortV4);
        await client.SendAsync(Encoding.UTF8.GetBytes("""{"type":"hb","seq":1,"sessionId":"s","wantStream":true}""" + "\n"), ep);
        _ = await client.ReceiveAsync(new CancellationTokenSource(2000).Token); // ACK

        await server.BroadcastVddLostAsync("display_gone");

        for (int i = 0; i < 3; i++)
        {
            var r = await client.ReceiveAsync(new CancellationTokenSource(2000).Token);
            string json = Encoding.UTF8.GetString(r.Buffer);
            Assert.Contains("\"type\":\"vdd_lost\"", json);
            Assert.Contains("\"reason\":\"display_gone\"", json);
        }

        await server.StopAsync();
    }
}
