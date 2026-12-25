"""Regression check for the agent's no-progress guard (no LLM / no dnSpy needed)."""
import io
import json
import os
import sys
from contextlib import redirect_stdout
from unittest import mock

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(HERE)
AGENT = os.path.join(ROOT, "agent")
sys.path.insert(0, AGENT)
import agent as agent_mod
import tools as tools_mod

TOOL_CALL = {
    "id": "call_1",
    "type": "function",
    "function": {"name": "search_strings", "arguments": '{"query": "Gallery", "limit": 30}'},
}


def fake_chat():
    return {"choices": [{"message": {"content": "", "tool_calls": [TOOL_CALL]}}]}


def fake_tool(name, args):
    return {"query": "Gallery", "count": 0, "results": [], "hint": "No ldstr literal contains this substring."}


def main():
    a = agent_mod.Agent({"DEEPSEEK_API_KEY": "dummy"}, {"url": "http://127.0.0.1:1/", "token": "x"})
    a.max_turns = 12
    buf = io.StringIO()
    with mock.patch.object(a, "_chat", side_effect=fake_chat), \
         mock.patch.object(a, "_execute_tool", side_effect=fake_tool), \
         redirect_stdout(buf):
        a.run("gallery unlock")
    lines = [json.loads(x) for x in buf.getvalue().splitlines() if x.startswith("{")]
    types = [x["type"] for x in lines]
    guards = [x for x in lines if x["type"] == "status" and "no-progress guard" in x.get("message", "")]
    stops = [x for x in lines if x["type"] == "error" and "Stopped" in x.get("message", "")]
    duplicate_folds = [m for m in a.messages if m.get("role") == "tool" and "duplicate" in str(m.get("content", ""))]

    assert len(TOOLS := tools_mod.TOOLS) == 18, len(TOOLS)
    assert "Assembly scope" in tools_mod.SYSTEM_PROMPT and "Anti-loop rules" in tools_mod.SYSTEM_PROMPT
    assert len(guards) == 4, guards
    assert len(stops) == 1, stops
    assert len(duplicate_folds) == 3, duplicate_folds
    # 4 identical turn batches run; the 5th is rejected by the circuit breaker
    turns = [x for x in lines if x["type"] == "status" and "completed" in x.get("message", "")]
    assert len(turns) == 5, turns
    print("LOOP GUARD OK: breaker stopped after 4 identical batches,", len(guards), "guard notices,",
          len(duplicate_folds), "folded duplicate results;", len(TOOLS), "tools")


if __name__ == "__main__":
    main()
