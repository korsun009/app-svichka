using System.Net;
using System.Text.Json;
using CodexAccountSwitcher.Core;
using CodexAccountSwitcher.DesktopBridge;

namespace CodexAccountSwitcher.Tests;

[Collection(nameof(WindowsTimingCollection))]
public sealed class UsageFreshnessTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("usage-refresh-").FullName;
    private readonly CodexHomeLayout _layout;
    private readonly SqliteAppDatabase _database;
    private readonly ProfileCredentialStore _credentials;
    private readonly AccountSwitcherService _switcher;
    private readonly RealFileSystem _files = new();

    public UsageFreshnessTests()
    {
        _layout = CodexHomeLayout.FromHome(_root);
        _database = new SqliteAppDatabase(Path.Combine(_root, "db", "fixture.db"));
        _database.SetSelectedCodexHome(_root);
        _credentials = new ProfileCredentialStore(_layout, _files);
        _switcher = AccountSwitcherService.CreateDefault(_layout, _database);
        File.WriteAllText(_layout.ConfigTomlPath, "");
    }

    private void Save(string name, string account, string token) =>
        _credentials.Write(name, JsonSerializer.SerializeToUtf8Bytes(new { tokens = new { account_id = account, access_token = token } }));

    [Fact]
    public async Task RejectedLoginRetainsLastSuccessOnlyForSameAccountAndRecovers()
    {
        var name = _switcher.AddProfile("Test").Name;
        Save(name, "same", "one");
        using var remote = new Service();
        using var client = new HttpClient(remote);
        Task Refresh() => UsageRefreshWorker.RefreshAsync(_database, _layout, _switcher, _files, client, default);
        await Refresh();
        var lastGood = _database.ReadLimits(_root)[name];
        Assert.True(lastGood.Success);
        remote.Status = HttpStatusCode.Unauthorized;
        await Refresh();
        var failed = _database.ReadLimits(_root)[name];
        Assert.False(failed.Success);
        Assert.Equal(lastGood.FetchedAt, failed.FetchedAt);
        Assert.Equal(75, failed.Weekly?.PercentLeft);
        Assert.Equal("Free", failed.PlanName);

        var bridge = new DesktopBridgeServer(_database);
        async Task<DesktopLimitDto> Limits()
        {
            var response = await bridge.HandleLineAsync("""{"id":"test","command":"getLimits"}""", default);
            Assert.True(response.Ok, response.Error);
            return Assert.Single(Assert.IsType<DesktopLimitDto[]>(response.Data));
        }
        Save(name, "same", "two");
        var rotated = await Limits();
        Assert.False(rotated.Success);
        Assert.Equal(75, Assert.IsType<CodexUsageWindow>(rotated.Weekly).PercentLeft);
        await Refresh();
        Assert.Equal(lastGood.FetchedAt, (await Limits()).FetchedAt);
        Save(name, "other", "three");
        Assert.Null((await Limits()).Weekly);
        await Refresh();
        Assert.Null((await Limits()).Weekly);
        remote.Status = HttpStatusCode.OK;
        remote.Plan = "prolite";
        await Refresh();
        Assert.Equal("Pro 100", (await Limits()).PlanName);
        Assert.True((await Limits()).Success);
    }

    [Fact]
    public async Task ABlockedProfileDoesNotHoldBackOtherResults()
    {
        var blocked = _switcher.AddProfile("Blocked").Name;
        var ready = _switcher.AddProfile("Fast").Name;
        Save(blocked, "a", "blocked");
        Save(ready, "b", "ready");
        using var remote = new Service();
        using var client = new HttpClient(remote);
        var refresh = UsageRefreshWorker.RefreshAsync(_database, _layout, _switcher, _files, client, default);
        try
        {
            await remote.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            for (var i = 0; i < 30 && !_database.ReadLimits(_root).ContainsKey(ready); i++) await Task.Delay(25);
            Assert.True(_database.ReadLimits(_root).ContainsKey(ready));
            Assert.False(refresh.IsCompleted);
        }
        finally
        {
            remote.Release.TrySetResult();
            await refresh;
        }
    }

    private sealed class Service : HttpMessageHandler
    {
        public HttpStatusCode Status = HttpStatusCode.OK;
        public string Plan = "free";
        public TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("credits")) return new(HttpStatusCode.NotFound);
            if (req.Headers.Authorization?.Parameter == "blocked")
            {
                Started.TrySetResult();
                await Release.Task.WaitAsync(ct);
            }
            return new(Status) { Content = new StringContent(JsonSerializer.Serialize(new
            {
                plan_type = Plan, weekly = new { percent_left = 75 }
            })) };
        }
    }

    public void Dispose() => Directory.Delete(_root, true);
}
