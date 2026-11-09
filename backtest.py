"""Backtest: does a player's own finishing history explain his goals better than
assuming everyone finishes at the league rate?

For each target season (using only EARLIER seasons for the baseline, so nothing leaks):
    naive    = this season's xG * league goals/xG ratio
    personal = this season's xG * player's shrunk goals/xG ratio
Then compare each against the goals he actually scored.

Usage:
    python backtest.py
"""
import os

import numpy as np
import pandas as pd
from dotenv import load_dotenv
from sqlalchemy import create_engine, text

SITUATION = "all"              # 'all', '5on5', '5on4', ...
TARGET_SEASONS = [2024, 2025]  # full seasons only; 2026 is too short to score a model on
K_VALUES = [1, 5, 15, 40, 100] # shrinkage strengths to compare (in xG units)

MIN_GAMES = 40
MIN_TOI_PER_GAME = 12 * 60     # seconds
MIN_PRIOR_XG = 20              # "has a real track record" subset


def get_engine():
    load_dotenv()
    host = os.environ.get("POSTGRES_HOST", "localhost")
    port = os.environ.get("POSTGRES_PORT", "5432")
    url = (
        f"postgresql://{os.environ['POSTGRES_USER']}:{os.environ['POSTGRES_PASSWORD']}"
        f"@{host}:{port}/{os.environ['POSTGRES_DB']}"
    )
    return create_engine(url)


def load_stats(engine) -> pd.DataFrame:
    query = text("""
        SELECT player_id, season, position, games_played, icetime_seconds,
               goals, x_goals
        FROM skater_stats
        WHERE situation = :situation
    """)
    with engine.connect() as conn:
        df = pd.read_sql(query, conn, params={"situation": SITUATION})
    df["x_goals"] = df["x_goals"].astype(float)  # Postgres numeric arrives as Decimal
    return df


def build_season_frame(df: pd.DataFrame, target: int) -> tuple[pd.DataFrame, float]:
    """Players in the target season, with their history from earlier seasons attached."""
    prior = (
        df[df["season"] < target]
        .groupby("player_id")[["goals", "x_goals"]]
        .sum()
        .rename(columns={"goals": "prior_goals", "x_goals": "prior_xg"})
    )
    league_ratio = prior["prior_goals"].sum() / prior["prior_xg"].sum()

    t = df[
        (df["season"] == target)
        & (df["games_played"] >= MIN_GAMES)
        & (df["icetime_seconds"] >= MIN_TOI_PER_GAME * df["games_played"])
    ]
    t = t.merge(prior, on="player_id", how="left")
    t[["prior_goals", "prior_xg"]] = t[["prior_goals", "prior_xg"]].fillna(0)
    return t, league_ratio


def score(actual: pd.Series, expected: pd.Series) -> tuple[float, float]:
    err = actual - expected
    mae = err.abs().mean()
    rmse = np.sqrt((err ** 2).mean())
    return mae, rmse


def main():
    df = load_stats(get_engine())
    rows = []

    for target in TARGET_SEASONS:
        t, league_ratio = build_season_frame(df, target)
        naive = t["x_goals"] * league_ratio

        for k in K_VALUES:
            ratio = (t["prior_goals"] + k * league_ratio) / (t["prior_xg"] + k)
            personal = t["x_goals"] * ratio

            for label, mask in [
                ("everyone", pd.Series(True, index=t.index)),
                (f"history >= {MIN_PRIOR_XG} xG", t["prior_xg"] >= MIN_PRIOR_XG),
            ]:
                n_mae, n_rmse = score(t.loc[mask, "goals"], naive[mask])
                p_mae, p_rmse = score(t.loc[mask, "goals"], personal[mask])
                rows.append({
                    "season": target, "k": k, "subset": label, "n": int(mask.sum()),
                    "naive_mae": n_mae, "personal_mae": p_mae,
                    "naive_rmse": n_rmse, "personal_rmse": p_rmse,
                    "mae_improvement_%": 100 * (n_mae - p_mae) / n_mae,
                })

    results = pd.DataFrame(rows)
    pd.set_option("display.width", 200)
    pd.set_option("display.max_columns", 20)
    print(f"Situation: {SITUATION}\n")
    print(results.round(3).to_string(index=False))


if __name__ == "__main__":
    main()
