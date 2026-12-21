"""Backtest for the points model in sql/player_points_gaps.sql.

Question: does expected points built from a player's own history (finishing, on-ice
finishing, assist shares) explain his points better than league and position averages?

This calls the SQL function itself, so it tests exactly what the API and the page use.
    naive    = the same function with every k huge: league finishing, league on-ice
               finishing and position-average assist shares for everyone
    personal = the function with tuned k values

To keep the result honest the k values are picked on 2024 ONLY (TUNE_SEASON), and
2025 (TEST_SEASON) is scored with those values afterwards, as a season they never saw.
k_goals stays at 40, the value player_gaps already uses. Note that 40 was chosen in
backtest.py by looking at both seasons, so it is not fully out of sample.

Usage (from the repo root, venv active, database container running):
    python backtest_points.py
"""
import itertools
import os

import numpy as np
import pandas as pd
from dotenv import load_dotenv
from sqlalchemy import create_engine, text

SITUATION = "all"
TUNE_SEASON = 2024
TEST_SEASON = 2025
K_GOALS = 40
K_ONICE = [50, 100, 200, 500, 1000]
K_PRIMARY = [5, 10, 25, 50, 100]
K_SECONDARY = [25, 50, 100, 200, 500]
NAIVE_K = 1e9                  # big enough that every baseline is the league/position average

MIN_GAMES = 40                 # same cutoffs as backtest.py
MIN_TOI_PER_GAME = 12 * 60
MIN_PRIOR_XG = 20

QUERY = text("""
    SELECT player_id, points, expected_points, prior_xg
    FROM player_points_gaps(:season,
                            p_situation => :situation,
                            p_k_goals => :k_goals,
                            p_k_onice => :k_onice,
                            p_k_primary => :k_primary,
                            p_k_secondary => :k_secondary,
                            p_min_games => :min_games,
                            p_min_toi_per_game => :min_toi)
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


def expected(conn, season, k_goals, k_onice, k_primary, k_secondary) -> pd.DataFrame:
    df = pd.read_sql(QUERY, conn, params={
        "season": season, "situation": SITUATION, "k_goals": k_goals, "k_onice": k_onice,
        "k_primary": k_primary, "k_secondary": k_secondary,
        "min_games": MIN_GAMES, "min_toi": MIN_TOI_PER_GAME,
    })
    for col in ("expected_points", "prior_xg"):
        df[col] = df[col].astype(float)   # Postgres numeric arrives as Decimal
    return df


def mae(df: pd.DataFrame) -> float:
    return float((df["points"] - df["expected_points"]).abs().mean())


def rmse(df: pd.DataFrame) -> float:
    return float(np.sqrt(((df["points"] - df["expected_points"]) ** 2).mean()))


def main():
    engine = get_engine()
    with engine.connect() as conn:
        # 1. Pick k on the tuning season only.
        grid = []
        for k_on, k_p1, k_p2 in itertools.product(K_ONICE, K_PRIMARY, K_SECONDARY):
            grid.append({"k_onice": k_on, "k_primary": k_p1, "k_secondary": k_p2,
                         "tune_mae": mae(expected(conn, TUNE_SEASON, K_GOALS, k_on, k_p1, k_p2))})
        grid = pd.DataFrame(grid).sort_values("tune_mae")
        best = grid.iloc[0]
        # float(): psycopg2 can't send numpy floats as query parameters
        ks = (K_GOALS, float(best.k_onice), float(best.k_primary), float(best.k_secondary))

        print(f"Situation: {SITUATION}. k picked on {TUNE_SEASON} only.\n")
        print("Best 5 on the tuning season:")
        print(grid.head(5).round(3).to_string(index=False))
        print(f"\nChosen: k_goals={K_GOALS}, k_onice={best.k_onice:g}, "
              f"k_primary={best.k_primary:g}, k_secondary={best.k_secondary:g}\n")

        # 2. Score both seasons with the chosen k against the naive model.
        rows = []
        for season in (TUNE_SEASON, TEST_SEASON):
            naive = expected(conn, season, NAIVE_K, NAIVE_K, NAIVE_K, NAIVE_K)
            personal = expected(conn, season, *ks)
            both = naive.merge(personal, on=["player_id", "points", "prior_xg"], suffixes=("_naive", ""))
            for label, mask in [("everyone", both["prior_xg"] >= 0),
                                (f"{MIN_PRIOR_XG}+ prior xG", both["prior_xg"] >= MIN_PRIOR_XG)]:
                sub = both[mask]
                n = sub.rename(columns={"expected_points": "_", "expected_points_naive": "expected_points"})
                n_mae, p_mae = mae(n), mae(sub)
                rows.append({
                    "season": season,
                    "role": "tuned on" if season == TUNE_SEASON else "test (unseen)",
                    "subset": label, "n": len(sub),
                    "naive_mae": n_mae, "personal_mae": p_mae,
                    "naive_rmse": rmse(n), "personal_rmse": rmse(sub),
                    "mae_improvement_%": 100 * (n_mae - p_mae) / n_mae,
                })

        # 3. How much did tuning on the wrong season cost? Best possible k for the test season.
        test_best = min(
            mae(expected(conn, TEST_SEASON, K_GOALS, k_on, k_p1, k_p2))
            for k_on, k_p1, k_p2 in itertools.product(K_ONICE, K_PRIMARY, K_SECONDARY)
        )

    results = pd.DataFrame(rows)
    pd.set_option("display.width", 200)
    print(results.round(3).to_string(index=False))
    chosen_test = results[(results.season == TEST_SEASON) & (results.subset == "everyone")].personal_mae.iloc[0]
    print(f"\nTest season MAE with the k chosen on {TUNE_SEASON}: {chosen_test:.3f}. "
          f"Best k picked by looking at {TEST_SEASON} itself: {test_best:.3f}.")


if __name__ == "__main__":
    main()
