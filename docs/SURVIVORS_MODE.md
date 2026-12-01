# Survivors mode — experimental (branch `kerm-develop`)

Started 2026-12-01. An experiment that turns the expedition into a Vampire Survivors–style tower defense for mobile. It lives beside the expedition: `expedition.json` and every existing test/scenario are unchanged (same checksums).

## The idea in one breath

You are a hero walking a tower defense map. Enemies walk the road; towers fire by themselves. Dead enemies drop XP gems that **you must walk over to collect**. A full XP bar freezes the game and offers three cards. Survive 10 minutes, then kill whatever is left (including the boss at 9:00).

Two inputs only, so it works on a phone:
1. **Drag** to move the hero (`MoveHero(point)`).
2. **Tap** a card (`ChooseCard(id)`), and when the card is a tower, tap a glowing slot (`PlaceTower(slot)`).

No gold, no shop, no selling, no targeting menus, no wave button.

## Rules (all in `Core/Simulation.Survivors.cs`)

| Topic | Rule |
|---|---|
| Start | The first action is placing the free starting tower; then `StartWave` starts the clock. |
| Clock | `SpawnRule`s spawn continuously, their interval easing from start to end. `TimedEvent`s add swarms, elites and the boss at fixed seconds. Enemy health grows `healthPercentPerMinute`. |
| Win / lose | Victory once the clock has run out, nothing is queued and the field is clear. Defeat when citadel health reaches 0 (leaks, as before). |
| XP | Each kill drops a gem worth the enemy's `bounty`. The hero collects gems within its pickup radius. Level n needs `xpBase + xpGrowth × (n − 1)`. Past `maxGems`, value merges into the oldest gem. |
| Cards | Three per level-up, from a seeded shuffle. The game is frozen until you choose; a pending choice cannot be unpaused. While you own fewer than two tower families, one card always offers a new family. One card always grows something you own when possible. |
| Tower families | Level, specialization and evolution belong to the family, like a Survivors weapon: every Prism shares the Prism's level. A new tower of an owned family joins at the family's level. |
| Levels | Each level adds `levelDamagePercent` damage and `levelHastePercent` fire rate. At `specializeLevel` the level card becomes the two existing branch cards (Rime/Sun etc.), shown as a pair. Max `maxTowerLevel`. |
| Evolution | Max-level branch + its paired relic → an EVOLVE card (Rime + Winter Glass → Blizzard Lens, Ballista + Barbed Relay → Storm Ballista, Sun + Kiln Heart → Solar Crown, Echo + Echo Spindle → Thunder Mortar). |
| Relics / passives | Expedition relics are one-shot cards (War Chest is invalid: no gold). Passives level up: Might (damage), Clockwork (fire rate), Lodestone (pickup radius), Light Boots (hero speed). "Mend the Gate" heals when nothing else is left. |
| Hero | Weak auto-attack on the nearest enemy (uses tower attack data, so statuses/reactions work). Towers inside the hero's aura fire `auraHastePercent` faster. So the decision is always: collect gems, empower towers, or catch leakers. |

Effective tower stats are rebuilt from unmodified content on every change, so cards never compound.

## Content knobs

Everything is in `Game/Content/survivors.json` (`survivors` section). The portrait map "Lantern Pass" is 9×15 tiles with 12 slots. Difficulty is mainly `healthPercentPerMinute` (currently 30) and the spawn intervals; pacing is `xpBase`/`xpGrowth`.

## Bot results (`SimRunner --survivors --balance`)

The bot collects the nearest gem, otherwise stands among its towers, and picks cards by a fixed priority. It is a perfect collector, so it is easier on itself than a human will be.

| Strategy | Seed 1 | Seed 7 | Seed 42 |
|---|---|---|---|
| frost (Ballista/Rime/Breach) | Win, 20/20 health | Win, 20/20 | Win, 20/20 |
| fire (Pitchbow/Sun/Echo) | Win, 16/20 | Lose at 5:43 | Win, 15/20 |
| steel (Ballista/Rime/Echo) | Win, 20/20 | Win, 20/20 | Win, 20/20 |
| idle hero (never moves) | Lose at 2:13 | Lose at 3:54 | Lose at 3:28 |

First level-up ≈ 14.5 s, then a card about every 19 s (~34 levels per run). At 36%/min health growth, runs either snowball or collapse around minutes 4–7; 30% was chosen as a forgiving first playable. Moving the hero clearly matters (idle always loses). Fire is the weakest build; Storm Ballista is the strongest evolution.

Run it: `dotnet Redesign-Evolution/SimRunner/bin/Debug/net8.0/Redesign.SimRunner.dll --survivors --balance` (add `--strategy fire --seed 7 --cards` for one run with its card log, or `--replay out.json` to record frames).

## Not done yet

- **Godot presentation**: `GameRoot` still loads the expedition in landscape. Next: a portrait scene with drag-to-move, a card overlay, gems and the hero.
- Android export smoke test (C# on Android/iOS is still experimental in Godot 4).
- Meta progression (unlocks between runs), more heroes, a second map.
- Human playtests: tune first level-up (target ~10 s) and difficulty from real play, not bots.
