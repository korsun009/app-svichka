using System.Text.Json;
using CodexAccountSwitcher.Core;
using CodexAccountSwitcher.Remote;

namespace CodexAccountSwitcher.DesktopBridge;

public sealed partial class DesktopBridgeServer
{
    private async Task<object> DispatchPeerAsync(string command, JsonElement? payload, CancellationToken token)
    {
        switch (command)
        {
            case "getPeerListener": return PeerListener.Status(_database);
            case "configurePeerListener":
                PeerListener.Configure(_database,RequiredBoolean(payload,"enabled"),OptionalString(payload,"address") ?? "",
                    RequiredInteger(payload,"port"));
                return PeerListener.Status(_database);
            case "listPeers": return _database.ListPeers();
            case "createPeer": return _database.CreatePeer(RequiredString(payload,"label"),RequiredString(payload,"mode"),
                RequiredString(payload,"endpoint"),RequiredString(payload,"key"),OptionalString(payload,"deviceId"),
                OptionalString(payload,"fingerprint"));
            case "deletePeer": return new { deleted = _database.DeletePeer(RequiredString(payload,"id")) };
            case "testPeer":
                var id = RequiredString(payload,"id");
                var peer = _database.ListPeers().SingleOrDefault(p => p.Id == id) ?? throw new ArgumentException("peers.invalid");
                var outcome = await new PeerClient(_database,peer).RunAsync(null,token);
                return new { success = outcome == "ready", outcome };
            case "getPeerSwitchStatus":
                var operationId = RequiredString(payload,"operationId");
                lock (_switches)
                    return _switches.TryGetValue(operationId,out var ticket)
                        ? ticket.Peers.Select(p => new { p.Peer.Id, p.Peer.Label, outcome = p.Outcome }).ToArray()
                        : throw new InvalidOperationException("switch.unknownOperation");
            default: throw new ArgumentException("peers.invalid");
        }
    }

    private sealed class PeerSwitch(Peer peer)
    {
        public Peer Peer { get; } = peer;
        public volatile string Outcome = "waiting";
    }

    private PeerSwitch[] SelectPeers(JsonElement payload)
    {
        if (!payload.TryGetProperty("peerIds",out var ids)) return [];
        if (ids.ValueKind != JsonValueKind.Array || ids.GetArrayLength() > 16)
            throw new ArgumentException("peers.invalid");
        var selected = ids.Deserialize<string[]>()!;
        var peers = _database.ListPeers().Where(p => selected.Contains(p.Id,StringComparer.Ordinal)).ToArray();
        if (peers.Length != selected.Length) throw new ArgumentException("peers.invalid");
        return peers.Select(p => new PeerSwitch(p)).ToArray();
    }

    private void StartPeers(Ticket ticket,string profileName)
    {
        if (ticket.Peers.Length == 0 || ticket.PeerWork != null) return;
        var token = ticket.StopObservation!.Token;
        ticket.PeerWork = Task.Run(async () =>
        {
            try
            {
                if (ResolveLayout() is not { } layout) return;
                var profile = _database.LoadProfiles(layout).SingleOrDefault(p =>
                    profileName.Equals(p.Name,StringComparison.OrdinalIgnoreCase));
                if (profile == null) return;
                await Task.WhenAll(ticket.Peers.Select(async target =>
                {
                    target.Outcome = await new PeerClient(_database,target.Peer).RunAsync(profile.DisplayName,token);
                }));
            }
            finally
            {
                foreach (var target in ticket.Peers.Where(p => p.Outcome == "waiting")) target.Outcome = "skipped";
            }
        });
    }
}
