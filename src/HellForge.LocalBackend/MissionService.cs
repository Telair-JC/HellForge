using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using HellForge.Core;

namespace HellForge.LocalBackend;

// Local operation and mission lifecycle. Request and reply shapes were decoded from the client:
//   POST /Operation/Create          0xaa641804  body {operations:[{id, seed, warId, planetIndex, campaignId, type,
//                                               difficulty, race, ...missions}]}, reply {operations:[{id, rewards, backupRewards}]} (parser 0x105d9d0)
//   POST /Operation/Mission/Start   0xc50b20e7  reply {missionId: string} (parser 0x107d980)
//   POST /Operation/Mission/end     0x1e555ea6  body from 0x11e9680 (missionSuccess, difficultyType, objectives,
//                                               lootedItems, heavyLootedItems, ...), reply parsed by 0x105e3e0/0x105e6b0
//   POST /Operation/Mission/Activity 0x385dc715 builder 0x12c2940 {missionId, activityId32, objectId, participants:[account
//                                               ids], gmiStr}, sent once every player confirmed a pickup; reply {rewards:[
//                                               {platformAccountId: string, rewards:[{mixId, amount}] (15 at most)}]} (parsers
//                                               0x105e010, 0x105e190, 0x1044660). The client adds the local player's entry
//                                               (0x1370a20) and forwards each other one to that player's game (0xA0823945).
//   POST /Operation/Mission/SetMaxRewards, POST /Operation/Abandon: no reply fields are read.
//   POST /Progression/inventory/consume  0xeea479dc  body {consumedItems:[{mixId, amount}]} sent as a mission ends (the
//                                               dispatcher has no reply case for it): acknowledged, nothing taken.
// Rewards are local rules, not Arrowhead's: XP by difficulty, success and objectives; requisition; medals for a won
// mission; looted samples as the client reports them. Level 11 (a mod's, native/mod-loader/difficulty.c) pays half as much
// XP and medals again as level 10. Each mission id is paid once (ProfileStore.ApplyMissionRewards). Mastery: docs/internals.md.
public sealed class MissionService
{
    public const uint RequisitionMixId = 0xD7150EEC;
    // The medals a player holds and spends on warbond pages (every warbond's medalsConsumableMixId; catalogue maxCap 250).
    public const uint MedalsMixId = 1276729503;
    // The "medals" reward item the live server names in its rewards (major orders, medal packages); the client turns it
    // into MedalsMixId when it adds it (game.dll 0x136efa8). Shown on the operation's reward card.
    public const uint MedalRewardMixId = 0x3584C850;
    // The player's mission rewards (Settings > Mission Rewards); the defaults without a file.
    public MissionRewardSource? RewardSettings { get; init; }
    MissionRewardTable RewardTable => RewardSettings?.Current ?? new MissionRewardTable();
    // The player's pile amounts (Settings > Mission Pickups); the defaults without a file.
    public MissionPickupSource? PickupSettings { get; init; }
    MissionPickupTable PickupTable => PickupSettings?.Current ?? new MissionPickupTable();

    readonly ProfileStore profile;
    readonly ConcurrentDictionary<long, int> operationDifficulty = new();
    readonly PickupRelay? pickups;
    readonly CoopRewardRelay? coop;

    // This session's mod weapons, set by LocalBackend: their packages earn too.
    public RegisteredItems? Registered { get; init; }
    // The player's Steam account, which picks them out of a report that lists the whole squad; set by the backend's program.
    public ulong? LocalAccount { get; init; }

    public MissionService(ProfileStore profile, PickupRelay? pickups = null, CoopRewardRelay? coop = null)
    {
        this.profile = profile;
        this.pickups = pickups;
        this.coop = coop;
        if (pickups != null) pickups.Credit = Credit;
        if (coop != null)
        {
            coop.Credit = PaySettled;
            coop.Owed = host => CoopRewardOutbox.Read(profile.PendingRewards(), host).ToList();
            coop.Settle = (host, guest, mission) => CoopRewardOutbox.Remove(profile, host, guest, mission);
        }
    }

    // The HellForge war, told of each mission (HellForgeWar); its reports never change a reply.
    public HellForgeWar? Reports { get; init; }

