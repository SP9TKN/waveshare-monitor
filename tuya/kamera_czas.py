"""The camera's clock (ONVIF GetSystemDateAndTime, no login) against this PC's, in UTC."""
import datetime, re, sys, urllib.request

IP = sys.argv[1] if len(sys.argv) > 1 else "192.168.0.46"
body = ('<?xml version="1.0" encoding="UTF-8"?><s:Envelope xmlns:s="http://www.w3.org/2003/05/soap-envelope" '
        'xmlns:tds="http://www.onvif.org/ver10/device/wsdl"><s:Body><tds:GetSystemDateAndTime/></s:Body></s:Envelope>')
req = urllib.request.Request(f"http://{IP}:6688/onvif/device_service", data=body.encode(),
                             headers={"Content-Type": "application/soap+xml; charset=utf-8"})
t = urllib.request.urlopen(req, timeout=6).read().decode("utf-8", "ignore")
def part(block, name):
    m = re.search(rf"<[^>]*{block}>.*?<[^>]*{name}>(\d+)<", t, re.S)
    return int(m.group(1)) if m else None
utc = re.search(r"<[^>]*UTCDateTime>(.*?)</[^>]*UTCDateTime>", t, re.S)
blk = utc.group(1) if utc else t
g = lambda n: int(re.search(rf"<[^>]*{n}>(\d+)<", blk).group(1))
cam = datetime.datetime(g("Year"), g("Month"), g("Day"), g("Hour"), g("Minute"), g("Second"), tzinfo=datetime.timezone.utc)
now = datetime.datetime.now(datetime.timezone.utc)
print(f"kamera UTC: {cam:%Y-%m-%d %H:%M:%S}  komputer UTC: {now:%Y-%m-%d %H:%M:%S}  roznica: {(cam - now).total_seconds():+.0f} s")
tz = re.search(r"<[^>]*TZ>([^<]*)<", t)
print("strefa w kamerze:", tz.group(1) if tz else "?")
