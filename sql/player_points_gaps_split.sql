-- player_points_gaps_split.sql
-- The points model from player_points_gaps.sql, run separately for even strength and the
-- power play, then added up.
--
--   SELECT * FROM player_points_gaps_split(2025);
--
-- Why: finishing and assist rates are different on the power play (league goals/xG about
-- 1.01 on the PP vs 0.98 at 5on5), and a player's PP role can change from year to year.
-- One 'all' ratio blends the two, so a PP specialist's points look like luck.
--
-- Buckets, built from skater_stats:
--   ev     = 5on5
--   pp     = 5on4
--   other  = all - 5on5 - 5on4 (penalty kill, 4on4, 3on3, and the roughly 1% of goals the
--            four MoneyPuck splits don't cover). Built by subtraction so the buckets
--            always add up to the 'all' row exactly.
--
-- Each bucket gets its own league ratio, on-ice ratio and forward/defense assist shares,
-- and each player gets his own shrunk rates per bucket from earlier seasons. The k values
-- are shared across buckets; because k is in xG and goal units, a small power-play history
-- is automatically shrunk harder than a big even-strength one.
--
-- Who qualifies is decided by the player's 'all' row (games and ice time per game), so a
-- player with little PP time still gets a PP bucket.
--
-- Gap identities (tested):
--   points_gap = ev_points_gap + pp_points_gap + other_points_gap
--   points_gap = gap_own_shooting + gap_teammates + gap_assist_share
--
-- Safe to re-run: CREATE OR REPLACE just updates the function. If the RETURNS TABLE
-- columns change, run DROP FUNCTION player_points_gaps_split first (that only drops this function).

CREATE OR REPLACE FUNCTION player_points_gaps_split(
    p_season             integer,                 -- season being evaluated (start year, 2025 = 2025-26)
    p_k_goals            numeric DEFAULT 40,      -- shrinkage for his own goals/xG, in xG units
    p_k_onice            numeric DEFAULT 100,     -- shrinkage for on-ice goals/xG, in on-ice xG units
    p_k_primary          numeric DEFAULT 10,      -- shrinkage for primary assist share, in teammate goals
    p_k_secondary        numeric DEFAULT 50,      -- shrinkage for secondary assist share, in teammate goals
    p_min_games          integer DEFAULT 10,      -- minimum games played that season ('all' row)
    p_min_toi_per_game   integer DEFAULT 720      -- minimum ice time per game in seconds ('all' row)
)
RETURNS TABLE (
    player_id              integer,
    name                   text,
    team                   text,
    player_position        text,
    games_played           smallint,
    goals                  integer,
    assists                integer,
    points                 integer,
    x_goals                numeric,
    prior_xg               numeric,
    expected_goals         numeric,
    expected_assists       numeric,
    expected_points        numeric,
    points_gap             numeric,
    gap_own_shooting       numeric,
    gap_teammates          numeric,
    gap_assist_share       numeric,
    ev_points              integer,
    ev_expected_points     numeric,
    ev_points_gap          numeric,
    pp_points              integer,
    pp_expected_points     numeric,
    pp_points_gap          numeric,
    other_points           integer,
    other_expected_points  numeric,
    other_points_gap       numeric
)
LANGUAGE sql
STABLE
AS $$
    WITH buckets AS (
        SELECT s.player_id, s.season, s.position, 'ev'::text AS bucket,
               s.goals::numeric AS goals, s.primary_assists::numeric AS a1, s.secondary_assists::numeric AS a2,
               s.x_goals AS xg, s.oi_goals_for::numeric AS oi_gf, s.oi_xgoals_for AS oi_xgf
        FROM skater_stats s
        WHERE s.situation = '5on5'

        UNION ALL
        SELECT s.player_id, s.season, s.position, 'pp',
               s.goals, s.primary_assists, s.secondary_assists,
               s.x_goals, s.oi_goals_for, s.oi_xgoals_for
        FROM skater_stats s
        WHERE s.situation = '5on4'

        -- everything else, by subtraction; xG can come out at -0.01 from rounding, so clamp it
        UNION ALL
        SELECT a.player_id, a.season, a.position, 'other',
               a.goals - e.goals - p.goals,
               a.primary_assists - e.primary_assists - p.primary_assists,
               a.secondary_assists - e.secondary_assists - p.secondary_assists,
               GREATEST(a.x_goals - e.x_goals - p.x_goals, 0),
               a.oi_goals_for - e.oi_goals_for - p.oi_goals_for,
               GREATEST(a.oi_xgoals_for - e.oi_xgoals_for - p.oi_xgoals_for, 0)
        FROM skater_stats a
        JOIN skater_stats e ON e.player_id = a.player_id AND e.season = a.season AND e.situation = '5on5'
        JOIN skater_stats p ON p.player_id = a.player_id AND p.season = a.season AND p.situation = '5on4'
        WHERE a.situation = 'all'
    ),

    prior_rows AS (
        SELECT b.*,
               CASE WHEN b.position = 'D' THEN 'D' ELSE 'F' END AS grp,
               b.oi_gf - b.goals                                AS teammate_goals
        FROM buckets b
        WHERE b.season < p_season
    ),

    -- A bucket with no prior xG at all (only possible with tiny data) counts as average: 1.0.
    league AS (
        SELECT bucket,
               COALESCE(SUM(goals) / NULLIF(SUM(xg), 0), 1)     AS goal_ratio,
               COALESCE(SUM(oi_gf) / NULLIF(SUM(oi_xgf), 0), 1) AS onice_ratio
        FROM prior_rows
        GROUP BY bucket
    ),

    position_shares AS (
        SELECT bucket, grp,
               SUM(a1) / NULLIF(SUM(teammate_goals), 0) AS primary_share,
               SUM(a2) / NULLIF(SUM(teammate_goals), 0) AS secondary_share
        FROM prior_rows
        GROUP BY bucket, grp
    ),

    prior AS (
        SELECT player_id, bucket,
               SUM(goals) AS goals, SUM(xg) AS xg, SUM(oi_gf) AS oi_gf, SUM(oi_xgf) AS oi_xgf,
               SUM(a1) AS a1, SUM(a2) AS a2, SUM(teammate_goals) AS tm_goals
        FROM prior_rows
        GROUP BY player_id, bucket
    ),

    -- Who qualifies, from the 'all' row
    qualified AS (
        SELECT s.player_id, s.team, s.position, s.games_played,
               CASE WHEN s.position = 'D' THEN 'D' ELSE 'F' END AS grp
        FROM skater_stats s
        WHERE s.situation = 'all'
          AND s.season = p_season
          AND s.games_played >= p_min_games
          AND s.icetime_seconds >= p_min_toi_per_game * s.games_played
    ),

    -- Same shrunk-rate pattern as player_points_gaps, once per bucket
    rates AS (
        SELECT
            q.player_id, q.team, q.position, q.games_played, b.bucket,
            b.goals, b.a1, b.a2, b.xg, b.oi_gf, b.oi_xgf,
            COALESCE(pr.xg, 0) AS prior_xg,
            COALESCE((COALESCE(pr.goals, 0) + p_k_goals * l.goal_ratio)
                         / NULLIF(COALESCE(pr.xg, 0) + p_k_goals, 0),
                     l.goal_ratio)                                         AS his_ratio,
            COALESCE((COALESCE(pr.oi_gf, 0) + p_k_onice * l.onice_ratio)
                         / NULLIF(COALESCE(pr.oi_xgf, 0) + p_k_onice, 0),
                     l.onice_ratio)                                        AS onice_ratio,
            COALESCE((COALESCE(pr.a1, 0) + p_k_primary * ps.primary_share)
                         / NULLIF(COALESCE(pr.tm_goals, 0) + p_k_primary, 0),
                     ps.primary_share, 0)                                  AS primary_share,
            COALESCE((COALESCE(pr.a2, 0) + p_k_secondary * ps.secondary_share)
                         / NULLIF(COALESCE(pr.tm_goals, 0) + p_k_secondary, 0),
                     ps.secondary_share, 0)                                AS secondary_share
        FROM qualified q
        JOIN buckets b            ON b.player_id = q.player_id AND b.season = p_season
        JOIN league l             ON l.bucket = b.bucket
        LEFT JOIN position_shares ps ON ps.bucket = b.bucket AND ps.grp = q.grp
        LEFT JOIN prior pr        ON pr.player_id = q.player_id AND pr.bucket = b.bucket
    ),

    expected AS (
        SELECT
            r.*,
            r.goals + r.a1 + r.a2                                            AS pts,
            r.oi_gf - r.goals                                                AS teammate_goals,
            r.primary_share + r.secondary_share                              AS assist_share,
            r.xg * r.his_ratio                                               AS exp_goals,
            GREATEST(r.oi_xgf * r.onice_ratio - r.xg * r.his_ratio, 0)       AS exp_teammate_goals
        FROM rates r
    ),

    per_bucket AS (
        SELECT
            e.*,
            e.exp_teammate_goals * e.assist_share                            AS exp_assists,
            e.exp_goals + e.exp_teammate_goals * e.assist_share              AS exp_points,
            e.pts - (e.exp_goals + e.exp_teammate_goals * e.assist_share)    AS gap,
            e.goals - e.exp_goals                                            AS gap_shooting,
            (e.teammate_goals - e.exp_teammate_goals) * e.assist_share       AS gap_tm,
            (e.a1 + e.a2) - e.teammate_goals * e.assist_share                AS gap_share
        FROM expected e
    )

    SELECT
        b.player_id,
        pl.name,
        MAX(b.team),
        MAX(b.position),
        MAX(b.games_played)::smallint,
        SUM(b.goals)::integer,
        SUM(b.a1 + b.a2)::integer,
        SUM(b.pts)::integer,
        SUM(b.xg),
        SUM(b.prior_xg),
        SUM(b.exp_goals),
        SUM(b.exp_assists),
        SUM(b.exp_points),
        SUM(b.gap),
        SUM(b.gap_shooting),
        SUM(b.gap_tm),
        SUM(b.gap_share),
        SUM(b.pts) FILTER (WHERE b.bucket = 'ev')::integer,
        SUM(b.exp_points) FILTER (WHERE b.bucket = 'ev'),
        SUM(b.gap) FILTER (WHERE b.bucket = 'ev'),
        SUM(b.pts) FILTER (WHERE b.bucket = 'pp')::integer,
        SUM(b.exp_points) FILTER (WHERE b.bucket = 'pp'),
        SUM(b.gap) FILTER (WHERE b.bucket = 'pp'),
        SUM(b.pts) FILTER (WHERE b.bucket = 'other')::integer,
        SUM(b.exp_points) FILTER (WHERE b.bucket = 'other'),
        SUM(b.gap) FILTER (WHERE b.bucket = 'other')
    FROM per_bucket b
    JOIN players pl ON pl.player_id = b.player_id
    GROUP BY b.player_id, pl.name;
$$;

-- Example (run after loading data):
-- SELECT name, team, points, ROUND(expected_points, 1) AS exp_pts, ROUND(points_gap, 1) AS gap,
--        ROUND(ev_points_gap, 1) AS ev_gap, ROUND(pp_points_gap, 1) AS pp_gap
-- FROM player_points_gaps_split(2025)
-- ORDER BY points_gap DESC
-- LIMIT 20;
