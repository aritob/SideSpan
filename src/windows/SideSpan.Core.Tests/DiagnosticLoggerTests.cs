using SideSpan.Core.Storage;
using SideSpan.Core.Streaming;
using Xunit;

namespace SideSpan.Core.Tests;

public sealed class DiagnosticLoggerTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"sidespan-test-log-{Guid.NewGuid():N}");

    [Fact]
    public void Redactor_StripsAllSecretFormsAndKeepsNormalFields()
    {
        const string input = """
            Connected to 192.168.88.1:48989 mode=2560x1600@60fps
            Authorization: Basic dXNlcjpwYXNzMTIz
            Authorization: Bearer eyJhbGciOiJIUzI1NiJ9.secret
            {"password":"MyPassword1","pass":"passVal","pin":"1234","riKey":"rkHex01","aesKey":"akHex02","salt":"saltHex","clientSecret":"csHex","clientSignature":"csig","serverSignature":"ssig","secret":"sec\"quoted","token":"tokVal","authorization":"authVal","pairing_id":"pair99"}
            GET /launch?pin=4829&salt=abcd&mode=2560x1600
            pin="7788" password='abc 123' riKey=deadbeef0123
            -----BEGIN RSA PRIVATE KEY-----
            MIIEvQIBADANBgkqhkiG9w0BAQEFAASCBKcwggSj
            -----END RSA PRIVATE KEY-----
            -----BEGIN CERTIFICATE-----
            MIIDXTCCAkWgAwIBAgIJALa
            -----END CERTIFICATE-----
            """;

        string redacted = LogRedactor.Redact(input);
        // Normal telemetry preserved
        Assert.Contains("192.168.88.1:48989", redacted);
        Assert.Contains("2560x1600@60fps", redacted);
        Assert.Contains("mode=2560x1600", redacted);

        // Secrets eliminated
        foreach (var secret in new[]
        {
            "dXNlcjpwYXNzMTIz", "eyJhbGciOiJIUzI1NiJ9.secret",
            "MyPassword1", "passVal", "1234", "rkHex01", "akHex02",
            "saltHex", "csHex", "csig", "ssig", "quoted", "tokVal",
            "authVal", "pair99", "4829", "abcd", "7788", "abc 123",
            "deadbeef0123", "MIIEvQIBADANBgkqhkiG9w0BAQEFAASCBKcwggSj", "MIIDXTCCAkWgAwIBAgIJALa"
        })
        {
            Assert.DoesNotContain(secret, redacted);
        }

        Assert.Contains("[REDACTED]", redacted);
        Assert.Contains("[REDACTED_PEM_BLOCK]", redacted);
    }

    [Fact]
    public void Logger_RotatesAndExportsRedacted()
    {
        var paths = new AppPaths(_tempDir);
        using var logger = new DiagnosticLogger(paths, maxFileBytes: 1024, maxRetainedFiles: 2);
        for (int i = 0; i < 40; i++)
            logger.Info("Test", $"Iteration {i} password=SecretValue{i}");

        string exported = logger.ExportRedactedText();
        Assert.DoesNotContain("SecretValue", exported);
        Assert.Contains("[REDACTED]", exported);
        Assert.True(File.Exists(logger.CurrentLogPath));
        Assert.True(File.Exists($"{logger.CurrentLogPath}.1"));
    }

    [Fact]
    public void ProcessJobObject_CreatesAssignsAndRejectsMismatchedKill()
    {
        using var job = new ProcessJobObject();
        Assert.True(job.IsValid);

        // Refuse to kill self when expected path does not match
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        bool killed = ProcessJobObject.TryTerminateMatchingProcess(self.Id, @"C:\nonexistent\sunshine.exe", null);
        Assert.False(killed);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }
}
