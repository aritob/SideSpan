using System.Net;
using SideSpan.Core.Storage;
using SideSpan.Core.Streaming;
using Xunit;

namespace SideSpan.Core.Tests;

public sealed class SunshineApiClientTests
{
    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        public int CallCount;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref CallCount);
            return responder(request);
        }
    }

    [Fact]
    public async Task SubmitPinAsync_UsesModernCsrfAndPairingIdFlow()
    {
        string? seenCsrf = null;
        string? seenBody = null;
        var handler = new StubHandler(async req =>
        {
            string path = req.RequestUri!.AbsolutePath;
            if (req.Method == HttpMethod.Get && path == "/api/csrf-token")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"csrf_token":"tok-123"}""") };
            if (req.Method == HttpMethod.Get && path == "/api/pin")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"pairings":[{"id":"pair-abc","name":"Mac","address":"fe80::1"}]}""") };
            if (req.Method == HttpMethod.Post && path == "/api/pin")
            {
                seenCsrf = req.Headers.TryGetValues("X-CSRF-Token", out var vals) ? vals.FirstOrDefault() : null;
                seenBody = await req.Content!.ReadAsStringAsync();
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"status":true}""") };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var client = new SunshineApiClient(new Uri("https://127.0.0.1:48990/"), handler);
        var res = await client.SubmitPinAsync(new SunshineAdminCredentials("u", "p"), "6200", "MacBook");
        Assert.True(res.Success);
        Assert.Equal("tok-123", seenCsrf);
        Assert.Contains("\"pairing_id\":\"pair-abc\"", seenBody);
        Assert.Contains("\"pin\":\"6200\"", seenBody);
    }

    [Fact]
    public async Task SubmitPinAsync_CoalescesConcurrentDuplicateRequests()
    {
        var gate = new TaskCompletionSource();
        var handler = new StubHandler(async req =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/csrf-token")
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            Assert.Equal("/api/pin", req.RequestUri!.AbsolutePath);
            await gate.Task;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"status":"true"}""") };
        });

        using var client = new SunshineApiClient(new Uri("https://127.0.0.1:48990/"), handler);
        var auth = new SunshineAdminCredentials("sidespan-admin", "StrongPass_123456789");

        var t1 = client.SubmitPinAsync(auth, "1234", "MacBook");
        var t2 = client.SubmitPinAsync(auth, "1234", "MacBook");
        await Task.Delay(50);
        gate.SetResult();

        var results = await Task.WhenAll(t1, t2);
        Assert.All(results, r => Assert.True(r.Success));
        Assert.Equal(2, handler.CallCount); // 1x /api/csrf-token (404 fallback) + 1x coalesced POST /api/pin
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, SunshineApiErrorKind.Unauthorized)]
    [InlineData(HttpStatusCode.TemporaryRedirect, SunshineApiErrorKind.BadRequest)]
    [InlineData(HttpStatusCode.Conflict, SunshineApiErrorKind.Conflict)]
    [InlineData(HttpStatusCode.BadRequest, SunshineApiErrorKind.BadRequest)]
    [InlineData(HttpStatusCode.InternalServerError, SunshineApiErrorKind.ServerError)]
    public async Task ProbeAuthAsync_ClassifiesHttpErrors(HttpStatusCode code, SunshineApiErrorKind expected)
    {
        var handler = new StubHandler(_ => Task.FromResult(new HttpResponseMessage(code)));
        using var client = new SunshineApiClient(new Uri("https://127.0.0.1:48990/"), handler);
        var res = await client.ProbeAuthAsync(new SunshineAdminCredentials("u", "p"));
        Assert.False(res.Success);
        Assert.Equal(expected, res.ErrorKind);
        Assert.Equal((int)code, res.StatusCode);
    }

    [Fact]
    public void Constructor_RejectsNonLoopbackBaseUri()
    {
        var handler = new StubHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        Assert.Throws<ArgumentException>(() => new SunshineApiClient(new Uri("https://192.168.88.1:48990/"), handler));
    }

    [Fact]
    public async Task InitializePasswordAsync_UsesPostApiPasswordWithoutAuthHeader()
    {
        HttpRequestMessage? captured = null;
        var handler = new StubHandler(req =>
        {
            captured = req;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"status":"true"}""") });
        });

        using var client = new SunshineApiClient(new Uri("https://127.0.0.1:48990/"), handler);
        var res = await client.InitializePasswordAsync(new SunshineAdminCredentials("sidespan-admin", "Secret_1234567890"));
        Assert.True(res.Success);
        Assert.NotNull(captured);
        Assert.Equal(HttpMethod.Post, captured!.Method);
        Assert.Equal("/api/password", captured.RequestUri!.AbsolutePath);
        Assert.Null(captured.Headers.Authorization);
    }
}
