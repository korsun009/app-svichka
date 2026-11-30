using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CodexAccountSwitcher.Core;

public sealed partial class AccountSwitcherService
{
    private static readonly Regex ProfileIconKey = new(
        @"\Alucide:[a-z0-9]+(?:-[a-z0-9]+)*\z", RegexOptions.CultureInvariant);

    private string PendingProfileLoginPath => Path.Combine(_layout.ProfilesDirectory, "login.pending.dpapi");

    public AccountProfile UpdateProfile(string profileName, string displayName, string? icon)
    {
        EnsureBaseRuntimeDirectories();
        using var heldLock = TryLockProfileChange() ?? throw new InvalidOperationException("transfer.busy");
        var profiles = LoadTransferProfiles();
        var original = EnsureKnownProfile(profileName, profiles);
        var updated = original with { DisplayName = CleanDisplayName(displayName), Icon = NormalizeProfileIcon(icon) };
        SaveProfileDefinitions(profiles.Select(profile => profile.Name == updated.Name ? updated : profile));
        return DescribeProfile(updated);
    }

    public SwitchResult CreateProfileFromCurrentLogin(string displayName, string? icon)
    {
        EnsureBaseRuntimeDirectories();
        using var heldLock = TryLockProfileChange();
        if (heldLock is null) return ProfileBusy;

        var profiles = LoadTransferProfiles();
        var cleanName = CleanDisplayName(displayName);
        var profile = new ProfileDefinition(CreateUniqueProfileName(cleanName, profiles), cleanName)
        {
            Icon = NormalizeProfileIcon(icon)
        };
        var auth = ReadOptionalFile(_layout.AuthJsonPath);
        var published = false;
        try
        {
            if (auth is null || !ProfileAuthentication.CanOpen(auth))
                return new SwitchResult(false, ReadActiveProfile(), "В Codex нет рабочего входа для сохранения.", null);
            _credentialStore.Write(profile.Name, auth);
            SaveProfileDefinitions(profiles.Append(profile));
            published = true;
            WriteActiveProfile(profile.Name);
            return new SwitchResult(true, profile.Name, "Текущий вход сохранён в профиль.", null);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
            CryptographicException or Microsoft.Data.Sqlite.SqliteException)
        {
            // Only discard the newly written credential after its profile definition was removed.
            try
            {
                if (published) SaveProfileDefinitions(profiles);
                _fileSystem.DeleteFile(_layout.ProfileEncryptedAuthPath(profile.Name));
            }
            catch (Exception rollbackError) when (rollbackError is IOException or UnauthorizedAccessException or
                Microsoft.Data.Sqlite.SqliteException) { }
            return new SwitchResult(false, ReadActiveProfile(), "Не удалось сохранить текущий вход.", null);
        }
        finally
        {
            if (auth is not null) CryptographicOperations.ZeroMemory(auth);
        }
    }

    public bool HasPendingProfileLogin() => _fileSystem.FileExists(PendingProfileLoginPath);

