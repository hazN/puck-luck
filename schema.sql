-- puck-luck schema (v1)
-- Source: MoneyPuck
-- Season is the starting year (2024 = the 2024-25 season)
-- CSV floats are stored as integers where they are really counts, so the loader
-- should cast them (for example df["I_F_goals"].round().astype(int)).

DROP TABLE IF EXISTS skater_stats;
DROP TABLE IF EXISTS players;

CREATE TABLE players (
    player_id  integer PRIMARY KEY,          -- CSV: playerId
    name       text    NOT NULL              -- CSV: name
);

CREATE TABLE skater_stats (
    player_id          integer  NOT NULL REFERENCES players (player_id),
    season             smallint NOT NULL,                       -- CSV: season (start year)
    situation          text     NOT NULL
        CHECK (situation IN ('all', '5on5', '5on4', '4on5', 'other')),

    -- Context that can change from season to season
    team               text     NOT NULL,                       -- CSV: team
    position           text     NOT NULL
        CHECK (position IN ('C', 'L', 'R', 'D')),               -- CSV: position

    -- Opportunity
    games_played       smallint NOT NULL CHECK (games_played >= 0),  -- CSV: games_played
    icetime_seconds    integer  NOT NULL CHECK (icetime_seconds >= 0), -- CSV: icetime

    -- Individual production (CSV columns prefixed I_F_)
    goals              smallint NOT NULL,                       -- I_F_goals
    primary_assists    smallint NOT NULL,                       -- I_F_primaryAssists
    secondary_assists  smallint NOT NULL,                       -- I_F_secondaryAssists
    points             smallint NOT NULL,                       -- I_F_points
    shots_on_goal      smallint NOT NULL,                       -- I_F_shotsOnGoal
    shot_attempts      smallint NOT NULL,                       -- I_F_shotAttempts
    x_goals            numeric(7,2) NOT NULL,                   -- I_F_xGoals
    hits               smallint NOT NULL,                       -- I_F_hits
    shots_blocked      smallint NOT NULL,                       -- shotsBlockedByPlayer

    -- On-ice results while the player is on the ice (OnIce_F_ = for, OnIce_A_ = against)
    oi_goals_for       smallint NOT NULL,                       -- OnIce_F_goals
    oi_xgoals_for      numeric(7,2) NOT NULL,                   -- OnIce_F_xGoals
    oi_shots_for       smallint NOT NULL,                       -- OnIce_F_shotsOnGoal
    oi_goals_against   smallint NOT NULL,                       -- OnIce_A_goals
    oi_xgoals_against  numeric(7,2) NOT NULL,                   -- OnIce_A_xGoals
    oi_shots_against   smallint NOT NULL,                       -- OnIce_A_shotsOnGoal

    PRIMARY KEY (player_id, season, situation),

    -- Sanity check: points should equal goals plus both kinds of assists
    CONSTRAINT points_add_up CHECK (points = goals + primary_assists + secondary_assists)
);

-- Most queries filter by season and situation first (for example 5on5, 2024).
CREATE INDEX idx_skater_stats_season_situation
    ON skater_stats (season, situation);
