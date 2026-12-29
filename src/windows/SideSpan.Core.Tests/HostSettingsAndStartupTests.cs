using Microsoft.Win32;
using SideSpan.Core.Storage;
using Xunit;

namespace SideSpan.Core.Tests;

public sealed class HostSettingsAndStartupTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"sidespan-test-settings-{Guid.NewGuid():N}");
    private readonly string _testRegSubKey = $@"Software\SideSpanTests\{Guid.NewGuid():N}";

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
