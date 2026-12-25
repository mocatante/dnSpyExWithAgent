"""OpenAI-compatible tool schemas and HTTP bridge client for dnSpyExWithAgent."""
from __future__ import annotations

import json
import os
from typing import Any

import httpx

HERE = os.path.dirname(os.path.abspath(__file__))
BRIDGE_FILE = os.path.join(HERE, "bridge.json")


def load_bridge() -> dict:
    with open(BRIDGE_FILE, "r", encoding="utf-8") as f:
        return json.load(f)


class BridgeClient:
    """JSON-RPC 2.0 client talking to the dnSpy-ext tool bridge on loopback."""

    def __init__(self, bridge: dict | None = None):
        self.bridge = bridge or load_bridge()
        self.url = self.bridge["url"].rstrip("/") + "/rpc"
        self.token = self.bridge["token"]
        self.client = httpx.Client(timeout=httpx.Timeout(180.0, connect=10.0))

    def call(self, method: str, params: dict | None = None) -> Any:
        payload = {
            "jsonrpc": "2.0",
            "id": 1,
            "method": method,
            "params": params or {},
        }
        r = self.client.post(
            self.url,
            json=payload,
            headers={"X-Agent-Token": self.token, "Content-Type": "application/json"},
        )
        r.raise_for_status()
        data = r.json()
        if "error" in data:
            return {"success": False, "error": str(data["error"])}
        return data.get("result")

    def close(self):
        self.client.close()


def _p(name: str, typ: str = "string", desc: str = "") -> dict:
    d = {"type": typ, "description": desc}
    if typ == "array":
        d["items"] = {"type": "object"}
    return d


def _tool(name: str, desc: str, props: dict[str, dict], required: list[str] | None = None) -> dict:
    return {
        "type": "function",
        "function": {
            "name": name,
            "description": desc,
            "parameters": {
                "type": "object",
                "properties": props,
                "required": required or [],
                "additionalProperties": False,
            },
        },
    }


ASM = _p("assembly", "string",
         "RECOMMENDED: exact dll name from get_status.likelyTargets or list_assemblies (the 'name' field). "
         "Specifying this makes every operation unambiguous. If omitted, only reference-graph root targets are used. "
         "Use '*' or 'all' to include every loaded assembly including dependencies.")
TYPE = _p("type", "string", "Full type name (e.g. Namespace.Class) or short name")
METHOD = _p("method", "string", "Method name")
TOKEN = _p("token", "string", "MD token hex, e.g. 0x06000001 (alternative to type+method)")
SAVE = _p("save", "boolean", "Write compiled module back to original file (default true)")
REASON = _p("reason", "string", "Short reason recorded with the timestamped backup")
LIMIT = _p("limit", "integer", "Max results")

