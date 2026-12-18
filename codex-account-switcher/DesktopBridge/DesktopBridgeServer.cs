using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using CodexAccountSwitcher.Core;
using CodexAccountSwitcher.Remote;

namespace CodexAccountSwitcher.DesktopBridge;

public sealed partial class DesktopBridgeServer
{
    internal const int MaximumRequestLength = 13 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static string[] RequiredGroups(JsonElement? payload) =>
        payload is {} element && element.TryGetProperty("groups", out var groups) && groups.ValueKind == JsonValueKind.Array
        ? ApiCatalog.ValidateGroups(groups.Deserialize<string[]>()!) : throw new ArgumentException("api.invalidGroups");

    private static readonly HashSet<string> AllowedCommands = new(StringComparer.Ordinal)
    {
        "provisionIntegration", "getAutomation", "setAutomation", "getStudio", "configureStudio", "openStudio", "runStudio",
        "listPeers", "createPeer", "deletePeer", "testPeer", "getPeerSwitchStatus", "getPeerListener", "configurePeerListener",
        "exportProfiles",
        "importProfiles",
        "bootstrap",
        "listProfiles",
        "addProfile",
        "deleteProfile",
        "captureProfile",
        "prepareLogin",
        "switchProfile",
        "startProfileSwitch",
        "getSwitchStatus",
        "getLimits",
        "refreshLimits",
        "createBackup",
        "getBackups",
        "restoreBackup",
        "writeInventory",
        "ensureFileAuth",
        "getDiagnostics",
        "getSettings",
        "configureApi", "getApiCatalog",
        "setCodexHome",
        "setLanguage",
        "setTheme",
        "setContinueActiveChats",
        "openCodex",
        "openConfig",
        "listRemoteConnections",
        "createRemoteConnection",
        "testRemoteConnection",
        "deleteRemoteConnection",
        "updateProfile", "createProfileFromCurrentLogin", "beginProfileLogin", "finishProfileLogin", "cancelProfileLogin",
        "getRuntime", "deleteBackup", "listLogs", "exportLogs",
        "importResetAnnouncements", "getResetAnnouncements", "archiveResetAnnouncement", "openResetSource", "setTimeZone", "setNotificationSeconds",
        "importCodexCompatibility", "getDismissedRelease", "dismissRelease", "getReleaseOffer", "saveReleaseOffer",
        "setRealtimeChats", "setRetention", "getApiStatus", "listApiKeys", "createApiKey", "deleteApiKey",
        "getDesktopState", "setWindowBehavior", "prepareDesktopShutdown", "getWorkerConfiguration"
    };

    private readonly SqliteAppDatabase _database;
    private readonly Action<string>? _backupCreated;
    private readonly IFileSystem _fileSystem;
    private readonly ICodexProcessService _processService;
    private readonly IChatSessionService? _chatSessions;
    private readonly Func<HttpClient> _httpClientFactory;

