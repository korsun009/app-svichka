using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CodexAccountSwitcher.Core;

internal static class UsageTokenRenewal
{
    // Codex's public OAuth client for file-backed ChatGPT logins.
    private const string ClientId = "app_EMoamEEZ73f0CkXaXp7hrann";

    internal static async Task<bool> IsExpiredResponseAsync(HttpResponseMessage response, CancellationToken token)
    {
        if (response.StatusCode != System.Net.HttpStatusCode.Unauthorized) return false;
        try
        {
            using var error = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
            return error.RootElement.ValueKind == JsonValueKind.Object &&
                error.RootElement.TryGetProperty("error", out var detail) && detail.ValueKind == JsonValueKind.Object &&
                detail.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String &&
                code.GetString() == "token_expired";
        }
        catch (JsonException) { return false; }
    }

    private static string? Text(JsonObject obj, string key) =>
        obj[key] is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text) ? text : null;

    internal static async Task<byte[]?> RenewAsync(HttpClient client, byte[] snapshot, byte[]? live, CancellationToken token)
    {
        if (JsonNode.Parse(snapshot) is not JsonObject document) return null;
        var tokens = document["tokens"] as JsonObject ?? document;
        var refresh = Text(tokens, "refresh_token");
        if (refresh is null) return null;
        // An imported profile can share a session with the running Codex under another profile name.
        if (live is not null)
        {
            if (JsonNode.Parse(live) is not JsonObject active) return null;
            var activeTokens = active["tokens"] as JsonObject ?? active;
            if (Text(activeTokens, "refresh_token") == refresh) return null;
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, "https://auth.openai.com/oauth/token")
        {
            Content = JsonContent.Create(new { grant_type = "refresh_token", client_id = ClientId, refresh_token = refresh })
        };
        using var response = await client.SendAsync(request, token);
        if (!response.IsSuccessStatusCode)
        {
            if ((int)response.StatusCode >= 500 || (int)response.StatusCode == 429)
                throw new HttpRequestException("Temporary token service failure.");
            return null;
        }

        // Once the authority has rotated the token, finish reading and persisting it even on shutdown.
        if (JsonNode.Parse(await response.Content.ReadAsByteArrayAsync()) is not JsonObject grant ||
            Text(grant, "access_token") is not { } access) return null;
        tokens["access_token"] = access;
        if (Text(grant, "refresh_token") is { } rotated) tokens["refresh_token"] = rotated;
        if (Text(grant, "id_token") is { } identity) tokens["id_token"] = identity;
        document["last_refresh"] = DateTimeOffset.UtcNow;
        return JsonSerializer.SerializeToUtf8Bytes(document);
    }
}
