-- player_points_gaps.sql
-- Extends the goals model in player_gaps.sql to points (goals + assists).
--
--   SELECT * FROM player_points_gaps(2025);                           -- defaults, tuned on 2024
--   SELECT * FROM player_points_gaps(2025, p_situation => '5on5');
--
-- Points can run hot three different ways, and only one of them is about the player's
-- own shot:
--   1. his own finishing           goals vs. his xG times his shrunk goals/xG ratio
--   2. his teammates' finishing    on-ice goals vs. on-ice xG times his shrunk on-ice ratio
--   3. his share of those goals    assists per teammate goal vs. his shrunk history
--
-- Every baseline uses EARLIER seasons only, and is shrunk toward a league (or position)
-- average by its own k. The k values come from backtest_points.py, which picks them on
-- 2024 and reports 2025 as a test the k values never saw:
--   finishing (40) and on-ice finishing barely repeat year to year, so they are shrunk hard;
--   primary assists repeat more than secondary assists, so they get a smaller k.
--   Picked on 2024: k_onice = 100, k_primary = 10, k_secondary = 50. On 2025, which the
--   k values never saw, expected points beat league/position averages by 20.8% (MAE).
--
-- The points gap splits exactly into the three parts:
--   points_gap = gap_own_shooting + gap_teammates + gap_assist_share
--
-- Safe to re-run: CREATE OR REPLACE just updates the function. If the RETURNS TABLE
-- columns change, run DROP FUNCTION player_points_gaps first (that only drops this function).

