using System.Text.Json;
using CodexAccountSwitcher.Core;

namespace CodexAccountSwitcher.DesktopBridge;

public sealed partial class DesktopBridgeServer
{
    private sealed record WindowBehavior(bool StartAtLogin, string LoginMode, string CloseAction);

    private WindowBehavior ReadWindowBehavior()
    {
        try
        {
            if (_database.GetSetting("windowBehavior") is { } json &&
                JsonSerializer.Deserialize<WindowBehavior>(json, JsonOptions) is { } settings &&
                IsWindowMode(settings.LoginMode, settings.CloseAction))
                return settings;
        }
        catch (JsonException) { }
        return new(false, "window", "quit");
    }

    private WindowBehavior SaveWindowBehavior(JsonElement? payload)
    {
        var enabled = RequiredBoolean(payload, "startAtLogin");
        var loginMode = RequiredString(payload, "loginMode");
        var closeAction = RequiredString(payload, "closeAction");
        if (!IsWindowMode(loginMode, closeAction))
            throw new ArgumentException("Unsupported window behavior.");
        var settings = new WindowBehavior(enabled, loginMode, closeAction);
        _database.SetSetting("windowBehavior", JsonSerializer.Serialize(settings, JsonOptions));
        return settings;
    }

    private static bool IsWindowMode(string loginMode, string closeAction) =>
        (loginMode is "window" or "tray") && (closeAction is "quit" or "tray");

    private int ReadNotificationSeconds() => int.TryParse(_database.GetSetting("notificationSeconds"), out var seconds)
        && seconds is >= 1 and <= 600 ? seconds : 20;

    private object GetDesktopState()
    {
        var layout = ResolveLayout();
        var service = layout is null ? null : new AccountSwitcherService(layout, _fileSystem, _processService, _database);
        var language = _database.GetSetting("language");
        var theme = _database.GetSetting("theme");
        return new
        {
            language = language is "en" or "zh" ? language : "ru",
            theme = theme is "dark" or "light" ? theme : "system",
            windowBehavior = ReadWindowBehavior(),
            notificationSeconds = ReadNotificationSeconds(),
            runtime = CodexRuntimeWorker.ReadStatus(_database),
            profiles = service is null ? Array.Empty<DesktopProfileDto>() : CreateProfiles(service),
            pendingProfileLogin = service?.HasPendingProfileLogin() ?? false
        };
    }

    private async Task<object> PrepareDesktopShutdownAsync(CancellationToken cancellationToken)
    {
        await DrainSwitchesAsync().WaitAsync(cancellationToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        await using var gate = await ApplicationOperationGate.AcquireAsync(_database, timeout.Token);
        var layout = ResolveLayout();
        var pendingProfileLogin = layout is not null &&
            new AccountSwitcherService(layout, _fileSystem, _processService, _database).HasPendingProfileLogin();
        return new { pendingProfileLogin };
    }
}
