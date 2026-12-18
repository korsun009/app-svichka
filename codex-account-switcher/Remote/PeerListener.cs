using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using CodexAccountSwitcher.Core;
using CodexAccountSwitcher.DesktopBridge;

namespace CodexAccountSwitcher.Remote;

internal sealed record PeerBind(bool Enabled, string Address, int Port, string Fingerprint);

// Separate opt-in HTTPS endpoint. The general-purpose API remains on loopback.
internal sealed class PeerListener(SqliteAppDatabase db, DesktopBridgeServer bridge, PeerBind bind)
{
    private const string Setting = "peerListener";
    private const string Certificate = "peerCertificate";
    private const string Worker = "peerListenerPid";
    private static readonly ApiAction[] Actions = ApiCatalog.Actions.Where(a =>
        a.Id is "profiles.list" or "profiles.switch").ToArray();

    internal static PeerBind Read(SqliteAppDatabase database) => database.GetSetting(Setting) is { } config
        ? JsonSerializer.Deserialize<PeerBind>(config)! : new(false,"",8767,"");

    internal static object Status(SqliteAppDatabase database)
    {
        var config = Read(database);
        var apiEnabled = database.ApiConfiguration.Enabled;
        var running = false;
        if (apiEnabled && config.Enabled && int.TryParse(database.GetSetting(Worker),out var pid))
        {
            try
            {
                using var process = System.Diagnostics.Process.GetProcessById(pid);
                running = !process.HasExited;
            }
            catch (ArgumentException) { }
        }
        return new { config.Enabled, config.Address, config.Port, config.Fingerprint, apiEnabled, running };
    }

    private static bool Private(IPAddress ip) => ip.GetAddressBytes() is
        [10, _, _, _] or [172, >= 16 and <= 31, _, _] or [192, 168, _, _] or [127, 0, 0, 1];

    internal static PeerBind Configure(SqliteAppDatabase database, bool enabled, string address, int port)
    {
        var config = Read(database) with { Enabled = false };
        if (enabled)
        {
            var api = database.ApiConfiguration;
            if (!api.Enabled || !IPAddress.TryParse(address,out var ip) || ip.ToString() != address || !Private(ip) ||
                port is < 1024 or > 65535 || port == api.Port)
                throw new ArgumentException("peers.invalidBind");
            using var certificate = LoadCertificate(database,create:true);
            config = new(true,address,port,certificate.GetCertHashString(HashAlgorithmName.SHA256));
        }
        if (Read(database) == config) return config;
        database.SetSetting(Worker,"");
        database.SetSetting(Setting,JsonSerializer.Serialize(config));
        return config;
    }

    private static X509Certificate2 LoadCertificate(SqliteAppDatabase database, bool create = false)
    {
        var protector = new WindowsDpapiSecretProtector();
        if (database.GetSetting(Certificate) is { } stored)
        {
            var bytes = protector.Unprotect(Convert.FromBase64String(stored));
            try
            {
                var existing = new X509Certificate2(bytes);
                if (existing.NotAfter.ToUniversalTime() > DateTime.UtcNow) return existing;
                existing.Dispose();
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        if (!create) throw new CryptographicException();
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Svichka LAN",key,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false,false,0,true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new("1.3.6.1.5.5.7.3.1") },true));
        var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5),DateTimeOffset.UtcNow.AddYears(2));
        var pfx = cert.Export(X509ContentType.Pfx);
        try { database.SetSetting(Certificate,Convert.ToBase64String(protector.Protect(pfx))); }
        finally { CryptographicOperations.ZeroMemory(pfx); }
        return cert;
    }

