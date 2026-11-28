"""Prints each device's data points (code, scale, unit) from urzadzenia.json - no keys."""
import json, os
HERE = os.path.dirname(os.path.abspath(__file__))
d = json.load(open(os.path.join(HERE, "urzadzenia.json"), encoding="utf-8"))
for dev in d["devices"]:
    m = dev.get("mapping") or {}
    parts = []
    for dp, info in sorted(m.items(), key=lambda kv: int(kv[0]) if kv[0].isdigit() else 999):
        vals = info.get("values") or {}
        sc = vals.get("scale", "") if isinstance(vals, dict) else ""
        un = vals.get("unit", "") if isinstance(vals, dict) else ""
        s = f"{dp}:{info.get('code')}"
        if sc not in ("", 0):
            s += f"/s{sc}"
        if un:
            s += f"[{un}]"
        parts.append(s)
    print(f"{dev['name']} | {dev.get('category')} | {' '.join(parts) if parts else '(brak mapy)'}")
