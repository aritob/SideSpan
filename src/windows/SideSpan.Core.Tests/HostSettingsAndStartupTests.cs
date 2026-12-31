using Microsoft.Win32;
using SideSpan.Core.Storage;
using Xunit;
using System.Net;
using SideSpan.Core.Network;
using SideSpan.Core.Install;
using SideSpan.Core.Update;

namespace SideSpan.Core.Tests;

public sealed class HostSettingsAndStartupTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"sidespan-test-settings-{Guid.NewGuid():N}");
    private readonly string _testRegSubKey = $@"Software\SideSpanTests\{Guid.NewGuid():N}";

    [Fact]
    public void AdapterSelectionRejectsWindowsFilterInterfaces()
    {
        foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.Name.Contains("WFP ", StringComparison.OrdinalIgnoreCase) ||
                nic.Name.Contains("QoS Packet Scheduler", StringComparison.OrdinalIgnoreCase) ||
                nic.Description.Contains("WAN Miniport", StringComparison.OrdinalIgnoreCase) ||
                nic.Description.Contains("Kernel Debug Network Adapter", StringComparison.OrdinalIgnoreCase) ||
                nic.Description.Contains("VPN", StringComparison.OrdinalIgnoreCase))
                Assert.False(DirectAdapterSelector.IsEligibleWiredAdapter(nic));
        }
    }

    [Fact]
    public void ConcurrentUpdatesMergeWithoutLostFields()
    {
        var store = new HostSettingsStore(new AppPaths(_tempDir));
        var id = store.LoadOrCreate().HostUuid;
        Parallel.Invoke(
            () => store.Update(x => x with { VirtualDisplaySide = "left" }),
            () => new HostSettingsStore(store.FilePath).Update(x => x with { Theme = "dark" }));
        var result = store.LoadOrCreate();
        Assert.Equal((id, "left", "dark"), (result.HostUuid, result.VirtualDisplaySide, result.Theme));
        Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData("beta.2", "beta.10")]
    [InlineData("1", "alpha")]
    [InlineData("alpha", "alpha.1")]
    [InlineData("A", "a")]
    public void SemVerOrdersSegments(string a, string b)
    {
        Assert.True(UpdateChecker.CompareVersions("1.0.0-" + a, "1.0.0-" + b) < 0);
        Assert.Equal(0, UpdateChecker.CompareVersions("1.invalid.2", "1.0.2+build"));
    }

    [Theory]
    [InlineData("169.254.3.1", "169.254.9.2", null, true)]
    [InlineData("169.254.3.1", "169.254.9.2", "255.255.255.0", false)]
    [InlineData("10.0.1.1", "10.0.0.2", "255.255.254.0", true)]
    [InlineData("fe80::1%7", "fe80::2%7", null, true)]
    [InlineData("fe80::1%7", "fe80::2%8", null, false)]
    public void DirectDownloadUsesMaskAndScope(string host, string peer, string? mask, bool allowed)
        => Assert.Equal(allowed, DmgHttpServer.IsAllowedPeer(IPAddress.Parse(peer),
            DmgHttpServer.ValidateBindAddress(host), [], false, mask == null ? null : IPAddress.Parse(mask)));

    [Fact]
    public void UnwritableLogFallsBackToBoundedMemory()
    {
        Directory.CreateDirectory(_tempDir);
        var path = Path.Combine(_tempDir, "file");
        File.WriteAllText(path, "");
        using var logger = new DiagnosticLogger(path);
        for (int i = 0; i <= 500; i++) logger.Info("test", $"entry-{i}!");
        var text = logger.ExportRedactedText();
        Assert.DoesNotContain("entry-0!", text);
        Assert.Contains("entry-500!", text);
    }

    [Fact]
    public void PreCancelledSshDoesNotStartProcess()
    {
        Directory.CreateDirectory(_tempDir);
        var file = Path.Combine(_tempDir, "dummy.dmg");
        File.WriteAllText(file, "");
        var result = new MacSshInstaller().Install(new("mac", file, new string('a', 64),
            CancellationToken: new CancellationToken(true)));
        Assert.Equal(124, result.ExitCode);
        Assert.Contains("取消", result.Message);
    }

    [Fact]
    public void HostSettingsStore_PersistsNonSensitivePreferencesAndStableUuid()
    {
        var paths = new AppPaths(_tempDir);
        var store = new HostSettingsStore(paths);

        var first = store.LoadOrCreate();
        Assert.False(string.IsNullOrWhiteSpace(first.HostUuid));
        Assert.Equal("right", first.VirtualDisplaySide);

        var updated = first with
        {
            PreferredAdapterName = "以太网",
            VirtualDisplaySide = "left",
            AutoStartEnabled = true,
            LastMacDmgPath = @"D:\SideSpan-Mac.dmg",
            Theme = "Light"
        };
        store.Save(updated);

        var reloaded = store.LoadOrCreate();
        Assert.Equal(first.HostUuid, reloaded.HostUuid);
        Assert.Equal("以太网", reloaded.PreferredAdapterName);
        Assert.Equal("left", reloaded.VirtualDisplaySide);
        Assert.True(reloaded.AutoStartEnabled);
        Assert.Equal("Light", reloaded.Theme);
    }

    [Theory]
    [InlineData(@"D:\Program Files\SideSpan\SideSpan.Host.exe", "--minimized", "\"D:\\Program Files\\SideSpan\\SideSpan.Host.exe\" --minimized")]
    [InlineData(@"D:\Program Files\SideSpan\SideSpan.Host.exe\", "--minimized", "\"D:\\Program Files\\SideSpan\\SideSpan.Host.exe\" --minimized")]
    [InlineData(@"""D:\SideSpan\SideSpan.Host.exe""", null, "\"D:\\SideSpan\\SideSpan.Host.exe\"")]
    public void StartupRegistryHelper_QuotesAndTrimsTrailingBackslash(string input, string? args, string expected)
    {
        Assert.Equal(expected, StartupRegistryHelper.FormatQuotedCommand(input, args));
    }

    [Fact]
    public void StartupRegistryHelper_ToggleWritesAndDeletesIsolatedHkcuKey()
    {
        var helper = new StartupRegistryHelper(_testRegSubKey, "SideSpanTest");
        Assert.False(helper.IsEnabled());

        helper.SetEnabled(true, @"D:\Program Files\SideSpan\SideSpan.Host.exe", "--minimized");
        Assert.True(helper.IsEnabled());
        Assert.Equal("\"D:\\Program Files\\SideSpan\\SideSpan.Host.exe\" --minimized", helper.GetCommand());

        helper.SetEnabled(false, @"D:\Program Files\SideSpan\SideSpan.Host.exe");
        Assert.False(helper.IsEnabled());
        Assert.Null(helper.GetCommand());
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
        try { Registry.CurrentUser.DeleteSubKeyTree(_testRegSubKey, throwOnMissingSubKey: false); } catch { }
    }
}
