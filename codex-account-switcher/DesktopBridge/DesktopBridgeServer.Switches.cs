using System.Text.Json;
using CodexAccountSwitcher.Core;

namespace CodexAccountSwitcher.DesktopBridge;

public sealed partial class DesktopBridgeServer
{
    private sealed class Ticket
    {
        public volatile SwitchStatus Status = new("starting");
        public Task Work = Task.CompletedTask;
    }

    private readonly Dictionary<string, Ticket> _switches = new(StringComparer.Ordinal);

    private object StartProfileSwitch(JsonElement? payload, CancellationToken token)
    {
        _ = RequiredString(payload, "name");
        var request = payload!.Value.Clone();
        var operationId = Guid.NewGuid().ToString("N");
        var ticket = new Ticket();
        lock (_switches)
        {
            // Keep enough final results for slower renderers to collect them.
            if (_switches.Count >= 64)
            {
                var finished = _switches.Where(pair => pair.Value.Work.IsCompleted)
                    .Select(pair => pair.Key).Take(32).ToArray();
                foreach (var key in finished) _switches.Remove(key);
            }
            if (_switches.Values.Any(item => item.Status.Phase == "starting"))
                throw new InvalidOperationException("switch.starting");
            _switches.Add(operationId, ticket);
            ticket.Work = Task.Run(async () =>
            {
                try
                {
                    var result = (SwitchResult)(await DispatchLoggedAsync("switchProfile", request, token, null,
                        status => ticket.Status = status))!;
                    var phase = !result.Success ? "failed" : result.Warning switch
                    {
                        "continuationReplaced" => "replaced",
                        null => "complete",
                        _ => "incomplete"
                    };
                    var outcome = result.Continuation;
                    ticket.Status = new(phase, Message: result.Success ? null : result.Message, Warning: result.Warning,
                        Sent: outcome?.Sent, Resumed: outcome?.Resumed, Unconfirmed: outcome?.Unconfirmed, RestoredDrafts: result.RestoredDrafts,
                        AvailableDrafts: result.AvailableDrafts, DraftsUnverified: result.DraftsUnverified);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    ticket.Status = new("failed", Message: SafeError(ex));
                }
            });
        }
        return new { operationId };
    }

    private SwitchStatus GetSwitchStatus(string operationId)
    {
        lock (_switches)
            return _switches.TryGetValue(operationId, out var ticket) ? ticket.Status
                : throw new InvalidOperationException("switch.unknownOperation");
    }

    private Task DrainSwitchesAsync()
    {
        lock (_switches) return Task.WhenAll(_switches.Values.Select(ticket => ticket.Work));
    }
}
