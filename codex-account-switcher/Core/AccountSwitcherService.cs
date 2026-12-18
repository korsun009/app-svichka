using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CodexAccountSwitcher.Core;

public sealed partial class AccountSwitcherService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly CodexHomeLayout _layout;
    private readonly IFileSystem _fileSystem;
    private readonly ICodexProcessService _processService;
    private readonly IProfileStore? _profileStore;
    private readonly ISecretProtector _secretProtector;
    private readonly ProfileCredentialStore _credentialStore;
    private readonly IChatSessionService? _chatSessions;
    private readonly bool _useChatCaptureWorker;
    private readonly Func<bool> _continueChats;
    private readonly Func<bool> _realtimeChats;

    public AccountSwitcherService(
        CodexHomeLayout layout,
        IFileSystem fileSystem,
        ICodexProcessService processService,
        IProfileStore? profileStore = null,
        ISecretProtector? secretProtector = null,
        IChatSessionService? chatSessions = null,
        Func<bool>? continueChats = null,
        Func<bool>? realtimeChats = null)
    {
        _layout = layout;
        _fileSystem = fileSystem;
        _processService = processService;
        _profileStore = profileStore;
        _secretProtector = secretProtector ?? new WindowsDpapiSecretProtector();
        _credentialStore = new ProfileCredentialStore(layout, fileSystem, _secretProtector);
        _useChatCaptureWorker = chatSessions is null && processService is WindowsCodexProcessService;
        _chatSessions = chatSessions ?? (_useChatCaptureWorker
            ? new ChatSessionService(layout, protector: _secretProtector, files: fileSystem,
                database: profileStore as SqliteAppDatabase) : null);
        _continueChats = continueChats ?? (() => profileStore is SqliteAppDatabase database &&
            database.GetSetting("continueActiveChats") == "true");
        _realtimeChats = realtimeChats ?? (() => profileStore is not SqliteAppDatabase database ||
            ChatMonitorWorker.IsEnabled(database));
    }

    public static AccountSwitcherService CreateDefault(CodexHomeLayout layout, IProfileStore? profileStore = null)
    {
        return new AccountSwitcherService(layout, new RealFileSystem(), new WindowsCodexProcessService(profileStore as SqliteAppDatabase), profileStore);
    }

    private string ProfilesRegistryPath => Path.Combine(_layout.ProfilesDirectory, "profiles.json");

    public string? ReadActiveProfile()
    {
        return ReadValidatedActiveProfile(out _);
    }

    public IReadOnlyList<AccountProfile> ListProfiles()
    {
        EnsureRuntimeDirectories();
        return LoadProfileDefinitions().Select(DescribeProfile).ToArray();
    }

    public AccountProfile AddProfile(string displayName)
    {
        EnsureBaseRuntimeDirectories();
        using var heldLock = TryLockProfileChange() ?? throw new InvalidOperationException("transfer.busy");
        var cleanDisplayName = CleanDisplayName(displayName);
        var profiles = LoadProfileDefinitions().ToList();
        var name = CreateUniqueProfileName(cleanDisplayName, profiles);
        var profile = new ProfileDefinition(name, cleanDisplayName);
        profiles.Add(profile);
        SaveProfileDefinitions(profiles);
        _fileSystem.CreateDirectory(_layout.ProfileDirectory(profile.Name));
        return new AccountProfile(profile.Name, profile.DisplayName, _layout.ProfileDirectory(profile.Name), false);
    }

    public bool HasValidCredentials(string profileName)
    {
        try
        {
            EnsureKnownProfile(profileName, LoadProfileDefinitions());
            _credentialStore.Read(profileName);
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal bool CanSupersedeRecovery(string name)
    {
        if (HasPendingProfileLogin()) return false;
        var profile = LoadProfileDefinitions().FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (profile is null) return false;
        if (profile.Name.Equals(ReadActiveProfile(), StringComparison.OrdinalIgnoreCase) && _fileSystem.FileExists(_layout.AuthJsonPath))
        {
            var live = _fileSystem.ReadAllBytes(_layout.AuthJsonPath);
            try { if (ProfileAuthentication.CanOpen(live)) return true; }
            finally { CryptographicOperations.ZeroMemory(live); }
        }
        return GetCredentialReadiness(profile.Name) == ProfileReadiness.Ready;
    }

    public SwitchResult DeleteProfile(string profileName)
    {
        EnsureBaseRuntimeDirectories();
        using var heldLock = TryLockProfileChange();
        if (heldLock is null) return ProfileBusy;
        var profiles = LoadProfileDefinitions().ToList();
        var profile = EnsureKnownProfile(profileName, profiles);
        var activeProfile = ReadValidatedActiveProfile(out var activeProfileError);
        if (activeProfileError is not null)
        {
            return new SwitchResult(false, null, activeProfileError, null);
        }

        var profileDirectory = _layout.ProfileDirectory(profile.Name);
        PathSafety.EnsurePathInside(profileDirectory, _layout.ProfilesDirectory);
        var deletingActiveProfile = string.Equals(activeProfile, profile.Name, StringComparison.OrdinalIgnoreCase);
        if (deletingActiveProfile)
        {
            ClearActiveProfile();
        }

        profiles.RemoveAll(item => string.Equals(item.Name, profile.Name, StringComparison.OrdinalIgnoreCase));
        SaveProfileDefinitions(profiles);
        _fileSystem.DeleteDirectory(profileDirectory, recursive: true);
        return new SwitchResult(true, deletingActiveProfile ? null : activeProfile, $"Профиль «{profile.DisplayName}» удалён.", null);
    }

    public Task<SwitchResult> SwitchToAsync(string profileName, CancellationToken cancellationToken)
        => SwitchToAsync(profileName, cancellationToken, null);

    internal async Task<SwitchResult> SwitchToAsync(string profileName, CancellationToken cancellationToken,
        Action<SwitchStatus>? report, Func<bool>? admitAutomaticSwitch = null)
    {
        EnsureBaseRuntimeDirectories();
        using var heldLock = TryLockProfileChange();
        if (heldLock is null) return ProfileBusy;
        EnsureCodexHomeExists();
        var profiles = LoadProfileDefinitions();
        var profile = EnsureKnownProfile(profileName, profiles);

        var previousProfile = ReadValidatedActiveProfile(out var activeProfileError);
        if (activeProfileError is not null)
        {
            return new SwitchResult(false, null, activeProfileError, null);
        }
        var sameProfile = string.Equals(previousProfile, profile.Name, StringComparison.OrdinalIgnoreCase);
        byte[]? savedTarget = null;
        if (!sameProfile || !_fileSystem.FileExists(_layout.AuthJsonPath))
        {
            if (!_credentialStore.HasCredentials(profile.Name))
                return new SwitchResult(false, previousProfile, $"Для профиля «{profile.DisplayName}» ещё нет auth.json. Сначала сохраните текущий вход в этот профиль.", null);
            try { savedTarget = _credentialStore.Read(profile.Name); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return new SwitchResult(false, previousProfile, $"Сохраненный вход профиля не прошел проверку: {ex.Message}", null);
            }
            if (!ProfileAuthentication.CanOpen(savedTarget))
                return new SwitchResult(false, previousProfile, "Сохранённый вход профиля не прошёл проверку. Войди в профиль заново.", null);
        }

        byte[]? previousAuth = null;
        byte[]? previousMarker = null;
        byte[]? previousSidebar = null;
        SqliteRendererState.Change[]? rendererChanges = null;
        var authWriteAttempted = false;
        var markerWriteAttempted = false;
        string? backupDirectory = null;
        var stopped = false;
        var launchAttempted = false;
        ComposerDrafts? drafts = null;
        bool draftCheckFailed = false;
        static bool DraftStorageError(Exception ex) => ex is IOException or UnauthorizedAccessException or
            Microsoft.Data.Sqlite.SqliteException or System.Text.Json.JsonException;
        void RecoverDrafts(bool running)
        {
            try { drafts?.Restore(_layout.CodexHome, afterLaunch: running); }
            catch (Exception ex) when (DraftStorageError(ex)) { draftCheckFailed = true; }
        }
        SwitchResult WithDrafts(SwitchResult result) => result with
        {
            AvailableDrafts = drafts?.Available ?? 0,
            RestoredDrafts = drafts?.Restored ?? 0,
            DraftsUnverified = draftCheckFailed || drafts?.Incomplete == true
        };
        try
        {
            var observationOwner = Guid.NewGuid().ToString("N");
            var observationDatabase = _profileStore as SqliteAppDatabase;
            if (admitAutomaticSwitch is null)
                observationDatabase?.SetSetting(PendingChatObservation.OwnerKey, observationOwner);
            ChatSessionSnapshot? chatSnapshot = null;
            var continueChats = admitAutomaticSwitch is null && _continueChats();
            var realtimeChats = _realtimeChats();
            var chatNotice = "";
            string? chatWarning = null;
            ChatContinuationOutcome? chatOutcome = null;
            var desktopProcess = _processService is WindowsCodexProcessService
                ? WindowsCodexDesktopProbe.FindOpenProcess(requireResponsive: false) : null;
            var wasOpen = _processService is WindowsCodexProcessService
                ? desktopProcess is not null
                : _processService.FindRunningCodexProcesses().Count > 0;
            if (admitAutomaticSwitch is not null && (!wasOpen || _chatSessions is null)) return ProfileBusy;
            if (_chatSessions is not null && wasOpen)
            {
                var workerDatabase = _useChatCaptureWorker ? _profileStore as SqliteAppDatabase : null;
                try
                {
                    if (admitAutomaticSwitch is not null)
                    {
                        // Do not overwrite another operation's recovery snapshot while waiting for idle.
                        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                        timeout.CancelAfter(TimeSpan.FromSeconds(12));
                        chatSnapshot = _chatSessions is ChatSessionService live
                            ? await live.CollectAsync(timeout.Token)
                            : await _chatSessions.CaptureAsync(timeout.Token);
                        if (!AutomationOptions.IsIdle(chatSnapshot)) return ProfileBusy;
                    }
                    else
                    {
                        chatSnapshot = await ChatMonitorWorker.CaptureForTransitionAsync(_chatSessions, _layout, workerDatabase,
                            realtimeChats ? desktopProcess : null, continueChats, cancellationToken);
                    }
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    if (admitAutomaticSwitch is not null) return ProfileBusy;
                    if (continueChats) throw new InvalidOperationException("Не удалось сохранить активные чаты. Переключение остановлено до закрытия Codex.", ex);
                    cancellationToken.ThrowIfCancellationRequested();
                    chatNotice = " Снимок состояний чатов недоступен для этой версии Codex.";
                    chatWarning = "captureUnavailable";
                }
            }
            else if (_chatSessions is not null && realtimeChats)
            {
                try { chatSnapshot = _chatSessions.ReadLatestForColdStart(); }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    chatNotice = " Сохранённый снимок чатов недоступен.";
                    chatWarning = "captureUnavailable";
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            try { drafts = ChatMonitorWorker.CaptureDraftsForTransition(_layout.CodexHome); }
            catch (Exception ex) when (DraftStorageError(ex)) { draftCheckFailed = true; }
            if (admitAutomaticSwitch is not null)
            {
                // A background switch may never interrupt a turn, an approval, or an unverified desktop.
                if (draftCheckFailed ||
                    desktopProcess is not null && WindowsCodexDesktopProbe.FindOpenProcess(requireUnique: true) != desktopProcess ||
                    !admitAutomaticSwitch()) return ProfileBusy;
                observationDatabase?.SetSetting(PendingChatObservation.OwnerKey, observationOwner);
            }
            try
            {
                await _processService.StopCodexAsync(TimeSpan.FromSeconds(12), cancellationToken);
            }
            catch (TimeoutException) when (wasOpen)
            {
                // Shutdown can close the window before a remaining process
                // exits. Reopen with the current credentials before aborting.
                const string failure = "Не удалось завершить прежний экземпляр Codex.";
                try
                {
                    await _processService.ReopenCodexAsync(cancellationToken);
                    RecoverDrafts(running: true);
                    return WithDrafts(new SwitchResult(false, previousProfile, $"{failure} Окно Codex доступно с прежним входом.", null));
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    return new SwitchResult(false, previousProfile, $"{failure} Не удалось открыть окно с прежним входом: {ex.Message}", null);
                }
            }
            stopped = true;
            if (_fileSystem.FileExists(_layout.AuthJsonPath))
            {
                previousAuth = _fileSystem.ReadAllBytes(_layout.AuthJsonPath);
                AuthDocumentValidator.Validate(previousAuth);
            }
            if (_fileSystem.FileExists(_layout.ActiveProfilePath))
            {
                previousMarker = _fileSystem.ReadAllBytes(_layout.ActiveProfilePath);
            }
            // Codex may have refreshed its credentials since this profile was saved.
            var hasUsableLiveAuth = previousAuth is not null && ProfileAuthentication.CanOpen(previousAuth);
            var targetBytes = sameProfile && hasUsableLiveAuth ? previousAuth!
                : savedTarget ?? _credentialStore.Read(profile.Name);
            if (!ProfileAuthentication.CanOpen(targetBytes))
                throw new InvalidDataException("Вход профиля не прошёл проверку. Войди в профиль заново.");
            if (!string.IsNullOrWhiteSpace(previousProfile) && hasUsableLiveAuth)
            {
                _credentialStore.Write(previousProfile, previousAuth!);
            }

            backupDirectory = await CreateAccountFileBackupAsync(cancellationToken, AuthBackupKind.Automatic);
            if (previousAuth is not null && !VerifyAuthBackup(backupDirectory))
                throw new IOException("Резервная копия входа не прошла проверку.");
            var transferUnread = wasOpen || chatSnapshot is not null || _chatSessions is null && realtimeChats;
            previousSidebar = NormalizeSidebar(previousAuth, targetBytes, backupDirectory, transferUnread);
            rendererChanges = TransferSqliteRenderer(previousAuth, targetBytes, backupDirectory, transferUnread);
            if (!ReferenceEquals(previousAuth, targetBytes))
            {
                authWriteAttempted = true;
                _fileSystem.WriteAllBytesAtomic(_layout.AuthJsonPath, targetBytes);
                AuthDocumentValidator.Validate(_fileSystem.ReadAllBytes(_layout.AuthJsonPath));
            }
            if (!sameProfile)
            {
                markerWriteAttempted = true;
                WriteActiveProfile(profile.Name);
            }
            _chatSessions?.InvalidateColdStart();
            RecoverDrafts(running: false);
            launchAttempted = true;
            await _processService.LaunchFreshCodexAsync(cancellationToken);
            var windowReady = System.Diagnostics.Stopwatch.GetTimestamp();
            var readyAt = DateTimeOffset.UtcNow;
            RecoverDrafts(running: true);
            if (draftCheckFailed || drafts?.Incomplete == true) chatWarning ??= "draftsUnavailable";

            if (continueChats && chatSnapshot is not null && _chatSessions is not null)
            {
                // Authentication is already committed. A continuation failure
                // must not roll back an account under a newly started task.
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    timeout.CancelAfter(TimeSpan.FromMinutes(3));
                    await using var recovery = new SwitchRecovery(_profileStore as SqliteAppDatabase, timeout.Token);
                    try
                    {
                        ChatContinuationOutcome outcome;
                        if (_chatSessions is ChatSessionService sessions)
                        {
                            var grace = ChatSessionService.RecoveryGrace(_processService.GetInstalledDesktopVersion(),
                                _profileStore as SqliteAppDatabase);
                            if (chatSnapshot.Chats.Any(ChatSessionService.IsContinuationCandidate))
                                report?.Invoke(new("waiting", (readyAt + grace).ToUnixTimeMilliseconds(), (int)grace.TotalMilliseconds));
                            outcome = await sessions.ContinueAsync(chatSnapshot, grace, recovery.Token, windowReady, () =>
                            {
                                recovery.CheckBeforeDispatch();
                                report?.Invoke(new("checking"));
                            }, () =>
                            {
                                recovery.CheckBeforeDispatch();
                                report?.Invoke(new("sending"));
                            }, onRechecking: () => { recovery.CheckBeforeDispatch(); report?.Invoke(new("rechecking")); });
                        }
                        else outcome = await _chatSessions.ContinueAsync(chatSnapshot, recovery.Token);
                        recovery.CheckBeforeDispatch();
                        chatOutcome = outcome;
                        chatNotice = " " + outcome.Message;
                        if (outcome.RequiresReview) chatWarning = "continuationIncomplete";
                    }
                    catch (OperationCanceledException) when (recovery.IsSuperseded)
                    {
                        chatWarning = "continuationReplaced";
                        chatNotice = " Восстановление чатов остановлено новым переключением.";
                    }
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    if (_chatSessions is ChatSessionService interrupted)
                    {
                        try { chatOutcome = interrupted.ReadIncompleteOutcome(chatSnapshot); }
                        catch (Exception snapshotError) when (snapshotError is IOException or CryptographicException or
                            Microsoft.Data.Sqlite.SqliteException or JsonException or UnauthorizedAccessException) { }
                    }
                    chatNotice = " Аккаунт переключён, но продолжение чатов требует проверки во вкладке «Логи».";
                    chatWarning = "continuationIncomplete";
                }
            }
            return WithDrafts(new SwitchResult(true, profile.Name, $"Переключено на «{profile.DisplayName}». Резервная копия: {backupDirectory}{chatNotice}", backupDirectory, chatWarning)
            {
                Continuation = chatOutcome,
                Observation = report is not null && chatOutcome?.AwaitingObservation == true &&
                    _chatSessions is ChatSessionService observer && chatSnapshot is not null && observationDatabase is not null
                    ? new(observer, chatSnapshot, observationOwner, observationDatabase) : null
            });
        }
        catch (Exception ex) when (stopped || ex is not OperationCanceledException)
        {
            if (ex is CodexUnverifiedWindowException)
                return new SwitchResult(false, ReadActiveProfile(), ex.Message, backupDirectory, "separateWindow");
            if (launchAttempted && !await StopFailedLaunchAsync())
                return new SwitchResult(false, ReadActiveProfile(), $"Вход переключён на «{profile.DisplayName}», но Codex не открыл окно. Не удалось остановить оставшийся процесс для отката. {ex.Message}", backupDirectory);

            var rollbackErrors = new List<string>();
            if (stopped)
            {
                if (authWriteAttempted) TryRollback("вход", () => RestoreAuth(previousAuth), rollbackErrors);
                if (markerWriteAttempted) TryRollback("активный профиль", () => RestoreProfileMarker(previousMarker), rollbackErrors);
                if (previousSidebar is not null)
                    TryRollback("боковая панель", () => _fileSystem.WriteAllBytesAtomic(SidebarPath, previousSidebar), rollbackErrors);
                if (rendererChanges is { Length: > 0 })
                    TryRollback("боковая панель SQLite", () => new SqliteRendererState(_layout.CodexHome).Rollback(rendererChanges), rollbackErrors);
                RecoverDrafts(running: false);
                if (rollbackErrors.Count == 0)
                {
                    try
                    {
                        await _processService.LaunchFreshCodexAsync(CancellationToken.None);
                        RecoverDrafts(running: true);
                    }
                    catch { rollbackErrors.Add("повторный запуск Codex"); }
                }
            }

            var status = rollbackErrors.Contains("вход") ? "не удалось восстановить предыдущий вход"
                : authWriteAttempted ? "предыдущий вход восстановлен" : "активный вход не менялся";
            if (rollbackErrors.Count > 0) status += $", проверьте: {string.Join(", ", rollbackErrors)}";
            return WithDrafts(new SwitchResult(false, previousProfile, $"Переключение отменено, {status}: {ex.Message}", backupDirectory));
        }
    }

    public async Task<SwitchResult> CaptureCurrentAuthAsProfileAsync(string profileName, CancellationToken cancellationToken)
    {
        EnsureBaseRuntimeDirectories();
        using var heldLock = TryLockProfileChange();
        if (heldLock is null) return ProfileBusy;
        EnsureCodexHomeExists();
        var profile = EnsureKnownProfile(profileName, LoadProfileDefinitions());

        if (!_fileSystem.FileExists(_layout.AuthJsonPath))
        {
            return new SwitchResult(false, ReadActiveProfile(), "Текущий auth.json не найден. Сначала войдите в Codex.", null);
        }

        await _processService.StopCodexAsync(TimeSpan.FromSeconds(12), cancellationToken);
        var authDocument = _fileSystem.ReadAllBytes(_layout.AuthJsonPath);
        AuthDocumentValidator.Validate(authDocument);
        var backupDirectory = await CreateAccountFileBackupAsync(cancellationToken, AuthBackupKind.Automatic);
        _credentialStore.Write(profile.Name, authDocument);
        WriteActiveProfile(profile.Name);
        byte[]? original = null;
        try
        {
            original = NormalizeSidebar(authDocument, authDocument, backupDirectory);
            await _processService.LaunchFreshCodexAsync(cancellationToken);
        }
        catch (CodexUnverifiedWindowException ex)
        {
            return new SwitchResult(false, ReadActiveProfile(), ex.Message, backupDirectory);
        }
        catch
        {
            if (original is not null && await StopFailedLaunchAsync())
            {
                _fileSystem.WriteAllBytesAtomic(SidebarPath, original);
                await _processService.LaunchFreshCodexAsync(CancellationToken.None);
            }
            throw;
        }

        return new SwitchResult(true, profile.Name, $"Текущий auth.json сохранён как «{profile.DisplayName}». Резервная копия: {backupDirectory}", backupDirectory);
    }

    public async Task<SwitchResult> PrepareCleanLoginAsync(CancellationToken cancellationToken)
    {
        EnsureBaseRuntimeDirectories();
        using var heldLock = TryLockProfileChange();
        if (heldLock is null) return ProfileBusy;
        EnsureCodexHomeExists();

        var activeProfile = ReadValidatedActiveProfile(out var activeProfileError);
        if (activeProfileError is not null)
        {
            return new SwitchResult(false, null, activeProfileError, null);
        }

        await _processService.StopCodexAsync(TimeSpan.FromSeconds(12), cancellationToken);

        var previous = _fileSystem.FileExists(_layout.AuthJsonPath) ? _fileSystem.ReadAllBytes(_layout.AuthJsonPath) : null;
        var marker = _fileSystem.FileExists(_layout.ActiveProfilePath) ? _fileSystem.ReadAllBytes(_layout.ActiveProfilePath) : null;
        if (!string.IsNullOrWhiteSpace(activeProfile) && previous is not null)
            _credentialStore.Write(activeProfile, previous);

        var backupDirectory = await CreateAccountFileBackupAsync(cancellationToken, AuthBackupKind.Automatic);
        var changeAttempted = false;
        var launchAttempted = false;
        try
        {
            if (previous is not null && !VerifyAuthBackup(backupDirectory))
                throw new IOException("Резервная копия входа не прошла проверку.");
            changeAttempted = true;
            if (previous is not null) _fileSystem.DeleteFile(_layout.AuthJsonPath);
            ClearActiveProfile();
            launchAttempted = true;
            await _processService.LaunchFreshCodexAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (ex is CodexUnverifiedWindowException)
                return new SwitchResult(false, ReadActiveProfile(), ex.Message, backupDirectory);
            if (launchAttempted && !await StopFailedLaunchAsync())
                return new SwitchResult(false, ReadActiveProfile(), $"Codex не открыл окно чистого входа. Не удалось остановить оставшийся процесс для восстановления входа. {ex.Message}", backupDirectory);

            var failures = new List<string>();
            if (changeAttempted)
            {
                TryRollback("вход", () => RestoreAuth(previous), failures);
                TryRollback("активный профиль", () => RestoreProfileMarker(marker), failures);
            }
            if (failures.Count == 0)
            {
                try { await _processService.LaunchFreshCodexAsync(CancellationToken.None); }
                catch { failures.Add("повторный запуск Codex"); }
            }
            var details = failures.Count == 0 ? "" : $" Проверьте восстановление: {string.Join(", ", failures)}.";
            return new SwitchResult(false, ReadActiveProfile(), $"Не удалось открыть чистый вход: {ex.Message}.{details}", backupDirectory);
        }

        return new SwitchResult(true, null, $"Codex открыт для чистого входа. Не нажимайте обычный «Выйти»; войдите в нужный аккаунт и затем сохраните вход в профиль. Резервная копия: {backupDirectory}", backupDirectory);
    }

    public async Task<SwitchResult> RestoreLatestAuthBackupAsync(CancellationToken cancellationToken)
    {
        var latest = ListAuthBackups().FirstOrDefault(item => item.Valid)?.Path;
        if (latest is null)
        {
            return new SwitchResult(false, ReadActiveProfile(), "Резервные копии не найдены.", null);
        }

        return await RestoreAuthBackupAsync(latest, cancellationToken);
    }

    public bool VerifyAuthBackup(string backupDirectory)
    {
        try
        {
            CryptographicOperations.ZeroMemory(ReadVerifiedBackupAuth(backupDirectory));
            return true;
        }
        catch
        {
            return false;
        }
    }

    public async Task<SwitchResult> RestoreAuthBackupAsync(string backupDirectory, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureBaseRuntimeDirectories();
        using var heldLock = TryLockProfileChange();
        if (heldLock is null) return ProfileBusy;
        byte[] authDocument;
        try
        {
            authDocument = ReadVerifiedBackupAuth(backupDirectory);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return new SwitchResult(false, ReadActiveProfile(), "Резервная копия не прошла проверку целостности.", backupDirectory);
        }
        await _processService.StopCodexAsync(TimeSpan.FromSeconds(12), cancellationToken);
        var previous = _fileSystem.FileExists(_layout.AuthJsonPath) ? _fileSystem.ReadAllBytes(_layout.AuthJsonPath) : null;
        var rollback = await CreateAccountFileBackupAsync(cancellationToken, AuthBackupKind.Automatic);
        var marker = _fileSystem.FileExists(_layout.ActiveProfilePath) ? _fileSystem.ReadAllBytes(_layout.ActiveProfilePath) : null;
        byte[]? original = null;
        SqliteRendererState.Change[]? rendererChanges = null;
        var authWriteAttempted = false;
        var launchAttempted = false;
        try
        {
            if (previous is not null && !VerifyAuthBackup(rollback))
                throw new IOException("Резервная копия входа не прошла проверку.");
            original = NormalizeSidebar(previous, authDocument, rollback);
            rendererChanges = TransferSqliteRenderer(previous, authDocument, rollback);
            authWriteAttempted = true;
            _fileSystem.WriteAllBytesAtomic(_layout.AuthJsonPath, authDocument);
            if (previous is null || !previous.AsSpan().SequenceEqual(authDocument)) ClearActiveProfile();
            launchAttempted = true;
            await _processService.LaunchFreshCodexAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            if (ex is CodexUnverifiedWindowException)
                return new SwitchResult(false, ReadActiveProfile(), ex.Message, rollback);
            if (launchAttempted && !await StopFailedLaunchAsync())
                return new SwitchResult(false, ReadActiveProfile(), $"Вход из копии записан, но Codex не открыл окно. Не удалось остановить оставшийся процесс для отката. {ex.Message}", rollback);

            var rollbackErrors = new List<string>();
            if (authWriteAttempted)
            {
                TryRollback("вход", () => RestoreAuth(previous), rollbackErrors);
                TryRollback("активный профиль", () => RestoreProfileMarker(marker), rollbackErrors);
            }
            if (original is not null)
                TryRollback("боковая панель", () => _fileSystem.WriteAllBytesAtomic(SidebarPath, original), rollbackErrors);
            if (rendererChanges is { Length: > 0 })
                TryRollback("боковая панель SQLite", () => new SqliteRendererState(_layout.CodexHome).Rollback(rendererChanges), rollbackErrors);
            if (rollbackErrors.Count == 0)
            {
                try { await _processService.LaunchFreshCodexAsync(CancellationToken.None); }
                catch { rollbackErrors.Add("повторный запуск Codex"); }
            }
            var details = rollbackErrors.Count == 0 ? "" : $" Проверьте восстановление: {string.Join(", ", rollbackErrors)}.";
            return new SwitchResult(false, ReadActiveProfile(), $"Не удалось восстановить вход: {ex.Message}.{details}", rollback);
        }
        return new SwitchResult(true, ReadActiveProfile(), $"auth.json восстановлен из {backupDirectory}", backupDirectory);
    }

    public Task<string> WriteInventoryReportAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureRuntimeDirectories();
        var reportPath = Path.Combine(_layout.ProfilesDirectory, "inventory-" + DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss") + ".json");
        PathSafety.EnsurePathInside(reportPath, _layout.ProfilesDirectory);
        var inventory = _fileSystem.EnumerateInventory(_layout.CodexHome);
        _fileSystem.WriteAllTextAtomic(reportPath, JsonSerializer.Serialize(inventory, JsonOptions));
        return Task.FromResult(reportPath);
    }

    public Task<string> EnsureFileAuthConfigAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureCodexHomeExists();
        var line = "cli_auth_credentials_store = \"file\"";
        var existing = _fileSystem.FileExists(_layout.ConfigTomlPath) ? _fileSystem.ReadAllText(_layout.ConfigTomlPath) : "";
        if (existing.Contains("cli_auth_credentials_store", StringComparison.OrdinalIgnoreCase))
        {
            if (existing.Contains(line, StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult("config.toml уже использует хранение входа в auth.json.");
            }

            return Task.FromResult("В config.toml уже есть cli_auth_credentials_store с другим значением. Ничего не изменено.");
        }

        if (_fileSystem.FileExists(_layout.ConfigTomlPath))
        {
            _fileSystem.CopyFile(_layout.ConfigTomlPath, _layout.ConfigTomlPath + ".account-switcher.bak", overwrite: true);
        }
        _fileSystem.WriteAllTextAtomic(_layout.ConfigTomlPath, line + Environment.NewLine + existing);
        var backupNote = string.IsNullOrEmpty(existing)
            ? string.Empty
            : " Рядом создана резервная копия .account-switcher.bak.";
        return Task.FromResult("Добавлено cli_auth_credentials_store = \"file\" в config.toml." + backupNote);
    }

    public string DisplayName(string profileName)
    {
        return LoadProfileDefinitions()
            .FirstOrDefault(profile => string.Equals(profile.Name, profileName, StringComparison.OrdinalIgnoreCase))
            ?.DisplayName ?? profileName;
    }

    private void EnsureRuntimeDirectories()
    {
        EnsureBaseRuntimeDirectories();
        foreach (var profile in LoadProfileDefinitions())
        {
            _fileSystem.CreateDirectory(_layout.ProfileDirectory(profile.Name));
        }
    }

    private string SidebarPath => Path.Combine(_layout.CodexHome, ".codex-global-state.json");

    private static SwitchResult ProfileBusy => new(false, null, "Уже выполняется переключение профиля.", null);

    private FileStream? TryLockProfileChange() => TryLockProfileChangeCore(allowPendingLogin: false);

    private byte[]? NormalizeSidebar(byte[]? previousAuth, byte[] targetAuth, string backup, bool transferUnread = true)
    {
        if (_fileSystem.FileExists(SqliteRendererState.PathIn(_layout.CodexHome)) || !_fileSystem.FileExists(SidebarPath)) return null;
        var original = _fileSystem.ReadAllBytes(SidebarPath);
        var updated = LocalSidebarTransfer.Prepare(original, previousAuth, targetAuth, _layout.CodexHome, transferUnread);
        if (updated is null) return null;
        _fileSystem.WriteAllBytesAtomic(Path.Combine(backup, "sidebar.dpapi"), _secretProtector.Protect(original));
        _fileSystem.WriteAllBytesAtomic(SidebarPath, updated);
        return original;
    }

    private SqliteRendererState.Change[]? TransferSqliteRenderer(byte[]? previousAuth, byte[] targetAuth, string backup,
        bool transferUnread = true)
    {
        if (!_fileSystem.FileExists(SqliteRendererState.PathIn(_layout.CodexHome))) return null;
        return new SqliteRendererState(_layout.CodexHome).Transfer(previousAuth, targetAuth, changes =>
            _fileSystem.WriteAllBytesAtomic(Path.Combine(backup, "renderer-state.dpapi"),
                _secretProtector.Protect(JsonSerializer.SerializeToUtf8Bytes(
                    changes.Select(change => new { change.Scope, change.Key, change.Original })))), transferUnread);
    }

    private async Task<bool> StopFailedLaunchAsync()
    {
        // Activation can leave a usable or suspended process behind even when
        // opening the window failed. Never replace its auth files underneath it.
        try
        {
            await _processService.ConfirmFailedLaunchStoppedAsync(TimeSpan.FromSeconds(12), CancellationToken.None);
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }
    }

    private static void TryRollback(string component, Action action, List<string> failures)
    {
        try { action(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { failures.Add(component); }
    }

    private void EnsureBaseRuntimeDirectories()
    {
        _fileSystem.CreateDirectory(_layout.ProfilesDirectory);
        _fileSystem.CreateDirectory(_layout.BackupsDirectory);
    }

    private void EnsureCodexHomeExists()
    {
        if (!_fileSystem.DirectoryExists(_layout.CodexHome))
        {
            throw new InvalidOperationException($"Папка Codex не найдена: {_layout.CodexHome}");
        }
    }

    private IReadOnlyList<ProfileDefinition> LoadProfileDefinitions()
    {
        EnsureBaseRuntimeDirectories();
        if (_profileStore is null)
        {
            return LoadLegacyProfileDefinitions();
        }

        if (!_profileStore.IsProfileSetInitialized(_layout))
            _profileStore.InitializeProfilesIfMissing(_layout, LoadLegacyProfileDefinitions());

        return NormalizeProfiles(_profileStore.LoadProfiles(_layout));
    }

    private IReadOnlyList<ProfileDefinition> LoadLegacyProfileDefinitions() =>
        ReadLegacyProfileDefinitions(ProfilesRegistryPath, _fileSystem.ReadAllText) ?? [];

    internal static IReadOnlyList<ProfileDefinition>? ReadLegacyProfileDefinitions(string path, Func<string, string> readText)
    {
        try
        {
            var registry = JsonSerializer.Deserialize<ProfileRegistry>(readText(path));
            if (registry?.Profiles is null)
                throw new InvalidDataException("В прежнем списке профилей отсутствует массив профилей.");
            return NormalizeProfiles(registry.Profiles);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        catch (JsonException ex)
        {
            throw new InvalidDataException("Не удалось прочитать прежний список профилей.", ex);
        }
    }

    private void SaveProfileDefinitions(IEnumerable<ProfileDefinition> profiles)
    {
        var normalized = NormalizeProfiles(profiles).ToArray();
        if (_profileStore is not null)
        {
            _profileStore.SaveProfiles(_layout, normalized);
            return;
        }

        _fileSystem.WriteAllTextAtomic(ProfilesRegistryPath, JsonSerializer.Serialize(new ProfileRegistry(normalized), JsonOptions));
    }

    private static List<ProfileDefinition> NormalizeProfiles(IEnumerable<ProfileDefinition> profiles)
    {
        var normalized = new List<ProfileDefinition>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var profile in profiles)
        {
            if (profile is null || string.IsNullOrWhiteSpace(profile.Name) || profile.DisplayName is null)
                throw new InvalidDataException("В списке профилей есть запись без идентификатора или названия.");

            try
            {
                PathSafety.EnsureSafeProfileName(profile.Name);
            }
            catch (InvalidOperationException ex)
            {
                throw new InvalidDataException("В списке профилей есть недопустимый идентификатор.", ex);
            }

            if (!names.Add(profile.Name))
                throw new InvalidDataException("В списке профилей есть повторяющийся идентификатор.");

            normalized.Add(profile with { DisplayName = CleanDisplayName(profile.DisplayName) });
        }

        return normalized;
    }

    private static ProfileDefinition EnsureKnownProfile(string profileName, IReadOnlyList<ProfileDefinition> profiles)
    {
        PathSafety.EnsureSafeProfileName(profileName);
        return profiles.FirstOrDefault(profile => string.Equals(profile.Name, profileName, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"Профиль «{profileName}» не найден. Добавьте его в настройках.");
    }

    private void WriteActiveProfile(string profileName)
    {
        var state = new ActiveProfileState(profileName, DateTimeOffset.UtcNow);
        _fileSystem.WriteAllTextAtomic(_layout.ActiveProfilePath, JsonSerializer.Serialize(state, JsonOptions));
    }

    private void RestoreAuth(byte[]? previousAuth)
    {
        if (previousAuth is null)
        {
            if (_fileSystem.FileExists(_layout.AuthJsonPath))
            {
                _fileSystem.DeleteFile(_layout.AuthJsonPath);
            }
        }
        else
        {
            _fileSystem.WriteAllBytesAtomic(_layout.AuthJsonPath, previousAuth);
        }
    }

    private void RestoreProfileMarker(byte[]? previousMarker)
    {
        if (previousMarker is null)
        {
            ClearActiveProfile();
        }
        else
        {
            _fileSystem.WriteAllBytesAtomic(_layout.ActiveProfilePath, previousMarker);
        }
    }

    private void ClearActiveProfile()
    {
        PathSafety.EnsurePathInside(_layout.ActiveProfilePath, _layout.ProfilesDirectory);
        _fileSystem.DeleteFile(_layout.ActiveProfilePath);
    }

    private string? ReadValidatedActiveProfile(out string? error)
    {
        error = null;
        if (!_fileSystem.FileExists(_layout.ActiveProfilePath))
        {
            return null;
        }

        ActiveProfileState? state;
        try
        {
            state = JsonSerializer.Deserialize<ActiveProfileState>(_fileSystem.ReadAllText(_layout.ActiveProfilePath));
        }
        catch
        {
            error = "Файл активного профиля повреждён. Сначала сохраните текущий вход в один из профилей.";
            return null;
        }

        var activeProfile = state?.ActiveProfile;
        if (string.IsNullOrWhiteSpace(activeProfile))
        {
            error = "В файле активного профиля нет имени. Сначала сохраните текущий вход в один из профилей.";
            return null;
        }

        try
        {
            var profile = EnsureKnownProfile(activeProfile, LoadProfileDefinitions());
            return profile.Name;
        }
        catch
        {
            error = "В файле активного профиля указано неизвестное имя. Сначала сохраните текущий вход в один из профилей.";
            return null;
        }
    }

    private static string CleanDisplayName(string displayName)
    {
        var repaired = TextEncodingRepair.Repair(displayName).Normalize(NormalizationForm.FormC);
        var clean = new string(repaired.Where(character => !char.IsControl(character)).ToArray()).Trim();
        if (clean.Length > 160)
        {
            clean = clean[..160];
            if (char.IsHighSurrogate(clean[^1]))
            {
                clean = clean[..^1];
            }
        }

        return string.IsNullOrWhiteSpace(clean) ? "Новый профиль" : clean;
    }

    private static string CreateUniqueProfileName(string displayName, IReadOnlyList<ProfileDefinition> profiles)
    {
        string candidate;
        do
        {
            candidate = "profile-" + Guid.NewGuid().ToString("N");
        }
        while (profiles.Any(profile => string.Equals(profile.Name, candidate, StringComparison.OrdinalIgnoreCase)));

        return candidate;
    }
}