    public static bool Handles(string path) => path is "/Operation/Create" or "/Operation/Abandon" or "/Operation/Mission/Start"
        or "/Operation/Mission/end" or "/Operation/Mission/Activity" or "/Operation/Mission/SetMaxRewards" or "/Progression/inventory/consume";

    public (JsonNode Reply, string Outcome) Handle(string path, JsonElement body)
    {
        var answer = Answer(path, body);
        // after the reply is made, so a report can neither delay nor change it (each runs in the background)
        switch (path)
        {
            case "/Operation/Create": Reports?.OperationsCreated(body); break;
            case "/Operation/Mission/Start": Reports?.MissionStarted(body, (string)answer.Reply["missionId"]!); break;
            case "/Operation/Mission/end": Reports?.MissionEnded(body); break;
            case "/Operation/Abandon": Reports?.OperationAbandoned(body); break;
        }
        return answer;
    }

    (JsonNode Reply, string Outcome) Answer(string path, JsonElement body) => path switch
    {
        "/Operation/Create" => (Create(body), "operation_created"),
        "/Operation/Mission/Start" => (new JsonObject { ["missionId"] = Guid.NewGuid().ToString() }, "mission_started"),
        "/Operation/Mission/end" => (End(body), "mission_ended"),
        "/Operation/Mission/Activity" => (Activity(body), "mission_activity"),
        "/Progression/inventory/consume" => (new JsonObject(), "items_consumed"),
        _ => (new JsonObject(), "acknowledged")
    };

    // The pickups' activities (hash32 of "mission_activity_<type>", set at spawn by 0x593d30): a Super Credits pile (Forge
    // Credits), medals and requisition slips.
    public const uint ForgeCreditsActivity = 0x7F8FCE26, MedalsActivity = 0x0A2ECD4E, RequisitionActivity = 0x7549A744;
    // What a pile pays: the item the profile holds (medals as MedalsMixId), the one the reply names (medals as the reward
    // item MedalRewardMixId, which the client turns into its medals) and the amount; null for another activity.
    (uint Held, uint Shown, long Amount)? PileOf(uint activity, long pile) => activity switch
    {
        ForgeCreditsActivity => (PaidContentSet.ForgeCreditsWallet, PaidContentSet.ForgeCreditsWallet, Rewards.ForgeCredits(pile, PickupTable)),
        MedalsActivity => (MedalsMixId, MedalRewardMixId, Rewards.MedalPickup(pile, PickupTable)),
        RequisitionActivity => (RequisitionMixId, RequisitionMixId, Rewards.RequisitionPickup(pile, PickupTable)),
        _ => null
    };

    // For the pickups log: which machine's amount paid a pile, which a player compares with what the game shows.
    void NotePile(uint activity, long pile, long amount, string how) =>
        PickupSettings?.Note($"{(activity == ForgeCreditsActivity ? "Forge Credits" : activity == MedalsActivity ? "Medals" : "Requisition")} pile {pile}: this machine's amount {amount} paid ({how}).");

