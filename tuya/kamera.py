"""The camera's controllable functions (cloud) and whether a live stream URL can be had
(IoT Video Live Stream API). Prints function codes and the API answers - no keys, no stream URLs."""
import json, os
import tinytuya

HERE = os.path.dirname(os.path.abspath(__file__))
cfg = {}
for line in open(os.path.join(os.path.dirname(HERE), "tuya.txt"), encoding="utf-8"):
    line = line.strip()
    if line and not line.startswith("#") and "=" in line:
        k, v = line.split("=", 1)
        cfg[k.strip()] = v.strip()
c = tinytuya.Cloud(apiRegion=cfg["region"], apiKey=cfg["access_id"], apiSecret=cfg["access_secret"])
devs = json.load(open(os.path.join(HERE, "urzadzenia.json"), encoding="utf-8"))["devices"]
cam = next(d for d in devs if d.get("category") == "cdsxj")
print("kamera:", cam["name"], "| lan:", cam.get("ip"), cam.get("version"))
f = c.getfunctions(cam["id"])
for fn in (f.get("result", {}) or {}).get("functions", []):
    print("  sterowanie:", fn.get("code"), "|", fn.get("name"), "|", fn.get("values"))
st = c.getstatus(cam["id"])
print("  stan:", [(s.get("code"), s.get("value")) for s in st.get("result", [])][:40])
for kind in ("hls", "rtsp"):
    r = c.cloudrequest(f"/v1.0/devices/{cam['id']}/stream/actions/allocate", action="POST", post={"type": kind})
    ok = isinstance(r, dict) and r.get("success")
    print(f"  podglad {kind}:", "DOSTEPNY" if ok else json.dumps(r, ensure_ascii=False)[:160])
