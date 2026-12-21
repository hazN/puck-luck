"""Backtest: does splitting even strength and the power play explain points better than
one 'all situations' model?

Models compared, each scored against the goals and points players actually had:
    average   player_points_gaps('all') with every k huge: league and position averages
    all       player_points_gaps('all') with its tuned k (picked on 2024 in backtest_points.py)
    split     player_points_gaps_split(): the same model per bucket (5on5, 5on4, the rest)

The split gets its own k search, on 2024 ONLY, and 2025 is scored afterwards as a season
the k values never saw. It is also scored with the 'all' model's k, untouched, so we can
see whether any gain comes from the split itself or from retuning.

Both functions qualify players from the 'all' row, so every model scores the same players.

Usage (from the repo root, venv active, database container running):
    python backtest_situations.py
"""
import itertools
import os

import pandas as pd
from dotenv import load_dotenv
from sqlalchemy import create_engine, text

TUNE_SEASON = 2024
TEST_SEASON = 2025
ALL_K = (40, 100, 10, 50)      # k_goals, k_onice, k_primary, k_secondary from backtest_points.py
NAIVE_K = 1e9

# Per-bucket histories are smaller than 'all', so the split prefers smaller k; the grid
# goes low enough that the chosen values land inside it, not on an edge.
K_GOALS = [5, 10, 20, 40]
K_ONICE = [10, 25, 50, 100]
K_PRIMARY = [1, 2, 5, 10]
K_SECONDARY = [5, 10, 25, 50]

MIN_GAMES = 40                 # same cutoffs as the other backtests
MIN_TOI_PER_GAME = 12 * 60

ALL_QUERY = text("""
    SELECT player_id, goals, points, expected_goals, expected_points
    FROM player_points_gaps(:season, p_situation => 'all',
                            p_k_goals => :k_goals, p_k_onice => :k_onice,
                            p_k_primary => :k_primary, p_k_secondary => :k_secondary,
                            p_min_games => :min_games, p_min_toi_per_game => :min_toi)
""")

SPLIT_QUERY = text("""
    SELECT player_id, goals, points, expected_goals, expected_points
    FROM player_points_gaps_split(:season,
                                  p_k_goals => :k_goals, p_k_onice => :k_onice,
                                  p_k_primary => :k_primary, p_k_secondary => :k_secondary,
                                  p_min_games => :min_games, p_min_toi_per_game => :min_toi)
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


def run(conn, query, season, ks) -> pd.DataFrame:
    k_goals, k_onice, k_primary, k_secondary = (float(k) for k in ks)
    df = pd.read_sql(query, conn, params={
        "season": season, "k_goals": k_goals, "k_onice": k_onice,
        "k_primary": k_primary, "k_secondary": k_secondary,
        "min_games": MIN_GAMES, "min_toi": MIN_TOI_PER_GAME,
    })
    for col in ("expected_goals", "expected_points"):
        df[col] = df[col].astype(float)   # Postgres numeric arrives as Decimal
    return df.set_index("player_id").sort_index()


def mae(df: pd.DataFrame, actual: str, expected: str) -> float:
    return float((df[actual] - df[expected]).abs().mean())


def main():
    with get_engine().connect() as conn:
        # 1. Tune the split on 2024 only.
        grid = []
        for ks in itertools.product(K_GOALS, K_ONICE, K_PRIMARY, K_SECONDARY):
            df = run(conn, SPLIT_QUERY, TUNE_SEASON, ks)
            grid.append({"k_goals": ks[0], "k_onice": ks[1], "k_primary": ks[2], "k_secondary": ks[3],
                         "tune_points_mae": mae(df, "points", "expected_points")})
        grid = pd.DataFrame(grid).sort_values("tune_points_mae")
        best = tuple(grid.iloc[0][["k_goals", "k_onice", "k_primary", "k_secondary"]])

        print(f"Split k picked on {TUNE_SEASON} only. Best 5:")
        print(grid.head(5).round(3).to_string(index=False))
        print(f"\nChosen for split: k_goals={best[0]:g}, k_onice={best[1]:g}, "
              f"k_primary={best[2]:g}, k_secondary={best[3]:g}\n")

        # 2. Score every model on both seasons.
        rows = []
        for season in (TUNE_SEASON, TEST_SEASON):
            models = {
                "average": run(conn, ALL_QUERY, season, (NAIVE_K,) * 4),
                "all": run(conn, ALL_QUERY, season, ALL_K),
                "split, all-model k": run(conn, SPLIT_QUERY, season, ALL_K),
                "split, own k": run(conn, SPLIT_QUERY, season, best),
            }
            players = {len(df) for df in models.values()}
            assert len(players) == 1, f"models scored different players in {season}: {players}"
            base = models["average"]
            for name, df in models.items():
                assert (df["points"] == base["points"]).all(), "actual points differ between models"
                rows.append({
                    "season": season,
                    "role": "tuned on" if season == TUNE_SEASON else "test (unseen)",
                    "model": name, "n": len(df),
                    "goals_mae": mae(df, "goals", "expected_goals"),
                    "points_mae": mae(df, "points", "expected_points"),
                })

    results = pd.DataFrame(rows)
    for season in (TUNE_SEASON, TEST_SEASON):
        s = results.season == season
        avg = results[s & (results.model == "average")].iloc[0]
        results.loc[s, "points_vs_average_%"] = 100 * (avg.points_mae - results[s].points_mae) / avg.points_mae
        results.loc[s, "goals_vs_average_%"] = 100 * (avg.goals_mae - results[s].goals_mae) / avg.goals_mae

    pd.set_option("display.width", 200)
    print(results.round(3).to_string(index=False))


if __name__ == "__main__":
    main()
