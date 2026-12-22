# Mission pickups: set what a pile pays

<!-- diataxis: how-to -->

**Mission Pickups** on the launcher's **Settings** page sets what a pile on the map pays when it is picked up: Forge
Credits, medals and requisition slips. The boxes start at HellForge's own amounts.

## Change an amount

1. Open **Settings** and find **MISSION PICKUPS**, under **MISSION REWARDS**.
2. Type a new amount in a box. It is saved at once.
3. Pick up a pile. A change applies to the next pile.

The section is locked while a session runs. Stop the session to change an amount.

Each box is one amount a pile can pay, and the percentage above it is how often a pile pays that amount. Which amount a
pile pays is fixed by the pile itself, so the percentages cannot be changed.

## Presets

| Button | Sets |
| --- | --- |
| Default Pickups | HellForge's own amounts. |
| Accelerated Pickups | Forge Credits 25, 50, 100 and 200; medals 2, 5 and 10; requisition 100, 250 and 500. |

A preset replaces all ten amounts, and you can still edit any box after it. An emptied box goes back to its default.

## What each kind pays

| Kind | Default amounts | How often |
| --- | --- | --- |
| Forge Credits | 10, 20, 50, 100 | 75%, 17%, 6%, 2% |
| Medals | 1, 2, 5 | 75%, 20%, 5% |
| Requisition | 50, 100, 200 | 75%, 20%, 5% |

An amount is capped per pile: 10,000 Forge Credits, 250 medals and 50,000 requisition. A profile holds no more medals
or requisition than that.

## In co-op

The HellForge of the player who picks a pile up answers the game with its own amount for every player named. Each
other player's HellForge then pays that player's profile from its own settings, so players with different amounts keep
different totals.

## The file

The installation's `mission-pickups.json` holds only the amounts you changed, numbered from 1 in the order of the boxes.
Deleting it restores the defaults.

```json
{ "forgeCredits": { "4": 150 }, "medals": { "3": 10 } }
```

When a pile pays, the backend writes the amount and which machine's settings it used to `mission-pickups.log` in the
session's evidence folder.
