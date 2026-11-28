"""Tuya energy plugs for the panel's power screen (27.11.2026).

Reads every plug of the linked Tuya account (urzadzenia.json, from urzadzenia.py) and keeps
%LOCALAPPDATA%\\ws-monitor-serwer\\tuya-stan.json up to date: per plug its power (W), current (A),
voltage (V), on/off, and the energy used today and this month (kWh). The server's power screen
draws that file.

- Plugs on this PC's network are read locally every LAN_S seconds, side by side (no cloud, no
  quota). Their addresses also come from the devices' own announcements (UDP 6666/6667/7000), so
  a plug that changes its address or comes back is read locally again within seconds.
- The rest through the cloud: one batch request for all of them every CLOUD_S seconds (the free
  IoT Core plan allows only some tens of thousands of requests a month), online flags every
  ONLINE_S seconds.
- Missing plugs are looked for on the network again every RESCAN_S seconds (port 6668, then the
  keys tried).
- Energy: the power integrated over time (trapezoids), kept per plug and day in
  tuya-energia.json - the cloud's own statistics need a paid API. Counted from the first run on.

One copy at a time (a localhost UDP port held as a lock). Started by the server, which starts it
again if it stops.
"""
import collections, contextlib, datetime, importlib.util, io, json, os, queue, select, socket, sys, threading, time, traceback
import tinytuya

HERE = os.path.dirname(os.path.abspath(__file__))
DATA = os.path.join(os.environ.get("LOCALAPPDATA", HERE), "ws-monitor-serwer")
STATE = os.path.join(DATA, "tuya-stan.json")
ENERGY = os.path.join(DATA, "tuya-energia.json")
LOG = os.path.join(DATA, "tuya.log")
HISTORY = os.path.join(DATA, "tuya-historia.json")   # per plug: [minute, mean W] of the last 24 h
DEVICES = os.path.join(HERE, "urzadzenia.json")
LOCK_PORT = 7801
LAN_S, CLOUD_S, ONLINE_S, RESCAN_S = 5, 180, 900, 1800
SKIP_CATEGORIES = {"cdsxj", "sp", "wf_sp"}   # cameras: no power meter

os.makedirs(DATA, exist_ok=True)

def log(msg):
    line = f"{datetime.datetime.now():%Y-%m-%d %H:%M:%S}  {msg}\n"
    try:
        if os.path.exists(LOG) and os.path.getsize(LOG) > 1_000_000:
            os.replace(LOG, LOG + ".1")
        with open(LOG, "a", encoding="utf-8") as f:
            f.write(line)
    except OSError:
        pass

def config():
    cfg = {}
    with open(os.path.join(os.path.dirname(HERE), "tuya.txt"), encoding="utf-8") as f:
        for line in f:
            line = line.strip()
            if line and not line.startswith("#") and "=" in line:
                k, v = line.split("=", 1)
                cfg[k.strip()] = v.strip()
    return cfg

def save_json(path, obj):
    tmp = path + ".tmp"
    with open(tmp, "w", encoding="utf-8") as f:
        json.dump(obj, f, ensure_ascii=False, indent=1)
    # The server may be reading the file just then (Windows refuses the swap): try again shortly.
    for i in range(5):
        try:
            os.replace(tmp, path)
            return
        except PermissionError:
            if i == 4:
                raise
            time.sleep(0.05)

