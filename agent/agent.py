"""dnSpyExWithAgent - OpenAI-native tool-calling agent (DeepSeek compatible).

Runs either embedded inside dnSpyEx (--stdio, driven by the WPF Agent tool window)
or as a standalone CLI (--prompt "..." or interactive REPL).
"""
from __future__ import annotations

import argparse
import json
import os
import sys
import traceback
from typing import Any

import httpx

from tools import BRIDGE_FILE, SYSTEM_PROMPT, TOOLS, BridgeClient, load_bridge

HERE = os.path.dirname(os.path.abspath(__file__))
ENV_FILE = os.path.join(HERE, ".env")

TOOL_NAMES = {t["function"]["name"] for t in TOOLS}
READONLY_TOOLS = {
    "get_status", "list_assemblies", "get_active_context",
    "search_types", "search_strings", "search_members", "find_references",
}

NO_PROGRESS_HINT = (
    "NO PROGRESS: you just repeated the exact same tool call with the same arguments. "
    "Do not repeat it again. Either change the keyword, switch tool (find_references / "
    "decompile_type / decompile_method / get_method_il), or stop and give a concise summary. "
    "Duplicate results are folded on purpose - treat that as a signal to change strategy."
)
DUPLICATE_HINT = (
    "DUPLICATE: this exact call has already been made %d times. It is forbidden to repeat it. "
    "Move on: use find_references to locate callers, decompile_method/decompile_type to read code, "
    "or perform the edit. Do not search the same name again."
)
BUDGET_HINT = (
    "BUDGET: only %d tool turns remain. Stop exploring names now. "
    "Either call an edit tool (edit_method_csharp / edit_class_csharp / patch_il) "
    "or give your final answer with what you have found."
)

# Force UTF-8 on all stdio streams even when PYTHONIOENCODING is not inherited.
for _stream in (sys.stdin, sys.stdout, sys.stderr):
    try:
        _stream.reconfigure(encoding="utf-8", errors="replace")
    except Exception:
        pass


def load_env(path: str = ENV_FILE) -> dict[str, str]:
    """Load .env without requiring python-dotenv (dotenv is used if available)."""
    data: dict[str, str] = {}
    try:
        from dotenv import dotenv_values  # type: ignore
        for k, v in dotenv_values(path).items():
            if v is not None:
                data[k] = v
    except Exception:
        if os.path.exists(path):
            with open(path, "r", encoding="utf-8") as f:
                for raw in f:
                    line = raw.strip()
                    if not line or line.startswith("#") or "=" not in line:
                        continue
                    k, v = line.split("=", 1)
                    v = v.strip()
                    if len(v) >= 2 and v[0] == v[-1] and v[0] in ('"', "'"):
                        v = v[1:-1]
                    data[k.strip()] = v
    return data


def emit(obj: dict[str, Any]) -> None:
    """NDJSON line consumed by the dnSpy WPF tool window."""
    print(json.dumps(obj, ensure_ascii=False), flush=True)


