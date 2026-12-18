using System.Text.Json;
using CodexAccountSwitcher.Core;
using CodexAccountSwitcher.Remote;

namespace CodexAccountSwitcher.DesktopBridge;

public sealed partial class DesktopBridgeServer
{
    private static readonly HashSet<string> AccountMutations = new(StringComparer.Ordinal)
    {
        "addProfile", "createProfileFromCurrentLogin", "updateProfile", "deleteProfile", "captureProfile", "prepareLogin",
        "beginProfileLogin", "finishProfileLogin", "cancelProfileLogin", "switchProfile",
        "createBackup", "deleteBackup", "restoreBackup", "ensureFileAuth", "openCodex",
        "setCodexHome", "setRetention", "importProfiles", "setAutomation"
    };

    private static readonly HashSet<string> PreventedDuringLogin = new(StringComparer.Ordinal)
    {
        "deleteProfile", "createProfileFromCurrentLogin", "captureProfile", "prepareLogin", "switchProfile", "restoreBackup",
        "setCodexHome", "ensureFileAuth", "importProfiles", "updateProfile", "createBackup",
        "deleteBackup", "exportProfiles"
    };

    private static readonly Dictionary<string, OperationEvent> LoggedCommands = new(StringComparer.Ordinal)
    {
        ["switchProfile"] = OperationEvent.SwitchProfile,
        ["updateProfile"] = OperationEvent.UpdateProfile,
        ["deleteProfile"] = OperationEvent.DeleteProfile,
        ["beginProfileLogin"] = OperationEvent.BeginLogin,
        ["finishProfileLogin"] = OperationEvent.FinishLogin,
        ["createProfileFromCurrentLogin"] = OperationEvent.FinishLogin,
        ["cancelProfileLogin"] = OperationEvent.CancelLogin,
        ["createBackup"] = OperationEvent.CreateBackup,
        ["deleteBackup"] = OperationEvent.DeleteBackup,
        ["restoreBackup"] = OperationEvent.RestoreBackup,
        ["createApiKey"] = OperationEvent.CreateApiKey,
        ["deleteApiKey"] = OperationEvent.DeleteApiKey,
        ["openCodex"] = OperationEvent.OpenCodex
    };

    private async Task<object?> DispatchLoggedAsync(string command, JsonElement? payload,
        CancellationToken cancellationToken, Func<bool>? authorize, Action<SwitchStatus>? report = null)
    {
        var log = LoggedCommands.TryGetValue(command, out var operation);
        var admitted = false;
        try
        {
            Action? onContention = null;
            if (command == "switchProfile")
            {
                var name = RequiredString(payload, "name");
                onContention = () => SwitchRecovery.Supersede(_database, () =>
                {
                    if (authorize is not null && !authorize()) throw new ManagedApiAuthorizationException();
                    if (ResolveLayout() is not { } current) return false;
                    var service = new AccountSwitcherService(current, _fileSystem, _processService, _database);
                    return service.CanSupersedeRecovery(name);
                });
            }
            await using var gate = AccountMutations.Contains(command) || command == "exportProfiles"
                ? await ApplicationOperationGate.AcquireAsync(_database, cancellationToken, onContention: onContention)
                : null;
            cancellationToken.ThrowIfCancellationRequested();
            if (authorize is not null && !authorize())
                throw new ManagedApiAuthorizationException();
            admitted = true;
            var layout = gate is not null ? ResolveLayout() : null;
            if (layout is not null && PreventedDuringLogin.Contains(command) &&
                new AccountSwitcherService(layout, _fileSystem, _processService, _database).HasPendingProfileLogin())
                throw new InvalidOperationException("Закончите или отмените текущий вход в Codex.");

            // Once a remote mutation begins, finish its transaction even if the desktop closes.
            var executionToken = authorize is not null && gate is not null ? CancellationToken.None : cancellationToken;
            var data = await DispatchAsync(command, payload, executionToken, report, authorize);
            if (log)
            {
                var result = data switch
                {
                    SwitchResult { Success: false } => OperationResult.Failed,
                    SwitchResult { Warning: not null } => OperationResult.Partial,
                    _ => OperationResult.Success
                };
                DiagnosticLogWorker.Record(_database, operation, result);
            }
            if (layout is not null && (command == "createBackup" || data is SwitchResult { BackupDirectory: not null }))
                _backupCreated?.Invoke(layout.CodexHome);
            if (layout is not null && command == "deleteProfile" && data is SwitchResult { Success: true })
            {
                try { _database.InvalidateLimits(layout.CodexHome, RequiredString(payload, "name")); }
                catch (Microsoft.Data.Sqlite.SqliteException) { }
            }
            if ((command is "setCodexHome" or "addProfile" or "importProfiles") ||
                (command is "finishProfileLogin" or "createProfileFromCurrentLogin" or "captureProfile" or "switchProfile" or "restoreBackup") && data is SwitchResult { Success: true })
                UsageRefreshWorker.RequestRefresh(_database);
            if (ApiCatalog.Actions.FirstOrDefault(a => a.Write && a.Command == command) is {} action)
            {
                // A failed cache invalidation must never turn a completed local action into a reported failure.
                try { _database.SetSetting("apiStateRevision." + action.Group, Guid.NewGuid().ToString("N")); }
                catch (Microsoft.Data.Sqlite.SqliteException) { }
            }
            return data;
        }
        catch
        {
            if (log && admitted)
                DiagnosticLogWorker.Record(_database, operation, OperationResult.Failed);
            throw;
        }
    }