class Plug:
    def __init__(self, d):
        self.id, self.name, self.key = d["id"], d["name"], d.get("key", "")
        self.ip, self.ver = d.get("ip", ""), d.get("version", "")
        self.dev_type = d.get("dev_type", "default")
        # The plug's own data points (the cloud's mapping): code -> (dp id, scale). Plugs of other
        # makes number them differently (27.11: the fridge's power is dp 22, not 19).
        self.map = {}
        for dp, info in (d.get("mapping") or {}).items():
            vals = info.get("values") or {}
            if info.get("code"):
                self.map[info["code"]] = (str(dp), vals.get("scale") if isinstance(vals, dict) else None)
        # The data points of the power readings (W, mA, V): the plug refreshes them only when asked
        # (UPDATEDPS) - a plain status gave the same old values for an hour (27.11, user: the current
        # of two plugs stood still).
        self.power_dps = sorted({int(self.map.get(c, (d, 0))[0]) for c, d in
                                 (("cur_current", "18"), ("cur_power", "19"), ("cur_voltage", "20"))})
        self.dps = {}                   # its data points as last heard (a pushed message has only some)
        self.lock = threading.Lock()    # one user of its connection at a time (reading, switching)
        self.lan = None                 # tinytuya device while it answers locally
        self.lan_fail = 0
        self.lan_down_at, self.lan_down_ip = 0.0, ""   # when / where it last stopped answering
        self.lan_down_n = 0             # how many times in a row it did so there (longer waits)
        self.knock_at = 0.0             # next quick check of its port while it waits
        self.busy = False               # a LAN read of it is under way (reads run side by side)
        self.online = None
        self.on = None
        self.w = self.a = self.v = None
        self.at = 0.0                   # when the readings were taken (unix s)
        self.src = ""
        self.last_w, self.last_t = None, None   # for the energy integral

    def reading(self, dps):
        """dps keyed by code (cloud) or by data point id (LAN, through the plug's mapping; without
        one the usual 1 on/off, 18 mA, 19 W x10, 20 V x10)."""
        def g(code, std, std_scale):
            dp, scale = self.map.get(code, (std, std_scale))
            v = dps.get(code, dps.get(dp))
            return v, (std_scale if scale is None else scale)
        on, _ = g("switch_1", "1", 0)
        ma, _ = g("cur_current", "18", 0)
        dw, sw = g("cur_power", "19", 1)
        dv, sv = g("cur_voltage", "20", 1)
        if dw is None and ma is None:
            return False
        self.on = bool(on) if on is not None else self.on
        self.w = (dw or 0) / (10 ** sw)
        self.a = (ma or 0) / 1000.0
        self.v = (dv or 0) / (10 ** sv)
        self.at = time.time()
        return True

