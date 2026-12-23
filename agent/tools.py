# Tool definitions sent to the model with every request.
# The model only sees these names and descriptions, so they have to explain
# what the data means, not just what type each field is.

import os

import requests

TOOLS = [
    {
        "type": "function",
        "function": {
            "name": "get_leaders",
            "description": (
                "Get NHL skaters whose scoring is furthest above or below what their "
                "shot quality, linemates and own history predict. A positive gap means "
                "the player is running hot (scoring more than expected, likely to cool "
                "off); a negative gap means running cold (likely to improve). Use this "
                "for questions about lucky, unlucky, overperforming, underperforming, "
                "hot or cold players."
            ),
            "parameters": {
                "type": "object",
                "properties": {
                    "season": {
                        "type": "integer",
                        "description": (
                            "Season START year: 2025 means 2025-26. Leave this out for "
                            "the current season. Data covers 2024 to 2026; 2026 is in progress."
                        ),
                    },
                    "metric": {
                        "type": "string",
                        "enum": ["goals", "points"],
                        "description": "goals compares goals to expected goals; points also includes assists. Default goals.",
                    },
                    "direction": {
                        "type": "string",
                        "enum": ["over", "under"],
                        "description": "over = scoring above expected (lucky, hot). under = below expected (unlucky, cold). Default over.",
                    },
                    "limit": {
                        "type": "integer",
                        "minimum": 1,
                        "maximum": 50,
                        "description": "How many players to return. Default 10.",
                    },
                    "situation": {
                        "type": "string",
                        "enum": ["all", "5on5", "5on4", "4on5", "other"],
                        "description": "Game situation. 5on5 is even strength, 5on4 is the power play, 4on5 is the penalty kill. Default all.",
                    },
                    "position": {
                        "type": "string",
                        "enum": ["C", "L", "R", "D", "F"],
                        "description": "Only rank one position: C center, L left wing, R right wing, D defenseman, F any forward. Leave out for everyone.",
                    },
                },
                "required": [],
            },
        },
    },
    {
        "type": "function",
        "function": {
            "name": "get_player",
            "description": (
                "Get one NHL skater's full stat line for a season: games, ice time per game, "
                "goals, assists, points, shots, hits, blocks, on-ice goals for and against, "
                "expected goals and points, and his gaps (points gap split into own shooting, "
                "teammates and assist share). Use this for questions about a specific named "
                "player; use get_leaders for rankings. The name is a partial, case-insensitive "
                "match, so several players can come back: if they do and the question doesn't "
                "make clear which one, ask the user. If qualified is false (under 10 games or "
                "12 minutes a game) the gap fields are null, but the stats are still real. "
                "Accented names work as normal (Stutzle or Stützle)."
            ),
            "parameters": {
                "type": "object",
                "properties": {
                    "name": {
                        "type": "string",
                        "description": "Player name or part of it, at least 3 characters, e.g. 'Vilardi'.",
                    },
                    "season": {
                        "type": "integer",
                        "description": (
                            "Season START year: 2025 means 2025-26. Leave this out for the "
                            "current season. Stats cover 2023 to 2026; 2023 has no gaps because "
                            "there is no earlier history. 2026 is in progress."
                        ),
                    },
                    "situation": {
                        "type": "string",
                        "enum": ["all", "5on5", "5on4", "4on5", "other"],
                        "description": "5on5 is even strength, 5on4 the power play, 4on5 the penalty kill. Default all.",
                    },
                },
                "required": ["name"],
            },
        },
    },
    {
        "type": "function",
        "function": {
            "name": "get_player_history",
            "description": (
                "Get one NHL skater's stat line for every season in the data (2023 to 2026), "
                "oldest first, with the same fields as get_player. Use this to tell a slump or "
                "hot streak from a player's normal level, or for questions about how a player "
                "has changed over the years. The name must match one player: if several match, "
                "the result lists their names, so ask the user which one. 2023 has no gaps "
                "because there is no earlier history to compare to."
            ),
            "parameters": {
                "type": "object",
                "properties": {
                    "name": {
                        "type": "string",
                        "description": "Player name or part of it, at least 3 characters. Use the full name if several players share a surname.",
                    },
                    "situation": {
                        "type": "string",
                        "enum": ["all", "5on5", "5on4", "4on5", "other"],
                        "description": "5on5 is even strength, 5on4 the power play, 4on5 the penalty kill. Default all.",
                    },
                },
                "required": ["name"],
            },
        },
    },
]

# Locally the API is on localhost. In Docker the agent reaches it by its service name,
# so docker-compose.prod.yml sets API_URL=http://api:8080.
API_URL = os.environ.get("API_URL", "http://localhost:8080")


def run_tool(name: str, args: dict) -> str:
    """Run the tool the model asked for and return the result as text for the model."""
    if name == "get_leaders":
        path = "/leaders"
    elif name == "get_player":
        path = "/players"
    elif name == "get_player_history":
        path = "/players/history"
    else:
        return f"Unknown tool: {name}"
    response = requests.get(f"{API_URL}{path}", params=args, timeout=10)
    # On a 400, 404 or 409 the API explains what was wrong. Pass that back so the model can fix its call.
    return response.text