    private sealed class ManagedApiAuthorizationException : Exception { }

    private object ExportLogs(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !path.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Choose a JSON Lines file.");
        var entries = _database.ListLogs(20_000);
        var lines = string.Concat(entries.Select(entry => JsonSerializer.Serialize(entry, JsonOptions) + "\n"));
        _fileSystem.WriteAllBytesAtomic(path, System.Text.Encoding.UTF8.GetBytes(lines));
        return new { count = entries.Count };
    }

    private object CreateCachedLimits(CodexHomeLayout layout, AccountSwitcherService switcher)
    {
        var profiles = switcher.ListProfiles();
        var profileNames = profiles.Select(profile => profile.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var active = switcher.ReadActiveProfile();
        var credentials = new ProfileCredentialStore(layout, _fileSystem);
        var cached = _database.ReadLimits(layout.CodexHome, name => profileNames.Contains(name)
            ? UsageRefreshWorker.ReadCredentialVersion(name, layout, active, credentials, _fileSystem)
            : "", name => profileNames.Contains(name)
            ? UsageRefreshWorker.ReadAccountFingerprint(name, layout, active, credentials, _fileSystem)
            : null);
        var now = DateTimeOffset.UtcNow;
        AutomationState? automation = null;
        try { automation = AutomationState.Read(_database, layout.CodexHome); }
        catch (JsonException) { /* A damaged automation journal must not block profile and quota reads. */ }
        return profiles.Select(profile =>
        {
            var isActive = profile.Name.Equals(active, StringComparison.OrdinalIgnoreCase);
            if (!cached.TryGetValue(profile.Name, out var usage))
                return new DesktopLimitDto(profile.Name, profile.DisplayName, false, null, null, null,
                    profile.HasAuthJson ? null : "Вход не сохранён.", Active: isActive);
            var fresh = usage.IsFresh(now);
            return new DesktopLimitDto(profile.Name, profile.DisplayName, fresh,
                usage.FiveHour, usage.Weekly, usage.FetchedAt,
                fresh ? null : usage.Success ? "limits.stale" : usage.Message, usage.PlanName, usage.Banked,
                usage.Monthly, usage.HasUnrecognizedWindows, usage.LoginRequired, isActive,
                usage.AccountFingerprint is { } account ? automation?.GreetingStatus(account) : null);
        }).ToArray();
    }

    private async Task<object> RefreshCachedLimitsAsync(CodexHomeLayout layout, AccountSwitcherService switcher,
        CancellationToken cancellationToken)
    {
        using var httpClient = _httpClientFactory();
        await UsageRefreshWorker.RefreshAsync(_database, layout, switcher, _fileSystem, httpClient, cancellationToken);
        return CreateCachedLimits(layout, switcher);
    }

    private static string? OptionalString(JsonElement? payload, string name)
    {
        if (payload is not { ValueKind: JsonValueKind.Object } body || !body.TryGetProperty(name, out var value) ||
            value.ValueKind == JsonValueKind.Null)
            return null;
        return value.ValueKind == JsonValueKind.String ? value.GetString() : throw new ArgumentException(name);
    }

    private static bool RequiredBoolean(JsonElement? payload, string name) =>
        payload is { ValueKind: JsonValueKind.Object } body && body.TryGetProperty(name, out var value) &&
        value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : throw new ArgumentException($"{name} must be a boolean.");

    private static int RequiredInteger(JsonElement? payload, string name) =>
        payload is { ValueKind: JsonValueKind.Object } body && body.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
            ? number
            : throw new ArgumentException($"{name} must be an integer.");
}
