using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using SideSpan.Core.Storage;

namespace SideSpan.Core.Network;

public sealed record DmgHttpServerOptions(
    string DmgPath,
    string BindAddress,
    int Port = 8765,
    TimeSpan? IdleTimeout = null,
    IReadOnlyCollection<string>? AllowedPeers = null,
    bool AutoExitAfterComplete = true,
    bool AllowLoopback = false,
    IPAddress? IPv4Mask = null, string? DisplayHostName = null);

/// <summary>
/// Read-only single-file HTTP server for Decision Gate E Path 1 (direct Ethernet DMG delivery).
/// Uses TcpListener (no admin/URLACL needed), rejects wildcard binds (0.0.0.0 / :: / *),
/// enforces peer IP whitelist, permits only GET/HEAD on "/" and "/SideSpan-Mac.dmg",
/// and exits automatically on download completion or timeout.
/// </summary>
public sealed class DmgHttpServer
{
    public const string DmgRoute = "/SideSpan-Mac.dmg";
    private readonly DiagnosticLogger? _logger;

    public DmgHttpServer(DiagnosticLogger? logger = null)
    {
        _logger = logger;
    }

    public static IPAddress ValidateBindAddress(string bindAddress)
    {
        if (string.IsNullOrWhiteSpace(bindAddress) ||
            bindAddress is "*" or "0.0.0.0" or "::" or "[::]")
            throw new ArgumentException($"Refusing wildcard bind address '{bindAddress}'. Specify a direct Ethernet IP.");

        if (!IPAddress.TryParse(bindAddress.Trim('[', ']'), out var bindIp))
            throw new ArgumentException($"Invalid bind IP address: {bindAddress}");

        if (IPAddress.Any.Equals(bindIp) || IPAddress.IPv6Any.Equals(bindIp))
            throw new ArgumentException("Refusing Any/wildcard bind address.");

        return bindIp;
    }

    public async Task<bool> RunAsync(
        DmgHttpServerOptions options,
        Action<int, string>? onListening = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!File.Exists(options.DmgPath))
            throw new FileNotFoundException($"DMG file not found: {options.DmgPath}");

        IPAddress bindIp = ValidateBindAddress(options.BindAddress);
        TimeSpan timeout = options.IdleTimeout ?? TimeSpan.FromMinutes(5);
        var fileInfo = new FileInfo(options.DmgPath);
        string sha256 = await ComputeSha256Async(options.DmgPath, ct).ConfigureAwait(false);
        double sizeMb = fileInfo.Length / 1048576.0;

        var allowedPeers = new HashSet<string>(options.AllowedPeers ?? [], StringComparer.OrdinalIgnoreCase);

        var listener = new TcpListener(bindIp, options.Port);
        listener.Start(backlog: 4);
        int actualPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        string displayHost = bindIp.AddressFamily == AddressFamily.InterNetworkV6 ? options.DisplayHostName ?? $"[{bindIp}]" : bindIp.ToString();
        string url = $"http://{displayHost}:{actualPort}/";
        byte[] htmlBytes = Encoding.UTF8.GetBytes(BuildLandingHtml(fileInfo.Length, sizeMb, sha256, displayHost, actualPort));

        _logger?.Info("DmgHttp", $"Listening on {url} file={fileInfo.Name} size={fileInfo.Length}B sha256={sha256}");
        onListening?.Invoke(actualPort, url);