class Agent:
    def __init__(self, env: dict[str, str], bridge: dict[str, Any]):
        self.api_key = env.get("DEEPSEEK_API_KEY", "").strip()
        self.base_url = env.get("DEEPSEEK_BASE_URL", "https://api.deepseek.com/v1").strip().rstrip("/")
        self.model = env.get("DEEPSEEK_MODEL", "deepseek-chat").strip()
        self.max_turns = int(env.get("AGENT_MAX_TOOL_TURNS", "20") or 20)
        self.reasoning_model = "reasoner" in self.model.lower()
        self.bridge = BridgeClient(bridge)
        self.messages: list[dict[str, Any]] = [{"role": "system", "content": SYSTEM_PROMPT}]
        self.max_result_chars = 24000
        self.http = httpx.Client(
            timeout=httpx.Timeout(180.0, connect=15.0),
            headers={"Authorization": f"Bearer {self.api_key}", "Content-Type": "application/json"},
        )

    def reset(self) -> None:
        self.messages = [{"role": "system", "content": SYSTEM_PROMPT}]

    def _chat(self) -> dict[str, Any]:
        body: dict[str, Any] = {
            "model": self.model,
            "messages": self.messages,
            "tools": TOOLS,
            "tool_choice": "auto",
            "stream": False,
        }
        if not self.reasoning_model:
            body["temperature"] = 0.1
        r = self.http.post(self.base_url + "/chat/completions", json=body)
        if r.status_code >= 400:
            raise RuntimeError(f"LLM HTTP {r.status_code}: {r.text[:1200]}")
        return r.json()

    def _execute_tool(self, name: str, args: dict[str, Any]) -> dict[str, Any]:
        emit({"type": "tool_call", "name": name, "arguments": json.dumps(args, ensure_ascii=False)})
        # Never forward a hallucinated tool name to the bridge: that used to produce
        # "Unknown tool: tools/list" and then a pointless get_status retry loop.
        if name not in TOOL_NAMES:
            result = {
                "success": False,
                "error": f"Unknown tool '{name}'. This tool does not exist. "
                         f"Available tools: {', '.join(sorted(TOOL_NAMES))}",
                "hint": "Pick one of the listed tool names. There is no tools/list call; "
                        "the tool list is already provided to you.",
            }
        else:
            try:
                result = self.bridge.call(name, args)
            except Exception as e:
                result = {"success": False, "error": f"{type(e).__name__}: {e}"}
        ok = not (isinstance(result, dict) and (result.get("success") is False or "error" in result))
        emit({"type": "tool_result", "name": name, "ok": ok, "result": result})
        return result

    def run(self, prompt: str) -> str:
        if not self.api_key:
            emit({"type": "error", "message": "DEEPSEEK_API_KEY is empty. Fill in agent\\.env via the dnSpy Agent Settings dialog."})
            return ""
        self.messages.append({"role": "user", "content": prompt})
        final_text = ""
        last_fp: tuple | None = None
        no_progress = 0
        call_counts: dict[str, int] = {}
        last_texts: dict[str, str] = {}
        for turn in range(self.max_turns):
            try:
                resp = self._chat()
            except Exception as e:
                emit({"type": "error", "message": f"LLM request failed: {e}"})
                return ""
            choices = resp.get("choices") or []
            if not choices:
                emit({"type": "error", "message": "Empty choices from LLM: " + json.dumps(resp, ensure_ascii=False)[:800]})
                return ""
            msg = choices[0].get("message") or {}
            reasoning = msg.get("reasoning_content")
            if reasoning:
                emit({"type": "reasoning", "content": reasoning})
            content = msg.get("content") or ""
            if content:
                emit({"type": "assistant", "content": content})
                final_text = content
            tool_calls = msg.get("tool_calls") or []
            self.messages.append(msg)
            if not tool_calls:
                return final_text

            # OpenAI/DeepSeek REQUIRE tool messages to immediately follow an
            # assistant message carrying tool_calls, one per tool_call_id.
            # Never insert a system/user message in between (that caused HTTP 400
            # "insufficient tool messages following tool_calls message").
            # All guidance is therefore appended INSIDE the last tool message.
            fp = tuple(sorted(
                (str((tc.get("function") or {}).get("name", "")),
                 str((tc.get("function") or {}).get("arguments") or "{}"))
                for tc in tool_calls
            ))
            no_progress = no_progress + 1 if fp == last_fp else 0
            last_fp = fp
            if no_progress >= 1:
                emit({"type": "status", "message": f"no-progress guard: identical tool-call batch repeated {no_progress + 1} times"})

            keys = [
                f"{(tc.get('function') or {}).get('name', '')}|{(tc.get('function') or {}).get('arguments') or '{}'}"
                for tc in tool_calls
            ]
            for k in keys:
                call_counts[k] = call_counts.get(k, 0) + 1
            worst = max(
                (call_counts.get(k, 0) for k in keys if k.split("|", 1)[0] in READONLY_TOOLS),
                default=0,
            )
            breaker = worst >= 5 or no_progress >= 4
            if breaker:
                emit({"type": "status", "message": f"circuit breaker: worst repeated read-only call={worst}, identical batches={no_progress}"})

            tool_msgs: list[dict[str, Any]] = []
            for tc, key in zip(tool_calls, keys):
                fn = tc.get("function") or {}
                name = fn.get("name", "")
                raw_args = fn.get("arguments") or "{}"
                count = call_counts.get(key, 1)
                if breaker:
                    text = (f"[skipped by circuit breaker: a read-only query was repeated {count} times. "
                            "Do not issue it again; give your final answer now.]")
                else:
                    try:
                        args = json.loads(raw_args) if isinstance(raw_args, str) else raw_args
                    except Exception as e:
                        args = {"_parse_error": str(e), "_raw": raw_args}
                    result = self._execute_tool(name, args)
                    raw_text = json.dumps(result, ensure_ascii=False, default=str)
                    if len(raw_text) > self.max_result_chars:
                        raw_text = raw_text[:self.max_result_chars] + "\n... (result truncated)"
                    text = raw_text
                    if no_progress >= 1 and last_texts.get(key) == raw_text:
                        text = "[duplicate: identical call and identical result as the previous turn; obey the hint and change strategy]"
                    last_texts[key] = raw_text
                    if name in READONLY_TOOLS and count >= 2:
                        text += "\n" + (DUPLICATE_HINT % count)
                tool_msgs.append({
                    "role": "tool",
                    "tool_call_id": tc.get("id", ""),
                    "name": name,
                    "content": text,
                })

            turns_left = self.max_turns - (turn + 1)
            tail = ""
            if no_progress >= 1:
                tail += "\n\n" + NO_PROGRESS_HINT
            if turns_left <= 10 and not breaker:
                tail += "\n\n" + (BUDGET_HINT % turns_left)
            if tail and tool_msgs:
                tool_msgs[-1]["content"] += tail
            self.messages.extend(tool_msgs)
            emit({"type": "status", "message": f"turn {turn + 1}/{self.max_turns} completed"})
            if breaker:
                emit({"type": "error", "message": "Stopped: repeated read-only calls without progress. Change strategy (find_references / decompile / edit) or answer with what you have."})
                return final_text
        emit({"type": "error", "message": f"Reached AGENT_MAX_TOOL_TURNS={self.max_turns} without a final answer."})
        return final_text

    def close(self):
        try:
            self.http.close()
        except Exception:
            pass
        try:
            self.bridge.close()
        except Exception:
            pass


