"""Lists the Tuya devices of the linked app account (cloud API, project from ..\\tuya.txt) and keeps
them, local keys included, in urzadzenia.json next to this script - for polling them on the LAN.
Prints names, ids and categories only (no keys)."""
import json, os, sys
import tinytuya

HERE = os.path.dirname(os.path.abspath(__file__))
CFG = os.path.join(os.path.dirname(HERE), "tuya.txt")

def config():
    cfg = {}
    with open(CFG, encoding="utf-8") as f:
        for line in f:
            line = line.strip()
            if not line or line.startswith("#") or "=" not in line:
                continue
            k, v = line.split("=", 1)
            cfg[k.strip()] = v.strip()
    return cfg

def main():
    if hasattr(sys.stdout, "reconfigure"):   # product names in Chinese (not when the poller runs it)
        sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    cfg = config()
    regions = [cfg.get("region", "eu")] + [r for r in ("eu-w", "eu") if r != cfg.get("region")]
    for region in regions:
        c = tinytuya.Cloud(apiRegion=region, apiKey=cfg["access_id"], apiSecret=cfg["access_secret"])
        if c.error:
            print(f"[{region}] blad polaczenia: {c.error}")
            continue
        # With each device's data points (mapping: dp id -> code, scale): plugs of other makes number
        # them differently (27.11: the fridge's power is dp 22, not 19).
        devs = c.getdevices(verbose=False, include_map=True)
        if isinstance(devs, dict) and devs.get("Error"):
            print(f"[{region}] blad: {devs}")
            continue
        print(f"[{region}] urzadzen: {len(devs)}")
        if not devs:
            continue
        # What the network scans found (address, protocol) stays.
        path = os.path.join(HERE, "urzadzenia.json")
        try:
            olds = json.load(open(path, encoding="utf-8"))["devices"]
        except (OSError, ValueError, KeyError):
            olds = []
        old = {d["id"]: d for d in olds if d.get("id")}
        # A device removed and added again in the app gets a new id and key but keeps its MAC
        # (27.11: the camera came back that way).
        by_mac = {d["mac"]: d for d in olds if d.get("mac")}
        for d in devs:
            o = old.get(d.get("id")) or by_mac.get(d.get("mac")) or {}
            for k in ("ip", "version", "dev_type"):
                if o.get(k):
                    d[k] = o[k]
        with open(path, "w", encoding="utf-8") as f:
            json.dump({"region": region, "devices": devs}, f, ensure_ascii=False, indent=1)
        for d in devs:
            print(f"  {d.get('name','?')!s:30} id={d.get('id','?')}  kategoria={d.get('category','?')}  "
                  f"produkt={d.get('product_name','?')}  klucz={'jest' if d.get('key') else 'brak'}  ip={d.get('ip','')}")
        return 0
    print("Brak urzadzen: konto aplikacji jeszcze niepodlaczone do projektu (Devices -> Link App Account) "
          "albo inne centrum danych niz konto aplikacji.")
    return 1

if __name__ == "__main__":
    sys.exit(main())
