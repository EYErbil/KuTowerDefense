using System.Collections.ObjectModel;

namespace Redesign.Core;

public sealed class HeroState(int statsId, Point position, HeroDefinition definition)
{
    public HeroDefinition Definition { get; } = definition;
    /// <summary>Hero damage/kills are credited to this id in tower statistics (it never appears in Towers).</summary>
    public int StatsId { get; } = statsId;
    public Point Position { get; internal set; } = position;
    public Point PreviousPosition { get; internal set; } = position;
    public Point? Target { get; internal set; }
    public TowerDefinition Attack { get; internal set; } = definition.Attack;
    public double Speed { get; internal set; } = definition.Speed;
    public double PickupRadius { get; internal set; } = definition.PickupRadius;
    public long NextFireTick { get; internal set; }
    public int TargetId { get; internal set; }
}

public sealed class GemState(int id, Point position, int value)
{
    public int Id { get; } = id;
    public Point Position { get; } = position;
    public int Value { get; internal set; } = value;
}

/// <summary>Level, specialization and evolution are shared by every tower of one family (like a Survivors weapon).</summary>
public sealed class FamilyProgress(string familyId)
{
    public string FamilyId { get; } = familyId;
    public int Level { get; internal set; } = 1;
    public string? BranchId { get; internal set; }
    public string? EvolutionId { get; internal set; }
}

public sealed partial class Simulation
{
    private HeroState? hero;
    private readonly List<GemState> gems = [];
    private readonly List<CardOffer> cardOffers = [];
    private readonly Dictionary<string, FamilyProgress> families = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> passiveLevels = new(StringComparer.Ordinal);
    private readonly List<(long At, long Order, EnemyDefinition Enemy)> spawnQueue = [];
    private long[] ruleNext = [];
    private bool[] eventFired = [];
    private long runStartTick, spawnOrder;
    private bool manualPause;
    private int cardsChosen;

    public bool IsSurvivors => definition.Survivors is not null;
    public bool IsPaused => manualPause || AwaitingChoice;
    /// <summary>Gameplay is frozen until the player picks a card or places the tower a card granted.</summary>
    public bool AwaitingChoice => IsSurvivors && (cardOffers.Count > 0 || PendingPlacement is not null);
    public HeroState? Hero => hero;
    public ReadOnlyCollection<GemState> Gems { get; private set; } = null!;
    public ReadOnlyCollection<CardOffer> CardOffers { get; private set; } = null!;
    public string? PendingPlacement { get; private set; }
    public int PendingLevelUps { get; private set; }
    public int PlayerLevel { get; private set; } = 1;
    public int Xp { get; private set; }
    public int XpToNext => definition.Survivors is { } s ? s.XpBase + s.XpGrowth * (PlayerLevel - 1) : 0;
    public long ElapsedTicks => IsSurvivors && Phase != RunPhase.Planning ? Tick - runStartTick : 0;
    public int DurationSeconds => definition.Survivors?.DurationSeconds ?? 0;
    public IReadOnlyCollection<FamilyProgress> Families => families.Values;
    public IReadOnlyDictionary<string, int> PassiveLevels => passiveLevels;
    public FamilyProgress? Family(string familyId) => families.GetValueOrDefault(familyId);
    /// <summary>Statistics for any tower ever built, or the hero's StatsId.</summary>
    public TowerState TowerStatistics(int id) => towerHistory[id];

    private void InitializeSurvivors()
    {
        Gems = gems.AsReadOnly(); CardOffers = cardOffers.AsReadOnly();
        if (definition.Survivors is not { } s) return;
        var map = definition.Map;
        hero = new HeroState(nextId++, new(map.Width * map.TileSize / 2d, map.Height * map.TileSize / 2d), s.Hero);
        towerHistory.Add(hero.StatsId, new TowerState(hero.StatsId, -1, hero.Position, s.Hero.Attack));
        ruleNext = s.Spawns.Select(r => (long)r.FromSecond * TicksPerSecond).ToArray();
        eventFired = new bool[s.Events.Length];
        // Like a starting weapon: the first action of every run is placing the starting tower.
        PendingPlacement = s.StartingTowerId;
    }

