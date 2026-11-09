# puck-luck: project notes

**Goal:** find NHL skaters who are scoring above or below what their shot quality and their own track record would predict.

Data: season-level skater stats from [MoneyPuck.com](https://moneypuck.com/data.htm) (free for non-commercial use, credited here).

## Setup

- Postgres 16 in Docker (`docker-compose.yml`), credentials in `.env` (not committed).
- `schema.sql`: `players` plus `skater_stats`, one row per player, season, and game situation (`all`, `5on5`, `5on4`, `4on5`, `other`). `season` is the starting year (2024 = 2024-25).
- `load_data.py`: loads each CSV in one transaction, upserts so it can be re-run safely, and checks the data before loading (expected columns, season matches filename, no duplicate keys, points = goals + assists).
- 2026 is the in-progress 2026-27 season. It is only used for the current list, not for testing the model.

## Decisions and why

- **MoneyPuck over Natural Stat Trick.** NST needed a filter-and-download for every file and had no player ID (two different Elias Petterssons on the same team). MoneyPuck has `playerId`, and individual and on-ice stats come in one file per season.
- **Key is (`playerId`, `season`, `situation`).** Verified no duplicates. Team and position live on the season row, since both can change.

## What I tried and what I learned

1. **Goals minus expected goals (xG) at 5v5.** The top of the list was Caufield, Thompson, Kempe, MacKinnon, Celebrini. Nobody is surprised those players score. xG measures shot quality, not who is shooting, so elite finishers always beat it. The list was mostly skill, not luck.
2. **Fix: compare each player to his own history.** Expected goals = this season's xG times his past goals/xG ratio, shrunk toward the league ratio so small histories do not produce wild baselines. `k` is the shrinkage strength in xG units. See `baseline.sql`.
3. **Bug: I only had 5v5.** The first query filtered to 5v5, so goal totals were lower than the real season totals (Caufield 33 was even-strength only). `situation` is now a parameter in `baseline.sql`.
4. **Bug: ice-time filter on a partial season.** A 300-minute season-total cutoff only let defensemen through in 2026. Replaced it with a per-game filter (at least 10 games, at least 12 minutes a game).
5. **Backtest (`backtest.py`).** For 2024 and 2025, compared league-ratio xG vs. personal-ratio xG against actual goals, using only earlier seasons for the baseline.

| Season | Subset | Naive MAE | Personal MAE (k=40) | Improvement |
|--------|--------|-----------|---------------------|-------------|
| 2024 | everyone (n=529) | 3.130 | 2.932 | 6.3% |
| 2024 | 20+ xG of history (n=129) | 4.708 | 4.288 | 8.9% |
| 2025 | everyone (n=531) | 3.102 | 2.882 | 7.1% |
| 2025 | 20+ xG of history (n=261) | 4.034 | 3.578 | 11.3% |

- `k=1` was worse than the naive model (-9% and -7% for everyone): trusting a small personal history too much adds noise.
- `k=40` was best or tied for best in both seasons, so the choice held up on a second season.
- `k=15` and `k=100` were close behind, so the result is not fragile.

## Limitations

- Measures how well shot quality plus a player's own finishing rate explains the goals he scored that season. It is not yet a forecast of next season.
- Only two test seasons. 2024 has just one prior season to build baselines from.
- `all` mixes even-strength and power play finishing. Power play goals depend on role as well as luck.
- Goals are very random, so most of the remaining error cannot be removed.
- Players with little history (rookies) mostly get the league-average baseline.

## Next

- [ ] Rerun `baseline.sql` for 2026 with `k = 40`.
- [ ] Rerun the backtest with `SITUATION = "5on5"` and compare.
- [ ] Split the baseline by situation (5v5 and power play) and add them together.
- [ ] Backtest as a true forecast: use past seasons to predict next season's goals.
- [ ] Add on-ice stats (team shooting luck) and configurable fantasy scoring.
- [ ] C# API over the results, then the agent that queries it.
