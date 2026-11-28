"""One device's key at one address, every protocol version and the 'device22' variant, with the
raw answers (diagnostics). Usage: sonda2.py <ip> <device name>"""
import json, os, sys
import tinytuya

HERE = os.path.dirname(os.path.abspath(__file__))
PATH = os.path.join(HERE, "urzadzenia.json")
data = json.load(open(PATH, encoding="utf-8"))
ip, name = sys.argv[1], sys.argv[2]
d = next(x for x in data["devices"] if x["name"] == name)
for ver in (3.1, 3.2, 3.3, 3.4, 3.5):
    for dev_type in ("default", "device22"):
        try:
            dev = tinytuya.Device(d["id"], ip, d["key"], version=ver, dev_type=dev_type)
            dev.set_socketTimeout(3)
            dev.set_socketRetryLimit(1)
            st = dev.status()
        except Exception as e:
            st = f"wyjatek {e}"
        ok = isinstance(st, dict) and "dps" in st
        print(f"{ver} {dev_type:9}: {'OK ' + str(st['dps']) if ok else str(st)[:110]}")
        if ok:
            d["ip"], d["version"] = ip, str(ver)
            if dev_type != "default":
                d["dev_type"] = dev_type
            json.dump(data, open(PATH, "w", encoding="utf-8"), ensure_ascii=False, indent=1)
            sys.exit(0)
