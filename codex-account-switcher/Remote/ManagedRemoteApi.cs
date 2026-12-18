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
    private string Prefix => testPrefix ?? ListenPrefix(database);
    private static string ListenPrefix(SqliteAppDatabase db) => $"http://127.0.0.1:{db.ApiConfiguration.Port}/";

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
            while (!cancellationToken.IsCancellationRequested && database.ApiConfiguration.Enabled)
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
        var config = database.ApiConfiguration;
        var endpoint = ListenPrefix(database) + "v1";
        if (!config.Enabled || !int.TryParse(database.GetSetting("managedApiPid"), out var expectedPid))
            return new { endpoint, running = false, config.Enabled, config.Port };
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
            return new { endpoint, running, config.Enabled, config.Port };
        }
        catch (Exception ex) when (ex is HttpRequestException || ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return new { endpoint, running = false, config.Enabled, config.Port };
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
            var grant = database.ApiGrant(secret);
            if (grant is null || !database.ApiConfiguration.Enabled)
            {
                context.Response.Headers["WWW-Authenticate"] = "Bearer";
                await WriteAsync(context.Response, 401, new { error = "unauthorized" });
                return;
            }
            if (path == "/v1/catalog" && request.HttpMethod == "GET")
            {
                await WriteAsync(context.Response, 200, ApiCatalog.Actions.Where(grant.Allows));
                return;
            }
            if (request.HttpMethod == "POST" && path?.StartsWith("/v1/pi/", StringComparison.Ordinal) == true &&
                path.Split('/') is ["","v1","pi", var name,"responses"])
            {
                var pi = ApiCatalog.Actions.Single(a => a.Id == "pi.responses");
                if (!grant.Allows(pi)) { await WriteAsync(context.Response,403,new {error="forbidden"}); return; }
                var args = await ReadBodyAsync(request,cancellationToken,12 * 1024 * 1024);
                await bridge.StreamPiAsync(Uri.UnescapeDataString(name),args,context.Response,
                    () => database.ApiConfiguration.Enabled && database.ApiGrant(secret)?.Allows(pi) == true,cancellationToken);
                return;
            }
            var action = ApiCatalog.Actions.FirstOrDefault(a => path == "/v1/" + a.Route &&
                request.HttpMethod == (a.Write ? "POST" : "GET"));
            if (action is null)
            {
                await WriteAsync(context.Response, 404, new { error = "not_found" });
                return;
            }
            if (!grant.Allows(action))
            {
                await WriteAsync(context.Response, 403, new { error = "forbidden" });
                return;
            }
            JsonElement? payload = request.HasEntityBody ? await ReadBodyAsync(request, cancellationToken,
                action.Id == "studio.run" ? 13 * 1024 * 1024 : 4096) : null;
            var result = await ApiCatalog.ExecuteAsync(bridge, action, payload,
                () => database.ApiConfiguration.Enabled && database.ApiGrant(secret)?.Allows(action) == true, cancellationToken);
            await WriteAsync(context.Response, 200, result);
        }
        catch (UnauthorizedAccessException) { await TryWriteFailureAsync(context.Response, 401, "unauthorized"); }
        catch (InvalidOperationException ex)
        {
            var (status, error) = ex.Message switch
            {
                "studio.quota" => (429, "quota"),
                "studio.login" or "studio.disabled" => (403, "forbidden"),
                "studio.size" => (413, "file_too_large"),
                _ => (409, "operation_failed")
            };
            await TryWriteFailureAsync(context.Response, status, error);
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

    private static async Task<JsonElement> ReadBodyAsync(HttpListenerRequest request, CancellationToken cancellationToken, int maximumBytes)
    {
        if (request.ContentLength64 > maximumBytes)
            throw new InvalidDataException();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(BodyTimeout);
        var buffer = new byte[(request.ContentLength64 >= 0 ? (int)request.ContentLength64 : maximumBytes) + 1];
        var total = await request.InputStream.ReadAtLeastAsync(buffer, buffer.Length, false, timeout.Token);
        if (total == 0 || total > maximumBytes)
            throw new InvalidDataException();
        using var document = JsonDocument.Parse(buffer.AsMemory(0, total));
        return document.RootElement.Clone();
    }

    private static async Task TryWriteFailureAsync(HttpListenerResponse response, int status, string error)
    {
        try { await WriteAsync(response, status, new { error }); }
        catch (Exception ex) when (ex is IOException or HttpListenerException or InvalidOperationException) { }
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
