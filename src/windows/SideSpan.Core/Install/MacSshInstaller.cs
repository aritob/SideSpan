using System.Diagnostics;
using System.Text;
using SideSpan.Core.Storage;

namespace SideSpan.Core.Install;

public sealed record MacSshInstallOptions(
    string Host,
    string DmgPath,
    string ExpectedSha256,
    string? ExpectedFingerprint = null,
    string TargetDir = "~/Applications",
    string AppName = "SideSpan.app",
    bool SkipLaunch = false,
    bool DryRun = false);

public sealed record MacSshInstallResult(
    bool Success,
    int ExitCode,
    string Message,
    string? VerifiedFingerprint = null,
    long TotalMs = 0);

/// <summary>
/// Optional advanced SSH/SCP installer for pre-authorized Macs (Decision Gate E Option A).
/// Strictly targets ~/Applications (refuses /Applications and sudo), enforces host key verification
/// (working around the Windows OpenSSH ssh-keyscan sntrup761x25519 bug via known_hosts + StrictHostKeyChecking=yes),
/// verifies SHA256 + codesign, uses .bak atomic rollback, and never logs secrets.
/// </summary>
public sealed class MacSshInstaller
{
    private readonly DiagnosticLogger? _logger;

    public MacSshInstaller(DiagnosticLogger? logger = null)
    {
        _logger = logger;
    }

    public static void ValidateOptions(MacSshInstallOptions opt)
    {
        ArgumentNullException.ThrowIfNull(opt);
        if (string.IsNullOrWhiteSpace(opt.Host))
            throw new ArgumentException("SSH host cannot be empty.", nameof(opt));

        if (!File.Exists(opt.DmgPath))
            throw new FileNotFoundException($"Local DMG not found: {opt.DmgPath}");

        string sha = opt.ExpectedSha256.Trim().ToLowerInvariant();
        if (sha.Length != 64 || !sha.All(Uri.IsHexDigit))
            throw new ArgumentException($"Invalid SHA-256 hex digest: {opt.ExpectedSha256}", nameof(opt));

        if (opt.TargetDir.StartsWith("/Applications", StringComparison.OrdinalIgnoreCase) ||
            (!opt.TargetDir.StartsWith("~/") && opt.TargetDir != "~"))
            throw new ArgumentException($"Refusing target directory '{opt.TargetDir}'. Must stay inside user home (e.g. ~/Applications).", nameof(opt));
    }

