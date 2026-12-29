using System.Text;
using System.Text.RegularExpressions;

namespace SideSpan.Core.Storage;

public enum LogLevel
{
    Debug,
    Info,
    Warn,
    Error
}

/// <summary>
/// Redacts secrets (passwords, PINs, auth headers, private keys, certificates) before writing or exporting logs.
/// </summary>
public static partial class LogRedactor
{
    private const string Redacted = "[REDACTED]";

    public static string Redact(string input)
    {
        if (string.IsNullOrEmpty(input))
            return string.Empty;

        string output = PemBlockRegex().Replace(input, "[REDACTED_PEM_BLOCK]");
        output = AuthHeaderRegex().Replace(output, "$1" + Redacted);
        output = JsonSecretRegex().Replace(output, "$1\"" + Redacted + "\"");
        output = KeyValueSecretRegex().Replace(output, "$1" + Redacted);
        return output;
    }

    [GeneratedRegex(@"-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----[\s\S]*?-----END [A-Z0-9 ]*PRIVATE KEY-----", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PemBlockRegex();

    [GeneratedRegex(@"(Authorization\s*:\s*(?:Basic|Bearer)\s+)[^\r\n]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AuthHeaderRegex();

    [GeneratedRegex(@"(""(?:password|newPassword|confirmNewPassword|currentPassword|pin|cakey|privateKey|secret|token)""\s*:\s*)""(?:\\.|[^""\\])*""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex JsonSecretRegex();

    [GeneratedRegex(@"\b((?:password|newPassword|confirmNewPassword|currentPassword|pin|cakey|private_?key|api_?key|token)\s*[=:]\s*)[^\s&,;""']+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex KeyValueSecretRegex();
}

/// <summary>
/// Thread-safe rolling diagnostic logger with automatic secret redaction and redacted export support.
/// </summary>
public sealed class DiagnosticLogger : IDisposable
{
    private readonly string _logsDirectory;
    private readonly long _maxFileBytes;
    private readonly int _maxRetainedFiles;
    private readonly object _sync = new();
    private readonly Action<string>? _sink;
    private bool _disposed;

    public DiagnosticLogger(
        AppPaths paths,
        long maxFileBytes = 2 * 1024 * 1024,
        int maxRetainedFiles = 5,
        Action<string>? sink = null)
        : this(paths.LogsDirectory, maxFileBytes, maxRetainedFiles, sink) { }

    public DiagnosticLogger(
        string logsDirectory,
        long maxFileBytes = 2 * 1024 * 1024,
        int maxRetainedFiles = 5,
        Action<string>? sink = null)
    {
        _logsDirectory = Path.GetFullPath(logsDirectory);
        _maxFileBytes = Math.Max(1024, maxFileBytes);
        _maxRetainedFiles = Math.Max(1, maxRetainedFiles);
        _sink = sink;
        Directory.CreateDirectory(_logsDirectory);
    }

    public string CurrentLogPath => Path.Combine(_logsDirectory, "sidespan-host.log");

    public void Debug(string category, string message) => Log(LogLevel.Debug, category, message);
    public void Info(string category, string message) => Log(LogLevel.Info, category, message);
    public void Warn(string category, string message) => Log(LogLevel.Warn, category, message);
    public void Error(string category, string message, Exception? ex = null)
        => Log(LogLevel.Error, category, ex == null ? message : $"{message} | {ex.GetType().Name}: {ex.Message}");

    public void Log(LogLevel level, string category, string message)
    {
        string safeMessage = LogRedactor.Redact(message);
        string line = $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz} [{level.ToString().ToUpperInvariant()}] [{category}] {safeMessage}";

        lock (_sync)
        {
            if (_disposed)
                return;

            RotateIfNeeded();
            File.AppendAllText(CurrentLogPath, line + Environment.NewLine, new UTF8Encoding(false));
        }

        _sink?.Invoke(line);
    }

    public string ExportRedactedText()
    {
        lock (_sync)
        {
            var sb = new StringBuilder();
            foreach (var file in GetLogFilesOrderedOldestFirst())
            {
                if (!File.Exists(file))
                    continue;
                string content = File.ReadAllText(file, Encoding.UTF8);
                sb.AppendLine($"===== {Path.GetFileName(file)} =====");
                sb.Append(LogRedactor.Redact(content));
                if (!content.EndsWith('\n'))
                    sb.AppendLine();
            }
            return sb.ToString();
        }
    }

    public void ExportRedactedToFile(string outputPath)
    {
        string full = Path.GetFullPath(outputPath);
        string? dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        File.WriteAllText(full, ExportRedactedText(), new UTF8Encoding(false));
    }

    private void RotateIfNeeded()
    {
        if (!File.Exists(CurrentLogPath))
            return;

        var info = new FileInfo(CurrentLogPath);
        if (info.Length < _maxFileBytes)
            return;

        // Shift older logs: .4 -> .5, ..., .1 -> .2, current -> .1
        for (int i = _maxRetainedFiles - 1; i >= 1; i--)
        {
            string src = $"{CurrentLogPath}.{i}";
            string dst = $"{CurrentLogPath}.{i + 1}";
            if (File.Exists(src))
                File.Move(src, dst, overwrite: true);
        }

        string oldest = $"{CurrentLogPath}.{_maxRetainedFiles}";
        if (_maxRetainedFiles == 1)
            File.Delete(CurrentLogPath);
        else
            File.Move(CurrentLogPath, $"{CurrentLogPath}.1", overwrite: true);

        // Trim any stray beyond retention count
        string excess = $"{CurrentLogPath}.{_maxRetainedFiles + 1}";
        if (File.Exists(excess))
            File.Delete(excess);
        _ = oldest;
    }

    private IEnumerable<string> GetLogFilesOrderedOldestFirst()
    {
        for (int i = _maxRetainedFiles; i >= 1; i--)
        {
            string rotated = $"{CurrentLogPath}.{i}";
            if (File.Exists(rotated))
                yield return rotated;
        }
        if (File.Exists(CurrentLogPath))
            yield return CurrentLogPath;
    }

    public void Dispose()
    {
        lock (_sync)
        {
            _disposed = true;
        }
    }
}
