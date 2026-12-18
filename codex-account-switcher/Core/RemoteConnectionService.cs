using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using CodexAccountSwitcher.Remote;

namespace CodexAccountSwitcher.Core;

internal sealed class RemoteConnectionService(SqliteAppDatabase database, ISecretProtector? protector = null)
{
    internal static bool CompanionGroup(string group) => group is not ("studio" or "pi" or "studioConfig");

    internal static readonly Regex DeviceKey = new("\\Asvd_[0-9a-f]{32}_[A-Za-z0-9_-]{43}\\z", RegexOptions.CultureInvariant);
    private readonly ISecretProtector _protector = protector ?? new WindowsDpapiSecretProtector();
    public IReadOnlyList<CompanionLink> List() => database.CompanionLinks().Select(c => c.Link).ToArray();

    public CompanionLink Create(string displayName, string access, string[] groups, string endpoint, string token)
    {
        displayName = displayName.Trim();
        if (displayName.Length is < 1 or > 80 || displayName.Any(char.IsControl) ||
            access is not ("read" or "control") || !groups.All(CompanionGroup))
            throw new ArgumentException("api.invalidConnection");
        if (!Uri.TryCreate(endpoint.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 || uri.Query.Length != 0 ||
            endpoint.Length > 2048) throw new ArgumentException("api.invalidEndpoint");
        if (!DeviceKey.IsMatch(token)) throw new ArgumentException("api.invalidDeviceKey");
        // One enrollment per server-side device. Reusing an enrollment locally must not run a job twice.
        var id = token.Split('_',3)[1];
        var link = new CompanionLink(id, displayName, uri.AbsoluteUri.TrimEnd('/') + "/", access,
            ApiCatalog.ValidateGroups(groups), DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        database.InsertLink(link, _protector.Protect(Encoding.UTF8.GetBytes(token)));
        return link;
    }

    public bool Delete(string id) => database.RemoveLink(id);

    internal HttpRequestMessage Request(CompanionCredential credential, HttpMethod method, string route)
    {
        var request = new HttpRequestMessage(method, new Uri(new Uri(credential.Link.Endpoint), route));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer",
            Encoding.UTF8.GetString(_protector.Unprotect(credential.ProtectedToken)));
        return request;
    }
    public async Task<RemoteConnectionTestResult> TestAsync(string id, HttpClient client, CancellationToken token)
    {
        var link = database.CompanionLinks(id).SingleOrDefault() ?? throw new InvalidOperationException("api.invalidConnection");
        using var request = Request(link,HttpMethod.Get,"v1/device");
        using var response = await client.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,token);
        var valid = response.IsSuccessStatusCode && response.Headers.TryGetValues("X-Svichka-Protocol", out var versions) && versions.Contains("1");
        return new(valid, (int)response.StatusCode, valid ? "ok" : "unavailable");
    }
}