    /// <summary>Survivors-specific command handling. Returns false when the shared handler should process it.</summary>
    private bool TryApplySurvivors(GameCommand command, out CommandResult result)
    {
        result = default;
        if (!IsSurvivors) return false;
        switch (command)
        {
            case PlaceTower placement:
                result = PlaceGrantedTower(placement.Foundation); return true;
            case SellTower or UpgradeTower or ChooseRelic or SetChallenge:
                result = new(false, "Towers are earned and upgraded through level-up cards."); return true;
            case StartWave:
                if (Phase != RunPhase.Planning) { result = new(false, "The run is already underway."); return true; }
                if (PendingPlacement is not null) { result = new(false, "Place your starting tower first."); return true; }
                WaveNumber = 1; runStartTick = Tick; Phase = RunPhase.Wave; manualPause = false;
                Emit(EventKind.WaveStarted, Route.At(0));
                result = new(true, $"Survive {DurationSeconds / 60}:{DurationSeconds % 60:00}."); return true;
            case MoveHero move:
                if (move.Target is { } t && (!double.IsFinite(t.X) || !double.IsFinite(t.Y)))
                { result = new(false, "Invalid destination."); return true; }
                hero!.Target = move.Target is { } p ? ClampToMap(p) : null;
                result = new(true, "Moving."); return true;
            case ChooseCard choice:
                result = ChooseCardOffer(choice.CardId); return true;
            default: return false;
        }
    }

    private CommandResult PlaceGrantedTower(int foundation)
    {
        if (PendingPlacement is not { } familyId) return new(false, "Earn a tower card to build.");
        if (foundation < 0 || foundation >= definition.Map.Foundations.Length) return new(false, "Choose a marked foundation.");
        if (towers.Any(t => t.Foundation == foundation)) return new(false, "This foundation is occupied.");
        var tower = new TowerState(nextId++, foundation, definition.Map.Center(definition.Map.Foundations[foundation]), towerDefinitions[familyId]);
        towers.Add(tower); towerHistory.Add(tower.Id, tower);
        families.TryAdd(familyId, new FamilyProgress(familyId));
        PendingPlacement = null;
        RefreshSurvivorsDefinitions();
        Emit(EventKind.Built, tower.Position, tower.Id);
        OfferCards();
        return new(true, $"{NameOf(towerDefinitions[familyId])} ready.", tower.Id);
    }

    private CommandResult ChooseCardOffer(string id)
    {
        var card = cardOffers.FirstOrDefault(c => c.Id == id);
        if (card is null) return new(false, "Choose one of the offered cards.");
        var s = definition.Survivors!;
        switch (card.Kind)
        {
            case CardKind.NewTower: PendingPlacement = card.TargetId; break;
            case CardKind.TowerLevel: families[card.TargetId].Level++; break;
            case CardKind.Specialize:
                var family = families[branches[card.TargetId].TowerId];
                family.BranchId = card.TargetId; family.Level++; break;
            case CardKind.Evolve:
                families[branches[s.Evolutions.Single(e => e.Result.Id == card.TargetId).BranchId].TowerId].EvolutionId = card.TargetId; break;
            case CardKind.Relic:
                var relic = s.Relics.Single(r => r.Id == card.TargetId);
                relics.Add(relic);
                if (relic.Kind == RelicKind.ReinforcedGate)
                { MaxLives = (int)Math.Min(int.MaxValue, (long)MaxLives + Math.Max(1, relic.Power / 2)); Lives = (int)Math.Min(MaxLives, (long)Lives + relic.Power); }
                RefreshReactionRelics(); break;
            case CardKind.Passive: passiveLevels[card.TargetId] = passiveLevels.GetValueOrDefault(card.TargetId) + 1; break;
            case CardKind.Heal: Lives = Math.Min(MaxLives, Lives + s.HealCardLives); break;
        }
        cardOffers.Clear(); PendingLevelUps--; cardsChosen++;
        RefreshSurvivorsDefinitions();
        Emit(EventKind.CardChosen, hero!.Position, effectId: card.Id);
        OfferCards();
        return new(true, $"{card.Name}: {card.Description}");
    }

    private int PassivePower(PassiveKind kind) => definition.Survivors!.Passives
        .Where(p => p.Kind == kind).Sum(p => p.PowerPerLevel * passiveLevels.GetValueOrDefault(p.Id));

