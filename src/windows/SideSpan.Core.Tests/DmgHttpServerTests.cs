using System.Net;
using SideSpan.Core.Network;
using Xunit;

namespace SideSpan.Core.Tests;

public sealed class DmgHttpServerTests : IDisposable
{
    private readonly string _tempDmg = Path.Combine(Path.GetTempPath(), $"sidespan-test-{Guid.NewGuid():N}.dmg");

    public DmgHttpServerTests()
    {
        File.WriteAllBytes(_tempDmg, [.. Enumerable.Range(0, 4096).Select(i => (byte)(i % 251))]);
    }

    [Theory]
    [InlineData("0.0.0.0")]
    [InlineData("::")]
    [InlineData("*")]
    public void ValidateBindAddress_RejectsWildcardAddresses(string bind)
    {
        Assert.Throws<ArgumentException>(() => DmgHttpServer.ValidateBindAddress(bind));
    }

    [Fact]
    public async Task Server_EnforcesMethodsPathsWhitelistAndAutoExits()
    {
        var server = new DmgHttpServer();
        var portTcs = new TaskCompletionSource<int>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var serverTask = server.RunAsync(
            new DmgHttpServerOptions(
                DmgPath: _tempDmg,
                BindAddress: "127.0.0.1",
                Port: 0,
                IdleTimeout: TimeSpan.FromSeconds(10),
                AllowedPeers: ["127.0.0.1"],
                AutoExitAfterComplete: true,
                AllowLoopback: true),
            onListening: (port, _) => portTcs.TrySetResult(port),
            ct: cts.Token);

        int port = await portTcs.Task;
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
        string baseUrl = $"http://127.0.0.1:{port}";

        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync($"{baseUrl}/")).StatusCode);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await http.PostAsync($"{baseUrl}/", new StringContent("x"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"{baseUrl}/other")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(new HttpRequestMessage(HttpMethod.Head, $"{baseUrl}{DmgHttpServer.DmgRoute}"))).StatusCode);

        // Full download triggers auto-exit
        byte[] downloaded = await http.GetByteArrayAsync($"{baseUrl}{DmgHttpServer.DmgRoute}");
        Assert.Equal(4096, downloaded.Length);
        Assert.True(await serverTask.WaitAsync(TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public async Task Server_RejectsNonWhitelistedPeerWith403()
    {
        var server = new DmgHttpServer();
        var portTcs = new TaskCompletionSource<int>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var serverTask = server.RunAsync(
            new DmgHttpServerOptions(
                DmgPath: _tempDmg,
                BindAddress: "127.0.0.1",
                Port: 0,
                IdleTimeout: TimeSpan.FromSeconds(5),
                AllowedPeers: ["192.168.88.99"],
                AutoExitAfterComplete: true,
                AllowLoopback: false),
            onListening: (port, _) => portTcs.TrySetResult(port),
            ct: cts.Token);

        int port = await portTcs.Task;
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
        var resp = await http.GetAsync($"http://127.0.0.1:{port}/");
        Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);

        await cts.CancelAsync();
        try { await serverTask; } catch (OperationCanceledException) { }
    }

    public void Dispose()
    {
        try { if (File.Exists(_tempDmg)) File.Delete(_tempDmg); } catch { }
    }
}
