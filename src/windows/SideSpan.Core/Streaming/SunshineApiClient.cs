using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using SideSpan.Core.Storage;

namespace SideSpan.Core.Streaming;

public enum SunshineApiErrorKind
{
    None,
    Unauthorized,
    Conflict,
    BadRequest,
    NetworkError,
    ServerError
}

public sealed record SunshineApiResult(
    bool Success,
    int StatusCode,
    SunshineApiErrorKind ErrorKind,
    string Body,
    string Message);

/// <summary>
/// Loopback-only HTTPS/HTTP client for managing the private Sunshine Web API.
/// Always bypasses system proxies (UseProxy = false), uses POST /api/password instead of CLI --creds,
/// coalesces duplicate concurrent /api/pin submissions, and classifies 401/409/400 cleanly.
/// </summary>
public sealed class SunshineApiClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly Uri _baseUri;
    private readonly SemaphoreSlim _pinLock = new(1, 1);
    private readonly DiagnosticLogger? _logger;
    private readonly bool _ownsHttp;
    private string? _lastInFlightPin;
    private Task<SunshineApiResult>? _inFlightPinTask;

    public SunshineApiClient(int webUiPort, bool useHttps = true, DiagnosticLogger? logger = null)
        : this(new Uri($"{(useHttps ? "https" : "http")}://127.0.0.1:{webUiPort}/"), CreateLoopbackHandler(), ownsHttp: true, logger)
    {
    }

    public SunshineApiClient(Uri baseUri, HttpMessageHandler handler, bool ownsHttp = false, DiagnosticLogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(baseUri);
        ArgumentNullException.ThrowIfNull(handler);
        if (!baseUri.IsLoopback)
            throw new ArgumentException($"SunshineApiClient only permits loopback URIs, got: {baseUri}", nameof(baseUri));

        _baseUri = baseUri;
        _http = new HttpClient(handler, disposeHandler: ownsHttp)
        {
            BaseAddress = _baseUri,
            Timeout = TimeSpan.FromSeconds(10)
        };
        _ownsHttp = ownsHttp;
        _logger = logger;
    }

    private static HttpClientHandler CreateLoopbackHandler() => new()
    {
        UseProxy = false,
        Proxy = null,
        AllowAutoRedirect = false, // Prevent 307 -> /welcome HTML from masquerading as 200 OK auth success!
        ServerCertificateCustomValidationCallback = (req, _, _, _) =>
            req.RequestUri != null && req.RequestUri.IsLoopback
    };

    /// <summary>
    /// Initializes admin credentials on a fresh private Sunshine instance via POST /api/password.
    /// Never uses CLI `sunshine.exe --creds` (which can overwrite the system default sunshine_state.json).
    /// </summary>
    public async Task<SunshineApiResult> InitializePasswordAsync(
        SunshineAdminCredentials credentials,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        var payload = new
        {
            currentUsername = "",
            currentPassword = "",
            newUsername = credentials.Username,
            newPassword = credentials.Password,
            confirmNewPassword = credentials.Password
        };

        var result = await SendJsonAsync(HttpMethod.Post, "api/password", payload, auth: null, ct);
        _logger?.Info("SunshineApi", $"POST /api/password -> status={result.StatusCode} ok={result.Success} kind={result.ErrorKind}");
        return result;
    }

    public Task<SunshineApiResult> GetAppsAsync(SunshineAdminCredentials auth, CancellationToken ct = default)
        => SendJsonAsync(HttpMethod.Get, "api/apps", payload: null, auth, ct);

    public Task<SunshineApiResult> CloseActiveAppAsync(SunshineAdminCredentials auth, CancellationToken ct = default)
        => SendJsonAsync(HttpMethod.Post, "api/apps/close", payload: new { }, auth, ct);

    public Task<SunshineApiResult> ProbeAuthAsync(SunshineAdminCredentials auth, CancellationToken ct = default)
        => SendJsonAsync(HttpMethod.Get, "api/apps", payload: null, auth, ct);

    /// <summary>
    /// Submits a pairing PIN to /api/pin. Supports modern Sunshine (2026+) requiring
    /// GET /api/pin (pairing_id) + GET /api/csrf-token (X-CSRF-Token header),
    /// with seamless fallback to legacy { pin, name } when /api/csrf-token returns 404.
    /// Coalesces duplicate concurrent requests for the same PIN.
    /// </summary>
    public async Task<SunshineApiResult> SubmitPinAsync(
        SunshineAdminCredentials auth,
        string pin,
        string deviceName,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(auth);
        if (string.IsNullOrWhiteSpace(pin) || pin.Length != 4 || !pin.All(char.IsDigit))
            return new SunshineApiResult(false, 400, SunshineApiErrorKind.BadRequest, "", "PIN must be exactly 4 digits.");

        Task<SunshineApiResult> task;
        await _pinLock.WaitAsync(ct);
        try
        {
            if (_inFlightPinTask != null && !_inFlightPinTask.IsCompleted && string.Equals(_lastInFlightPin, pin, StringComparison.Ordinal))
            {
                _logger?.Debug("SunshineApi", "Coalesced duplicate concurrent /api/pin submission.");
                task = _inFlightPinTask;
            }
            else
            {
                _lastInFlightPin = pin;
                task = SubmitPinCoreAsync(auth, pin, deviceName, ct);
                _inFlightPinTask = task;
            }
        }
        finally
        {
            _pinLock.Release();
        }

        return await task;
    }

    private async Task<SunshineApiResult> SubmitPinCoreAsync(
        SunshineAdminCredentials auth,
        string pin,
        string deviceName,
        CancellationToken ct)
    {
        // Modern Sunshine (2026+): fetch CSRF token + pending pairing_id first
        var csrfRes = await SendJsonAsync(HttpMethod.Get, "api/csrf-token", payload: null, auth, ct);
        if (csrfRes.Success)
        {
            string? csrfToken = TryExtractJsonString(csrfRes.Body, "csrf_token");
            if (!string.IsNullOrWhiteSpace(csrfToken))
            {
                var pendingRes = await SendJsonAsync(HttpMethod.Get, "api/pin", payload: null, auth, ct);
                string? pairingId = pendingRes.Success ? TryExtractSinglePairingId(pendingRes.Body) : null;
                if (string.IsNullOrWhiteSpace(pairingId))
                {
                    return new SunshineApiResult(false, 400, SunshineApiErrorKind.BadRequest, "",
                        "No pending pairing request found. Click Connect on Mac first.");
                }

                var extraHeaders = new Dictionary<string, string> { ["X-CSRF-Token"] = csrfToken };
                var modernRes = await SendJsonAsync(
                    HttpMethod.Post,
                    "api/pin",
                    new { pairing_id = pairingId, pin, name = deviceName },
                    auth,
                    ct,
                    extraHeaders);
                _logger?.Info("SunshineApi", $"POST /api/pin (CSRF+pairing_id) -> status={modernRes.StatusCode} ok={modernRes.Success} kind={modernRes.ErrorKind}");
                return modernRes;
            }
        }

        // Fallback for legacy Sunshine versions without /api/csrf-token
        var legacyRes = await SendJsonAsync(HttpMethod.Post, "api/pin", new { pin, name = deviceName }, auth, ct);
        _logger?.Info("SunshineApi", $"POST /api/pin (legacy) -> status={legacyRes.StatusCode} ok={legacyRes.Success} kind={legacyRes.ErrorKind}");
        return legacyRes;
    }

    private static string? TryExtractJsonString(string json, string propertyName)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String)
                return prop.GetString();
        }
        catch (JsonException) { }
        return null;
    }

    private static string? TryExtractSinglePairingId(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("pairings", out var arr) &&
                arr.ValueKind == JsonValueKind.Array &&
                arr.GetArrayLength() > 0)
            {
                // Prefer the most recent pending pairing entry if multiple exist
                var item = arr[arr.GetArrayLength() - 1];
                if (item.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String)
                    return idProp.GetString();
            }
        }
        catch (JsonException) { }
        return null;
    }

    public async Task<bool> IsReachableAsync(CancellationToken ct = default)
    {
        try
        {
            using var resp = await _http.GetAsync("api/apps", ct);
            return (int)resp.StatusCode is >= 200 and < 500;
        }
        catch
        {
            return false;
        }
    }

    private async Task<SunshineApiResult> SendJsonAsync(
        HttpMethod method,
        string relativePath,
        object? payload,
        SunshineAdminCredentials? auth,
        CancellationToken ct,
        IReadOnlyDictionary<string, string>? extraHeaders = null)
    {
        using var req = new HttpRequestMessage(method, relativePath);
        if (auth != null)
        {
            string raw = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{auth.Username}:{auth.Password}"));
            req.Headers.Authorization = new AuthenticationHeaderValue("Basic", raw);
        }

        if (extraHeaders != null)
        {
            foreach (var kv in extraHeaders)
                req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
        }

        if (payload != null)
        {
            string json = JsonSerializer.Serialize(payload);
            req.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        try
        {
            using var resp = await _http.SendAsync(req, ct);
            string body = await resp.Content.ReadAsStringAsync(ct);
            int code = (int)resp.StatusCode;
            var kind = Classify(resp.StatusCode);
            bool ok = resp.IsSuccessStatusCode;
            return new SunshineApiResult(ok, code, kind, LogRedactor.Redact(body), ok ? "OK" : $"HTTP {code} ({kind})");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new SunshineApiResult(false, 0, SunshineApiErrorKind.NetworkError, "", ex.Message);
        }
    }

    public static SunshineApiErrorKind Classify(HttpStatusCode statusCode) => statusCode switch
    {
        >= HttpStatusCode.OK and < HttpStatusCode.MultipleChoices => SunshineApiErrorKind.None,
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => SunshineApiErrorKind.Unauthorized,
        HttpStatusCode.Conflict => SunshineApiErrorKind.Conflict,
        HttpStatusCode.BadRequest => SunshineApiErrorKind.BadRequest,
        >= HttpStatusCode.InternalServerError => SunshineApiErrorKind.ServerError,
        _ => SunshineApiErrorKind.BadRequest
    };

    public void Dispose()
    {
        _pinLock.Dispose();
        if (_ownsHttp)
            _http.Dispose();
    }
}
