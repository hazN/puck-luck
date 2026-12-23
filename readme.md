# Puck Luck

NHL analytics that flags skaters who are scoring above or below what their shot quality, their linemates and their own history predict, and tests whether those players move back toward expected.

Data: season-level skater stats from [MoneyPuck.com](https://moneypuck.com/data.htm), free for non-commercial use and credited here. Only derived stats are published.

**Results on a season the model never saw (2025-26):**
- Expected points from each player's own history are off by **5.20 points** per player, against 6.56 using league averages: **20.8% better**.
- Last season's expected rates, blended with career rates, predicted the next season better than actual points, career points, or expected rates alone (one held-out season so far, 2026-27, still in progress).
- The 30 luckiest players of 2024-25 scored **11.6 fewer points per 82 games** the next season; the 30 unluckiest scored 9.8 more.

## How it fits together

```mermaid
flowchart LR
    CSV["MoneyPuck season CSVs"] -->|"load_data.py<br/>validate, upsert"| DB[("PostgreSQL 16<br/>players, skater_stats")]
    DB --> FN["SQL functions<br/>player_gaps<br/>player_points_gaps<br/>player_points_gaps_split"]
    FN --> BT["Python backtests"]
    FN --> API["ASP.NET Core API<br/>/leaders, /players,<br/>/players/history"]
    FN --> EXP["export_snapshot.py"] --> JSON["Static JSON"] --> WEB["Portfolio page<br/>GitHub Pages"]
    API --> AG["LLM agent<br/>Gemini tool calls"] --> CHAT["Local chat page"]
```

- **The model lives in SQL.** `player_gaps()` (goals) and `player_points_gaps()` (points) are Postgres functions, so the API, the backtests and the portfolio page all get the same numbers from one place.
- **Backtests call those same functions.** k values are picked on 2024 only and scored on 2025 as unseen data.
- **The API** is a thin, validated layer over the functions. User input is only ever passed as SQL parameters; the one value placed in SQL text is a whitelisted ASC/DESC.
- **The agent** answers plain-English questions by calling the API as tools, so its numbers come from the data, not from the model's memory.

## Run it locally (Windows, PowerShell)

1. Copy `.env.example` to `.env` and fill in a database password (and a Gemini key for the agent).
2. Start Postgres and the API: `docker compose up -d --build`
3. On a fresh database, create the tables and functions (PowerShell has no `<`, so pipe the files in):
   ```powershell
   Get-Content schema.sql | docker compose exec -T db psql -U hockey -d hockey
   Get-ChildItem sql\*.sql | ForEach-Object { Get-Content $_ | docker compose exec -T db psql -U hockey -d hockey }
   ```
4. Load the data: put MoneyPuck's skater files in `data/raw/` as `moneypuck_skaters_<year>.csv`, then
   ```powershell
   python -m venv .venv; .venv\Scripts\activate; pip install -r requirements.txt
   python load_data.py
   ```
5. Tests (Docker must be running; integration tests start their own Postgres with Testcontainers): `dotnet test`
6. Agent chat page: `python agent\server.py`, then open http://localhost:8090

## API

| Endpoint | Returns |
|---|---|
| `GET /health` | `{"status": "ok"}` |
| `GET /leaders?season=&metric=goals\|points&direction=over\|under&situation=&position=&limit=` | Players furthest above or below expected. `position` is C, L, R, D, or F for any forward. Points results split the gap into own shooting, teammates and assist share. |
| `GET /players?name=&season=&situation=` | One player's full line: games, ice time, goals, assists, shots, hits, blocks, on-ice goals, and both models' gaps. Partial names match up to 5 players. |
| `GET /players/history?name=&situation=` | The same line for every season. Several matching players return 409 with their names. |

Defaults: the latest season, `situation=all`. Bad input returns 400 with a message; validation lives in `LeaderQueryParser` and `PlayerQueryParser`.

## LLM agent (`agent/`)

- **Tools:** `get_leaders`, `get_player` and `get_player_history`, defined in `tools.py` with descriptions that tell the model when to use each one and what the fields mean.
- **The loop (`agent.py`):** send the conversation and tools to Gemini (through its OpenAI-compatible endpoint), run each tool call against the API, send the result back, and repeat until it answers. At most 5 steps per question.
- **Guardrails:** the system prompt limits answers to facts in the tool results. The API validates every argument the model sends, and errors go back to the model so it can correct itself.
- **Cost:** Flash-Lite on Gemini's free tier, which doesn't charge without billing turned on. On top of that, `budget.py` caps model calls and tokens per day (kept in `agent/usage.json`), each reply is capped at 1000 tokens, and the chat server allows 10 questions a minute, 500 characters each, and only listens on 127.0.0.1.
- **Chat page (`server.py`, `chat.html`):** keeps each conversation on the server, because Gemini's `thought_signature` has to be sent back unchanged. The page shows which tools ran, and renders the model's markdown without ever parsing it as HTML.

## Tests and CI

xUnit unit tests for the parsers, plus integration tests that run the SQL functions and the real app (`WebApplicationFactory`) against a Postgres started by Testcontainers. GitHub Actions runs them on every push to `main` and every pull request.

# Project notes

## Data and schema

- Postgres 16 in Docker (`docker-compose.yml`), credentials in `.env` (not committed).
- `schema.sql`: `players` plus `skater_stats`, one row per player, season, and game situation (`all`, `5on5`, `5on4`, `4on5`, `other`). `season` is the starting year (2024 = 2024-25).
- `load_data.py`: loads each CSV in one transaction, upserts so it can be re-run safely, and checks the data before loading (expected columns, season matches filename, no duplicate keys, points = goals + assists).
- 2026 is the in-progress 2026-27 season. It is only used for the current list, not for testing the model.

## Decisions and why

- **MoneyPuck over Natural Stat Trick.** NST needed a filter-and-download for every file and had no player ID (two different Elias Petterssons on the same team). MoneyPuck has `playerId`, and individual and on-ice stats come in one file per season.
- **Key is (`playerId`, `season`, `situation`).** Verified no duplicates. Team and position live on the season row, since both can change.

## What I tried and what I learned

1. **Goals minus expected goals (xG) at 5v5.** The top of the list was Caufield, Thompson, Kempe, MacKinnon, Celebrini. Nobody is surprised those players score. xG measures shot quality, not who is shooting, so elite finishers always beat it. The list was mostly skill, not luck.
2. **Fix: compare each player to his own history.** Expected goals = this season's xG times his past goals/xG ratio, shrunk toward the league ratio so small histories do not produce wild baselines. `k` is the shrinkage strength in xG units. Now `sql/player_gaps.sql`.
3. **Bug: I only had 5v5.** The first query filtered to 5v5, so goal totals were lower than the real season totals (Caufield 33 was even-strength only). `situation` is now a parameter of `player_gaps()`.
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

7. **Even strength vs. power play (`sql/player_points_gaps_split.sql`, `backtest_situations.py`).** League goals/xG is about 1.01 on the PP and 0.98 at 5on5, so I ran the points model separately for 5on5, 5on4 and "other" (`all - 5on5 - 5on4`, built by subtraction because about 1% of goals aren't in any of MoneyPuck's four splits) and added them up. Each bucket has its own league ratio and position shares; players qualify on their `all` row.

| Model, points MAE | 2024 (tuned) | 2025 (unseen) |
|-------------------|--------------|---------------|
| one model, all situations | 5.559 | **5.201** |
| split, same k | 5.683 | 5.284 |
| split, own k picked on 2024 (5/50/5/25) | 5.525 | 5.233 |
| split, best k in hindsight on 2025 | | 5.208 |

   - **It didn't help.** Even picking k by looking at 2025 the split can't beat the single model. Splitting cuts each player's history into smaller pieces, and the PP piece is mostly noise.
   - Tuning the split for points also made its goals worse (4.1% better than average vs 7.1% for the single model).
   - Kept as a diagnostic: it shows where a gap came from. Bouchard's +23.6 in 2025 was +15.1 at even strength and only +1.2 on the PP, which disproved my guess that PP defensemen only look hot because situations are mixed.

8. **Forecast backtest (`backtest_forecast.py`).** The real test of the idea: does last season's *expected* output predict next season better than last season's *actual* output? Each predictor is a per-60 rate times the TOI the player actually got next season. Players: 40+ GP and 12+ min last season, 40+ GP next season (10+ for 2026, in progress).

| Pair | Stat | Last actual | Last expected | Career actual | Blend |
|------|------|-------------|---------------|---------------|-------|
| 2024 -> 2025 (tuned) | goals | 4.304 | 4.112 | 4.040 | **3.891** |
| 2024 -> 2025 (tuned) | points | 7.571 | 7.524 | 7.067 | **6.970** |
| 2025 -> 2026 (39 GP max) | goals | 2.315 | 2.105 | 2.159 | **2.093** |
| 2025 -> 2026 (39 GP max) | points | 3.930 | 3.771 | 3.692 | **3.646** |

   - Expected beat actual in all four, but only by 0.6% for 2025 points. Career actual (all seasons pooled) was better again for points: one season of expected points is too little history on its own.
   - Regression to the mean is clear: the 30 luckiest players of 2024 scored 11.6 fewer points per 82 games in 2025, and the 30 unluckiest scored 9.8 more. 73% and 80% of them moved toward their expected numbers.
   - **Blend:** `w * last expected + (1 - w) * career actual`, per 60. w is picked on 2024 -> 2025 only (0.45 for goals, 0.25 for points, grid step 0.05) and used unchanged on 2025 -> 2026, where it beats every single predictor: 3.1% better than career for goals and 1.2% for points. The best w in hindsight on 2025 -> 2026 (0.7 and 0.4) scores 2.083 and 3.637, so the tuned weights are close.
   - Points lean on career more than goals do, which fits: assists depend on linemates and role, which carry over from year to year, while finishing over xG mostly doesn't.
   - I also tried swapping last season's actual for its expected inside the career total. It was worse than career alone (7.613 for 2025 points), so I dropped it.
   - The test pair is a partial season (up to 39 GP), and only one pair is held out. Worth re-running when 2026 finishes.
   - 2023 has no earlier season, so it can't be forecast from.

9. **Bug: power play and penalty kill results were always empty.** The 12-minutes-a-game filter from item 4 was checked against the situation's own ice time, and nobody plays 12 minutes a game on the power play, so `player_gaps(2026, '5on4')` returned 0 rows. The LLM agent found it: it answered "no players meet the criteria" for a power-play question. Both functions now qualify players on their `all` row, like the split model already did. `all` results and every backtest are unchanged. 49 players now have the API's 20 xG of earlier PP history; the penalty kill still has none, because shorthanded scoring is too rare to build that much history.

## Limitations

- The main model explains the season a player is having. The forecast backtest (see 8) is the test of whether it predicts the next one, and it has one full held-out pair so far.
- Only two test seasons. 2024 has just one prior season to build baselines from.
- `all` mixes even-strength and power play finishing. A separate EV/PP model didn't predict better (see 7), but a player whose PP role changes a lot can still look lucky or unlucky.
- A fast-improving young player (Celebrini in 2025) looks lucky, because his history is short and from a weaker version of him.
- Goals are very random, so most of the remaining error cannot be removed.
- Players with little history (rookies) mostly get the league-average baseline.

## Next

- [x] Rerun the baseline for 2026 with `k = 40` (now `sql/player_gaps.sql`).
- [ ] Rerun the backtest with `SITUATION = "5on5"` and compare.
- [x] Split the baseline by situation (5v5 and power play) and add them together. No better than one model (see 7).
- [x] Backtest as a true forecast: use past seasons to predict next season's goals (see 8).
- [x] Forecast that combines career and expected rates (see 8).
- [ ] Add on-ice stats (team shooting luck) and configurable fantasy scoring.
- [x] C# API over the results (`/leaders`, `/players`, `/players/history`).
- [x] The agent that queries it (`agent/`).
- [ ] Measure the agent: a small set of questions with the tool calls each should make, scored per model.
- [ ] Deploy to AWS with Terraform.
