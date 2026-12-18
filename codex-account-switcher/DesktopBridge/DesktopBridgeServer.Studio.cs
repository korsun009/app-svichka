using CodexAccountSwitcher.Core;
using CodexAccountSwitcher.Remote;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CodexAccountSwitcher.DesktopBridge;

public sealed partial class DesktopBridgeServer
{
    private bool TakeStudioOpen()
    {
        if (!long.TryParse(_database.GetSetting("studioOpen"), out var stamp)) return false;
        _database.SetSetting("studioOpen", "");
        return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - stamp is >= 0 and < 15000;
    }

    private static string SelectionKey(CodexHomeLayout layout) =>
        "studio.selection:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(layout.CodexHome.ToUpperInvariant())));

    private object GetStudio(CodexHomeLayout layout, AccountSwitcherService service)
    {
        var statuses = service.ListProfiles().ToDictionary(p => p.Name, p => p.Readiness == ProfileReadiness.Ready);
        var profiles = _database.LoadProfiles(layout).Select(p => new
        {
            p.Name, p.DisplayName, ready = statuses.GetValueOrDefault(p.Name),
            p.Tools.Image, p.Tools.Audio, p.Tools.Search, p.Tools.Model,
            // A global model cache does not prove availability on an inactive account.
            chatModels = Array.Empty<string>()
        }).ToArray();
        var selection = JsonSerializer.Deserialize<StudioSelection>(_database.GetSetting(SelectionKey(layout)) ?? "{}",
            ApiCatalog.Json) ?? new();
        return new { profiles, models = StudioTools.Models, selection = new StudioSelection(
            profiles.Any(p => p.Name == selection.Search && p.Search) ? selection.Search : "",
            profiles.Any(p => p.Name == selection.Image && p.Image) ? selection.Image : "",
            profiles.Any(p => p.Name == selection.Audio && p.Audio) ? selection.Audio : "") };
    }

    private async Task<bool> ConfigureStudioAsync(CodexHomeLayout layout, AccountSwitcherService service,
        JsonElement? payload, CancellationToken token, Func<bool>? authorize)
    {
        var args = ApiCatalog.Actions.Single(a => a.Id == "studio.configure").Validate(payload);
        await using var gate = await ApplicationOperationGate.AcquireAsync(_database,token);
        if (authorize is not null && !authorize()) throw new ManagedApiAuthorizationException();
        if (service.HasPendingProfileLogin()) throw new InvalidOperationException("studio.busy");
        if (args.TryGetProperty("selection",out var selected))
        {
            if (args.EnumerateObject().Count()!=1 || selected.EnumerateObject().Count()!=3)
                throw new InvalidDataException("studio.invalid");
            var profiles = _database.LoadProfiles(layout);
            string Check(string kind)
            {
                if (!selected.TryGetProperty(kind,out var value) || value.ValueKind != JsonValueKind.String)
                    throw new InvalidDataException("studio.invalid");
                var name = value.GetString()!;
                if (name != "" && !profiles.Any(p => p.Name == name && p.Tools.Allows(kind)))
                    throw new InvalidDataException("studio.invalid");
                return name;
            }
            var selection = new StudioSelection(Check("search"),Check("image"),Check("audio"));
            _database.SetSetting(SelectionKey(layout), JsonSerializer.Serialize(selection,ApiCatalog.Json));
        }
        else
        {
            service.UpdateTools(RequiredString(args,"name"), new StudioTools(RequiredBoolean(args,"search"),
                RequiredBoolean(args,"image"),RequiredBoolean(args,"audio"),RequiredString(args,"model")));
        }
        return true;
    }