    /// <summary>Rebuild every effective attack from unmodified content, so repeated cards never compound.</summary>
    private void RefreshSurvivorsDefinitions()
    {
        var s = definition.Survivors!;
        var might = PassivePower(PassiveKind.Might); var haste = PassivePower(PassiveKind.Haste);
        TowerDefinition Scale(TowerDefinition spec, int level)
        {
            var damagePercent = 100 + (level - 1) * s.LevelDamagePercent + might;
            var hastePercent = 100 + (level - 1) * s.LevelHastePercent + haste;
            return spec with
            {
                Damage = Math.Max(1, (int)Math.Min(int.MaxValue, (long)spec.Damage * damagePercent / 100)),
                CooldownTicks = Math.Max(1, (int)((long)spec.CooldownTicks * 100 / hastePercent))
            };
        }
        foreach (var tower in towers)
        {
            var family = families[tower.FamilyId];
            var source = family.EvolutionId is { } evo ? s.Evolutions.Single(e => e.Result.Id == evo).Result
                : family.BranchId is { } branch ? branches[branch].Upgrade : towerDefinitions[tower.FamilyId];
            tower.BranchId = family.EvolutionId ?? family.BranchId;
            tower.Definition = Scale(ApplyRelics(source), family.Level);
        }
        hero!.Attack = Scale(s.Hero.Attack, 1);
        hero.Speed = s.Hero.Speed * (100 + PassivePower(PassiveKind.Swiftness)) / 100;
        hero.PickupRadius = s.Hero.PickupRadius * (100 + PassivePower(PassiveKind.Magnet)) / 100;
    }

    private void OfferCards()
    {
        if (cardOffers.Count > 0 || PendingPlacement is not null || PendingLevelUps <= 0) return;
        var s = definition.Survivors!;
        var pool = new List<CardOffer>();
        var freeSlots = definition.Map.Foundations.Length - towers.Count;
        if (freeSlots > 0)
            foreach (var t in definition.Towers)
                pool.Add(new($"tower:{t.Id}", CardKind.NewTower, families.ContainsKey(t.Id) ? $"Another {NameOf(t)}" : $"New: {NameOf(t)}",
                    families.TryGetValue(t.Id, out var owned) ? $"Build one more at level {owned.Level}. {freeSlots} slot(s) left." : t.Description, t.Id));
        foreach (var family in families.Values)
        {
            var name = NameOf(towerDefinitions[family.FamilyId]);
            if (family.Level + 1 == s.SpecializeLevel && family.BranchId is null)
                foreach (var branch in branches.Values.Where(b => b.TowerId == family.FamilyId))
                    pool.Add(new($"spec:{branch.Upgrade.Id}", CardKind.Specialize, $"{name} → {branch.Upgrade.Name}", branch.Upgrade.Description, branch.Upgrade.Id, s.SpecializeLevel));
            else if (family.Level < s.MaxTowerLevel)
                pool.Add(new($"level:{family.FamilyId}", CardKind.TowerLevel, $"{name} Lv {family.Level + 1}",
                    $"All {name} towers: +{s.LevelDamagePercent}% damage, +{s.LevelHastePercent}% fire rate.", family.FamilyId, family.Level + 1));
        }
        foreach (var relic in s.Relics.Where(r => !relics.Any(o => o.Id == r.Id)))
            pool.Add(new($"relic:{relic.Id}", CardKind.Relic, relic.Name, relic.Description, relic.Id));
        foreach (var passive in s.Passives.Where(p => passiveLevels.GetValueOrDefault(p.Id) < p.MaxLevel))
        {
            var next = passiveLevels.GetValueOrDefault(passive.Id) + 1;
            pool.Add(new($"passive:{passive.Id}", CardKind.Passive, $"{passive.Name} Lv {next}", passive.Description, passive.Id, next));
        }
        var evolutions = s.Evolutions.Where(e => branches[e.BranchId].TowerId is var fam && families.TryGetValue(fam, out var f) &&
            f.BranchId == e.BranchId && f.EvolutionId is null && f.Level >= s.MaxTowerLevel && relics.Any(r => r.Id == e.RelicId))
            .Select(e => new CardOffer($"evolve:{e.Result.Id}", CardKind.Evolve, $"EVOLVE: {e.Result.Name}", e.Result.Description, e.Result.Id)).ToList();

        // Seeded SplitMix64 shuffle: offers depend on seed and history, never on rendering.
        var state = Seed ^ ((ulong)(cardsChosen + 1) * 0xD1B54A32D192ED03UL);
        ulong Next()
        {
            state = unchecked(state + 0x9E3779B97F4A7C15UL);
            var z = state; z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL; return z ^ (z >> 31);
        }
        for (var i = pool.Count - 1; i > 0; i--) { var j = (int)(Next() % (ulong)(i + 1)); (pool[i], pool[j]) = (pool[j], pool[i]); }
        void Take(CardOffer? card)
        {
            if (card is null || cardOffers.Count >= 3 || cardOffers.Any(c => c.Id == card.Id)) return;
            cardOffers.Add(card);
            // Specializations always appear as a pair so the branch is a real choice.
            if (card.Kind == CardKind.Specialize)
                Take(pool.FirstOrDefault(c => c.Kind == CardKind.Specialize && c.Id != card.Id &&
                    branches[c.TargetId].TowerId == branches[card.TargetId].TowerId));
        }
        foreach (var evolution in evolutions) Take(evolution);
        // Early runs need a second tower family; established builds always see growth for something they own.
        if (families.Count < 2) Take(pool.FirstOrDefault(c => c.Kind == CardKind.NewTower && !families.ContainsKey(c.TargetId)));
        Take(pool.FirstOrDefault(c => c.Kind is CardKind.TowerLevel or CardKind.Specialize));
        foreach (var card in pool) Take(card);
        if (cardOffers.Count < 3)
            cardOffers.Add(new("heal", CardKind.Heal, "Mend the Gate", $"Restore {s.HealCardLives} citadel health.", "citadel"));
        Emit(EventKind.LevelUp, hero!.Position, amount: PlayerLevel);
    }

