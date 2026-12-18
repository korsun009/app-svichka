using System.Security.Cryptography;
using Microsoft.Data.Sqlite;

namespace CodexAccountSwitcher.Core;

internal static class UsageRefreshWorker
{
    // Start-to-start cadence leaves headroom for service latency and the UI poll.
    internal static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(35);
    public static async Task RunAsync(SqliteAppDatabase database, CancellationToken cancellationToken)
    {
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(12)
        };
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var nextDue = TimeSpan.Zero;
        string? lastRequest = null;
        do
        {
            try
            {
                var requested = database.GetSetting("usageRefreshRequested");
                if (clock.Elapsed < nextDue && requested == lastRequest)
                    continue;

                nextDue = clock.Elapsed + RefreshInterval;
                var home = database.GetSelectedCodexHome() ?? CodexHomeLocator.FindCodexHome();
                if (home is not null && CodexHomeLocator.LooksLikeCodexHome(home))
                {
                    var layout = CodexHomeLayout.FromHome(home);
                    var files = new RealFileSystem();
                    var switcher = AccountSwitcherService.CreateDefault(layout, database);
                    await RefreshAsync(database, layout, switcher, files, client, cancellationToken);
                }
                lastRequest = requested;
            }
            catch (Exception ex) when (ex is IOException or SqliteException or UnauthorizedAccessException)
            {
                DiagnosticLogWorker.Record(database, OperationEvent.LimitsRefresh, OperationResult.Failed);
            }
        } while (await timer.WaitForNextTickAsync(cancellationToken));
    }

    internal static void RequestRefresh(SqliteAppDatabase database)
    {
        try { database.SetSetting("usageRefreshRequested", DateTimeOffset.UtcNow.ToString("O")); }
        catch (SqliteException) { /* The worker also refreshes on its regular interval. */ }
    }

    internal static async Task RefreshAsync(SqliteAppDatabase database, CodexHomeLayout layout,
        AccountSwitcherService switcher, IFileSystem files, HttpClient client, CancellationToken cancellationToken)
    {
        await using var refreshGuard = await ApplicationOperationGate.AcquireAsync(database, cancellationToken, "limits");
        var credentials = new ProfileCredentialStore(layout, files);
        List<UsageInput> inputs;
        await using (await ApplicationOperationGate.AcquireAsync(database, cancellationToken))
        {
            var active = switcher.ReadActiveProfile();
            inputs = switcher.ListProfiles().Select(profile =>
                ReadInput(profile.Name, layout, active, credentials, files)).ToList();
        }
        var usage = new CodexUsageService(client);
        var trackGrants = database.TracksBankedEvents(layout.CodexHome);
        var previous = database.ReadLimits(layout.CodexHome);
        var sampled = new Dictionary<string, (string Version, ResetSample Sample)>(StringComparer.OrdinalIgnoreCase);
        using var concurrency = new SemaphoreSlim(6);
        try
        {
            await Task.WhenAll(inputs.Select(RefreshOneAsync));
            await using (await ApplicationOperationGate.AcquireAsync(database, cancellationToken))
            {
                var active = switcher.ReadActiveProfile();
                var samples = switcher.ListProfiles().Select(p =>
                    sampled.TryGetValue(p.Name, out var saved) &&
                    ReadCredentialVersion(p.Name, layout, active, credentials, files) == saved.Version
                        ? saved.Sample with { DisplayName = p.DisplayName }
                        : new ResetSample(p.Name, p.DisplayName, true, null, null)).ToArray();
                database.ReconcileResetSamples(layout.CodexHome, samples, DateTimeOffset.UtcNow);
            }
            var accepted = sampled.Values.Count(x => x.Sample.Latest?.Success == true);
            if (sampled.Count != 0)
                DiagnosticLogWorker.Record(database, OperationEvent.LimitsRefresh,
                    accepted == sampled.Count ? OperationResult.Success : accepted == 0 ? OperationResult.Failed : OperationResult.Partial);
        }
        finally
        {
            foreach (var input in inputs)
                Zero(input.Bytes);
        }

        async Task RefreshOneAsync(UsageInput input)
        {
            await concurrency.WaitAsync(cancellationToken);
            try
            {
                CodexUsageResult data;
                try
                {
                    data = input.Bytes is not null
                        ? await usage.FetchAsync(input.Bytes, cancellationToken, trackGrants)
                        : CodexUsageResult.Failed(input.Error!);
                    if (data.AccessTokenExpired)
                    {
                        var renewed = await RenewRejectedInputAsync(database, layout, switcher, files, credentials,
                            client, input, cancellationToken);
                        if (renewed is not null)
                        {
                            input = renewed;
                            data = await usage.FetchAsync(renewed.Bytes!, cancellationToken, trackGrants);
                        }
                    }
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException or
                    CryptographicException or System.Text.Json.JsonException ||
                    ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
                {
                    data = CodexUsageResult.Failed("Сервис лимитов временно недоступен.") with { Retryable = true };
                }

                // Publish independently. The same lock protects profile changes and the sample list.
                await using var guard = await ApplicationOperationGate.AcquireAsync(database, cancellationToken);
                if (!database.LoadProfiles(layout).Any(p => p.Name == input.Name) ||
                    ReadCredentialVersion(input.Name, layout, switcher.ReadActiveProfile(), credentials, files) != input.Version)
                    return;
                previous.TryGetValue(input.Name, out var old);
                var stored = !data.Success && old?.AccountFingerprint is { } fingerprint && input.Bytes is not null &&
                    fingerprint == CodexUsageService.ReadFingerprint(input.Bytes) ? data.KeepLastGood(old) : data;
                database.SaveLimits(layout.CodexHome, input.Name, input.Version, stored,
                    retainPrior: data.Retryable || data.LoginRequired);
                sampled[input.Name] = (input.Version, new(input.Name, "", input.Bytes != null, old, data));
            }
            finally
            {
                Zero(input.Bytes);
                concurrency.Release();
            }
        }
    }

    private static async Task<UsageInput?> RenewRejectedInputAsync(SqliteAppDatabase database, CodexHomeLayout layout,
        AccountSwitcherService switcher, IFileSystem files, ProfileCredentialStore credentials, HttpClient client,
        UsageInput rejected, CancellationToken token)
    {
        await using var guard = await ApplicationOperationGate.AcquireAsync(database, token);
        if (!switcher.ListProfiles().Any(p => p.Name == rejected.Name)) return null;
        var active = switcher.ReadActiveProfile();
        var current = ReadInput(rejected.Name, layout, active, credentials, files);
        if (current.Bytes is null) return null;
        // A switch or Codex itself may already have supplied fresh credentials during the GET.
        if (current.Version != rejected.Version) return current;

        byte[]? live = null;
        try
        {
            if (string.Equals(active, rejected.Name, StringComparison.OrdinalIgnoreCase)) return null;
            if (files.FileExists(layout.AuthJsonPath)) live = files.ReadAllBytes(layout.AuthJsonPath);
            var renewed = await UsageTokenRenewal.RenewAsync(client, current.Bytes, live, token);
            if (renewed is null) return null;
            try
            {
                credentials.Write(rejected.Name, renewed);
                return new(rejected.Name, renewed, Convert.ToHexString(SHA256.HashData(renewed)), null);
            }
            catch { Zero(renewed); throw; }
        }
        finally { Zero(current.Bytes); Zero(live); }
    }

    internal static string? ReadAccountFingerprint(string name, CodexHomeLayout layout, string? active,
        ProfileCredentialStore credentials, IFileSystem files)
    {
        var input = ReadInput(name, layout, active, credentials, files);
        try { return input.Bytes is null ? null : CodexUsageService.ReadFingerprint(input.Bytes); }
        finally { Zero(input.Bytes); }
    }

    internal static string ReadCredentialVersion(string name, CodexHomeLayout layout, string? active,
        ProfileCredentialStore credentials, IFileSystem files)
    {
        var input = ReadInput(name, layout, active, credentials, files);
        Zero(input.Bytes);
        return input.Version;
    }

    private static UsageInput ReadInput(string name, CodexHomeLayout layout, string? active,
        ProfileCredentialStore credentials, IFileSystem files)
    {
        byte[]? bytes = null;
        try
        {
            if (string.Equals(active, name, StringComparison.OrdinalIgnoreCase) &&
                files.FileExists(layout.AuthJsonPath))
                bytes = files.ReadAllBytes(layout.AuthJsonPath);
            else if (credentials.HasCredentials(name))
                bytes = credentials.Read(name);

            if (bytes is null)
                return new(name, null, "missing", "Вход не сохранён.");
            AuthDocumentValidator.Validate(bytes);
            return new(name, bytes, Convert.ToHexString(SHA256.HashData(bytes)), null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or InvalidDataException)
        {
            Zero(bytes);
            return new(name, null, "invalid", "Проверьте сохранённый вход.");
        }
    }

    private static void Zero(byte[]? bytes)
    {
        if (bytes is not null)
            CryptographicOperations.ZeroMemory(bytes);
    }

    private sealed record UsageInput(string Name, byte[]? Bytes, string Version, string? Error);
}
