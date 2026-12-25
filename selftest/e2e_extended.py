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

_env = dict(
    line.strip().split("=", 1)
    for line in open(ENV_FILE, encoding="utf-8")
    if "=" in line and not line.strip().startswith("#")
)
if _env.get("AGENT_REQUIRE_APPROVAL", "true").strip().lower() in ("true", "1", "yes"):
    raise SystemExit("SKIP: AGENT_REQUIRE_APPROVAL=true; temporarily set it to false to run e2e_extended.py")

orig_sha = hashlib.sha256(open(DLL, 'rb').read()).hexdigest()
for _ in range(30):
    try:
        c = BridgeClient(load_bridge())
        print("status:", c.call("get_status"))
        break
    except Exception:
        time.sleep(0.5)
else:
    raise RuntimeError("bridge not ready")

print("list_assemblies:", c.call("list_assemblies"))
print("open:", c.call("open_assembly", {"path": DLL}))
print("search_types:", json.dumps(c.call("search_types", {"query": "Calculator"}), ensure_ascii=False)[:600])
print("search_strings:", json.dumps(c.call("search_strings", {"query": "TestLib"}), ensure_ascii=False)[:600])
print("active_context:", json.dumps(c.call("get_active_context"), ensure_ascii=False)[:600])

# 1) Compile failure must leave original file untouched
bad = c.call("edit_method_csharp", {
    "assembly": "TestLib", "type": "TestLib.Calculator", "method": "Add",
    "code": "public int Add(int a, int b) { return THIS_DOES_NOT_EXIST; }",
    "reason": "e2e compile failure"
})
print("bad edit:", json.dumps(bad, ensure_ascii=False)[:1200])
assert bad.get("success") is False and bad.get("stage") == "compile", bad
assert bad.get("diagnostics"), bad
assert hashlib.sha256(open(DLL, 'rb').read()).hexdigest() == orig_sha, "file changed on compile failure"
print("PASS: compile failure leaves file untouched")

# 2) edit_class_csharp
cls = c.call("decompile_type", {"assembly": "TestLib", "type": "TestLib.Calculator"})
print("decompile_type code len:", len(cls.get("code", "")))
assert cls.get("code"), cls
new_cls = cls["code"].replace("return a + b;", "return a + b + 3;")
assert new_cls != cls["code"]
res = c.call("edit_class_csharp", {
    "assembly": "TestLib", "type": "TestLib.Calculator", "code": new_cls, "reason": "e2e class edit"
})
print("class edit:", json.dumps(res, ensure_ascii=False)[:1200])
assert res.get("success"), res
assert "3" in res.get("verified_code", ""), res
print("PASS: edit_class_csharp")

# 3) restore to original via backup from first (pre-class-edit) file
# The backup for class edit holds exact original bytes
bid = res["backup_id"]
rest = c.call("restore_backup", {"backup_id": bid, "confirm": False})
assert rest.get("success"), rest
assert hashlib.sha256(open(DLL, 'rb').read()).hexdigest() == orig_sha
print("PASS: restore_backup exact SHA match")
print("E2E EXTENDED OK")
c.close()
