"""Asks the camera over ONVIF (port 6688 by default) for its media profiles and their RTSP addresses,
with the login from ..\\tuya.txt. Prints the profiles and URIs - never the login or the password."""
import base64, datetime, hashlib, os, re, sys, urllib.request

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(HERE)
cfg = {}
for line in open(os.path.join(ROOT, "tuya.txt"), encoding="utf-8"):
    line = line.strip()
    if line and not line.startswith("#") and "=" in line:
        k, v = line.split("=", 1)
        cfg[k.strip()] = v.strip()
IP = sys.argv[1] if len(sys.argv) > 1 else "192.168.0.46"
PORT = int(sys.argv[2]) if len(sys.argv) > 2 else 6688
USER, PW = cfg.get("kamera_login", ""), cfg.get("kamera_haslo", "")

TEXT = os.environ.get("ONVIF_TEXT") == "1"   # the password as plain text (some cameras take only that)

def security():
    nonce = os.urandom(16)
    created = datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
    digest = base64.b64encode(hashlib.sha1(nonce + created.encode() + PW.encode()).digest()).decode()
    ptype = "PasswordText" if TEXT else "PasswordDigest"
    pval = PW if TEXT else digest
    return f'''<s:Header><Security s:mustUnderstand="1" xmlns="http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-secext-1.0.xsd">
<UsernameToken><Username>{USER}</Username>
<Password Type="http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-username-token-profile-1.0#{ptype}">{pval}</Password>
<Nonce EncodingType="http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-soap-message-security-1.0#Base64Binary">{base64.b64encode(nonce).decode()}</Nonce>
<Created xmlns="http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-utility-1.0.xsd">{created}</Created>
</UsernameToken></Security></s:Header>'''

def call(path, body, auth=True):
    env = f'''<?xml version="1.0" encoding="UTF-8"?>
<s:Envelope xmlns:s="http://www.w3.org/2003/05/soap-envelope" xmlns:trt="http://www.onvif.org/ver10/media/wsdl" xmlns:tds="http://www.onvif.org/ver10/device/wsdl" xmlns:tt="http://www.onvif.org/ver10/schema">
{security() if auth else ""}<s:Body>{body}</s:Body></s:Envelope>'''
    req = urllib.request.Request(f"http://{IP}:{PORT}{path}", data=env.encode(), headers={"Content-Type": "application/soap+xml; charset=utf-8"})
    try:
        with urllib.request.urlopen(req, timeout=6) as r:
            return r.read().decode("utf-8", "ignore")
    except urllib.error.HTTPError as e:
        return f"HTTP {e.code}: " + e.read().decode("utf-8", "ignore")
    except Exception as e:
        return f"blad: {e}"

def clean(t):
    t = t.replace(USER, "<login>").replace(PW, "<haslo>")
    # A SOAP fault: just its code and reason.
    if "Fault" in t:
        codes = re.findall(r"<[^>]*Value>([^<]*)<", t)
        reason = re.search(r"<[^>]*Text[^>]*>([^<]*)<", t)
        return f"blad ONVIF {codes} {reason.group(1) if reason else ''}"
    return t

if len(sys.argv) > 3:
    USER = sys.argv[3]   # another user name (the password stays the one from tuya.txt)

r = call("/onvif/device_service", "<tds:GetSystemDateAndTime/>", auth=False)
print("ONVIF czas:", "odpowiada" if "SystemDateAndTime" in r else clean(r)[:200])
r = call("/onvif/device_service", "<tds:GetDeviceInformation/>")
m = {k: re.search(rf"<[^>]*{k}>([^<]*)<", r) for k in ("Manufacturer", "Model", "FirmwareVersion")}
print("urzadzenie:", {k: (v.group(1) if v else None) for k, v in m.items()} if "Manufacturer" in r else clean(r)[:200])
r = call("/onvif/device_service", "<tds:GetCapabilities><tds:Category>All</tds:Category></tds:GetCapabilities>")
media = re.search(r"<[^>]*Media>.*?<[^>]*XAddr>([^<]*)<", r, re.S)
mpath = "/onvif/media_service"
if media:
    mpath = re.sub(r"^https?://[^/]+", "", media.group(1)) or mpath
print("media:", mpath)
r = call(mpath, "<trt:GetProfiles/>")
tokens = re.findall(r'<[^>]*Profiles[^>]*token="([^"]+)"', r)
if not tokens:
    print("profile:", clean(r)[:300])
for t in tokens:
    enc = re.search(rf'token="{re.escape(t)}".*?<[^>]*Resolution>\s*<[^>]*Width>(\d+)<[^>]*>\s*<[^>]*Height>(\d+)<', r, re.S)
    u = call(mpath, f'<trt:GetStreamUri><trt:StreamSetup><tt:Stream>RTP-Unicast</tt:Stream><tt:Transport><tt:Protocol>RTSP</tt:Protocol></tt:Transport></trt:StreamSetup><trt:ProfileToken>{t}</trt:ProfileToken></trt:GetStreamUri>')
    uri = re.search(r"<[^>]*Uri>([^<]*)<", u)
    print(f"profil {t}: {enc.group(1) + 'x' + enc.group(2) if enc else '?'}  {clean(uri.group(1)) if uri else clean(u)[:200]}")