    // A pickup: every participant gets the same amount, as on the live game. This profile is credited here, once per pile
    // (ProfileStore.ApplyPickup), and the other participants' backends through multiplayer (PickupRelay); the reply names
    // what the client adds, and the client forwards the others' entries to their games.
    JsonObject Activity(JsonElement body)
    {
        var rewards = new JsonArray();
        if (body.ValueKind != JsonValueKind.Object || !TryInt(body, "activityId32", out var activity) || !TryInt(body, "objectId", out var pile))
            return new JsonObject { ["rewards"] = rewards };
        var mission = body.TryGetProperty("missionId", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString()! : "";
        if (PileOf((uint)activity, pile) is not { } paid || !profile.ApplyPickup(mission, pile, paid.Held, paid.Amount))
            return new JsonObject { ["rewards"] = rewards };
        var accounts = Participants(body);
        NotePile((uint)activity, pile, paid.Amount, $"this game picked it up; the reply names it for {accounts.Count}");
        foreach (var account in accounts)
            rewards.Add((JsonNode)new JsonObject
            {
                ["platformAccountId"] = account.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["rewards"] = new JsonArray((JsonNode)new JsonObject { ["mixId"] = paid.Shown, ["amount"] = paid.Amount })
            });
        pickups?.OnPaid(new PickupRelay.Pickup(mission, pile, (uint)activity, accounts));
        return new JsonObject { ["rewards"] = rewards };
    }

    // The request's participants: account ids as numbers or decimal strings, each once, 16 at most.
    static List<ulong> Participants(JsonElement body)
    {
        var accounts = new List<ulong>();
        if (!body.TryGetProperty("participants", out var participants) || participants.ValueKind != JsonValueKind.Array) return accounts;
        foreach (var participant in participants.EnumerateArray().Take(16))
            if (participant.ValueKind is JsonValueKind.Number or JsonValueKind.String &&
                ulong.TryParse(participant.ValueKind == JsonValueKind.String ? participant.GetString() : participant.GetRawText(),
                    System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var account) && !accounts.Contains(account))
                accounts.Add(account);
        return accounts;
    }

    // A pile a friend's backend paid: this profile gets the amount worked out here from the pile and this player's amounts, once.
    bool Credit(PickupRelay.Pickup pickup)
    {
        if (PileOf(pickup.Activity, pickup.Pile) is not { } paid || !profile.ApplyPickup(pickup.Mission, pickup.Pile, paid.Held, paid.Amount)) return false;
        NotePile(pickup.Activity, pickup.Pile, paid.Amount, "another player's game picked it up");
        return true;
    }

    JsonObject Create(JsonElement body)
    {
        var operations = new JsonArray();
        if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("operations", out var list) && list.ValueKind == JsonValueKind.Array)
            foreach (var operation in list.EnumerateArray())
            {
                if (!TryInt(operation, "id", out var id)) continue;
                var level = TryInt(operation, "difficulty", out var difficulty) ? (int)difficulty : 1;
                operationDifficulty[id] = level;
                // The planet card's reward: the medals the operation's missions pay when all are won (parser 0x10558f0).
                var missions = operation.TryGetProperty("missions", out var listed) && listed.ValueKind == JsonValueKind.Array ? listed.GetArrayLength() : 0;
                var medals = RewardTable.For(level).Medals * Math.Max(1, missions);
                operations.Add((JsonNode)new JsonObject
                {
                    ["id"] = id,
                    ["rewards"] = new JsonArray((JsonNode)new JsonObject { ["type"] = 1, ["id32"] = MedalRewardMixId, ["amount"] = medals, ["isFullReward"] = true }),
                    ["backupRewards"] = new JsonArray()
                });
            }
        return new JsonObject { ["operations"] = operations };
    }

