using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using HellForge.Core;
using HellForge.LocalBackend;
using HellForge.LocalBackend.Multiplayer;
using ProfileStore = HellForge.LocalBackend.ProfileStore;

// Missions in co-op, end to end: only the host's backend gets Mission/end, and each joiner's backend is told what the
// mission was and pays its own player from its own Mission Rewards, with the squad's samples and its own weapon. A frame
// that is lost, an acknowledgement that is lost and a profile that cannot be saved are sent again; a mission pays once;
// frames that are forged, from a machine that does not host the lobby, or out of range pay nothing, also when the last 64
// missions the profile remembers have rolled over (the mission's receipt). The host's queue and the receipts survive a
// restart and stay out of what the game is served.
static class CoopRewardShareTests
{
    const ulong HostId = 0x110000100000041, FirstId = 0x110000100000042, SecondId = 0x110000100000043, OutsiderId = 0x110000100000044;
    const uint Liberator = 3391943729, OtherWeapon = 1240353314;
    const uint Common = CoopRewardRelay.CommonId, Rare = CoopRewardRelay.RareId, Super = CoopRewardRelay.SuperId;
    const string FirstTable = """{"difficulties":{"4":{"medals":11,"experience":1000,"requisition":5000}}}""";
    static readonly DifficultyReward Standard = MissionRewardTable.Default(4), Custom = new(Medals: 11, Experience: 1000, Requisition: 5000);

    sealed record Totals(long Experience, long Requisition, long Medals, long Common, long Rare, long Super)
    {
        public static Totals operator -(Totals after, Totals before) => new(after.Experience - before.Experience, after.Requisition - before.Requisition,
            after.Medals - before.Medals, after.Common - before.Common, after.Rare - before.Rare, after.Super - before.Super);
    }

    // What a mission pays one player at a difficulty's reward, with the samples it adds.
    static Totals Pays(DifficultyReward reward, bool success, int objectives, long common = 0, long rare = 0, long super = 0) =>
        new(MissionService.Rewards.Earned(reward.Experience, success, objectives), success ? reward.Requisition : 0, success ? reward.Medals : 0, common, rare, super);

    sealed class Machine : IDisposable
    {
        public readonly ProfileStore Store;
        public readonly BlockingCollection<Frame> Inbox = new();
        public readonly IPeerTransport Link;
        public readonly LobbyService Lobby;
        public readonly CoopRewardRelay Relay = new();
        public readonly MissionService Missions;
        public readonly CoopRewardShare Share;
        // Frames this machine does not take, as a network that loses them would.
        public Func<Frame, bool>? Lose;

        public Machine(InMemoryNetwork network, ulong id, ConcurrentQueue<string> log, string? rewardsFile = null)
        {
            Store = ProfileStore.Open(null, "starter");
            Link = network.Join(id);
            Lobby = new LobbyService(Link, Inbox.Add, _ => { }, "mods");
            Missions = new MissionService(Store, null, Relay)
            {
                LocalAccount = id, RewardSettings = rewardsFile == null ? null : new MissionRewardSource(rewardsFile, _ => { })
            };
            Share = new CoopRewardShare(Link, Lobby, Relay, line => log.Enqueue($"{id:X}: {line}"));
            Link.Received += (peer, bytes) =>
            {
                var frame = Frame.Decode(bytes);
                if (Lose?.Invoke(frame) == true) return;
                if (frame.Type.StartsWith("reward.", StringComparison.Ordinal)) Share.FromPeer(peer, frame);
                else Lobby.FromPeer(peer, frame);
            };
        }

        public Totals Now() => new(Experience(), Held(MissionService.RequisitionMixId), Held(MissionService.MedalsMixId), Held(Common), Held(Rare), Held(Super));

        long Experience() => long.Parse(Store.Current()["progression"]!["experience"]!.ToJsonString(), CultureInfo.InvariantCulture);

        long Held(uint mixId) => ProfileStore.Held(Store.Current()["inventory"]!["items"]!.AsArray(), mixId);

