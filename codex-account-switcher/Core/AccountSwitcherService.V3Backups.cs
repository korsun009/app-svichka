using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CodexAccountSwitcher.Core;

public sealed partial class AccountSwitcherService
{
    private static readonly Regex AuthBackupName = new(
        @"\Apre-switch-[0-9]{8}-[0-9]{6}(?:-[0-9]{3})?(?:-[0-9a-f]{32})?\z",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    public Task<string> CreateAccountFileBackupAsync(CancellationToken cancellationToken) =>
        CreateAccountFileBackupAsync(cancellationToken, AuthBackupKind.Manual);

    internal Task<string> CreateAccountFileBackupAsync(CancellationToken cancellationToken, AuthBackupKind kind)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureBaseRuntimeDirectories();
        if (kind == AuthBackupKind.Manual && HasPendingProfileLogin())
            throw new InvalidOperationException("Заверши или отмени текущий вход перед созданием копии.");
        var createdUtc = DateTimeOffset.UtcNow;
        var backupName = $"pre-switch-{createdUtc.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture)}-{Guid.NewGuid():N}";
        if (!TryGetAuthBackupPath(backupName, out var backupDirectory))
            throw new IOException("Папка резервных копий недоступна.");

        _fileSystem.CreateDirectory(backupDirectory);
        byte[]? auth = null;
        try
        {
            auth = ReadOptionalFile(_layout.AuthJsonPath);
            if (auth is not null)
            {
                AuthDocumentValidator.Validate(auth);
                _fileSystem.WriteAllBytesAtomic(Path.Combine(backupDirectory, "auth.dpapi"), _secretProtector.Protect(auth));
            }

            var manifest = new
            {
                createdUtc,
                kind = kind == AuthBackupKind.Manual ? "manual" : "automatic",
                files = auth is null ? [] : new[]
                {
                    new { relativePath = "auth.dpapi", plaintextSha256 = Convert.ToHexString(SHA256.HashData(auth)) }
                }
            };
            _fileSystem.WriteAllTextAtomic(Path.Combine(backupDirectory, "manifest.json"), JsonSerializer.Serialize(manifest, JsonOptions));
            if (auth is not null)
            {
                var verified = ReadVerifiedBackupAuth(backupDirectory);
                CryptographicOperations.ZeroMemory(verified);
            }
            return Task.FromResult(backupDirectory);
        }
        catch
        {
            DeleteAuthBackupDirectory(backupDirectory);
            throw;
        }
        finally
        {
            if (auth is not null) CryptographicOperations.ZeroMemory(auth);
        }
    }

    public IReadOnlyList<AuthBackupInfo> ListAuthBackups() => EnumerateAuthBackups(verify: true);

