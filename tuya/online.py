"""Which devices the cloud sees online, and which of them share a public IP (one network) - the
public IPs themselves are not printed, only a letter per network."""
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
nets = {}
for d in devs:
    r = c.cloudrequest(f"/v1.0/devices/{d['id']}")
    res = r.get("result", {}) if isinstance(r, dict) else {}
    ip = res.get("ip", "")
    net = nets.setdefault(ip, chr(ord("A") + len(nets))) if ip else "?"
    st = c.getstatus(d["id"]).get("result", [])
    pw = next((s["value"] for s in st if s.get("code") == "cur_power"), None)
    print(f"  {d['name']:22} online={res.get('online')!s:5} siec={net}  moc={'-' if pw is None else pw / 10:>6} W  lan={d.get('ip') or '-'}")