        public (int Level, long Progress)? Mastery(uint package)
        {
            foreach (var entry in Store.Current()["progression"]!["packageProgress"]?.AsArray() ?? [])
                if (entry is JsonObject weapon && uint.Parse(weapon["id32"]!.ToJsonString(), CultureInfo.InvariantCulture) == package)
                    return (int.Parse(weapon["level"]!.ToJsonString(), CultureInfo.InvariantCulture), long.Parse(weapon["progress"]!.ToJsonString(), CultureInfo.InvariantCulture));
            return null;
        }

        // This machine's game ends a mission.
        public void End(string mission, int difficulty, bool success, int objectives, params string[] players) => Ended(Missions, mission, difficulty, success, objectives, players);

        public void Dispose() { Store.Dispose(); Link.Dispose(); }
    }

    // Mission/end as the host's game sends it: the squad's entries (Player) and the objectives that succeeded.
    static JsonNode Ended(MissionService missions, string mission, int difficulty, bool success, int objectives, params string[] players)
    {
        using var body = JsonDocument.Parse("{\"type\":1,\"isOperationOwner\":true,\"difficultyType\":" + difficulty + ",\"missionId\":\"" + mission +
            "\",\"missionSuccess\":" + (success ? "true" : "false") + ",\"operationId\":2,\"missionIndex\":0,\"objectives\":[" +
            string.Join(",", Enumerable.Range(1, objectives).Select(i => "{\"id\":" + i + ",\"succeeded\":true}")) +
            "],\"heavyLootedItems\":[],\"participants\":[" + string.Join(",", players) + "]}");
        return missions.Handle("/Operation/Mission/end", body.RootElement).Reply;
    }

    // One player's entry of a report: what they picked up, and the packages that earned.
    static string Player(ulong account, string loot, params uint[] packages) =>
        "{\"extracted\":true,\"loadout\":[1,1],\"lootedItems\":[" + loot + "],\"platformAccountId\":\"" + account.ToString(CultureInfo.InvariantCulture) +
        "\",\"progressedPackages\":[" + string.Join(",", packages.Select(p => "{\"id32\":" + p + ",\"factor\":1}")) + "]}";

    static string Loot(uint mixId, int amount) => "{\"mixId\":" + mixId + ",\"amount\":" + amount + "}";

    static Frame Settled(ulong host, ulong guest, string mission, int difficulty, string won, int objectives, long common, long rare, long super, params string[] packages)
    {
        var frame = new Frame(CoopRewardShare.FrameType).Add(host.ToString(CultureInfo.InvariantCulture)).Add(guest.ToString(CultureInfo.InvariantCulture))
            .Add(mission).Add(difficulty).Add(won).Add(objectives).Add(common).Add(rare).Add(super).Add(packages.Length);
        foreach (var package in packages) frame.Add(package);
        return frame;
    }

    static IReadOnlyList<CoopRewardRelay.Delivery> OwedBy(CoopRewardRelay relay, ulong host) => relay.Owed!(host);

    static bool Taken(CoopRewardRelay relay, ulong host, ulong guest, string mission) => relay.Settle!(host, guest, mission);

    static bool Eventually(Func<bool> test)
    {
        for (var deadline = DateTime.UtcNow.AddSeconds(10); DateTime.UtcNow < deadline; Thread.Sleep(50)) if (test()) return true;
        return test();
    }

    // A weapon's state on a fresh profile after xp.
    static (int Level, long Progress) Earns(uint package, long xp)
    {
        using var scratch = ProfileStore.Open(null, "starter");
        var earned = default(WeaponMastery.Earned);
        scratch.TryChange((progression, inventory) => { earned = WeaponMastery.Earn(WeaponMastery.Vanilla(package)!, progression, inventory, xp); return true; });
        return (earned!.Level, earned.Progress);
    }

