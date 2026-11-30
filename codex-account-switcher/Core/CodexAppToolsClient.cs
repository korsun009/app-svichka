using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json.Nodes;
using Microsoft.Win32.SafeHandles;

namespace CodexAccountSwitcher.Core;

public interface ICodexAppToolsClient
{
    ICodexAppToolsClient ForDesktopOperation() => this;

    Task<JsonObject> CallAsync(string callerThread, string tool, JsonObject arguments, CancellationToken cancellationToken);
    Task<JsonObject> CallAsync(string callerThread, string tool, JsonObject arguments, CancellationToken cancellationToken,
        Action beforeWrite)
    {
        beforeWrite();
        return CallAsync(callerThread, tool, arguments, cancellationToken);
    }
}

// Local desktop transport used by the bundled codex-app-tools MCP server.
// Retain Codex's own tool validation and permissions.
public sealed class CodexAppToolsClient : ICodexAppToolsClient
{
    private readonly bool _bound;
    private readonly CodexDesktopInstance? _operationDesktop;
    private volatile string? _verifiedPipe;

    public CodexAppToolsClient() { }

    private CodexAppToolsClient(CodexDesktopInstance? desktop)
    {
        _bound = true;
        _operationDesktop = desktop;
    }

    public ICodexAppToolsClient ForDesktopOperation() =>
        new CodexAppToolsClient(FindDesktop());

    public Task<JsonObject> CallAsync(string callerThread, string tool, JsonObject arguments, CancellationToken cancellationToken)
        => CallAsync(callerThread, tool, arguments, cancellationToken, null);

