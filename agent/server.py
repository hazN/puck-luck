"""A small local web server for chatting with the agent in a browser.

    python agent\\server.py      then open http://localhost:8090

GET  /       the chat page (chat.html)
POST /chat   {"conversation_id": "...", "message": "..."} -> {"conversation_id", "answer", "tools"}

Conversations are kept in memory on the server, not in the browser. The model's messages
include Gemini's thought_signature, which has to be sent back unchanged, so the server
holds the full history and the browser only ever sees the question, the answer and which
tools ran. Restarting the server forgets every conversation.

Locally it listens on 127.0.0.1 only: anyone who can reach it can spend your Gemini quota.
Online it runs in Docker with AGENT_HOST=0.0.0.0, but no port is published for it: only
Caddy, on the same Docker network, can reach it (see docker-compose.prod.yml).

The Puck Luck page on hazn.dev calls POST /chat from another origin, so the browser needs
CORS headers to allow it. Only the origins in AGENT_ALLOWED_ORIGINS get them.
"""
import json
import os
import threading
import time
import uuid
from datetime import datetime, timezone
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from urllib.parse import urlsplit

import requests

import budget
from agent import new_conversation, run_turn

HOST = os.environ.get("AGENT_HOST", "127.0.0.1")
PORT = int(os.environ.get("AGENT_PORT", 8090))
MAX_QUESTION_CHARS = 500       # keeps one request from using a lot of tokens
MAX_TURNS = 20                 # questions per conversation before it must be reset
MAX_QUESTIONS_PER_MINUTE = 10  # across everyone, so one open tab can't hammer the model
MAX_PER_VISITOR_MINUTE = 5     # per IP address, so one visitor can't use up everyone's minute
MAX_PER_VISITOR_DAY = 20       # per IP address and UTC day, so one can't use up the daily quota
MAX_CONVERSATIONS = 200       # held in memory; past this the oldest is dropped (1 GB server)
# Other sites whose pages may call /chat, comma separated. The default is the local portfolio preview.
ALLOWED_ORIGINS = {o.strip() for o in os.environ.get(
    "AGENT_ALLOWED_ORIGINS", "http://localhost:8000,http://localhost:8100").split(",") if o.strip()}
PAGE = Path(__file__).with_name("chat.html")

conversations: dict[str, list] = {}
recent_questions: list[tuple[float, str]] = []   # (start time, visitor) in the last minute
visitor_days: dict[str, int] = {}    # questions per visitor today; memory only, never saved
visitor_day = ""                     # the UTC day visitor_days is counting
lock = threading.Lock()        # ThreadingHTTPServer handles requests on several threads


def friendly_error(err: Exception) -> str:
    if isinstance(err, budget.BudgetExceeded):
        return "The demo's daily limit has been reached. It resets at midnight UTC."
    if isinstance(err, requests.HTTPError) and err.response is not None:
        if err.response.status_code == 429:
            return "The free Gemini tier's rate limit was hit. Wait a minute and try again."
        if err.response.status_code in (401, 403):
            return "Gemini rejected the API key. Check GEMINI_API_KEY in .env."
    if isinstance(err, requests.ConnectionError):
        return "Couldn't reach a service. Is the hockey API running (docker compose up -d)?"
    return f"Something went wrong: {type(err).__name__}"


def limit_error(visitor: str) -> str | None:
    """Count one question from this visitor, or say why it isn't allowed.
    Call it holding the lock. A refused question doesn't count toward any limit."""
    global visitor_day
    today = datetime.now(timezone.utc).strftime("%Y-%m-%d")
    if today != visitor_day:
        visitor_day = today
        visitor_days.clear()
    now = time.monotonic()
    recent_questions[:] = [(t, v) for t, v in recent_questions if now - t < 60]

    if visitor_days.get(visitor, 0) >= MAX_PER_VISITOR_DAY:
        return f"You've reached the demo's limit of {MAX_PER_VISITOR_DAY} questions a day. It resets at midnight UTC."
    if sum(1 for _, v in recent_questions if v == visitor) >= MAX_PER_VISITOR_MINUTE:
        return "You're asking quickly. Wait a minute and try again."
    if len(recent_questions) >= MAX_QUESTIONS_PER_MINUTE:
        return "The demo is busy. Wait a minute and try again."

    recent_questions.append((now, visitor))
    visitor_days[visitor] = visitor_days.get(visitor, 0) + 1
    return None


