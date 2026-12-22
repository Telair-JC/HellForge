using HellForge.Core;

namespace HellForge.LocalBackend;

// Only the host's game reports Mission/end, so a joiner's backend never pays the mission. The host's backend tells each
// joiner's what the mission was (Multiplayer.CoopRewardShare), and that backend pays its own player from its own Mission
// Rewards. A delivery stays in the host's profile until the joiner acknowledges it (CoopRewardOutbox).
public sealed class CoopRewardRelay
{
    public const uint CommonId = 0xEDF6EAF5, RareId = 0xB1ED1C41, SuperId = 0xDAC0E9DB;
    public const int MaxPackages = 15, KeptDays = 7;
    // What an inventory holds of each sample kind; a squad cannot have found more.
    internal const long MaxCommon = 500, MaxRare = 250, MaxSuper = 100;

    // A settled mission as a joiner's backend needs it: the facts that decide a payout and never an amount, so the joiner's
    // own settings do. The samples are the squad's total. Packages are the joiner's own, from its entry of the report.
    public sealed record Settled(string Mission, int Difficulty, bool Success, int Objectives, long Common, long Rare, long Super, IReadOnlyList<uint> Packages)
    {
        public bool Valid => Guid.TryParseExact(Mission, "D", out var id) && id != Guid.Empty && id.ToString("D") == Mission &&
            Difficulty is >= 0 and <= MissionRewardTable.LastDifficulty && Objectives is >= 0 and <= 20 &&
            Common is >= 0 and <= MaxCommon && Rare is >= 0 and <= MaxRare && Super is >= 0 and <= MaxSuper &&
            Packages.Count <= MaxPackages && Packages.All(package => package != 0) && Packages.Distinct().Count() == Packages.Count;
    }

    // What a host owes one joiner, until it is acknowledged or Until passes.
    public sealed record Delivery(ulong Host, ulong Guest, Settled Result, DateTime Until);

    // Whether this machine may tell a joiner's backend now: a player in a lobby hosted here, and this machine not a joiner
    // itself. Set by multiplayer; without it nothing is queued.
    public Func<ulong, bool>? Eligible { get; set; }

    // Pays this profile for a mission a host settled, once per mission: whether it paid (false: already paid). Throws when
    // the profile cannot be saved, so the host sends it again. Set by MissionService.
    public Func<Settled, bool>? Credit { get; set; }

    // What a host still owes, and the removal of one delivery: whether it was there. Set by MissionService.
    public Func<ulong, IReadOnlyList<Delivery>>? Owed { get; set; }
    public Func<ulong, ulong, string, bool>? Settle { get; set; }

    // This host saved deliveries with its payout; they are sent now.
    public event Action<IReadOnlyList<Delivery>>? Queued;

    internal void OnQueued(IReadOnlyList<Delivery> deliveries) => Queued?.Invoke(deliveries);
}
