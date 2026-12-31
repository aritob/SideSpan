using System.Net;
using System.Net.Sockets;
using System.Text;
using SideSpan.Core.Display;
using SideSpan.Core.Network;
using SideSpan.Core.Streaming;
using Xunit;

namespace SideSpan.Core.Tests;

public sealed class IntegrationPatchTests
{
    [Fact]
    public void SunshineOutputResolver_RequiresCurrentConfiguredOutputAndMapping()
    {
        const string guid = "{5eb52002-659f-5729-bdd8-9cdc4efd1bf5}";
        const string mapping = "\"device_id\": \"{5eb52002-659f-5729-bdd8-9cdc4efd1bf5}\", \"display_name\": \"\\\\\\\\.\\\\DISPLAY19\"";
        string[] invalid = [mapping, "config: 'output_name' = \n" + mapping,
            "config: 'output_name' = {b7c2e725-91c7-5461-bcd9-f9fa76829aaf}\n" + mapping,
            $"config: 'output_name' = {guid}\n", $"config: 'output_name' = {guid}\nconfig: 'output_name' = \n" + mapping];
        foreach (string slice in invalid)
        {
            Assert.Null(SunshineOutputResolver.VerifyBoundGuidFromSliceText(slice, @"\\.\DISPLAY19", guid));
            Assert.Null(SunshineOutputResolver.VerifyBoundGuidFromSliceText(slice, @"\\.\DISPLAY19", null));
        }
        Assert.Equal(guid, SunshineOutputResolver.VerifyBoundGuidFromSliceText($"config: 'output_name' = {guid}\n" + mapping, @"\\.\DISPLAY19", guid));
    }

    [Fact]
    public void SunshineOutputResolver_ParsesGuidStrictlyAndRejectsGdiFallback()
    {
        const string sampleLog = """
            [2026-12-29 14:07:48.838]: Info: config: 'output_name' = {5eb52002-659f-5729-bdd8-9cdc4efd1bf5}
            [2026-12-29 14:07:48.838]: Info: Display device:
                "device_id": "{5eb52002-659f-5729-bdd8-9cdc4efd1bf5}",
                "display_name": "\\\\.\\DISPLAY19",
                "device_id": "{b7c2e725-91c7-5461-bcd9-f9fa76829aaf}",
                "display_name": "\\\\.\\DISPLAY1",
            """;

        string tempLog = Path.Combine(Path.GetTempPath(), $"ss-out-{Guid.NewGuid():N}.log");
        try
        {
            File.WriteAllText(tempLog, sampleLog);
            var vdd = new DisplayEntry(
                0, true, true, @"\\.\DISPLAY19", "adapter", @"\\?\DISPLAY#MTT1337#TEST", "VDD", 0x9436, 0x1337,
                0, 256, 1, 0, 0, 0, 2560, 1600, 2560, 0, 60, 1, 1, 1, 0, false, 168, 168);

            Assert.Equal("{5eb52002-659f-5729-bdd8-9cdc4efd1bf5}", SunshineOutputResolver.ResolveForActiveVirtualDisplay(vdd, tempLog));
            Assert.True(SunshineOutputResolver.IsGuidDeviceId("{5eb52002-659f-5729-bdd8-9cdc4efd1bf5}"));
            Assert.False(SunshineOutputResolver.IsGuidDeviceId(@"\\.\DISPLAY19"));
            Assert.Equal("{override}", SunshineOutputResolver.ResolveForActiveVirtualDisplay(vdd, tempLog, "{override}"));
            // P0-01: Must return null instead of falling back to GDI name when log is absent.
            Assert.Null(SunshineOutputResolver.ResolveForActiveVirtualDisplay(vdd, sunshineLogPath: null));

            // Shared read succeeds even while another process holds the log open for writing.
            using (var writer = new FileStream(tempLog, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
            {
                Assert.Equal("{5eb52002-659f-5729-bdd8-9cdc4efd1bf5}", SunshineOutputResolver.ResolveForActiveVirtualDisplay(vdd, tempLog));
            }

            // Incremental offset beyond stale log returns null (ignores stale GUID).
            long offset = SunshineOutputResolver.GetCurrentFileLength(tempLog);
            Assert.Null(SunshineOutputResolver.TryVerifyBoundGuidInLogSlice(tempLog, offset, @"\\.\DISPLAY19", "{5eb52002-659f-5729-bdd8-9cdc4efd1bf5}"));

            // Configured output_name pointing to primary monitor MUST fail verification for DISPLAY19!
            const string mismatchSlice = """
                Info: config: 'output_name' = {b7c2e725-91c7-5461-bcd9-f9fa76829aaf}
                "device_id": "{5eb52002-659f-5729-bdd8-9cdc4efd1bf5}",
                "display_name": "\\\\.\\DISPLAY19",
                """;
            Assert.Null(SunshineOutputResolver.VerifyBoundGuidFromSliceText(mismatchSlice, @"\\.\DISPLAY19", "{5eb52002-659f-5729-bdd8-9cdc4efd1bf5}"));
            Assert.Null(SunshineOutputResolver.VerifyBoundGuidFromSliceText(mismatchSlice, @"\\.\DISPLAY19", null));

            // Matching slice passes.
            Assert.Equal(
                "{5eb52002-659f-5729-bdd8-9cdc4efd1bf5}",
                SunshineOutputResolver.VerifyBoundGuidFromSliceText(sampleLog, @"\\.\DISPLAY19", "{5eb52002-659f-5729-bdd8-9cdc4efd1bf5}"));

            // Truncated/rotated log resets offset safely to 0.
            Assert.Equal(sampleLog, SunshineOutputResolver.ReadIncrementalSlice(tempLog, offset + 5000));
        }
        finally
        {
            if (File.Exists(tempLog)) File.Delete(tempLog);
        }
    }

    [Fact]
    public async Task HeartbeatServer_RebindAsync_SwitchesAddressAndStillAcks()
    {
        using var server = new HeartbeatServer(IPAddress.Loopback, null, port: 0, timeout: TimeSpan.FromSeconds(5));
        server.HeartbeatReceived += evt => Task.FromResult<HeartbeatAckPayload?>(
            new HeartbeatAckPayload(evt.Packet.Seq, false, false, 48989, 48984, "REBIND-UUID", "waitingformac"));
        server.Start();

        await server.RebindAsync(IPAddress.Loopback, IPAddress.IPv6Loopback);
        Assert.Equal(IPAddress.Loopback, server.BoundAddressV4);
        Assert.Equal(IPAddress.IPv6Loopback, server.BoundAddressV6);
        Assert.True(server.BoundPortV4 > 0);
        Assert.True(server.BoundPortV6 > 0);

        using var c6 = new UdpClient(AddressFamily.InterNetworkV6);
        byte[] hb = Encoding.UTF8.GetBytes("""{"type":"hb","seq":42,"sessionId":"rb","wantStream":false}""" + "\n");
        await c6.SendAsync(hb, new IPEndPoint(IPAddress.IPv6Loopback, server.BoundPortV6));
        var recv = await c6.ReceiveAsync(new CancellationTokenSource(2000).Token);
        Assert.Contains("\"seq\":42", Encoding.UTF8.GetString(recv.Buffer));

        await server.StopAsync();
    }
}
