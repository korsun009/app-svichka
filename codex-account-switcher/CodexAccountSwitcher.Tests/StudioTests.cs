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
public sealed class StudioTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("studio-test-").FullName;
    public void Dispose() => Directory.Delete(root, true);
    private sealed class Handler : HttpMessageHandler
    {
        public List<(string Path, string Body)> Calls = [];
        public HttpStatusCode Status = HttpStatusCode.OK;
        public string MediaType = "application/json";
        public Action? OnSend;
        public string Result = """{"data":[{"b64_json":"iVBORw0KGgo="}]}""";
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken token)
        {
            Assert.Equal("chatgpt.com", req.RequestUri!.Host);
            Assert.Equal("synthetic", req.Headers.Authorization!.Parameter);
            Assert.Equal("fixture", req.Headers.GetValues("ChatGPT-Account-Id").Single());
            Calls.Add((req.RequestUri.AbsolutePath, await req.Content!.ReadAsStringAsync(token)));
            OnSend?.Invoke();
            return new(Status) { Content = new StringContent(Result,Encoding.UTF8,MediaType) };
        }
    }

    [Fact]
    public async Task OptInAndTypedRequestsUseSelectedProfileWithoutPublishingCredentials()
    {
        var db = new SqliteAppDatabase(Path.Combine(root,"db"));
        db.SetSelectedCodexHome(root);
        var layout = CodexHomeLayout.FromHome(root);
        var svc = AccountSwitcherService.CreateDefault(layout, db);
        var name = svc.AddProfile("Studio").Name;
        new ProfileCredentialStore(layout,new RealFileSystem()).Write(name,
            """{"tokens":{"account_id":"fixture","access_token":"synthetic","refresh_token":"fixture"}}"""u8.ToArray());
        var handler = new Handler();
        var bridge = new DesktopBridgeServer(db, httpClientFactory: () => new HttpClient(handler,false));
        Task<JsonElement> Run(string id, object data, bool allow = true) => ApiCatalog.ExecuteAsync(bridge,
            ApiCatalog.Actions.Single(a => a.Id == id), JsonSerializer.SerializeToElement(data), () => allow, default);
        var model = "gpt-image-2.6-sunburst";
        var image = new {name,kind="image",prompt="Landscape",model};
        await Assert.ThrowsAsync<InvalidOperationException>(()=>Run("studio.run",image));
        await Run("studio.configure",new {name,model,image=true,audio=true,search=true});
        await Run("studio.configure",new {selection=new {image=name,audio=name,search=name}});
        await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>Run("studio.run",image,false));
        Assert.Empty(handler.Calls);
        var state = await Run("studio.read",new {});
        Assert.DoesNotContain("synthetic",state.ToString());
        Assert.Equal(name,state.GetProperty("selection").GetProperty("image").GetString());
        Assert.Equal(5,state.GetProperty("models").GetArrayLength());
        var result = await Run("studio.run",image);
        Assert.Equal("iVBORw0KGgo=",result.GetProperty("image").GetString());
        Assert.EndsWith("/images/generations",handler.Calls[0].Path);
        Assert.Contains(model,handler.Calls[0].Body);
        await Run("studio.run",new {name,kind="image",prompt="edit",mime="image/png",file="iVBORw0KGgo="});
        Assert.EndsWith("/images/edits",handler.Calls[1].Path);
        Assert.Contains("image_url",handler.Calls[1].Body);
        handler.Result = """{"text":"Привет"}""";
        var transcribed = await Run("studio.run",new {name,kind="audio",mime="audio/wav",file="UklGRgAAAABXQVZF"});
        Assert.Equal("Привет",transcribed.GetProperty("text").GetString());
        handler.Result = """
            data: {"type":"response.completed","response":{"output":[{"type":"web_search_call"},{"type":"message","content":[{"type":"output_text","text":"Answer","annotations":[{"url":"https://example.org/"}]}]}]}}

            """;
        var search = await Run("studio.run",new {name,kind="search",prompt="find"});
        Assert.Contains("example.org",search.GetProperty("text").GetString());
        Assert.Contains("web_search",handler.Calls[3].Body);
        await bridge.SendGreetingAsync(name,default);
        Assert.DoesNotContain("web_search",handler.Calls[4].Body);
        Assert.False(File.Exists(layout.AuthJsonPath));
        var archive = svc.ExportProfiles([name],"test-password");
        var other = CodexHomeLayout.FromHome(Path.Combine(root,"clean"));
        var clean = new SqliteAppDatabase(Path.Combine(root,"clean","db"));
        AccountSwitcherService.CreateDefault(other,clean).ImportProfiles(archive,"test-password");
        var imported = Assert.Single(clean.LoadProfiles(other));
        Assert.Equal(model,imported.Tools.Model);
        Assert.True(imported.Tools.Audio && imported.Tools.Image && imported.Tools.Search);
        Assert.NotEqual(name,imported.Name);
    }

    [Theory]
    [InlineData("gpt-image-2")]
    [InlineData("gpt-image-2.5")]
    [InlineData("gpt-image-2.5-flare")]
    [InlineData("gpt-image-2.5-sunburst")]
    [InlineData("gpt-image-2.6-sunburst")]
    public async Task GenerationAndEditKeepExactRequestedModel(string model)
    {
        var handler = new Handler();
        using var client = new HttpClient(handler);
        var auth = CodexUsageService.AuthReadResult.Succeeded("synthetic","fixture");
        foreach (var file in new string?[] { null, "iVBORw0KGgo=" })
        {
            var result = await StudioTransport.ExecuteAsync(client,auth,"image","Draw",model,file,"image/png",default);
            Assert.Equal(model,result.Model);
            var (path, body) = handler.Calls.Last();
            Assert.EndsWith(file == null ? "/generations" : "/edits",path);
            using var json = JsonDocument.Parse(body);
            Assert.Equal(model,json.RootElement.GetProperty("model").GetString());
        }
        handler.Status = HttpStatusCode.BadRequest;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            StudioTransport.ExecuteAsync(client,auth,"image","Draw",model,null,null,default));
        Assert.Equal(3,handler.Calls.Count);
    }

    [Fact]
    public async Task ScopedPiStreamAndStudioPreserveQuotaErrorsAndCheckRevocation()
    {
        var db = new SqliteAppDatabase(Path.Combine(root,"test.db"));
        db.SetSelectedCodexHome(root);
        db.ConfigureApi(true,8766);
        var layout = CodexHomeLayout.FromHome(root);
        var svc = AccountSwitcherService.CreateDefault(layout, db);
        var name = svc.AddProfile("Test").Name;
        new ProfileCredentialStore(layout,new RealFileSystem()).Write(name,
            """{"tokens":{"account_id":"fixture","access_token":"synthetic"}}"""u8.ToArray());
        svc.UpdateTools(name,new StudioTools(Search:true));
        var limited = db.CreateApiKey("Studio","control",["studio"]);
        var key = db.CreateApiKey("Pi","control",["pi"]);
        var handler = new Handler { MediaType="text/event-stream", Result="data: [DONE]\n\n" };
        var bridge = new DesktopBridgeServer(db,httpClientFactory:()=>new HttpClient(handler,false));
        using var probe = TcpListener.Create(0);
        probe.Start();
        var prefix = $"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}/";
        probe.Stop();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var server = new ManagedRemoteApi(db,bridge,prefix).RunAsync(stop.Token);
        using var client = new HttpClient(new HttpClientHandler { UseProxy=false }) { BaseAddress=new(prefix) };
        try
        {
            var route = $"v1/pi/{Uri.EscapeDataString(name)}/responses";
            var payload = new { model="test-model", input=Array.Empty<string>(), store=true, url="http://example.org" };
            client.DefaultRequestHeaders.Authorization = new("Bearer",limited.Secret);
            using var denied = await client.PostAsJsonAsync(route,payload,stop.Token);
            Assert.Equal(HttpStatusCode.Forbidden,denied.StatusCode);
            Assert.Empty(handler.Calls);
            client.DefaultRequestHeaders.Authorization = new("Bearer",key.Secret);
            using var stream = await client.PostAsJsonAsync(route,payload,stop.Token);
            Assert.Equal(HttpStatusCode.OK,stream.StatusCode);
            Assert.Equal(handler.Result,await stream.Content.ReadAsStringAsync());
            using var sent = JsonDocument.Parse(Assert.Single(handler.Calls).Body);
            Assert.False(sent.RootElement.GetProperty("store").GetBoolean());
            Assert.False(sent.RootElement.TryGetProperty("url",out _));
            handler.Status = HttpStatusCode.TooManyRequests;
            handler.Result = "private upstream response";
            using var rejected = await client.PostAsJsonAsync(route,payload,stop.Token);
            Assert.Equal(HttpStatusCode.TooManyRequests,rejected.StatusCode);
            Assert.DoesNotContain("private",await rejected.Content.ReadAsStringAsync());
            client.DefaultRequestHeaders.Authorization = new("Bearer",limited.Secret);
            var search = new {name,kind="search",prompt="query"};
            using var quota = await client.PostAsJsonAsync("v1/studio/run",search,stop.Token);
            Assert.Equal(HttpStatusCode.TooManyRequests,quota.StatusCode);
            handler.Status = HttpStatusCode.OK;
            handler.Result = """
                data: {"type":"response.completed","response":{"output":[{"type":"web_search_call"},{"type":"message","content":[{"text":"private answer"}]}]}}
                """;
            handler.OnSend = ()=>db.DeleteApiKey(limited.Id);
            using var revoked = await client.PostAsJsonAsync("v1/studio/run",search,stop.Token);
            Assert.Equal(HttpStatusCode.Unauthorized,revoked.StatusCode);
            Assert.DoesNotContain("private",await revoked.Content.ReadAsStringAsync());
        }
        finally { stop.Cancel(); await server; }
    }

    [Fact]
    public void IntegrationKeyBoundToInstallAndScopeRotatesAndRevokes()
    {
        var db = new SqliteAppDatabase(Path.Combine(root,"test.db"));
        var store = new IntegrationStore(db,Path.Combine(root,"integration"));
        Assert.Throws<InvalidOperationException>(()=>store.Connect("pi",false,true));
        db.ConfigureApi(true,8766);
        store.Connect("pi",false,true);
        var key = Assert.Single(db.ListApiKeys());
        Assert.Contains("pi",key.Groups);
        Assert.DoesNotContain("studioConfig",key.Groups);
        var raw = File.ReadAllText(Path.Combine(root,"integration","pi.json"));
        Assert.DoesNotContain("cas_",raw);
        var bytes = JsonDocument.Parse(raw).RootElement.GetProperty("protectedKey").GetBytesFromBase64();
        var secret = Encoding.UTF8.GetString(System.Security.Cryptography.ProtectedData.Unprotect(bytes,null,
            System.Security.Cryptography.DataProtectionScope.CurrentUser));
        var grant = db.ApiGrant(secret)!;
        Assert.False(grant.Allows(ApiCatalog.Actions.Single(a=>a.Id=="limits.archive-reset")));
        Assert.True(grant.Allows(ApiCatalog.Actions.Single(a=>a.Id=="limits.list")));
        store.Connect("pi",true,false);
        Assert.Null(db.ApiGrant(secret));
        Assert.DoesNotContain("pi",Assert.Single(db.ListApiKeys()).Groups);
        store.Disconnect("pi");
        Assert.Empty(db.ListApiKeys());
        Assert.False(File.Exists(Path.Combine(root,"integration","pi.json")));
        Assert.Throws<InvalidDataException>(()=>store.Connect("../other",true,true));
    }

    [Fact]
    public void CatalogSeparatesPermissionsAndRejectsArbitraryRoutes()
    {
        var run = ApiCatalog.Actions.Single(a => a.Id=="studio.run");
        Assert.False(new ApiGrant("read",["studio"]).Allows(run));
        Assert.False(new ApiGrant("control",["profiles"]).Allows(run));
        Assert.Throws<InvalidDataException>(()=>run.Validate(JsonSerializer.SerializeToElement(
            new {kind="image",name="A",prompt="test",model="cx/gpt-image-2"})));
        Assert.Throws<InvalidDataException>(()=>run.Validate(JsonSerializer.SerializeToElement(
            new {kind="audio",name="A",path="file"})));
    }
}