    public async Task<JsonObject> CallAsync(string callerThread, string tool, JsonObject arguments, CancellationToken cancellationToken,
        Action? beforeWrite)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        await using var pipe = await ConnectAsync(timeout.Token);
        var request = new JsonObject
        {
            ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["callerSource"] = "codex", ["namespace"] = "codex_app",
                ["threadId"] = callerThread, ["hostId"] = "local",
                ["callId"] = Guid.NewGuid().ToString(), ["turnId"] = Guid.NewGuid().ToString(),
                ["tool"] = tool, ["arguments"] = arguments.DeepClone()
            }
        };
        var bytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(request);
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, bytes.Length);
        try { await pipe.WriteAsync(header, timeout.Token); }
        catch (Exception ex) when (ex is IOException or OperationCanceledException)
        {
            // A length prefix without the request body cannot run a tool.
            throw new CodexRequestNotSentException("Не удалось передать запрос Codex App Tools.", ex);
        }
        // Connecting and writing the length prefix can span a new switch.
        // Recheck the operation immediately before delivering any request body.
        timeout.Token.ThrowIfCancellationRequested();
        beforeWrite?.Invoke();
        await pipe.WriteAsync(bytes, timeout.Token);
        await pipe.FlushAsync(timeout.Token);
        await pipe.ReadExactlyAsync(header, timeout.Token);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is <= 0 or > 8 * 1024 * 1024) throw new IOException("Некорректный ответ Codex App Tools.");
        var response = new byte[length];
        await pipe.ReadExactlyAsync(response, timeout.Token);
        var envelope = JsonNode.Parse(response);
        if (envelope?["error"] is not null || envelope?["result"]?["success"]?.GetValue<bool>() != true)
            throw RejectedCall(tool, envelope);
        if (envelope?["result"]?["contentItems"] is not JsonArray content)
            throw new IOException("Codex App Tools вернул неподдерживаемый ответ.");
        foreach (var item in content)
            if (item?["text"]?.GetValue<string>() is { } text && JsonNode.Parse(text) is JsonObject result)
                return result;
        throw new IOException("Codex App Tools вернул неподдерживаемый ответ.");
    }

    private static CodexDesktopInstance? FindDesktop() => WindowsCodexDesktopProbe.FindOpenProcess(requireUnique: true);

    private async Task<NamedPipeClientStream> ConnectAsync(CancellationToken token)
    {
        try
        {
            var desktop = (_bound ? _operationDesktop : FindDesktop()) ??
                throw new CodexRequestNotSentException("Не найдено единственное отвечающее окно Codex.");
            while (true)
            {
                token.ThrowIfCancellationRequested();
                // Cache only within one capture/recovery. Always verify the
                // connected server again before sending even the request prefix.
                var preferred = _verifiedPipe;
                if (preferred is not null && await TryConnectAsync(desktop, preferred, token) is { } cached)
                    return cached;
                var names = Directory.GetFiles(@"\\.\pipe\", "codex-app-tools-*")
                    .Where(name => !string.Equals(name, preferred, StringComparison.OrdinalIgnoreCase));
                if (await FindVerifiedPipeAsync(desktop, names, token) is { } connected)
                {
                    if (_bound) _verifiedPipe = connected.Name;
                    return connected.Pipe;
                }
                await Task.Delay(100, token);
            }
        }
        catch (Exception ex) when (ex is not CodexRequestNotSentException &&
            ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            throw new CodexRequestNotSentException("Не удалось подключиться к Codex App Tools.", ex);
        }
    }

    internal static async Task<(string Name, NamedPipeClientStream Pipe)?> FindVerifiedPipeAsync(CodexDesktopInstance desktop,
        IEnumerable<string> pipeNames, CancellationToken token)
    {
        foreach (var name in pipeNames)
        {
            if (await TryConnectAsync(desktop, name, token) is { } pipe) return (name, pipe);
        }
        return null;
    }

    private static async Task<NamedPipeClientStream?> TryConnectAsync(CodexDesktopInstance desktop,
        string name, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var pipe = new NamedPipeClientStream(".", Path.GetFileName(name), PipeDirection.InOut,
            PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
        var matches = false;
        try
        {
            await pipe.ConnectAsync(500, token);
            matches = MatchesProcess(pipe.SafePipeHandle, desktop);
            return matches ? pipe : null;
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
        finally
        {
            if (!matches) await pipe.DisposeAsync();
        }
    }

    private static bool MatchesProcess(SafePipeHandle pipe, CodexDesktopInstance desktop)
    {
        if (!GetNamedPipeServerProcessId(pipe, out var serverId) || serverId != desktop.ProcessId)
            return false;
        try
        {
            using var server = Process.GetProcessById(desktop.ProcessId);
            return !server.HasExited && server.StartTime.ToUniversalTime() == desktop.StartedUtc;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return false;
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverProcessId);

    internal static IOException RejectedCall(string tool, JsonNode? envelope)
    {
        // These JSON-RPC errors are returned before the tool handler is entered.
        // Other failures may have happened after the desktop accepted the turn.
        if (envelope?["error"]?["code"] is JsonValue code && code.TryGetValue<int>(out var number) &&
            number is -32600 or -32601 or -32602)
            return new CodexRequestNotSentException("Codex App Tools отклонил вызов до выполнения.");

        if (tool == "send_message_to_thread" && envelope?["result"]?["contentItems"] is JsonArray errors &&
            errors.OfType<JsonObject>().Any(item => item["text"] is JsonValue text &&
                text.TryGetValue<string>(out var message) && message == "send_message_to_thread received invalid arguments."))
            return new CodexRequestNotSentException("Codex App Tools отклонил параметры отправки.");

        if (tool == "read_thread" && envelope?["result"]?["contentItems"] is JsonArray items &&
            items.OfType<JsonObject>().Any(item =>
                item["text"] is JsonValue json && json.TryGetValue<string>(out var message) &&
                message.Contains("failed to access thread history:", StringComparison.Ordinal) &&
                message.Contains("decoding column \"item_json\": invalid utf-8 sequence", StringComparison.Ordinal)))
            return new CodexHistoryEncodingException();
        return new IOException("Codex App Tools отклонил запрос. Подробности доступны в журнале Codex.");
    }
}


internal sealed class CodexRequestNotSentException(string message, Exception? inner = null) : IOException(message, inner);

internal sealed class CodexHistoryEncodingException()
    : IOException("Codex не может прочитать одну из записей истории из-за повреждённой кодировки UTF-8.");