class Handler(BaseHTTPRequestHandler):
    def visitor(self) -> str:
        # Behind Caddy every connection comes from Caddy, which puts the real address in
        # X-Forwarded-For and drops any value the visitor sent, so it can't be faked.
        forwarded = self.headers.get("X-Forwarded-For", "")
        return forwarded.split(",")[-1].strip() or self.client_address[0]

    def origin_allowed(self) -> bool:
        """Browsers name the calling page in Origin. Refuse other sites, so they can't spend
        the quota through their visitors. No Origin means it isn't a page on another site."""
        origin = self.headers.get("Origin")
        if not origin or origin in ALLOWED_ORIGINS:
            return True
        return urlsplit(origin).netloc == self.headers.get("Host")   # this server's own page

    def end_headers(self):
        # Runs for every response, errors included, so the page can read those too.
        origin = self.headers.get("Origin") if getattr(self, "headers", None) else None
        if origin in ALLOWED_ORIGINS:
            self.send_header("Access-Control-Allow-Origin", origin)
        self.send_header("Vary", "Origin")
        super().end_headers()

    def do_OPTIONS(self):
        # The browser's preflight: it asks whether hazn.dev may send JSON here before doing it.
        self.send_response(204 if self.origin_allowed() else 403)
        self.send_header("Access-Control-Allow-Methods", "POST")
        self.send_header("Access-Control-Allow-Headers", "Content-Type")
        self.send_header("Access-Control-Max-Age", "3600")
        self.end_headers()

    def do_GET(self):
        if self.path not in ("/", "/index.html"):
            self.send_error(404)
            return
        body = PAGE.read_bytes()
        self.send_response(200)
        self.send_header("Content-Type", "text/html; charset=utf-8")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def do_POST(self):
        if self.path != "/chat":
            self.send_error(404)
            return
        try:
            length = int(self.headers.get("Content-Length", 0))
            data = json.loads(self.rfile.read(min(length, 10_000)) or b"{}")
            if not isinstance(data, dict):
                raise ValueError("not a JSON object")
            question = str(data.get("message", "")).strip()
            conv_id = str(data.get("conversation_id") or "")
        except (ValueError, json.JSONDecodeError):
            self.reply(400, {"error": "Send JSON with a message."})
            return
        # Checked after reading the body: closing with unread data can cut off the reply.
        if not self.origin_allowed():
            self.reply(403, {"error": "This site can't use the agent."})
            return

        if not question:
            self.reply(400, {"error": "Ask a question."})
            return
        if len(question) > MAX_QUESTION_CHARS:
            self.reply(400, {"error": f"Keep questions under {MAX_QUESTION_CHARS} characters."})
            return

        with lock:
            refused = limit_error(self.visitor())
        if refused:
            self.reply(429, {"error": refused})
            return

        with lock:
            if conv_id not in conversations:
                if len(conversations) >= MAX_CONVERSATIONS:
                    conversations.pop(next(iter(conversations)))  # dicts keep insertion order
                conv_id = str(uuid.uuid4())
                conversations[conv_id] = new_conversation()
            messages = conversations[conv_id]
            turns = sum(1 for m in messages if m.get("role") == "user")
        if turns >= MAX_TURNS:
            self.reply(400, {"error": "This conversation is long. Start a new one."})
            return

        # Work on a copy, so a failed turn doesn't leave half a turn in the history.
        working = list(messages)
        try:
            answer, tools = run_turn(working, question)
        except Exception as err:          # report it to the page instead of crashing the server
            print(f"  [error] {err!r}")
            status = 429 if isinstance(err, budget.BudgetExceeded) else 502
            self.reply(status, {"conversation_id": conv_id, "error": friendly_error(err)})
            return

        with lock:
            conversations[conv_id] = working
        self.reply(200, {"conversation_id": conv_id, "answer": answer, "tools": tools})

    def reply(self, status: int, payload: dict):
        body = json.dumps(payload).encode("utf-8")
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)


if __name__ == "__main__":
    print(f"Puck Luck agent chat on http://{HOST}:{PORT}  (Ctrl+C to stop)", flush=True)
    ThreadingHTTPServer((HOST, PORT), Handler).serve_forever()