    public async Task<SwitchResult> BeginProfileLoginAsync(
        string? profileName, string? displayName, string? icon, CancellationToken cancellationToken)
    {
        EnsureBaseRuntimeDirectories();
        using var heldLock = TryLockProfileChange();
        if (heldLock is null) return ProfileBusy;
        EnsureCodexHomeExists();
        var profiles = LoadTransferProfiles();
        ProfileDefinition? existing = profileName is null ? null : EnsureKnownProfile(profileName, profiles);
        var target = existing ?? new ProfileDefinition(
            CreateUniqueProfileName(displayName ?? "", profiles), CleanDisplayName(displayName ?? ""))
        {
            Icon = NormalizeProfileIcon(icon)
        };
        var previousProfile = ReadValidatedActiveProfile(out var activeProfileError);
        if (activeProfileError is not null)
            return new SwitchResult(false, null, activeProfileError, null);

        var wasRunning = _processService.FindRunningCodexProcesses().Count > 0;
        var stopped = false;
        string? backup = null;
        PendingProfileLogin? pending = null;
        byte[]? previousAuth = null;
        try
        {
            await _processService.StopCodexAsync(TimeSpan.FromSeconds(12), cancellationToken);
            stopped = true;
            backup = await CreateAccountFileBackupAsync(cancellationToken, AuthBackupKind.Automatic);
            if (_fileSystem.FileExists(_layout.AuthJsonPath)) previousAuth = ReadVerifiedBackupAuth(backup);
            if (previousProfile is not null && previousAuth is not null && ProfileAuthentication.CanOpen(previousAuth))
                _credentialStore.Write(previousProfile, previousAuth);

            var journal = new PendingProfileLogin(target, existing, Path.GetFileName(backup), previousAuth is not null,
                ReadOptionalFile(_layout.ActiveProfilePath), wasRunning, null);
            SavePendingLogin(journal);
            pending = journal;
            RestoreAuth(null);
            if (ReadOptionalFile(_layout.AuthJsonPath) is { } remaining)
            {
                CryptographicOperations.ZeroMemory(remaining);
                throw new IOException("Не удалось открыть Codex без прежнего входа.");
            }
            ClearActiveProfile();
            await _processService.LaunchFreshCodexAsync(cancellationToken);
            return new SwitchResult(true, null, "Codex открыт для входа. Войди в нужный аккаунт и подтверди вход.", backup);
        }
        catch (CodexUnverifiedWindowException ex)
        {
            return new SwitchResult(false, ReadActiveProfile(), ex.Message, backup);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (pending is not null)
            {
                try { await RollBackPendingLoginAsync(pending, CancellationToken.None, failedLaunch: true); }
                catch (Exception error) when (error is not OutOfMemoryException) { }
            }
            else if (stopped && wasRunning)
            {
                try { await _processService.LaunchFreshCodexAsync(CancellationToken.None); }
                catch (Exception error) when (error is not OutOfMemoryException) { }
            }

            var message = HasPendingProfileLogin()
                ? "Не удалось открыть окно входа. Отмени вход, чтобы восстановить предыдущий аккаунт."
                : "Не удалось открыть окно входа. Предыдущий вход сохранён.";
            return new SwitchResult(false, ReadActiveProfile(), message, backup);
        }
        finally
        {
            if (previousAuth is not null) CryptographicOperations.ZeroMemory(previousAuth);
        }
    }