    public bool DeleteAuthBackup(string backupName)
    {
        if (!TryGetAuthBackupPath(backupName, out var path))
            throw new InvalidOperationException("Недопустимое имя или расположение резервной копии.");

        EnsureBaseRuntimeDirectories();
        using var heldLock = TryLockProfileChangeCore(allowPendingLogin: true)
            ?? throw new InvalidOperationException("transfer.busy");
        if (string.Equals(ReadPendingLogin()?.BackupName, backupName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Эта копия нужна для отмены текущего входа.");

        return DeleteAuthBackupDirectory(path);
    }

    internal int PruneAuthBackups(DateTimeOffset thresholdUtc, bool includeManual)
    {
        if (!_fileSystem.DirectoryExists(_layout.BackupsDirectory)) return 0;
        using var heldLock = TryLockProfileChangeCore(allowPendingLogin: true);
        if (heldLock is null) return 0;
        var pendingBackup = ReadPendingLogin()?.BackupName;
        var deleted = 0;
        foreach (var backup in EnumerateAuthBackups(verify: false))
        {
            if (backup.CreatedUtc >= thresholdUtc ||
                string.Equals(pendingBackup, backup.Name, StringComparison.OrdinalIgnoreCase) ||
                (backup.Kind != AuthBackupKind.Automatic && !(includeManual && backup.Kind == AuthBackupKind.Manual)))
                continue;
            try
            {
                if (DeleteAuthBackupDirectory(backup.Path)) deleted++;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return deleted;
    }

    private IReadOnlyList<AuthBackupInfo> EnumerateAuthBackups(bool verify)
    {
        if (IsReparsePoint(_layout.BackupsDirectory)) return [];
        var result = new List<AuthBackupInfo>();
        foreach (var directory in _fileSystem.EnumerateBackupDirectories(_layout.BackupsDirectory))
        {
            var name = Path.GetFileName(directory);
            if (!TryGetAuthBackupPath(name, out var path)) continue;
            var manifestPath = Path.Combine(path, "manifest.json");
            var createdUtc = new DateTimeOffset(Directory.GetCreationTimeUtc(path), TimeSpan.Zero);
            var kind = AuthBackupKind.Legacy;
            try
            {
                if (!IsReparsePoint(manifestPath) && _fileSystem.FileExists(manifestPath))
                {
                    using var manifest = JsonDocument.Parse(_fileSystem.ReadAllText(manifestPath));
                    var root = manifest.RootElement;
                    if (root.TryGetProperty("createdUtc", out var created) &&
                        created.ValueKind == JsonValueKind.String && created.TryGetDateTimeOffset(out var parsed))
                    {
                        createdUtc = parsed;
                        if (root.TryGetProperty("kind", out var value) && value.ValueKind == JsonValueKind.String)
                        {
                            kind = value.GetString() switch
                            {
                                "manual" => AuthBackupKind.Manual,
                                "automatic" => AuthBackupKind.Automatic,
                                _ => AuthBackupKind.Legacy
                            };
                        }
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { }
            result.Add(new AuthBackupInfo(name, path, createdUtc, kind, verify && VerifyAuthBackup(path)));
        }
        return result.OrderByDescending(backup => backup.CreatedUtc).ToArray();
    }

    private bool TryGetAuthBackupPath(string name, out string path)
    {
        path = "";
        if (!AuthBackupName.IsMatch(name) || IsReparsePoint(_layout.BackupsDirectory)) return false;
        path = Path.Combine(_layout.BackupsDirectory, name);
        return !IsReparsePoint(path);
    }

    private bool DeleteAuthBackupDirectory(string path)
    {
        if (!TryGetAuthBackupPath(Path.GetFileName(path), out var expectedPath) ||
            !string.Equals(path, expectedPath, StringComparison.OrdinalIgnoreCase) || !_fileSystem.DirectoryExists(path))
            return false;

        var children = Directory.GetFileSystemEntries(path);
        if (children.Any(child => IsReparsePoint(child) || Directory.Exists(child))) return false;
        foreach (var child in children) _fileSystem.DeleteFile(child);
        _fileSystem.DeleteDirectory(path, recursive: false);
        return true;
    }

    private byte[] ReadVerifiedBackupAuth(string backupDirectory)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(backupDirectory));
        if (!TryGetAuthBackupPath(Path.GetFileName(full), out var expected) ||
            !string.Equals(full, expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Недопустимое расположение резервной копии.");

        var manifestPath = Path.Combine(full, "manifest.json");
        if (IsReparsePoint(manifestPath)) throw new InvalidDataException("Недопустимый файл резервной копии.");
        using var manifest = JsonDocument.Parse(_fileSystem.ReadAllText(manifestPath));
        var entries = manifest.RootElement.GetProperty("files").EnumerateArray();
        foreach (var entry in entries)
        {
            var file = entry.GetProperty("relativePath").GetString();
            if (file is not ("auth.dpapi" or "auth.json")) continue;
            var hash = entry.TryGetProperty("plaintextSha256", out var stored)
                ? stored.GetString()
                : file == "auth.json" && entry.TryGetProperty("sha256", out stored) ? stored.GetString() : null;
            var path = Path.Combine(full, file);
            if (string.IsNullOrEmpty(hash) || IsReparsePoint(path)) break;

            var bytes = _fileSystem.ReadAllBytes(path);
            var auth = file == "auth.dpapi" ? _secretProtector.Unprotect(bytes) : bytes;
            try
            {
                AuthDocumentValidator.Validate(auth);
                if (string.Equals(hash, Convert.ToHexString(SHA256.HashData(auth)), StringComparison.OrdinalIgnoreCase))
                    return auth;
            }
            catch
            {
                CryptographicOperations.ZeroMemory(auth);
                throw;
            }
            CryptographicOperations.ZeroMemory(auth);
            break;
        }
        throw new InvalidDataException("Резервная копия входа не прошла проверку.");
    }

    private static bool IsReparsePoint(string path)
    {
        try { return File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint); }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }
}
