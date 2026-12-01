using Redesign.Core;

namespace Redesign.Infrastructure;

/// <summary>Simple published survivors witnesses. They play through ordinary commands, like a player's touch input.</summary>
public static class SurvivorsStrategy
{
    // Mid-route slots first: they cover the most road.
    private static readonly int[] SlotOrder = [3, 4, 2, 7, 5, 1, 8, 10, 6, 9, 0, 11];

    public static IEnumerable<GameCommand> Commands(Simulation run, string style = "frost")
    {
        if (run.PendingPlacement is not null)
        {
            var slot = SlotOrder.First(i => run.Towers.All(t => t.Foundation != i));
            yield return new PlaceTower(slot);
            yield break;
        }
        if (run.CardOffers.Count > 0) { yield return new ChooseCard(PickCard(run, style).Id); yield break; }
        if (style == "idle" || run.Tick % 15 != 0 || run.Hero is not { } hero) yield break;
        // Collect the nearest gem; with nothing to collect, stand among the towers to empower them.
        var gem = run.Gems.MinBy(g => ((g.Position - hero.Position).LengthSquared, g.Id));
        var home = run.Towers.Count == 0 ? hero.Position : new Point(run.Towers.Average(t => t.Position.X), run.Towers.Average(t => t.Position.Y));
        yield return new MoveHero(gem?.Position ?? home);
    }

    private static CardOffer PickCard(Simulation run, string style)
    {
        var (branches, relics) = style switch
        {
            "fire" => (new[] { "pitchbow", "sun", "echo" }, new[] { "kiln-heart", "split-lens", "echo-spindle" }),
            "steel" => (["ballista", "rime", "echo"], ["barbed-relay", "echo-spindle", "winter-glass"]),
            _ => (["ballista", "rime", "breach"], ["winter-glass", "barbed-relay", "split-lens"])
        };
        int Score(CardOffer c) => c.Kind switch
        {
            CardKind.Heal => run.Lives <= 6 ? 0 : 99,
            CardKind.Evolve => 1,
            CardKind.Specialize => Array.IndexOf(branches, c.TargetId) >= 0 ? 2 : 60,
            CardKind.NewTower => run.Families.Count < 3 && run.Family(c.TargetId) is null ? 3 : 6,
            CardKind.TowerLevel => 4,
            CardKind.Relic => Array.IndexOf(relics, c.TargetId) >= 0 ? 5 : run.Lives <= 10 && c.TargetId == "reinforced-gate" ? 5 : 40,
            CardKind.Passive => c.TargetId is "might" or "haste" ? 7 : 30,
            _ => 50
        };
        return run.CardOffers.OrderBy(Score).ThenBy(c => c.Id, StringComparer.Ordinal).First();
    }
}
