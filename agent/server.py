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
"""
import json
import os
import threading
import time
import uuid
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

import requests

import budget
from agent import new_conversation, run_turn

HOST = os.environ.get("AGENT_HOST", "127.0.0.1")
PORT = int(os.environ.get("AGENT_PORT", 8090))
MAX_QUESTION_CHARS = 500       # keeps one request from using a lot of tokens
MAX_TURNS = 20                 # questions per conversation before it must be reset
MAX_QUESTIONS_PER_MINUTE = 10  # across everyone, so one open tab can't hammer the model
MAX_CONVERSATIONS = 200       # held in memory; past this the oldest is dropped (1 GB server)
PAGE = Path(__file__).with_name("chat.html")

conversations: dict[str, list] = {}
recent_questions: list[float] = []   # start times of questions in the last minute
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


class Handler(BaseHTTPRequestHandler):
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
            question = str(data.get("message", "")).strip()
            conv_id = str(data.get("conversation_id") or "")
        except (ValueError, json.JSONDecodeError):
            self.reply(400, {"error": "Send JSON with a message."})
            return

        if not question:
            self.reply(400, {"error": "Ask a question."})
            return
        if len(question) > MAX_QUESTION_CHARS:
            self.reply(400, {"error": f"Keep questions under {MAX_QUESTION_CHARS} characters."})
            return

        with lock:
            if conv_id not in conversations:
                if len(conversations) >= MAX_CONVERSATIONS:
                    conversations.pop(next(iter(conversations)))  # dicts keep insertion order
                conv_id = str(uuid.uuid4())
                conversations[conv_id] = new_conversation()
            messages = conversations[conv_id]
            turns = sum(1 for m in messages if m.get("role") == "user")
            now = time.monotonic()
            recent_questions[:] = [t for t in recent_questions if now - t < 60]
            too_fast = len(recent_questions) >= MAX_QUESTIONS_PER_MINUTE
            if not too_fast:
                recent_questions.append(now)
        if too_fast:
            self.reply(429, {"error": "Too many questions in the last minute. Wait a moment."})
            return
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
