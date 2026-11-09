-- baseline.sql
-- Personalized finishing baseline at 5v5.
--
-- Question: did a player score more (or fewer) goals than HIS OWN history predicts,
-- given the quality of the shots he took this season?
--
-- Method
--   1. For every player, add up goals and expected goals (xG) from seasons BEFORE the target season.
--   2. Shrink their goals/xG ratio toward the league ratio, so small histories don't produce
--      wild baselines. k is the number of "pseudo" xG that count as league-average evidence.
--   3. personal_expected = this season's xG * shrunk ratio
--   4. gap = actual goals - personal_expected
--
-- Change the three numbers in "params" to experiment.

WITH params AS (
    SELECT
        '5on5'       AS situation,       -- 'all', '5on5', '5on4' (power play), '4on5', or 'other'
        2026        AS target_season,   -- season being evaluated (start year)
        40.0::numeric AS k              -- shrinkage strength, in xG units
),

-- League-wide finishing ratio over all prior seasons (the value we shrink toward)
league AS (
    SELECT SUM(s.goals)::numeric / SUM(s.x_goals) AS ratio
    FROM skater_stats s
    CROSS JOIN params p
    WHERE s.situation = p.situation
      AND s.season < p.target_season
),

-- Each player's history before the target season
prior AS (
    SELECT
        s.player_id,
        SUM(s.goals)::numeric AS prior_goals,
        SUM(s.x_goals)        AS prior_xg
    FROM skater_stats s
    CROSS JOIN params p
    WHERE s.situation = p.situation
      AND s.season < p.target_season
    GROUP BY s.player_id
),

-- The season we are evaluating
target AS (
    SELECT s.player_id, s.team, s.position, s.goals, s.x_goals, s.icetime_seconds
    FROM skater_stats s
    CROSS JOIN params p
    WHERE s.situation = p.situation
      AND s.season = p.target_season
      AND s.games_played >= 10
      AND s.icetime_seconds >= 12 * 60 * s.games_played   -- at least 12 minutes a game
),

scored AS (
    SELECT
        t.player_id,
        t.team,
        t.position,
        t.goals,
        t.x_goals,
        COALESCE(pr.prior_goals, 0) AS prior_goals,
        COALESCE(pr.prior_xg, 0)    AS prior_xg,
        -- Shrunk ratio: players with no history fall back to the league ratio.
        (COALESCE(pr.prior_goals, 0) + p.k * l.ratio)
            / (COALESCE(pr.prior_xg, 0) + p.k)          AS shrunk_ratio,
        l.ratio                                         AS league_ratio
    FROM target t
    CROSS JOIN params p
    CROSS JOIN league l
    LEFT JOIN prior pr USING (player_id)
)

SELECT
    pl.name,
    sc.team,
    sc.goals,
    ROUND(sc.x_goals, 1)                                   AS xg,
    ROUND(sc.prior_xg, 1)                                  AS prior_xg,      -- how much history backs the baseline
    ROUND(sc.shrunk_ratio, 2)                              AS his_ratio,
    ROUND(sc.x_goals * sc.shrunk_ratio, 1)                 AS personal_expected,
    ROUND(sc.goals - sc.x_goals * sc.shrunk_ratio, 1)      AS gap_vs_himself,
    ROUND(sc.goals - sc.x_goals * sc.league_ratio, 1)      AS gap_vs_league  -- the old, "everyone is average" version
FROM scored sc
JOIN players pl USING (player_id)
-- WHERE sc.prior_xg >= 20        -- optional: only players with a meaningful history
ORDER BY gap_vs_himself DESC      -- change to ASC to see the underperformers
LIMIT 20;