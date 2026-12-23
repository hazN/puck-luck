"""The agent loop: send the conversation and the tool list to the model, run any tool it
asks for, send the result back, and repeat until it answers in text.

Run it from the repo root for a one-off question: python agent\\agent.py
The chat page (agent\\server.py) uses the same run_turn() function."""
import json
import os
import time

import requests
from dotenv import load_dotenv

load_dotenv()  # reads .env from the repo root

import budget
from tools import TOOLS, run_tool

MAX_STEPS = 5  # stop a confused model from looping forever
MAX_OUTPUT_TOKENS = 1000  # cap on one reply; a normal answer is well under this
API_KEY = os.environ["GEMINI_API_KEY"]
MODEL = os.environ.get("GEMINI_MODEL", "gemini-3.5-flash-lite")
URL = "https://generativelanguage.googleapis.com/v1beta/openai/chat/completions"

SYSTEM_PROMPT = (
    "You answer questions about NHL skaters who are scoring above or below what "
    "their underlying numbers predict. Use the tools to get data; never make up "
    "players or numbers, and never do your own math on them: report the gaps the tool gives. "
    "Only state facts that appear in the tool results, not things you know about the player "
    "from elsewhere. Position is C (center), L (left wing), R (right wing) or D (defenseman). "
    "A positive gap means running hot (likely to cool off); negative means running cold "
    "(likely to improve). Describe what's likely, not certain: in past seasons, about three "
    "in four of the luckiest and unluckiest players moved back toward expected the next season. "
    "Points results split the gap into three parts that add up to it: "
    "own shooting (his goals versus what his shots should produce, given his finishing history), "
    "teammates (whether linemates are finishing above or below expected while he's on the ice), "
    "and assist share (whether he's getting more or fewer assists on those goals than his history). "
    "Name the biggest part first and explain it in plain hockey terms. "
    "Goals results only have one gap (gapVsHimself), measured against his own finishing history; "
    "use that number. Never use em dashes or en dashes; use a colon, comma or parentheses. "
    "Data comes from MoneyPuck.com."
)



def call_model(messages: list) -> dict:
    budget.check()  # raises BudgetExceeded once today's limit is used
    for attempt in range(2):
        response = requests.post(
            URL,
            headers={"Authorization": f"Bearer {API_KEY}"},
            json={"model": MODEL, "messages": messages, "tools": TOOLS,
                  "max_tokens": MAX_OUTPUT_TOKENS},
            timeout=30,
        )
        if response.status_code < 500 or attempt == 1:
            break
        time.sleep(1)  # a 5xx is a brief problem on Gemini's side, so try once more
    response.raise_for_status()
    body = response.json()
    budget.record(body.get("usage"))
    return body["choices"][0]


def new_conversation() -> list:
    return [{"role": "system", "content": SYSTEM_PROMPT}]


def run_turn(messages: list, question: str) -> tuple[str, list]:
    """Add one user question to the conversation and run the loop until the model answers.
    The list is changed in place, so earlier turns stay in it for follow-up questions.
    Returns the answer and the tool calls made, so a caller can show them."""
    messages.append({"role": "user", "content": question})
    tool_log = []
    for _ in range(MAX_STEPS):
        choice = call_model(messages)
        message = choice["message"]
        messages.append(message)  # send it back unchanged, thought_signature included

        if choice["finish_reason"] != "tool_calls":
            return message.get("content", ""), tool_log

        for call in message["tool_calls"]:
            name = call["function"]["name"]
            args = json.loads(call["function"]["arguments"])
            print(f"  [tool] {name}({args})")
            tool_log.append({"name": name, "args": args})
            messages.append({
                "role": "tool",
                "tool_call_id": call["id"],
                "content": run_tool(name, args),
            })
    return "Stopped: too many tool calls without an answer.", tool_log


def ask(question: str) -> str:
    answer, _ = run_turn(new_conversation(), question)
    return answer


if __name__ == "__main__":
    print(ask("Who's been the unluckiest this season in points?"))