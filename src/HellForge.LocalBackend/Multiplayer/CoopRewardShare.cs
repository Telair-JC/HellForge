using System.Globalization;

namespace HellForge.LocalBackend.Multiplayer;

// Missions in co-op (CoopRewardRelay): only the host's game reports Mission/end, so the host's backend tells each joiner's
// what the mission was, and that backend pays its own player (docs/multiplayer-in-game.md, "Missions in co-op").
//   "reward.settled" [host id, joiner id, mission id, difficulty, won 0/1, objectives, common, rare, super, package count,
//                     package ids...]: host to a player in a lobby it hosts, until the joiner answers or a week has passed.
//                     The joiner takes it from the host of the lobby it joined only, and pays once per mission.
//   "reward.received" [mission id]: joiner to host, once its profile is saved.
// The frame names facts and never amounts, so a host cannot set what a joiner is paid beyond what a mission can give.
public sealed class CoopRewardShare
{
    public const string FrameType = "reward.settled", AckType = "reward.received";
    static readonly TimeSpan RetryEvery = TimeSpan.FromSeconds(15);
    const int FieldsBeforePackages = 10, MaxFieldBytes = 36;
    readonly IPeerTransport transport;
    readonly LobbyService lobby;
    readonly CoopRewardRelay relay;
    readonly Action<string> log;
    long nextRetry;

    public CoopRewardShare(IPeerTransport transport, LobbyService lobby, CoopRewardRelay relay, Action<string> log)
    {
        (this.transport, this.lobby, this.relay, this.log) = (transport, lobby, relay, log);
        // Lobby membership is the whole test: a stranger in a public lobby is paid like a friend, and can pay a joiner of its own.
        relay.Eligible = guest => lobby.InHostedLobby(guest) && lobby.JoinedHosts().Count == 0;
        relay.Queued += Queued;
    }

    void Queued(IReadOnlyList<CoopRewardRelay.Delivery> deliveries)
    {
        foreach (var delivery in deliveries) Send(delivery);
    }

    void Send(CoopRewardRelay.Delivery delivery)
    {
        if (delivery.Host != transport.LocalId || relay.Eligible?.Invoke(delivery.Guest) != true) return;
        Deliver(delivery.Guest, Encode(delivery));
        log($"Mission reward: told {delivery.Guest} of mission {delivery.Result.Mission}.");
    }

    void Deliver(ulong peer, Frame frame)
    {
        try { transport.Send(peer, frame.Encode(), reliable: true); }
        catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException)
        {
            log("Mission reward: could not send to " + peer + ": " + error.Message);
        }
    }

    // Called by the heartbeat: sends again what no joiner answered, and drops what is past its time.
    public void Retry(DateTime now)
    {
        var due = Interlocked.Read(ref nextRetry);
        if (now.Ticks < due || Interlocked.CompareExchange(ref nextRetry, (now + RetryEvery).Ticks, due) != due) return;
        var host = transport.LocalId;
        if (relay.Owed?.Invoke(host) is not { Count: > 0 } owed) return;
        foreach (var delivery in owed)
        {
            if (delivery.Until > now) Send(delivery);
            else if (relay.Settle?.Invoke(host, delivery.Guest, delivery.Result.Mission) == true)
                log($"Mission reward: gave up on {delivery.Guest} for mission {delivery.Result.Mission}.");
        }
    }

    public void FromPeer(ulong peer, Frame frame)
    {
        try
        {
            if (frame.Type == AckType) Acknowledge(peer, frame);
            else if (frame.Type == FrameType) Receive(peer, frame);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            log("Mission reward: not taken: " + error.Message);
        }
    }

    void Acknowledge(ulong peer, Frame frame)
    {
        if (frame.Count != 1 || frame.Bytes(0).Length > MaxFieldBytes || !lobby.InHostedLobby(peer)) return;
        var mission = frame.Text(0);
        if (relay.Settle?.Invoke(transport.LocalId, peer, mission) == true) log($"Mission reward: {peer} has mission {mission}.");
    }

    void Receive(ulong peer, Frame frame)
    {
        var local = transport.LocalId;
        if (peer == local || !lobby.HostsJoinedLobby(peer))
        {
            log("Mission reward: ignored a mission from a machine that does not host a lobby this one joined.");
            return;
        }
        if (Decode(frame, peer, local) is not { } settled)
        {
            log("Mission reward: dropped a malformed mission.");
            return;
        }
        if (relay.Credit?.Invoke(settled) is not { } paid) return;
        Deliver(peer, new Frame(AckType).Add(settled.Mission));
        log(paid ? $"Mission reward: paid mission {settled.Mission}." : $"Mission reward: mission {settled.Mission} already paid here.");
    }

    static Frame Encode(CoopRewardRelay.Delivery delivery)
    {
        var settled = delivery.Result;
        var frame = new Frame(FrameType).Add(delivery.Host.ToString(CultureInfo.InvariantCulture)).Add(delivery.Guest.ToString(CultureInfo.InvariantCulture))
            .Add(settled.Mission).Add(settled.Difficulty).Add(settled.Success ? 1 : 0).Add(settled.Objectives)
            .Add(settled.Common).Add(settled.Rare).Add(settled.Super).Add(settled.Packages.Count);
        foreach (var package in settled.Packages) frame.Add(package);
        return frame;
    }

    // The mission a host's frame names for this machine, or null when it is not from that host, not for this machine or out of range.
    static CoopRewardRelay.Settled? Decode(Frame frame, ulong host, ulong local)
    {
        if (frame.Count < FieldsBeforePackages || frame.Fields.Any(field => field.Length > MaxFieldBytes) ||
            frame.Text(0) != host.ToString(CultureInfo.InvariantCulture) || frame.Text(1) != local.ToString(CultureInfo.InvariantCulture) ||
            frame.Text(4) is not ("0" or "1")) return null;
        var count = frame.Int(9);
        if (count is < 0 or > CoopRewardRelay.MaxPackages || frame.Count != FieldsBeforePackages + count) return null;
        var packages = new List<uint>(count);
        for (var i = 0; i < count; i++) packages.Add(frame.UInt(FieldsBeforePackages + i));
        var settled = new CoopRewardRelay.Settled(frame.Text(2), frame.Int(3), frame.Text(4) == "1", frame.Int(5), frame.Int(6), frame.Int(7), frame.Int(8), packages);
        return settled.Valid ? settled : null;
    }
}
