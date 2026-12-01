using Redesign.Core;
using Redesign.Infrastructure;
using Xunit;

namespace Redesign.Tests;

public class SurvivorsTests
{
    private static GameDefinition Content() => ContentLoader.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "survivors.json")));

    /// <summary>Only weak swarmlings, hero parked on the route entrance: kills and pickups happen quickly and predictably.</summary>
    private static GameDefinition Quiet(int durationSeconds = 600)
    {
        var d = Content(); var s = d.Survivors!;
        return d with { Survivors = s with { DurationSeconds = durationSeconds, Events = [], HealthPercentPerMinute = 0,
            Spawns = [new("swarmling", 0, durationSeconds, 30, 30)] } };
    }

    private static Simulation Started(GameDefinition d, ulong seed = 42, int foundation = 0)
    {
        var run = new Simulation(d, seed);
        Assert.True(run.Apply(new PlaceTower(foundation)).Success);
        Assert.True(run.Apply(new StartWave()).Success);
        return run;
    }

    private static Point Entrance(Simulation run) => run.Route.At(0);

    [Fact]
    public void Run_starts_by_placing_the_free_starting_tower_and_uses_no_gold()
    {
        var run = new Simulation(Content(), 42);
        Assert.Equal("boltworks", run.PendingPlacement);
        Assert.True(run.AwaitingChoice);
        Assert.False(run.Apply(new StartWave()).Success);
        Assert.True(run.Apply(new PlaceTower(3)).Success);
        Assert.Null(run.PendingPlacement); Assert.Equal(0, run.Gold);
        Assert.False(run.Apply(new PlaceTower(4)).Success); // no card, no tower
        Assert.True(run.Apply(new StartWave()).Success);
        Assert.False(run.Apply(new SellTower(run.Towers[0].Id)).Success);
        Assert.False(run.Apply(new UpgradeTower(run.Towers[0].Id, "ballista")).Success);
        Assert.Equal(RunPhase.Wave, run.Phase); Assert.Equal(1, run.Family("boltworks")!.Level);
    }

    [Fact]
    public void Kills_drop_gems_the_hero_must_collect_and_level_up_freezes_the_run_with_three_cards()
    {
        var run = Started(Quiet());
        // Hero stays far from the road: gems accumulate, XP does not.
        run.Apply(new MoveHero(new(0, run.Definition.Map.Height * run.Definition.Map.TileSize)));
        for (var i = 0; i < 1200 && run.Gems.Count == 0; i++) run.Step();
        Assert.NotEmpty(run.Gems); Assert.Equal(0, run.Xp); Assert.Equal(0, run.Gold);
        Assert.All(run.Gems, g => Assert.Equal(1, g.Value));
        run.Apply(new MoveHero(run.Gems[0].Position));
        for (var i = 0; i < 2400 && run.CardOffers.Count == 0; i++) run.Step();
        Assert.Equal(3, run.CardOffers.Count);
        Assert.Equal(3, run.CardOffers.Select(c => c.Id).Distinct().Count());
        Assert.True(run.IsPaused);
        var tick = run.Tick; run.Step(); Assert.Equal(tick, run.Tick); // frozen while choosing
        Assert.False(run.Apply(new ChooseCard("not-offered")).Success);
        run.Apply(new Pause(false)); Assert.True(run.IsPaused); // a pending choice cannot be skipped
        var card = run.CardOffers.First(c => c.Kind != CardKind.NewTower);
        Assert.True(run.Apply(new ChooseCard(card.Id)).Success);
        Assert.Equal(2, run.PlayerLevel);
        if (run.PendingLevelUps == 0) { Assert.False(run.IsPaused); run.Step(); Assert.Equal(tick + 1, run.Tick); }
    }

    [Fact]
    public void Early_offers_always_include_a_second_tower_family()
    {
        var run = Started(Quiet());
        run.Apply(new MoveHero(Entrance(run)));
        for (var i = 0; i < 3000 && run.CardOffers.Count == 0; i++) run.Step();
        Assert.Contains(run.CardOffers, c => c.Kind == CardKind.NewTower && c.TargetId != "boltworks");
    }

    [Fact]
    public void Tower_cards_grant_a_placement_and_every_tower_matches_its_family_progress_without_compounding()
    {
        var run = Started(Content());
        var s = run.Definition.Survivors!; var combat = run.Definition.Combat!;
        var placements = 0;
        for (var i = 0; i < 60 * 240 && run.Phase == RunPhase.Wave; i++)
        {
            if (run.CardOffers.Count > 0 && run.CardOffers.FirstOrDefault(c => c.Kind == CardKind.NewTower) is { } grant)
            {
                Assert.True(run.Apply(new ChooseCard(grant.Id)).Success);
                Assert.Equal(grant.TargetId, run.PendingPlacement); Assert.True(run.IsPaused);
                placements++;
            }
            foreach (var c in SurvivorsStrategy.Commands(run)) Assert.True(run.Apply(c).Success);
            run.Step();
        }
        Assert.True(placements >= 2);
        var might = s.Passives.Where(p => p.Kind == PassiveKind.Might).Sum(p => p.PowerPerLevel * run.PassiveLevels.GetValueOrDefault(p.Id));
        foreach (var tower in run.Towers)
        {
            var family = run.Family(tower.FamilyId)!;
            var source = family.EvolutionId is { } evo ? s.Evolutions.Single(e => e.Result.Id == evo).Result
                : family.BranchId is { } b ? combat.Branches.Single(x => x.Upgrade.Id == b).Upgrade
                : run.Definition.Towers.Single(t => t.Id == tower.FamilyId);
            Assert.Equal(source.Damage * (100 + (family.Level - 1) * s.LevelDamagePercent + might) / 100, tower.Definition.Damage);
            Assert.Equal(family.EvolutionId ?? family.BranchId, tower.BranchId);
        }
        Assert.Contains(run.Families, f => f.Level > 1);
    }

    [Fact]
    public void Specialization_is_offered_as_a_branch_pair_and_applies_to_the_whole_family()
    {
        var run = Started(Quiet());
        run.Apply(new MoveHero(Entrance(run)));
        CardOffer[]? pair = null;
        for (var guard = 0; guard < 60000 && pair is null && run.Phase == RunPhase.Wave; guard++)
        {
            if (run.PendingPlacement is not null)
            { run.Apply(new PlaceTower(Enumerable.Range(0, 12).First(i => run.Towers.All(t => t.Foundation != i)))); continue; }
            if (run.CardOffers.Count > 0)
            {
                var specs = run.CardOffers.Where(c => c.Kind == CardKind.Specialize).ToArray();
                if (specs.Length > 0) { pair = specs; break; }
                var level = run.CardOffers.FirstOrDefault(c => c.Kind == CardKind.TowerLevel) ?? run.CardOffers[0];
                run.Apply(new ChooseCard(level.Id)); continue;
            }
            run.Step();
        }
        Assert.NotNull(pair);
        Assert.Equal(2, pair!.Length);
        Assert.Single(pair.Select(c => run.Definition.Combat!.Branches.Single(b => b.Upgrade.Id == c.TargetId).TowerId).Distinct());
        var family = run.Definition.Combat!.Branches.Single(b => b.Upgrade.Id == pair[0].TargetId).TowerId;
        Assert.True(run.Apply(new ChooseCard(pair[0].Id)).Success);
        Assert.Equal(pair[0].TargetId, run.Family(family)!.BranchId);
        Assert.Equal(run.Definition.Survivors!.SpecializeLevel, run.Family(family)!.Level);
        Assert.All(run.Towers.Where(t => t.FamilyId == family), t => Assert.Equal(pair[0].TargetId, t.BranchId));
    }

    [Fact]
    public void Hero_moves_at_its_speed_stays_on_the_map_and_hastens_nearby_towers()
    {
        var d = Quiet(); d = d with { Survivors = d.Survivors! with { XpBase = 100000 } }; // no level-ups interfere
        var run = Started(d);
        var hero = run.Hero!; var start = hero.Position;
        run.Apply(new MoveHero(new(-5000, start.Y)));
        run.Step();
        Assert.Equal(hero.Definition.Speed / Simulation.TicksPerSecond, start.X - hero.Position.X, 6);
        for (var i = 0; i < 600; i++) run.Step();
        Assert.Equal(0, hero.Position.X, 6);
        Assert.False(run.Apply(new MoveHero(new(double.NaN, 0))).Success);

        long Interval()
        {
            var tower = run.Towers[0]; long? first = null;
            for (var i = 0; i < 6000; i++)
            {
                run.Step();
                foreach (var e in run.DrainEvents())
                    if (e.Kind == EventKind.Fired && e.EntityId == tower.Id)
                    { if (first is null) first = e.Tick; else return e.Tick - first.Value; }
            }
            throw new InvalidOperationException("Tower never fired twice.");
        }
        run.DrainEvents();
        Assert.False(run.InHeroAura(run.Towers[0]));
        var normal = Interval();
        run.Apply(new MoveHero(run.Towers[0].Position));
        for (var i = 0; i < 600 && hero.Position != run.Towers[0].Position; i++) run.Step();
        Assert.True(run.InHeroAura(run.Towers[0])); run.DrainEvents();
        var hastened = Interval();
        Assert.Equal(run.Towers[0].Definition.CooldownTicks, normal);
        Assert.Equal(Math.Max(1, (long)normal * 100 / (100 + hero.Definition.AuraHastePercent)), hastened);
    }

    [Fact]
    public void Survives_to_victory_only_after_the_clock_ends_and_the_field_is_clear()
    {
        var d = Quiet(30);
        var run = Started(d);
        run.Apply(new MoveHero(Entrance(run)));
        var budget = 60 * 120;
        while (run.Phase == RunPhase.Wave && budget-- > 0)
        {
            foreach (var c in SurvivorsStrategy.Commands(run)) run.Apply(c);
            run.Step();
            if (run.Phase == RunPhase.Victory) Assert.True(run.ElapsedTicks >= 30 * Simulation.TicksPerSecond);
        }
        Assert.Equal(RunPhase.Victory, run.Phase);
        Assert.Empty(run.Enemies);
        Assert.False(run.Apply(new ChooseCard("heal")).Success);
    }

    [Fact]
    public void Idle_hero_loses_and_a_collecting_hero_wins_the_standard_run()
    {
        static Simulation Play(string style)
        {
            var run = new Simulation(Content(), 42);
            foreach (var c in SurvivorsStrategy.Commands(run, style)) run.Apply(c);
            run.Apply(new StartWave());
            for (var budget = 60 * 60 * 12; run.Phase == RunPhase.Wave && budget > 0; budget--)
            {
                for (var g = 0; g < 8; g++) { var cmds = SurvivorsStrategy.Commands(run, style).ToList(); if (cmds.Count == 0) break; foreach (var c in cmds) Assert.True(run.Apply(c).Success); }
                run.Step(); run.DrainEvents();
            }
            return run;
        }
        Assert.Equal(RunPhase.Defeat, Play("idle").Phase);
        var collector = Play("frost");
        Assert.Equal(RunPhase.Victory, collector.Phase);
        Assert.True(collector.PlayerLevel > 20);
    }

    [Fact]
    public void Same_seed_and_commands_reproduce_the_run_exactly()
    {
        static (string, string) Run(ulong seed)
        {
            var run = Started(Quiet(), seed);
            var offers = new List<string>();
            for (var i = 0; i < 60 * 90 && run.Phase == RunPhase.Wave; i++)
            {
                if (run.CardOffers.Count > 0) offers.Add(string.Join(",", run.CardOffers.Select(c => c.Id)));
                foreach (var c in SurvivorsStrategy.Commands(run)) run.Apply(c);
                run.Step();
            }
            return (run.Checksum(), string.Join("|", offers));
        }
        var a = Run(7); var b = Run(7);
        Assert.Equal(a, b);
        Assert.NotEqual(a.Item2, Run(8).Item2);
    }

    [Fact]
    public void Gem_cap_merges_value_instead_of_dropping_it()
    {
        var d = Quiet(); d = d with { Survivors = d.Survivors! with { MaxGems = 10, Spawns = [new("swarmling", 0, 600, 120, 120)] } };
        var run = Started(d);
        run.Apply(new MoveHero(new(0, d.Map.Height * d.Map.TileSize)));
        var kills = 0;
        for (var i = 0; i < 60 * 120 && run.Phase == RunPhase.Wave; i++) { run.Step(); kills += run.DrainEvents().Count(e => e.Kind == EventKind.Killed); }
        Assert.True(kills > 10, $"only {kills} kills");
        Assert.Equal(10, run.Gems.Count);
        Assert.Equal(kills, run.Gems.Sum(g => g.Value));
    }

    [Fact]
    public void Survivors_content_rejects_gold_relics_and_mixed_modes()
    {
        var d = Content();
        var chest = new RelicDefinition("chest", "Chest", "Gold.", RelicKind.WarChest, 90);
        Assert.Throws<ArgumentException>(() => (d with { Survivors = d.Survivors! with { Relics = [.. d.Survivors.Relics, chest] } }).Validate());
        var expedition = ContentLoader.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "expedition.json")));
        Assert.Throws<ArgumentException>(() => (d with { Expedition = expedition.Expedition }).Validate());
        Assert.Throws<ArgumentException>(() => (d with { Survivors = d.Survivors! with { StartingTowerId = "missing" } }).Validate());
        Assert.Throws<ArgumentException>(() => (d with { Survivors = d.Survivors! with { Spawns = [new("swarmling", 10, 5, 30, 30)] } }).Validate());
        Assert.Throws<ArgumentException>(() => (d with { Waves = [] , Survivors = null }).Validate());
    }
}
