"""Export player_gaps() and player_points_gaps() results as static JSON for the portfolio page.

The page can then load these files directly, with no server needed.

Usage (from the repo root, venv active, database container running):
    python scripts/export_snapshot.py

Writes to snapshot/:
    leaders_<season>.json   one file per season, every qualifying player, goals and points
    meta.json               settings used, when it was generated, row counts
"""
import json
import os
from datetime import datetime, timezone
from pathlib import Path

import pandas as pd
from dotenv import load_dotenv
from sqlalchemy import create_engine, text

SEASONS = [2024, 2025, 2026]  # 2023 has no earlier seasons, so it has no baseline
SITUATION = "all"
K = 40
# Points model k values, as picked by backtest_points.py (also the SQL defaults).
K_ONICE = 100
K_PRIMARY = 10
K_SECONDARY = 50
MIN_GAMES = 10
MIN_TOI_PER_GAME = 720        # seconds (12 minutes)
OUT_DIR = Path("snapshot")

QUERY = text("""
    SELECT player_id, name, team, player_position AS position, games_played, goals,
           x_goals, prior_xg, his_ratio, league_ratio, personal_expected, gap_vs_himself,
           gap_vs_league
    FROM player_gaps(:season,
                     p_situation => :situation,
                     p_k => :k,
                     p_min_games => :min_games,
                     p_min_toi_per_game => :min_toi)
    ORDER BY gap_vs_himself DESC
""")

# Same filters as QUERY, so both return the same players and can be joined on player_id.
POINTS_QUERY = text("""
    SELECT player_id, assists, points, expected_assists, expected_points, points_gap,
           gap_own_shooting, gap_teammates, gap_assist_share
    FROM player_points_gaps(:season,
                            p_situation => :situation,
                            p_k_goals => :k,
                            p_k_onice => :k_onice,
                            p_k_primary => :k_primary,
                            p_k_secondary => :k_secondary,
                            p_min_games => :min_games,
                            p_min_toi_per_game => :min_toi)
""")

ROUND_COLUMNS = ["x_goals", "prior_xg", "his_ratio", "personal_expected",
                 "gap_vs_himself", "gap_vs_league",
                 "expected_assists", "expected_points", "points_gap",
                 "gap_own_shooting", "gap_teammates", "gap_assist_share"]


def get_engine():
    load_dotenv()
    host = os.environ.get("POSTGRES_HOST", "localhost")
    port = os.environ.get("POSTGRES_PORT", "5432")
    url = (
        f"postgresql+psycopg2://{os.environ['POSTGRES_USER']}:{os.environ['POSTGRES_PASSWORD']}"
        f"@{host}:{port}/{os.environ['POSTGRES_DB']}"
    )
    return create_engine(url)


def export_season(engine, season: int) -> dict:
    params = {
        "season": season, "situation": SITUATION, "k": K,
        "k_onice": K_ONICE, "k_primary": K_PRIMARY, "k_secondary": K_SECONDARY,
        "min_games": MIN_GAMES, "min_toi": MIN_TOI_PER_GAME,
    }
    with engine.connect() as conn:
        goals = pd.read_sql(QUERY, conn, params=params)
        points = pd.read_sql(POINTS_QUERY, conn, params=params)

    df = goals.merge(points, on="player_id", how="inner", validate="one_to_one")
    if len(df) != len(goals) or len(df) != len(points):
        raise SystemExit(f"season {season}: goals and points models returned different players")

    # Postgres numeric arrives as Decimal; the page wants plain numbers.
    for col in ROUND_COLUMNS:
        df[col] = df[col].astype(float).round(2)
    df["games_played"] = df["games_played"].astype(int)
    for col in ("goals", "assists", "points"):
        df[col] = df[col].astype(int)

    # league_ratio is the same on every row, so it goes in meta.json instead.
    league_ratio = round(float(df["league_ratio"].iloc[0]), 4) if len(df) else None
    records = df.drop(columns="league_ratio").to_dict(orient="records")

    # allow_nan=False makes this fail loudly instead of writing invalid JSON.
    payload = json.dumps(records, separators=(",", ":"), allow_nan=False)
    (OUT_DIR / f"leaders_{season}.json").write_text(payload, encoding="utf-8")

    return {
        "season": season,
        "rows": len(df),
        "max_games_played": int(df["games_played"].max()) if len(df) else 0,
        "league_ratio": league_ratio,
    }


def main():
    OUT_DIR.mkdir(exist_ok=True)
    engine = get_engine()

    seasons = [export_season(engine, s) for s in SEASONS]
    for s in seasons:
        print(f"season {s['season']}: {s['rows']} players, up to {s['max_games_played']} games")

    meta = {
        "generated_at": datetime.now(timezone.utc).isoformat(timespec="seconds"),
        "situation": SITUATION,
        "k": K,
        "points_k": {"onice": K_ONICE, "primary": K_PRIMARY, "secondary": K_SECONDARY},
        "min_games": MIN_GAMES,
        "min_minutes_per_game": MIN_TOI_PER_GAME // 60,
        "seasons": seasons,
        "data_source": "MoneyPuck.com",
    }
    (OUT_DIR / "meta.json").write_text(json.dumps(meta, indent=2), encoding="utf-8")
    print(f"Wrote {len(seasons) + 1} files to {OUT_DIR}/")


if __name__ == "__main__":
    main()
