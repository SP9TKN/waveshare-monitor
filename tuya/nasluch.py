"""Which Tuya devices announce themselves on this network: listens to their UDP broadcasts (ports
6666, 6667 and 7000) for some seconds and prints name, address and protocol per device - no keys.
Usage: nasluch.py [seconds]"""
import json, os, select, socket, sys, time
import tinytuya

sys.stdout.reconfigure(encoding="utf-8", errors="replace")
HERE = os.path.dirname(os.path.abspath(__file__))
names = {d["id"]: d.get("name", "?") for d in json.load(open(os.path.join(HERE, "urzadzenia.json"), encoding="utf-8"))["devices"]}
secs = float(sys.argv[1]) if len(sys.argv) > 1 else 20
socks = []
for port in (6666, 6667, 7000):
    s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    s.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    try:
        s.bind(("", port))
        socks.append(s)
    except OSError as e:
        print(f"port {port}: {e}")
seen = {}
end = time.time() + secs
while time.time() < end:
    r, _, _ = select.select(socks, [], [], 0.5)
    for s in r:
        data, addr = s.recvfrom(4096)
        info = None
        try:
            info = tinytuya.decrypt_udp(data)
            info = json.loads(info) if isinstance(info, (str, bytes)) else info
        except Exception:
            pass
        if not isinstance(info, dict):
            seen.setdefault(("?", addr[0]), (s.getsockname()[1], None))
            continue
        gid = info.get("gwId") or info.get("id") or "?"
        seen[(gid, info.get("ip") or addr[0])] = (s.getsockname()[1], info.get("version"), addr[0])
for (gid, ip), (port, ver, src) in sorted(seen.items(), key=lambda kv: kv[0][1]):
    print(f"  {names.get(gid, 'nieznane: ' + gid[:6] + '...')!s:28} {ip:16} port {port}  protokol {ver}"
          + ("" if src == ip else f"  (nadane z {src})"))
print(f"urzadzen slyszanych: {len(seen)}")