    public MacSshInstallResult Install(MacSshInstallOptions opt)
    {
        ValidateOptions(opt);
        var totalSw = Stopwatch.StartNew();

        string expectedSha = opt.ExpectedSha256.Trim().ToLowerInvariant();
        long dmgBytes = new FileInfo(opt.DmgPath).Length;
        string id = $"{DateTime.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid().ToString("N")[..8]}";
        string remoteTmp = $"/tmp/sidespan-install-{id}";
        string remoteDmg = $"{remoteTmp}/package.dmg";
        string remoteMnt = $"{remoteTmp}/mnt";
        string execName = Path.GetFileNameWithoutExtension(opt.AppName);

        var (resolvedHost, resolvedPort) = ResolveSshTarget(opt.Host);
        var knownFps = ReadKnownHostFingerprints(resolvedHost, resolvedPort);
        // Avoid Windows OpenSSH ssh-keyscan sntrup761x25519 timeout when known_hosts already has the host;
        // every ssh/scp session strictly enforces -o StrictHostKeyChecking=yes.
        var candidateFps = knownFps.Count > 0 ? knownFps : FetchHostFingerprints(resolvedHost, resolvedPort);

        if (candidateFps.Count == 0)
            return new MacSshInstallResult(false, 10, $"Unable to verify SSH host key for {resolvedHost}:{resolvedPort}.", null, totalSw.ElapsedMilliseconds);

        string verifiedFp;
        if (!string.IsNullOrWhiteSpace(opt.ExpectedFingerprint))
        {
            string wanted = opt.ExpectedFingerprint.Trim();
            if (!candidateFps.Contains(wanted, StringComparer.Ordinal))
            {
                _logger?.Warn("SshInstall", $"Fingerprint mismatch for {resolvedHost}:{resolvedPort}; aborted before upload.");
                return new MacSshInstallResult(false, 10, "SSH host key fingerprint mismatch. Aborted before uploading any file.", null, totalSw.ElapsedMilliseconds);
            }
            if (!knownFps.Contains(wanted, StringComparer.Ordinal))
                return new MacSshInstallResult(false, 11, "Expected fingerprint is not yet trusted in known_hosts; aborting.", null, totalSw.ElapsedMilliseconds);
            verifiedFp = wanted;
        }
        else
        {
            if (knownFps.Count == 0)
                return new MacSshInstallResult(false, 11, "Host is not trusted in known_hosts; aborting before upload.", null, totalSw.ElapsedMilliseconds);
            verifiedFp = knownFps[0];
        }

        if (opt.DryRun)
            return new MacSshInstallResult(true, 0, "Dry run succeeded (fingerprint verified, zero files transferred).", verifiedFp, totalSw.ElapsedMilliseconds);

        var mkRes = RunSsh(opt.Host, $"mkdir -p '{remoteTmp}' '{remoteMnt}'");
        if (mkRes.ExitCode != 0)
            return new MacSshInstallResult(false, 12, $"Remote mkdir failed: {mkRes.CombinedOutput}", verifiedFp, totalSw.ElapsedMilliseconds);

        bool cleanedRemote = false;
        try
        {
            var scpRes = RunProcess("scp", $"-o BatchMode=yes -o StrictHostKeyChecking=yes -q \"{opt.DmgPath}\" \"{opt.Host}:{remoteDmg}\"");
            if (scpRes.ExitCode != 0)
                return new MacSshInstallResult(false, 12, $"SCP upload failed: {scpRes.CombinedOutput}", verifiedFp, totalSw.ElapsedMilliseconds);

            var shaRes = RunSsh(opt.Host, $"shasum -a 256 '{remoteDmg}' | awk '{{print $1}}'");
            string remoteSha = shaRes.Stdout.Trim().ToLowerInvariant();
            if (shaRes.ExitCode != 0 || remoteSha != expectedSha)
                return new MacSshInstallResult(false, 12, $"SHA-256 mismatch (expected {expectedSha}, got {remoteSha}).", verifiedFp, totalSw.ElapsedMilliseconds);

            string targetDirExpr = opt.TargetDir.Replace("~", "$HOME");
            string script = BuildAtomicInstallScript(remoteTmp, remoteDmg, remoteMnt, targetDirExpr, opt.AppName, execName, dmgBytes, id, opt.SkipLaunch);
            var instRes = RunProcess("ssh", $"-o ConnectTimeout=8 -o BatchMode=yes -o StrictHostKeyChecking=yes \"{opt.Host}\" \"bash -s\"", script);
            cleanedRemote = true;

            _logger?.Info("SshInstall", $"Remote install finished exit={instRes.ExitCode} total={totalSw.ElapsedMilliseconds}ms");
            return new MacSshInstallResult(instRes.ExitCode == 0, instRes.ExitCode, instRes.ExitCode == 0 ? "Installed cleanly." : instRes.CombinedOutput, verifiedFp, totalSw.ElapsedMilliseconds);
        }
        finally
        {
            if (!cleanedRemote)
                _ = RunSsh(opt.Host, $"hdiutil detach '{remoteMnt}' -force >/dev/null 2>&1 || true; rm -rf '{remoteTmp}'");
        }
    }

    private static string BuildAtomicInstallScript(
        string remoteTmp, string remoteDmg, string remoteMnt,
        string targetDirExpr, string appName, string execName,
        long dmgBytes, string id, bool skipLaunch)
    {
        long requiredKb = (3L * dmgBytes + 1023L) / 1024L;
        string doSkipLaunch = skipLaunch ? "1" : "0";
        return $$"""
            set -euo pipefail
            REMOTE_TMP='{{remoteTmp}}'
            REMOTE_DMG='{{remoteDmg}}'
            REMOTE_MNT='{{remoteMnt}}'
            TARGET_DIR="{{targetDirExpr}}"
            APP_NAME='{{appName}}'
            EXEC_NAME='{{execName}}'
            APP_DST="$TARGET_DIR/$APP_NAME"
            BAK_DST="$TARGET_DIR/.${APP_NAME}.bak.{{id}}"
            MOUNTED=0
            HAS_BACKUP=0
            COMMITTED=0

            cleanup() {
              rc=$?
              if [ "$rc" -ne 0 ] && [ "$HAS_BACKUP" -eq 1 ] && [ "$COMMITTED" -eq 0 ]; then
                rm -rf "$APP_DST"
                mv "$BAK_DST" "$APP_DST"
              fi
              if [ "$MOUNTED" -eq 1 ]; then
                /usr/bin/hdiutil detach "$REMOTE_MNT" >/dev/null 2>&1 || /usr/bin/hdiutil detach "$REMOTE_MNT" -force >/dev/null 2>&1 || true
              fi
              rm -rf "$REMOTE_TMP"
              exit "$rc"
            }
            trap cleanup EXIT

            FREE_KB=$(df -k "$HOME" | tail -n 1 | awk '{print $4}')
            if [ "$FREE_KB" -lt {{requiredKb}} ]; then
              echo "Insufficient disk space" >&2
              exit 13
            fi

            /usr/bin/hdiutil attach -nobrowse -readonly -mountpoint "$REMOTE_MNT" "$REMOTE_DMG" >/dev/null
            MOUNTED=1
            APP_SRC="$REMOTE_MNT/$APP_NAME"
            if [ ! -d "$APP_SRC" ]; then
              exit 14
            fi
            codesign --verify --deep --strict "$APP_SRC"

            mkdir -p "$TARGET_DIR"
            if [ -d "$APP_DST" ]; then
              mv "$APP_DST" "$BAK_DST"
              HAS_BACKUP=1
            fi

            ditto "$APP_SRC" "$APP_DST"
            codesign --verify --deep --strict "$APP_DST"
            /usr/bin/hdiutil detach "$REMOTE_MNT" >/dev/null
            MOUNTED=0

            COMMITTED=1
            if [ "$HAS_BACKUP" -eq 1 ]; then
              rm -rf "$BAK_DST"
            fi

            if [ "{{doSkipLaunch}}" = "0" ]; then
              open -n "$APP_DST" || true
            fi
            """.Replace("\r\n", "\n");
    }