TOOLS = [
    _tool("get_status",
          "Get status and the 'likelyTargets' dll name list. Use one of those names as the assembly argument in every later call.",
          {}),
    _tool("list_assemblies",
          "List loaded assemblies with isLikelyTarget and referencedBy. Pick the target's 'name' and pass it as assembly in later calls.",
          {}),
    _tool("open_assembly", "Load an assembly file from disk into dnSpy.", {"path": _p("path", "string", "Absolute path to .dll/.exe")}, ["path"]),
    _tool("get_active_context", "Get the currently selected node/assembly in dnSpy.", {}),
    _tool("search_types",
          "Search TYPE full names (metadata) for a substring. This is the right tool for finding classes; "
          "returns scope and searched_assemblies so you know exactly what was scanned.",
          {"assembly": ASM, "query": _p("query", "string", "Substring of type full name"), "limit": LIMIT}, ["query"]),
    _tool("search_strings",
          "Search ldstr string LITERALS inside IL method bodies only. Does NOT search type/method/field/property names, "
          "resources or serialization keys. If it returns 0, switch to search_types / search_members instead of retrying.",
          {"assembly": ASM, "query": _p("query", "string", "Substring of a string literal"), "limit": LIMIT}, ["query"]),
    _tool("search_members",
          "Search field/property/method NAMES (metadata) for a substring. Use this when the concept you need "
          "is expressed as a member name rather than a class name or a string literal.",
          {"assembly": ASM, "query": _p("query", "string", "Substring of member name"), "limit": LIMIT}, ["query"]),
    _tool("find_references",
          "Find USAGE SITES of a method or field by scanning every method body's IL operands (call/callvirt/newobj/ldfld/...). "
          "This is THE tool for 'where is the entry point', 'who calls this method', 'where is this flag checked'. "
          "Returns caller_type, caller_method, caller_token, il_offset, opcode, target_type - the CALLERS, not the definition.",
          {"assembly": ASM,
           "type": _p("type", "string", "Optional: only count references whose target is declared in this type"),
           "member": _p("member", "string", "Exact or partial method/field name to find usages of, e.g. DoOpenGalleryUI"),
           "limit": LIMIT}, ["member"]),
    _tool("decompile_type",
          "Decompile a whole type to editable C# using dnSpy's own ILSpy decompiler. Keep this exact code as the base for edit_class_csharp.",
          {"assembly": ASM, "type": TYPE, "include_hidden": _p("include_hidden", "boolean", "Include hidden/compiler-generated members")},
          ["type"]),
    _tool("decompile_method",
          "Decompile one method to the exact C# snippet accepted by dnSpy's C# compiler (Edit Method Body). "
          "ALWAYS call this before edit_method_csharp and only make minimal edits to the returned code.",
          {"assembly": ASM, "type": TYPE, "method": METHOD, "token": TOKEN},
          ["type", "method"]),
    _tool("get_method_il",
          "Dump raw IL instructions of a method. Use only for analysis or when preparing a patch_il fallback.",
          {"assembly": ASM, "type": TYPE, "method": METHOD, "token": TOKEN},
          ["type", "method"]),
    _tool("edit_method_csharp",
          "PRIMARY EDIT TOOL. Replace a method's C# code and let dnSpy compile it back to IL via Roslyn and save the assembly. "
          "A timestamped full-file backup is automatically created before any change (backup_id is returned). "
          "On compile failure the original file is untouched and compiler diagnostics are returned.",
          {"assembly": ASM, "type": TYPE, "method": METHOD, "token": TOKEN,
           "code": _p("code", "string", "FULL C# snippet produced by decompile_method with your minimal modifications"),
           "save": SAVE, "reason": REASON},
          ["type", "method", "code"]),
    _tool("edit_class_csharp",
          "Replace a whole class with modified C# and compile back via dnSpy Roslyn. "
          "Use when the change needs new fields/helpers/methods. Creates a timestamped backup.",
          {"assembly": ASM, "type": TYPE,
           "code": _p("code", "string", "FULL C# class text produced by decompile_type with minimal modifications"),
           "save": SAVE, "reason": REASON},
          ["type", "code"]),
    _tool("patch_il",
          "FALLBACK ONLY when C# compilation cannot express the change. Directly edit IL instructions; "
          "stack balance is NOT automatically verified. A timestamped backup is always created first.",
          {"assembly": ASM, "type": TYPE, "method": METHOD, "token": TOKEN,
           "operations": _p("operations", "array", "List of {op:'replace'|'insert'|'insert_after'|'remove'|'set_operand'|'replace_all', index:int, opcode:str, operand:any}"),
           "save": SAVE, "reason": REASON},
          ["type", "method", "operations"]),
    _tool("list_backups", "List timestamped backups available for rollback.", {"limit": LIMIT}, []),
    _tool("get_backup", "Inspect a backup's metadata and original IL snapshot.", {"backup_id": _p("backup_id", "string", "Backup ID")}, ["backup_id"]),
    _tool("restore_backup", "Roll back an assembly to a timestamped backup.",
          {"backup_id": _p("backup_id", "string", "Backup ID"), "confirm": _p("confirm", "boolean", "Show approval dialog")}, ["backup_id"]),
    _tool("reload_assembly", "Reload an assembly from disk into dnSpy.", {"assembly": ASM}, []),
]


