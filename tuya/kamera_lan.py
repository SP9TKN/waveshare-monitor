"""The camera's data points on the LAN (local key, protocol from urzadzenia.json) - read only."""
import json, os
import tinytuya

HERE = os.path.dirname(os.path.abspath(__file__))
devs = json.load(open(os.path.join(HERE, "urzadzenia.json"), encoding="utf-8"))["devices"]
cam = next(d for d in devs if d.get("category") == "cdsxj")
for ver in (float(cam.get("version") or 3.4), 3.3, 3.5):
    d = tinytuya.Device(cam["id"], cam["ip"], cam["key"], version=ver)
    d.set_socketTimeout(3)
    d.set_socketRetryLimit(1)
    st = d.status()
    if isinstance(st, dict) and "dps" in st:
        print(f"protokol {ver}: {st['dps']}")
        break
    print(f"protokol {ver}: {st}")