    public Task<SwitchResult> FinishProfileLoginAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureBaseRuntimeDirectories();
        using var heldLock = TryLockProfileChangeCore(allowPendingLogin: true);
        if (heldLock is null) return Task.FromResult(ProfileBusy);
        var pending = ReadPendingLogin();
        if (pending is null) return Task.FromResult(NoPendingLogin);
        byte[]? auth = null;
        try
        {
            auth = ReadOptionalFile(_layout.AuthJsonPath);
            if (auth is null || !ProfileAuthentication.CanOpen(auth) || IsPreviousLogin(auth, pending))
                return Task.FromResult(new SwitchResult(false, null,
                    "В auth.json ещё нет рабочего входа. Заверши вход в Codex и попробуй снова.", null));

            if (pending.Commit is null)
            {
                var commit = new ProfileLoginCommit(_fileSystem.DirectoryExists(_layout.ProfileDirectory(pending.Target.Name)),
                    ReadOptionalFile(_layout.ProfileEncryptedAuthPath(pending.Target.Name)));
                pending = pending with { Commit = commit };
                SavePendingLogin(pending);
            }

            var profiles = LoadTransferProfiles().ToList();
            var index = profiles.FindIndex(profile => profile.Name == pending.Target.Name);
            if (index < 0) profiles.Add(pending.Target);
            else profiles[index] = pending.Target;

            _credentialStore.Write(pending.Target.Name, auth);
            WriteActiveProfile(pending.Target.Name);
            SaveProfileDefinitions(profiles);
            _fileSystem.DeleteFile(PendingProfileLoginPath);
            return Task.FromResult(new SwitchResult(true, pending.Target.Name, "Вход сохранён.", null));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (pending.Commit is not null)
            {
                try
                {
                    RestorePendingProfile(pending);
                    ClearActiveProfile();
                    SavePendingLogin(pending with { Commit = null });
                }
                catch (Exception error) when (error is not OutOfMemoryException) { }
            }
            return Task.FromResult(new SwitchResult(false, ReadActiveProfile(),
                "Не удалось сохранить вход. Можно повторить сохранение или отменить вход.", null));
        }
        finally
        {
            if (auth is not null) CryptographicOperations.ZeroMemory(auth);
        }
    }

    public async Task<SwitchResult> CancelProfileLoginAsync(CancellationToken cancellationToken)
    {
        EnsureBaseRuntimeDirectories();
        using var heldLock = TryLockProfileChangeCore(allowPendingLogin: true);
        if (heldLock is null) return ProfileBusy;
        var pending = ReadPendingLogin();
        if (pending is null) return NoPendingLogin;
        try
        {
            await RollBackPendingLoginAsync(pending, cancellationToken);
            return new SwitchResult(true, ReadActiveProfile(), "Вход отменён. Предыдущий вход восстановлен.", null);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var message = HasPendingProfileLogin()
                ? "Не удалось восстановить предыдущий вход. Резервная копия сохранена, можно повторить отмену."
                : "Предыдущий вход восстановлен. Открой Codex вручную.";
            return new SwitchResult(false, ReadActiveProfile(), message, null);
        }
    }

    private AccountProfile DescribeProfile(ProfileDefinition profile)
    {
        var configured = _credentialStore.HasCredentials(profile.Name);
        var readiness = configured ? GetCredentialReadiness(profile.Name) : ProfileReadiness.Unconfigured;
        return new AccountProfile(profile.Name, profile.DisplayName, _layout.ProfileDirectory(profile.Name), configured)
        {
            Icon = profile.Icon,
            Readiness = readiness
        };
    }

    private ProfileReadiness GetCredentialReadiness(string name)
    {
        byte[]? bytes = null;
        try
        {
            bytes = _credentialStore.ReadSnapshot(name);
            return ProfileAuthentication.CanOpen(bytes) ? ProfileReadiness.Ready : ProfileReadiness.Problem;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return ProfileReadiness.Problem;
        }
        finally
        {
            if (bytes is not null) CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private FileStream? TryLockProfileChangeCore(bool allowPendingLogin)
    {
        FileStream heldLock;
        try
        {
            // GUI, workers and API run in separate processes for the same Codex Home.
            heldLock = new FileStream(Path.Combine(_layout.ProfilesDirectory, "switch.lock"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33) { return null; }

        if (allowPendingLogin || !HasPendingProfileLogin()) return heldLock;
        heldLock.Dispose();
        return null;
    }

    private async Task RollBackPendingLoginAsync(PendingProfileLogin pending, CancellationToken cancellationToken, bool failedLaunch = false)
    {
        if (!TryGetAuthBackupPath(pending.BackupName, out var backup))
            throw new InvalidDataException("Недопустимое расположение резервной копии входа.");
        var previousAuth = pending.HadPreviousAuth ? ReadVerifiedBackupAuth(backup) : null;
        try
        {
            if (failedLaunch) await _processService.ConfirmFailedLaunchStoppedAsync(TimeSpan.FromSeconds(12), cancellationToken);
            else await _processService.StopCodexAsync(TimeSpan.FromSeconds(12), cancellationToken);
            RestoreAuth(previousAuth);
            var restored = ReadOptionalFile(_layout.AuthJsonPath);
            try
            {
                if ((previousAuth is null) != (restored is null) ||
                    (previousAuth is not null && !CryptographicOperations.FixedTimeEquals(previousAuth, restored)))
                    throw new InvalidDataException("Проверка восстановленного входа не пройдена.");
            }
            finally
            {
                if (restored is not null) CryptographicOperations.ZeroMemory(restored);
            }
            RestoreProfileMarker(pending.PreviousMarker);
            if (pending.Commit is not null) RestorePendingProfile(pending);
            _fileSystem.DeleteFile(PendingProfileLoginPath);
            if (pending.WasRunning) await _processService.LaunchFreshCodexAsync(CancellationToken.None);
        }
        finally
        {
            if (previousAuth is not null) CryptographicOperations.ZeroMemory(previousAuth);
        }
    }

    private void RestorePendingProfile(PendingProfileLogin pending)
    {
        var commit = pending.Commit!;
        var name = pending.Target.Name;
        var encryptedPath = _layout.ProfileEncryptedAuthPath(name);
        if (commit.PreviousEncryptedAuth is not null)
            _fileSystem.WriteAllBytesAtomic(encryptedPath, commit.PreviousEncryptedAuth);
        else
            _fileSystem.DeleteFile(encryptedPath);

        var profiles = LoadTransferProfiles().ToList();
        var index = profiles.FindIndex(profile => profile.Name == name);
        if (pending.PreviousTarget is not null)
        {
            if (index < 0) profiles.Add(pending.PreviousTarget);
            else profiles[index] = pending.PreviousTarget;
        }
        else if (index >= 0)
        {
            profiles.RemoveAt(index);
        }
        SaveProfileDefinitions(profiles);
        if (!commit.HadTargetDirectory)
        {
            try { _fileSystem.DeleteDirectory(_layout.ProfileDirectory(name), recursive: false); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private PendingProfileLogin? ReadPendingLogin()
    {
        if (!HasPendingProfileLogin()) return null;
        if (IsReparsePoint(PendingProfileLoginPath)) throw new InvalidDataException("Недопустимый журнал входа.");
        var plaintext = _secretProtector.Unprotect(_fileSystem.ReadAllBytes(PendingProfileLoginPath));
        try
        {
            var pending = JsonSerializer.Deserialize<PendingProfileLogin>(plaintext)
                ?? throw new InvalidDataException("Не удалось прочитать журнал входа.");
            PathSafety.EnsureSafeProfileName(pending.Target.Name);
            if (!TryGetAuthBackupPath(pending.BackupName, out _))
                throw new InvalidDataException("Журнал входа содержит неверную ссылку на копию.");
            return pending;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private void SavePendingLogin(PendingProfileLogin pending)
    {
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(pending);
        try { _fileSystem.WriteAllBytesAtomic(PendingProfileLoginPath, _secretProtector.Protect(plaintext)); }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    private bool IsPreviousLogin(byte[] auth, PendingProfileLogin pending)
    {
        if (!pending.HadPreviousAuth) return false;
        if (!TryGetAuthBackupPath(pending.BackupName, out var path))
            throw new InvalidDataException("Недопустимое расположение резервной копии входа.");
        var previousAuth = ReadVerifiedBackupAuth(path);
        try { return CryptographicOperations.FixedTimeEquals(auth, previousAuth); }
        finally { CryptographicOperations.ZeroMemory(previousAuth); }
    }

    private byte[]? ReadOptionalFile(string path)
    {
        try { return _fileSystem.ReadAllBytes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static string? NormalizeProfileIcon(string? value)
    {
        if (string.IsNullOrEmpty(value)) return null;
        if (value.Length <= 64)
        {
            if (ProfileIconKey.IsMatch(value)) return value;
            if (value.StartsWith("emoji:", StringComparison.Ordinal))
            {
                var emoji = value[6..];
                if (emoji.Any(character => character > 127) && !emoji.Any(character => char.IsControl(character) || char.IsWhiteSpace(character))
                    && StringInfo.ParseCombiningCharacters(emoji).Length == 1)
                    return value;
            }
        }
        throw new InvalidDataException("Недопустимая иконка профиля.");
    }

    private static SwitchResult NoPendingLogin => new(false, null, "Нет незавершённого входа.", null);

    private sealed record PendingProfileLogin(ProfileDefinition Target, ProfileDefinition? PreviousTarget, string BackupName,
        bool HadPreviousAuth, byte[]? PreviousMarker, bool WasRunning, ProfileLoginCommit? Commit);

    private sealed record ProfileLoginCommit(bool HadTargetDirectory, byte[]? PreviousEncryptedAuth);
}
