using System.Text.Json;
using CodexAccountSwitcher.Core;
using CodexAccountSwitcher.DesktopBridge;

namespace CodexAccountSwitcher.Tests;

public sealed class AutomationTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-12-01T10:00:00Z");
    private static readonly AutomationOptions Rules = new(true, 5, 10, 0, ["a", "b", "c"], true, false);
    private static CodexUsageResult Sample(string id, double weekly, int minute = 0, int deadline = 10080) =>
        CodexUsageResult.Succeeded(null, new(weekly, Start.AddMinutes(deadline)), Start.AddMinutes(minute))
        with { AccountFingerprint = id };

    [Fact]
    public void FreshnessBudgetIncludesRoomForNetworkAndRenderer()
    {
        Assert.True(UsageRefreshWorker.RefreshInterval <= TimeSpan.FromSeconds(40));
        var sample = Sample("a", 30);
        Assert.True(sample.IsFresh(Start.AddSeconds(60)));
        Assert.False(sample.IsFresh(Start.AddSeconds(61)));
        Assert.False(sample.IsFresh(Start.AddSeconds(-1)));
        Assert.False((sample with { Success = false }).IsFresh(Start));
    }

    [Fact]
    public void OnlyMovesForwardInConfiguredOrderWithReliableAvailableQuotas()
    {
        var state = new AutomationState();
        var values = new Dictionary<string, CodexUsageResult>
        {
            ["a"] = Sample("a", 10), ["b"] = Sample("b", 100), ["c"] = Sample("c", 30)
        };
        string? Target(AutomationOptions rules) => state.Observe(rules, "a", values, Start).SwitchTo;
        Assert.Null(Target(Rules with { Enabled = false }));
        Assert.Equal("b", Target(Rules));
        Assert.Equal("c", Target(Rules with { Order = ["a", "c", "b"] }));
        Assert.Null(Target(Rules with { Order = ["b", "c", "a"] }));
        Assert.Null(Target(Rules with { Weekly = null }));
        values["b"] = Sample("b", 90, -2);
        Assert.Equal("c", Target(Rules));
        values["b"] = Sample("b", 80) with { Success = false };
        values["c"] = Sample("c", 20) with { FiveHour = new(0, null) };
        Assert.Null(Target(Rules));
        values["c"] = Sample("a", 95);
        Assert.Null(Target(Rules));
        values["c"] = Sample("c", 80);
        values["a"] = Sample("a", 20) with { Monthly = new(0, null) };
        Assert.Equal("c", Target(Rules));
        values["a"] = Sample("a", 20) with { FiveHour = new(5, null) };
        Assert.Equal("c", Target(Rules));
        values["a"] = Sample("a", 0) with { Success = false };
        Assert.Null(Target(Rules));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OnlyConfirmedResetAllowsOneReturnToEarlierProfile(bool enabled)
    {
        var state = new AutomationState();
        var rules = Rules with { ReturnOnReset = enabled };
        string? Observe(CodexUsageResult first, int minute) => state.Observe(rules, "c",
            new Dictionary<string, CodexUsageResult> { ["a"] = first, ["c"] = Sample("c", 50, minute) },
            Start.AddMinutes(minute)).SwitchTo;
        Assert.Null(Observe(Sample("a", 100), 0));
        Assert.Null(Observe(Sample("a", 5, 1, 2), 1));
        Assert.Equal(enabled ? "a" : null, Observe(Sample("a", 100, 2, 10082), 2));
        state.ClaimSwitch("c", "a", Start.AddMinutes(2));
        Assert.Null(Observe(Sample("a", 100, 3, 10083), 3));
        Assert.Null(Observe(Sample("a", 0, 4, 5), 4));
        Assert.Null(Observe(Sample("other-account", 100, 5, 10085), 5));
    }

    [Theory]
    [InlineData("weekly")]
    [InlineData("monthly")]
    public void GreetingRequiresResetThenFifteenMinutesOfSlidingAndChecksOutcomeAfterRestart(string period)
    {
        var state = new AutomationState();
        var rules = Rules with { Enabled = false, GreetOnReset = true };
        string? Observe(int minute, double left, int deadline)
        {
            var value = Sample("account", left, minute, deadline);
            if (period == "monthly") value = value with { Monthly = value.Weekly, Weekly = null };
            return state.Observe(rules, null, new Dictionary<string, CodexUsageResult> { ["a"] = value },
                Start.AddMinutes(minute)).Greet;
        }
        Assert.Null(Observe(-1, 42, 0));
        var duration = period == "weekly" ? 10080 : 43200;
        for (var m = 0; m < 15; m++) Assert.Null(Observe(m, 100, duration + m));
        Assert.Equal("a", Observe(15, 100, duration + 15));
        state = JsonSerializer.Deserialize<AutomationState>(JsonSerializer.Serialize(state))!;
        Assert.Null(Observe(16, 100, duration + 15));
        Assert.Null(Observe(17, 100, duration + 15));
        Assert.Equal("confirmed", state.GreetingStatus("account"));
        for (var m = 18; m < 45; m++) Assert.Null(Observe(m, 100, duration + m));
    }

    [Theory]
    [InlineData("alreadyFull")]
    [InlineData("stationary")]
    [InlineData("gap")]
    [InlineData("stale")]
    [InlineData("used")]
    [InlineData("disabled")]
    [InlineData("short")]
    public void NoGreetingFromInsufficientOrIrrelevantEvidence(string reason)
    {
        var state = new AutomationState();
        for (var m = -1; m <= 16; m++)
        {
            if (m == 7 && reason == "gap") continue;
            var value = Sample("account", m < 0 && reason != "alreadyFull" || m == 7 && reason == "used" ? 20 : 100,
                m, m < 0 ? 0 : 10080 + (reason == "stationary" ? 0 : m));
            if (reason == "short") value = value with { FiveHour = value.Weekly, Weekly = null };
            if (m >= 14 && reason == "stale") value = value with { Success = false };
            var decision = state.Observe(Rules with { GreetOnReset = reason != "disabled" }, null,
                new Dictionary<string, CodexUsageResult> { ["a"] = value }, Start.AddMinutes(m));
            Assert.Null(decision.Greet);
        }
    }

    [Theory]
    [InlineData("active", false, false)]
    [InlineData("idle", true, false)]
    [InlineData("unknown", false, false)]
    [InlineData("idle", false, true)]
    public async Task AutomaticSwitchWaitsForVerifiedIdleChatsBeforeStoppingCodex(string status, bool pending, bool expected)
    {
        var root = Directory.CreateTempSubdirectory("limits-switch-").FullName;
        try
        {
            var layout = CodexHomeLayout.FromHome(root);
            File.WriteAllText(layout.ConfigTomlPath, "");
            var db = new SqliteAppDatabase(Path.Combine(root, "store", "switcher.db"));
            db.SetSelectedCodexHome(root);
            var fixture = new FixtureDesktop(status, pending);
            var files = new RealFileSystem();
            var switcher = new AccountSwitcherService(layout, files, fixture, db, chatSessions: fixture);
            File.WriteAllText(layout.AuthJsonPath, """{"tokens":{"account_id":"a","access_token":"one"}}""");
            var a = switcher.CreateProfileFromCurrentLogin("Active", null).ActiveProfile!;
            var b = switcher.AddProfile("Next").Name;
            var credentials = new ProfileCredentialStore(layout, files);
            credentials.Write(b, """{"tokens":{"account_id":"b","access_token":"two"}}"""u8);
            var rules = Rules with { Order = [a, b] };
            db.SetSetting(AutomationOptions.Key(root), JsonSerializer.Serialize(rules));
            db.SaveCodexRuntime("running", "synthetic", DateTimeOffset.UtcNow);
            foreach (var name in rules.Order)
                db.SaveLimits(root, name, UsageRefreshWorker.ReadCredentialVersion(name, layout, a, credentials, files),
                    Sample(name, name == a ? 1 : 50) with { FetchedAt = DateTimeOffset.UtcNow,
                        Weekly = new(name == a ? 1 : 50, DateTimeOffset.UtcNow.AddDays(1)) });
            var bridge = new DesktopBridgeServer(db, files, fixture, chatSessions: fixture);
            await bridge.AutomateOnceAsync(default);
            Assert.Equal(expected ? 1 : 0, fixture.Stops);
            Assert.Equal(expected ? b : a, switcher.ReadActiveProfile());
            await bridge.AutomateOnceAsync(default);
            Assert.Equal(expected ? 1 : 0, fixture.Stops);
        }
        finally { Directory.Delete(root, true); }
    }

    private sealed class FixtureDesktop(string status, bool pending) : ICodexProcessService, IChatSessionService
    {
        public int Stops;
        public IReadOnlyList<CodexProcessInfo> FindRunningCodexProcesses() => [new("fixture", 123, null)];
        public Task LaunchCodexAsync(CancellationToken token) => Task.CompletedTask;
        public Task StopCodexAsync(TimeSpan timeout, CancellationToken token) { Stops++; return Task.CompletedTask; }
        public Task<ChatSessionSnapshot> CaptureAsync(CancellationToken token) =>
            Task.FromResult(new ChatSessionSnapshot("fixture", DateTimeOffset.UtcNow,
                [new ChatState("id", "sample", status, false, "turn", status == "active" ? "inProgress" : "completed",
                    pending ? ["waitingForApproval"] : [], null)]));
        public Task<ChatContinuationOutcome> ContinueAsync(ChatSessionSnapshot snapshot, CancellationToken token) =>
            throw new InvalidOperationException();
    }

    [Fact]
    public void ReturnStartsAtFirstAvailableAndAcceptedSwitchCanRunAgainAfterAnotherRealCycle()
    {
        var state = new AutomationState();
        string? Observe(int minute, string active, double a, double b) => state.Observe(Rules, active,
            new Dictionary<string, CodexUsageResult>
            {
                ["a"] = Sample("a", a, minute), ["b"] = Sample("b", b, minute, minute == 0 ? 1 : 10081),
                ["c"] = Sample("c", 30, minute)
            }, Start.AddMinutes(minute)).SwitchTo;
        Assert.Null(Observe(0, "c", 85, 0));
        Assert.Equal("a", Observe(1, "c", 85, 100));
        state.ClaimSwitch("a", "b", Start.AddMinutes(2));
        Assert.Null(Observe(3, "a", 0, 100));
        Assert.Null(Observe(4, "a", 90, 100));
        Assert.Equal("b", Observe(5, "a", 0, 100));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UsesSingleOAuthRequestEvenOnTimeoutRestartAndDuplicateAccount(bool accepted)
    {
        var root = Directory.CreateTempSubdirectory("greeting-").FullName;
        try
        {
            var layout = CodexHomeLayout.FromHome(root);
            File.WriteAllText(layout.ConfigTomlPath, "");
            var db = new SqliteAppDatabase(Path.Combine(root, "store", "switcher.db"));
            db.SetSelectedCodexHome(root);
            var files = new RealFileSystem();
            var process = new FixtureDesktop("active", false);
            var switcher = new AccountSwitcherService(layout, files, process, db);
            var credentials = new ProfileCredentialStore(layout, files);
            var names = new[] { switcher.AddProfile("One").Name, switcher.AddProfile("Two").Name };
            var rules = Rules with { Enabled = false, Order = [], GreetOnReset = true };
            db.SetSetting(AutomationOptions.Key(root), JsonSerializer.Serialize(rules));
            var now = DateTimeOffset.UtcNow;
            var state = new AutomationState();
            for (var m = -1; m < 15; m++)
            {
                var fetched = now.AddMinutes(m - 15);
                var value = CodexUsageResult.Succeeded(null, new(m < 0 ? 20 : 100,
                    m < 0 ? now.AddMinutes(-15) : fetched.AddDays(7)), fetched) with { AccountFingerprint = "fixture" };
                state.Observe(rules, null, new Dictionary<string, CodexUsageResult> { [names[0]] = value }, fetched);
            }
            state.Save(db, root);
            foreach (var name in names)
            {
                credentials.Write(name, """{"tokens":{"account_id":"fixture","access_token":"synthetic"}}"""u8);
                db.SaveLimits(root, name, UsageRefreshWorker.ReadCredentialVersion(name, layout, null, credentials, files),
                    CodexUsageResult.Succeeded(null, new(100, now.AddDays(7)), now) with { AccountFingerprint = "fixture" });
            }
            using var handler = new GreetingHandler(accepted);
            for (var restart = 0; restart < 3; restart++)
            {
                var bridge = new DesktopBridgeServer(db, files, process, () => new HttpClient(handler, false));
                await bridge.AutomateOnceAsync(default);
            }
            Assert.Equal(1, handler.Requests);
            Assert.Equal("Привет", handler.Prompt);
            Assert.Equal(accepted ? "checking" : "failed", AutomationState.Read(db, root).GreetingStatus("fixture"));
            Assert.Equal(0, process.Stops);
            Assert.False(File.Exists(layout.AuthJsonPath));
        }
        finally { Directory.Delete(root, true); }
    }

    private sealed class GreetingHandler(bool accepted) : HttpMessageHandler
    {
        public int Requests;
        public string? Prompt;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests++;
            if (request.RequestUri!.AbsolutePath != "/backend-api/codex/responses" ||
                request.Headers.Authorization?.Parameter != "synthetic") throw new InvalidDataException();
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            Prompt = body.RootElement.GetProperty("input")[0].GetProperty("content")[0].GetProperty("text").GetString();
            if (!accepted) throw new TaskCanceledException();
            return new(System.Net.HttpStatusCode.OK) { Content = new StringContent(
                """data: {"type":"response.completed","response":{"output":[]}}""") };
        }
    }

    [Theory]
    [InlineData("idle", "inProgress")]
    [InlineData("unknown", "completed")]
    public async Task UnreadFilterMustNotHideUncertainActivityFromAutomaticSwitch(string status, string turn)
    {
        var root = Directory.CreateTempSubdirectory("idle-").FullName;
        try
        {
            using var db = new Microsoft.Data.Sqlite.SqliteConnection("Pooling=False;Data Source=" + Path.Combine(root, "state_5.sqlite"));
            db.Open();
            using var setup = db.CreateCommand();
            setup.CommandText = "CREATE TABLE threads(id,archived,updated_at); INSERT INTO threads VALUES('caller',0,1)";
            setup.ExecuteNonQuery();
            var sessions = new ChatSessionService(CodexHomeLayout.FromHome(root), new ChatReader(status, turn));
            Assert.False(AutomationOptions.IsIdle(await sessions.CollectAsync(default)));
        }
        finally { Directory.Delete(root, true); }
    }

    private sealed class ChatReader(string status, string turn) : ICodexAppToolsClient
    {
        public Task<System.Text.Json.Nodes.JsonObject> CallAsync(string caller, string tool, System.Text.Json.Nodes.JsonObject args,
            CancellationToken token) => Task.FromResult(JsonSerializer.SerializeToNode(tool == "list_threads"
                ? (object)new { threads = new[] { new { id = "caller", status, hostId = "local", kind = "codex", isUnread = false } } }
                : new { turns = new[] { new { status = turn } } })!.AsObject());
    }

    [Fact]
    public void DoesNotSpendGreetingOnExhaustedFiveHourQuotaAndReportsUnconfirmedEffectOnce()
    {
        var state = new AutomationState();
        string? Observe(int minute)
        {
            var reading = Sample("user", minute < 0 ? 50 : 100, minute, minute < 0 ? 0 : 10080 + minute)
                with { FiveHour = new(minute <= 15 ? 0 : 90, Start.AddMinutes(300)) };
            return state.Observe(Rules with { GreetOnReset = true }, null,
                new Dictionary<string, CodexUsageResult> { ["a"] = reading }, Start.AddMinutes(minute)).Greet;
        }
        for (var m = -1; m <= 15; m++) Assert.Null(Observe(m));
        Assert.Equal("a", Observe(16));
        for (var m = 17; m < 40; m++) Assert.Null(Observe(m));
        Assert.Equal("unconfirmed", state.GreetingStatus("user"));
    }

    [Fact]
    public async Task DisabledByDefaultAndRejectsInvalidOrUnknownAccounts()
    {
        var root = Directory.CreateTempSubdirectory("limits-settings-").FullName;
        try
        {
            var layout = CodexHomeLayout.FromHome(root);
            File.WriteAllText(layout.ConfigTomlPath, "");
            var db = new SqliteAppDatabase(Path.Combine(root, "store", "switcher.db"));
            db.SetSelectedCodexHome(root);
            var switcher = AccountSwitcherService.CreateDefault(layout, db);
            var a = switcher.AddProfile("One").Name;
            var b = switcher.AddProfile("Two").Name;
            async Task<DesktopBridgeResponse> Run(AutomationOptions? value = null) =>
                await new DesktopBridgeServer(db).HandleLineAsync(JsonSerializer.Serialize(new
                {
                    id = "test", command = value is null ? "getAutomation" : "setAutomation", payload = value
                }, new JsonSerializerOptions(JsonSerializerDefaults.Web)), default);
            async Task<AutomationOptions> Load()
            {
                var response = await Run();
                Assert.True(response.Ok, response.Error);
                return Assert.IsType<AutomationOptions>(response.Data);
            }
            Assert.False((await Load()).Enabled);
            Assert.False((await Load()).GreetOnReset);
            var valid = Rules with { Order = [b, a], GreetOnReset = true };
            Assert.True((await Run(valid)).Ok);
            Assert.Equal(new[] { b, a }, (await Load()).Order);
            Assert.False((await Run(valid with { Order = [a, a] })).Ok);
            Assert.False((await Run(valid with { Order = [a, "missing"] })).Ok);
            Assert.False((await Run(valid with { Weekly = 100 })).Ok);
            Assert.False((await Run(valid with { Weekly = -1 })).Ok);
            Assert.False((await Run(valid with { Weekly = null, Monthly = null, FiveHour = null })).Ok);
            Assert.True((await Load()).GreetOnReset);
            var prior = new AutomationState();
            prior.Windows["fixture:weekly"] = new() { Outcome = "checking", ClaimedAt = DateTimeOffset.UtcNow };
            prior.Save(db, root);
            Assert.True((await Run(valid with { Weekly = 20 })).Ok);
            Assert.Equal("checking", AutomationState.Read(db, root).GreetingStatus("fixture"));
            db.SetSetting(AutomationState.Key(root), "broken payload");
            var list = await new DesktopBridgeServer(db).HandleLineAsync("""{"id":"test","command":"getLimits"}""", default);
            Assert.True(list.Ok, list.Error);
        }
        finally { Directory.Delete(root, true); }
    }
}
