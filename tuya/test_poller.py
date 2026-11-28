"""Times each step of the poller once (diagnostics)."""
import os, sys, time
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import poller

p = poller.Poller()
def step(name, fn):
    t = time.time()
    try:
        r = fn()
        print(f"{name}: {time.time() - t:.1f} s  ({r})", flush=True)
    except Exception as e:
        print(f"{name}: BLAD po {time.time() - t:.1f} s: {e}", flush=True)

for pl in p.plugs:
    if pl.ip:
        step(f"lan {pl.name}", lambda pl=pl: (p.read_lan(pl), pl.w, pl.a, pl.v))
rest = [pl for pl in p.plugs if not pl.ip]
step("chmura online", lambda: (p.read_online(rest), [(x.name, x.online) for x in rest]))
step("chmura stan", lambda: (p.read_cloud(rest), [(x.name, x.w) for x in rest]))
step("zapis stanu", p.write_state)
step("skan sieci", p.rescan)
