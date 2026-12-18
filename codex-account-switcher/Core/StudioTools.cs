using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CodexAccountSwitcher.Core;

public sealed record StudioTools(bool Search = false, bool Image = false, bool Audio = false, string Model = "gpt-image-2.5")
{
    internal static readonly string[] Models =
        ["gpt-image-2", "gpt-image-2.5", "gpt-image-2.5-flare", "gpt-image-2.5-sunburst", "gpt-image-2.6-sunburst"];

    internal bool Allows(string kind) => kind switch { "image" => Image, "audio" => Audio, "search" => Search, _ => false };

    internal static StudioTools Parse(string data)
    {
        try
        {
            if (data.Length <= 1024 && JsonSerializer.Deserialize<StudioTools>(data) is { } tools && Models.Contains(tools.Model))
                return tools;
        }
        catch (JsonException) { }
        throw new InvalidDataException("transfer.invalidArchive");
    }
}

public sealed partial class AccountSwitcherService
{
    internal void UpdateTools(string name, StudioTools tools)
    {
        using var held = TryLockProfileChange() ?? throw new InvalidOperationException("transfer.busy");
        var profiles = LoadTransferProfiles();
        var original = EnsureKnownProfile(name, profiles);
        SaveProfileDefinitions(profiles.Select(p => p.Name == original.Name ? p with { Tools = tools } : p));
    }
}

internal sealed record StudioResult(string Text, string? Image = null, string? Model = null);
internal sealed record StudioSelection(string Search = "", string Image = "", string Audio = "");

internal static class StudioTransport
{
    private const int FileLimit = 8 * 1024 * 1024;
    private const string Base = "https://chatgpt.com/backend-api/";
    private const string TextModel = "gpt-5.4-mini";
    private static readonly Dictionary<string,string> AudioExtensions = new()
    {
        ["audio/wav"]="wav", ["audio/x-wav"]="wav", ["audio/mpeg"]="mp3", ["audio/mp3"]="mp3",
        ["audio/mp4"]="m4a", ["audio/x-m4a"]="m4a", ["audio/webm"]="webm", ["audio/ogg"]="ogg"
    };

    internal static HttpRequestMessage Request(CodexUsageService.AuthReadResult auth, string path, HttpContent body)
    {
        if (!auth.Success) throw new InvalidOperationException("studio.login");
        var req = new HttpRequestMessage(HttpMethod.Post, Base + path) { Content = body };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        req.Headers.Add("ChatGPT-Account-Id", auth.AccountId);
        req.Headers.Add("originator", "codex_cli_rs");
        req.Headers.Add("OpenAI-Beta", "responses=experimental");
        if (path == "codex/responses") req.Headers.Accept.Add(new("text/event-stream"));
        return req;
    }

    internal static HttpRequestMessage PiRequest(CodexUsageService.AuthReadResult auth, JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object || !payload.TryGetProperty("model",out var model) ||
            model.ValueKind != JsonValueKind.String || model.GetString() is not {Length: > 0 and <= 128} ||
            !payload.TryGetProperty("input",out var input) || input.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException();
        // Never forward caller-supplied headers, URLs, previous responses or persistence settings.
        var body = new JsonObject { ["stream"] = true, ["store"] = false, ["instructions"] = "" };
        foreach (var key in new[] {"model","instructions","input","tools","tool_choice","parallel_tool_calls","reasoning","text","include"})
            if (payload.TryGetProperty(key, out var item)) body[key] = JsonNode.Parse(item.GetRawText());
        return Request(auth,"codex/responses",JsonContent.Create(body));
    }

