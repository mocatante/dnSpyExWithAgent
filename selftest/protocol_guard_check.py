"""Regression: tool_calls protocol + anti-loop guard.

Reproduces the 05:13:43 incident:
  LLM HTTP 400 "An assistant message with 'tool_calls' must be followed by tool
  messages responding to each 'tool_call_id'. (insufficient tool messages ...)"
caused by inserting a NO_PROGRESS system message BETWEEN assistant(tool_calls)
and its tool results.

Also checks: hallucinated tool names, per-call duplicate breaker, budget hint,
and that every conversation state is a valid OpenAI/DeepSeek message sequence.
"""
from __future__ import annotations

import json
import os
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(HERE)
AGENT = os.path.join(ROOT, "agent")
sys.path.insert(0, AGENT)

import agent as agent_mod  # noqa: E402
from tools import TOOLS  # noqa: E402

FAILURES: list[str] = []


def check(cond: bool, label: str) -> None:
    print(("  OK   " if cond else "  FAIL ") + label)
    if not cond:
        FAILURES.append(label)


def validate_messages(messages: list[dict], label: str) -> None:
    """Every assistant(tool_calls) must be followed immediately by one tool
    message per tool_call_id, with no other role in between."""
    i = 0
    while i < len(messages):
        m = messages[i]
        if m.get("role") == "assistant" and m.get("tool_calls"):
            ids = [tc.get("id", "") for tc in m["tool_calls"]]
            got = []
            j = i + 1
            while j < len(messages) and messages[j].get("role") == "tool":
                got.append(messages[j].get("tool_call_id", ""))
                j += 1
            check(got == ids, f"{label}: tool messages immediately follow tool_calls at index {i} (ids={ids}, got={got})")
            if j < len(messages):
                check(messages[j].get("role") != "system" or j == i + 1 + len(ids),
                      f"{label}: no stray system message inside tool result block")
            i = j
        else:
            i += 1


class FakeResponse:
    status_code = 200
    text = ""

    def __init__(self, message: dict):
        self._message = message

    def json(self):
        return {"choices": [{"message": self._message}]}


class FakeHTTP:
    def __init__(self, script: list[dict]):
        self.script = list(script)
        self.bodies: list[dict] = []

    def post(self, url, json=None, **kw):
        self.bodies.append(json)
        msg = self.script.pop(0) if self.script else {"role": "assistant", "content": "done"}
        return FakeResponse(msg)

    def close(self):
        pass


class FakeBridge:
    def __init__(self):
        self.calls: list[tuple[str, dict]] = []

    def call(self, name, args):
        self.calls.append((name, args))
        return {"query": args.get("query", ""), "count": 1, "results": [{"type": "CGDisplayController", "member": "DoOpenGalleryUI"}], "hint": "do not repeat"}

    def close(self):
        pass


def make_agent(script, max_turns=20):
    env = {
        "DEEPSEEK_API_KEY": "dummy",
        "DEEPSEEK_BASE_URL": "http://127.0.0.1:1/v1",
        "DEEPSEEK_MODEL": "deepseek-chat",
        "AGENT_MAX_TOOL_TURNS": str(max_turns),
    }
    a = agent_mod.Agent(env, {"url": "http://127.0.0.1:1/", "token": "t"})
    a.http = FakeHTTP(script)
    a.bridge = FakeBridge()
    return a


def tc(call_id, name, args):
    return {
        "id": call_id,
        "type": "function",
        "function": {"name": name, "arguments": json.dumps(args, ensure_ascii=False)},
    }


print("[1] 18 tool schemas registered")
check(len(TOOLS) == 18, "TOOLS count == 18")
check("find_references" in agent_mod.TOOL_NAMES, "find_references present")
check("find_references" in agent_mod.READONLY_TOOLS, "find_references tracked as read-only")

print("[2] repeated identical tool_calls never breaks the protocol")
args = {"assembly": "Assembly-CSharp.dll", "query": "DoOpenGalleryUI"}
script = [{"role": "assistant", "content": "", "tool_calls": [tc(f"call_{i}", "search_members", args)]} for i in range(8)]
a = make_agent(script)
a.run("find the gallery entry")
validate_messages(a.messages, "repeat")
check(len(a.bridge.calls) <= 4, f"circuit breaker stopped the loop after {len(a.bridge.calls)} real calls (<=4)")
check(any("circuit breaker" in json.dumps(m, ensure_ascii=False) for m in a.messages if m.get("role") == "tool"),
      "breaker hint delivered inside a tool message")
check(not any(m.get("role") == "system" for m in a.messages[1:]), "no injected system messages at all")

print("[3] NO_PROGRESS_HINT is inside the last tool message, not a separate message")
# two identical batches -> no_progress == 1 -> hint must be appended
script2 = [
    {"role": "assistant", "content": "", "tool_calls": [tc("a1", "search_members", args)]},
    {"role": "assistant", "content": "", "tool_calls": [tc("a2", "search_members", args)]},
    {"role": "assistant", "content": "final answer"},
]
a2 = make_agent(script2)
a2.run("x")
validate_messages(a2.messages, "hint")
hinted = [m for m in a2.messages if m.get("role") == "tool" and "NO PROGRESS" in m.get("content", "")]
check(len(hinted) == 1, "exactly one tool message carries NO PROGRESS")
check(hinted and a2.messages[-2].get("role") == "tool" and a2.messages[-2] is hinted[0],
      "hint sits in the last tool message of the batch")

print("[4] hallucinated tool name is rejected locally with the real tool list")
args2 = {"assembly": "Assembly-CSharp.dll"}
script3 = [
    {"role": "assistant", "content": "", "tool_calls": [
        tc("h1", "tools/list", {}),
        tc("h2", "get_status", {}),
    ]},
    {"role": "assistant", "content": "done"},
]
a3 = make_agent(script3)
a3.run("x")
validate_messages(a3.messages, "hallucination")
check(all(n != "tools/list" for n, _ in a3.bridge.calls), "tools/list never forwarded to the bridge")
tooltexts = [m.get("content", "") for m in a3.messages if m.get("role") == "tool"]
check(any("Unknown tool 'tools/list'" in t for t in tooltexts), "friendly unknown-tool error")
check(any("Available tools:" in t and "find_references" in t for t in tooltexts), "error lists real tool names")

print("[5] budget hint appears when few turns remain")
script4 = [
    {"role": "assistant", "content": "", "tool_calls": [tc("b1", "get_status", {})]},
    {"role": "assistant", "content": "done"},
]
a4 = make_agent(script4, max_turns=5)
a4.run("x")
validate_messages(a4.messages, "budget")
check(any("BUDGET:" in m.get("content", "") for m in a4.messages if m.get("role") == "tool"),
      "budget hint injected inside a tool message")

print("\n" + ("ALL CHECKS PASSED" if not FAILURES else f"{len(FAILURES)} CHECK(S) FAILED: " + "; ".join(FAILURES)))
sys.exit(1 if FAILURES else 0)
