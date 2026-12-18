using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using CodexAccountSwitcher.Core;
using CodexAccountSwitcher.DesktopBridge;
using CodexAccountSwitcher.Remote;

namespace CodexAccountSwitcher.Tests;

[Collection(nameof(WindowsTimingCollection))]
public sealed class PeerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "svichka-peers", Guid.NewGuid().ToString("N"));
    private SqliteAppDatabase Db => new(Path.Combine(_root, "test.db"));
    private static readonly string Direct = "cas_" + new string('a',16) + "_" + new string('b',64);
    private static readonly string Device = Guid.NewGuid().ToString("N");
    private static readonly string Client = "svc_" + Device + "_" + new string('c', 43);

    [Fact]
    public void KeysAreDeviceBoundAndNeverReturned()
    {
        var db = Db;
        var peer = db.CreatePeer("Office", "direct", "https://office.example/path/v1/", Direct);
        Assert.Equal("https://office.example/path/v1/",peer.Endpoint);
        Assert.Equal(peer,Assert.Single(Db.ListPeers()));
        Assert.Equal(Direct,Db.PeerKey(peer));
        Assert.DoesNotContain(Direct,JsonSerializer.Serialize(db.ListPeers()));
        Assert.DoesNotContain(Direct,Encoding.Latin1.GetString(File.ReadAllBytes(db.DatabasePath)));
        Assert.Throws<InvalidOperationException>(() => db.PeerKey(peer with { Endpoint="https://invalid.example/" }));
        Assert.Throws<ArgumentException>(() => db.CreatePeer("Duplicate","direct",peer.Endpoint,Direct));
        Assert.Throws<ArgumentException>(() => db.CreatePeer("Myself","direct","https://self.example",db.CreateApiKey("local","control").Secret));
        Assert.True(db.DeletePeer(peer.Id));
        Assert.Empty(Db.ListPeers());
        Assert.Throws<InvalidOperationException>(() => db.PeerKey(peer));
    }

    [Theory]
    [InlineData("http://office.example")]
    [InlineData("http://192.168.0.2/")]
    [InlineData("http://localhost.example/")]
    [InlineData("https://user:pass@example.com/")]
    [InlineData("https://example.com/?token=anything")]
    [InlineData("https://example.com/#fragment")]
    public void RejectsUnsafeAddresses(string endpoint) =>
        Assert.Throws<ArgumentException>(() => Db.CreatePeer("Office","direct",endpoint,Direct));

    [Fact]
    public void RejectsMixedCredentialsAndUnsafeBinds()
    {
        var db = Db;
        Assert.Throws<ArgumentException>(() => db.CreatePeer("Office","direct","https://office.example",Client));
        Assert.Throws<ArgumentException>(() => db.CreatePeer("Office","companion","https://gateway.example",Direct,Device));
        Assert.Throws<ArgumentException>(() => db.CreatePeer("Office","companion","https://gateway.example",Client,"../"));
        Assert.Throws<ArgumentException>(() => db.CreatePeer("Office","direct","https://office.example",Direct,null,"AB"));
        Assert.Throws<ArgumentException>(() => PeerListener.Configure(db,true,"192.168.15.2",8767));
        db.ConfigureApi(true,8766);
        foreach (var ip in new[] { "0.0.0.0","10.0.0.0/8","8.8.8.8","169.254.0.1","172.32.0.1","*" })
            Assert.Throws<ArgumentException>(() => PeerListener.Configure(db,true,ip,8767));
        Assert.True(PeerListener.Configure(db,true,"192.168.15.2",8767).Enabled);
        Assert.False(PeerListener.Configure(db,false,"",0).Enabled);
    }

    [Theory]
    [InlineData("studio")]
    [InlineData("studioConfig")]
    [InlineData("pi")]
    public void CompanionRefusesLocalOnlyScopes(string group)
    {
        var db = Db;
        var key = "svd_" + Device + "_" + new string('d',43);
        var service = new RemoteConnectionService(db);
        Assert.Throws<ArgumentException>(() => service.Create("PC","control",["profiles",group],"https://fixture.invalid/",key));
        Assert.Empty(service.List());
    }

    [Fact]
    public async Task PublicPeerSnapshotDoesNotExposeEndpointsOrKeys()
    {
        var db = Db;
        var peer = db.CreatePeer("Office","companion","https://fixture.invalid/",Client,Device);
        var action = ApiCatalog.Actions.Single(a => a.Id == "peers.list");
        var bridge = new DesktopBridgeServer(db, processService:new Processes());
        var result = await ApiCatalog.ExecuteAsync(bridge,action,null,() => true,default);
        var projected = Assert.Single(result.EnumerateArray());
        Assert.Equal(peer.Id,projected.GetProperty("id").GetString());
        Assert.Equal(new[]{"id","label","mode"},projected.EnumerateObject().Select(p => p.Name));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            ApiCatalog.ExecuteAsync(bridge,action,null,() => false,default));
    }

    [Theory]
    [InlineData(0, "missing")]
    [InlineData(1, "done")]
    [InlineData(2, "ambiguous")]
    public async Task OnlySwitchesOneMatchingDisplayNameAndNeverForwardsOtherPeers(int count,string expected)
    {
        var db = Db;
        var peer = db.CreatePeer("PC","direct","http://127.0.0.1:11111/",Direct);
        int posts = 0;
        using var http = new HttpClient(new Handler(async r => {
            Assert.Equal(Direct,r.Headers.Authorization!.Parameter);
            if (r.Method == HttpMethod.Get)
            {
                Assert.Equal("/v1/profiles",r.RequestUri!.AbsolutePath);
                return Response(Enumerable.Range(0,count).Select(i => new {name="pc"+i,displayName="Office",credentialStatus="ready"}));
            }
            Assert.Equal("/v1/switch",r.RequestUri!.AbsolutePath);
            Assert.Equal("{\"name\":\"pc0\"}",await r.Content!.ReadAsStringAsync());
            posts++;
            return Response(new { success=true });
        }));
        Assert.Equal(expected,await new PeerClient(db,peer,http).RunAsync("Office",default));
        Assert.Equal(count == 1 ? 1 : 0,posts);
    }

    [Fact]
    public async Task CompanionQueuesOnlyForBoundPcAndChecksReceipt()
    {
        var db = Db;
        var peer = db.CreatePeer("PC","companion","https://gateway.example/",Client,Device);
        var job = Guid.NewGuid().ToString("N");
        int calls = 0;
        using var http = new HttpClient(new Handler(async r => {
            calls++;
            Assert.Equal(Client,r.Headers.Authorization!.Parameter);
            Assert.StartsWith("/v1/devices/"+Device+"/",r.RequestUri!.AbsolutePath);
            if (calls == 1) return Response(new { state = new Dictionary<string,object> {
                ["profiles.list"] = new[] {new { name="internal", displayName="Office", credentialStatus="ready" }}
            }});
            if (calls == 2)
            {
                Assert.Equal(HttpMethod.Post,r.Method);
                Assert.NotNull(r.Content!.Headers.ContentLength);
                var body = await r.Content.ReadFromJsonAsync<JsonElement>();
                Assert.Equal("profiles.switch",body.GetProperty("action").GetString());
                Assert.Equal("internal",body.GetProperty("args").GetProperty("name").GetString());
                Assert.Equal(60,body.GetProperty("ttlSeconds").GetInt32());
                return Response(new { id=job,outcome="pending" });
            }
            Assert.EndsWith("/jobs/"+job,r.RequestUri!.AbsolutePath);
            return Response(new { id=job,outcome="done" });
        }));
        Assert.Equal("done",await new PeerClient(db,peer,http).RunAsync("Office",default));
        Assert.Equal(3,calls);
    }

    [Fact]
    public async Task TlsListenerChecksPinAndScopeBeforeExecuting()
    {
        var db = Db;
        var target = PrepareTarget(db);
        db.ConfigureApi(true,8766);
        var key = db.CreateApiKey("incoming","control",["profiles"]);
        using var port = new TcpListener(IPAddress.Loopback,0);
        port.Start();
        var number = ((IPEndPoint)port.LocalEndpoint).Port;
        port.Stop();
        var status = PeerListener.Configure(db,true,"127.0.0.1",number);
        var listener = new PeerListener(db,new DesktopBridgeServer(db, processService: new Processes()),status);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var run = listener.RunAsync(stop.Token);
        try
        {
            var sender = new SqliteAppDatabase(Path.Combine(_root,"sender.db"));
            var peer = sender.CreatePeer("PC","direct",$"https://127.0.0.1:{number}",key.Secret,null,status.Fingerprint);
            Assert.Equal("ready",await new PeerClient(sender,peer).RunAsync(null,stop.Token));
            Assert.Equal("done",await new PeerClient(sender,peer).RunAsync("Office",stop.Token));
            Assert.Equal("Office",target.ListProfiles().Single(p => p.Name == target.ReadActiveProfile()).DisplayName);
            sender.DeletePeer(peer.Id);
            var wrong = sender.CreatePeer("PC","direct",peer.Endpoint,key.Secret,null,new string('0',64));
            Assert.Equal("unavailable",await new PeerClient(sender,wrong).RunAsync(null,stop.Token));
            sender.DeletePeer(wrong.Id);
            var readOnly = db.CreateApiKey("read","read",["profiles"]);
            var restricted = sender.CreatePeer("PC","direct",peer.Endpoint,readOnly.Secret,null,status.Fingerprint);
            Assert.Equal("denied",await new PeerClient(sender,restricted).RunAsync(null,stop.Token));
            Assert.Equal("denied",await new PeerClient(sender,restricted).RunAsync("Home",stop.Token));
            Assert.Equal("Office",target.ListProfiles().Single(p => p.Name == target.ReadActiveProfile()).DisplayName);
            db.DeleteApiKey(readOnly.Id);
            Assert.Equal("denied",await new PeerClient(sender,restricted).RunAsync(null,stop.Token));
        }
        finally { stop.Cancel(); await run; }
    }

    [Fact]
    public async Task InvalidPeerSelectionAndFailedLocalLaunchDoNotSendCommands()
    {
        var db = Db;
        PrepareTarget(db);
        var server = new DesktopBridgeServer(db, processService: new Processes());
        var peer = db.CreatePeer("PC","direct","https://fixture.invalid/",Direct);
        foreach (var ids in new[] { new[] {peer.Id,peer.Id}, new[] {"unknown"} })
        {
            var request = JsonSerializer.Serialize(new { id = "1",command = "startProfileSwitch",payload = new {name="unknown",peerIds=ids} });
            var rejected = await server.HandleLineAsync(request,default);
            Assert.False(rejected.Ok);
            Assert.Equal("peers.invalid",rejected.Error);
        }
        var start = JsonSerializer.Serialize(new { id = "1",command = "startProfileSwitch",payload = new {name="unknown",peerIds=new[]{peer.Id}} });
        var admitted = await server.HandleLineAsync(start,default);
        Assert.True(admitted.Ok);
        var ticket = JsonSerializer.SerializeToElement(admitted.Data).GetProperty("operationId").GetString();
        await server.RunAsync(new StringReader(""),TextWriter.Null,default);
        var check = JsonSerializer.Serialize(new { id = "2",command = "getPeerSwitchStatus",payload = new { operationId=ticket } });
        var status = await server.HandleLineAsync(check,default);
        Assert.Equal("skipped",JsonSerializer.SerializeToElement(status.Data)[0].GetProperty("outcome").GetString());
    }

    private AccountSwitcherService PrepareTarget(SqliteAppDatabase db)
    {
        db.SetSelectedCodexHome(_root);
        var layout = CodexHomeLayout.FromHome(_root);
        var target = new AccountSwitcherService(layout,new RealFileSystem(),new Processes(),db);
        foreach (var profile in new[] { "Office", "Home" })
        {
            File.WriteAllText(layout.AuthJsonPath,JsonSerializer.Serialize(new { tokens = new {
                access_token="synthetic-"+profile,account_id="synthetic-"+profile } }));
            Assert.True(target.CreateProfileFromCurrentLogin(profile,null).Success);
        }
        return target;
    }
    private sealed class Processes : ICodexProcessService
    {
        public IReadOnlyList<CodexProcessInfo> FindRunningCodexProcesses() => [];
        public Task StopCodexAsync(TimeSpan timeout, CancellationToken token) => Task.CompletedTask;
        public Task LaunchCodexAsync(CancellationToken token) => Task.CompletedTask;
    }

    private static HttpResponseMessage Response(object data) => new(HttpStatusCode.OK) { Content = JsonContent.Create(data) };
    private sealed class Handler(Func<HttpRequestMessage,Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token) => send(request);
    }
    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root,true);
    }
}
