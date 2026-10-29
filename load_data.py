"""Load MoneyPuck skater CSVs from data/raw/ into Postgres.

Safe to re-run: rows are upserted, so running it twice gives the same result.
Credit MoneyPuck.com in the README, since this project uses their data.

Usage:
    python load_data.py
"""
import os
import re
import sys
from pathlib import Path

import pandas as pd
from dotenv import load_dotenv
from sqlalchemy import create_engine, text

RAW_DIR = Path("data/raw")
FILE_PATTERN = "moneypuck_skaters_*.csv"

# CSV column -> table column
COLUMN_MAP = {
    "playerId": "player_id",
    "name": "name",
    "season": "season",
    "situation": "situation",
    "team": "team",
    "position": "position",
    "games_played": "games_played",
    "icetime": "icetime_seconds",
    "I_F_goals": "goals",
    "I_F_primaryAssists": "primary_assists",
    "I_F_secondaryAssists": "secondary_assists",
    "I_F_points": "points",
    "I_F_shotsOnGoal": "shots_on_goal",
    "I_F_shotAttempts": "shot_attempts",
    "I_F_xGoals": "x_goals",
    "I_F_hits": "hits",
    "shotsBlockedByPlayer": "shots_blocked",
    "OnIce_F_goals": "oi_goals_for",
    "OnIce_F_xGoals": "oi_xgoals_for",
    "OnIce_F_shotsOnGoal": "oi_shots_for",
    "OnIce_A_goals": "oi_goals_against",
    "OnIce_A_xGoals": "oi_xgoals_against",
    "OnIce_A_shotsOnGoal": "oi_shots_against",
}

# The CSV stores counts as floats (8.0), so these get rounded and cast to int.
INT_COLUMNS = [
    "games_played", "icetime_seconds", "goals", "primary_assists",
    "secondary_assists", "points", "shots_on_goal", "shot_attempts", "hits",
    "shots_blocked", "oi_goals_for", "oi_shots_for", "oi_goals_against",
    "oi_shots_against",
]
DECIMAL_COLUMNS = ["x_goals", "oi_xgoals_for", "oi_xgoals_against"]

KEY_COLUMNS = ["player_id", "season", "situation"]
STAT_COLUMNS = [c for c in COLUMN_MAP.values() if c not in ("name",)]


def get_engine():
    load_dotenv()
    host = os.environ.get("POSTGRES_HOST", "localhost")
    port = os.environ.get("POSTGRES_PORT", "5432")
    url = (
        f"postgresql://{os.environ['POSTGRES_USER']}:{os.environ['POSTGRES_PASSWORD']}"
        f"@{host}:{port}/{os.environ['POSTGRES_DB']}"
    )
    return create_engine(url)


def read_and_clean(path: Path) -> pd.DataFrame:
    df = pd.read_csv(path)

    missing = [c for c in COLUMN_MAP if c not in df.columns]
    if missing:
        sys.exit(f"{path.name}: missing expected columns: {missing}")

    df = df[list(COLUMN_MAP)].rename(columns=COLUMN_MAP)

    for col in INT_COLUMNS:
        df[col] = df[col].round().astype("int64")
    for col in DECIMAL_COLUMNS:
        df[col] = df[col].round(2)

    # Catch a file whose season doesn't match its name (for example a wrong download).
    match = re.search(r"(\d{4})", path.stem)
    if match and set(df["season"].unique()) != {int(match.group(1))}:
        sys.exit(
            f"{path.name}: filename says {match.group(1)} but the file contains "
            f"seasons {sorted(df['season'].unique())}"
        )

    # Report data problems here, with the offending rows, instead of failing in SQL.
    if df.duplicated(KEY_COLUMNS).any():
        sys.exit(f"{path.name}: duplicate (player_id, season, situation) rows")

    bad = df[df["points"] != df["goals"] + df["primary_assists"] + df["secondary_assists"]]
    if not bad.empty:
        print(bad[["name", "situation", "goals", "primary_assists",
                   "secondary_assists", "points"]].head(20).to_string())
        sys.exit(f"{path.name}: {len(bad)} rows where points != goals + assists")

    return df


def load_file(engine, path: Path) -> int:
    df = read_and_clean(path)

    update_set = ", ".join(
        f"{c} = EXCLUDED.{c}" for c in STAT_COLUMNS if c not in KEY_COLUMNS
    )
    col_list = ", ".join(STAT_COLUMNS)

    # One transaction per file: either the whole file loads or nothing does.
    with engine.begin() as conn:
        df.to_sql("stg_skater_stats", conn, if_exists="replace", index=False)

        conn.execute(text("""
            INSERT INTO players (player_id, name)
            SELECT DISTINCT ON (player_id) player_id, name
            FROM stg_skater_stats
            ORDER BY player_id
            ON CONFLICT (player_id) DO UPDATE SET name = EXCLUDED.name
        """))

        conn.execute(text(f"""
            INSERT INTO skater_stats ({col_list})
            SELECT {col_list} FROM stg_skater_stats
            ON CONFLICT (player_id, season, situation) DO UPDATE SET {update_set}
        """))

        conn.execute(text("DROP TABLE stg_skater_stats"))

    return len(df)


def main():
    files = sorted(RAW_DIR.glob(FILE_PATTERN))
    if not files:
        sys.exit(f"No files matching {RAW_DIR / FILE_PATTERN}")

    engine = get_engine()
    for path in files:
        n = load_file(engine, path)
        print(f"{path.name}: loaded {n} rows")

    with engine.connect() as conn:
        rows = conn.execute(text("""
            SELECT season, count(*) AS rows, count(DISTINCT player_id) AS players
            FROM skater_stats GROUP BY season ORDER BY season
        """)).all()
    print("\nIn database:")
    for season, n_rows, n_players in rows:
        print(f"  season {season}: {n_rows} rows, {n_players} players")


if __name__ == "__main__":
    main()
