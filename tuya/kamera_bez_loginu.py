"""Does the camera give anything WITHOUT a login? WS-Discovery (its names/scopes), ONVIF calls without
WS-Security, and RTSP DESCRIBE without credentials on a few paths (raw socket, codes only).
Usage: kamera_bez_loginu.py [ip] [extra RTSP paths...]"""
import re, socket, sys, urllib.error, urllib.request, uuid

sys.stdout.reconfigure(encoding="utf-8", errors="replace")
IP = sys.argv[1] if len(sys.argv) > 1 else "192.168.0.46"
EXTRA = sys.argv[2:]

# 1. WS-Discovery probe sent straight to the camera (anonymous by design): names, hardware, addresses.
probe = f'''<?xml version="1.0" encoding="UTF-8"?>
<e:Envelope xmlns:e="http://www.w3.org/2003/05/soap-envelope" xmlns:w="http://schemas.xmlsoap.org/ws/2004/08/addressing"
 xmlns:d="http://schemas.xmlsoap.org/ws/2005/04/discovery" xmlns:dn="http://www.onvif.org/ver10/network/wsdl">
<e:Header><w:MessageID>uuid:{uuid.uuid4()}</w:MessageID><w:To e:mustUnderstand="true">urn:schemas-xmlsoap-org:ws:2005:04:discovery</w:To>
<w:Action e:mustUnderstand="true">http://schemas.xmlsoap.org/ws/2005/04/discovery/Probe</w:Action></e:Header>
<e:Body><d:Probe><d:Types>dn:NetworkVideoTransmitter</d:Types></d:Probe></e:Body></e:Envelope>'''
s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
s.settimeout(3)
got = False
for target in ((IP, 3702), ("239.255.255.250", 3702)):
    try:
        s.sendto(probe.encode(), target)
        while True:
            data, src = s.recvfrom(65535)
            if src[0] != IP:
                continue
            t = data.decode("utf-8", "ignore")
            scopes = re.search(r"<[^>]*Scopes[^>]*>([^<]*)<", t)
            xaddrs = re.search(r"<[^>]*XAddrs[^>]*>([^<]*)<", t)
            print("WS-Discovery: odpowiada")
            for sc in (scopes.group(1).split() if scopes else []):
                print("   zakres:", urllib.request.unquote(sc))
            print("   adresy:", xaddrs.group(1) if xaddrs else "?")
            got = True
            break
    except socket.timeout:
        pass
    if got:
        break
if not got:
    print("WS-Discovery: brak odpowiedzi")

# 2. ONVIF without any login.
def call(path, body):
    env = f'''<?xml version="1.0" encoding="UTF-8"?>
<s:Envelope xmlns:s="http://www.w3.org/2003/05/soap-envelope" xmlns:trt="http://www.onvif.org/ver10/media/wsdl" xmlns:tds="http://www.onvif.org/ver10/device/wsdl" xmlns:tt="http://www.onvif.org/ver10/schema">
<s:Body>{body}</s:Body></s:Envelope>'''
    req = urllib.request.Request(f"http://{IP}:6688{path}", data=env.encode(), headers={"Content-Type": "application/soap+xml; charset=utf-8"})
    try:
        with urllib.request.urlopen(req, timeout=6) as r:
            return r.read().decode("utf-8", "ignore")
    except urllib.error.HTTPError as e:
        return f"HTTP {e.code}: " + e.read().decode("utf-8", "ignore")
    except Exception as e:
        return f"blad: {e}"

def fault(t):
    if "Fault" not in t:
        return None
    return " ".join(re.findall(r"<[^>]*Value>([^<]*)<", t)) or t[:120]

uris = []
r = call("/onvif/device_service", "<tds:GetDeviceInformation/>")
f = fault(r)
print("ONVIF informacje bez loginu:", f or {k: (re.search(rf"<[^>]*{k}>([^<]*)<", r) or [None, None])[1] for k in ("Manufacturer", "Model", "FirmwareVersion", "HardwareId")})
r = call("/onvif/media_service", "<trt:GetProfiles/>")
f = fault(r)
tokens = re.findall(r'<[^>]*Profiles[^>]*token="([^"]+)"', r)
print("ONVIF profile bez loginu:", f or tokens or r[:160])
for tok in tokens:
    u = call("/onvif/media_service", f'<trt:GetStreamUri><trt:StreamSetup><tt:Stream>RTP-Unicast</tt:Stream><tt:Transport><tt:Protocol>RTSP</tt:Protocol></tt:Transport></trt:StreamSetup><trt:ProfileToken>{tok}</trt:ProfileToken></trt:GetStreamUri>')
    m = re.search(r"<[^>]*Uri>([^<]*)<", u)
    print(f"   profil {tok}:", m.group(1) if m else fault(u))
    if m:
        uris.append(re.sub(r"^rtsp://[^/]+", "", m.group(1)))

# 3. RTSP without credentials: only the status line and the kind of login asked for.
def rtsp(path):
    url = f"rtsp://{IP}:8554{path}"
    try:
        c = socket.create_connection((IP, 8554), timeout=4)
        c.settimeout(4)
        c.sendall(f"DESCRIBE {url} RTSP/1.0\r\nCSeq: 2\r\nAccept: application/sdp\r\nUser-Agent: ws-monitor\r\n\r\n".encode())
        data = b""
        while b"\r\n\r\n" not in data:
            part = c.recv(4096)
            if not part:
                break
            data += part
        head, _, rest = data.partition(b"\r\n\r\n")
        lines = head.decode("utf-8", "ignore").split("\r\n")
        status = lines[0] if lines else "?"
        auth = next((l for l in lines if l.lower().startswith("www-authenticate")), "")
        length = next((int(l.split(":")[1]) for l in lines if l.lower().startswith("content-length")), 0)
        while len(rest) < length:
            part = c.recv(4096)
            if not part:
                break
            rest += part
        c.close()
        sdp = rest.decode("utf-8", "ignore")
        media = re.findall(r"a=rtpmap:\d+ ([^\r\n]+)", sdp)
        return status, re.sub(r'nonce="[^"]*"', 'nonce=".."', auth), media
    except Exception as e:
        return f"blad: {e}", "", []

paths = uris + EXTRA + ["/", "/stream0", "/stream1", "/main", "/live", "/onvif1", "/profile0", "/profile1",
                        "/Streaming/Channels/101", "/h264", "/live/ch00_0", "/11", "/ch0_0.h264"]
seen = set()
for p in paths:
    if p in seen:
        continue
    seen.add(p)
    st, auth, media = rtsp(p)
    print(f"RTSP {p:28} {st:28} {auth[:90]} {' '.join(media)}")
