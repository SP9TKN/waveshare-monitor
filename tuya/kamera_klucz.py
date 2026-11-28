"""Is the camera's local key in urzadzenia.json still the one the cloud has? Read only; prints
only same/different, the name and when the camera was (re)activated - never a key."""
import datetime, json, os, sys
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
devs = json.load(open(os.path.join(HERE, "urzadzenia.json"), encoding="utf-8"))["devices"]
cam = next(d for d in devs if d.get("category") == "cdsxj")
r = c.cloudrequest(f"/v1.0/devices/{cam['id']}")
res = r.get("result") if isinstance(r, dict) else None
ts = lambda t: datetime.datetime.fromtimestamp(t).strftime("%Y-%m-%d %H:%M:%S") if t else "?"
if not res:
    print("stare id kamery w chmurze:", json.dumps(r, ensure_ascii=False)[:160])
else:
    print("nazwa w chmurze:", res.get("name"), "| online:", res.get("online"))
    print("aktywowana:", ts(res.get("active_time")), "| zmieniona:", ts(res.get("update_time")))
    print("klucz lokalny:", "TEN SAM" if res.get("local_key") == cam.get("key") else "INNY (kamera dostala nowy klucz)")
# Every device the linked app account has now (a camera re-added under a new id?).
lst = c.getdevices(verbose=True)
rows = (lst.get("result") or []) if isinstance(lst, dict) else []
print("urzadzen na koncie:", len(rows), "" if rows else json.dumps(lst, ensure_ascii=False)[:160])
known = {d["id"] for d in devs}
for d in rows:
    print("  ", d.get("name"), "| kategoria:", d.get("category"), "| znane id:", d.get("id") in known,
          "| online:", d.get("online"), "| aktywowane:", ts(d.get("active_time")),
          "| klucz jak w pliku:" if d.get("id") == cam["id"] else "", (d.get("local_key") == cam.get("key")) if d.get("id") == cam["id"] else "")
