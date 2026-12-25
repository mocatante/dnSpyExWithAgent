import json, os, sys, time, hashlib

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(HERE)
AGENT = os.path.join(ROOT, "agent")
sys.path.insert(0, AGENT)
from tools import BridgeClient, load_bridge

DLL = os.path.join(HERE, "TestLib", "bin", "Release", "net48", "TestLib.dll")
ENV_FILE = os.path.join(AGENT, ".env")
if not os.path.exists(ENV_FILE):
    raise SystemExit(f"Missing {ENV_FILE}; copy agent/.env.example to agent/.env first")

# Mutating tools open a modal approval dialog when AGENT_REQUIRE_APPROVAL=true.
# This headless script cannot click it, so fail fast instead of hanging on the HTTP call.
_env = dict(
    line.strip().split("=", 1)
    for line in open(ENV_FILE, encoding="utf-8")
    if "=" in line and not line.strip().startswith("#")
)
if _env.get("AGENT_REQUIRE_APPROVAL", "true").strip().lower() in ("true", "1", "yes"):
    raise SystemExit("SKIP: AGENT_REQUIRE_APPROVAL=true; temporarily set it to false to run e2e.py")

orig_sha = hashlib.sha256(open(DLL, 'rb').read()).hexdigest()
for _ in range(30):
    try:
        b = load_bridge(); c = BridgeClient(b)
        print("status:", c.call("get_status")); break
    except Exception:
        time.sleep(0.5)
else:
    raise RuntimeError("bridge not ready")

print("open:", c.call("open_assembly", {"path": DLL}))
code = c.call("decompile_method", {"assembly": "TestLib", "type": "TestLib.Calculator", "method": "Add"})
print("decompiled code:/n", code.get("code"))
assert code.get("code"), code

new_code = code["code"].replace("return a + b;", "return a + b + 10;")
assert new_code != code["code"]
res = c.call("edit_method_csharp", {"assembly": "TestLib", "type": "TestLib.Calculator", "method": "Add", "code": new_code, "reason": "e2e test"})
print("edit result:", json.dumps(res, ensure_ascii=False)[:2000])
assert res.get("success"), res
backup_id = res["backup_id"]
print("verified code:/n", res.get("verified_code"))
assert "10" in res.get("verified_code", "")

il = c.call("get_method_il", {"assembly": "TestLib", "type": "TestLib.Calculator", "method": "Add"})
print("IL:", json.dumps(il, ensure_ascii=False)[:1500])

# IL patch fallback: replace ldc.i4.s 10 -> ldc.i4.s 7 (find instruction with operand 10)
ops = []
for i, ins in enumerate(il["instructions"]):
    if str(ins["operand"]) == "10":
        ops.append({"op": "replace", "index": i, "opcode": "ldc.i4.s", "operand": 7})
        break
assert ops, "no constant 10 found"
ilres = c.call("patch_il", {"assembly": "TestLib", "type": "TestLib.Calculator", "method": "Add", "operations": ops, "reason": "e2e IL fallback"})
print("IL patch:", json.dumps(ilres, ensure_ascii=False)[:1500])
assert ilres.get("success"), ilres

print("backups:", json.dumps(c.call("list_backups"), ensure_ascii=False)[:1500])
rest = c.call("restore_backup", {"backup_id": backup_id, "confirm": False})
print("restore:", rest)
assert rest.get("success"), rest
new_sha = hashlib.sha256(open(DLL, 'rb').read()).hexdigest()
print("original sha:", orig_sha, "after restore:", new_sha, "MATCH:", orig_sha == new_sha)
assert orig_sha == new_sha
print("E2E OK")
c.close()