    JsonObject End(JsonElement body)
    {
        var success = FindBool(body, "missionSuccess") ?? FindBool(body, "succeeded") ?? false;
        var difficulty = (int)(FindInt(body, "difficultyType") ?? (FindInt(body, "operationId") is { } op &&
            operationDifficulty.TryGetValue(op, out var known) ? known : 1));
        var objectives = CountSucceededObjectives(body);
        var reward = RewardTable.For(difficulty);
        var experience = Rewards.Earned(reward.Experience, success, objectives);
        var looted = SumItems(body, "lootedItems");
        var heavy = SumItems(body, "heavyLootedItems");
        var requisition = success ? reward.Requisition : 0;
        var medals = success ? reward.Medals : 0;
        var grants = new Dictionary<uint, long>();
        foreach (var source in new[] { looted, heavy })
            foreach (var (mix, amount) in source) grants[mix] = grants.GetValueOrDefault(mix) + amount;
        if (requisition > 0) grants[RequisitionMixId] = grants.GetValueOrDefault(RequisitionMixId) + requisition;
        if (medals > 0) grants[MedalsMixId] = grants.GetValueOrDefault(MedalsMixId) + medals;
        static JsonArray Items(Dictionary<uint, long> items) =>
            new(items.Select(item => (JsonNode?)new JsonObject { ["mixId"] = item.Key, ["amount"] = item.Value }).ToArray());
        var rewards = new JsonArray();
        if (requisition > 0) rewards.Add((JsonNode)new JsonObject { ["mixId"] = RequisitionMixId, ["amount"] = requisition });
        if (medals > 0) rewards.Add((JsonNode)new JsonObject { ["mixId"] = MedalsMixId, ["amount"] = medals });
        // A retried end (its reply was lost) is answered with nothing earned: the first one paid.
        var missionId = FindString(body, "missionId");
        var player = LocalParticipant(body);
        var tracks = ReportedTracks(player);
        var updates = new JsonArray();
        var owed = Owed(body, missionId, difficulty, success, objectives, grants);
        var paid = profile.ApplyMissionRewards(experience, grants, missionId, (progression, inventory) =>
        {
            foreach (var track in tracks)
            {
                var earned = WeaponMastery.Earn(track, progression, inventory, experience, id => profile.Grantable(id, inventory));
                var update = new JsonObject { ["id32"] = earned.Package, ["level"] = earned.Level, ["progress"] = earned.Progress };
                if (player is { } participant && participant.TryGetProperty("platformAccountId", out var account) && account.ValueKind == JsonValueKind.String)
                    update["platformAccountId"] = account.GetString();
                updates.Add((JsonNode)update);
            }
            CoopRewardOutbox.Enqueue(progression, owed);
        });
        if (paid && owed.Count > 0) coop?.OnQueued(owed);
        if (!paid)
        {
            experience = 0;
            looted.Clear();
            rewards.Clear();
        }
        return new JsonObject
        {
            ["operationId"] = FindInt(body, "operationId") ?? 0, ["missionIndex"] = FindInt(body, "missionIndex") ?? 0,
            ["missionId"] = missionId ?? "", ["experience"] = experience, ["multipliers"] = new JsonArray(),
            ["badges"] = new JsonArray(), ["campaignWon"] = false, ["impact"] = 0, ["othersImpactPlanet"] = 0,
            ["othersImpactCommunityTarget"] = 0, ["othersImpactPlanetEvent"] = 0, ["progressionPackageUpdates"] = updates,
            // Heavy loot is granted above, but its reply list wants {id32, rewards: [...]} per heavy item (parser 0x105e6b0;
            // {mixId, amount} there made the client refuse the whole reply), and which id32 is not known yet.
            ["lootedItemRewards"] = Items(looted), ["lootedHeavyItemRewards"] = new JsonArray(),
            ["rewards"] = rewards,
            ["repeatingPlayer"] = false
        };
    }

