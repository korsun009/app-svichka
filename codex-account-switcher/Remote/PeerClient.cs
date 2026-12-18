using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodexAccountSwitcher.Core;

namespace CodexAccountSwitcher.Remote;

// Never relay an inbound command. Only a desktop switch can create these outbound operations.
internal sealed class PeerClient(SqliteAppDatabase db, Peer peer, HttpClient? transport = null)
{
    private bool Direct => peer.Mode == "direct";
    private string Prefix => Direct ? peer.Endpoint : peer.Endpoint + "devices/" + peer.DeviceId + "/";

    private HttpClient CreateClient()
    {
        var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false };
        if (peer.Fingerprint.Length > 0)
        {
            var pin = Convert.FromHexString(peer.Fingerprint);
            handler.ServerCertificateCustomValidationCallback = (_,certificate,_,_) =>
                certificate != null && certificate.NotBefore.ToUniversalTime() <= DateTime.UtcNow &&
                certificate.NotAfter.ToUniversalTime() >= DateTime.UtcNow &&
                CryptographicOperations.FixedTimeEquals(pin,certificate.GetCertHash(HashAlgorithmName.SHA256));
        }
        return new(handler) { Timeout = Timeout.InfiniteTimeSpan, MaxResponseContentBufferSize = 2 * 1024 * 1024 };
    }

    // A null profile is a permission check. Never expose response bodies, endpoint exceptions or keys to the renderer.
    internal async Task<string> RunAsync(string? displayName, CancellationToken token)
    {
        var submitted = false;
        try
        {
            using var owned = transport == null ? CreateClient() : null;
            var client = transport ?? owned!;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(100));
            async Task<JsonElement> Send(string path, object? body = null)
            {
                using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, Prefix + path);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer",db.PeerKey(peer));
                if (body != null)
                {
                    request.Content = new StringContent(JsonSerializer.Serialize(body),Encoding.UTF8,"application/json");
                    submitted = true;
                }
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(Direct && body != null ? 90 : 10));
                using var response = await client.SendAsync(request,timeout.Token);
                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                    throw new UnauthorizedAccessException();
                if (response.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.BadRequest)
                    throw new InvalidDataException();
                response.EnsureSuccessStatusCode();
                return JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsByteArrayAsync(timeout.Token));
            }
            if (displayName == null)
            {
                var catalog = await Send("catalog");
                return catalog.EnumerateArray().Any(a => a.GetProperty("id").GetString() == "profiles.switch" &&
                    a.GetProperty("write").GetBoolean()) ? "ready" : "denied";
            }
            var profiles = Direct ? await Send("profiles") : (await Send("state")).GetProperty("state");
            if (!Direct && !profiles.TryGetProperty("profiles.list",out profiles)) return "denied";
            if (profiles.ValueKind != JsonValueKind.Array) return "unavailable";
            var matches = profiles.EnumerateArray().Where(p => string.Equals(
                p.GetProperty("displayName").GetString(),displayName,StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            if (matches.Length > 1) return "ambiguous";
            if (matches.Length == 0 || matches[0].GetProperty("credentialStatus").GetString() != "ready")
                return "missing";
            var name = matches[0].GetProperty("name").GetString();
            if (string.IsNullOrWhiteSpace(name) || name.Length > 200) return "missing";
            if (Direct)
            {
                var result = await Send("switch",new { name });
                return result.GetProperty("success").GetBoolean() ? "done" : "failed";
            }
            var job = await Send("jobs",new { action = "profiles.switch", args = new { name },
                requestId = Guid.NewGuid().ToString("N"), ttlSeconds = 60 });
            var id = job.GetProperty("id").GetString();
            if (!Guid.TryParseExact(id,"N",out _)) return "uncertain";
            // A 202 is only admission to the queue. Only the target PC's ACK confirms the switch.
            while (true)
            {
                job = await Send("jobs/" + id);
                if (job.GetProperty("id").GetString() != id) return "uncertain";
                switch (job.GetProperty("outcome").GetString())
                {
                    case "done": return "done";
                    case "failed": return "failed";
                    case "forbidden" or "revoked": return "denied";
                    case "expired": return "expired";
                    case "pending" or "dispatched": await Task.Delay(TimeSpan.FromSeconds(2),deadline.Token); break;
                    default: return "uncertain";
                }
            }
        }
        catch (UnauthorizedAccessException) { return "denied"; }
        catch (InvalidDataException) { return "failed"; }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return submitted ? "uncertain" : "unavailable"; }
    }
}