    private static (string Hostname, int Port) ResolveSshTarget(string hostAlias)
    {
        var res = RunProcess("ssh", $"-G \"{hostAlias}\"");
        string hostname = hostAlias;
        int port = 22;
        if (res.ExitCode == 0)
        {
            foreach (var raw in res.Stdout.Split('\n'))
            {
                string line = raw.Trim();
                if (line.StartsWith("hostname ", StringComparison.OrdinalIgnoreCase))
                    hostname = line[9..].Trim();
                else if (line.StartsWith("port ", StringComparison.OrdinalIgnoreCase) && int.TryParse(line[5..].Trim(), out int p))
                    port = p;
            }
        }
        return (hostname, port);
    }

    private static List<string> FetchHostFingerprints(string hostname, int port)
    {
        string tmpFile = Path.Combine(Path.GetTempPath(), $"sidespan-keyscan-{Guid.NewGuid():N}.txt");
        try
        {
            var scan = RunProcess("ssh-keyscan", $"-T 2 -t ed25519 -p {port} {hostname}");
            var lines = scan.Stdout
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(l => l.Trim())
                .Where(l => !l.StartsWith('#') && l.Contains("ssh-ed25519", StringComparison.Ordinal))
                .ToList();
            if (lines.Count == 0)
                return [];

            File.WriteAllLines(tmpFile, lines, new UTF8Encoding(false));
            var fpRes = RunProcess("ssh-keygen", $"-lf \"{tmpFile}\" -E sha256");
            return ParseFingerprints(fpRes.Stdout);
        }
        finally
        {
            try { if (File.Exists(tmpFile)) File.Delete(tmpFile); } catch { }
        }
    }

    private static List<string> ReadKnownHostFingerprints(string hostname, int port)
    {
        string query = port == 22 ? hostname : $"[{hostname}]:{port}";
        var res = RunProcess("ssh-keygen", $"-F \"{query}\" -l -E sha256");
        return res.ExitCode == 0 ? ParseFingerprints(res.Stdout) : [];
    }

    private static List<string> ParseFingerprints(string output)
    {
        var list = new List<string>();
        foreach (var raw in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            string line = raw.Trim();
            if (line.StartsWith('#')) continue;
            foreach (var part in line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (part.StartsWith("SHA256:", StringComparison.Ordinal))
                    list.Add(part);
            }
        }
        return list;
    }

    private static ProcResult RunSsh(string host, string cmd)
        => RunProcess("ssh", $"-o ConnectTimeout=8 -o BatchMode=yes -o StrictHostKeyChecking=yes \"{host}\" \"{cmd.Replace("\"", "\\\"")}\"");

    private sealed record ProcResult(int ExitCode, string Stdout, string Stderr)
    {
        public string CombinedOutput => string.IsNullOrWhiteSpace(Stderr) ? Stdout.Trim() : $"{Stdout.Trim()} {Stderr.Trim()}".Trim();
    }

    private static ProcResult RunProcess(string fileName, string arguments, string? stdin = null)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = stdin != null,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start {fileName}");
        if (stdin != null)
        {
            proc.StandardInput.Write(stdin);
            proc.StandardInput.Close();
        }
        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        return new ProcResult(proc.ExitCode, stdout, stderr);
    }
}