    internal async Task RunAsync(CancellationToken token)
    {
        var ip = IPAddress.Parse(bind.Address);
        if (!bind.Enabled || !Private(ip) || !db.ApiConfiguration.Enabled || Read(db) != bind) return;
        using var certificate = LoadCertificate(db);
        if (certificate.GetCertHashString(HashAlgorithmName.SHA256) != bind.Fingerprint)
            throw new CryptographicException();
        using var server = new TcpListener(ip,bind.Port);
        server.Start(16);
        db.SetSetting(Worker,Environment.ProcessId.ToString());
        var connections = new ConcurrentDictionary<Task,byte>();
        try
        {
            while (!token.IsCancellationRequested)
            {
                var socket = await server.AcceptTcpClientAsync(token);
                if (socket.Client.RemoteEndPoint is not IPEndPoint source || !Private(source.Address) || connections.Count >= 8)
                {
                    socket.Dispose();
                    continue;
                }
                var task = HandleAsync(socket,certificate,token);
                connections.TryAdd(task,0);
                _ = task.ContinueWith(done => connections.TryRemove(done,out _), CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            server.Stop();
            db.SetSetting(Worker,"");
            await Task.WhenAll(connections.Keys);
        }
    }

    private async Task HandleAsync(TcpClient socket,X509Certificate2 certificate,CancellationToken token)
    {
        using var client = socket;
        using var tls = new SslStream(socket.GetStream());
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = certificate,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
            },timeout.Token);
            var (method,path,key,body) = await ReadRequest(tls,timeout.Token);
            var grant = db.ApiGrant(key);
            bool Enabled() => db.ApiConfiguration.Enabled && Read(db) == bind;
            if (grant == null || !Enabled()) { await Reply(tls,401,null,timeout.Token); return; }
            if (method == "GET" && path == "/v1/catalog")
            {
                await Reply(tls,200,Actions.Where(grant.Allows),timeout.Token);
                return;
            }
            var action = Actions.FirstOrDefault(a => path == "/v1/" + a.Route && method == (a.Write ? "POST" : "GET"));
            if (action == null || !grant.Allows(action)) { await Reply(tls,403,null,timeout.Token); return; }
            timeout.CancelAfter(TimeSpan.FromSeconds(90));
            object? result = null;
            var status = 200;
            try
            {
                result = await ApiCatalog.ExecuteAsync(bridge,action,body,
                    () => Enabled() && db.ApiGrant(key)?.Allows(action) == true,timeout.Token);
            }
            catch (UnauthorizedAccessException) { status = 401; }
            catch (InvalidOperationException) { status = 409; }
            catch (InvalidDataException) { status = 400; }
            await Reply(tls,status,result,timeout.Token);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Close malformed, timed-out or interrupted TLS requests without echoing any client data.
        }
    }

    // One bounded HTTP/1.1 request per TLS connection. No forwarding, chunking or connection reuse.
    private static async Task<(string Method,string Path,string Key,JsonElement? Body)> ReadRequest(
        Stream stream,CancellationToken token)
    {
        var bytes = new byte[8192];
        var total = 0;
        int split;
        do
        {
            var count = await stream.ReadAsync(bytes.AsMemory(total),token);
            if (count == 0) throw new InvalidDataException();
            total += count;
            split = bytes.AsSpan(0,total).IndexOf("\r\n\r\n"u8);
        } while (split < 0);
        var lines = Encoding.ASCII.GetString(bytes,0,split).Split("\r\n");
        var request = lines[0].Split(' ');
        if (request is not ["GET" or "POST",_, "HTTP/1.1"]) throw new InvalidDataException();
        var headers = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(':');
            if (colon < 1 || !headers.TryAdd(line[..colon].Trim(),line[(colon+1)..].Trim())) throw new InvalidDataException();
        }
        if (headers.ContainsKey("Transfer-Encoding") || !int.TryParse(headers.GetValueOrDefault("Content-Length","0"),out var size)
            || size is < 0 or > 4096 || (size == 0) != (request[0] == "GET")) throw new InvalidDataException();
        var auth = headers.GetValueOrDefault("Authorization","");
        var key = auth.StartsWith("Bearer ",StringComparison.OrdinalIgnoreCase) ? auth[7..] : "";
        var buffered = total - split - 4;
        if (buffered > size) throw new InvalidDataException();
        var body = new byte[size];
        Buffer.BlockCopy(bytes,split + 4,body,0,buffered);
        if (buffered < size) await stream.ReadExactlyAsync(body.AsMemory(buffered),token);
        return (request[0],request[1],key,size == 0 ? null : JsonSerializer.Deserialize<JsonElement>(body));
    }

    private static async Task Reply(Stream stream,int status,object? data,CancellationToken token)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(data,ApiCatalog.Json);
        var header = $"HTTP/1.1 {status} {(status == 200 ? "OK" : "Error")}\r\nConnection: close\r\n" +
            $"Content-Type: application/json\r\nCache-Control: no-store\r\nContent-Length: {body.Length}\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(header),token);
        await stream.WriteAsync(body,token);
    }
}
