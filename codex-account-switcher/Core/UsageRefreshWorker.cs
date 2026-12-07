using System.Security.Cryptography;
using Microsoft.Data.Sqlite;

namespace CodexAccountSwitcher.Core;

internal static class UsageRefreshWorker
{
    public static async Task RunAsync(SqliteAppDatabase database, CancellationToken cancellationToken)
    {
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(12)
        };
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        var nextDue = DateTimeOffset.MinValue;
        string? lastRequest = null;
        do
        {
            try
            {
                var requested = database.GetSetting("usageRefreshRequested");
                if (DateTimeOffset.UtcNow < nextDue && requested == lastRequest)
                    continue;

                var home = database.GetSelectedCodexHome() ?? CodexHomeLocator.FindCodexHome();
                if (home is not null && CodexHomeLocator.LooksLikeCodexHome(home))
                {
                    var layout = CodexHomeLayout.FromHome(home);
                    var files = new RealFileSystem();
                    var switcher = AccountSwitcherService.CreateDefault(layout, database);
                    await RefreshAsync(database, layout, switcher, files, client, cancellationToken);
                }
                lastRequest = requested;
                nextDue = DateTimeOffset.UtcNow.AddMinutes(5);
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
        using var concurrency = new SemaphoreSlim(3);
        try
        {
            var outcomes = await Task.WhenAll(inputs.Select(async input =>
            {
                await concurrency.WaitAsync(cancellationToken);
                try
                {
                    var data = input.Bytes is not null
                        ? await usage.FetchAsync(input.Bytes, cancellationToken, trackGrants)
                        : CodexUsageResult.Failed(input.Error!);
                    if (data.AccessTokenExpired)
                    {
                        var renewed = await RenewRejectedInputAsync(database, layout, switcher, files, credentials,
                            client, input, cancellationToken);
                        if (renewed is not null)
                        {
                            input = renewed;
                            try { data = await usage.FetchAsync(renewed.Bytes!, cancellationToken, trackGrants); }
                            finally { Zero(renewed.Bytes); }
                        }
                    }
                    return (input, data);
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException or
                    CryptographicException or System.Text.Json.JsonException ||
                    ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
                {
                    return (input, CodexUsageResult.Failed("Сервис лимитов временно недоступен.") with { Retryable = true });
                }
                finally
                {
                    concurrency.Release();
                }
            }));

            var accepted = 0;
            var written = 0;
            await using (await ApplicationOperationGate.AcquireAsync(database, cancellationToken))
            {
                var profileList = switcher.ListProfiles();
                var currentProfiles = profileList.Select(profile => profile.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var old = database.ReadLimits(layout.CodexHome);
                var sampled = new Dictionary<string, ResetSample>(StringComparer.OrdinalIgnoreCase);
                var active = switcher.ReadActiveProfile();
                foreach (var (input, data) in outcomes)
                {
                    if (!currentProfiles.Contains(input.Name))
                        continue;
                    var current = ReadInput(input.Name, layout, active, credentials, files);
                    var sameCredential = current.Version == input.Version;
                    Zero(current.Bytes);
                    if (!sameCredential)
                        continue;
                    database.SaveLimits(layout.CodexHome, input.Name, input.Version, data, retainPrior: data.Retryable);
                    old.TryGetValue(input.Name, out var previous);
                    sampled[input.Name] = new(input.Name, "", input.Bytes != null, previous, data);
                    written++;
                    if (data.Success)
                        accepted++;
                }
                var samples = profileList.Select(p => sampled.TryGetValue(p.Name, out var sample)
                    ? sample with { DisplayName = p.DisplayName }
                    : new ResetSample(p.Name, p.DisplayName, true, null, null)).ToArray();
                database.ReconcileResetSamples(layout.CodexHome, samples, DateTimeOffset.UtcNow);
            }

            if (written != 0)
                DiagnosticLogWorker.Record(database, OperationEvent.LimitsRefresh,
                    accepted == written ? OperationResult.Success : accepted == 0 ? OperationResult.Failed : OperationResult.Partial);
        }
        finally
        {
            foreach (var input in inputs)
                Zero(input.Bytes);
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
