using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HellForge.LocalBackend;

// A host's deliveries not yet acknowledged, saved in its profile (progression.coopRewards, keyed "host/guest/mission") in
// the same change as its own payout: a crash between the two can neither pay the host and forget the joiners, nor the
// reverse. The profile served to the game leaves the section out (ProfileStore).
// A co-op mission also leaves a receipt that outlasts paidMissions' last 64: a host's frame sent again after that many other
// missions would otherwise pay a second time.
internal static class CoopRewardOutbox
{
    internal const string Section = "coopRewards";
    internal const string ReceiptSection = "coopRewardReceipts";
    // A host does not keep more than this; the oldest goes first.
    const int Kept = 64;
    // A receipt lasts a month, past any resend (a delivery is dropped after a week); the section is bounded in case a
    // profile plays many missions in that month.
    const int ReceiptDays = 30, ReceiptsKept = 512;

    static string KeyOf(CoopRewardRelay.Delivery delivery) => KeyFor(delivery.Host, delivery.Guest, delivery.Result.Mission);

    static string KeyFor(ulong host, ulong guest, string mission) =>
        string.Create(CultureInfo.InvariantCulture, $"{host}/{guest}/{mission}");

    internal static void Enqueue(JsonObject progression, IReadOnlyList<CoopRewardRelay.Delivery> deliveries)
    {
        if (deliveries.Count == 0) return;
        if (progression[Section] is not JsonObject queue) progression[Section] = queue = new JsonObject();
        foreach (var delivery in deliveries) queue[KeyOf(delivery)] = Write(delivery);
        while (queue.Count > Kept) queue.Remove(queue.First().Key);
        Record(progression, deliveries[0].Result.Mission);
    }

    // Whether this mission has a receipt that has not run out: it was paid here, or told to joiners from here.
    internal static bool Recorded(JsonObject progression, string mission) =>
        progression[ReceiptSection] is JsonObject receipts && receipts[mission] is JsonValue until &&
        until.TryGetValue<long>(out var ticks) && ticks > DateTime.UtcNow.Ticks;

    // Saved in the change that pays the mission. Receipts that ran out, or are not numbers, go with it.
    internal static void Record(JsonObject progression, string mission)
    {
        if (progression[ReceiptSection] is not JsonObject receipts) progression[ReceiptSection] = receipts = new JsonObject();
        var now = DateTime.UtcNow;
        foreach (var (key, node) in receipts.ToArray())
            if (node is not JsonValue value || !value.TryGetValue<long>(out var until) || until <= now.Ticks) receipts.Remove(key);
        receipts[mission] = now.AddDays(ReceiptDays).Ticks;
        while (receipts.Count > ReceiptsKept) receipts.Remove(receipts.First().Key);
    }

    static JsonObject Write(CoopRewardRelay.Delivery delivery)
    {
        var result = delivery.Result;
        return new JsonObject
        {
            ["host"] = delivery.Host.ToString(CultureInfo.InvariantCulture), ["guest"] = delivery.Guest.ToString(CultureInfo.InvariantCulture),
            ["mission"] = result.Mission, ["difficulty"] = (long)result.Difficulty, ["success"] = result.Success,
            ["objectives"] = (long)result.Objectives, ["common"] = result.Common, ["rare"] = result.Rare, ["super"] = result.Super,
            ["packages"] = new JsonArray(result.Packages.Select(package => (JsonNode?)JsonValue.Create((long)package)).ToArray()),
            ["until"] = delivery.Until.Ticks
        };
    }

    // This host's deliveries still in the queue; an entry that is damaged, another host's or keyed wrongly is skipped.
    internal static IEnumerable<CoopRewardRelay.Delivery> Read(JsonObject? queue, ulong host)
    {
        if (queue == null) yield break;
        foreach (var (key, node) in queue)
            if (Parse(node as JsonObject) is { } delivery && delivery.Host == host && delivery.Guest is not 0 && delivery.Guest != host &&
                delivery.Result.Valid && KeyOf(delivery) == key)
                yield return delivery;
    }

    static CoopRewardRelay.Delivery? Parse(JsonObject? entry)
    {
        if (entry == null || Text(entry, "host") is not { } hostText || Text(entry, "guest") is not { } guestText || Text(entry, "mission") is not { } mission ||
            !ulong.TryParse(hostText, NumberStyles.None, CultureInfo.InvariantCulture, out var host) ||
            !ulong.TryParse(guestText, NumberStyles.None, CultureInfo.InvariantCulture, out var guest) ||
            Number(entry, "difficulty") is not { } difficulty || Number(entry, "objectives") is not { } objectives ||
            Number(entry, "common") is not { } common || Number(entry, "rare") is not { } rare || Number(entry, "super") is not { } super ||
            Number(entry, "until") is not { } until || until < 0 || until > DateTime.MaxValue.Ticks ||
            entry["success"] is not JsonValue success || success.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False) ||
            entry["packages"] is not JsonArray list || list.Count > CoopRewardRelay.MaxPackages) return null;
        var packages = new List<uint>(list.Count);
        foreach (var node in list)
        {
            if (node is not JsonValue value || value.GetValueKind() != JsonValueKind.Number ||
                !uint.TryParse(value.ToJsonString(), NumberStyles.None, CultureInfo.InvariantCulture, out var package)) return null;
            packages.Add(package);
        }
        return new CoopRewardRelay.Delivery(host, guest,
            new CoopRewardRelay.Settled(mission, (int)Math.Clamp(difficulty, -1, 99), success.GetValueKind() == JsonValueKind.True,
                (int)Math.Clamp(objectives, -1, 99), common, rare, super, packages),
            new DateTime(until, DateTimeKind.Utc));
    }

    static string? Text(JsonObject entry, string key) =>
        entry[key] is JsonValue value && value.GetValueKind() == JsonValueKind.String && value.TryGetValue<string>(out var text) ? text : null;

    static long? Number(JsonObject entry, string key) =>
        entry[key] is JsonValue value && value.GetValueKind() == JsonValueKind.Number &&
        long.TryParse(value.ToJsonString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number) ? number : null;

    // Takes one delivery out (acknowledged, or past its time): whether it was there. Nothing is saved when it was not.
    internal static bool Remove(ProfileStore store, ulong host, ulong guest, string mission) =>
        store.TryChange((progression, _) =>
        {
            if (progression[Section] is not JsonObject queue || !queue.Remove(KeyFor(host, guest, mission))) return false;
            if (queue.Count == 0) progression.Remove(Section);
            return true;
        });
}
