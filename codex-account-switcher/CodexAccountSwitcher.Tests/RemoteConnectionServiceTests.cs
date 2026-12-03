using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using CodexAccountSwitcher.Core;
using CodexAccountSwitcher.DesktopBridge;
using CodexAccountSwitcher.Remote;

namespace CodexAccountSwitcher.Tests;

public sealed class RemoteConnectionServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "svichka-connections", Guid.NewGuid().ToString("N"));
    private static readonly string Token = "svd_" + new string('a',32) + "_" + new string('x',43);

    [Fact]
    public void StoresScopedCredentialAndNeverRevivesLegacyEntries()
    {
        var database = new SqliteAppDatabase(Path.Combine(_root,"test.db"));
        var service = new RemoteConnectionService(database);
        var created = service.Create("Office", "read", ["limits"], "https://gateway.example/",Token);
        var listed = Assert.Single(service.List());
        Assert.Equal(created.Id, listed.Id);
        Assert.Equal(new[]{"limits"},listed.Groups);
        Assert.DoesNotContain(Token, JsonSerializer.Serialize(listed));
        Assert.DoesNotContain(Token, Encoding.Latin1.GetString(File.ReadAllBytes(database.DatabasePath)));
        Assert.True(service.Delete(created.Id));
        Assert.Empty(service.List());
        Assert.Throws<ArgumentException>(() => service.Create("Old","telegram",["limits"],"https://gateway.example/", Token));
        Assert.Throws<ArgumentException>(() => service.Create("Wrong scope","read",["secrets"],"https://gateway.example/", Token));
    }

    [Theory]
    [InlineData("http://gateway.example")]
    [InlineData("http://127.0.0.1/")]
    [InlineData("https://user:password@example.com/")]
    [InlineData("https://example.com/?token=test")]
    [InlineData("https://example.com/#fragment")]
    public void RequiresExplicitHttpsEndpoint(string endpoint)
    {
        var service = new RemoteConnectionService(new SqliteAppDatabase(Path.Combine(_root,"test.db")));
        Assert.Throws<ArgumentException>(() => service.Create("Office","read",["settings"],endpoint,Token));
    }

    [Fact]
    public async Task OutboundSessionFiltersBothDirectionsAndRestoresReceiptAfterRestart()
    {
        var db = new SqliteAppDatabase(Path.Combine(_root,"test.db"));
        db.SetSelectedCodexHome(_root);
        var service = new RemoteConnectionService(db);
        var link = service.Create("Office","control",["settings"],"https://fixture.example/path/",Token);
        var jobId = Guid.NewGuid().ToString("N");
        var handler = new ExchangeHandler(jobId);
        using var client = new HttpClient(handler);
        var session = new CompanionSession(db,new DesktopBridgeServer(db), db.CompanionLinks(link.Id).Single(), client);
        Assert.True(await session.ExchangeAsync(default));
        Assert.Equal("dark",db.GetSetting("theme"));
        db.SetSetting("theme","light");
        // The server received no ACK. The owner then removed and paired the same enrollment again.
        Assert.True(service.Delete(link.Id));
        link = service.Create("Reconnected","control",["settings"],"https://fixture.example/path/",Token);
        var restarted = new CompanionSession(db,new DesktopBridgeServer(db), db.CompanionLinks(link.Id).Single(), client);
        Assert.True(await restarted.ExchangeAsync(default));
        Assert.Equal("light",db.GetSetting("theme"));
        handler.Action = "profiles.delete";
        handler.JobId = Guid.NewGuid().ToString("N");
        Assert.True(await restarted.ExchangeAsync(default));
        Assert.Equal("done",handler.LastAck);
        handler.Action = null;
        Assert.False(await restarted.ExchangeAsync(default));
        Assert.Equal("forbidden",handler.LastAck);
        Assert.True(service.Delete(link.Id));
        var calls = handler.Calls;
        Assert.False(await restarted.ExchangeAsync(default));
        Assert.Equal(calls,handler.Calls);
    }

    [Fact]
    public void RelinkingAfterLostAcknowledgmentKeepsReceiptsPerServerAndDevice()
    {
        var db = new SqliteAppDatabase(Path.Combine(_root,"test.db"));
        var service = new RemoteConnectionService(db);
        var link = service.Create("PC","control",["settings"],"https://fixture.example/first",Token);
        var job = Guid.NewGuid().ToString("N");
        Assert.Null(db.ReserveJob(link,job));
        db.FinishJob(link,job,"done");
        Assert.True(service.Delete(link.Id));
        var reconnected = service.Create("PC","read",["settings"],"https://fixture.example/first/",Token);
        Assert.Equal("done",db.ReadReceipt(reconnected,job));
        Assert.Equal("done",db.ReserveJob(reconnected,job));
        Assert.True(service.Delete(reconnected.Id));
        var otherService = service.Create("Other","control",["settings"],"https://fixture.example/other/",Token);
        Assert.Null(db.ReadReceipt(otherService,job));
        Assert.Null(db.ReserveJob(otherService,job));
    }

    [Fact]
    public async Task BackupProjectionIsSharedUntilMutationExpiryOrReconnection()
    {
        var reads = 0;
        var revision = "before";
        var clock = new TestClock();
        var cache = new CompanionSnapshotCache((_,_) => Task.FromResult(JsonSerializer.SerializeToElement(++reads)),
            _ => revision,clock);
        var action = ApiCatalog.Actions.Single(a => a.Id == "backups.list");
        var firstLink = clock.Utc;
        Assert.Equal(1,(await cache.Read(action,firstLink,default))!.Value.GetInt32());
        clock.Utc = clock.Utc.AddSeconds(10);
        Assert.Equal(1,(await cache.Read(action,firstLink,default))!.Value.GetInt32());
        revision = "changed";
        Assert.Equal(2,(await cache.Read(action,firstLink,default))!.Value.GetInt32());
        clock.Utc = clock.Utc.AddMinutes(3);
        Assert.Equal(3,(await cache.Read(action,firstLink,default))!.Value.GetInt32());
        clock.Utc = clock.Utc.AddSeconds(1);
        Assert.Equal(4,(await cache.Read(action,clock.Utc,default))!.Value.GetInt32());
    }

    private sealed class TestClock : TimeProvider
    {
        internal DateTimeOffset Utc = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Utc;
    }

    private sealed class ExchangeHandler(string id) : HttpMessageHandler
    {
        public string JobId = id;
        public string? Action = "settings.theme";
        public string? LastAck;
        public int Calls;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
        {
            Calls++;
            Assert.Equal("https://fixture.example/path/v1/device/sync",request.RequestUri!.AbsoluteUri);
            Assert.Equal(Token,request.Headers.Authorization?.Parameter);
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(token);
            var state = body.GetProperty("state");
            if (state.ValueKind == JsonValueKind.Object)
            {
                var field = Assert.Single(state.EnumerateObject());
                Assert.Equal("settings.read",field.Name);
                Assert.False(field.Value.TryGetProperty("chatSnapshot",out _));
                Assert.False(field.Value.TryGetProperty("codexHome",out _));
            }
            var ack = body.GetProperty("ack");
            LastAck = ack.ValueKind == JsonValueKind.Object ? ack.GetProperty("outcome").GetString() : null;
            var job = Action == null ? null : new { id = JobId, action = Action, args = new { theme = "dark" } };
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { protocol = 1, needState = false, job }) };
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root,true);
    }
}