        var swIdle = Stopwatch.StartNew();
        bool completedAny = false;
        try
        {
            while (!ct.IsCancellationRequested && swIdle.Elapsed < timeout)
            {
                if (!listener.Pending())
                {
                    await Task.Delay(30, ct);
                    continue;
                }

                using TcpClient client = await listener.AcceptTcpClientAsync(ct);
                client.SendTimeout = 30000;
                client.ReceiveTimeout = 10000;
                IPAddress? remoteIp = (client.Client.RemoteEndPoint as IPEndPoint)?.Address;
                if (remoteIp is { IsIPv4MappedToIPv6: true })
                    remoteIp = remoteIp.MapToIPv4();

                using var transfer = CancellationTokenSource.CreateLinkedTokenSource(ct);
                transfer.CancelAfter(TimeSpan.FromSeconds(10));
                bool complete = await HandleClient(transfer, options.IPv4Mask, client, remoteIp, bindIp, allowedPeers, options.AllowLoopback, htmlBytes, options.DmgPath, fileInfo.Length, sha256);
                if (complete)
                {
                    completedAny = true;
                    swIdle.Restart();
                    if (options.AutoExitAfterComplete)
                    {
                        _logger?.Info("DmgHttp", "DOWNLOAD_COMPLETE -> auto-closing server.");
                        return true;
                    }
                }
            }

            return completedAny;
        }
        finally
        {
            listener.Stop();
        }
    }

    private async Task<bool> HandleClient(CancellationTokenSource transfer, IPAddress? mask,
        TcpClient client,
        IPAddress? remoteIp,
        IPAddress bindIp,
        HashSet<string> allowedPeers,
        bool allowLoopback,
        byte[] htmlBytes,
        string dmgPath,
        long dmgSize,
        string sha256)
    {
        var ct = transfer.Token;
        using NetworkStream stream = client.GetStream();
        try
        {
            if (remoteIp == null || !IsAllowedPeer(remoteIp, bindIp, allowedPeers, allowLoopback, mask))
            {
                _logger?.Warn("DmgHttp", $"REJECT 403 peer={remoteIp}");
                await SendSimpleResponse(stream, ct, "403 Forbidden", "text/plain; charset=utf-8", "Forbidden\n");
                // Half-close gracefully so Windows doesn't emit TCP RST before client reads 403 body
                try
                {
                    client.Client.Shutdown(SocketShutdown.Send);
                    byte[] drain = new byte[1024];
                    client.ReceiveTimeout = 200;
                    while (await stream.ReadAsync(drain, ct) > 0) { }
                }
                catch { }
                return false;
            }

            byte[] headerBuf = new byte[8192];
            int totalRead = 0, headerEnd = -1;
            while (totalRead < headerBuf.Length)
            {
                int n = await stream.ReadAsync(headerBuf.AsMemory(totalRead), ct);
                if (n <= 0) break;
                totalRead += n;
                headerEnd = FindHeaderEnd(headerBuf, totalRead);
                if (headerEnd >= 0) break;
            }
            if (headerEnd < 0)
                return false;

            string[] lines = Encoding.ASCII.GetString(headerBuf, 0, headerEnd).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length == 0)
                return false;

            string[] parts = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2)
            {
                await SendSimpleResponse(stream, ct, "400 Bad Request", "text/plain; charset=utf-8", "Bad Request\n");
                return false;
            }

            string method = parts[0].ToUpperInvariant();
            string rawPath = parts[1];
            string pathOnly = rawPath.Split('?')[0];

            if (method is not ("GET" or "HEAD"))
            {
                await SendSimpleResponse(stream, ct, "405 Method Not Allowed", "text/plain; charset=utf-8", "Method Not Allowed\n", "Allow: GET, HEAD\r\n");
                return false;
            }

            if (rawPath.Contains("..") || rawPath.Contains('\\'))
            {
                await SendSimpleResponse(stream, ct, "404 Not Found", "text/plain; charset=utf-8", "Not Found\n");
                return false;
            }

            bool isHead = method == "HEAD";
            if (pathOnly == "/")
            {
                string headers =
                    "HTTP/1.1 200 OK\r\n" +
                    "Content-Type: text/html; charset=utf-8\r\n" +
                    $"Content-Length: {htmlBytes.Length}\r\n" +
                    "X-Content-Type-Options: nosniff\r\n" +
                    "Cache-Control: no-store\r\n" +
                    "Connection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(headers), ct);
                if (!isHead) await stream.WriteAsync(htmlBytes, ct);
                await stream.FlushAsync(ct);
                return false;
            }

            if (pathOnly == DmgRoute)
            {
                string headers =
                    "HTTP/1.1 200 OK\r\n" +
                    "Content-Type: application/x-apple-diskimage\r\n" +
                    "Content-Disposition: attachment; filename=\"SideSpan-Mac.dmg\"\r\n" +
                    $"Content-Length: {dmgSize}\r\n" +
                    $"X-Content-SHA256: {sha256}\r\n" +
                    "X-Content-Type-Options: nosniff\r\n" +
                    "Cache-Control: no-store\r\n" +
                    "Connection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(headers), ct);
                if (isHead)
                {
                    await stream.FlushAsync(ct);
                    return false;
                }

                long sent = 0;
                byte[] chunk = new byte[65536];
                using var fs = new FileStream(dmgPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
                while (true)
                {
                    int r = await fs.ReadAsync(chunk, ct);
                    if (r <= 0) break;
                    transfer.CancelAfter(TimeSpan.FromSeconds(30));
                    await stream.WriteAsync(chunk.AsMemory(0, r), ct);
                    sent += r;
                }
                await stream.FlushAsync(ct);
                return sent == dmgSize;
            }

            await SendSimpleResponse(stream, ct, "404 Not Found", "text/plain; charset=utf-8", "Not Found\n");
            return false;
        }
        catch (OperationCanceledException) when (transfer.IsCancellationRequested) { return false; }
        catch (Exception ex) when (ex is IOException or SocketException)
        {
            _logger?.Warn("DmgHttp", $"Transfer aborted for peer={remoteIp}: {ex.Message}");
            return false;
        }
    }

    public static bool IsAllowedPeer(IPAddress remoteIp, IPAddress bindIp, HashSet<string> allowedPeers, bool allowLoopback, IPAddress? mask = null)
    {
        if (allowLoopback && IPAddress.IsLoopback(remoteIp))
            return true;

        if (allowedPeers.Count > 0)
        {
            string bare = remoteIp.ToString();
            int pct = bare.IndexOf('%');
            string noScope = pct >= 0 ? bare[..pct] : bare;
            return allowedPeers.Contains(bare) || allowedPeers.Contains(noScope);
        }

        if (remoteIp.AddressFamily == AddressFamily.InterNetwork && bindIp.AddressFamily == AddressFamily.InterNetwork)
        {
            byte[] rb = remoteIp.GetAddressBytes();
            byte[] bb = bindIp.GetAddressBytes();
            var bits = mask?.GetAddressBytes() ?? (bb[0] == 169 && bb[1] == 254
                ? new byte[] { 255, 255, 0, 0 } : new byte[] { 255, 255, 255, 0 });
            return bits.Length == 4 && Enumerable.Range(0, 4).All(i => (rb[i] & bits[i]) == (bb[i] & bits[i]));
        }

        return remoteIp.AddressFamily == AddressFamily.InterNetworkV6 && remoteIp.IsIPv6LinkLocal && bindIp.IsIPv6LinkLocal && remoteIp.ScopeId == bindIp.ScopeId;
    }

    private static int FindHeaderEnd(byte[] buf, int length)
    {
        for (int i = 0; i <= length - 4; i++)
        {
            if (buf[i] == '\r' && buf[i + 1] == '\n' && buf[i + 2] == '\r' && buf[i + 3] == '\n')
                return i + 4;
        }
        return -1;
    }

    private static async Task SendSimpleResponse(NetworkStream stream, CancellationToken ct, string status, string contentType, string body, string extraHeaders = "")
    {
        byte[] bytes = Encoding.UTF8.GetBytes(body);
        string resp =
            $"HTTP/1.1 {status}\r\n" +
            $"Content-Type: {contentType}\r\n" +
            $"Content-Length: {bytes.Length}\r\n" +
            extraHeaders +
            "X-Content-Type-Options: nosniff\r\n" +
            "Cache-Control: no-store\r\n" +
            "Connection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(resp), ct);
        await stream.WriteAsync(bytes, ct);
        await stream.FlushAsync(ct);
    }

    public static Task<string> ComputeSha256Async(string path, CancellationToken ct) =>
        Task.Run(async () =>
        {
            using var file = File.OpenRead(path);
            return Convert.ToHexStringLower(await SHA256.HashDataAsync(file, ct));
        }, ct);

    public static string ComputeSha256(string path)
    {
        using var fs = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(fs));
    }

    private static string BuildLandingHtml(long sizeBytes, double sizeMb, string sha256, string host, int port) => $$"""
        <!doctype html>
        <html lang="zh-CN">
        <head>
          <meta charset="utf-8" />
          <title>SideSpan Mac 客户端下载</title>
          <style>
            body { font-family: -apple-system, BlinkMacSystemFont, "Segoe UI", sans-serif; max-width: 640px; margin: 48px auto; padding: 0 20px; line-height: 1.6; color: #1d1d1f; }
            .card { border: 1px solid #d2d2d7; border-radius: 12px; padding: 24px; background: #fbfbfd; }
            .btn { display: inline-block; margin-top: 12px; padding: 12px 22px; background: #0071e3; color: #fff; text-decoration: none; border-radius: 8px; font-weight: 600; }
            code { display: block; background: #f0f0f5; padding: 10px 12px; border-radius: 6px; font-size: 12px; word-break: break-all; }
          </style>
        </head>
        <body>
          <div class="card">
            <h2>SideSpan Mac 客户端下载</h2>
            <p>直连地址：<code>http://{{host}}:{{port}}{{DmgRoute}}</code></p>
            <p>大小：<strong>{{sizeMb:F2}} MB</strong>（{{sizeBytes}} 字节）</p>
            <a class="btn" href="{{DmgRoute}}">下载 SideSpan-Mac.dmg</a>
            <h3>SHA-256 校验值</h3>
            <code>{{sha256}}</code>
            <p>下载完成后打开 DMG，将 SideSpan 拖入 Applications（非管理员账号可拖入 ~/Applications）。首次双击如被拦截，右键菜单→打开一次即可。</p>
          </div>
        </body>
        </html>
        """;
}
