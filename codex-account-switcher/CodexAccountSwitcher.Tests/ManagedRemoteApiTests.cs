using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using CodexAccountSwitcher.Core;
using CodexAccountSwitcher.DesktopBridge;
using CodexAccountSwitcher.Remote;

namespace CodexAccountSwitcher.Tests;

[Collection(nameof(WindowsTimingCollection))]
public sealed class ManagedRemoteApiTests
{
    [Fact]
    public async Task ScopeRevocationAndPrivateRoutesAreEnforcedOnTheListener()
    {
        var path = Path.Combine(Path.GetTempPath(), "switcher-v3-api", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        var database = new SqliteAppDatabase(Path.Combine(path, "test.db"));
        database.ConfigureApi(true, 8766);
        var scoped = database.CreateApiKey("Read only", "read", ["runtime","profiles"]);
        var control = database.CreateApiKey("Control", "control");
        var portProbe = TcpListener.Create(0);
        portProbe.Start();
        var port = ((IPEndPoint)portProbe.LocalEndpoint).Port;
        portProbe.Stop();
        var endpoint = $"http://127.0.0.1:{port}/";
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var running = new ManagedRemoteApi(database, new DesktopBridgeServer(database), endpoint).RunAsync(stop.Token);
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new(endpoint) };
        try
        {
            using var unauthorized = await client.GetAsync("v1/status", stop.Token);
            Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", scoped.Secret);
            using var authorized = await client.GetAsync("v1/status", stop.Token);
            Assert.Equal(HttpStatusCode.OK, authorized.StatusCode);
            using var forbidden = await client.PostAsync("v1/switch", new StringContent("""{"name":"test"}"""), stop.Token);
            Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
            using var excluded = await client.GetAsync("v1/limits", stop.Token);
            Assert.Equal(HttpStatusCode.Forbidden, excluded.StatusCode);
            Assert.True(database.DeleteApiKey(scoped.Id));
            using var revoked = await client.GetAsync("v1/status", stop.Token);
            Assert.Equal(HttpStatusCode.Unauthorized, revoked.StatusCode);

            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", control.Secret);
            using var inaccessible = await client.GetAsync("v1/keys", stop.Token);
            Assert.Equal(HttpStatusCode.NotFound, inaccessible.StatusCode);
            using var invalid = await client.PostAsync("v1/switch", new StringContent("""{"name":[]}"""), stop.Token);
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        }
        finally
        {
            stop.Cancel();
            await running;
            Directory.Delete(path, recursive: true);
        }
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueuedOperationsRequireCurrentAuthorizationAndAnActiveWorker(bool workerStopped)
    {
        var path = Path.Combine(Path.GetTempPath(), "switcher-v3-api", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        try
        {
            var database = new SqliteAppDatabase(Path.Combine(path, "test.db"));
            var key = database.CreateApiKey("Control", "control");
            var bridge = new DesktopBridgeServer(database);
            using var cancellation = new CancellationTokenSource();
            Task<DesktopBridgeResponse> queued;
            await using (await ApplicationOperationGate.AcquireAsync(database, CancellationToken.None))
            {
                queued = bridge.HandleCommandAsync(new DesktopBridgeRequest("queued", "openCodex", null),
                    cancellation.Token, () => database.AuthenticateApiKey(key.Secret) == "control");
                Assert.False(queued.IsCompleted);
                if (workerStopped) cancellation.Cancel();
                else Assert.True(database.DeleteApiKey(key.Id));
            }
            var result = await queued.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.False(result.Ok);
            Assert.Equal(workerStopped ? "Desktop request was cancelled." : "managed_api_unauthorized", result.Error);
            Assert.Empty(database.ListLogs());
        }
        finally
        {
            Directory.Delete(path, recursive: true);
        }
    }

}
