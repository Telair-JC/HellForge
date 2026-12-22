using System.Text.Json;
using System.Text.Json.Nodes;

namespace HellForge.Core;

// The piles a mission leaves on the map.
public enum PickupKind { ForgeCredits, Medals, Requisition }

// What a pile pays (Settings > Mission Pickups). A pile takes one of its kind's amounts by its own id, at fixed odds, so the
// amounts are the player's to change and how often each comes is not. mission-pickups.json holds only the changes, so an
// amount left out follows the defaults.
public sealed class MissionPickupTable
{
    public const string FileName = "mission-pickups.json";
    // Per pile. A profile holds 250 medals and 50,000 requisition; Forge Credits have no cap, so a typing slip gets one.
    public const int MaxForgeCredits = 10_000, MaxMedals = 250, MaxRequisition = 50_000;
    public const int MaxFileBytes = 64 * 1024;

    static readonly int[][] Defaults = [[10, 20, 50, 100], [1, 2, 5], [50, 100, 200]];
    // Accelerated Pickups.
    static readonly int[][] Faster = [[25, 50, 100, 200], [2, 5, 10], [100, 250, 500]];
    // Percent of piles for each amount, in the order of Defaults.
    static readonly int[][] Odds = [[75, 17, 6, 2], [75, 20, 5], [75, 20, 5]];
    static readonly int[] Maxima = [MaxForgeCredits, MaxMedals, MaxRequisition];
    static readonly string[] Keys = ["forgeCredits", "medals", "requisition"];

    readonly int?[][] changes = [new int?[4], new int?[3], new int?[3]];

    public static string PathFor(string hostRoot) => Path.Combine(hostRoot, FileName);

    public static int Tiers(PickupKind kind) => Defaults[(int)kind].Length;
    public static int Max(PickupKind kind) => Maxima[(int)kind];
    public static int Default(PickupKind kind, int tier) => Defaults[(int)kind][tier];
    public static int Chance(PickupKind kind, int tier) => Odds[(int)kind][tier];

    // The amount a pile whose bucket (0 to 99, from its id) is given takes: the first amounts are the common ones.
    public static int TierOf(PickupKind kind, uint bucket)
    {
        var odds = Odds[(int)kind];
        var sum = 0;
        for (var tier = 0; tier < odds.Length; tier++)
            if (bucket < (sum += odds[tier])) return tier;
        return odds.Length - 1;
    }

    public int Amount(PickupKind kind, int tier) => changes[(int)kind][tier] ?? Defaults[(int)kind][tier];

    public int Pays(PickupKind kind, uint bucket) => Amount(kind, TierOf(kind, bucket));

    // An amount equal to the default, or null, is dropped, so the file holds only changes.
    public void Set(PickupKind kind, int tier, int? value)
    {
        if (tier < 0 || tier >= Tiers(kind)) throw new ArgumentOutOfRangeException(nameof(tier));
        var amount = value is { } v ? Math.Clamp(v, 0, Maxima[(int)kind]) : (int?)null;
        changes[(int)kind][tier] = amount == Defaults[(int)kind][tier] ? null : amount;
    }

    public bool IsDefault => changes.All(row => row.All(change => change == null));

    // Accelerated Pickups: the amounts raised, the odds as they are.
    public static MissionPickupTable AcceleratedPickups()
    {
        var table = new MissionPickupTable();
        for (var kind = 0; kind < Faster.Length; kind++)
            for (var tier = 0; tier < Faster[kind].Length; tier++) table.Set((PickupKind)kind, tier, Faster[kind][tier]);
        return table;
    }

    // A bad value is reported and left at its default; the rest of the file still counts.
    public static MissionPickupTable Load(string? path, Action<string>? problem = null)
    {
        var table = new MissionPickupTable();
        if (path == null || !File.Exists(path)) return table;
        try
        {
            if (new FileInfo(path).Length > MaxFileBytes) { problem?.Invoke($"{FileName} is over {MaxFileBytes / 1024} KB; the defaults are used."); return table; }
            return Parse(File.ReadAllText(path), problem);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { problem?.Invoke($"{FileName} not read ({error.Message}); the defaults are used."); return table; }
    }

    public static MissionPickupTable Parse(string json, Action<string>? problem = null)
    {
        try { return Read(JsonNode.Parse(json), problem); }
        // A repeated key is an ArgumentException, and it surfaces only when the object is walked, so the walk is in the try too.
        catch (Exception error) when (error is JsonException or ArgumentException)
        {
            problem?.Invoke($"{FileName} is not valid JSON ({error.Message}); the defaults are used.");
            return new MissionPickupTable();
        }
    }

    static MissionPickupTable Read(JsonNode? root, Action<string>? problem)
    {
        var table = new MissionPickupTable();
        if (root is not JsonObject top) { if (root != null) problem?.Invoke($"{FileName} is not an object; the defaults are used."); return table; }
        foreach (var (section, node) in top)
        {
            var kind = Array.IndexOf(Keys, section);
            if (kind >= 0 && node is JsonObject amounts) ReadAmounts((PickupKind)kind, amounts, table, problem);
            else problem?.Invoke($"{FileName}: \"{section}\" is not forgeCredits, medals or requisition with amounts; skipped.");
        }
        return table;
    }

    static void ReadAmounts(PickupKind kind, JsonObject amounts, MissionPickupTable table, Action<string>? problem)
    {
        var (section, max) = (Keys[(int)kind], Maxima[(int)kind]);
        foreach (var (key, value) in amounts)
        {
            if (!int.TryParse(key, out var number) || number < 1 || number > Tiers(kind))
            {
                problem?.Invoke($"{FileName}: {section} \"{key}\" is not an amount from 1 to {Tiers(kind)}; skipped.");
                continue;
            }
            if (value is not JsonValue plain || !plain.TryGetValue<long>(out var amount) || amount < 0)
            {
                problem?.Invoke($"{FileName}: {section} {key} is not a whole number from 0; the default is used.");
                continue;
            }
            if (amount > max) problem?.Invoke($"{FileName}: {section} {key} {amount} is over {max}; {max} is used.");
            table.Set(kind, number - 1, (int)Math.Min(amount, max));
        }
    }

    // The amounts are numbered from 1 in the order of the boxes: the commonest first.
    public string ToJson()
    {
        var top = new JsonObject();
        for (var kind = 0; kind < changes.Length; kind++)
        {
            var amounts = new JsonObject();
            for (var tier = 0; tier < changes[kind].Length; tier++)
                if (changes[kind][tier] is { } amount) amounts[(tier + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)] = amount;
            if (amounts.Count > 0) top[Keys[kind]] = amounts;
        }
        return top.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n";
    }

    // Through a temporary file, so a session that starts meanwhile never reads half of one.
    public void Save(string path)
    {
        if (IsDefault) { if (File.Exists(path)) File.Delete(path); return; }
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, ToJson());
        File.Move(temporary, path, overwrite: true);
    }
}