    private CodexUsageService.AuthReadResult ReadStudioAuth(CodexHomeLayout layout, AccountSwitcherService service,
        string name, string? kind)
    {
        var profile = _database.LoadProfiles(layout).SingleOrDefault(p => p.Name == name);
        if (profile == null || kind != null && !profile.Tools.Allows(kind)) throw new InvalidOperationException("studio.disabled");
        if (service.HasPendingProfileLogin()) throw new InvalidOperationException("studio.busy");
        try
        {
            var bytes = service.ReadActiveProfile() == name && _fileSystem.FileExists(layout.AuthJsonPath)
                ? _fileSystem.ReadAllBytes(layout.AuthJsonPath)
                : new ProfileCredentialStore(layout,_fileSystem).ReadSnapshot(name);
            try
            {
                var auth = CodexUsageService.ReadAuth(bytes);
                return auth.Success ? auth : throw new InvalidOperationException("studio.login");
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        catch (Exception ex) when (ex is IOException or CryptographicException or UnauthorizedAccessException)
        { throw new InvalidOperationException("studio.login"); }
    }

    private async Task<StudioResult> RunStudioAsync(CodexHomeLayout layout, AccountSwitcherService service,
        JsonElement? payload, CancellationToken token, Func<bool>? authorize)
    {
        try
        {
            var args = ApiCatalog.Actions.Single(a => a.Id == "studio.run").Validate(payload);
            var name = RequiredString(args,"name");
            var kind = RequiredString(args,"kind");
            CodexUsageService.AuthReadResult auth;
            string model;
            await using (await ApplicationOperationGate.AcquireAsync(_database,token))
            {
                if (authorize is not null && !authorize()) throw new ManagedApiAuthorizationException();
                auth = ReadStudioAuth(layout,service,name,kind);
                model = OptionalString(args,"model") ?? _database.LoadProfiles(layout).Single(p => p.Name==name).Tools.Model;
            }
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(240));
            using var client = _httpClientFactory();
            client.Timeout = Timeout.InfiniteTimeSpan;
            return await StudioTransport.ExecuteAsync(client,auth,kind,OptionalString(args,"prompt"),model,
                OptionalString(args,"file"),OptionalString(args,"mime"),timeout.Token);
        }
        catch (Exception ex) when (!ex.Message.StartsWith("studio.",StringComparison.Ordinal) && ex is not (OutOfMemoryException or ManagedApiAuthorizationException))
        { throw new InvalidOperationException("studio.failed"); }
    }

    // The automation worker already holds the account gate for the selected home.
    internal async Task SendGreetingAsync(string name, CancellationToken token)
    {
        var layout = ResolveLayout() ?? throw new InvalidOperationException("studio.login");
        var auth = ReadStudioAuth(layout,new AccountSwitcherService(layout,_fileSystem,_processService,_database),name,null);
        using var client = _httpClientFactory();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        await StudioTransport.ExecuteAsync(client,auth,"greeting","Привет","",null,null,timeout.Token);
    }

    internal async Task StreamPiAsync(string name, JsonElement args, System.Net.HttpListenerResponse output,
        Func<bool> authorize, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        var layout = ResolveLayout() ?? throw new InvalidOperationException();
        CodexUsageService.AuthReadResult auth;
        await using (await ApplicationOperationGate.AcquireAsync(_database,timeout.Token))
        {
            if (!authorize()) throw new UnauthorizedAccessException();
            auth = ReadStudioAuth(layout,new AccountSwitcherService(layout,_fileSystem,_processService,_database),name,null);
        }
        using var request = StudioTransport.PiRequest(auth,args);
        using var client = _httpClientFactory();
        client.Timeout = Timeout.InfiniteTimeSpan;
        using var response = await client.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,timeout.Token);
        StudioTransport.EnsureSuccess(response);
        if (response.Content.Headers.ContentType?.MediaType != "text/event-stream")
            throw new InvalidOperationException();
        output.ContentType = "text/event-stream";
        output.Headers["Cache-Control"] = "no-store";
        output.SendChunked = true;
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        var buffer = new byte[16384];
        while (await stream.ReadAsync(buffer,timeout.Token) is var length && length > 0)
        {
            if (!authorize()) { output.Abort(); return; }
            await output.OutputStream.WriteAsync(buffer.AsMemory(0,length),timeout.Token);
        }
    }
}
