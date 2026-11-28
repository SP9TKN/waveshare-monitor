"""Which RTSP path of the camera gives a picture, with the login from ..\\tuya.txt (kamera_login,
kamera_haslo). Prints the path and the streams found - never the login or the password."""
import json, os, subprocess, sys, urllib.parse

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(HERE)
cfg = {}
for line in open(os.path.join(ROOT, "tuya.txt"), encoding="utf-8"):
    line = line.strip()
    if line and not line.startswith("#") and "=" in line:
        k, v = line.split("=", 1)
        cfg[k.strip()] = v.strip()
devs = json.load(open(os.path.join(HERE, "urzadzenia.json"), encoding="utf-8"))["devices"]
ip = next(d for d in devs if d.get("category") == "cdsxj").get("ip") or "192.168.0.46"
user = urllib.parse.quote(cfg.get("kamera_login", ""), safe="")
pw = urllib.parse.quote(cfg.get("kamera_haslo", ""), safe="")
ffprobe = os.path.join(ROOT, "tools", "ffmpeg", "ffprobe.exe")
paths = sys.argv[1:] or ["/", "/stream0", "/stream1", "/main", "/sub", "/live/ch00_0", "/live/ch00_1",
                         "/Streaming/Channels/101", "/Streaming/Channels/102", "/h264", "/11", "/12"]
for path in paths:
    url = f"rtsp://{user}:{pw}@{ip}:8554{path}"
    try:
        r = subprocess.run([ffprobe, "-v", "error", "-rtsp_transport", "tcp", "-timeout", "5000000",
                            "-show_entries", "stream=codec_type,codec_name,width,height,avg_frame_rate",
                            "-of", "compact=p=0:nk=0", url], capture_output=True, text=True, timeout=20)
        out = (r.stdout.strip() or r.stderr.strip()).replace(user, "<login>").replace(pw, "<haslo>")
        print(f"{path:26} {out[:220]}")
    except subprocess.TimeoutExpired:
        print(f"{path:26} brak odpowiedzi w 20 s")
