using SideSpan.Core.Storage;
using Xunit;

namespace SideSpan.Core.Tests;

public sealed class CredentialStoreTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"sidespan-test-cred-{Guid.NewGuid():N}");

    [Fact]
    public void SaveAndLoad_EncryptsWithDpapi_NeverStoresPlaintext()
    {
        var paths = new AppPaths(_tempDir);
        var store = new CredentialStore(paths);
        const string secret = "SuperSecretPassword_987654321!";

        store.Save(new SunshineAdminCredentials("sidespan-admin", secret));

        string diskText = File.ReadAllText(store.FilePath);
        Assert.DoesNotContain(secret, diskText);
        Assert.Contains("ProtectedPasswordBase64", diskText);

        var loaded = store.TryLoad();
        Assert.NotNull(loaded);
        Assert.Equal("sidespan-admin", loaded!.Username);
        Assert.Equal(secret, loaded.Password);
    }

    [Fact]
    public void GetOrCreate_IsStableAcrossCalls()
    {
        var store = new CredentialStore(Path.Combine(_tempDir, "creds.json"));
        var first = store.GetOrCreate();
        var second = store.GetOrCreate();
        Assert.Equal(first.Username, second.Username);
        Assert.Equal(first.Password, second.Password);
        Assert.True(first.Password.Length >= 32);
    }

    [Fact]
    public void TryLoad_ThrowsOnCorruptedCiphertext()
    {
        string file = Path.Combine(_tempDir, "bad.json");
        Directory.CreateDirectory(_tempDir);
        File.WriteAllText(file, """{"Version":1,"Username":"admin","ProtectedPasswordBase64":"AAAA","UpdatedAtUtc":"2026-01-01T00:00:00Z"}""");

        var store = new CredentialStore(file);
        Assert.Throws<InvalidDataException>(() => store.TryLoad());
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }
}
