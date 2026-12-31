using SideSpan.Core.Storage;
using SideSpan.Core.Streaming;
using Xunit;

namespace SideSpan.Core.Tests;

public sealed class SunshineConfigBuilderTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"sidespan-test-cfg-{Guid.NewGuid():N}");

    [Fact]
    public void BuildConfigText_UsesOffsetPortDualStackAndDisablesAutoDisplaySwitch()
    {
        var paths = new AppPaths(_tempDir);
        var cfg = SunshineConfigBuilder.BuildConfigText(paths, new SunshineHostSettings(
            BasePort: 48989,
            OutputName: "{5eb52002-659f-5729-bdd8-9cdc4efd1bf5}",
            AddressFamily: "both"));

        Assert.Contains("port = 48989", cfg);
        Assert.Contains("address_family = both", cfg);
        var lines = cfg.Split(Environment.NewLine);
        Assert.Contains("system_tray = disabled", lines);
        Assert.Contains("update_check_interval = 0", lines);
        Assert.Contains("notify_pre_releases = disabled", lines);
        Assert.Contains("dd_configuration_option = disabled", cfg);
        Assert.Contains("dd_config_revert_on_disconnect = disabled", cfg);
        Assert.Contains("upnp = disabled", cfg);
        Assert.Contains("controller = disabled", cfg);
        Assert.Contains("keyboard = disabled", cfg);
        Assert.Contains("mouse = disabled", cfg);
        Assert.Contains($"file_state = {paths.SunshineStatePath}", cfg);
        Assert.Contains($"credentials_file = {paths.SunshineCredentialsFilePath}", cfg);
        Assert.NotEqual(paths.SunshineStatePath, paths.SunshineCredentialsFilePath);
        Assert.Contains($"log_path = {paths.SunshineLogPath}", cfg);
        Assert.DoesNotContain("Programs\\Sunshine\\config", cfg, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(48984, SunshineConfigBuilder.GetHttpsPort(48989));
        Assert.Equal(48990, SunshineConfigBuilder.GetWebUiPort(48989));
        Assert.Equal(49010, SunshineConfigBuilder.GetRtspPort(48989));
    }

    [Fact]
    public void WriteIsolatedConfigFiles_CreatesConfigAndAppsJson()
    {
        var paths = new AppPaths(_tempDir);
        SunshineConfigBuilder.WriteIsolatedConfigFiles(paths, new SunshineHostSettings());
        Assert.True(File.Exists(paths.SunshineConfigPath));
        Assert.True(File.Exists(paths.SunshineAppsPath));
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }
}
