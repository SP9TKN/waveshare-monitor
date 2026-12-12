# -*- coding: utf-8 -*-
"""Symulator serwera NUT z UPS-em za gniazdkiem (do testow ups.py, tylko 127.0.0.1).
Swiat: gniazdko (wl/wyl), siec (zanik pradu), UPS: off -> boot -> on; shutdown.return = wylacz po offdelay,
wlacz sam po powrocie zasilania; shutdown.stop = odwolaj. Liczy polaczenia i zapytania (test: zero przy wyl. gniazdku)."""
import socketserver, threading, time


class Swiat:
    def __init__(self, boot_s=0.4, offdelay=0.4):
        self.gniazdko, self.siec = False, True
        self.stan, self.boot_do, self.wyl_o = 'off', 0.0, None
        self.ladunek, self.load = 90.0, 5.0
        self.boot_s, self.offdelay = boot_s, offdelay
        self.polaczenia = self.zapytania = 0
        self.polecenia = []
        self.test = 'Done and passed'
        self.beeper, self.wyjscie, self.stayoff = 'enabled', True, False
        # testy: autotest po wlaczeniu (Smart-UPS: chwila na baterii przy obecnej sieci), test z polecenia; 0 = bez przejscia
        self.autotest_s, self.test_s, self.test_do = 0.0, 0.0, 0.0
        # prawdziwy usbhid-ups tuz po starcie: pierwsze LIST VAR bez modelu i ladunku (12.12: "UPS, bateria ?%")
        self.niepelne, self.niepelne_zostalo = 2, 0
        self.przyczyna = None   # input.transfer.reason (NUT podaje tylko napiecie/czestotliwosc poza zakresem)
        # ustawienia (SET VAR): ktore zapisywalne (LIST RW), dozwolone (LIST ENUM), zakres (LIST RANGE)
        self.ust = {'input.sensitivity': 'medium', 'battery.runtime.low': '120', 'battery.charge.low': '10',
                    'battery.charge.warning': '50', 'ups.delay.shutdown': '20', 'ups.delay.start': '0'}
        self.rw = ['input.sensitivity', 'battery.runtime.low', 'battery.charge.low', 'ups.delay.shutdown', 'ups.delay.start']
        self.enum = {'input.sensitivity': ['high', 'medium', 'low']}
        self.zakres = {'battery.charge.low': ('5', '50')}
        self.cmds = ['beeper.disable', 'beeper.enable', 'beeper.mute', 'load.off', 'load.on', 'shutdown.reboot', 'shutdown.return',
                     'shutdown.stayoff', 'shutdown.stop', 'test.battery.start.deep', 'test.battery.start.quick', 'test.battery.stop',
                     'test.panel.start', 'test.panel.stop']
        self.lock = threading.Lock()

    def zasilanie(self):
        return self.gniazdko and self.siec

    def krok(self):
        t = time.time()
        if self.stan == 'off':
            if self.zasilanie() and not self.stayoff:
                self.stan, self.boot_do = 'boot', t + self.boot_s
        elif self.stan == 'boot':
            if not self.zasilanie():
                self.stan = 'off'
            elif t >= self.boot_do:
                self.stan, self.niepelne_zostalo = 'on', self.niepelne
                if self.autotest_s:
                    self.test_do = t + self.autotest_s
        elif self.stan == 'on':
            if self.wyl_o is not None and t >= self.wyl_o:
                self.stan, self.wyl_o = 'off', None
                if self.zasilanie() and not self.stayoff:   # zasilanie wrocilo w trakcie odliczania: APC i tak robi cykl
                    self.stan, self.boot_do = 'boot', t + self.boot_s
            elif not self.zasilanie() and self.ladunek <= 5:
                self.stan = 'off'
        if self.beeper == 'muted' and self.zasilanie():   # APC: wyciszenie dotyczy tylko biezacego alarmu
            self.beeper = 'enabled'
        if self.stan == 'on':
            self.ladunek = min(100.0, self.ladunek + 2) if self.zasilanie() else max(0.0, self.ladunek - 0.5)

    def zmienne(self):
        siec = self.zasilanie()
        test_ob = siec and time.time() < self.test_do
        st = ['OB', 'DISCHRG'] if (not siec or test_ob) else ['OL']
        if siec and not test_ob and self.ladunek < 100:
            st.append('CHRG')
        if not siec and self.ladunek < 10:
            st.append('LB')
        if not self.wyjscie:
            st.append('OFF')
        vb = (27.3 if self.ladunek >= 100 else 26.8) if (siec and not test_ob) else round(25.6 - self.load * 0.02, 2)
        # Jak prawdziwy SUA1500I (fw 601.1.I) przez usbhid-ups: BEZ output.current, input.frequency i ups.realpower(.nominal)
        v = {'battery.charge': f'{self.ladunek:.0f}', 'battery.voltage': f'{vb:.2f}', 'battery.runtime': str(int(self.ladunek * 30)),
             'battery.mfr.date': '2025/01/01', 'battery.voltage.nominal': '24.0', 'device.model': 'Smart-UPS 1500',
             'device.mfr': 'American Power Conversion', 'input.voltage': '231.0' if siec else '0.0', 'ups.load': f'{self.load:.1f}',
             'ups.status': ' '.join(st), 'ups.test.result': self.test,
             'ups.delay.shutdown': '20', 'ups.firmware': '601.1.I', 'ups.mfr.date': '2002/03/27',
             'device.serial': 'TEST "z cudzysłowem" \\ i ukośnikiem', 'input.transfer.low': '196', 'input.transfer.high': '253',
             'battery.temperature': '22.9', 'output.voltage': '230.4' if self.wyjscie else '0.0',
             'output.frequency': '50.0', 'ups.beeper.status': self.beeper, 'ups.timer.shutdown': '-1', **self.ust}
        if self.przyczyna:
            v['input.transfer.reason'] = self.przyczyna
        return v