    // This player's entry of the report: the one with their account, else the first. A host's report lists every player, its
    // own first (captured); a joiner's backend gets no report of its own, so the host's tells it (CoopRewardRelay).
    JsonElement? LocalParticipant(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("participants", out var participants) || participants.ValueKind != JsonValueKind.Array) return null;
        JsonElement? first = null;
        foreach (var participant in participants.EnumerateArray().Where(p => p.ValueKind == JsonValueKind.Object))
        {
            first ??= participant;
            if (LocalAccount is { } account && participant.TryGetProperty("platformAccountId", out var id) && id.ValueKind == JsonValueKind.String &&
                id.GetString() == account.ToString(System.Globalization.CultureInfo.InvariantCulture)) return participant;
        }
        return first;
    }

    // The packages reported for a player, each once, that can earn: a weapon's, or a mod weapon's the player may have. The
    // client's list holds 15, and it names one today.
    List<MasteryTrack> ReportedTracks(JsonElement? participant)
    {
        var tracks = new List<MasteryTrack>();
        if (participant is not { } player || !player.TryGetProperty("progressedPackages", out var packages) || packages.ValueKind != JsonValueKind.Array) return tracks;
        foreach (var package in packages.EnumerateArray())
        {
            if (!TryInt(package, "id32", out var id) || id is <= 0 or > uint.MaxValue || tracks.Count == MaxPackageUpdates || tracks.Any(t => t.Package == id)) continue;
            if (TrackFor((uint)id) is { } track) tracks.Add(track);
        }
        return tracks;
    }

    // The package's track when it can earn: a weapon's, or a mod weapon's the player may have.
    MasteryTrack? TrackFor(uint id)
    {
        if (WeaponMastery.Vanilla(id) is { } vanilla && WeaponMastery.IsWeapon(vanilla)) return vanilla;
        return Registered?.Track(id) is { } copy && !Registered.IsLeftOut(copy.Item!) ? copy : null;
    }

    // The package ids a player's entry of the report names, each once, 15 at most.
    static List<uint> ReportedPackages(JsonElement player)
    {
        var ids = new List<uint>();
        if (!player.TryGetProperty("progressedPackages", out var packages) || packages.ValueKind != JsonValueKind.Array) return ids;
        foreach (var package in packages.EnumerateArray())
            if (TryInt(package, "id32", out var id) && id is > 0 and <= uint.MaxValue && ids.Count < MaxPackageUpdates && !ids.Contains((uint)id)) ids.Add((uint)id);
        return ids;
    }

    // What this host owes each other player in its report, for the ones it may tell now (CoopRewardRelay.Eligible): the
    // mission's facts, the squad's samples, and that player's own packages. Nothing when this machine is not in the report.
    IReadOnlyList<CoopRewardRelay.Delivery> Owed(JsonElement body, string? mission, int difficulty, bool success, int objectives, Dictionary<uint, long> grants)
    {
        if (coop?.Eligible is not { } eligible || LocalAccount is not { } host || mission == null || body.ValueKind != JsonValueKind.Object ||
            !body.TryGetProperty("participants", out var players) || players.ValueKind != JsonValueKind.Array) return [];
        var squad = new Dictionary<ulong, List<uint>>();
        foreach (var player in players.EnumerateArray().Take(16))
            if (player.ValueKind == JsonValueKind.Object && player.TryGetProperty("platformAccountId", out var account) && account.ValueKind == JsonValueKind.String &&
                ulong.TryParse(account.GetString(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id) && id != 0 && !squad.ContainsKey(id))
                squad[id] = ReportedPackages(player);
        if (!squad.ContainsKey(host)) return [];
        var level = Math.Clamp(difficulty, 0, MissionRewardTable.LastDifficulty);
        var until = DateTime.UtcNow.AddDays(CoopRewardRelay.KeptDays);
        var owed = new List<CoopRewardRelay.Delivery>();
        foreach (var (guest, packages) in squad)
        {
            if (guest == host || !eligible(guest)) continue;
            var settled = new CoopRewardRelay.Settled(mission, level, success, Math.Min(objectives, 20),
                Math.Min(grants.GetValueOrDefault(CoopRewardRelay.CommonId), CoopRewardRelay.MaxCommon),
                Math.Min(grants.GetValueOrDefault(CoopRewardRelay.RareId), CoopRewardRelay.MaxRare),
                Math.Min(grants.GetValueOrDefault(CoopRewardRelay.SuperId), CoopRewardRelay.MaxSuper), packages);
            if (settled.Valid) owed.Add(new CoopRewardRelay.Delivery(host, guest, settled, until));
        }
        return owed;
    }

    // A mission a host's backend settled for this player (CoopRewardRelay): paid from this player's own Mission Rewards, with
    // the squad's samples and the weapons the host's report named for them, once per mission. False when it was paid before.
    bool PaySettled(CoopRewardRelay.Settled settled)
    {
        var reward = RewardTable.For(settled.Difficulty);
        var experience = Rewards.Earned(reward.Experience, settled.Success, settled.Objectives);
        var grants = new Dictionary<uint, long>();
        if (settled.Success && reward.Requisition > 0) grants[RequisitionMixId] = reward.Requisition;
        if (settled.Success && reward.Medals > 0) grants[MedalsMixId] = reward.Medals;
        if (settled.Common > 0) grants[CoopRewardRelay.CommonId] = settled.Common;
        if (settled.Rare > 0) grants[CoopRewardRelay.RareId] = settled.Rare;
        if (settled.Super > 0) grants[CoopRewardRelay.SuperId] = settled.Super;
        var tracks = settled.Packages.Select(TrackFor).OfType<MasteryTrack>().ToList();
        return profile.ApplyMissionRewards(experience, grants, settled.Mission, (progression, inventory) =>
        {
            foreach (var track in tracks) WeaponMastery.Earn(track, progression, inventory, experience, id => profile.Grantable(id, inventory));
            CoopRewardOutbox.Record(progression, settled.Mission);
        });
    }

    const int MaxPackageUpdates = 15;

    public static class Rewards
    {
        public static long Experience(int difficulty, bool success, int objectives) =>
            Earned(MissionRewardTable.Default(difficulty).Experience, success, objectives);

        public static long Earned(long baseExperience, bool success, int objectives) =>
            (success ? baseExperience : baseExperience / 2) + 50L * Math.Clamp(objectives, 0, 20);

        // A pile's amount: the live game's are the server's (the client sends none), so HellForge's own. Which of its kind's
        // amounts a pile pays is fixed by its id (objectId), the same wherever it is asked; Forge Credits are mostly the first
        // of four, medals and requisition slips the first of three (MissionPickupTable has the odds and the amounts).
        public static long ForgeCredits(long pile, MissionPickupTable? table = null) => Pays(PickupKind.ForgeCredits, pile, table);
        public static long MedalPickup(long pile, MissionPickupTable? table = null) => Pays(PickupKind.Medals, pile, table);
        public static long RequisitionPickup(long pile, MissionPickupTable? table = null) => Pays(PickupKind.Requisition, pile, table);
        static long Pays(PickupKind kind, long pile, MissionPickupTable? table) => (table ?? new MissionPickupTable()).Pays(kind, Bucket(pile));
        static uint Bucket(long pile) => (uint)(unchecked((ulong)pile * 0x9E3779B97F4A7C15UL) >> 32) % 100;

        // Level 11 is a mod's (native/mod-loader/difficulty.c, HfDifficulty).
        public static long Requisition(int difficulty) => MissionRewardTable.Default(difficulty).Requisition;

        // A won mission's medals.
        public static long Medals(int difficulty) => MissionRewardTable.Default(difficulty).Medals;
    }

    static int CountSucceededObjectives(JsonElement body)
    {
        var count = 0;
        foreach (var objectives in FindAll(body, "objectives"))
            if (objectives.ValueKind == JsonValueKind.Array)
                foreach (var objective in objectives.EnumerateArray())
                    if (objective.ValueKind == JsonValueKind.Object && objective.TryGetProperty("succeeded", out var s) && s.ValueKind == JsonValueKind.True) count++;
        return count;
    }

    // What a report's loot may hold: the three sample kinds, requisition and medals. Super Credits found on a map are a
    // premium currency, and Forge Credits come from their piles (Activity), so neither is loot.
    static readonly HashSet<uint> Looted = [0xEDF6EAF5, 0xB1ED1C41, 0xDAC0E9DB, RequisitionMixId, MedalsMixId];

    static Dictionary<uint, long> SumItems(JsonElement body, string key)
    {
        var items = new Dictionary<uint, long>();
        foreach (var list in FindAll(body, key))
            if (list.ValueKind == JsonValueKind.Array)
                foreach (var item in list.EnumerateArray())
                    // Only what a mission yields (Looted): the report is the client's, so an item it names is not granted for that.
                    if (TryInt(item, "mixId", out var mix) && TryInt(item, "amount", out var amount) && mix > 0 && amount > 0 && mix <= uint.MaxValue &&
                        Looted.Contains((uint)mix))
                        items[(uint)mix] = items.GetValueOrDefault((uint)mix) + Math.Min(amount, 10_000);
        return items;
    }

    // The client's report nests per-player data; search the whole document for a key.
    static IEnumerable<JsonElement> FindAll(JsonElement node, string key)
    {
        if (node.ValueKind == JsonValueKind.Object)
            foreach (var property in node.EnumerateObject())
                foreach (var found in FindIn(property, key)) yield return found;
        else if (node.ValueKind == JsonValueKind.Array)
            foreach (var element in node.EnumerateArray())
                foreach (var nested in FindAll(element, key)) yield return nested;
    }

    // A property's value when it is the key, then the key's values inside it.
    static IEnumerable<JsonElement> FindIn(JsonProperty property, string key)
    {
        if (property.NameEquals(key)) yield return property.Value;
        foreach (var nested in FindAll(property.Value, key)) yield return nested;
    }

    static long? FindInt(JsonElement body, string key)
    {
        foreach (var value in FindAll(body, key))
            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number)) return number;
        return null;
    }

    static bool? FindBool(JsonElement body, string key)
    {
        foreach (var value in FindAll(body, key))
            if (value.ValueKind is JsonValueKind.True or JsonValueKind.False) return value.ValueKind == JsonValueKind.True;
        return null;
    }

    static string? FindString(JsonElement body, string key)
    {
        foreach (var value in FindAll(body, key))
            if (value.ValueKind == JsonValueKind.String) return value.GetString();
        return null;
    }

    static bool TryInt(JsonElement node, string key, out long value)
    {
        value = 0;
        return node.ValueKind == JsonValueKind.Object && node.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out value);
    }
}
