"""One plug through the cloud: its status codes, their scales, and whether the cloud keeps its
daily / monthly energy (statistics API). Prints values only, no keys."""
import json, os, sys, datetime
import tinytuya

HERE = os.path.dirname(os.path.abspath(__file__))

def config():
    cfg = {}
    with open(os.path.join(os.path.dirname(HERE), "tuya.txt"), encoding="utf-8") as f:
        for line in f:
            line = line.strip()
            if line and not line.startswith("#") and "=" in line:
                k, v = line.split("=", 1)
                cfg[k.strip()] = v.strip()
    return cfg

cfg = config()
c = tinytuya.Cloud(apiRegion=cfg["region"], apiKey=cfg["access_id"], apiSecret=cfg["access_secret"])
devs = json.load(open(os.path.join(HERE, "urzadzenia.json"), encoding="utf-8"))["devices"]
if len(sys.argv) < 2:
    sys.exit("uzycie: python test_stan.py \"<nazwa urzadzenia z urzadzenia.json>\"")
name = sys.argv[1]
dev = next(d for d in devs if d["name"] == name)
did = dev["id"]

st = c.getstatus(did)
print("STAN:", json.dumps(st.get("result", st), ensure_ascii=False))
props = c.getproperties(did)
res = props.get("result", {}) if isinstance(props, dict) else {}
for s in res.get("status", []):
    try:
        vals = json.loads(s.get("values", "{}"))
    except Exception:
        vals = s.get("values")
    print("  opis:", s.get("code"), vals)

t = c.cloudrequest(f"/v1.0/devices/{did}/statistics-type")
print("STATYSTYKI typy:", json.dumps(t, ensure_ascii=False)[:400])
today = datetime.date.today()
first = today.replace(day=1)
days = c.cloudrequest(f"/v1.0/devices/{did}/statistics/days",
                      query={"code": "add_ele", "start_day": first.strftime("%Y%m%d"), "end_day": today.strftime("%Y%m%d")})
print("DNI:", json.dumps(days, ensure_ascii=False)[:600])
months = c.cloudrequest(f"/v1.0/devices/{did}/statistics/months",
                        query={"code": "add_ele", "start_month": today.strftime("%Y%m"), "end_month": today.strftime("%Y%m")})
print("MIESIACE:", json.dumps(months, ensure_ascii=False)[:400])