    public static void Run(string root, Action<bool, string> check)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "coop-rewards-" + Guid.NewGuid().ToString("N")[..8])).FullName;
        var rewards = Path.Combine(folder, MissionRewardTable.FileName);
        File.WriteAllText(rewards, FirstTable);
        var network = new InMemoryNetwork();
        var log = new ConcurrentQueue<string>();
        using var host = new Machine(network, HostId, log);
        using var first = new Machine(network, FirstId, log, rewards);
        using var second = new Machine(network, SecondId, log);
        using var outsider = new Machine(network, OutsiderId, log);

        host.Lobby.FromLocal(MultiplayerTests.Create("c1", HostId));
        host.Inbox.TryTake(out var created, TimeSpan.FromSeconds(5));
        var connection = created!.Text(4);
        first.Lobby.FromLocal(MultiplayerTests.Join("j1", FirstId, connection));
        second.Lobby.FromLocal(MultiplayerTests.Join("j2", SecondId, connection));
        check(Eventually(() => host.Lobby.InHostedLobby(FirstId) && host.Lobby.InHostedLobby(SecondId) &&
            first.Lobby.HostsJoinedLobby(HostId) && second.Lobby.HostsJoinedLobby(HostId)), "Co-op rewards: both joiners are in the host's lobby.");
        var clock = DateTime.UtcNow;
        DateTime Later() => clock = clock.AddSeconds(20);
        bool Owes(ulong guest) => OwedBy(host.Relay, HostId).Any(delivery => delivery.Guest == guest);
        int Count(string text) => log.Count(line => line.Contains(text, StringComparison.Ordinal));
        void Send(Machine from, ulong to, Frame frame) => from.Link.Send(to, frame.Encode(), reliable: true);

        // The host finishes a won D4 mission. The joiners' backends never see it. The first pays its own player from its own
        // table (D4: 11 medals, 1000 XP, 5000 requisition), the second from the defaults, both with the squad's samples
        // (37 + 0 common, 30 + 4 rare, 6 + 0 super) and the weapon that player's own entry names.
        var hostBefore = host.Now();
        var firstBefore = first.Now();
        var secondBefore = second.Now();
        var m1 = Guid.NewGuid().ToString();
        host.End(m1, 4, true, 2, Player(HostId, Loot(Common, 37) + "," + Loot(Rare, 30) + "," + Loot(Super, 6), OtherWeapon),
            Player(FirstId, Loot(Rare, 4), Liberator), Player(SecondId, "", Liberator));
        var standard = Pays(Standard, true, 2, 37, 34, 6);
        var custom = Pays(Custom, true, 2, 37, 34, 6);
        check(host.Now() - hostBefore == standard, "The host was not paid its own mission: " + (host.Now() - hostBefore));
        check(Eventually(() => first.Now() - firstBefore == custom), "The first joiner was not paid from its own table: " + (first.Now() - firstBefore));
        check(Eventually(() => second.Now() - secondBefore == standard), "The second joiner was not paid from the defaults: " + (second.Now() - secondBefore));
        check(first.Mastery(Liberator) == Earns(Liberator, custom.Experience) && second.Mastery(Liberator) == Earns(Liberator, standard.Experience),
            "A joiner's weapon did not earn the XP its own settings pay.");
        check(first.Mastery(OtherWeapon) == null && host.Mastery(Liberator) == null, "A weapon earned on a profile whose player did not carry it.");
        check(Eventually(() => !Owes(FirstId) && !Owes(SecondId) && host.Store.PendingRewards() == null), "The host kept deliveries both joiners had acknowledged.");

        // A retried Mission/end and a replayed frame pay nothing more; the same new mission from many threads pays once.
        host.End(m1, 4, true, 2, Player(HostId, "", OtherWeapon), Player(FirstId, "", Liberator), Player(SecondId, "", Liberator));
        Parallel.For(0, 8, _ => first.Share.FromPeer(HostId, Settled(HostId, FirstId, m1, 4, "1", 2, 37, 34, 6, Liberator.ToString(CultureInfo.InvariantCulture))));
        Thread.Sleep(300);
        check(host.Now() - hostBefore == standard && first.Now() - firstBefore == custom && second.Now() - secondBefore == standard, "A retried mission or a replayed frame paid again.");
        firstBefore = first.Now();
        var m2 = Guid.NewGuid().ToString();
        Parallel.For(0, 8, _ => first.Share.FromPeer(HostId, Settled(HostId, FirstId, m2, 4, "1", 0, 0, 0, 0)));
        check(first.Now() - firstBefore == Pays(Custom, true, 0), "A mission seen from many threads at once paid " + (first.Now() - firstBefore));

        // A defeat pays half the XP and the objectives, no medals or requisition, and the samples.
        firstBefore = first.Now();
        host.End(Guid.NewGuid().ToString(), 4, false, 1, Player(HostId, Loot(Common, 5), OtherWeapon), Player(FirstId, "", Liberator));
        check(Eventually(() => first.Now() - firstBefore == Pays(Custom, false, 1, common: 5)), "A lost mission paid a joiner what a won one does: " + (first.Now() - firstBefore));

        // A joiner whose profile cannot be saved answers nothing; the host keeps the delivery and sends it again.
        var pay = first.Relay.Credit!;
        first.Relay.Credit = _ => throw new IOException("the disk is full");
        firstBefore = first.Now();
        host.End(Guid.NewGuid().ToString(), 4, true, 0, Player(HostId, "", OtherWeapon), Player(FirstId, "", Liberator));
        check(Eventually(() => Count("not taken: the disk is full") == 1) && Owes(FirstId) && first.Now() == firstBefore, "A joiner that could not save was paid, or the host forgot it.");
        first.Relay.Credit = pay;
        host.Share.Retry(Later());
        check(Eventually(() => first.Now() - firstBefore == Pays(Custom, true, 0) && !Owes(FirstId)), "The host's retry did not pay the joiner whose save failed, or the delivery stayed.");

        // A frame lost in the network is sent again every 15 s until the joiner answers.
        first.Lose = frame => frame.Type == CoopRewardShare.FrameType;
        firstBefore = first.Now();
        var m3 = Guid.NewGuid().ToString();
        host.End(m3, 4, true, 1, Player(HostId, "", OtherWeapon), Player(FirstId, Loot(Super, 2), Liberator));
        check(Eventually(() => Count($"told {FirstId} of mission {m3}") == 1) && Owes(FirstId), "The host did not send the mission, or kept no delivery for it.");
        host.Share.Retry(clock);
        Thread.Sleep(300);
        check(Count($"told {FirstId} of mission {m3}") == 1 && first.Now() == firstBefore, "The host sent again before 15 s passed, or a frame that was lost paid the joiner.");
        host.Share.Retry(Later());
        check(Eventually(() => Count($"told {FirstId} of mission {m3}") == 2) && first.Now() == firstBefore, "The host did not send again after 15 s.");
        first.Lose = null;
        host.Share.Retry(Later());
        check(Eventually(() => first.Now() - firstBefore == Pays(Custom, true, 1, super: 2) && !Owes(FirstId)), "A mission was not paid once its frame got through, or the delivery stayed.");

        // An acknowledgement lost in the network: the joiner is paid once, and answers again when the host sends again.
        host.Lose = frame => frame.Type == CoopRewardShare.AckType;
        secondBefore = second.Now();
        host.End(Guid.NewGuid().ToString(), 4, true, 0, Player(HostId, "", OtherWeapon), Player(SecondId, "", Liberator));
        check(Eventually(() => second.Now() - secondBefore == Pays(Standard, true, 0)), "A joiner was not paid when its answer would be lost.");
        Thread.Sleep(300);
        check(Owes(SecondId), "The host forgot a delivery nothing had answered.");
        host.Lose = null;
        host.Share.Retry(Later());
        check(Eventually(() => !Owes(SecondId)) && second.Now() - secondBefore == Pays(Standard, true, 0), "A mission paid twice when its answer was lost, or the delivery stayed.");

        // A joiner who is a stranger to the host is paid and answers like any other: the host's test is the lobby, not Steam.
        network.Strangers.Add(SecondId);
        secondBefore = second.Now();
        var m5 = Guid.NewGuid().ToString();
        host.End(m5, 4, true, 1, Player(HostId, Loot(Common, 3), OtherWeapon), Player(SecondId, "", Liberator));
        check(Eventually(() => second.Now() - secondBefore == Pays(Standard, true, 1, common: 3)), "A joiner that is not a Steam friend of the host was not paid: " + (second.Now() - secondBefore));
        check(Eventually(() => !Owes(SecondId) && Count($"{SecondId} has mission {m5}") == 1), "The host did not take the answer of a joiner that is not a Steam friend.");
        network.Strangers.Remove(SecondId);

        // A mission pays once after the profile's short history (the last 64 paid missions) has rolled over: a frame sent
        // again, and the host's own Mission/end sent again, find the mission's receipt. The receipt lasts 30 days.
        firstBefore = first.Now();
        var m6 = Guid.NewGuid().ToString();
        var report6 = new[] { Player(HostId, "", OtherWeapon), Player(FirstId, "", Liberator) };
        host.End(m6, 4, true, 0, report6);
        check(Eventually(() => first.Now() - firstBefore == Pays(Custom, true, 0) && !Owes(FirstId)), "A mission to be replayed after a rollover was not paid: " + (first.Now() - firstBefore));
        bool Remembers(Machine machine) => machine.Store.Current()["progression"]!["paidMissions"]!.AsArray().Any(id => id?.ToString() == m6);
        void Roll(Machine machine) { for (var i = 0; i < ProfileStore.PaidMissionsKept; i++) machine.Store.ApplyMissionRewards(0, new Dictionary<uint, long>(), Guid.NewGuid().ToString()); }
        Roll(first);
        Roll(host);
        check(!Remembers(first) && !Remembers(host), "The short history still held the mission after 64 others: the rollover test shows nothing.");
        firstBefore = first.Now();
        hostBefore = host.Now();
        Send(host, FirstId, Settled(HostId, FirstId, m6, 4, "1", 0, 0, 0, 0, Liberator.ToString(CultureInfo.InvariantCulture)));
        check(Eventually(() => Count($"mission {m6} already paid here") == 1) && first.Now() == firstBefore, "A frame sent again after the short history rolled over paid again: " + (first.Now() - firstBefore));
        host.End(m6, 4, true, 0, report6);
        Thread.Sleep(300);
        check(host.Now() == hostBefore && !Owes(FirstId) && first.Now() == firstBefore, "A Mission/end sent again after the short history rolled over paid the host again, or queued a delivery.");
        first.Store.TryChange((progression, _) => { progression["coopRewardReceipts"]![m6] = DateTime.UtcNow.AddDays(-1).Ticks; return true; });
        Send(host, FirstId, Settled(HostId, FirstId, m6, 4, "1", 0, 0, 0, 0));
        check(Eventually(() => first.Now() - firstBefore == Pays(Custom, true, 0)), "A receipt past its 30 days still refused the mission.");
        check(long.Parse(first.Store.Current()["progression"]!["coopRewardReceipts"]![m6]!.ToJsonString(), CultureInfo.InvariantCulture) > DateTime.UtcNow.AddDays(29).Ticks,
            "The receipt was not written again, for 30 days, after it ran out.");

        // A player in the report who is not in a lobby hosted here is not told, and nothing waits for them.
        var outsiderBefore = outsider.Now();
        host.End(Guid.NewGuid().ToString(), 4, true, 0, Player(HostId, "", OtherWeapon), Player(OutsiderId, "", Liberator));
        Thread.Sleep(300);
        check(OwedBy(host.Relay, HostId).Count == 0 && outsider.Now() == outsiderBefore, "A player outside the lobby was paid, or has a delivery.");

        // A joiner takes a mission only from the host of the lobby it joined, naming it, within what a mission gives.
        firstBefore = first.Now();
        var forged = Guid.NewGuid().ToString();
        var sent = 0;
        var dropped = Count("dropped a malformed mission");
        void Forge(Frame frame) { sent++; Send(host, FirstId, frame); }
        Send(second, FirstId, Settled(SecondId, FirstId, forged, 4, "1", 0, 0, 0, 0));
        check(Eventually(() => Count("does not host a lobby this one joined") == 1), "A mission from a joiner that does not host the lobby was not refused.");
        Forge(Settled(HostId, FirstId, "", 4, "1", 0, 0, 0, 0));
        Forge(Settled(HostId, FirstId, "not-a-guid", 4, "1", 0, 0, 0, 0));
        Forge(Settled(HostId, FirstId, forged.ToUpperInvariant(), 4, "1", 0, 0, 0, 0));
        Forge(Settled(HostId, FirstId, Guid.Empty.ToString(), 4, "1", 0, 0, 0, 0));
        Forge(Settled(SecondId, FirstId, forged, 4, "1", 0, 0, 0, 0));
        Forge(Settled(HostId, SecondId, forged, 4, "1", 0, 0, 0, 0));
        Forge(Settled(HostId, FirstId, forged, 12, "1", 0, 0, 0, 0));
        Forge(Settled(HostId, FirstId, forged, -1, "1", 0, 0, 0, 0));
        Forge(Settled(HostId, FirstId, forged, 4, "2", 0, 0, 0, 0));
        Forge(Settled(HostId, FirstId, forged, 4, "1", 21, 0, 0, 0));
        Forge(Settled(HostId, FirstId, forged, 4, "1", 0, -5, 0, 0));
        Forge(Settled(HostId, FirstId, forged, 4, "1", 0, 501, 0, 0));
        Forge(Settled(HostId, FirstId, forged, 4, "1", 0, 0, 251, 0));
        Forge(Settled(HostId, FirstId, forged, 4, "1", 0, 0, 0, 101));
        Forge(Settled(HostId, FirstId, forged, 4, "1", 0, 0, 0, 0, "7", "7"));
        Forge(Settled(HostId, FirstId, forged, 4, "1", 0, 0, 0, 0, "0"));
        Forge(Settled(HostId, FirstId, forged, 4, "1", 0, 0, 0, 0, Enumerable.Range(1, 16).Select(i => i.ToString(CultureInfo.InvariantCulture)).ToArray()));
        Forge(new Frame(CoopRewardShare.FrameType).Add(HostId.ToString(CultureInfo.InvariantCulture)).Add(FirstId.ToString(CultureInfo.InvariantCulture)).Add(forged).Add(4).Add("1").Add(0).Add(0).Add(0).Add(0));
        check(Eventually(() => Count("dropped a malformed mission") - dropped == sent), $"Not every forged or out-of-range mission was dropped ({Count("dropped a malformed mission") - dropped} of {sent}).");
        check(first.Now() == firstBefore, "A forged or out-of-range mission was paid.");

        // Steam friendship is not asked: a host that is a stranger to this machine is believed when it hosts the lobby this
        // machine joined and the mission is in range.
        network.Strangers.Add(HostId);
        Forge(Settled(HostId, FirstId, forged, 4, "1", 0, 0, 0, 0));
        check(Eventually(() => first.Now() - firstBefore == Pays(Custom, true, 0)), "A mission in range from a host that is not a Steam friend was not paid: " + (first.Now() - firstBefore));
        network.Strangers.Remove(HostId);

        // A joiner that never answers is given up on after a week (last: it moves the retry clock past it).
        first.Lose = frame => frame.Type == CoopRewardShare.FrameType;
        firstBefore = first.Now();
        var m4 = Guid.NewGuid().ToString();
        host.End(m4, 4, true, 0, Player(HostId, "", OtherWeapon), Player(FirstId, "", Liberator));
        check(Eventually(() => Owes(FirstId)), "The host kept no delivery for a joiner that did not answer.");
        host.Share.Retry(DateTime.UtcNow.AddDays(CoopRewardRelay.KeptDays + 1));
        check(Eventually(() => !Owes(FirstId) && Count($"gave up on {FirstId} for mission {m4}") == 1) && first.Now() == firstBefore, "A delivery past its week was kept, or paid.");
        first.Lose = null;

        Persistence(root, check);
        Directory.Delete(folder, recursive: true);
    }

    // The host's queue is saved with its payout: it is there after a restart, it is not in what the game is served, a
    // retried Mission/end adds nothing, and a delivery is taken out once.
    static void Persistence(string root, Action<bool, string> check)
    {
        var directory = Path.Combine(root, "coop-queue-" + Guid.NewGuid().ToString("N")[..8]);
        var mission = Guid.NewGuid().ToString();
        try
        {
            using (var store = ProfileStore.Open(directory, "starter"))
            {
                var relay = new CoopRewardRelay { Eligible = guest => guest == FirstId };
                var missions = new MissionService(store, null, relay) { LocalAccount = HostId };
                var report = new[] { Player(HostId, Loot(Common, 3) + "," + Loot(Rare, 1) + "," + Loot(Super, 1), OtherWeapon), Player(FirstId, Loot(Rare, 1), Liberator), Player(SecondId, "", Liberator) };
                Ended(missions, mission, 4, true, 1, report);
                check(OwedBy(relay, HostId).Count == 1, "A host queued a delivery for a player it may not tell, or none for one it may.");
                var again = (JsonObject)Ended(missions, mission, 4, true, 1, report);
                check((long)again["experience"]! == 0 && OwedBy(relay, HostId).Count == 1, "A retried Mission/end paid again or queued again.");
                store.TryGetResponse("/Progression", out var served);
                check(store.Current()["progression"]!["coopRewards"] != null && !served.GetRawText().Contains("coopRewards", StringComparison.Ordinal) &&
                    store.Current()["progression"]!["coopRewardReceipts"]?[mission] != null && !served.GetRawText().Contains("coopRewardReceipts", StringComparison.Ordinal),
                    "The queue or the receipt is missing from the profile, or is in what the game is served.");
                var silent = new CoopRewardRelay();
                Ended(new MissionService(store, null, silent) { LocalAccount = HostId }, Guid.NewGuid().ToString(), 4, true, 0, report);
                check(OwedBy(relay, HostId).Count == 1, "A host with no way to tell joiners queued a delivery.");
            }
            using (var reopened = ProfileStore.Open(directory))
            {
                var relay = new CoopRewardRelay();
                _ = new MissionService(reopened, null, relay) { LocalAccount = HostId };
                var owed = OwedBy(relay, HostId);
                var kept = owed.Count == 1 ? owed[0] : null;
                check(kept is { Guest: FirstId, Host: HostId } && kept.Result.Mission == mission && kept.Result.Difficulty == 4 && kept.Result.Success && kept.Result.Objectives == 1 &&
                    kept.Result is { Common: 3, Rare: 2, Super: 1 } && kept.Result.Packages.Count == 1 && kept.Result.Packages[0] == Liberator && kept.Until > DateTime.UtcNow.AddDays(CoopRewardRelay.KeptDays - 1),
                    "The delivery did not survive a restart as it was.");
                check(reopened.Current()["progression"]!["coopRewardReceipts"]?[mission] != null, "The receipt did not survive a restart.");
                check(!Taken(relay, HostId, SecondId, mission) && !Taken(relay, HostId, FirstId, "other"), "A delivery was taken out by another guest's or another mission's answer.");
                check(Taken(relay, HostId, FirstId, mission) && !Taken(relay, HostId, FirstId, mission) && reopened.PendingRewards() == null && OwedBy(relay, HostId).Count == 0,
                    "An answered delivery was not taken out once.");
            }
        }
        finally { Directory.Delete(directory, recursive: true); }
    }
}