    public DesktopBridgeServer(
        SqliteAppDatabase database,
        IFileSystem? fileSystem = null,
        ICodexProcessService? processService = null,
        Func<HttpClient>? httpClientFactory = null,
        Action<string>? backupCreated = null,
        IChatSessionService? chatSessions = null)
    {
        _database = database;
        _chatSessions = chatSessions;
        _backupCreated = backupCreated;
        _fileSystem = fileSystem ?? new RealFileSystem();
        _processService = processService ?? new WindowsCodexProcessService(database);
        _httpClientFactory = httpClientFactory ?? (() => new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(10)
        });
    }

    public async Task RunAsync(TextReader input, TextWriter output, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var line = await input.ReadLineAsync(cancellationToken);
            if (line is null)
            {
                await DrainSwitchesAsync();
                return;
            }

            DesktopBridgeResponse response;
            if (line.Length > MaximumRequestLength)
            {
                response = DesktopBridgeResponse.Failure("", "Desktop request is too large.");
            }
            else
            {
                response = await HandleLineAsync(line, cancellationToken);
            }

            try
            {
                await output.WriteLineAsync(JsonSerializer.Serialize(response, JsonOptions));
                await output.FlushAsync(cancellationToken);
            }
            catch (IOException)
            {
                // An already-admitted switch owns its transaction even if Electron exits.
                await DrainSwitchesAsync();
                return;
            }
        }
    }

    public async Task<DesktopBridgeResponse> HandleLineAsync(string line, CancellationToken cancellationToken)
    {
        if (line.Length > MaximumRequestLength) return DesktopBridgeResponse.Failure("", "Desktop request is too large.");
        DesktopBridgeRequest? request;
        try
        {
            request = JsonSerializer.Deserialize<DesktopBridgeRequest>(line, JsonOptions);
        }
        catch (JsonException)
        {
            return DesktopBridgeResponse.Failure("", "Invalid desktop request JSON.");
        }

        if (request is null || string.IsNullOrWhiteSpace(request.Id) || request.Id.Length > 128)
        {
            return DesktopBridgeResponse.Failure("", "Desktop request id is required.");
        }

        if (line.Length > 1_048_576 && request.Command != "runStudio")
            return DesktopBridgeResponse.Failure(request.Id, "Desktop request is too large.");
        return await HandleCommandAsync(request, cancellationToken);
    }

    internal async Task<DesktopBridgeResponse> HandleCommandAsync(DesktopBridgeRequest request,
        CancellationToken cancellationToken, Func<bool>? authorize = null)
    {
        if (!AllowedCommands.Contains(request.Command))
        {
            return DesktopBridgeResponse.Failure(request.Id, "Unsupported desktop command.");
        }

        try
        {
            var data = await DispatchLoggedAsync(request.Command, request.Payload, cancellationToken, authorize);
            return DesktopBridgeResponse.Success(request.Id, data);
        }
        catch (ManagedApiAuthorizationException)
        {
            return DesktopBridgeResponse.Failure(request.Id, "managed_api_unauthorized");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return DesktopBridgeResponse.Failure(request.Id, "Desktop request was cancelled.");
        }
        catch (Exception ex)
        {
            return DesktopBridgeResponse.Failure(request.Id, SafeError(ex));
        }
    }

    private async Task<object?> DispatchAsync(string command, JsonElement? payload, CancellationToken cancellationToken,
        Action<SwitchStatus>? report, Func<bool>? authorize)
    {
        switch (command)
        {
            case "startProfileSwitch": return StartProfileSwitch(payload, cancellationToken);
            case "getSwitchStatus": return GetSwitchStatus(RequiredString(payload, "operationId"));
            case "listPeers" or "createPeer" or "deletePeer" or "testPeer" or "getPeerSwitchStatus" or "getPeerListener" or "configurePeerListener":
                return await DispatchPeerAsync(command, payload, cancellationToken);
            case "provisionIntegration":
                try
                {
                    var clientName = RequiredString(payload,"target");
                    var store = new IntegrationStore(_database,Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Svichka","integrations"));
                    if (RequiredString(payload,"action") == "remove") store.Disconnect(clientName);
                    else store.Connect(clientName,RequiredBoolean(payload,"configure"),RequiredBoolean(payload,"chat"));
                    return true;
                }
                catch (Exception ex) when (!ex.Message.StartsWith("studio.",StringComparison.Ordinal))
                { throw new InvalidOperationException("studio.integrationFailed"); }
            case "openStudio":
                _database.SetSetting("studioOpen", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString());
                return true;
            case "getRuntime": return CodexRuntimeWorker.ReadStatus(_database);
            case "importResetAnnouncements":
                var changed = _database.ImportResetFeed(OptionalString(payload, "catalog") ?? throw new ArgumentException("Missing reset feed."));
                if (changed) UsageRefreshWorker.RequestRefresh(_database);
                return changed;
            case "getResetAnnouncements": return _database.GetResetBoard(ResolveLayout()?.CodexHome ?? _database.DataDirectory);
            case "archiveResetAnnouncement": return new { archived = _database.ForceArchiveReset(ResolveLayout()?.CodexHome ?? _database.DataDirectory,
                RequiredString(payload, "id")) };
            case "openResetSource": return OpenResetSource(payload);
            case "setNotificationSeconds":
                var seconds = RequiredInteger(payload, "seconds");
                if (seconds is < 1 or > 600) throw new ArgumentException("notifications.invalidDuration");
                _database.SetSetting("notificationSeconds", seconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
                return new { notificationSeconds = seconds };
            case "setTimeZone":
                var timeZone = RequiredString(payload, "timeZone");
                if (timeZone != "system" && (timeZone.Length > 128 || timeZone != "UTC" &&
                    !TimeZoneInfo.TryConvertIanaIdToWindowsId(timeZone, out _)))
                    throw new ArgumentException("resets.invalidZone");
                _database.SetSetting("timeZone", timeZone);
                return new { timeZone };
            case "importCodexCompatibility": return _database.ApplyCompatibilityCatalog(CodexCompatibilityCatalog.Parse(
                OptionalString(payload, "catalog") ?? throw new ArgumentException("Codex compatibility catalog is required.")));
            case "getDismissedRelease": return _database.GetDismissedRelease();
            case "getReleaseOffer": return _database.GetReleaseOffer();
            case "saveReleaseOffer": return _database.SaveReleaseOffer(OptionalString(payload, "offer"));
            case "dismissRelease": return new
            {
                version = _database.DismissRelease(OptionalString(payload, "version") ??
                    throw new ArgumentException($"{Localizer.AppName} release version is required."))
            };
            case "getApiCatalog": return ApiCatalog.Actions;
            case "configureApi": return _database.ConfigureApi(RequiredBoolean(payload, "enabled"), RequiredInteger(payload, "port"));
            case "getApiStatus": return await ManagedRemoteApi.ReadStatusAsync(_database, cancellationToken);
            case "listApiKeys": return _database.ListApiKeys();
            case "createApiKey": return _database.CreateApiKey(RequiredString(payload, "label"), RequiredString(payload, "access"), RequiredGroups(payload));
            case "deleteApiKey": return new { deleted = _database.DeleteApiKey(RequiredString(payload, "id")) };
            case "listLogs": return _database.ListLogs();
            case "exportLogs": return ExportLogs(RequiredString(payload, "path"));
            case "getDesktopState": return GetDesktopState();
            case "setWindowBehavior": return SaveWindowBehavior(payload);
            case "prepareDesktopShutdown": return await PrepareDesktopShutdownAsync(cancellationToken);
            case "getWorkerConfiguration": return new
            {
                openStudio = TakeStudioOpen(),
                realtimeChats = _database.GetSetting("realtimeChats") != "false",
                apiWorkerEnabled = _database.ApiConfiguration.Enabled || _database.CompanionLinks().Count > 0
            };
            case "setRealtimeChats":
                var enabled = RequiredBoolean(payload, "enabled");
                _database.SetSetting("realtimeChats", enabled ? "true" : "false");
                if (!enabled) _database.InvalidateColdStartChatSnapshot();
                return new { realtimeChats = enabled };
            case "setRetention":
                _database.SetRetention(RequiredInteger(payload, "backupDays"),
                    RequiredBoolean(payload, "pruneManualBackups"), RequiredInteger(payload, "logDays"));
                _database.PruneLogs(_database.GetLogDays(), DateTimeOffset.UtcNow);
                return null;
        }

        if (command == "setCodexHome")
        {
            var selectedPath = RequiredString(payload, "path");
            var normalized = CodexHomeLocator.NormalizeSelectedPath(selectedPath);
            if (normalized is null || !CodexHomeLocator.LooksLikeCodexHome(normalized))
            {
                throw new InvalidOperationException("Выбранная папка не похожа на Codex Home.");
            }
            _database.SetSelectedCodexHome(normalized);
            return new { codexHome = normalized };
        }

        if (command == "setLanguage")
        {
            var language = RequiredString(payload, "language");
            if (language is not ("ru" or "en" or "zh"))
            {
                throw new InvalidOperationException("Unsupported language.");
            }
            _database.SetSetting("language", language);
            return new { language };
        }

        if (command == "setContinueActiveChats")
        {
            if (payload is null || !payload.Value.TryGetProperty("enabled", out var enabled) ||
                enabled.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new ArgumentException("enabled must be a boolean.");
            _database.SetSetting("continueActiveChats", enabled.GetBoolean() ? "true" : "false");
            return new { continueActiveChats = enabled.GetBoolean() };
        }
        if (command == "setTheme")
        {
            var theme = RequiredString(payload, "theme");
            if (theme is not ("system" or "dark" or "light"))
            {
                throw new InvalidOperationException("Unsupported theme.");
            }
            _database.SetSetting("theme", theme);
            return new { theme };
        }

        var remoteConnections = new RemoteConnectionService(_database);
        if (command == "listRemoteConnections")
        {
            return remoteConnections.List();
        }
        if (command == "createRemoteConnection")
        {
            return remoteConnections.Create(
                RequiredString(payload, "displayName"),
                RequiredString(payload, "access"),
                RequiredGroups(payload),
                RequiredString(payload, "endpoint"),
                RequiredString(payload, "token"));
        }
        if (command == "deleteRemoteConnection")
        {
            return new { deleted = remoteConnections.Delete(RequiredString(payload, "id")) };
        }
        if (command == "testRemoteConnection")
        {
            using var client = _httpClientFactory();
            return await remoteConnections.TestAsync(RequiredString(payload, "id"), client, cancellationToken);
        }

        var layout = ResolveLayout();
        if (layout is null)
        {
            if (command is "bootstrap" or "getDiagnostics" or "getSettings")
            {
                return command switch
                {
                    "bootstrap" => BootstrapWithoutHome(),
                    "getDiagnostics" => CreateDiagnostics(null),
                    _ => CreateSettings()
                };
            }

            throw new InvalidOperationException("Codex Home не найден. Выберите папку в настройках.");
        }

        var switcher = new AccountSwitcherService(layout, _fileSystem, _processService, _database, chatSessions: _chatSessions);
        if (command is "exportProfiles" or "importProfiles")
        {
            try
            {
                var path = RequiredString(payload, "path");
                var password = payload!.Value.GetProperty("password").GetString() ?? "";
                ProfileTransferArchive.ValidatePassword(password);
                if (!path.EndsWith(".codexprofiles", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("transfer.invalidArchive");
                if (command == "exportProfiles")
                {
                    var names = payload.Value.GetProperty("names").EnumerateArray().Select(v => v.GetString() ?? "").ToArray();
                    var archive = switcher.ExportProfiles(names, password);
                    _fileSystem.WriteAllBytesAtomic(path, archive);
                    return new { count = names.Length };
                }
                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (file.Length is < 58 or > ProfileTransferArchive.MaximumBytes)
                    throw new InvalidDataException("transfer.invalidArchive");
                var encrypted = new byte[(int)file.Length];
                file.ReadExactly(encrypted);
                return new { count = switcher.ImportProfiles(encrypted, password) };
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Never echo parser diagnostics, paths, credentials or passwords to the renderer.
                throw new InvalidOperationException(ex.Message.StartsWith("transfer.", StringComparison.Ordinal) && ex.Message.Length < 80
                    ? ex.Message : "transfer.failed");
            }
        }
        return command switch
        {
            "getAutomation" => GetAutomation(layout, switcher),
            "setAutomation" => SetAutomation(layout, switcher, payload),
            "getStudio" => GetStudio(layout, switcher),
            "configureStudio" => await ConfigureStudioAsync(layout, switcher, payload, cancellationToken, authorize),
            "runStudio" => await RunStudioAsync(layout, switcher, payload, cancellationToken, authorize),
            "bootstrap" => CreateBootstrap(layout, switcher),
            "listProfiles" => CreateProfiles(switcher),
            "addProfile" => switcher.AddProfile(RequiredString(payload, "displayName")),
            "deleteProfile" => switcher.DeleteProfile(RequiredString(payload, "name")),
            "captureProfile" => await switcher.CaptureCurrentAuthAsProfileAsync(RequiredString(payload, "name"), cancellationToken),
            "prepareLogin" => await switcher.PrepareCleanLoginAsync(cancellationToken),
            "switchProfile" => await switcher.SwitchToAsync(RequiredString(payload, "name"), cancellationToken, report),
            "getLimits" => CreateCachedLimits(layout, switcher),
            "refreshLimits" => await RefreshCachedLimitsAsync(layout, switcher, cancellationToken),
            "updateProfile" => switcher.UpdateProfile(RequiredString(payload, "name"),
                RequiredString(payload, "displayName"), OptionalString(payload, "icon")),
            "createProfileFromCurrentLogin" => switcher.CreateProfileFromCurrentLogin(RequiredString(payload, "displayName"),
                OptionalString(payload, "icon")),
            "beginProfileLogin" => await switcher.BeginProfileLoginAsync(OptionalString(payload, "name"),
                OptionalString(payload, "displayName"), OptionalString(payload, "icon"), cancellationToken),
            "finishProfileLogin" => await switcher.FinishProfileLoginAsync(cancellationToken),
            "cancelProfileLogin" => await switcher.CancelProfileLoginAsync(cancellationToken),
            "deleteBackup" => new { deleted = switcher.DeleteAuthBackup(RequiredString(payload, "id")) },
            "createBackup" => new { path = await switcher.CreateAccountFileBackupAsync(cancellationToken) },
            "getBackups" => switcher.ListAuthBackups().Select(backup => new
            {
                id = backup.Name, createdAt = backup.CreatedUtc, verified = backup.Valid,
                kind = backup.Kind.ToString().ToLowerInvariant() == "legacy" ? "other" : backup.Kind.ToString().ToLowerInvariant()
            }).ToArray(),
            "restoreBackup" => await RestoreBackupAsync(switcher, layout, payload, cancellationToken),
            "writeInventory" => new { path = await switcher.WriteInventoryReportAsync(cancellationToken) },
            "ensureFileAuth" => new { message = await switcher.EnsureFileAuthConfigAsync(cancellationToken) },
            "getDiagnostics" => CreateDiagnostics(layout),
            "getSettings" => CreateSettings(),
            "openCodex" => await OpenCodexAsync(cancellationToken),
            "openConfig" => OpenConfig(layout),
            _ => throw new InvalidOperationException("Unsupported desktop command.")
        };
    }

    private object CreateBootstrap(CodexHomeLayout layout, AccountSwitcherService switcher)
    {
        return new
        {
            profiles = CreateProfiles(switcher),
            limits = CreateCachedLimits(layout, switcher),
            diagnostics = CreateDiagnostics(layout),
            runtime = CodexRuntimeWorker.ReadStatus(_database),
            settings = CreateSettings()
        };
    }

    private object BootstrapWithoutHome()
    {
        return new
        {
            profiles = Array.Empty<object>(),
            limits = Array.Empty<object>(),
            diagnostics = CreateDiagnostics(null),
            runtime = CodexRuntimeWorker.ReadStatus(_database),
            settings = CreateSettings()
        };
    }

    private IReadOnlyList<DesktopProfileDto> CreateProfiles(AccountSwitcherService switcher)
    {
        var active = switcher.ReadActiveProfile();
        return switcher.ListProfiles().Select(profile => new DesktopProfileDto(
            profile.Name,
            profile.DisplayName,
            string.Equals(profile.Name, active, StringComparison.OrdinalIgnoreCase),
            profile.HasAuthJson,
            profile.Readiness.ToString() switch { "Ready" => "ready", "Unconfigured" => "missing", _ => "invalid" },
            profile.Icon)).ToArray();
    }

    private static async Task<SwitchResult> RestoreBackupAsync(
        AccountSwitcherService switcher,
        CodexHomeLayout layout,
        JsonElement? payload,
        CancellationToken cancellationToken)
    {
        var backupId = RequiredString(payload, "id");
        PathSafety.EnsureSafeProfileName(backupId);
        return await switcher.RestoreAuthBackupAsync(Path.Combine(layout.BackupsDirectory, backupId), cancellationToken);
    }

    private DesktopDiagnosticsDto CreateDiagnostics(CodexHomeLayout? layout)
    {
        var processes = _processService.FindRunningCodexProcesses();
        var appServers = processes.Count(process =>
            Path.GetFileNameWithoutExtension(process.ProcessName).Equals("codex", StringComparison.OrdinalIgnoreCase));
        var remoteApiConfigured = _database.ApiConfiguration.Enabled;
        return new DesktopDiagnosticsDto(
            Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "unknown",
            layout?.CodexHome,
            processes.Count(process => process.HasOpenWindow),
            appServers,
            remoteApiConfigured,
            layout is null ? new[] { "Codex Home не найден." } : Array.Empty<string>());
    }

    private object CreateSettings()
    {
        var language = _database.GetSetting("language");
        var theme = _database.GetSetting("theme");
        ChatSessionSnapshot? snapshot = null;
        var layout = ResolveLayout();
        if (layout is not null)
        {
            try { snapshot = new ChatSessionService(layout, database: _database).ReadSnapshot(); }
            catch (Exception ex) when (ex is IOException or System.Security.Cryptography.CryptographicException or JsonException) { }
        }
        return new
        {
            language = language is "en" or "zh" ? language : "ru",
            theme = theme is "dark" or "light" ? theme : "system",
            timeZone = _database.GetSetting("timeZone") ?? "system",
            notificationSeconds = ReadNotificationSeconds(),
            windowBehavior = ReadWindowBehavior(),
            continueActiveChats = _database.GetSetting("continueActiveChats") == "true",
            realtimeChats = _database.GetSetting("realtimeChats") != "false",
            pendingProfileLogin = layout is not null && new AccountSwitcherService(layout, _fileSystem, _processService, _database).HasPendingProfileLogin(),
            backupDays = _database.GetSetting("backupCleanupEnabled") == "false" ? 0 : _database.ReadRetentionDays("backupRetentionDays", 30),
            pruneManualBackups = _database.GetSetting("backupCleanupManual") == "true",
            logDays = _database.GetLogDays(),
            chatSnapshot = snapshot
        };
    }

    private object OpenResetSource(JsonElement? payload)
    {
        var id = RequiredString(payload, "id");
        var language = RequiredString(payload, "language");
        var index = RequiredInteger(payload, "index");
        var board = _database.GetResetBoard(ResolveLayout()?.CodexHome ?? _database.DataDirectory);
        var card = board.Current.Concat(board.History).FirstOrDefault(c => c.Announcement.Id == id);
        if (card is null || !card.Announcement.Messages.TryGetValue(language, out var blocks) || index < 0 ||
            index >= blocks.Length || blocks[index].Href is not { } href || !ResetFeed.SafeSource(href))
            throw new ArgumentException("resets.invalidSource");
        Process.Start(new ProcessStartInfo(href) { UseShellExecute = true });
        return new { opened = true };
    }

    private async Task<object> OpenCodexAsync(CancellationToken cancellationToken)
    {
        await _processService.LaunchCodexAsync(cancellationToken);
        return new { started = true };
    }

    private static object OpenConfig(CodexHomeLayout layout)
    {
        if (!File.Exists(layout.ConfigTomlPath))
        {
            throw new FileNotFoundException("config.toml не найден.");
        }

        Process.Start(new ProcessStartInfo
        {
            FileName = layout.ConfigTomlPath,
            UseShellExecute = true
        });
        return new { opened = true };
    }

    private CodexHomeLayout? ResolveLayout()
    {
        var stored = _database.GetSelectedCodexHome();
        if (!string.IsNullOrWhiteSpace(stored) && CodexHomeLocator.LooksLikeCodexHome(stored))
        {
            return CodexHomeLayout.FromHome(stored);
        }

        var found = CodexHomeLocator.FindCodexHome();
        if (found is null)
        {
            return null;
        }

        _database.SetSelectedCodexHome(found);
        return CodexHomeLayout.FromHome(found);
    }

    private static string RequiredString(JsonElement? payload, string propertyName)
    {
        if (payload is null || payload.Value.ValueKind != JsonValueKind.Object ||
            !payload.Value.TryGetProperty(propertyName, out var value) || value.ValueKind != JsonValueKind.String)
        {
            throw new InvalidOperationException($"Desktop payload field '{propertyName}' is required.");
        }

        var result = value.GetString()?.Trim();
        if (string.IsNullOrWhiteSpace(result) || result.Length > 1024)
        {
            throw new InvalidOperationException($"Desktop payload field '{propertyName}' is invalid.");
        }

        return result;
    }

    private static string SafeError(Exception exception)
    {
        return exception switch
        {
            JsonException => "Desktop request JSON is invalid.",
            UnauthorizedAccessException => "Windows denied access to the requested operation.",
            _ => exception.Message.Length > 500 ? exception.Message[..500] : exception.Message
        };
    }
}
