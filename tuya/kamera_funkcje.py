"""The camera's controllable functions with their data point ids (cloud specifications) - read only,
no keys printed."""
import json, os, sys
import tinytuya

sys.stdout.reconfigure(encoding="utf-8", errors="replace")
HERE = os.path.dirname(os.path.abspath(__file__))
cfg = {}
for line in open(os.path.join(os.path.dirname(HERE), "tuya.txt"), encoding="utf-8"):
    line = line.strip()
    if line and not line.startswith("#") and "=" in line:
        k, v = line.split("=", 1)
        cfg[k.strip()] = v.strip()
c = tinytuya.Cloud(apiRegion=cfg["region"], apiKey=cfg["access_id"], apiSecret=cfg["access_secret"])
cam = next(d for d in json.load(open(os.path.join(HERE, "urzadzenia.json"), encoding="utf-8"))["devices"]
           if d.get("category") == "cdsxj")
# The thing model: every property with its ability id (= the LAN data point) and code.
r = c.cloudrequest(f"/v2.0/cloud/thing/{cam['id']}/model")
res = r.get("result") if isinstance(r, dict) else None
if not res:
    print("model:", json.dumps(r, ensure_ascii=False)[:200])
    r = c.cloudrequest(f"/v1.0/iot-03/devices/{cam['id']}/specification")
    print("specyfikacja:", json.dumps(r, ensure_ascii=False)[:600])
    sys.exit(1)
model = json.loads(res["model"]) if isinstance(res.get("model"), str) else res.get("model", {})
for svc in model.get("services", []):
    for p in sorted(svc.get("properties", []), key=lambda p: p.get("abilityId", 0)):
        print(f"  {p.get('abilityId'):>4} {p.get('code'):26} {p.get('accessMode'):3} {json.dumps(p.get('typeSpec'), ensure_ascii=False)[:80]}")
