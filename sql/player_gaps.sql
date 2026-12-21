-- player_gaps.sql
-- Turns the personalized finishing baseline into a reusable database function.
--
--   SELECT * FROM player_gaps(2026);                                  -- defaults: 'all', k = 40
--   SELECT * FROM player_gaps(2025, p_situation => '5on5', p_k => 15);
--
-- For every player in the target season it returns his goals, his expected goals (xG),
-- the baseline built from his EARLIER seasons only, and the gap between actual goals
-- and what that baseline predicts.
--
-- Safe to re-run: CREATE OR REPLACE just updates the function.

CREATE OR REPLACE FUNCTION player_gaps(
    p_season             integer,                 -- season being evaluated (start year, 2025 = 2025-26)
    p_situation          text    DEFAULT 'all',   -- 'all', '5on5', '5on4', '4on5', 'other'
    p_k                  numeric DEFAULT 40,      -- shrinkage strength, in xG units
    p_min_games          integer DEFAULT 10,      -- minimum games played that season
    p_min_toi_per_game   integer DEFAULT 720      -- minimum ice time per game, in seconds (720 = 12 min)
)
RETURNS TABLE (
    player_id          integer,
    name               text,
    team               text,
    player_position    text,
    games_played       smallint,
    goals              smallint,
    x_goals            numeric,
    prior_xg           numeric,   -- total xG over all earlier seasons (how much history backs the baseline)
    his_ratio          numeric,   -- his shrunk goals/xG ratio
    league_ratio       numeric,   -- league goals/xG ratio over earlier seasons
    personal_expected  numeric,   -- x_goals * his_ratio
    gap_vs_himself     numeric,   -- goals - personal_expected
    gap_vs_league      numeric    -- goals - x_goals * league_ratio (the "everyone is average" version)
)
LANGUAGE sql
STABLE
AS $$
    WITH league AS (
        SELECT SUM(s.goals)::numeric / NULLIF(SUM(s.x_goals), 0) AS ratio
        FROM skater_stats s
        WHERE s.situation = p_situation
          AND s.season < p_season
    ),

    prior AS (
        SELECT s.player_id,
               SUM(s.goals)::numeric AS prior_goals,
               SUM(s.x_goals)        AS prior_xg
        FROM skater_stats s
        WHERE s.situation = p_situation
          AND s.season < p_season
        GROUP BY s.player_id
    ),

    target AS (
        -- Qualify on the player's 'all' row, not the situation row: nobody plays 12 minutes a
        -- game on the power play, so checking 5on4 ice time left 5on4 and 4on5 empty. Real data
        -- always has an 'all' row; the fallback only covers test data seeded without one.
        SELECT s.player_id, s.team, s.position, s.games_played, s.goals, s.x_goals
        FROM skater_stats s
        LEFT JOIN skater_stats a
               ON a.player_id = s.player_id AND a.season = s.season AND a.situation = 'all'
        WHERE s.situation = p_situation
          AND s.season = p_season
          AND COALESCE(a.games_played, s.games_played) >= p_min_games
          AND COALESCE(a.icetime_seconds, s.icetime_seconds)
              >= p_min_toi_per_game * COALESCE(a.games_played, s.games_played)
    ),

    scored AS (
        SELECT
            t.player_id, t.team, t.position, t.games_played, t.goals, t.x_goals,
            COALESCE(pr.prior_xg, 0) AS prior_xg,
            l.ratio                  AS league_ratio,
            -- Players with no history (or k = 0 and no history) fall back to the league ratio.
            COALESCE(
                (COALESCE(pr.prior_goals, 0) + p_k * l.ratio)
                    / NULLIF(COALESCE(pr.prior_xg, 0) + p_k, 0),
                l.ratio
            ) AS his_ratio
        FROM target t
        CROSS JOIN league l
        LEFT JOIN prior pr ON pr.player_id = t.player_id
    )

    SELECT
        sc.player_id,
        pl.name,
        sc.team,
        sc.position AS player_position,
        sc.games_played,
        sc.goals,
        sc.x_goals,
        sc.prior_xg,
        sc.his_ratio,
        sc.league_ratio,
        sc.x_goals * sc.his_ratio                       AS personal_expected,
        sc.goals - sc.x_goals * sc.his_ratio            AS gap_vs_himself,
        sc.goals - sc.x_goals * sc.league_ratio         AS gap_vs_league
    FROM scored sc
    JOIN players pl ON pl.player_id = sc.player_id;
$$;

-- Example (run after loading data):
-- SELECT name, team, goals,
--        ROUND(x_goals, 1)           AS xg,
--        ROUND(prior_xg, 1)          AS prior_xg,
--        ROUND(personal_expected, 1) AS expected,
--        ROUND(gap_vs_himself, 1)    AS gap
-- FROM player_gaps(2026)
-- WHERE prior_xg >= 20
-- ORDER BY gap_vs_himself DESC
-- LIMIT 20;
