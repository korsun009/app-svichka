using System.Text.Json;
using CodexAccountSwitcher.Core;
using CodexAccountSwitcher.Remote;

namespace CodexAccountSwitcher.DesktopBridge;

public sealed partial class DesktopBridgeServer
{
    private AutomationOptions GetAutomation(CodexHomeLayout layout, AccountSwitcherService switcher)
    {
        var profiles = switcher.ListProfiles().Select(p => p.Name).ToHashSet();
        var saved = AutomationOptions.Read(_database, layout.CodexHome);
        if (saved is null) return new(false, 0, 0, 0, profiles.ToArray(), false, false);
        var order = saved.Order.Where(profiles.Contains).ToArray();
        return saved with { Enabled = saved.Enabled && order.Length >= 2, Order = order };
    }

    private AutomationOptions SetAutomation(CodexHomeLayout layout, AccountSwitcherService switcher, JsonElement? payload)
    {
        AutomationOptions? options;
        try
        {
            var body = ApiCatalog.Actions.Single(a => a.Id == "automation.configure").Validate(payload);
            options = body.Deserialize<AutomationOptions>(JsonOptions);
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            throw new ArgumentException("automation.invalid");
        }
        if (options is null || !options.IsValid(switcher.ListProfiles().Select(p => p.Name).ToHashSet()))
            throw new ArgumentException("automation.invalid");
        var home = layout.CodexHome;
        var old = AutomationOptions.Read(_database, home);
        AutomationState state;
        try { state = AutomationState.Read(_database, home); }
        catch (JsonException) { state = new(); }
        // Editing the switch order must not cancel an ongoing greeting check.
        if (old?.GreetOnReset != options.GreetOnReset) state.Windows.Clear();
        if (old?.Enabled != options.Enabled || old?.ReturnOnReset != options.ReturnOnReset ||
            old is not null && !old.Order.SequenceEqual(options.Order))
        {
            foreach (var window in state.Windows.Values) window.ReturnPending = false;
            state.LastSource = state.LastTarget = null;
        }
        state.Save(_database, home);
        _database.SetSetting(AutomationOptions.Key(home), JsonSerializer.Serialize(options));
        UsageRefreshWorker.RequestRefresh(_database);
        return options;
    }

    internal async Task RunUsageWorkerAsync(CancellationToken token)
    {
        // Network polling and automation are independent. If the poller exits, terminate the worker
        // so Electron can restart it instead of leaving automation with a dead data source.
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        var automation = RunAutomationAsync(lifetime.Token);
        try { await UsageRefreshWorker.RunAsync(_database, token); }
        finally
        {
            await lifetime.CancelAsync();
            try { await automation; }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        }
    }

    private async Task RunAutomationAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        while (await timer.WaitForNextTickAsync(token))
        {
            try { await AutomateOnceAsync(token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                DiagnosticLogWorker.Record(_database, OperationEvent.LimitsRefresh, OperationResult.Failed);
            }
        }
    }

    internal async Task AutomateOnceAsync(CancellationToken token)
    {
        var home = _database.GetSelectedCodexHome();
        if (home is null || AutomationOptions.Read(_database, home) is not ({ Enabled: true } or { GreetOnReset: true }))
            return;
        await using var guard = await ApplicationOperationGate.AcquireAsync(_database, token);
        if (ResolveLayout() is not { } layout || layout.CodexHome != home) return;
        var switcher = new AccountSwitcherService(layout, _fileSystem, _processService, _database, chatSessions: _chatSessions);
        if (switcher.HasPendingProfileLogin()) return;
        var rules = GetAutomation(layout, switcher);
        if (!rules.Enabled && !rules.GreetOnReset) return;
        var active = switcher.ReadActiveProfile();
        var ready = switcher.ListProfiles().Where(p => p.Readiness == ProfileReadiness.Ready)
            .Select(p => p.Name).ToHashSet();
        var credentials = new ProfileCredentialStore(layout, _fileSystem);
        string Version(string name) => ready.Contains(name)
            ? UsageRefreshWorker.ReadCredentialVersion(name, layout, active, credentials, _fileSystem) : "";
        var cache = _database.ReadLimits(home, Version);
        var state = AutomationState.Read(_database, home);
        var decision = state.Observe(rules, active, cache, DateTimeOffset.UtcNow);
        // Persist the greeting claim first. An interrupted or uncertain send must not be repeated.
        state.Save(_database, home);
        if (decision.Greet is { } name)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(15));
                await SendGreetingAsync(name, timeout.Token);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                state.GreetingFailed(cache[name].AccountFingerprint!);
                state.Save(_database, home);
                token.ThrowIfCancellationRequested();
            }
            UsageRefreshWorker.RequestRefresh(_database);
            return;
        }

        bool Running() => _database.ReadCodexRuntime() is { State: "running" } runtime &&
            DateTimeOffset.UtcNow - runtime.ObservedAt <= TimeSpan.FromSeconds(20);
        if (decision.SwitchTo is not { } target || active is null || !Running()) return;
        bool claimed = false;
        bool Admit()
        {
            token.ThrowIfCancellationRequested();
            var now = DateTimeOffset.UtcNow;
            var latest = _database.ReadLimits(home, Version);
            if (!Running() || active != switcher.ReadActiveProfile() ||
                !latest.TryGetValue(active, out var from) || !from.IsFresh(now) ||
                !latest.TryGetValue(target, out var to) || !to.IsFresh(now)) return false;
            state.ClaimSwitch(active, target, now);
            state.Save(_database, home);
            return claimed = true;
        }

        var result = await switcher.SwitchToAsync(target, token, null, Admit);
        if (!claimed) return;
        DiagnosticLogWorker.Record(_database, OperationEvent.SwitchProfile,
            result.Success ? OperationResult.Success : OperationResult.Failed);
        if (result.BackupDirectory is not null) _backupCreated?.Invoke(home);
        UsageRefreshWorker.RequestRefresh(_database);
    }
}