    private void StepSurvivorsSpawns()
    {
        var s = definition.Survivors!;
        var elapsed = ElapsedTicks; var limit = (long)s.DurationSeconds * TicksPerSecond;
        if (elapsed <= limit)
        {
            for (var i = 0; i < s.Spawns.Length; i++)
            {
                var rule = s.Spawns[i];
                long from = (long)rule.FromSecond * TicksPerSecond, to = (long)rule.ToSecond * TicksPerSecond;
                if (elapsed < from || elapsed >= to || elapsed < ruleNext[i]) continue;
                for (var b = 0; b < rule.Batch; b++) spawnQueue.Add((elapsed, spawnOrder++, enemyDefinitions[rule.EnemyId]));
                var interval = rule.StartIntervalTicks + (rule.EndIntervalTicks - rule.StartIntervalTicks) * (elapsed - from) / (to - from);
                ruleNext[i] = elapsed + Math.Max(1, interval);
            }
            for (var i = 0; i < s.Events.Length; i++)
            {
                var e = s.Events[i];
                if (eventFired[i] || elapsed < (long)e.AtSecond * TicksPerSecond) continue;
                eventFired[i] = true;
                for (var k = 0; k < e.Count; k++) spawnQueue.Add((elapsed + (long)k * e.IntervalTicks, spawnOrder++, enemyDefinitions[e.EnemyId]));
            }
            spawnQueue.Sort(static (a, b) => a.At != b.At ? a.At.CompareTo(b.At) : a.Order.CompareTo(b.Order));
        }
        var spawned = 0;
        while (spawned < spawnQueue.Count && spawnQueue[spawned].At <= elapsed)
        {
            var enemy = new EnemyState(nextId++, Route.At(0), WaveEnemy(spawnQueue[spawned++].Enemy), Tick);
            enemies.Add(enemy); enemyById.Add(enemy.Id, enemy);
        }
        spawnQueue.RemoveRange(0, spawned);
        PendingSpawns = spawnQueue.Count;
    }

    /// <summary>Enemy health grows with the clock instead of per wave.</summary>
    private int SurvivorsHealthPercent => (int)Math.Min(1000, 100 + definition.Survivors!.HealthPercentPerMinute * ElapsedTicks / (60L * TicksPerSecond));

    private void StepHero()
    {
        var h = hero!;
        h.PreviousPosition = h.Position;
        if (h.Target is { } target)
        {
            var diff = target - h.Position; var step = h.Speed / TicksPerSecond;
            h.Position = diff.LengthSquared <= step * step ? target : h.Position + diff * (step / diff.Length);
        }
        h.TargetId = 0;
        if (Tick < h.NextFireTick) return;
        QueryEnemies(h.Position, h.Attack.Range);
        EnemyState? nearest = null;
        foreach (var enemy in candidates)
        {
            if (nearest is null) { nearest = enemy; continue; }
            var d = (enemy.Position - h.Position).LengthSquared; var best = (nearest.Position - h.Position).LengthSquared;
            if (d < best || d == best && enemy.Id < nearest.Id) nearest = enemy;
        }
        if (nearest is null) return;
        h.TargetId = nearest.Id;
        Emit(EventKind.Fired, h.Position, h.StatsId, attack: h.Attack.Attack, destination: nearest.Position, damageKind: h.Attack.DamageKind, effectId: "hero");
        Strike(nearest, h.Attack.Damage, h.StatsId, h.Attack);
        h.NextFireTick = Tick + h.Attack.CooldownTicks;
    }

