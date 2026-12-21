"""Forecast backtest: does last season's EXPECTED output predict this season better than
last season's ACTUAL output?

This is the real test of the idea. If the gap between points and expected points is
mostly luck, then expected points should be the better guide to what a player does next.

For each pair of seasons (last -> next), using only data from last season and before:
    actual     last season's points (or goals) per 60 minutes
    expected   last season's expected points (or goals) per 60, from player_points_gaps()
    career     all seasons up to last, pooled, per 60 (a longer-memory baseline)
    blend      w * expected + (1 - w) * career. w is picked on 2024->2025 only, separately
               for goals and points, then used unchanged on 2025->2026.
Each rate is multiplied by the ice time the player actually got next season, so every
method is judged on scoring rate, not on guessing his minutes.

Players: 40+ games and 12+ min a game last season, and 40+ games next season. The
in-progress season (2026) uses 10+ games, scaled the same way.

Also prints the regression check: what the 30 luckiest and unluckiest players from last
season did next season, per 82 games.

Usage (from the repo root, venv active, database container running):
    python backtest_forecast.py
"""
import os

import numpy as np
import pandas as pd
from dotenv import load_dotenv
from sqlalchemy import create_engine, text

# 2023 has no earlier season, so it has no expected baseline to forecast from.
PAIRS = [(2024, 2025), (2025, 2026)]
PARTIAL_SEASON = 2026
MIN_GAMES_LAST = 40
MIN_GAMES_NEXT = 40
MIN_GAMES_NEXT_PARTIAL = 10
MIN_TOI_PER_GAME = 12 * 60
TOP_N = 30
TUNE_PAIR = (2024, 2025)
WEIGHTS = np.round(np.arange(0, 1.0001, 0.05), 2)

MODEL_QUERY = text("""
    SELECT player_id, name, goals, points, expected_goals, expected_points, points_gap
    FROM player_points_gaps(:season, p_situation => 'all',
                            p_min_games => :min_games, p_min_toi_per_game => :min_toi)
""")

STATS_QUERY = text("""
    SELECT player_id, season, games_played, icetime_seconds, goals, points
    FROM skater_stats
    WHERE situation = 'all'
""")


def get_engine():
    load_dotenv()
    host = os.environ.get("POSTGRES_HOST", "localhost")
    port = os.environ.get("POSTGRES_PORT", "5432")
    url = (
        f"postgresql://{os.environ['POSTGRES_USER']}:{os.environ['POSTGRES_PASSWORD']}"
        f"@{host}:{port}/{os.environ['POSTGRES_DB']}"
    )
    return create_engine(url)


def build_pair(conn, stats: pd.DataFrame, last: int, nxt: int) -> pd.DataFrame:
    model = pd.read_sql(MODEL_QUERY, conn, params={
        "season": last, "min_games": MIN_GAMES_LAST, "min_toi": MIN_TOI_PER_GAME})
    for col in ("expected_goals", "expected_points", "points_gap"):
        model[col] = model[col].astype(float)   # Postgres numeric arrives as Decimal

    last_toi = stats[stats.season == last].set_index("player_id")["icetime_seconds"]
    career = stats[stats.season <= last].groupby("player_id")[["goals", "points", "icetime_seconds"]].sum()

    min_next = MIN_GAMES_NEXT_PARTIAL if nxt == PARTIAL_SEASON else MIN_GAMES_NEXT
    nxt_rows = stats[(stats.season == nxt) & (stats.games_played >= min_next)].set_index("player_id")

    df = model.set_index("player_id").join(last_toi.rename("toi_last"))
    df = df.join(career.add_prefix("career_")).join(
        nxt_rows[["games_played", "icetime_seconds", "goals", "points"]].add_suffix("_next"), how="inner")

    hours_next = df["icetime_seconds_next"] / 3600
    for stat in ("goals", "points"):
        df[f"{stat}_f_actual"] = df[stat] / (df["toi_last"] / 3600) * hours_next
        df[f"{stat}_f_expected"] = df[f"expected_{stat}"] / (df["toi_last"] / 3600) * hours_next
        df[f"{stat}_f_career"] = df[f"career_{stat}"] / (df["career_icetime_seconds"] / 3600) * hours_next
    return df


def blend(df: pd.DataFrame, stat: str, w: float) -> pd.Series:
    return w * df[f"{stat}_f_expected"] + (1 - w) * df[f"{stat}_f_career"]


def mae(df: pd.DataFrame, stat: str, forecast: pd.Series) -> float:
    return float((df[f"{stat}_next"] - forecast).abs().mean())


def main():
    rows, regression = [], []
    with get_engine().connect() as conn:
        stats = pd.read_sql(STATS_QUERY, conn)
        pairs = {pair: build_pair(conn, stats, *pair) for pair in PAIRS}

        # Pick the blend weight on the tuning pair only.
        tune = pairs[TUNE_PAIR]
        weights = {stat: min(WEIGHTS, key=lambda w: mae(tune, stat, blend(tune, stat, w)))
                   for stat in ("goals", "points")}

        for (last, nxt), df in pairs.items():
            label = f"{last}->{nxt}" + (" (in progress)" if nxt == PARTIAL_SEASON else "")
            label += " (tuned on)" if (last, nxt) == TUNE_PAIR else ""
            for stat in ("goals", "points"):
                err = {m: mae(df, stat, df[f"{stat}_f_{m}"]) for m in ("actual", "expected", "career")}
                err["blend"] = mae(df, stat, blend(df, stat, weights[stat]))
                rows.append({"pair": label, "stat": stat, "n": len(df),
                             "mae_last_actual": err["actual"], "mae_last_expected": err["expected"],
                             "mae_career_actual": err["career"], "mae_blend": err["blend"],
                             "blend_vs_career_%": 100 * (err["career"] - err["blend"]) / err["career"]})

            # Regression check, per 82 games so a short next season is comparable
            per82_last = df["points"] / df.index.map(
                stats[stats.season == last].set_index("player_id")["games_played"]) * 82
            per82_next = df["points_next"] / df["games_played_next"] * 82
            change = per82_next - per82_last
            ranked = df["points_gap"].sort_values()
            for group, ids in (("luckiest 30", ranked.index[-TOP_N:]), ("unluckiest 30", ranked.index[:TOP_N])):
                regression.append({"pair": label, "group": group,
                                   "gap_last": df.loc[ids, "points_gap"].mean(),
                                   "pts_per82_last": per82_last[ids].mean(),
                                   "pts_per82_next": per82_next[ids].mean(),
                                   "change_per82": change[ids].mean(),
                                   "share_that_moved_toward_expected": float(np.mean(
                                       np.sign(change[ids]) == -np.sign(df.loc[ids, "points_gap"])))})

    pd.set_option("display.width", 200)
    print(f"Blend weight on expected, picked on {TUNE_PAIR[0]}->{TUNE_PAIR[1]}: "
          f"goals {weights['goals']:g}, points {weights['points']:g}\n")
    print("Forecast error (MAE) for next season, lower is better:\n")
    print(pd.DataFrame(rows).round(3).to_string(index=False))
    print(f"\nWhat the most and least lucky players from last season did next season:\n")
    print(pd.DataFrame(regression).round(2).to_string(index=False))


if __name__ == "__main__":
    main()
