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

6. **Points model (`sql/player_points_gaps.sql`, `backtest_points.py`).** Points can run hot three ways: his own finishing, his teammates' finishing while he is on the ice, and how often he gets a point on those goals. Before modelling them I checked which carry over from 2024 to 2025 (40+ GP both seasons):

| Stat | Year-over-year r | Reads as |
|------|------------------|----------|
| xG per 60 | 0.93 | skill |
| Primary-assist share (assists per teammate goal) | 0.33 F / 0.42 D | partly skill |
| Own finishing (G/xG) | 0.17 | mostly luck |
| On-ice finishing (on-ice GF/xGF) | 0.17 | mostly luck |
| Secondary-assist share | 0.10 F / 0.25 D | mostly luck |

   IPP looked very repeatable (0.86) until I split forwards and defensemen (0.34 and 0.59), so assist shares are shrunk toward a **position** average. Expected points = expected goals + (on-ice xGF x on-ice ratio - expected goals) x (primary + secondary share). The gap splits exactly into own shooting + teammates + assist share (tested).

   **Honest backtest this time:** k values picked on 2024 only, then 2025 scored as unseen data. Baseline = same function with every k huge (league finishing, position-average shares).

| Season | Subset | Average MAE | Personal MAE | Improvement |
|--------|--------|-------------|--------------|-------------|
| 2024 (tuned) | everyone (n=529) | 6.664 | 5.559 | 16.6% |
| 2024 (tuned) | 20+ xG of history (n=129) | 10.155 | 7.304 | 28.1% |
| 2025 (unseen) | everyone (n=531) | 6.563 | 5.201 | 20.8% |
| 2025 (unseen) | 20+ xG of history (n=261) | 8.200 | 5.886 | 28.2% |

   - Chosen: k_onice = 100, k_primary = 10, k_secondary = 50 (k_goals stays 40). All three are inside the grid, not at an edge.
   - The best k picked by looking at 2025 itself scores 5.194 vs 5.201, so tuning on 2024 cost almost nothing.
   - k_goals = 40 was chosen on both seasons in the goals backtest, so that one part is not fully out of sample.
   - The backtest calls the SQL function, so it tests exactly what the API and the page use.

## Limitations

- Measures how well shot quality plus a player's own finishing rate explains the goals he scored that season. It is not yet a forecast of next season.
- Only two test seasons. 2024 has just one prior season to build baselines from.
- `all` mixes even-strength and power play finishing. Power play goals depend on role as well as luck. This shows most in the points model: power-play defensemen (Bouchard, Karlsson) look hot.
- A fast-improving young player (Celebrini in 2025) looks lucky, because his history is short and from a weaker version of him.
- Goals are very random, so most of the remaining error cannot be removed.
- Players with little history (rookies) mostly get the league-average baseline.

## Next

- [x] Rerun the baseline for 2026 with `k = 40` (now `sql/player_gaps.sql`).
- [ ] Rerun the backtest with `SITUATION = "5on5"` and compare.
- [ ] Split the baseline by situation (5v5 and power play) and add them together.
- [ ] Backtest as a true forecast: use past seasons to predict next season's goals.
- [ ] Add on-ice stats (team shooting luck) and configurable fantasy scoring.
- [x] C# API over the results (`/leaders?metric=goals|points`).
- [ ] The agent that queries it.