class H(socketserver.StreamRequestHandler):
    def handle(self):
        w = self.server.swiat
        with w.lock:
            w.polaczenia += 1
        user = pw = None
        for raw in self.rfile:
            line = raw.decode('utf-8').strip()
            if not line:
                continue
            p = line.split()
            with w.lock:
                if p[0] != 'LOGOUT':   # pozegnanie przy zamykaniu polaczenia to nie zapytanie do UPS-a (12.12: rzadki falszywy blad testu)
                    w.zapytania += 1
                w.krok()
                if p[:2] == ['LIST', 'VAR']:
                    if w.stan != 'on':
                        out = ['ERR DRIVER-NOT-CONNECTED']
                    else:
                        esc = lambda s: s.replace('\\', '\\\\').replace('"', '\\"')
                        zm = w.zmienne()
                        if w.niepelne_zostalo > 0:
                            w.niepelne_zostalo -= 1
                            zm = {k: zm[k] for k in ('ups.status', 'input.voltage', 'output.voltage')}
                        out = ['BEGIN LIST VAR sua1500'] + [f'VAR sua1500 {k} "{esc(v)}"' for k, v in zm.items()] + ['END LIST VAR sua1500']
                elif p[:2] == ['LIST', 'CMD']:
                    out = ['ERR DRIVER-NOT-CONNECTED'] if w.stan != 'on' else (
                        ['BEGIN LIST CMD sua1500'] + [f'CMD sua1500 {c}' for c in w.cmds] + ['END LIST CMD sua1500'])
                elif p[:2] == ['LIST', 'RW']:
                    out = ['ERR DRIVER-NOT-CONNECTED'] if w.stan != 'on' else (
                        ['BEGIN LIST RW sua1500'] + [f'RW sua1500 {k} "{w.ust[k]}"' for k in w.rw] + ['END LIST RW sua1500'])
                elif p[:2] == ['LIST', 'ENUM']:
                    out = [f'BEGIN LIST ENUM sua1500 {p[3]}'] + [f'ENUM sua1500 {p[3]} "{v}"' for v in w.enum.get(p[3], [])] + [f'END LIST ENUM sua1500 {p[3]}']
                elif p[:2] == ['LIST', 'RANGE']:
                    out = [f'BEGIN LIST RANGE sua1500 {p[3]}'] + ([f'RANGE sua1500 {p[3]} "{w.zakres[p[3]][0]}" "{w.zakres[p[3]][1]}"']
                                                                   if p[3] in w.zakres else []) + [f'END LIST RANGE sua1500 {p[3]}']
                elif p[:2] == ['SET', 'VAR']:
                    wart = line.split(None, 4)[4].strip()
                    wart = wart[1:-1].replace('\\"', '"') if wart.startswith('"') else wart
                    if (user, pw) != ('admin', 'tajne'):
                        out = ['ERR ACCESS-DENIED']
                    elif w.stan != 'on':
                        out = ['ERR DRIVER-NOT-CONNECTED']
                    elif p[3] not in w.rw:
                        out = ['ERR READONLY']
                    elif p[3] in w.enum and wart not in w.enum[p[3]]:
                        out = ['ERR INVALID-VALUE']
                    else:
                        w.ust[p[3]] = wart
                        w.polecenia.append((time.time(), f'SET {p[3]}={wart}'))
                        out = ['OK']
                elif p[0] == 'USERNAME':
                    user, out = p[1], ['OK']
                elif p[0] == 'PASSWORD':
                    pw, out = p[1], ['OK']
                elif p[0] == 'INSTCMD':
                    if (user, pw) != ('admin', 'tajne'):
                        out = ['ERR ACCESS-DENIED']
                    elif w.stan != 'on':
                        out = ['ERR DRIVER-NOT-CONNECTED']
                    else:
                        cmd = p[2]
                        w.polecenia.append((time.time(), cmd))
                        if cmd not in w.cmds:
                            out = ['ERR CMD-NOT-SUPPORTED']
                        else:
                            if cmd == 'shutdown.return':
                                w.wyl_o = time.time() + w.offdelay
                            elif cmd == 'shutdown.stayoff':
                                w.wyl_o, w.stayoff = time.time() + w.offdelay, True
                            elif cmd == 'shutdown.stop':
                                w.wyl_o = None
                            elif cmd.startswith('test.battery.start') and w.test_s:
                                w.test_do = time.time() + w.test_s
                            elif cmd in ('beeper.enable', 'beeper.disable', 'beeper.mute'):
                                w.beeper = {'beeper.enable': 'enabled', 'beeper.disable': 'disabled', 'beeper.mute': 'muted'}[cmd]
                            elif cmd == 'load.off':
                                # jak SUA1500I fw 601 (12.12 12:28): wyjscie wyl. dopiero po opoznieniu, potem czuwanie
                                # z martwym USB - wlacza tylko guzik (w testach: stayoff = False)
                                w.wyl_o, w.stayoff = time.time() + w.offdelay, True
                            elif cmd == 'load.on':
                                if w.wyl_o is not None and w.stayoff:   # w czasie odliczania: odwolanie
                                    w.wyl_o, w.stayoff = None, False
                                w.wyjscie = True
                                if w.autotest_s:   # jak SUA1500I 12.12: autotest po wlaczeniu wyjscia
                                    w.test_do = time.time() + w.autotest_s
                            out = ['OK']
                elif p[0] == 'LOGOUT':
                    self.wfile.write(b'OK Goodbye\n')
                    return
                else:
                    out = ['ERR UNKNOWN-COMMAND']
            self.wfile.write(('\n'.join(out) + '\n').encode('utf-8'))


def uruchom(swiat):
    srv = socketserver.ThreadingTCPServer(('127.0.0.1', 0), H)
    srv.daemon_threads = True
    srv.swiat = swiat
    threading.Thread(target=srv.serve_forever, daemon=True).start()
    return srv, srv.server_address[1]
