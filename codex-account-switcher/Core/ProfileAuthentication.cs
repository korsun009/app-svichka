using System.Text.Json;

namespace CodexAccountSwitcher.Core;

// This probe checks the local representation and refreshability. OAuth revocation is only known to Codex.
internal static class ProfileAuthentication
{
    public static bool CanOpen(byte[] auth)
    {
        try
        {
            AuthDocumentValidator.Validate(auth);
            using var document = JsonDocument.Parse(auth);
            var root = document.RootElement;
            if (GetString(root, "OPENAI_API_KEY") is not null) return true;

            var tokens = root.TryGetProperty("tokens", out var nested) && nested.ValueKind == JsonValueKind.Object
                ? nested : root;
            var accessToken = GetString(tokens, "access_token");
            if (accessToken is null) return false;
            if (GetString(tokens, "refresh_token") is not null) return true;
            return GetString(tokens, "account_id") is not null && !HasExpired(accessToken);
        }
        catch (Exception exception) when (exception is InvalidDataException or JsonException)
        {
            return false;
        }
    }

    private static string? GetString(JsonElement value, string property) =>
        value.TryGetProperty(property, out var node) && node.ValueKind == JsonValueKind.String
            && node.GetString() is { } text && !string.IsNullOrWhiteSpace(text) ? text : null;

    private static bool HasExpired(string token)
    {
        var parts = token.Split('.', 4);
        if (parts.Length != 3) return false;
        try
        {
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            using var document = JsonDocument.Parse(Convert.FromBase64String(payload.PadRight((payload.Length + 3) / 4 * 4, '=')));
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("exp", out var expiry) &&
                expiry.ValueKind == JsonValueKind.Number &&
                expiry.TryGetInt64(out var unixSeconds) &&
                unixSeconds <= DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        }
        catch (Exception exception) when (exception is FormatException or JsonException)
        {
            return true;
        }
    }
}