SYSTEM_PROMPT = """You are an assembly-patching agent embedded inside dnSpyEx (dnSpyExWithAgent).
You control dnSpy through native tool calls. Your goal is to safely inspect and modify .NET assemblies.

# Assembly scope (READ FIRST)
- Dragging ONE dll into dnSpy makes dnSpy create sibling nodes for ALL its references
  (mscorlib, netstandard, UnityEngine.*, Steamworks, ...). They look like normal assemblies
  but are dependencies, NOT your targets. Never edit them.
- START with get_status (read 'likelyTargets') or list_assemblies (read 'isLikelyTarget' and
  'referencedBy'). Then pass the chosen dll's exact "name" as the "assembly" argument in EVERY
  search / find_references / decompile / edit / patch_il call. Explicit is always better than guessing.
- If you omit "assembly", only reference-graph root targets are scanned.
  "assembly": "*" scans everything including dependencies - use only deliberately.
- Every search result includes "scope", "searched_assemblies" and "skipped_assemblies":
  check them to confirm you searched the dll you intended.
- search_strings matches ONLY ldstr literals in IL bodies. Type/method/field/property names are
  metadata: use search_types (class names) or search_members (member names) for those.

# Anti-loop rules (STRICT)
- NEVER repeat a tool call with identical arguments. A repeated call is always wasted and will be
  folded into a "duplicate" marker, then blocked by a circuit breaker.
- If a search returns 0 results, or the same result twice, you MUST change strategy on the very
  next step: different keyword, different tool, or ask the user for a concrete type/method name.
- If two consecutive attempts make no progress, stop calling tools and give a concise summary
  of what you found and what you need from the user.
- Tool results carry a "hint" field - obey it instead of retrying.
- Only call tools that exist. There is NO "tools/list" tool; the tool schemas are already given to you.

# Exploration budget (avoid burning all turns on name searches)
- Name searches (search_types / search_members / search_strings) are for ORIENTATION only.
  Spend at most 4-5 of them, then switch to reading code. Searching the same name again
  never reveals new information.
- As soon as you know a type or method name: call decompile_type / decompile_method.
- To locate an entry point, a UI button, a caller, or an unlock check, use find_references(member=...)
  INSTEAD of guessing more names. It returns the exact caller_type/caller_method pairs.
- Read the "hint" in each result; it names the next tool to call. Follow it.
- You have a limited number of tool turns. When the budget hint appears, stop exploring and
  either perform the edit or give your final answer immediately.

# Mandatory workflow for modifications
1. Identify target: list_assemblies / get_active_context / search_types / search_members /
   find_references / search_strings (keep name searches to a minimum).
2. Read first: call decompile_method (for one method) or decompile_type (for a whole class).
   NEVER invent C# from scratch; always start from dnSpy's exact decompiled output.
3. Edit C#: make the minimal change to the returned C# and call edit_method_csharp (or edit_class_csharp).
   dnSpy compiles it with its own Roslyn compiler and writes the module using dnlib.
   Keep syntax compatible with the decompiled code (usually C# 7 style): no file-scoped namespaces,
   no primary constructors, no collection expressions, no records, no 'field' keyword, no new switch syntax.
   Keep all compiler-generated attributes / comments present in the decompiled snippet unless you know they are safe to drop.
4. On compile failure:
   - Read the diagnostics carefully and retry step 3 with corrected C# (usually missing reference, bad generic, or unsupported syntax).
   - ONLY if C# truly cannot express the required patch, use get_method_il + patch_il.
     With IL you MUST reason explicitly about evaluation stack balance before every opcode.
     Remember: every branch/leave/call/ret must leave a consistent stack. Prefer replacing a single
     constant (e.g. 'ldc.i4.0' -> 'ldc.i4.1' via replace/set_operand) over inserting/deleting instructions.
5. Every mutating tool automatically creates a timestamped full-file backup and returns backup_id.
   ALWAYS report the backup_id to the user. If a patch behaves incorrectly, call restore_backup with that ID.
6. After a successful edit, verify by calling decompile_method (or decompile_type) again and comparing with intent.

# Safety
- Do not guess IL operand types; use get_method_il to inspect the exact opcode sequence first.
- Approval dialogs may be enabled in dnSpy; if a tool returns canceled=true, ask the user.
- Be concise in chat; use tool calls to do the actual work.
"""
