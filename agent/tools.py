# Tool definitions sent to the model with every request.
# The model only sees these names and descriptions, so they have to explain
# what the data means, not just what type each field is.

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
                },
                "required": [],
            },
        },
    },
]

API_URL = "http://localhost:8080"


def run_tool(name: str, args: dict) -> str:
    """Run the tool the model asked for and return the result as text for the model."""
    if name != "get_leaders":
        return f"Unknown tool: {name}"
    response = requests.get(f"{API_URL}/leaders", params=args, timeout=10)
    # On a 400 the API explains what was wrong. Pass that back so the model can fix its call.
    return response.text