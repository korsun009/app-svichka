using System.Text.Json;
using CodexAccountSwitcher.Core;

namespace CodexAccountSwitcher.DesktopBridge;

public sealed partial class DesktopBridgeServer
{
    private sealed class Ticket
    {
        public volatile SwitchStatus Status = new("starting");
        public PeerSwitch[] Peers = [];
        public Task? PeerWork;
        public Task Work = Task.CompletedTask;
        public CancellationTokenSource? StopObservation = new();
    }

    private readonly Dictionary<string, Ticket> _switches = new(StringComparer.Ordinal);

    private object StartProfileSwitch(JsonElement? payload, CancellationToken token)
    {
        var profileName = RequiredString(payload, "name");
        var request = payload!.Value.Clone();
        var operationId = Guid.NewGuid().ToString("N");
        var ticket = new Ticket { Peers = SelectPeers(request) };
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
            if (ticket.Peers.Any(p => _switches.Values.Any(other =>
                other.Peers.Any(t => t.Peer.Id == p.Peer.Id && t.Outcome == "waiting"))))
                throw new InvalidOperationException("peers.busy");
            _switches.Add(operationId, ticket);
            ticket.Work = Task.Run(async () =>
            {
                try
                {
                    var result = (SwitchResult)(await DispatchLoggedAsync("switchProfile", request, token, null,
                        status =>
                        {
                            ticket.Status = status;
                            // Recovery starts after the new local account is committed and Codex has opened.
                            if (status.Phase is "waiting" or "checking" or "sending" or "rechecking")
                                StartPeers(ticket,profileName);
                        }))!;
                    if (result.Success) StartPeers(ticket,profileName);
                    var phase = !result.Success ? "failed" : result.Warning switch
                    {
                        "continuationReplaced" => "replaced",
                        null => "complete",
                        _ => "incomplete"
                    };
                    var outcome = result.Continuation;
                    var status = new SwitchStatus(phase, Message: result.Success ? null : result.Message, Warning: result.Warning,
                        Sent: outcome?.Sent, Resumed: outcome?.Resumed, Unconfirmed: outcome?.Unconfirmed, RestoredDrafts: result.RestoredDrafts,
                        AvailableDrafts: result.AvailableDrafts, DraftsUnverified: result.DraftsUnverified, Chats: outcome?.Chats);
                    if (result.Observation is { } observation && outcome is not null)
                        await FollowObservationAsync(ticket, observation, status, outcome);
                    else ticket.Status = status;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    ticket.Status = new("failed", Message: SafeError(ex));
                }
                finally
                {
                    if (ticket.PeerWork != null)
                    {
                        try { await ticket.PeerWork; }
                        catch (Exception ex) when (ex is not OutOfMemoryException) { }
                    }
                    else foreach (var target in ticket.Peers) target.Outcome = "skipped";
                    lock (_switches)
                    {
                        ticket.StopObservation?.Dispose();
                        ticket.StopObservation = null;
                    }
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

    private async Task FollowObservationAsync(Ticket ticket, PendingChatObservation observation,
        SwitchStatus status, ChatContinuationOutcome outcome)
    {
        // The switch's operation gate has been released. Only this ticket is updated.
        // Other processes invalidate the persisted owner when their next switch is admitted.
        var token = ticket.StopObservation!.Token;
        try
        {
            var completed = await observation.FollowAsync(outcome, updated =>
            {
                var warning = updated.RequiresReview ? "continuationIncomplete" : status.DraftsUnverified ? "draftsUnavailable" : null;
                status = status with { Phase = warning is null ? "complete" : "incomplete", Warning = warning,
                    Sent = updated.Sent, Resumed = updated.Resumed, Unconfirmed = updated.Unconfirmed, Chats = updated.Chats };
                ticket.Status = updated.AwaitingObservation ? status with { Phase = "observing" } : status;
            }, TimeSpan.FromSeconds(10), token);
            if (completed is null) ticket.Status = new("replaced");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            ticket.Status = status;
        }
        catch (Exception ex) when (ex is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        {
            ticket.Status = status;
        }
    }

    private Task DrainSwitchesAsync()
    {
        lock (_switches)
        {
            foreach (var ticket in _switches.Values) ticket.StopObservation?.Cancel();
            return Task.WhenAll(_switches.Values.Select(ticket => ticket.Work));
        }
    }
}
