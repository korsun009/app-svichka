using System.Text.Json;
using CodexAccountSwitcher.Core;
using CodexAccountSwitcher.DesktopBridge;

namespace CodexAccountSwitcher.Remote;

internal sealed record ApiGrant(string Access, string[] Groups, bool Legacy = false, bool Integration = false)
{
    internal bool Allows(ApiAction action) => Groups.Contains(action.Group, StringComparer.Ordinal) &&
        (!Integration || action.Group != "limits" || action.Id == "limits.list") &&
        (!action.Write || Access == "control") && (!Legacy || ApiCatalog.LegacyActions.Contains(action.Id));
}

internal sealed record ApiAction(string Id, string Group, string Command, string Route, bool Write, Dictionary<string,string> Args)
{
    internal JsonElement Validate(JsonElement? input)
    {
        if (input is null) input = JsonSerializer.SerializeToElement(new {});
        if (input.Value.ValueKind != JsonValueKind.Object) throw new InvalidDataException();
        var seen = new HashSet<string>();
        foreach (var prop in input.Value.EnumerateObject())
        {
            if (!seen.Add(prop.Name) || !Args.TryGetValue(prop.Name, out var type)) throw new InvalidDataException();
            var value = prop.Value;
            var text = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            var valid = type switch
            {
                "threshold" => value.ValueKind == JsonValueKind.Null || value.ValueKind == JsonValueKind.Number &&
                    value.TryGetInt32(out var n) && n is >= 0 and <= 99,
                "ids" => value.ValueKind == JsonValueKind.Array && value.GetArrayLength() <= 100 &&
                    value.EnumerateArray().All(item => item.ValueKind == JsonValueKind.String &&
                        item.GetString() is { Length: > 0 and <= 200 } id && id.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && id is not ("." or "..")) &&
                    value.EnumerateArray().Select(i => i.GetString()).Distinct(StringComparer.OrdinalIgnoreCase).Count() == value.GetArrayLength(),
                "tool" => text is "search" or "image" or "audio",
                "model?" => StudioTools.Models.Contains(text),
                "prompt?" => text is { Length: > 0 and <= 16000 },
                "mime?" => text is { Length: > 0 and <= 64 },
                "media?" => text is { Length: > 0 and <= 11184812 },
                "selection?" => value.ValueKind == JsonValueKind.Object,
                "boolean?" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                "id" or "id?" => text is { Length: > 0 and <= 200 } && !text.Any(char.IsControl) &&
                    text.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && text is not ("." or ".."),
                "text" => text is { Length: > 0 and <= 80 } && !string.IsNullOrWhiteSpace(text) && !text.Any(char.IsControl),
                "icon?" => text is { Length: > 0 and <= 32 } && !text.Any(char.IsControl),
                "theme" => text is "light" or "dark" or "system",
                "language" => text is "ru" or "en" or "zh",
                "zone" => text is { Length: > 0 and <= 128 } && !text.Any(char.IsControl),
                "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                "seconds" => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var seconds) && seconds is >= 1 and <= 600,
                _ => false
            };
            if (!valid) throw new InvalidDataException();
        }
        if (Args.Any(pair => !pair.Value.EndsWith('?') && !seen.Contains(pair.Key))) throw new InvalidDataException();
        return input.Value;
    }
}

internal static class ApiCatalog
{
    internal static readonly string[] LegacyGroups = ["runtime","profiles","limits"];
    internal static readonly string[] LegacyActions = ["runtime.status","runtime.open","profiles.list","profiles.switch","limits.list"];
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    internal static readonly ApiAction[] Actions = Load();
    private static ApiAction[] Load()
    {
        using var resource = typeof(ApiCatalog).Assembly.GetManifestResourceStream("svichka-actions.json")!;
        return JsonSerializer.Deserialize<ApiAction[]>(resource, Json)!;
    }
    internal static string[] ValidateGroups(string[] groups)
    {
        if (groups.Length == 0 || groups.Length > Actions.Length || groups.Any(g => !Actions.Any(a => a.Group == g)))
            throw new ArgumentException("api.invalidGroups");
        return groups.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
    }
    internal static async Task<JsonElement> ExecuteAsync(DesktopBridgeServer bridge, ApiAction action, JsonElement? args,
        Func<bool> authorize, CancellationToken token)
    {
        var payload = action.Validate(args);
        var response = await bridge.HandleCommandAsync(new("scoped-api", action.Command, payload), token, authorize);
        if (!response.Ok || response.Data is SwitchResult { Success: false })
        {
            if (response.Error == "managed_api_unauthorized") throw new UnauthorizedAccessException();
            if (action.Id == "studio.run" && response.Error is "studio.quota" or "studio.login" or "studio.disabled" or "studio.size")
                throw new InvalidOperationException(response.Error);
            throw new InvalidOperationException("operation_failed");
        }
        if (action.Group is "studio" or "studioConfig" && !authorize()) throw new UnauthorizedAccessException();
        if (action.Id == "studio.run" && response.Data is StudioResult media)
            return JsonSerializer.SerializeToElement(media, Json);
        if (action.Write)
        {
            var result = JsonSerializer.SerializeToElement(response.Data, Json);
            if (result.ValueKind == JsonValueKind.Object && result.EnumerateObject().Any(p =>
                (p.Name is "archived" or "deleted" or "started" or "success") && p.Value.ValueKind == JsonValueKind.False))
                throw new InvalidOperationException("operation_failed");
            return JsonSerializer.SerializeToElement(new { success = true });
        }
        var data = JsonSerializer.SerializeToElement(response.Data, Json);
        return action.Id switch
        {
            "studio.read" => Pick(data,"profiles","selection","models"),
            "peers.list" => Rows(data,"id","label","mode"),
            "automation.read" => Pick(data,"enabled","fiveHour","weekly","monthly","order","returnOnReset","greetOnReset"),
            "settings.read" => Pick(data, "language","theme","timeZone","notificationSeconds","continueActiveChats","realtimeChats","backupDays","pruneManualBackups","logDays"),
            "runtime.status" => Pick(data, "state","version","verified","observedAt"),
            "profiles.list" => Rows(data, "name","displayName","active","credentialStatus","icon"),
            "limits.list" => Rows(data, "name","displayName","success","fiveHour","weekly","monthly","hasUnrecognizedWindows","fetchedAt","planName","banked","loginRequired","greetingStatus"),
            "limits.resets" when response.Data is ResetBoard => Pick(data, "current","history"),
            "backups.list" => Rows(data, "id","createdAt","verified","kind"),
            "logs.list" => Rows(data, "at","event","result"),
            _ => throw new InvalidOperationException("Unknown projection.")
        };
    }
    private static JsonElement Pick(JsonElement row, params string[] fields) =>
        JsonSerializer.SerializeToElement(row.EnumerateObject().Where(p => fields.Contains(p.Name))
            .ToDictionary(p => p.Name, p => p.Value));
    private static JsonElement Rows(JsonElement rows, params string[] fields) =>
        JsonSerializer.SerializeToElement(rows.EnumerateArray().Select(row => Pick(row, fields)));
}
