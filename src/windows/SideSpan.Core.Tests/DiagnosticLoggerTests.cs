using SideSpan.Core.Storage;
using Xunit;

namespace SideSpan.Core.Tests;

public sealed class DiagnosticLoggerTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"sidespan-test-log-{Guid.NewGuid():N}");

    [Fact]
    public void Redactor_StripsPasswordsPinsAuthAndPemKeys()
    {
        const string input = """
            Authorization: Basic dXNlcjpwYXNzMTIz
            {"password":"MyPassword1","pin":"1234","newPassword":"NewPassword2"}
            token=abc123xyz
            -----BEGIN PRIVATE KEY-----
            MIIEvQIBADANBgkqhkiG9w0BAQEFAASCBKcwggSj
            -----END PRIVATE KEY-----
            """;

        string redacted = LogRedactor.Redact(input);
        Assert.DoesNotContain("dXNlcjpwYXNzMTIz", redacted);
        Assert.DoesNotContain("MyPassword1", redacted);
        Assert.DoesNotContain("1234", redacted);
        Assert.DoesNotContain("NewPassword2", redacted);
        Assert.DoesNotContain("abc123xyz", redacted);
        Assert.DoesNotContain("MIIEvQIBADANBgkqhkiG9w0BAQEFAASCBKcwggSj", redacted);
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

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }
}