def main() -> int:
    ap = argparse.ArgumentParser(description="dnSpyExWithAgent Python agent (OpenAI native tool calling)")
    ap.add_argument("--stdio", action="store_true", help="NDJSON stdin/stdout mode used by dnSpy")
    ap.add_argument("--prompt", type=str, help="Run a single prompt and exit")
    ap.add_argument("--list-tools", action="store_true", help="Print OpenAI tool schemas")
    ap.add_argument("--bridge", type=str, default=BRIDGE_FILE, help="Path to bridge.json")
    args = ap.parse_args()

    if args.list_tools:
        print(json.dumps(TOOLS, ensure_ascii=False, indent=2))
        return 0

    env = load_env()
    bridge = load_bridge()
    agent = Agent(env, bridge)
    emit({"type": "status", "message": f"ready: model={agent.model} bridge={bridge['url']} tools={len(TOOLS)}"})

    try:
        if args.prompt:
            agent.run(args.prompt)
            return 0
        if args.stdio:
            # Read raw bytes: dnSpy writes UTF-8 NDJSON to stdin. Decoding with
            # errors="replace" keeps the agent alive on any stray ANSI bytes.
            stdin = getattr(sys.stdin, "buffer", sys.stdin)
            for raw in stdin:
                if isinstance(raw, bytes):
                    line = raw.decode("utf-8", errors="replace").strip()
                else:
                    line = str(raw).strip()
                if not line:
                    continue
                try:
                    obj = json.loads(line)
                except Exception as e:
                    emit({"type": "error", "message": f"Bad stdin JSON: {e}"})
                    continue
                t = obj.get("type")
                if t == "quit":
                    break
                if t == "reset":
                    agent.reset()
                    emit({"type": "status", "message": "conversation reset"})
                elif t == "user":
                    agent.run(str(obj.get("prompt", "")))
                else:
                    emit({"type": "error", "message": "Unknown stdin message type: " + str(t)})
            return 0
        # Standalone interactive REPL
        while True:
            try:
                prompt = input("agent> ").strip()
            except (EOFError, KeyboardInterrupt):
                break
            if not prompt:
                continue
            if prompt in ("/exit", "/quit"):
                break
            if prompt == "/reset":
                agent.reset()
                continue
            agent.run(prompt)
        return 0
    except Exception:
        emit({"type": "error", "message": traceback.format_exc()})
        return 1
    finally:
        agent.close()


if __name__ == "__main__":
    sys.exit(main())
