using SideSpan.Core.Display;
using SideSpan.Core.Network;
using SideSpan.Core.Update;
using Xunit;

namespace SideSpan.Core.Tests;

public class UpdateCheckerAndNegotiationTests
{
    [Theory]
    [InlineData("v1.0.0", "v1.1.0", -1)]
    [InlineData("1.1.0", "v1.0.9", 1)]
    [InlineData("v1.1.0", "1.1.0", 0)]
    [InlineData("v1.1.0-beta.1", "v1.1.0", -1)]
    [InlineData("v2.0.0", "v1.9.9", 1)]
    public void CompareVersions_Works(string a, string b, int expectedSign)
    {
        int cmp = Math.Sign(UpdateChecker.CompareVersions(a, b));
        Assert.Equal(expectedSign, cmp);
    }

    [Theory]
    [InlineData("https://github.com/aritob/SideSpan/releases/tag/v1.1.0", true)]
    [InlineData("https://github.com/aritob/SideSpan/releases/latest", true)]
    [InlineData("http://github.com/aritob/SideSpan/releases/tag/v1.1.0", false)]
    [InlineData("https://evil.example.com/github.com/aritob/SideSpan/releases/tag/v1.1.0", false)]
    [InlineData("https://github.com/other/SideSpan/releases/tag/v1.1.0", false)]
    [InlineData("", false)]
    public void IsAllowedReleaseUrl_EnforcesWhitelist(string url, bool expected)
    {
        Assert.Equal(expected, UpdateChecker.IsAllowedReleaseUrl(url));
    }

    [Fact]
    public void ParseLatestReleaseJson_DetectsUpdateAndBlocksEvilUrl()
    {
        const string newerJson = """
            {"tag_name":"v1.2.0","html_url":"https://github.com/aritob/SideSpan/releases/tag/v1.2.0","body":"New features"}
            """;
        var res = UpdateChecker.ParseLatestReleaseJson("1.1.0", newerJson);
        Assert.Equal(UpdateCheckStatus.UpdateAvailable, res.Status);
        Assert.Equal("v1.2.0", res.LatestVersion);

        const string sameJson = """
            {"tag_name":"v1.1.0","html_url":"https://github.com/aritob/SideSpan/releases/tag/v1.1.0","body":"Current"}
            """;
        Assert.Equal(UpdateCheckStatus.UpToDate, UpdateChecker.ParseLatestReleaseJson("1.1.0", sameJson).Status);

        const string evilJson = """
            {"tag_name":"v9.9.9","html_url":"https://evil.example/releases/v9.9.9","body":"Bad"}
            """;
        Assert.Equal(UpdateCheckStatus.OfflineOrFailed, UpdateChecker.ParseLatestReleaseJson("1.1.0", evilJson).Status);
    }

    [Fact]
    public void HeartbeatPacket_ParsesOptionalModeBackwardsCompatibly()
    {
        var legacy = HeartbeatServer.ParsePacket("""{"type":"hb","seq":1,"sessionId":"s1","wantStream":true}""");
        Assert.NotNull(legacy);
        Assert.Null(legacy!.Width);
        Assert.Null(legacy.Height);
        Assert.Null(legacy.Fps);

        var v11 = HeartbeatServer.ParsePacket("""{"type":"hb","seq":2,"sessionId":"s1","wantStream":true,"width":1920,"height":1200,"fps":90}""");
        Assert.NotNull(v11);
        Assert.Equal(1920, v11!.Width);
        Assert.Equal(1200, v11.Height);
        Assert.Equal(90, v11.Fps);

        var badBounds = HeartbeatServer.ParsePacket("""{"type":"hb","seq":3,"sessionId":"s1","wantStream":true,"width":10,"height":99999,"fps":5}""");
        Assert.NotNull(badBounds);
        Assert.Null(badBounds!.Width);
        Assert.Null(badBounds.Height);
        Assert.Null(badBounds.Fps);
    }

    [Fact]
    public void SerializeAck_IncludesActiveModeWhenPresent()
    {
        var ack = new HeartbeatAckPayload(7, true, true, 48989, 48984, "UUID", "streaming", 1920, 1200, 60);
        string json = HeartbeatServer.SerializeAck(ack);
        Assert.Contains("\"activeWidth\":1920", json);
        Assert.Contains("\"activeHeight\":1200", json);
        Assert.Contains("\"activeFps\":60", json);

        var legacyAck = new HeartbeatAckPayload(8, false, false, 48989, 48984, "UUID", "waitingformac");
        string legacyJson = HeartbeatServer.SerializeAck(legacyAck);
        Assert.DoesNotContain("activeWidth", legacyJson);
    }

    [Fact]
    public void DisplayManager_BuildFallbackModeCandidates_IsDeduplicatedAndOrdered()
    {
        var c1 = DisplayManager.BuildFallbackModeCandidates(2880, 1800, 120);
        Assert.Equal(3, c1.Count);
        Assert.Equal((2880u, 1800u, 120u), c1[0]);
        Assert.Equal((2880u, 1800u, 60u), c1[1]);
        Assert.Equal((2560u, 1600u, 60u), c1[2]);

        var c2 = DisplayManager.BuildFallbackModeCandidates(2560, 1600, 60);
        Assert.Single(c2);
        Assert.Equal((2560u, 1600u, 60u), c2[0]);
    }
}
