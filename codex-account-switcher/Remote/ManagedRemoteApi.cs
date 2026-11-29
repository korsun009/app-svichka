using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using CodexAccountSwitcher.Core;
using CodexAccountSwitcher.DesktopBridge;

namespace CodexAccountSwitcher.Remote;

internal sealed class ManagedRemoteApi(SqliteAppDatabase database, DesktopBridgeServer bridge, string? testPrefix = null)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan BodyTimeout = TimeSpan.FromSeconds(5);
    private string Prefix => testPrefix ?? ListenPrefix;

    public static string ListenPrefix
    {
        get
        {
            var port = Environment.GetEnvironmentVariable("CODEX_SWITCHER_MANAGED_API_PORT");
            return int.TryParse(port, out var selected) && selected is >= 1024 and <= 65535
                ? $"http://127.0.0.1:{selected}/"
                : "http://127.0.0.1:8766/";
        }
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        using var listener = new HttpListener();
        listener.Prefixes.Add(Prefix);
        listener.Start();
        database.SetSetting("managedApiPid", Environment.ProcessId.ToString());
        var capacity = new SemaphoreSlim(16);
        var inflight = new ConcurrentDictionary<Task, byte>();
        try
        {
            while (!cancellationToken.IsCancellationRequested && database.HasApiKeys())
            {
                var context = await listener.GetContextAsync().WaitAsync(cancellationToken);
                if (!capacity.Wait(0))
                {
                    context.Response.StatusCode = 503;
                    context.Response.Close();
                    continue;
                }
                var handling = HandleAsync(context, cancellationToken);
                inflight.TryAdd(handling, 0);
                _ = handling.ContinueWith(task =>
                {
                    capacity.Release();
                    inflight.TryRemove(task, out _);
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        finally
        {
            listener.Stop();
            await Task.WhenAll(inflight.Keys);
        }
    }

    public static async Task<object> ReadStatusAsync(SqliteAppDatabase database, CancellationToken cancellationToken)
    {
        var endpoint = ListenPrefix + "v1";
        if (!database.HasApiKeys() || !int.TryParse(database.GetSetting("managedApiPid"), out var expectedPid))
            return new { endpoint, running = false };
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
        {
            Timeout = TimeSpan.FromSeconds(1)
        };
        try
        {
            using var response = await client.GetAsync(endpoint + "/health", cancellationToken);
            var running = response.IsSuccessStatusCode &&
                response.Headers.TryGetValues("X-Switcher-Worker", out var values) &&
                values.FirstOrDefault() == expectedPid.ToString();
            return new { endpoint, running };
        }
        catch (Exception ex) when (ex is HttpRequestException || ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return new { endpoint, running = false };
        }
    }

    private async Task HandleAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        try
        {
            var request = context.Request;
            var path = request.Url?.AbsolutePath.TrimEnd('/');
            if (path == "/v1/health" && request.HttpMethod == "GET")
            {
                context.Response.Headers["X-Switcher-Worker"] = Environment.ProcessId.ToString();
                await WriteAsync(context.Response, 200, new { healthy = true });
                return;
            }

            var auth = request.Headers["Authorization"];
            var secret = auth?.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) == true ? auth[7..] : "";
            var scope = database.AuthenticateApiKey(secret);
            if (scope is null)
            {
                context.Response.Headers["WWW-Authenticate"] = "Bearer";
                await WriteAsync(context.Response, 401, new { error = "unauthorized" });
                return;
            }

            var command = (request.HttpMethod, path) switch
            {
                ("GET", "/v1/status") => "getRuntime",
                ("GET", "/v1/profiles") => "listProfiles",
                ("GET", "/v1/limits") => "getLimits",
                ("POST", "/v1/open") => "openCodex",
                ("POST", "/v1/switch") => "switchProfile",
                _ => null
            };
            if (command is null)
            {
                await WriteAsync(context.Response, 404, new { error = "not_found" });
                return;
            }
            if (request.HttpMethod == "POST" && scope != "control")
            {
                await WriteAsync(context.Response, 403, new { error = "read_only_key" });
                return;
            }

            JsonElement? payload = command == "switchProfile" ? await ReadBodyAsync(request, cancellationToken) : null;
            var bridgeResponse = await bridge.HandleCommandAsync(new DesktopBridgeRequest("managed-api", command, payload),
                cancellationToken, () => database.AuthenticateApiKey(secret) == scope);
            if (bridgeResponse.Error == "managed_api_unauthorized")
            {
                await WriteAsync(context.Response, 401, new { error = "unauthorized" });
                return;
            }
            var failedAction = bridgeResponse.Data is SwitchResult { Success: false };
            await WriteAsync(context.Response, bridgeResponse.Ok && !failedAction ? 200 : 409,
                !bridgeResponse.Ok || failedAction ? new { error = "operation_failed" } :
                bridgeResponse.Data is SwitchResult changed ? new { success = true, activeProfile = changed.ActiveProfile, warning = changed.Warning } : bridgeResponse.Data);
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or OperationCanceledException)
        {
            await TryWriteFailureAsync(context.Response, 400, "invalid_request");
        }
        catch (Exception)
        {
            await TryWriteFailureAsync(context.Response, 500, "request_failed");
        }
        finally
        {
            context.Response.Close();
        }
    }

    private static async Task<JsonElement> ReadBodyAsync(HttpListenerRequest request, CancellationToken cancellationToken)
    {
        const int maximumBytes = 4096;
        if (request.ContentLength64 > maximumBytes)
            throw new InvalidDataException();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(BodyTimeout);
        var buffer = new byte[maximumBytes + 1];
        var total = await request.InputStream.ReadAtLeastAsync(buffer, buffer.Length, false, timeout.Token);
        if (total == 0 || total > maximumBytes)
            throw new InvalidDataException();
        using var document = JsonDocument.Parse(buffer.AsMemory(0, total));
        if (document.RootElement.ValueKind != JsonValueKind.Object ||
            !document.RootElement.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String ||
            name.GetString() is not { Length: > 0 and <= 200 } text)
            throw new InvalidDataException();
        return JsonSerializer.SerializeToElement(new { name = text });
    }

    private static async Task TryWriteFailureAsync(HttpListenerResponse response, int status, string error)
    {
        try { await WriteAsync(response, status, new { error }); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or HttpListenerException or InvalidOperationException) { }
    }

    private static async Task WriteAsync(HttpListenerResponse response, int status, object? data)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(data, JsonOptions);
        response.StatusCode = status;
        response.ContentType = "application/json; charset=utf-8";
        response.Headers["Cache-Control"] = "no-store";
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes);
    }
}
