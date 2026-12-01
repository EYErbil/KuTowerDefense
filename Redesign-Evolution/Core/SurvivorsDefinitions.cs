namespace Redesign.Core;

// Survivors mode: one continuous timed run. XP gems replace gold; level-up cards replace the shop.
public enum CardKind { NewTower, TowerLevel, Specialize, Evolve, Relic, Passive, Heal }
public enum PassiveKind { Might, Haste, Magnet, Swiftness }

public sealed record CardOffer(string Id, CardKind Kind, string Name, string Description, string TargetId, int Level = 0);

/// <summary>The on-field character. Attack reuses tower attack data so statuses and reactions work unchanged.</summary>
public sealed record HeroDefinition(string Id, string Name, double Speed, double PickupRadius,
    double AuraRadius, int AuraHastePercent, TowerDefinition Attack);

/// <summary>Continuous spawning while the clock is inside [FromSecond, ToSecond); interval eases linearly from start to end.</summary>
public sealed record SpawnRule(string EnemyId, int FromSecond, int ToSecond, int StartIntervalTicks, int EndIntervalTicks, int Batch = 1);

/// <summary>A scripted moment on the clock: swarm, elite or boss.</summary>
public sealed record TimedEvent(int AtSecond, string EnemyId, int Count, int IntervalTicks, string Title = "");

public sealed record PassiveDefinition(string Id, string Name, string Description, PassiveKind Kind, int PowerPerLevel, int MaxLevel);

/// <summary>Max-level specialization + owned relic unlocks an evolved attack for that whole tower family.</summary>
public sealed record EvolutionDefinition(string BranchId, string RelicId, TowerDefinition Result);

public sealed record SurvivorsDefinition(
    int DurationSeconds, HeroDefinition Hero, string StartingTowerId,
    int XpBase, int XpGrowth, int MaxTowerLevel, int SpecializeLevel,
    int LevelDamagePercent, int LevelHastePercent, int HealthPercentPerMinute,
    SpawnRule[] Spawns, TimedEvent[] Events, PassiveDefinition[] Passives, RelicDefinition[] Relics,
    EvolutionDefinition[] Evolutions, int HealCardLives = 2, int MaxGems = 250)
{
    public SurvivorsDefinition Copy() => this with
    {
        Spawns = [.. Spawns], Events = [.. Events], Passives = [.. Passives], Relics = [.. Relics], Evolutions = [.. Evolutions]
    };
}

internal static class SurvivorsContent
{
    public static void Validate(GameDefinition game)
    {
        if (game.Survivors is not { } s) return;
        static void Require(bool ok, string message) { if (!ok) throw new ArgumentException("Invalid survivors content: " + message); }
        static bool Positive(double v) => double.IsFinite(v) && v > 0;
        Require(game.Expedition is null, "survivors and expedition modes are exclusive");
        Require(s.DurationSeconds is >= 30 and <= 3600, "duration");
        Require(s.Hero is { } h && !string.IsNullOrWhiteSpace(h.Id) && !string.IsNullOrWhiteSpace(h.Name) &&
            Positive(h.Speed) && Positive(h.PickupRadius) && double.IsFinite(h.AuraRadius) && h.AuraRadius >= 0 &&
            h.AuraHastePercent is >= 0 and <= 200 && h.Attack is not null, "hero");
        var a = s.Hero!.Attack;
        Require(a.Damage > 0 && a.CooldownTicks > 0 && Positive(a.Range) && a.SplashRadius == 0 && a.Echo is null && a.ForkRadius == 0 &&
            (a.OnHit is null || game.Combat?.Statuses.Any(st => st.Id == a.OnHit.StatusId) == true), "hero attack");
        var towers = game.Towers.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
        var enemies = game.Enemies.Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
        Require(towers.Contains(s.StartingTowerId), "starting tower");
        Require(s.XpBase is > 0 and <= 100000 && s.XpGrowth is >= 0 and <= 100000, "xp curve");
        Require(s.MaxTowerLevel is >= 2 and <= 10 && s.SpecializeLevel >= 2 && s.SpecializeLevel <= s.MaxTowerLevel, "tower levels");
        Require(s.LevelDamagePercent is >= 0 and <= 200 && s.LevelHastePercent is >= 0 and <= 200 &&
            s.HealthPercentPerMinute is >= 0 and <= 500, "scaling");
        Require(s.HealCardLives is > 0 and <= 100 && s.MaxGems is >= 10 and <= 5000, "heal/gem caps");
        Require(s.Spawns is { Length: > 0 and <= 64 } && s.Events is { Length: <= 64 }, "spawn rules/events");
        foreach (var r in s.Spawns!)
            Require(r is not null && enemies.Contains(r.EnemyId) && r.FromSecond >= 0 && r.ToSecond > r.FromSecond &&
                r.ToSecond <= s.DurationSeconds && r.StartIntervalTicks is >= 1 and <= 36000 &&
                r.EndIntervalTicks is >= 1 and <= 36000 && r.Batch is >= 1 and <= 50, $"spawn rule '{r?.EnemyId}'");
        foreach (var e in s.Events!)
            Require(e is not null && enemies.Contains(e.EnemyId) && e.AtSecond >= 0 && e.AtSecond < s.DurationSeconds &&
                e.Count is >= 1 and <= 500 && e.IntervalTicks is >= 1 and <= 36000, $"event '{e?.Title}'");
        Require(s.Passives is { Length: <= 32 } && s.Relics is { Length: <= 32 } && s.Evolutions is { Length: <= 32 }, "card catalogs");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in s.Passives!)
            Require(p is not null && !string.IsNullOrWhiteSpace(p.Name) && ids.Add(p.Id) && Enum.IsDefined(p.Kind) &&
                p.PowerPerLevel is > 0 and <= 500 && p.MaxLevel is >= 1 and <= 10, $"passive '{p?.Id}'");
        foreach (var r in s.Relics!)
        {
            Require(r is not null && !string.IsNullOrWhiteSpace(r.Name) && ids.Add(r.Id) && Enum.IsDefined(r.Kind) &&
                r.Kind != RelicKind.WarChest && r.Power is > 0 and <= 1000, $"relic '{r?.Id}' (gold relics have no use without gold)");
            if (r!.Kind is RelicKind.BeamFork or RelicKind.BoltFork) Require(r.Power <= 100 && r.Radius > 0, $"relic '{r.Id}' fork");
            if (r.Kind == RelicKind.ExtraChill) Require(r.Power <= 3 && game.Combat?.Statuses.Any(st => st.Id == "chill") == true, $"relic '{r.Id}' chill");
        }
        var branches = (game.Combat?.Branches ?? []).Select(b => b.Upgrade.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var e in s.Evolutions!)
        {
            Require(e is not null && branches.Contains(e.BranchId) && s.Relics!.Any(r => r.Id == e.RelicId) &&
                e.Result is { } t && !string.IsNullOrWhiteSpace(t.Name) && t.Damage > 0 && t.CooldownTicks > 0 &&
                Positive(t.Range) && Positive(t.ProjectileSpeed) && !towers.Contains(t.Id) && !branches.Contains(t.Id),
                $"evolution '{e?.Result?.Id}'");
            if (e!.Result.OnHit is { } onHit)
                Require(game.Combat?.Statuses.Any(st => st.Id == onHit.StatusId) == true, $"evolution '{e.Result.Id}' status");
        }
        Require(s.Evolutions!.Select(e => e.BranchId).Distinct().Count() == s.Evolutions!.Length, "one evolution per branch");
    }
}
