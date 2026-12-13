"""Which of the account's devices answers at an address: tries each device's key with protocol 3.3,
3.4 and 3.5. Usage: sonda.py <the device's IP address>. Prints the match and its readings (no keys)."""
import json, os, sys
import tinytuya

HERE = os.path.dirname(os.path.abspath(__file__))
PATH = os.path.join(HERE, "urzadzenia.json")
data = json.load(open(PATH, encoding="utf-8"))
ip = sys.argv[1]
for d in data["devices"]:
    if d.get("category") == "cdsxj":
        continue
    for ver in (3.3, 3.4, 3.5):
        try:
            dev = tinytuya.OutletDevice(d["id"], ip, d["key"], version=ver)
            dev.set_socketTimeout(2)
            dev.set_socketRetryLimit(1)
            st = dev.status()
        except Exception as e:
            continue
        if isinstance(st, dict) and "dps" in st:
            print(f"{ip} = {d['name']} (protokol {ver}): {st['dps']}")
            d["ip"] = ip
            d["version"] = str(ver)
            json.dump(data, open(PATH, "w", encoding="utf-8"), ensure_ascii=False, indent=1)
            sys.exit(0)
print(f"{ip}: zaden klucz nie pasuje")
