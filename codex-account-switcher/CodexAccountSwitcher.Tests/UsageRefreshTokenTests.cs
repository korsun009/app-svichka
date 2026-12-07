using System.Net;
using System.Text.Json;
using CodexAccountSwitcher.Core;

namespace CodexAccountSwitcher.Tests;

public sealed class UsageRefreshTokenTests
{
    [Theory]
    [InlineData("token_expired", 401, 200, true)]
    [InlineData("token_expired", 401, 400, false)]
    [InlineData("token_expired", 403, 200, false)]
    [InlineData("permission_denied", 401, 200, false)]
    public async Task InactiveProfileRenewsOnlyAfterExpiredToken(string code, int status, int grantStatus, bool success)
    {
        var root = Directory.CreateTempSubdirectory("limits-renewal-").FullName;
        try
        {
            var layout = CodexHomeLayout.FromHome(root);
            var files = new RealFileSystem();
            var db = new SqliteAppDatabase(Path.Combine(root, "store", "switcher.db"));
            var service = AccountSwitcherService.CreateDefault(layout, db);
            var profile = service.AddProfile("Inactive");
            var store = new ProfileCredentialStore(layout, files);
            var original = """{"tokens":{"account_id":"fixture","access_token":"old","refresh_token":"initial"},"extra":"preserved"}"""u8.ToArray();
            store.Write(profile.Name, original);
            using var handler = new UsageHandler(code, status, grantStatus);
            using var client = new HttpClient(handler);
            await UsageRefreshWorker.RefreshAsync(db, layout, service, files, client, default);
            var result = db.ReadLimits(root)[profile.Name];
            Assert.Equal(success, result.Success);
            Assert.Equal(code == "token_expired" && status == 401 ? 1 : 0, handler.Grants);
            Assert.Equal(success ? 2 : 1, handler.Usage);
            Assert.False(File.Exists(layout.AuthJsonPath));
            if (!success) Assert.Equal(original, store.Read(profile.Name));
            else
            {
                Assert.Equal("Pro 100", result.PlanName);
                using var updated = JsonDocument.Parse(store.Read(profile.Name));
                Assert.Equal("rotated", updated.RootElement.GetProperty("tokens").GetProperty("refresh_token").GetString());
                Assert.Equal("preserved", updated.RootElement.GetProperty("extra").GetString());
            }
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NeverRotatesSessionUsedByRunningCodex(bool activeMarkerMatches)
    {
        var root = Directory.CreateTempSubdirectory("limits-live-").FullName;
        try
        {
            var layout = CodexHomeLayout.FromHome(root);
            var files = new RealFileSystem();
            var db = new SqliteAppDatabase(Path.Combine(root, "store", "switcher.db"));
            var service = AccountSwitcherService.CreateDefault(layout, db);
            var original = """{"tokens":{"account_id":"fixture","access_token":"old","refresh_token":"initial"}}"""u8.ToArray();
            files.WriteAllBytesAtomic(layout.AuthJsonPath, original);
            var profile = service.AddProfile("Test");
            var store = new ProfileCredentialStore(layout, files);
            store.Write(profile.Name, original);
            if (activeMarkerMatches)
                File.WriteAllText(layout.ActiveProfilePath, JsonSerializer.Serialize(new { ActiveProfile = profile.Name }));
            using var handler = new UsageHandler("token_expired", 401, 200);
            using var client = new HttpClient(handler);
            await UsageRefreshWorker.RefreshAsync(db, layout, service, files, client, default);
            Assert.Equal(0, handler.Grants);
            Assert.Equal(original, File.ReadAllBytes(layout.AuthJsonPath));
            Assert.Equal(original, store.Read(profile.Name));
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RechecksStoredLoginAndRetriesUsageAtMostOnce(bool profileChangedDuringRequest)
    {
        var root = Directory.CreateTempSubdirectory("limits-retry-").FullName;
        try
        {
            var layout = CodexHomeLayout.FromHome(root);
            var files = new RealFileSystem();
            var db = new SqliteAppDatabase(Path.Combine(root, "store", "switcher.db"));
            var service = AccountSwitcherService.CreateDefault(layout, db);
            var profile = service.AddProfile("Test");
            var store = new ProfileCredentialStore(layout, files);
            store.Write(profile.Name, """{"tokens":{"account_id":"fixture","access_token":"old","refresh_token":"initial"}}"""u8);
            var replacement = """{"tokens":{"account_id":"fixture","access_token":"new","refresh_token":"from-switch"}}"""u8.ToArray();
            using var handler = new UsageHandler("token_expired", 401, 200,
                rejectRotated: !profileChangedDuringRequest,
                onRejected: profileChangedDuringRequest ? () => store.Write(profile.Name, replacement) : null);
            using var client = new HttpClient(handler);
            await UsageRefreshWorker.RefreshAsync(db, layout, service, files, client, default);
            Assert.Equal(2, handler.Usage);
            Assert.Equal(profileChangedDuringRequest ? 0 : 1, handler.Grants);
            Assert.Equal(profileChangedDuringRequest, db.ReadLimits(root)[profile.Name].Success);
            using var saved = JsonDocument.Parse(store.Read(profile.Name));
            Assert.Equal(profileChangedDuringRequest ? "from-switch" : "rotated",
                saved.RootElement.GetProperty("tokens").GetProperty("refresh_token").GetString());
        }
        finally { Directory.Delete(root, true); }
    }
    private sealed class UsageHandler(string code, int status, int grantStatus, bool rejectRotated = false, Action? onRejected = null) : HttpMessageHandler
    {
        internal int Grants, Usage;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            if (req.Method == HttpMethod.Post)
            {
                Grants++;
                Assert.Equal("https://auth.openai.com/oauth/token", req.RequestUri!.AbsoluteUri);
                using var grant = JsonDocument.Parse(await req.Content!.ReadAsStringAsync(ct));
                Assert.Equal("refresh_token", grant.RootElement.GetProperty("grant_type").GetString());
                Assert.Equal("initial", grant.RootElement.GetProperty("refresh_token").GetString());
                Assert.Null(req.Headers.Authorization);
                return new((HttpStatusCode)grantStatus) { Content = new StringContent("""{"access_token":"new","refresh_token":"rotated"}""") };
            }
            if (req.RequestUri!.AbsolutePath.EndsWith("/rate-limit-reset-credits"))
                return new(HttpStatusCode.OK) { Content = new StringContent("""{"available_count":0,"credits":[]}""") };
            Assert.Equal("/backend-api/wham/usage", req.RequestUri.AbsolutePath);
            Usage++;
            if (Usage == 1) onRejected?.Invoke();
            return !rejectRotated && req.Headers.Authorization?.Parameter == "new"
                ? new(HttpStatusCode.OK) { Content = new StringContent("""{"plan_type":"prolite","rate_limit":{"primary_window":{"used_percent":10,"limit_window_seconds":604800}}}""") }
                : new((HttpStatusCode)status) { Content = new StringContent(JsonSerializer.Serialize(new { error = new { code } })) };
        }
    }
}
