using SideSpan.Core.Install;
using Xunit;

namespace SideSpan.Core.Tests;

public sealed class MacSshInstallerTests : IDisposable
{
    private readonly string _tempDmg = Path.Combine(Path.GetTempPath(), $"sidespan-ssh-{Guid.NewGuid():N}.dmg");
    private const string ValidSha = "9765e1b6ccf5dbde99d9754c014dafcfa4519fec5fc04e3d1c35adf5cc0ce0d1";

    public MacSshInstallerTests()
    {
        File.WriteAllBytes(_tempDmg, [1, 2, 3, 4]);
    }

    [Theory]
    [InlineData("/Applications")]
    [InlineData("/Applications/SideSpan.app")]
    [InlineData("/usr/local/bin")]
    public void ValidateOptions_RefusesSystemDirectories(string targetDir)
    {
        var opt = new MacSshInstallOptions("mac", _tempDmg, ValidSha, TargetDir: targetDir);
        Assert.Throws<ArgumentException>(() => MacSshInstaller.ValidateOptions(opt));
    }

    [Fact]
    public void ValidateOptions_RefusesInvalidSha256()
    {
        var opt = new MacSshInstallOptions("mac", _tempDmg, "not-a-valid-hash");
        Assert.Throws<ArgumentException>(() => MacSshInstaller.ValidateOptions(opt));
    }

    [Fact]
    public void Install_AbortsBeforeUploadOnUnknownOrMismatchedHost()
    {
        var installer = new MacSshInstaller();
        var res = installer.Install(new MacSshInstallOptions(
            Host: "127.0.0.1",
            DmgPath: _tempDmg,
            ExpectedSha256: ValidSha,
            ExpectedFingerprint: "SHA256:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA",
            DryRun: false));

        Assert.False(res.Success);
        Assert.Equal(10, res.ExitCode);
    }

    public void Dispose()
    {
        try { if (File.Exists(_tempDmg)) File.Delete(_tempDmg); } catch { }
    }
}
