using System.Security.Cryptography;
using System.Text;
using CodexAccountSwitcher.Core;

namespace CodexAccountSwitcher.Tests;

public sealed class LocalUtilityTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("codex-utilities-").FullName;

    [Fact]
    public void HomeSelectorAcceptsTheCodexHomeOrItsParentAndRejectsAnUnrelatedFolder()
    {
        var home = Directory.CreateDirectory(Path.Combine(_root, ".codex")).FullName;
        var unrelated = Directory.CreateDirectory(Path.Combine(_root, "other")).FullName;

        Assert.Equal(home, CodexHomeLocator.NormalizeSelectedPath(_root));
        Assert.Equal(home, CodexHomeLocator.NormalizeSelectedPath(home));
        Assert.Null(CodexHomeLocator.NormalizeSelectedPath(" "));
        Assert.True(CodexHomeLocator.LooksLikeCodexHome(home));
        Assert.False(CodexHomeLocator.LooksLikeCodexHome(unrelated));

        File.WriteAllText(Path.Combine(unrelated, "config.toml"), "model = \"fixture\"");
        Assert.True(CodexHomeLocator.LooksLikeCodexHome(unrelated));
    }

    [Fact]
    public void InventoryReportsMetadataButExcludesSavedLoginsAndBackupContents()
    {
        const string fixture = "synthetic-auth-contents";
        var auth = Path.Combine(_root, "auth.json");
        var sessions = Directory.CreateDirectory(Path.Combine(_root, "sessions")).FullName;
        var layout = CodexHomeLayout.FromHome(_root);
        var profile = Directory.CreateDirectory(Path.Combine(layout.ProfilesDirectory, "fixture")).FullName;
        var backup = Directory.CreateDirectory(Path.Combine(layout.BackupsDirectory, "fixture")).FullName;
        File.WriteAllText(auth, fixture);
        File.WriteAllText(Path.Combine(sessions, "thread.jsonl"), "{}");
        File.WriteAllText(Path.Combine(profile, "auth.dpapi"), "protected");
        File.WriteAllText(Path.Combine(backup, "manifest.json"), "{}");

        var inventory = new RealFileSystem().EnumerateInventory(_root);
        var item = Assert.Single(inventory, file => file.RelativePath == "auth.json");

        Assert.Equal("account-specific-confirmed", item.Classification);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fixture))).ToLowerInvariant(), item.Sha256);
        Assert.Contains(inventory, file => file.RelativePath == Path.Combine("sessions", "thread.jsonl") &&
            file.Classification == "shared-default");
        Assert.DoesNotContain(inventory, file => file.RelativePath.StartsWith("_account_profiles", StringComparison.Ordinal));
        Assert.DoesNotContain(inventory, file => file.RelativePath.StartsWith("_account_switcher_backups", StringComparison.Ordinal));
    }

    [Fact]
    public void AtomicWriteKeepsPreviousFileAndDropsTemporaryDataWhenReplacementIsDenied()
    {
        var file = Path.Combine(_root, "shared.json");
        var files = new RealFileSystem();
        files.WriteAllTextAtomic(file, "{\"state\":\"original\"}");

        using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.ThrowsAny<IOException>(() => files.WriteAllTextAtomic(file, "{\"state\":\"next\"}"));
            Assert.Equal("{\"state\":\"original\"}", files.ReadAllText(file));
            Assert.Empty(Directory.EnumerateFiles(_root, "*.tmp-*"));
        }

        files.WriteAllTextAtomic(file, "{\"state\":\"тест\"}");
        Assert.Equal("{\"state\":\"тест\"}", files.ReadAllText(file));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