    internal static async Task<StudioResult> ExecuteAsync(HttpClient client, CodexUsageService.AuthReadResult auth,
        string kind, string? prompt, string model, string? file, string? mime, CancellationToken token)
    {
        var path = "codex/responses";
        HttpContent content;
        if (kind != "audio" && (string.IsNullOrWhiteSpace(prompt) || prompt.Length > 16000))
            throw new InvalidDataException("studio.invalid");
        byte[]? bytes = null;
        if (file != null)
        {
            if (file.Length > 11184812) throw new InvalidDataException("studio.size");
            try { bytes = Convert.FromBase64String(file); }
            catch (FormatException) { throw new InvalidDataException("studio.invalid"); }
            if (bytes.Length is 0 or > FileLimit) throw new InvalidDataException("studio.size");
        }
        if (kind == "image")
        {
            if (!StudioTools.Models.Contains(model)) throw new InvalidDataException("studio.invalid");
            path = "codex/images/" + (file == null ? "generations" : "edits");
            var body = new JsonObject { ["prompt"]=prompt, ["model"]=model, ["background"]="opaque", ["quality"]="auto", ["size"]="auto" };
            if (file != null)
            {
                if (mime is not ("image/jpeg" or "image/png" or "image/webp")) throw new InvalidDataException("studio.invalid");
                body["images"] = new JsonArray(new JsonObject { ["image_url"] = $"data:{mime};base64,{file}" });
            }
            content = JsonContent.Create(body);
        }
        else if (kind == "audio")
        {
            if (bytes == null || !AudioExtensions.TryGetValue(mime ?? "",out var extension))
                throw new InvalidDataException("studio.invalid");
            path = "transcribe";
            var data = new ByteArrayContent(bytes);
            data.Headers.ContentType = new(mime!);
            var form = new MultipartFormDataContent();
            form.Add(data,"file","audio." + extension);
            content = form;
        }
        else if (kind is "search" or "greeting" && bytes == null)
        {
            var body = new JsonObject
            {
                ["model"] = TextModel, ["stream"] = true, ["store"] = false,
                ["instructions"] = kind == "search" ? "Search the web. Cite sources using links. Reply in the user's language." : "Reply briefly.",
                ["input"] = new JsonArray(new JsonObject { ["role"]="user", ["content"]=new JsonArray(
                    new JsonObject { ["type"]="input_text", ["text"]=prompt }) })
            };
            if (kind == "search")
            {
                body["tools"] = new JsonArray(new JsonObject { ["type"]="web_search" });
                body["tool_choice"] = "required";
                body["include"] = new JsonArray("web_search_call.action.sources");
            }
            content = JsonContent.Create(body);
        }
        else throw new InvalidDataException("studio.invalid");

        using var request = Request(auth,path,content);
        using var response = await client.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,token);
        EnsureSuccess(response);
        await response.Content.LoadIntoBufferAsync(kind == "image" ? 24 * 1024 * 1024 : 4 * 1024 * 1024).WaitAsync(token);
        var raw = await response.Content.ReadAsStringAsync(token);
        if (kind == "image")
        {
            using var doc = JsonDocument.Parse(raw);
            var png = doc.RootElement.GetProperty("data")[0].GetProperty("b64_json").GetString();
            if (png == null || !Convert.FromBase64String(png).AsSpan().StartsWith(new byte[]{137,80,78,71,13,10,26,10}))
                throw new InvalidDataException("studio.failed");
            return new("",png,model);
        }
        if (kind == "audio")
        {
            using var doc = JsonDocument.Parse(raw);
            return new(doc.RootElement.GetProperty("text").GetString() ?? throw new InvalidDataException("studio.failed"));
        }
        return new(ReadResponse(raw,kind=="search"));
    }

    internal static void EnsureSuccess(HttpResponseMessage response)
    {
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(response.StatusCode switch
            {
                HttpStatusCode.Unauthorized => "studio.login",
                HttpStatusCode.TooManyRequests => "studio.quota",
                HttpStatusCode.RequestEntityTooLarge => "studio.size",
                HttpStatusCode.Forbidden or HttpStatusCode.BadRequest or HttpStatusCode.NotFound => "studio.unavailable",
                _ => "studio.failed"
            });
    }

    private static string ReadResponse(string raw, bool search)
    {
        using var reader = new StringReader(raw);
        while (reader.ReadLine() is { } line)
        {
            if (!line.StartsWith("data:",StringComparison.Ordinal) || line[5..].Trim() == "[DONE]") continue;
            using var eventJson = JsonDocument.Parse(line[5..]);
            var entry = eventJson.RootElement;
            if (entry.GetProperty("type").GetString() != "response.completed") continue;
            var text = new StringBuilder();
            var urls = new HashSet<string>();
            var searched = false;
            void Links(JsonElement node, string key)
            {
                if (!node.TryGetProperty(key,out var rows) || rows.ValueKind != JsonValueKind.Array) return;
                foreach (var row in rows.EnumerateArray())
                    if (row.TryGetProperty("url",out var url) && Uri.TryCreate(url.GetString(),UriKind.Absolute,out var uri) &&
                        uri.Scheme is "http" or "https" && uri.UserInfo == "") urls.Add(uri.AbsoluteUri);
            }
            foreach (var item in entry.GetProperty("response").GetProperty("output").EnumerateArray())
            {
                if (item.GetProperty("type").GetString()=="web_search_call")
                {
                    searched = true;
                    if (item.TryGetProperty("action",out var action)) Links(action,"sources");
                }
                if (!item.TryGetProperty("content",out var content)) continue;
                foreach (var part in content.EnumerateArray())
                {
                    if (part.TryGetProperty("text",out var value)) text.AppendLine(value.GetString());
                    Links(part,"annotations");
                }
            }
            if (search && (!searched || text.Length==0)) break;
            foreach (var url in urls) text.AppendLine(url);
            return text.ToString().Trim();
        }
        throw new InvalidDataException("studio.failed");
    }
}
