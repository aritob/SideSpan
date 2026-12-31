using System.Net;
using System.Text;
using SideSpan.Core.Network;
using Xunit;

namespace SideSpan.Core.Tests;

public sealed class MdnsAdvertiserTests
{
    [Fact]
    public void IPv6OnlyHostRespondsToAAAA()
    {
        var label = MdnsAdvertiser.HostLabel("test_pc");
        Assert.Equal("test-pc", label);
        var address = IPAddress.Parse("fe80::1234%21");
        var host = label + ".local";
        byte[] query = [0,0,0,0,0,1,0,0,0,0,0,0,7,..Encoding.ASCII.GetBytes(label),5,..Encoding.ASCII.GetBytes("local"),0,0,28,0,1];
        Assert.True(MdnsAdvertiser.IsMatchingQuery(query, query.Length, "test", host, out _));
        var reply = MdnsAdvertiser.BuildAnnouncement("test", MdnsAdvertiser.ServiceType, host, 48989, 48984, 48995, "uuid", null, address);
        Assert.True(reply.AsSpan().IndexOf(address.GetAddressBytes()) >= 0);
    }

    [Fact]
    public void BuildAnnouncement_ContainsNoSecretsAndIncludesAddresses()
    {
        byte[] pkt = MdnsAdvertiser.BuildAnnouncement(
            instanceName: "Y7000P._sidespan._udp.local",
            serviceType: MdnsAdvertiser.ServiceType,
            hostTarget: "Y7000P.local",
            httpPort: 48989,
            httpsPort: 48984,
            hbPort: 48995,
            uuid: "TEST-UUID-1234",
            v4: IPAddress.Parse("192.168.88.1"),
            v6: IPAddress.Parse("fe80::93da:d860:8c52:19ba%21"));

        string ascii = Encoding.UTF8.GetString(pkt);
        Assert.Contains("ver=1", ascii);
        Assert.Contains("uuid=TEST-UUID-1234", ascii);
        Assert.Contains("port=48989", ascii);
        Assert.Contains("https=48984", ascii);
        Assert.Contains("hb=48995", ascii);
        Assert.DoesNotContain("password", ascii, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("pin=", ascii, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("%21", ascii);
    }

    [Fact]
    public void ShouldAcceptPacket_StrictlyFiltersByInterfaceIndex()
    {
        Assert.True(MdnsAdvertiser.ShouldAcceptPacket(expectedIfIndex: 21, receivedIfIndex: 21));
        Assert.False(MdnsAdvertiser.ShouldAcceptPacket(expectedIfIndex: 21, receivedIfIndex: 14)); // Wi-Fi dropped
        Assert.False(MdnsAdvertiser.ShouldAcceptPacket(expectedIfIndex: 0, receivedIfIndex: 0));
    }

    [Fact]
    public void IsMatchingQuery_MatchesServiceTypeAndRejectsResponses()
    {
        // Minimal query for _sidespan._udp.local (PTR IN)
        var ms = new MemoryStream();
        ms.Write(new byte[] { 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0 });
        foreach (var label in MdnsAdvertiser.ServiceType.Split('.'))
        {
            byte[] b = Encoding.UTF8.GetBytes(label);
            ms.WriteByte((byte)b.Length);
            ms.Write(b);
        }
        ms.Write(new byte[] { 0, 0, 12, 0, 1 });
        byte[] query = ms.ToArray();

        Assert.True(MdnsAdvertiser.IsMatchingQuery(query, query.Length, "Y7000P._sidespan._udp.local", "Y7000P.local", out _));

        // Flip QR bit -> response packet must be ignored
        query[2] = 0x80;
        Assert.False(MdnsAdvertiser.IsMatchingQuery(query, query.Length, "Y7000P._sidespan._udp.local", "Y7000P.local", out _));
    }
}