    /// <summary>Towers inside the hero's aura fire faster: standing near your defense is a real decision.</summary>
    private long FireCooldown(TowerState tower)
    {
        var cooldown = tower.Definition.CooldownTicks;
        if (hero is not { } h || (tower.Position - h.Position).LengthSquared > h.Definition.AuraRadius * h.Definition.AuraRadius) return cooldown;
        return Math.Max(1, (long)cooldown * 100 / (100 + h.Definition.AuraHastePercent));
    }

    public bool InHeroAura(TowerState tower) => hero is { } h &&
        (tower.Position - h.Position).LengthSquared <= h.Definition.AuraRadius * h.Definition.AuraRadius;

    private void DropGem(EnemyState enemy)
    {
        var value = enemy.Definition.Bounty;
        if (value <= 0) return;
        // Past the cap, value merges into the oldest gem instead of cluttering a phone screen.
        if (gems.Count >= definition.Survivors!.MaxGems) gems[0].Value += value;
        else gems.Add(new GemState(nextId++, enemy.Position, value));
    }

    private void CollectGems()
    {
        var h = hero!; var r2 = h.PickupRadius * h.PickupRadius;
        for (var i = 0; i < gems.Count; i++)
        {
            var gem = gems[i];
            if ((gem.Position - h.Position).LengthSquared > r2) continue;
            Xp += gem.Value; Emit(EventKind.XpCollected, gem.Position, gem.Id, gem.Value);
            gems.RemoveAt(i--);
        }
        while (Xp >= XpToNext) { Xp -= XpToNext; PlayerLevel++; PendingLevelUps++; }
        OfferCards();
    }

    private void CheckSurvivorsVictory()
    {
        if (ElapsedTicks < (long)DurationSeconds * TicksPerSecond || spawnQueue.Count > 0 || enemies.Count > 0) return;
        Phase = RunPhase.Victory; manualPause = false;
        Emit(EventKind.Victory, Route.At(Route.Length));
    }

    private Point ClampToMap(Point p)
    {
        var map = definition.Map;
        return new(Math.Clamp(p.X, 0, map.Width * map.TileSize), Math.Clamp(p.Y, 0, map.Height * map.TileSize));
    }

    private static string NameOf(TowerDefinition t) => string.IsNullOrWhiteSpace(t.Name) ? t.Id : t.Name;

    private void WriteSurvivors(BinaryWriter writer)
    {
        if (hero is not { } h) return;
        writer.Write(h.Position.X); writer.Write(h.Position.Y); writer.Write(h.Target.HasValue);
        if (h.Target is { } t) { writer.Write(t.X); writer.Write(t.Y); }
        writer.Write(h.NextFireTick); writer.Write(h.Attack.Damage); writer.Write(h.Speed); writer.Write(h.PickupRadius);
        writer.Write(PlayerLevel); writer.Write(Xp); writer.Write(PendingLevelUps); writer.Write(PendingPlacement ?? "");
        writer.Write(runStartTick); writer.Write(spawnOrder); writer.Write(cardsChosen); writer.Write(manualPause);
        writer.Write(gems.Count); foreach (var g in gems) { writer.Write(g.Id); writer.Write(g.Position.X); writer.Write(g.Position.Y); writer.Write(g.Value); }
        writer.Write(cardOffers.Count); foreach (var c in cardOffers) writer.Write(c.Id);
        foreach (var f in families.Values.OrderBy(f => f.FamilyId, StringComparer.Ordinal))
        { writer.Write(f.FamilyId); writer.Write(f.Level); writer.Write(f.BranchId ?? ""); writer.Write(f.EvolutionId ?? ""); }
        foreach (var (id, level) in passiveLevels.OrderBy(p => p.Key, StringComparer.Ordinal)) { writer.Write(id); writer.Write(level); }
        foreach (var next in ruleNext) writer.Write(next);
        foreach (var fired in eventFired) writer.Write(fired);
        writer.Write(spawnQueue.Count); foreach (var q in spawnQueue) { writer.Write(q.At); writer.Write(q.Order); writer.Write(q.Enemy.Id); }
    }
}
