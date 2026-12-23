"""Daily limits on model calls, so a bug, a stuck loop or a busy demo can't burn through the
Gemini quota. The free tier doesn't charge without billing turned on, so this is about
staying inside the free limits and stopping abuse, not about a bill.

Counts are kept per UTC day in agent/usage.json (not committed), so they survive restarts.
Limits can be changed in .env without touching code:
    AGENT_MAX_REQUESTS_PER_DAY   model calls per day (default 200)
    AGENT_MAX_TOKENS_PER_DAY     input + output tokens per day (default 300000)
"""
import json
import os
import threading
from datetime import datetime, timezone
from pathlib import Path

from dotenv import load_dotenv

load_dotenv()  # the limits can come from .env, and this module may be imported first

# In Docker this points at a volume (AGENT_USAGE_FILE=/data/usage.json), so the count
# survives the container being rebuilt, not just restarted.
USAGE_FILE = Path(os.environ.get("AGENT_USAGE_FILE") or Path(__file__).with_name("usage.json"))
MAX_REQUESTS = int(os.environ.get("AGENT_MAX_REQUESTS_PER_DAY", 200))
MAX_TOKENS = int(os.environ.get("AGENT_MAX_TOKENS_PER_DAY", 300_000))

_lock = threading.Lock()   # the chat server runs requests on several threads


class BudgetExceeded(Exception):
    """Raised before a model call when today's limit is already used up."""


def _today() -> str:
    return datetime.now(timezone.utc).strftime("%Y-%m-%d")


def _load() -> dict:
    try:
        data = json.loads(USAGE_FILE.read_text())
    except (FileNotFoundError, json.JSONDecodeError):
        data = {}
    if data.get("day") != _today():           # a new day starts from zero
        data = {"day": _today(), "requests": 0, "tokens": 0}
    return data


def check() -> None:
    """Call before every model request. Raises BudgetExceeded if today's limit is reached."""
    with _lock:
        data = _load()
    if data["requests"] >= MAX_REQUESTS:
        raise BudgetExceeded(f"Daily limit of {MAX_REQUESTS} model calls reached")
    if data["tokens"] >= MAX_TOKENS:
        raise BudgetExceeded(f"Daily limit of {MAX_TOKENS} tokens reached")


def record(usage: dict | None) -> None:
    """Call after every model response with its 'usage' field."""
    with _lock:
        data = _load()
        data["requests"] += 1
        data["tokens"] += int((usage or {}).get("total_tokens", 0))
        USAGE_FILE.write_text(json.dumps(data))


def today() -> dict:
    with _lock:
        return _load()
