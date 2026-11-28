"""Finds the Tuya devices on the LAN (broadcasts, then a forced scan of the subnet) and adds their IP
and protocol version to urzadzenia.json. Prints names, IPs and versions only."""
import json, os
import tinytuya

HERE = os.path.dirname(os.path.abspath(__file__))
PATH = os.path.join(HERE, "urzadzenia.json")
data = json.load(open(PATH, encoding="utf-8"))
devs = data["devices"]
want = {d["id"] for d in devs}

# The forced scan (every address of the subnet, port 6668) reads tinytuya's own devices.json from
# the working directory: the same devices, in its format.
os.chdir(HERE)
json.dump([{"name": d["name"], "id": d["id"], "key": d.get("key", ""), "ip": d.get("ip", ""),
            "version": d.get("version", "")} for d in devs],
          open(os.path.join(HERE, "devices.json"), "w", encoding="utf-8"), ensure_ascii=False, indent=1)
found = tinytuya.deviceScan(verbose=False, maxretry=None, color=False, poll=False, forcescan=True, byID=True)
for d in devs:
    f = found.get(d["id"])
    if f:
        d["ip"] = f.get("ip", "")
        d["version"] = f.get("version", "")
json.dump(data, open(PATH, "w", encoding="utf-8"), ensure_ascii=False, indent=1)
for d in devs:
    print(f"  {d['name']:22} ip={d.get('ip') or '-':15} wersja={d.get('version') or '-'}")
print(f"znaleziono {sum(1 for d in devs if d.get('ip'))} z {len(devs)}")
