using System.Text.Json;
using Redesign.Core;
using Redesign.Infrastructure;

/// <summary>Display-free survivors runs: pacing (time to each level-up), outcome and build for fixed seeds.</summary>
internal static class SurvivorsRunner
{
    public static int Run(string[] args)
    {
        var content = ContentLoader.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "survivors.json")));
        var batch = args.Contains("--balance");
        var seedArg = Array.IndexOf(args, "--seed"); var styleArg = Array.IndexOf(args, "--strategy");
        var seeds = batch ? new ulong[] { 1, 7, 42 } : [seedArg >= 0 ? ulong.Parse(args[seedArg + 1]) : 42];
        var styles = batch ? new[] { "frost", "fire", "steel", "idle" } : [styleArg >= 0 ? args[styleArg + 1] : "frost"];
        var success = true;
        foreach (var seed in seeds) foreach (var style in styles)
        {
            var run = new Simulation(content, seed);
            var levelUps = new List<double>(); var cards = new List<string>();
            var budget = 60 * 60 * 30;
            void Drive()
            {
                for (var guard = 0; guard < 8; guard++)
                {
                    var commands = SurvivorsStrategy.Commands(run, style).ToList();
                    if (commands.Count == 0) return;
                    foreach (var command in commands)
                    {
                        var result = run.Apply(command);
                        if (!result.Success) throw new InvalidOperationException($"{run.ElapsedTicks}: {command}: {result.Message}");
                        if (command is ChooseCard c) cards.Add($"{run.ElapsedTicks / 60}s {c.CardId}");
                    }
                    if (!run.AwaitingChoice) return;
                }
            }
            var replayArg = Array.IndexOf(args, "--replay");
            var frames = replayArg >= 0 ? new List<object>() : null;
            var enemyKinds = content.Enemies.Select(e => e.Id).ToList();
            var cardLog = new List<object>();
            Drive();
            if (!run.Apply(new StartWave()).Success) throw new InvalidOperationException("Run did not start.");
            while (run.Phase == RunPhase.Wave && budget-- > 0)
            {
                var before = cards.Count;
                Drive();
                if (frames is not null && cards.Count > before) cardLog.Add(new { t = run.ElapsedTicks / 60.0, picks = cards.Skip(before).ToArray() });
                run.Step();
                if (frames is not null && run.ElapsedTicks % 6 == 0)
                    frames.Add(new
                    {
                        t = run.ElapsedTicks,
                        h = new[] { (int)run.Hero!.Position.X, (int)run.Hero.Position.Y },
                        e = run.Enemies.SelectMany(e => new[] { (int)e.Position.X, (int)e.Position.Y, enemyKinds.IndexOf(e.Definition.Id), e.Health * 100 / e.Definition.Health }),
                        g = run.Gems.SelectMany(g => new[] { (int)g.Position.X, (int)g.Position.Y }),
                        w = run.Towers.Select(t => new object[] { t.Foundation, t.FamilyId, t.BranchId ?? "", run.Family(t.FamilyId)!.Level, run.InHeroAura(t) ? 1 : 0 }),
                        l = run.Lives, v = run.PlayerLevel, x = run.Xp * 100 / Math.Max(1, run.XpToNext)
                    });
                foreach (var e in run.DrainEvents())
                    if (e.Kind == EventKind.LevelUp) levelUps.Add(Math.Round(run.ElapsedTicks / 60d, 1));
            }
            if (frames is not null)
            {
                var map = content.Map;
                File.WriteAllText(args[replayArg + 1], JsonSerializer.Serialize(new
                {
                    style, seed, outcome = run.Phase.ToString(), duration = content.Survivors!.DurationSeconds,
                    map = new { map.Width, map.Height, map.TileSize, route = map.Route.Select(c => new[] { c.X, c.Y }), slots = map.Foundations.Select(c => new[] { c.X, c.Y }) },
                    heroRange = content.Survivors.Hero.Attack.Range, pickup = content.Survivors.Hero.PickupRadius, aura = content.Survivors.Hero.AuraRadius,
                    enemyKinds, events = content.Survivors.Events.Select(e => new { e.AtSecond, e.Title }), cards = cardLog, frames
                }));
            }
            var gaps = levelUps.Zip(levelUps.Skip(1), (a, b) => b - a).ToArray();
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                Style = style, run.Seed, Outcome = run.Phase.ToString(), Seconds = run.ElapsedTicks / 60, run.Lives, run.Kills, run.Leaks,
                run.PlayerLevel, FirstLevelUp = levelUps.FirstOrDefault(), MedianGap = gaps.Length == 0 ? 0 : gaps.Order().ElementAt(gaps.Length / 2),
                LevelUps = levelUps.Count, OnFieldAtEnd = run.Enemies.Count, GemsLeft = run.Gems.Sum(g => g.Value),
                HeroDamage = run.Hero is { } h ? run.TowerStatistics(h.StatsId).DamageDealt : 0,
                Families = run.Families.Select(f => $"{f.FamilyId}:L{f.Level}:{f.EvolutionId ?? f.BranchId ?? "-"}"),
                Towers = run.Towers.Count, Relics = run.Relics.Select(r => r.Id), run.PassiveLevels,
                Cards = args.Contains("--cards") ? cards : null, Checksum = run.Checksum()
            }));
            success &= budget > 0 && (batch || run.Phase == (style == "idle" ? RunPhase.Defeat : RunPhase.Victory));
        }
        return success ? 0 : 1;
    }
}
