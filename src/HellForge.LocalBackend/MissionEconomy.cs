using System.Text.Json;

namespace HellForge.LocalBackend;

internal static class MissionEconomy
{
    internal readonly record struct Facts(string? Rows, int Difficulty, bool Success, int Objectives);
    internal readonly record struct Payout(long XP, long Requisition, long Medals, bool HasPrices, bool HasStep, decimal Factor);

    internal static Payout Calculate(Facts facts) =>
        Calculate(facts, EconomyRules.Hmo5);

    internal static Payout Calculate(Facts facts, EconomyRules rules)
    {
        var (rows, difficulty, success, objectives) = facts;
        var prices = success ? PriceRows(rows, difficulty, rules) : null;
        return new Payout(
            prices?.XP ?? Experience(difficulty, success, objectives, rules),
            prices?.R ?? (success ? Requisition(difficulty, rules) : 0),
            prices?.Medals ?? (success ? Medals(difficulty, rules) : 0),
            prices?.XP != null, prices?.Medals != null,
            prices?.XP != null ? rules.Factors[difficulty] : 1m);
    }

    internal static IEnumerable<(long Id, int XP, int R, int Medals)> Entries() =>
        Entries(EconomyRules.Hmo5);

    internal static IEnumerable<(long Id, int XP, int R, int Medals)> Entries(EconomyRules rules)
    {
        foreach (var id in rules.Order)
        {
            var rule = rules.Rows[id];
            yield return (id, rule.X, rule.R, rule.M);
        }
        // The game shows the penalty, in the mission and on the results screen, only for a price below zero.
        if (rules.CivilianPenalty > 0) yield return (CivilianKilled, 0, -rules.CivilianPenalty, 0);
    }

    // Steps are one-based. Missing or unsupported steps use the same fallback as a win without badges.
    internal static long ForecastStep(int difficulty, int step, EconomyRules rules)
    {
        if (step > 0)
            foreach (var id in rules.Order)
            {
                var row = rules.Rows[id];
                if (row.D == difficulty && row.M > 0 && --step == 0) return row.M;
            }
        return Medals(difficulty, rules);
    }

    internal static long Forecast(int difficulty, int missions, EconomyRules rules)
    {
        var count = Math.Max(1, missions);
        var total = Medals(difficulty, rules) * count;
        for (int step = 1; step <= Math.Min(count, 3); step++)
            total += ForecastStep(difficulty, step, rules) - Medals(difficulty, rules);
        return total;
    }

    internal static bool Known(long id) => id == CivilianKilled || EconomyRules.Hmo5.Rows.ContainsKey(id);

    internal const long CivilianKilled = 0x8229B00EL;
    internal static bool Special(long id) => id is 0xBDA0B0B3L or 0xB7177842L or 0x154BD1BCL or 0x2C079C4AL or 0xF6CA6BFCL;

    // Accept a single unambiguous operation step independently of XP and requisition.
    // Unknown facts are not prices. Never take amounts of currency from the network.
    internal static (long? XP, long? R, long? Medals)? PriceRows(string? rows, int difficulty) =>
        PriceRows(rows, difficulty, EconomyRules.Hmo5);

    internal static (long? XP, long? R, long? Medals)? PriceRows(string? rows, int difficulty, EconomyRules rules)
    {
        if (MissionRows.Parse(rows, difficulty) is not { } parsed) return null;
        return ScaleTotals(parsed.Counts, difficulty, parsed.Casualties,
            parsed.Step is long key ? rules.Rows[key].M : null, rules);
    }

    static (long? XP, long? R, long? Medals)? ScaleTotals(Dictionary<long, decimal> seen, int difficulty,
        long casualties, long? medals, EconomyRules rules)
    {
        decimal xp = 0, req = 0;
        foreach (var (key, value) in seen.OrderBy(pair => pair.Key))
        {
            var rule = rules.Rows[key];
            xp += rule.X * value;
            req += rule.R * value;
        }
        if (seen.Count == 0 && medals == null) return null;
        long? Scale(decimal v) => seen.Count == 0 ? null :
            (long)decimal.Round(v * rules.Factors[difficulty], 0, MidpointRounding.AwayFromZero);
        // Deduct casualties before difficulty scaling, never against pickups or saved balance.
        long? net = Scale(Math.Max(0m, req - rules.CivilianPenalty * casualties));
        return (Scale(xp), net, medals);
    }

    internal static long Experience(int difficulty, bool success, int objectives) =>
        Experience(difficulty, success, objectives, EconomyRules.Hmo5);

    internal static long Experience(int difficulty, bool success, int objectives, EconomyRules rules)
    {
        var base_ = rules.DifficultyExperience[Math.Clamp(difficulty, 0, rules.DifficultyExperience.Length - 1)];
        return (success ? base_ : base_ / 2) + (long)rules.ObjectiveXP * Math.Clamp(objectives, 0, 20);
    }

    // Level 11 is a mod's (native/mod-loader/difficulty.c, HfDifficulty).
    internal static long Requisition(int difficulty) =>
        Requisition(difficulty, EconomyRules.Hmo5);

    internal static long Requisition(int difficulty, EconomyRules rules) => (long)rules.RequisitionPerLevel * Math.Clamp(difficulty, 1, 11);

    // A won mission's medals.
    internal static long Medals(int difficulty) =>
        Medals(difficulty, EconomyRules.Hmo5);

    internal static long Medals(int difficulty, EconomyRules rules) => rules.DifficultyMedals[Math.Clamp(difficulty, 1, rules.DifficultyMedals.Length - 1)];
}
