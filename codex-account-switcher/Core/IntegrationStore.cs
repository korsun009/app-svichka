using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CodexAccountSwitcher.Core;

// The host receives its own revocable switcher grant, never a ChatGPT session.
internal sealed class IntegrationStore(SqliteAppDatabase db, string directory)
{
    private static string Key(string target) => target is "paseo" or "pi"
        ? "integration.key." + target : throw new InvalidDataException("studio.invalid");

    private string? OwnedKey(string target, string path)
    {
        var current = db.GetSetting(Key(target));
        if (File.Exists(path))
        {
            using var data = JsonDocument.Parse(File.ReadAllBytes(path));
            if (string.IsNullOrEmpty(current) || !data.RootElement.TryGetProperty("keyId",out var id) ||
                id.GetString()!=current) throw new InvalidOperationException("studio.integrationConflict");
        }
        return string.IsNullOrEmpty(current) ? null : current;
    }

    internal void Connect(string target, bool configure, bool chat)
    {
        var setting = Key(target);
        var config = db.ApiConfiguration;
        if (!config.Enabled) throw new InvalidOperationException("studio.apiDisabled");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory,target+".json");
        var old = OwnedKey(target,path);
        var groups = new List<string>{"studio","limits"};
        if (configure) groups.Add("studioConfig");
        if (chat && target=="pi") groups.Add("pi");
        var issued = db.CreateApiKey("Svichka · " + (target=="pi"?"Pi":"Paseo"),"control",groups.ToArray());
        var temp = path+"."+Guid.NewGuid().ToString("N");
        try
        {
            var bytes = Encoding.UTF8.GetBytes(issued.Secret);
            byte[] encrypted;
            try { encrypted = ProtectedData.Protect(bytes,null,DataProtectionScope.CurrentUser); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
            File.WriteAllBytes(temp,JsonSerializer.SerializeToUtf8Bytes(new {
                keyId=issued.Id, protectedKey=encrypted, port=config.Port, language=db.GetSetting("language") ?? "ru",
                tools=true, configure, open=true, chat=target=="pi" && chat
            }));
            db.SetSetting(setting,issued.Id);
            File.Move(temp,path,overwrite:old!=null);
        }
        catch
        {
            db.DeleteApiKey(issued.Id);
            db.SetSetting(setting,old ?? "");
            throw;
        }
        finally { File.Delete(temp); }
        if (old!=null) db.DeleteApiKey(old);
    }

    internal void Disconnect(string target)
    {
        var setting = Key(target);
        var path = Path.Combine(directory,target+".json");
        var current = db.GetSetting(setting);
        if (!string.IsNullOrEmpty(current)) db.DeleteApiKey(current);
        if (OwnedKey(target,path)!=null) File.Delete(path);
        db.SetSetting(setting,"");
    }
}