class Poller:
    def __init__(self):
        self.cfg = config()
        data = json.load(open(DEVICES, encoding="utf-8"))
        self.plugs = [Plug(d) for d in data["devices"] if d.get("category") not in SKIP_CATEGORIES]
        # Addresses of the account's other devices (the camera): never tried as a plug.
        self.other_ips = {d.get("ip") for d in data["devices"]
                          if d.get("category") in SKIP_CATEGORIES and d.get("ip")}
        # The camera (27.11): moved and switched from the panel's camera screen - over the LAN, else
        # through the cloud; all its traffic in its own thread (cam_worker), so a held arrow starts
        # and stops the movement when the finger does.
        self.cam = None
        self.cam_dev = None
        self.cam_dps = {}            # replaced, never changed in place (written out by the main thread)
        self.cam_at = 0.0
        self.next_cam = 0.0
        self.cam_mtime = 0.0         # urzadzenia.json as last read for the camera
        self.cam_err = ""            # the last problem logged (each one once)
        self.cam_codes = None        # data point -> cloud code, for commands through the cloud
        self.cam_refresh_at = 0.0
        self.cam_cmds = queue.Queue()
        self.state_lock = threading.Lock()   # tuya-stan.json is written by both threads
        self.devices_dirty = False           # an address heard (announce) to be saved in urzadzenia.json
        self.load_cam(data)
        self.cloud = tinytuya.Cloud(apiRegion=self.cfg.get("region", "eu"), apiKey=self.cfg["access_id"],
                                    apiSecret=self.cfg["access_secret"])
        try:
            self.energy = json.load(open(ENERGY, encoding="utf-8"))
        except (OSError, ValueError):
            self.energy = {}
        self.lock = threading.Lock()
        self.next_cloud = self.next_online = self.next_rescan = 0.0
        self.next_energy_save = time.time() + 60
        # The power, a mean per minute, for the device cards' 24-hour chart.
        self.hist = {pl.id: collections.deque(maxlen=1440) for pl in self.plugs}
        self.minute = {}   # plug id -> [minute, sum W, n]
        try:
            for k, v in json.load(open(HISTORY, encoding="utf-8")).items():
                if k in self.hist:
                    self.hist[k].extend(v[-1440:])
        except (OSError, ValueError):
            pass
        self.commands = queue.Queue()   # (plug id, on, reply address) from the server

    # ---------------------------------------------------------------- energy
    def add_energy(self, p, w, t):
        """Trapezoid from the last reading; gaps over 10 minutes are not guessed at."""
        if p.last_t is not None and p.last_w is not None and 0 < t - p.last_t <= 600 and p.online is not False:
            wh = (p.last_w + w) / 2.0 * (t - p.last_t) / 3600.0
            day = datetime.date.fromtimestamp(t).isoformat()
            days = self.energy.setdefault(p.id, {})
            days[day] = round(days.get(day, 0.0) + wh, 4)
        p.last_w, p.last_t = w, t

    def note_power(self, p, w, t):
        """Into the plug's minute; a finished minute's mean goes to the 24-hour history."""
        m = int(t // 60)
        cur = self.minute.get(p.id)
        if cur and cur[0] != m:
            if cur[2]:
                self.hist[p.id].append([cur[0], round(cur[1] / cur[2], 1)])
            cur = None
        if not cur:
            cur = self.minute[p.id] = [m, 0.0, 0]
        cur[1] += w
        cur[2] += 1

    def kwh(self, p):
        today = datetime.date.today()
        days = self.energy.get(p.id, {})
        d = days.get(today.isoformat(), 0.0) / 1000.0
        m = sum(v for k, v in days.items() if k.startswith(today.strftime("%Y-%m"))) / 1000.0
        return d, m

    # ---------------------------------------------------------------- reading
    def read_lan(self, p):
        if not p.ip:
            return False
        with p.lock:
            return self._read_lan(p)

    def _read_lan(self, p):
        try:
            if p.lan is None:
                p.lan = tinytuya.Device(p.id, p.ip, p.key, version=float(p.ver or 3.3), dev_type=p.dev_type)
                p.lan.set_socketTimeout(3)
                p.lan.set_socketRetryLimit(1)
                # The older plugs (protocol 3.3, two of them here) stopped answering
                # after about an hour of a new connection every few seconds (27.11, twice): they keep
                # one open connection instead.
                if str(p.ver).startswith("3.3"):
                    p.lan.set_socketPersistent(True)
            st = p.lan.status()
            if isinstance(st, dict) and isinstance(st.get("dps"), dict):
                p.dps.update(st["dps"])
            # On a kept connection the plug also sends messages of its own (after each request for
            # fresh readings, on every change), one call reads one: everything waiting is read too,
            # in order, so the newest values win (27.11: read one a round, the backlog grew and the
            # UPS showed "on, 190 W" long after it was switched off).
            if p.lan.socketPersistent:
                p.lan.set_socketTimeout(0.3)
                try:
                    for _ in range(20):
                        m = p.lan.receive()
                        if not (isinstance(m, dict) and isinstance(m.get("dps"), dict)):
                            break
                        p.dps.update(m["dps"])
                finally:
                    p.lan.set_socketTimeout(3)
            if isinstance(st, dict) and "dps" in st and p.reading(p.dps):
                p.lan_fail = 0
                p.lan_down_n = 0
                p.online = True
                p.src = "lan"
                self.add_energy(p, p.w, p.at)
                self.note_power(p, p.w, p.at)
                # Fresh measurements for the next round (a plug keeps its old ones otherwise).
                try:
                    p.lan.updatedps(p.power_dps, nowait=True)
                except Exception:
                    pass
                return True
        except Exception as e:
            log(f"lan {p.name}: {e}")
        p.lan_fail += 1
        if p.lan_fail >= 3:
            log(f"lan {p.name} {p.ip}: nie odpowiada - dalej przez chmure")
            p.lan_down_n = p.lan_down_n + 1 if p.lan_down_ip == p.ip else 1
            p.lan_down_at, p.lan_down_ip = time.time(), p.ip
            try:
                if p.lan is not None:
                    p.lan.close()
            except Exception:
                pass
            p.ip, p.lan = "", None
            # Its readings and online flag from the cloud at once, not in up to 3 / 15 minutes.
            self.next_cloud = self.next_online = 0.0
        return False

    def read_lan_bg(self, p):
        try:
            self.read_lan(p)
        finally:
            p.busy = False

    def announce(self):
        """Tuya devices announce themselves on the network every few seconds (UDP 6666 / 6667 /
        7000, while nobody is connected to them). A plug heard at a new address, or again after it
        had stopped answering, is read on the LAN from the next round on (27.11: two plugs taken
        for cloud-only were on this network all along - a busy plug misses the port sweep)."""
        socks = []
        for port in (6666, 6667, 7000):
            try:
                s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
                s.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
                s.bind(("", port))
                socks.append(s)
            except OSError as e:
                log(f"nasluch ogloszen {port}: {e}")
        by_id = {p.id: p for p in self.plugs}
        while socks:
            try:
                ready, _, _ = select.select(socks, [], [], 5)
                for s in ready:
                    data, addr = s.recvfrom(4096)
                    try:
                        info = tinytuya.decrypt_udp(data)
                        info = json.loads(info) if isinstance(info, (str, bytes)) else info
                    except Exception:
                        continue
                    if not isinstance(info, dict):
                        continue
                    gid, ip, ver = info.get("gwId"), info.get("ip") or addr[0], info.get("version")
                    p = by_id.get(gid)
                    cam = self.cam
                    if p is not None and p.ip != ip:
                        # It stopped answering there not long ago: tried there again after 5 min,
                        # then 10, 20, ... at most an hour (a plug that announces itself but
                        # never answers must not flip between LAN and cloud all day).
                        # Unless it answers now (e.g. after its owner unplugged it and back in):
                        # a quick knock on its port, at most every 15 s.
                        wait = min(3600, 300 * 2 ** max(0, p.lan_down_n - 1))
                        if not p.ip and p.lan_down_ip == ip and time.time() - p.lan_down_at < wait:
                            if time.time() < p.knock_at:
                                continue
                            p.knock_at = time.time() + 15
                            try:
                                socket.create_connection((ip, 6668), timeout=1).close()
                            except OSError:
                                continue
                        with p.lock:
                            try:
                                if p.lan is not None:
                                    p.lan.close()
                            except Exception:
                                pass
                            p.ver = str(ver or p.ver or "3.3")
                            p.lan, p.lan_fail = None, 0
                            p.ip = ip
                        log(f"znaleziony w sieci: {p.name} {ip} (protokol {p.ver}, z ogloszenia)")
                        self.devices_dirty = True
                    elif p is None and cam and gid == cam.get("id") and cam.get("ip") != ip:
                        self.cam = {**cam, "ip": ip}
                        self.cam_dev = None
                        log(f"kamera pod nowym adresem: {ip}")
                        self.devices_dirty = True
            except Exception:
                log("nasluch ogloszen: " + traceback.format_exc().replace("\n", " | "))
                time.sleep(5)

    def read_cloud(self, plugs):
        ids = ",".join(p.id for p in plugs)
        r = self.cloud.cloudrequest("/v1.0/iot-03/devices/status", query={"device_ids": ids})
        if not (isinstance(r, dict) and r.get("success")):
            log(f"chmura status: {str(r)[:200]}")
            return
        by = {x.get("id"): x.get("status", []) for x in r.get("result", [])}
        now = time.time()
        for p in plugs:
            st = by.get(p.id)
            if st is None:
                continue
            if p.reading({s.get("code"): s.get("value") for s in st}):
                p.src = "chmura"
                self.add_energy(p, p.w, now)
                self.note_power(p, p.w, now)

    def read_online(self, plugs):
        ids = ",".join(p.id for p in plugs)
        r = self.cloud.cloudrequest("/v1.0/iot-03/devices", query={"device_ids": ids, "page_size": 50})
        res = r.get("result", {}) if isinstance(r, dict) else {}
        lst = res.get("list", res if isinstance(res, list) else [])
        if not lst:
            log(f"chmura online: {str(r)[:200]}")
            return
        for x in lst:
            for p in plugs:
                if p.id == x.get("id"):
                    p.online = bool(x.get("is_online", x.get("online", False)))

    def rescan(self):
        """Port 6668 on the /24 of this PC, then the missing plugs' keys tried on what answers."""
        missing = [p for p in self.plugs if not p.ip]
        if not missing:
            return
        known = {p.ip for p in self.plugs if p.ip} | self.other_ips
        try:
            s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
            s.connect(("192.168.0.1", 9))
            base = ".".join(s.getsockname()[0].split(".")[:3])
            s.close()
        except OSError:
            return
        found = []
        lock = threading.Lock()
        def probe(ip):
            try:
                c = socket.create_connection((ip, 6668), timeout=1.5)
                c.close()
                with lock:
                    found.append(ip)
            except OSError:
                pass
        ts = [threading.Thread(target=probe, args=(f"{base}.{i}",), daemon=True) for i in range(1, 255)]
        for t in ts: t.start()
        for t in ts: t.join(3)
        for ip in found:
            if ip in known:
                continue
            for p in missing:
                if p.ip:
                    continue
                for ver in (3.5, 3.4, 3.3):
                    try:
                        d = tinytuya.OutletDevice(p.id, ip, p.key, version=ver)
                        d.set_socketTimeout(2)
                        d.set_socketRetryLimit(1)
                        st = d.status()
                    except Exception:
                        continue
                    if isinstance(st, dict) and "dps" in st:
                        p.ip, p.ver, p.lan_fail = ip, str(ver), 0
                        log(f"znaleziony w sieci: {p.name} {ip} (protokol {ver})")
                        break
                if p.ip:
                    break
        self.save_devices()

    def save_devices(self):
        try:
            data = json.load(open(DEVICES, encoding="utf-8"))
            cam = self.cam
            for d in data["devices"]:
                for p in self.plugs:
                    # An address found here is kept; one lost here is not erased (a scan of the
                    # network or sonda.py may have put it there meanwhile).
                    if p.id == d["id"] and p.ip:
                        d["ip"], d["version"] = p.ip, p.ver
                if cam and d["id"] == cam.get("id") and cam.get("ip"):
                    d["ip"] = cam["ip"]
            save_json(DEVICES, data)
        except (OSError, ValueError) as e:
            log(f"urzadzenia.json: {e}")

    # ---------------------------------------------------------------- on / off
    def switch(self, p, on):
        """The plug on or off: on the LAN when it answers there, otherwise through the cloud."""
        dp, _ = p.map.get("switch_1", ("1", 0))
        if p.ip:
            try:
                with p.lock:
                    if p.lan is None:
                        p.lan = tinytuya.Device(p.id, p.ip, p.key, version=float(p.ver or 3.3), dev_type=p.dev_type)
                        p.lan.set_socketTimeout(3)
                        p.lan.set_socketRetryLimit(1)
                        if str(p.ver).startswith("3.3"):
                            p.lan.set_socketPersistent(True)
                    r = p.lan.set_value(int(dp), bool(on))
                if not (isinstance(r, dict) and r.get("Error")):
                    p.on = bool(on)
                    log(f"przelaczono {p.name}: {'wl' if on else 'wyl'} (siec lokalna)")
                    return "ok"
                log(f"przelaczanie {p.name} lokalnie: {r}")
            except Exception as e:
                log(f"przelaczanie {p.name} lokalnie: {e}")
        r = self.cloud.sendcommand(p.id, {"commands": [{"code": "switch_1", "value": bool(on)}]})
        if isinstance(r, dict) and r.get("success"):
            p.on = bool(on)
            log(f"przelaczono {p.name}: {'wl' if on else 'wyl'} (chmura)")
            return "ok"
        log(f"przelaczanie {p.name} przez chmure: {str(r)[:200]}")
        return "blad"

    def listen(self, sock):
        """Commands from the server on the lock's port: 'przelacz <id> <0|1>', 'kamera <dp> <json value>'."""
        while True:
            try:
                data, addr = sock.recvfrom(256)
                parts = data.decode("utf-8", "ignore").split(None, 2)
                if len(parts) == 3 and parts[0] == "przelacz" and parts[2] in ("0", "1"):
                    self.commands.put((parts[1], parts[2] == "1", addr))
                elif len(parts) == 3 and parts[0] == "kamera" and parts[1].isdigit():
                    self.cam_cmds.put((parts[1], json.loads(parts[2]), addr))
                elif parts == ["przeladuj"]:
                    # A new device list (the web page's "Szukaj nowych urzadzen"): the plugs are
                    # built at start, so this copy saves its data and ends; the server starts the next.
                    self.commands.put(("przeladuj", None, addr))
            except (OSError, ValueError):
                time.sleep(0.2)

    # ---------------------------------------------------------------- the camera
    def load_cam(self, data=None):
        """The camera's entry from urzadzenia.json - again whenever the file changes."""
        try:
            self.cam_mtime = os.path.getmtime(DEVICES)
            if data is None:
                data = json.load(open(DEVICES, encoding="utf-8"))
        except (OSError, ValueError) as e:
            log(f"kamera: urzadzenia.json: {e}")
            return
        cam = next((d for d in data["devices"] if d.get("category") == "cdsxj" and d.get("ip")), None)
        old = self.cam or {}
        if cam is None or cam.get("id") != old.get("id") or cam.get("key") != old.get("key") or cam.get("ip") != old.get("ip"):
            self.cam_dev = None
            self.cam_codes = None
            if self.cam is not None:
                log(f"kamera: nowe dane z urzadzenia.json ({cam.get('name') if cam else 'brak kamery'})")
        self.cam = cam

    def cam_note(self, msg):
        if msg != self.cam_err:
            self.cam_err = msg
            log(msg)

    def cam_ok(self):
        if self.cam_err:
            self.cam_err = ""
            log("kamera: odpowiada")

    def cam_refresh(self):
        """The camera refuses its key: it was most likely added again in the app (27.11: it came
        back under a new name with a new id and key). The device list is fetched from the cloud
        again (urzadzenia.py) - at most every 30 minutes."""
        if time.time() < self.cam_refresh_at:
            return
        self.cam_refresh_at = time.time() + 1800
        try:
            spec = importlib.util.spec_from_file_location("urzadzenia", os.path.join(HERE, "urzadzenia.py"))
            mod = importlib.util.module_from_spec(spec)
            spec.loader.exec_module(mod)
            with contextlib.redirect_stdout(io.StringIO()):
                mod.main()
            log("kamera: lista urzadzen pobrana z chmury od nowa")
            self.load_cam()
        except Exception as e:
            log(f"kamera: pobranie listy urzadzen: {e}")

    def cam_device(self):
        cam = self.cam
        if cam is None:
            return None
        if self.cam_dev is None:
            self.cam_dev = tinytuya.Device(cam["id"], cam["ip"], cam["key"], version=float(cam.get("version") or 3.4))
            self.cam_dev.set_socketTimeout(3)
            self.cam_dev.set_socketRetryLimit(1)
        return self.cam_dev

    def cam_failed(self, what, r):
        """A LAN answer that is an error: noted once, the connection dropped, a refused key refreshed."""
        self.cam_dev = None
        err = r.get("Err") if isinstance(r, dict) else None
        self.cam_note(f"kamera {what}: {r.get('Error') if isinstance(r, dict) else r} ({err})")
        if str(err) == "914":
            self.cam_refresh()

    def read_cam(self):
        d = self.cam_device()
        if d is None:
            return
        try:
            st = d.status()
        except Exception as e:
            st = {"Error": str(e)}
        if isinstance(st, dict) and "dps" in st:
            self.cam_dps = {**self.cam_dps, **st["dps"]}
            self.cam_at = time.time()
            self.cam_ok()
        else:
            self.cam_failed("stan", st)

    def cam_code(self, dp):
        """The cloud's code of a data point (the camera's thing model; asked once per camera)."""
        if self.cam_codes is None:
            self.cam_codes = {}
            try:
                r = self.cloud.cloudrequest(f"/v2.0/cloud/thing/{self.cam['id']}/model")
                model = (r.get("result") or {}).get("model") if isinstance(r, dict) else None
                model = json.loads(model) if isinstance(model, str) else (model or {})
                for svc in model.get("services", []):
                    for p in svc.get("properties", []):
                        if p.get("abilityId") is not None and p.get("code"):
                            self.cam_codes[str(p["abilityId"])] = p["code"]
            except Exception as e:
                log(f"kamera: model z chmury: {e}")
        return self.cam_codes.get(str(dp))

    def cam_set(self, dp, value):
        """A command for the camera: over the LAN, else through the cloud. 'ok' or 'blad'."""
        d = self.cam_device()
        if d is None:
            return "nie ma kamery"
        try:
            r = d.set_value(int(dp), value, nowait=True)
        except Exception as e:
            r = {"Error": str(e)}
        if not (isinstance(r, dict) and r.get("Error")):
            self.cam_dps = {**self.cam_dps, str(dp): value}
            self.cam_ok()
            return "ok"
        self.cam_failed(f"{dp}={value} lokalnie", r)
        code = self.cam_code(dp) if self.cam else None
        if not code:
            return "blad"
        try:
            c = self.cloud.sendcommand(self.cam["id"], {"commands": [{"code": code, "value": value}]})
        except Exception as e:
            c = {"msg": str(e)}
        if isinstance(c, dict) and c.get("success"):
            self.cam_dps = {**self.cam_dps, str(dp): value}
            return "ok"
        log(f"kamera {code}={value} przez chmure: {str(c)[:160]}")
        return "blad"

    def cam_worker(self, sock):
        """The camera's own thread: commands at once and in order, its state every 30 s between them."""
        while True:
            try:
                try:
                    dp, value, addr = self.cam_cmds.get(timeout=1)
                except queue.Empty:
                    try:
                        if os.path.getmtime(DEVICES) != self.cam_mtime:
                            self.load_cam()
                    except OSError:
                        pass
                    if self.cam is not None and time.time() >= self.next_cam:
                        self.next_cam = time.time() + 30
                        self.read_cam()
                    continue
                answer = self.cam_set(dp, value)
                # The new value in the file BEFORE the answer: the server reads the file on it
                # (otherwise the switch on the panel showed the old value for a few seconds).
                try:
                    self.write_state()
                except Exception as e:
                    log(f"kamera: zapis stanu: {e}")
                try:
                    sock.sendto(answer.encode("utf-8"), addr)
                except OSError:
                    pass
            except Exception:
                log("kamera blad: " + traceback.format_exc().replace("\n", " | "))
                time.sleep(1)

    def do_commands(self, sock):
        while True:
            try:
                pid, on, addr = self.commands.get_nowait()
            except queue.Empty:
                return
            if pid == "przeladuj":
                try:
                    save_json(ENERGY, self.energy)
                    save_json(HISTORY, {k: list(v) for k, v in self.hist.items()})
                finally:
                    log("koniec na prosbe serwera (nowa lista urzadzen)")
                    try:
                        sock.sendto(b"ok", addr)
                    except OSError:
                        pass
                    os._exit(0)
            p = next((x for x in self.plugs if x.id == pid), None)
            answer = self.switch(p, on) if p else "nie ma takiego gniazdka"
            try:
                sock.sendto(answer.encode("utf-8"), addr)
            except OSError:
                pass
            self.write_state()

    # ---------------------------------------------------------------- output
    def write_state(self):
        out = []
        for p in self.plugs:
            d, m = self.kwh(p)
            out.append({"id": p.id, "name": p.name, "online": p.online, "src": p.src, "on": p.on,
                        "w": p.w, "a": p.a, "v": p.v, "age": round(time.time() - p.at) if p.at else None,
                        "today_kwh": round(d, 3), "month_kwh": round(m, 3)})
        cam = self.cam
        state = {"t": int(time.time()), "since": min((min(v.keys()) for v in self.energy.values() if v), default=""),
                 "plugs": out,
                 "camera": {"name": cam["name"], "ip": cam.get("ip"), "dps": self.cam_dps,
                            "age": round(time.time() - self.cam_at) if self.cam_at else None} if cam else None}
        with self.state_lock:
            save_json(STATE, state)

    def run(self, sock):
        log(f"start: {len(self.plugs)} gniazdek, w sieci: {sum(1 for p in self.plugs if p.ip)}")
        threading.Thread(target=self.listen, args=(sock,), daemon=True).start()
        threading.Thread(target=self.cam_worker, args=(sock,), daemon=True).start()
        threading.Thread(target=self.announce, daemon=True).start()
        while True:
            t0 = time.time()
            try:
                self.do_commands(sock)
                # The plugs on this network side by side (27.11, user: everything every 5 s), so one
                # slow to answer does not hold up the others; one still busy is left for this round.
                ts = []
                for p in self.plugs:
                    if p.ip and not p.busy:
                        p.busy = True
                        t = threading.Thread(target=self.read_lan_bg, args=(p,), daemon=True)
                        t.start()
                        ts.append(t)
                for t in ts:
                    t.join(max(0.1, t0 + LAN_S - 0.5 - time.time()))
                # A plug that stopped answering is tried again at its last address: the newer plugs
                # (protocol 3.5) do not announce themselves, so without this they came back only with
                # the network sweep, up to 30 minutes later (28.11, user). Every 30 s, longer when it
                # keeps dropping out there.
                for p in self.plugs:
                    if p.ip or not p.lan_down_ip or t0 < p.knock_at:
                        continue
                    p.knock_at = t0 + min(1800, 30 * 2 ** max(0, p.lan_down_n - 1))
                    try:
                        socket.create_connection((p.lan_down_ip, 6668), timeout=1).close()
                    except OSError:
                        continue
                    with p.lock:
                        p.ip, p.lan, p.lan_fail = p.lan_down_ip, None, 0
                    log(f"znowu w sieci: {p.name} {p.ip} (odpowiada pod dawnym adresem)")
                if self.devices_dirty:
                    self.devices_dirty = False
                    self.save_devices()
                rest = [p for p in self.plugs if not p.ip]
                if rest and t0 >= self.next_online:
                    self.next_online = t0 + ONLINE_S
                    self.read_online(rest)
                if rest and t0 >= self.next_cloud:
                    self.next_cloud = t0 + CLOUD_S
                    self.read_cloud(rest)
                if t0 >= self.next_rescan:
                    self.next_rescan = t0 + RESCAN_S
                    self.rescan()
                self.write_state()
                if t0 >= self.next_energy_save:
                    self.next_energy_save = t0 + 60
                    save_json(ENERGY, self.energy)
                    save_json(HISTORY, {k: list(v) for k, v in self.hist.items()})
            except Exception:
                log("blad: " + traceback.format_exc().replace("\n", " | "))
            # Asleep until the next round - or until the server asks for a switch.
            end = t0 + LAN_S
            while time.time() < end and self.commands.empty():
                time.sleep(0.1)

def main():
    lock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    try:
        lock.bind(("127.0.0.1", LOCK_PORT))
    except OSError:
        return 0   # already running
    p = Poller()
    try:
        p.run(lock)
    finally:
        save_json(ENERGY, p.energy)
        save_json(HISTORY, {k: list(v) for k, v in p.hist.items()})

if __name__ == "__main__":
    sys.exit(main())