CREATE OR REPLACE FUNCTION player_points_gaps(
    p_season             integer,                 -- season being evaluated (start year, 2025 = 2025-26)
    p_situation          text    DEFAULT 'all',   -- 'all', '5on5', '5on4', '4on5', 'other'
    p_k_goals            numeric DEFAULT 40,      -- shrinkage for his own goals/xG, in xG units
    p_k_onice            numeric DEFAULT 100,     -- shrinkage for on-ice goals/xG, in on-ice xG units
    p_k_primary          numeric DEFAULT 10,      -- shrinkage for primary assist share, in teammate goals
    p_k_secondary        numeric DEFAULT 50,      -- shrinkage for secondary assist share, in teammate goals
    p_min_games          integer DEFAULT 10,      -- minimum games played that season
    p_min_toi_per_game   integer DEFAULT 720      -- minimum ice time per game, in seconds (720 = 12 min)
)
RETURNS TABLE (
    player_id            integer,
    name                 text,
    team                 text,
    player_position      text,
    games_played         smallint,
    goals                smallint,
    assists              integer,
    points               smallint,
    x_goals              numeric,
    oi_goals_for         smallint,
    oi_xgoals_for        numeric,
    prior_xg             numeric,   -- his xG over earlier seasons (history behind the goals baseline)
    prior_teammate_goals numeric,   -- teammate goals while he was on, earlier seasons (behind the assist baseline)
    his_ratio            numeric,   -- shrunk goals/xG
    onice_ratio          numeric,   -- shrunk on-ice goals/xG
    primary_share        numeric,   -- shrunk primary assists per teammate goal
    secondary_share      numeric,   -- shrunk secondary assists per teammate goal
    expected_goals       numeric,   -- x_goals * his_ratio (same as personal_expected in player_gaps)
    expected_assists     numeric,
    expected_points      numeric,
    points_gap           numeric,   -- points - expected_points
    gap_own_shooting     numeric,   -- goals - expected_goals
    gap_teammates        numeric,   -- teammates scored more or less than their chances, times his share
    gap_assist_share     numeric    -- he got a point on more or fewer of those goals than usual
)
LANGUAGE sql
STABLE
AS $$
    WITH prior_rows AS (
        SELECT s.*,
               CASE WHEN s.position = 'D' THEN 'D' ELSE 'F' END AS grp,
               s.oi_goals_for - s.goals                         AS teammate_goals
        FROM skater_stats s
        WHERE s.situation = p_situation
          AND s.season < p_season
    ),

    league AS (
        SELECT SUM(goals)::numeric        / NULLIF(SUM(x_goals), 0)       AS goal_ratio,
               SUM(oi_goals_for)::numeric / NULLIF(SUM(oi_xgoals_for), 0) AS onice_ratio
        FROM prior_rows
    ),

    -- Forwards and defensemen get very different shares of the goals scored around them.
    position_shares AS (
        SELECT grp,
               SUM(primary_assists)::numeric   / NULLIF(SUM(teammate_goals), 0) AS primary_share,
               SUM(secondary_assists)::numeric / NULLIF(SUM(teammate_goals), 0) AS secondary_share
        FROM prior_rows
        GROUP BY grp
    ),

    prior AS (
        SELECT player_id,
               SUM(goals)::numeric             AS goals,
               SUM(x_goals)                    AS xg,
               SUM(oi_goals_for)::numeric      AS oi_gf,
               SUM(oi_xgoals_for)              AS oi_xgf,
               SUM(primary_assists)::numeric   AS a1,
               SUM(secondary_assists)::numeric AS a2,
               SUM(teammate_goals)::numeric    AS tm_goals
        FROM prior_rows
        GROUP BY player_id
    ),

    target AS (
        -- Qualify on the player's 'all' row, not the situation row: nobody plays 12 minutes a
        -- game on the power play, so checking 5on4 ice time left 5on4 and 4on5 empty. Real data
        -- always has an 'all' row; the fallback only covers test data seeded without one.
        SELECT s.*,
               CASE WHEN s.position = 'D' THEN 'D' ELSE 'F' END AS grp
        FROM skater_stats s
        LEFT JOIN skater_stats a
               ON a.player_id = s.player_id AND a.season = s.season AND a.situation = 'all'
        WHERE s.situation = p_situation
          AND s.season = p_season
          AND COALESCE(a.games_played, s.games_played) >= p_min_games
          AND COALESCE(a.icetime_seconds, s.icetime_seconds)
              >= p_min_toi_per_game * COALESCE(a.games_played, s.games_played)
    ),

    -- Shrunk baselines. Same pattern as player_gaps: (his total + k * average) / (his base + k),
    -- falling back to the average when he has no history and k = 0.
    rates AS (
        SELECT
            t.*,
            COALESCE(pr.xg, 0)       AS prior_xg,
            COALESCE(pr.tm_goals, 0) AS prior_teammate_goals,
            COALESCE((COALESCE(pr.goals, 0) + p_k_goals * l.goal_ratio)
                         / NULLIF(COALESCE(pr.xg, 0) + p_k_goals, 0),
                     l.goal_ratio)                                                   AS his_ratio,
            COALESCE((COALESCE(pr.oi_gf, 0) + p_k_onice * l.onice_ratio)
                         / NULLIF(COALESCE(pr.oi_xgf, 0) + p_k_onice, 0),
                     l.onice_ratio)                                                  AS onice_ratio,
            COALESCE((COALESCE(pr.a1, 0) + p_k_primary * ps.primary_share)
                         / NULLIF(COALESCE(pr.tm_goals, 0) + p_k_primary, 0),
                     ps.primary_share)                                               AS primary_share,
            COALESCE((COALESCE(pr.a2, 0) + p_k_secondary * ps.secondary_share)
                         / NULLIF(COALESCE(pr.tm_goals, 0) + p_k_secondary, 0),
                     ps.secondary_share)                                             AS secondary_share
        FROM target t
        CROSS JOIN league l
        LEFT JOIN position_shares ps ON ps.grp = t.grp
        LEFT JOIN prior pr           ON pr.player_id = t.player_id
    ),

    expected AS (
        SELECT
            r.*,
            r.primary_assists + r.secondary_assists               AS assists_total,
            r.oi_goals_for - r.goals                              AS teammate_goals,
            r.primary_share + r.secondary_share                   AS assist_share,
            r.x_goals * r.his_ratio                               AS exp_goals,
            -- Teammate goals he could have assisted on. Can't be negative, even if his own
            -- expected goals are more than the whole on-ice expectation.
            GREATEST(r.oi_xgoals_for * r.onice_ratio - r.x_goals * r.his_ratio, 0) AS exp_teammate_goals
        FROM rates r
    )

    SELECT
        e.player_id,
        pl.name,
        e.team,
        e.position                                                   AS player_position,
        e.games_played,
        e.goals,
        e.assists_total                                              AS assists,
        e.points,
        e.x_goals,
        e.oi_goals_for,
        e.oi_xgoals_for,
        e.prior_xg,
        e.prior_teammate_goals,
        e.his_ratio,
        e.onice_ratio,
        e.primary_share,
        e.secondary_share,
        e.exp_goals                                                  AS expected_goals,
        e.exp_teammate_goals * e.assist_share                        AS expected_assists,
        e.exp_goals + e.exp_teammate_goals * e.assist_share          AS expected_points,
        e.points - (e.exp_goals + e.exp_teammate_goals * e.assist_share) AS points_gap,
        e.goals - e.exp_goals                                        AS gap_own_shooting,
        (e.teammate_goals - e.exp_teammate_goals) * e.assist_share   AS gap_teammates,
        e.assists_total - e.teammate_goals * e.assist_share          AS gap_assist_share
    FROM expected e
    JOIN players pl ON pl.player_id = e.player_id;
$$;

-- Example (run after loading data):
-- SELECT name, team, points, ROUND(expected_points, 1) AS exp_pts, ROUND(points_gap, 1) AS gap,
--        ROUND(gap_own_shooting, 1) AS shooting, ROUND(gap_teammates, 1) AS teammates,
--        ROUND(gap_assist_share, 1) AS share
-- FROM player_points_gaps(2025)
-- ORDER BY points_gap DESC
-- LIMIT 20;
