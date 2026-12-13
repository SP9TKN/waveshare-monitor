# -*- coding: utf-8 -*-
"""
ups.py - UPS APC Smart-UPS SUA1500I (drukarka) przez serwer NUT na Netgearze (12.12.2026).

Uzycie (12.12, uzytkownik): UPS jest wylaczony ~90% czasu (sam bierze ~30 W), wlaczany gniazdkiem Tuya
(ups.txt: gniazdko = jego nazwa z aplikacji Tuya albo id) na czas druku. Dlatego:
  * gniazdko wylaczone  -> UPS-a NIE odpytuje (czyta tylko lokalny tuya-stan.json, ktory tuya\\poller.py pisze co 5 s);
  * gniazdko wlaczone   -> szuka UPS-a (serwer NUT na routerze, ups.txt: host / port), potem co 5 s: stan, historia minutowa,
                           statystyki sesji, zdarzenia;
  * gniazdko wylaczone, UPS na baterii -> po MINITEST s (pomiar spadku napiecia baterii pod obciazeniem)
                           polecenie shutdown.return: UPS usypia (0 W, bateria sie nie rozladowuje) i sam wlacza
                           wyjscia po ponownym wlaczeniu gniazdka.
    Bezpieczenstwo: usypia TYLKO gdy jednoczesnie gniazdko swiezo (LAN) wylaczone I UPS na baterii. Zanik pradu przy
    wlaczonym gniazdku = zdarzenie, nigdy usypianie. Stan gniazdka nieznany = nie usypia.
    Gniazdko wlaczone w trakcie usypiania -> shutdown.stop (zeby drukarka nie dostala cyklu wylacz/wlacz).

Pliki (w %LOCALAPPDATA%\\ws-monitor-serwer, jak dane Tuya): ups-stan.json (teraz, ocena baterii), ups-historia.json
(minuty z 30 dni pracy), ups-sesje.json (podsumowania sesji), ups-zdarzenia.json, ups.log.
Hasla NUT i gniazdko: ups.txt obok skryptu (klucz = wartosc; wzor ups.txt.przyklad; nie udostepniac).
Jedna kopia naraz: blokada UDP 127.0.0.1:7806, tamze polecenia (dla panelu WS): 'stan', 'test' (szybki test baterii),
'polecenie <instcmd>' (lista POLECENIA), 'ustaw <zmienna> <wartosc>' (lista USTAWIENIA, sprawdzane z LIST RW/ENUM/RANGE),
'wycisz_usypianie 0|1' (alarm wyciszany przy zamierzonym usypianiu; ups-ustawienia.json), 'stop'.
12.12 (uzytkownik): na panelu temperatura baterii, wyjscie (A, V, Hz), przyczyna przejscia na baterie, czas pracy na
baterii, czulosc, alarm, prog niskiej baterii, wszystkie polecenia; BEZ powiadomien i wstrzymywania druku.
"""
import json, os, queue, socket, statistics, sys, threading, time, traceback
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import parse_qs, urlparse

DIR = os.path.dirname(os.path.abspath(__file__))
DANE = os.environ.get('UPS_DANE') or os.path.join(os.environ.get('LOCALAPPDATA', DIR), 'ws-monitor-serwer')
TUYA_STAN = os.environ.get('UPS_TUYA_STAN') or os.path.join(DANE, 'tuya-stan.json')
SEKRETY = os.environ.get('UPS_SEKRETY') or os.path.join(DIR, 'ups.txt')
PORT = int(os.environ.get('UPS_PORT', '7806'))
PORT_WWW = int(os.environ.get('UPS_PORT_WWW', '7807'))   # strona UPS (ups_web.js) + API dla strony panelu WS

PLIK_STAN, PLIK_HIST, PLIK_SESJE, PLIK_ZDARZ, PLIK_LOG, PLIK_OPCJE = (
    'ups-stan.json', 'ups-historia.json', 'ups-sesje.json', 'ups-zdarzenia.json', 'ups.log', 'ups-ustawienia.json')
# polecenia dla panelu (instcmd usbhid-ups APC; wykonywane tylko gdy UPS je zglasza w LIST CMD)
POLECENIA = {
    'test.battery.start.quick': 'szybki test baterii', 'test.battery.start.deep': 'głęboki test baterii (kalibracja czasu pracy)',
    'test.battery.stop': 'przerwij test baterii', 'test.panel.start': 'test diod i brzęczyka', 'test.panel.stop': 'koniec testu panelu',
    'beeper.enable': 'alarm włączony', 'beeper.disable': 'alarm wyłączony', 'beeper.mute': 'wycisz bieżący alarm',
    'beeper.on': 'alarm włączony', 'beeper.off': 'alarm wyłączony',
    'load.off': 'wyłącz wyjście (drukarka bez prądu)', 'load.on': 'włącz wyjście', 'load.off.delay': 'wyłącz wyjście z opóźnieniem',
    'load.on.delay': 'włącz wyjście z opóźnieniem', 'shutdown.reboot': 'restart wyjścia (drukarka wył./wł.)',
    'shutdown.return': 'uśpij (wstanie sam po powrocie zasilania)', 'shutdown.stayoff': 'wyłącz na stałe (włączenie tylko guzikiem)',
    'shutdown.stop': 'odwołaj wyłączenie / uśpienie'}
TYLKO_NA_SIECI = {'test.battery.start.quick', 'test.battery.start.deep', 'test.panel.start'}
# ustawienia zmieniane z panelu (SET VAR; czy UPS pozwala - LIST RW, dozwolone - LIST ENUM / LIST RANGE)
USTAWIENIA = {'input.sensitivity': 'czułość na zakłócenia sieci', 'battery.runtime.low': 'niska bateria: zostało sekund pracy',
              'battery.charge.low': 'niska bateria: poziom %', 'battery.charge.warning': 'ostrzeżenie: poziom %',
              'ups.delay.shutdown': 'opóźnienie wyłączenia (s)', 'ups.delay.start': 'opóźnienie włączenia wyjścia (s)'}
PO_ZANIKU = {'last': 'ostatni stan', 'power_on': 'zawsze włączone', 'power_off': 'zawsze wyłączone'}
# Gniazdka przez siec lokalna podaja starsze nazwy (12.12: gniazdko UPS-a = memory, chmura te sama wartosc = last)
PO_ZANIKU_LAN = {'memory': 'last', 'on': 'power_on', 'off': 'power_off'}
SLOWNIK_CZULOSCI = {'high': 'wysoka', 'medium': 'średnia', 'normal': 'średnia', 'low': 'niska'}
# Gniazdko Tuya, ktore wlacza UPS-a: ups.txt "gniazdko = <nazwa z aplikacji Tuya albo id>" (ustawiane w Monitor);
# NAZWA_GNIAZDKA = jego nazwa, jak ja podaje tuya-stan.json (do komunikatow i na strone).
GNIAZDKO = 'UPS'
NAZWA_GNIAZDKA = 'UPS'
HIST_DNI, MAX_SESJI, MAX_ZDARZEN = 30, 500, 1000
NARZUT_W = 40.0      # przyblizony pobor samego falownika z baterii (do porownan trendu, nie do wartosci bezwzglednych)

FLAGI = {'OL': 'na sieci', 'OB': 'na baterii', 'LB': 'niski poziom baterii', 'RB': 'wymień baterię',
         'CHRG': 'ładuje', 'DISCHRG': 'rozładowuje', 'TRIM': 'obniża napięcie sieci', 'BOOST': 'podnosi napięcie sieci',
         'OVER': 'przeciążenie', 'CAL': 'kalibracja', 'OFF': 'wyjście wyłączone', 'BYPASS': 'obejście', 'FSD': 'wymuszone wyłączenie'}
OPIS_STANU = {'wylaczony': 'wyłączony', 'start': 'szukam UPS-a', 'praca': 'pracuje',
              'usypianie': 'gniazdko wyłączone - usypiam UPS', 'usypia': 'UPS zasypia'}


class Czasy:
    """Sekundy. Testy podstawiaja krotsze."""
    takt = 1.0             # petla glowna
    gniazdko = 5.0         # odczyt tuya-stan.json (plik lokalny; 12.12 16:1x uzytkownik: zostaje co 5 s)
    praca = 5.0            # odpytywanie UPS-a - tylko gdy gniazdko wlaczone
    szybko = 5.0           # odpytywanie po wlaczeniu gniazdka (szukanie UPS-a) i przy usypianiu (12.12: bylo 1 s, uzytkownik: 5 s)
    start_limit = 180.0    # po wlaczeniu gniazdka UPS powinien odpowiedziec
    start_ponow = 30.0     # potem pytaj rzadziej
    niepelny = 2.0         # sterownik tuz po starcie podaje czesc zmiennych - zapytaj ponownie po tylu s (do 5 razy)
    brak_lacznosci = 30.0  # w pracy: tyle bez danych = UPS zniknal
    minitest = 0.0         # tyle UPS chodzi na baterii po wylaczeniu gniazdka, zanim go uspie (12.12 uzytkownik: "ma jak
                           # najszybciej gasnac" - bylo 30 s pomiaru spadku napiecia do oceny baterii)
    minitest_ocena = 10.0  # pomiar spadku napiecia liczy sie do oceny tylko po co najmniej tylu s na baterii
    na_sieci_limit = 60.0  # gniazdko wylaczone, a UPS dalej na sieci -> alarm (nie usypia)
    usypia_limit = 120.0   # po poleceniu uspienia UPS powinien zniknac
    ponow_uspienie = 60.0  # odstep ponownej proby polecenia uspienia
    swiezosc = 30.0        # odczyt gniazdka starszy = stan nieznany
    zapis = 30.0           # bicie serca ups-stan.json, gdy UPS wylaczony
    max_krok = 30.0        # dluzsza przerwa miedzy probkami nie liczy sie do energii
    wznow = 600.0          # sesja z ups-stan.json mlodsza niz tyle jest wznawiana po restarcie skryptu
    autotest = 90.0        # bateria tyle od startu UPS-a = autotest po wlaczeniu (Smart-UPS robi go sam), nie zanik
    autotest_max = 60.0    # "autotest" na baterii dluzej niz tyle = jednak zanik
    zanik_potw = 8.0       # na baterii przy (jeszcze) wlaczonym gniazdku: tyle czekaj na stan gniazdka, zanim to zanik
                           # (12.12: gniazdko wyl. -> UPS od razu na baterii, a odczyt gniazdek co 5 s - falszywy zanik)
    test_okno = 120.0      # bateria tyle po poleceniu testu z panelu = ten test
    test_start = 15.0      # tyle po poleceniu testu UPS moze jeszcze byc na sieci (12.12: na baterii po 5 s)


# ------------------------------------------------------------------ narzedzia

def log(tekst):
    linia = time.strftime('%Y-%m-%d %H:%M:%S ') + tekst
    p = os.path.join(DANE, PLIK_LOG)
    try:
        if os.path.exists(p) and os.path.getsize(p) > 1_000_000:
            os.replace(p, p + '.old')
        with open(p, 'a', encoding='utf-8') as f:
            f.write(linia + '\n')
    except OSError:
        pass
    if sys.stdout is not None:   # pythonw: brak konsoli
        try:
            print(linia, flush=True)
        except (OSError, ValueError):
            pass


def czytaj_json(nazwa, domyslnie):
    try:
        with open(os.path.join(DANE, nazwa), encoding='utf-8') as f:
            return json.load(f)
    except (OSError, ValueError):
        return domyslnie


def zapisz_json(nazwa, obj):
    p = os.path.join(DANE, nazwa)
    tmp = p + '.tmp'
    tekst = json.dumps(obj, ensure_ascii=False, separators=(',', ':'))
    with open(tmp, 'w', encoding='utf-8') as f:
        f.write(tekst)
    for _ in range(40):   # czytelnik (serwer) moze miec plik otwarty bez FILE_SHARE_DELETE
        try:
            os.replace(tmp, p)
            return
        except PermissionError:
            time.sleep(0.05)
    with open(p, 'w', encoding='utf-8') as f:
        f.write(tekst)
    try:
        os.remove(tmp)
    except OSError:
        pass


def wczytaj_sekrety(plik=None):
    s = {}
    with open(plik or SEKRETY, encoding='utf-8-sig') as f:
        for linia in f:
            linia = linia.strip()
            if linia and not linia.startswith('#') and '=' in linia:
                k, v = linia.split('=', 1)
                s[k.strip()] = v.strip()
    return s


def liczba(v, k):
    try:
        return float(v[k])
    except (KeyError, ValueError, TypeError):
        return None


def procent_z_napiecia(vb, nominal=None):
    """13.12 (decyzja uzytkownika): 12,6 V lub wiecej na akumulator 12 V = 100 %, ponizej rowno w dol do 0 % przy 10,5 V
    (koniec rozladowania pod obciazeniem). Na sieci ladowarka trzyma 13,5-13,85 V/akumulator -> 100 %.
    Szacunek samego UPS-a (battery.charge, po kazdym uspieniu liczy od ~70 %) zostaje jako ladunek_ups."""
    if vb is None:
        return None
    n = max(1, round((nominal or 24.0) / 12.0))   # SUA1500I: 24 V = 2 akumulatory 12 V
    return int(round(max(0.0, min(1.0, (vb / n - 10.5) / (12.6 - 10.5))) * 100))


def mediana(lista):
    lista = [x for x in lista if x is not None]
    return statistics.median(lista) if lista else None


def czas_slownie(s):
    s = int(round(s or 0))
    if s < 90:
        return f'{s} s'
    if s < 5400:
        return f'{round(s / 60)} min'
    return f'{s // 3600} h {round((s % 3600) / 60)} min'


# ------------------------------------------------------------------ klient NUT

class NutBlad(Exception):
    def __init__(self, kod):
        super().__init__(kod)
        self.kod = kod


def _rozbij(linia):
    """'VAR ups nazwa "wartosc \\" z cudzyslowem"' -> lista slow (protokol NUT)."""
    out, i, n = [], 0, len(linia)
    while i < n:
        if linia[i] == ' ':
            i += 1
        elif linia[i] == '"':
            i += 1
            b = []
            while i < n and linia[i] != '"':
                if linia[i] == '\\' and i + 1 < n:
                    i += 1
                b.append(linia[i])
                i += 1
            i += 1
            out.append(''.join(b))
        else:
            j = linia.find(' ', i)
            j = n if j < 0 else j
            out.append(linia[i:j])
            i = j
    return out


class Nut:
    def __init__(self, host, port, ups, timeout=5.0):
        self.host, self.port, self.ups, self.timeout = host, int(port), ups, timeout
        self.sock, self.buf = None, b''

    def zamknij(self):
        if self.sock is not None:
            try:
                self.sock.sendall(b'LOGOUT\n')
            except OSError:
                pass
            try:
                self.sock.close()
            except OSError:
                pass
        self.sock, self.buf = None, b''

    def _linia(self):
        while b'\n' not in self.buf:
            d = self.sock.recv(4096)
            if not d:
                raise ConnectionError('serwer NUT zamknął połączenie')
            self.buf += d
        linia, self.buf = self.buf.split(b'\n', 1)
        return linia.decode('utf-8', 'replace').rstrip('\r')

    def _wyslij(self, tekst):
        if self.sock is None:
            self.sock = socket.create_connection((self.host, self.port), timeout=self.timeout)
        self.sock.sendall((tekst + '\n').encode('utf-8'))

    def jedna(self, tekst):
        try:
            self._wyslij(tekst)
            linia = self._linia()
        except (OSError, ConnectionError):
            self.zamknij()
            raise
        if linia.startswith('ERR '):
            raise NutBlad(linia[4:].split()[0])
        return linia

    def lista(self, tekst):
        try:
            self._wyslij(tekst)
            linia = self._linia()
            if linia.startswith('ERR '):
                raise NutBlad(linia[4:].split()[0])
            if not linia.startswith('BEGIN LIST'):
                raise ConnectionError('nieoczekiwana odpowiedź: ' + linia[:60])
            wiersze = []
            while True:
                linia = self._linia()
                if linia.startswith('END LIST'):
                    return wiersze
                wiersze.append(_rozbij(linia))
        except (OSError, ConnectionError):
            self.zamknij()
            raise

    def zmienne(self):
        return {w[2]: w[3] for w in self.lista(f'LIST VAR {self.ups}') if len(w) >= 4 and w[0] == 'VAR'}

    def polecenia(self):
        return [w[2] for w in self.lista(f'LIST CMD {self.ups}') if len(w) >= 3 and w[0] == 'CMD']

    def rw(self):
        return {w[2]: w[3] for w in self.lista(f'LIST RW {self.ups}') if len(w) >= 4 and w[0] == 'RW'}

    def enum(self, var):
        return [w[3] for w in self.lista(f'LIST ENUM {self.ups} {var}') if len(w) >= 4 and w[0] == 'ENUM']

    def zakres(self, var):
        r = [(w[3], w[4]) for w in self.lista(f'LIST RANGE {self.ups} {var}') if len(w) >= 5 and w[0] == 'RANGE']
        try:
            return [float(r[0][0]), float(r[0][1])] if r else None
        except ValueError:
            return None


def _admin(sek, linia, timeout=5.0):
    """Osobne polaczenie z loginem admina; zwraca odpowiedz ('OK...') albo rzuca NutBlad / OSError."""
    n = Nut(sek['host'], sek.get('port', 3493), sek['ups'], timeout)
    try:
        n.jedna(f"USERNAME {sek['admin_login']}")
        n.jedna(f"PASSWORD {sek['admin_haslo']}")
        return n.jedna(linia)
    finally:
        n.zamknij()


def polecenie_admin(sek, cmd, timeout=5.0):
    return _admin(sek, f"INSTCMD {sek['ups']} {cmd}", timeout)


def ustaw_admin(sek, zmienna, wartosc, timeout=5.0):
    w = str(wartosc).replace('\\', '\\\\').replace('"', '\\"')
    return _admin(sek, f'SET VAR {sek["ups"]} {zmienna} "{w}"', timeout)


# ------------------------------------------------------------------ gniazdko Tuya (plik lokalny)

def czytaj_gniazdko(T, teraz=None):
    teraz = teraz or time.time()
    try:
        mt = os.path.getmtime(TUYA_STAN)
        with open(TUYA_STAN, encoding='utf-8') as f:
            j = json.load(f)
    except (OSError, ValueError) as e:
        return {'stan': 'nieznany', 'powod': f'brak stanu gniazdek ({e.__class__.__name__})', 'w': None}
    t = j.get('t') if isinstance(j.get('t'), (int, float)) else mt
    if teraz - t > T.swiezosc:
        return {'stan': 'nieznany', 'powod': f'odczyt gniazdek sprzed {czas_slownie(teraz - t)}', 'w': None}
    plugs = j.get('plugs') or []
    global NAZWA_GNIAZDKA
    p = next((x for x in plugs if x.get('id') == GNIAZDKO), None) or \
        next((x for x in plugs if x.get('name') == GNIAZDKO), None)
    if p is None:
        return {'stan': 'nieznany', 'powod': f'brak gniazdka „{GNIAZDKO}” w stanie Tuya (ups.txt: gniazdko)', 'w': None}
    NAZWA_GNIAZDKA = p.get('name') or GNIAZDKO
    if not p.get('online', False):
        return {'stan': 'nieznany', 'powod': 'gniazdko offline', 'w': None}
    if (p.get('age') or 0) > T.swiezosc:
        return {'stan': 'nieznany', 'powod': f"odczyt gniazdka sprzed {czas_slownie(p.get('age'))} ({p.get('src')})", 'w': None}
    pz = p.get('relay_status')
    return {'stan': 'wl' if p.get('on') else 'wyl', 'powod': '', 'w': p.get('w'), 'zrodlo': p.get('src'),
            'po_zaniku': PO_ZANIKU_LAN.get(pz, pz)}


# ------------------------------------------------------------------ ocena baterii

def test_slownie(t):
    """ups.test.result po polsku (jak TestText na karcie WS)."""
    l = (t or '').lower()
    for k, pl in (('no test', 'nie było testu'), ('progress', 'w toku'), ('passed', 'zaliczony'), ('warning', 'ostrzeżenie'),
                  ('error', 'nieudany'), ('fail', 'nieudany'), ('abort', 'przerwany'), ('scheduled', 'zaplanowany')):
        if k in l:
            return pl
    return t


def ostatni_test(zdarzenia):
    """Ostatni prawdziwy wynik testu z dziennika ({'wynik', 't'}). 12.12: SUA po kilku minutach znow podaje
    "No test initiated" (14:47 zaliczony, 14:55 juz bez wyniku), wiec wynik pamieta skrypt."""
    for e in reversed(zdarzenia or []):
        t = e.get('tekst') or ''
        if e.get('rodzaj') == 'test' and t.startswith('Test baterii: '):
            w = t[len('Test baterii: '):]
            if 'no test' not in w.lower() and 'progress' not in w.lower():
                return {'wynik': w, 't': e.get('t')}
    return None


def ocena_baterii(sesje, flagi_teraz=(), test_teraz=None, bateria_data=None, teraz=None):
    """'dobra' / 'do obserwacji' / 'do wymiany' / 'za mało danych' + punkty 1-10 + powody. Wnioski z trendow wymagaja kilku sesji.
    Punkty (12.12, uzytkownik: "daj skale od 1/10"): od 10 odejmowane za zuzycie, a twarde sygnaly (RB, nieudany test)
    obcinaja; slowo wynika z punktow: 7-10 dobra, 4-6 do obserwacji, 1-3 do wymiany."""
    teraz = teraz or time.time()
    poziom, dane, powody = 0, False, []
    pkt, sufit = 10.0, 10
    minus = lambda d: f' (−{d:.1f} pkt)'.replace('.', ',') if d >= 0.05 else ''
    if 'RB' in flagi_teraz:
        poziom = 2
        sufit = min(sufit, 2)
        powody.append('UPS zgłasza „wymień baterię” (RB)')
    # "No test initiated" (UPS nie pamieta wyniku, np. po uspieniu) nie zaslania starszego testu
    wyn = lambda t: t if t and 'no test' not in t.lower() and 'progress' not in t.lower() else None
    test = wyn(test_teraz) or next((wyn(s.get('test_wynik')) for s in reversed(sesje) if wyn(s.get('test_wynik'))), None)
    if test and 'no test' not in test.lower():
        dane = True
        tl = test.lower()
        if 'error' in tl or 'fail' in tl:
            poziom = 2
            sufit = min(sufit, 2)
            powody.append(f'test baterii UPS-a: {test_slownie(test)}')
        elif 'warning' in tl:
            poziom = max(poziom, 1)
            sufit = min(sufit, 5)
            powody.append(f'test baterii UPS-a: {test_slownie(test)}')
        else:
            powody.append(f'test baterii UPS-a: {test_slownie(test)}')
    # spadek napiecia przy przejsciu na baterie (opor wewnetrzny rosnie ze zuzyciem)
    # tylko pomiary po co najmniej Czasy.minitest_ocena s na baterii (od 12.12 usypianie od razu - krotki pomiar nic nie mowi)
    mt = [s['minitest'] for s in sesje if (s.get('minitest') or {}).get('dv') is not None and s['minitest'].get('w') is not None
          and (s['minitest'].get('s') is None or s['minitest']['s'] >= Czasy.minitest_ocena)]
    r = [m['dv'] / (m['w'] + NARZUT_W) * 100 for m in mt]   # V na 100 W - tylko do porownan
    if len(r) >= 4:
        dane = True
        baza, ost = mediana(r[:3]), mediana(r[-3:])
        if baza and baza > 0:
            zmiana = (ost - baza) / baza * 100
            if zmiana > 100:
                poziom = max(poziom, 2)
            elif zmiana > 40:
                poziom = max(poziom, 1)
            d = max(0.0, zmiana - 20) / 20   # -1 pkt za kazde 20% wzrostu ponad 20%
            pkt -= d
            powody.append(f'spadek napięcia przy przejściu na baterię: {zmiana:+.0f}% względem pierwszych pomiarów{minus(d)}')
    # szacowany czas pracy przy pelnej baterii (znormalizowany obciazeniem)
    rt = [s['runtime_pelny'] for s in sesje if s.get('runtime_pelny')]
    e = [rs * (w + NARZUT_W) for w, rs in rt if rs and w is not None]
    if len(e) >= 4:
        dane = True
        baza, ost = mediana(e[:3]), mediana(e[-3:])
        if baza:
            proc = ost / baza * 100
            if proc < 50:
                poziom = max(poziom, 2)
            elif proc < 75:
                poziom = max(poziom, 1)
            d = max(0.0, 100 - proc) / 10   # -1 pkt za kazde 10% straty
            pkt -= d
            powody.append(f'czas pracy na baterii (szacunek UPS-a): {proc:.0f}% stanu z pierwszych sesji{minus(d)}')
    sd = [s['samorozladowanie_proc_mies'] for s in sesje if s.get('samorozladowanie_proc_mies') is not None]
    if sd:
        ost = mediana(sd[-3:])
        if ost is not None and ost > 15:
            poziom = max(poziom, 1)
            pkt -= 1
            powody.append(f'bateria traci ok. {ost:.0f}% na miesiąc przerwy (norma dla ołowiowej: do kilku %){minus(1)}')
    if bateria_data:
        try:
            lata = (teraz - time.mktime(time.strptime(bateria_data[:10], '%Y/%m/%d'))) / (365.25 * 86400)
            if 0 < lata < 40:
                # data ustawiana recznie przy wymianie (12.12.2026 wpisana 2025/01/01 - nowe baterie z poczatku 2025);
                # olowiowe zwykle wytrzymuja 3-5 lat: starsze niz 5 lat = ostrzezenie
                if lata > 5:
                    poziom = max(poziom, 1)
                d = max(0.0, lata - 1)   # olowiowa 3-5 lat: -1 pkt za kazdy rok po pierwszym
                pkt -= d
                powody.append(f'baterie od {bateria_data} wg UPS-a ({lata:.1f} roku){minus(d)}')
        except (ValueError, OverflowError):
            pass
    if not dane and poziom == 0:
        return {'ocena': 'za mało danych', 'powody': powody or ['potrzeba kilku sesji druku']}
    pkt = int(max(1, min(sufit, round(pkt))))
    poziom = max(poziom, 0 if pkt >= 7 else 1 if pkt >= 4 else 2)
    pkt = min(pkt, (10, 6, 3)[poziom])   # slowo i liczba sie zgadzaja
    return {'ocena': ('dobra', 'do obserwacji', 'do wymiany')[poziom], 'punkty': pkt, 'powody': powody}


# ------------------------------------------------------------------ monitor

class Monitor:
    def __init__(self, T=Czasy, sek=None):
        self.T = T
        self.sek = sek or wczytaj_sekrety()
        global GNIAZDKO, NAZWA_GNIAZDKA
        if self.sek.get('gniazdko'):
            GNIAZDKO = NAZWA_GNIAZDKA = self.sek['gniazdko']
        self.nut = Nut(self.sek['host'], self.sek.get('port', 3493), self.sek['ups'])
        self.stan, self.t_stan = 'wylaczony', time.time()
        self.g = {'stan': 'nieznany', 'powod': 'jeszcze nie czytane', 'w': None}
        self.sesja = None
        self.koniec = False
        self.nast_gniazdko = self.nast_ups = self.nast_zapis = 0.0
        self.info, self.cmds, self.ost, self.ost_zmienne = {}, [], None, None
        self.zdarzenia = czytaj_json(PLIK_ZDARZ, [])
        self.historia = czytaj_json(PLIK_HIST, [])
        self.sesje = czytaj_json(PLIK_SESJE, [])
        stary = czytaj_json(PLIK_STAN, {})
        self.info = stary.get('ups', {}).get('info') or {}
        self.test_ost = stary.get('test_ostatni') or ostatni_test(self.zdarzenia)   # ostatni prawdziwy wynik testu
        self.ocena = ocena_baterii(self.sesje, (), (self.test_ost or {}).get('wynik'),
                                   self.info.get('battery.date') or self.info.get('battery.mfr.date'))
        self.blad = ''
        self.meta = stary.get('meta_ustawien') or {}
        self.ostatnie_ustawienia = stary.get('ostatnie_ustawienia') or {}
        self.przejscie = stary.get('ostatnie_przejscie')   # ostatnie przejscie na baterie wg skryptu: t, powod, rodzaj
        self.po_zaniku = stary.get('gniazdko_po_zaniku')   # relay_status gniazdka: last / power_on / power_off
        self.opcje = {'wycisz_przy_usypianiu': True}
        self.opcje.update(czytaj_json(PLIK_OPCJE, {}))
        self.kolejka = queue.Queue()      # polecenia ze strony WWW (watki HTTP) -> petla glowna
        self.migawka = b'{}'              # ostatni ups-stan.json (dla strony WWW, podmieniany atomowo)
        self._reset_flag()
        self.kubel = None
        self.udp = None
        # wznowienie sesji po restarcie skryptu (np. przeladowanie przez serwer w trakcie druku)
        if stary.get('sesja') and stary.get('stan') not in (None, 'wylaczony') and time.time() - stary.get('t', 0) < T.wznow:
            self.sesja = stary['sesja']
            for k, d in (('_vin_s', 0.0), ('_vin_n', 0), ('_w_s', 0.0), ('_w_n', 0), ('_vf', []), ('_rt', [])):
                self.sesja.setdefault(k, d)
            self.stan, self.t_stan = 'start', time.time()
            self.wznowiona = True
        else:
            self.wznowiona = False

    def _reset_flag(self):
        self.flagi_poprz = set()
        self.alarm_start = self.alarm_niezn = self.alarm_na_sieci = False
        self.niepelne = 0
        self.ob_od = None
        self.mt = None
        self.ost_vbat_ol = None
        self.t_ost_probki = None
        self.ost_dane = time.time()
        self.proby_uspienia, self.nast_uspienie = 0, 0.0
        self.stop_wyslany = False
        self.po_odwolaniu = None   # kiedy nie udalo sie odwolac uspienia (gniazdko wl. w chwili gasniecia) - UPS wstaje sam
        self.test_poprz = None
        self.ostatnia_korekta = {}
        self.po_wylaczeniu = None
        self.test_od = 0.0      # kiedy z panelu zlecono test baterii
        self.test_przed = None  # wynik testu w chwili zlecenia (UPS podaje nowy dopiero po tescie)
        self.wyjscie_od = 0.0   # kiedy z panelu wylaczono/wlaczono wyjscie (po wlaczeniu Smart-UPS robi autotest)
        self.ob_rodzaj = None   # biezace przejscie na baterie: 'test' / 'zanik' / 'gniazdko' (None = na sieci)
        self.ob_czeka = None    # (t, powod): na baterii przy wlaczonym gniazdku, czeka na potwierdzenie zaniku (T.zanik_potw)

    # ---------------- zdarzenia i pliki

    def zdarzenie(self, rodzaj, tekst, **dane):
        e = {'t': int(time.time()), 'rodzaj': rodzaj, 'tekst': tekst}
        e.update(dane)
        self.zdarzenia.append(e)
        del self.zdarzenia[:-MAX_ZDARZEN]
        zapisz_json(PLIK_ZDARZ, self.zdarzenia)
        log(f'[{rodzaj}] {tekst}')

    def _sesja_do_zapisu(self, s):
        return {k: v for k, v in s.items() if not k.startswith('_')} if s else None

    def ustawienia(self):
        """Ustawienia z panelu: wartosc (ostatnia znana), czy UPS pozwala zmienic, dozwolone wartosci / zakres."""
        v = self.ost_zmienne or {}
        znane = self.ostatnie_ustawienia
        out = {}
        for k, opis in USTAWIENIA.items():
            m = self.meta.get(k, {})
            wart = v.get(k, znane.get(k))
            if wart is None and not m:
                continue   # UPS tego nie podaje
            out[k] = {'opis': opis, 'wartosc': wart, 'zapis': bool(m.get('zapis')), 'dozwolone': m.get('dozwolone'),
                      'zakres': m.get('zakres')}
        out['ups.beeper.status'] = {'opis': 'alarm dźwiękowy', 'wartosc': v.get('ups.beeper.status', znane.get('ups.beeper.status')),
                                    'zapis': False, 'dozwolone': None, 'zakres': None}
        return out

    def zapisz_stan(self):
        ost_sesja = self.sesje[-1] if self.sesje else None
        if self.ost_zmienne:
            self.ostatnie_ustawienia = {k: self.ost_zmienne[k] for k in list(USTAWIENIA) + ['ups.beeper.status'] if k in self.ost_zmienne}
        dostepne = [c for c in POLECENIA if not self.cmds or c in self.cmds]
        stan = {
            't': int(time.time()), 'stan': self.stan, 'opis': OPIS_STANU.get(self.stan, self.stan),
            'gniazdko': self.g,
            'ups': {'teraz': self.ost if self.stan != 'wylaczony' else None, 'info': self.info, 'polecenia': self.cmds,
                    'zmienne': self.ost_zmienne if self.stan != 'wylaczony' else None},
            'sesja': self._sesja_do_zapisu(self.sesja), 'ostatnia_sesja': ost_sesja,
            'wylaczony_od': ost_sesja.get('koniec') if (ost_sesja and self.stan == 'wylaczony') else None,
            'ocena': self.ocena, 'blad': self.blad, 'test_ostatni': self.test_ost,
            'liczniki': {'sesji': len(self.sesje), 'zanikow': sum(len(s.get('zaniki', [])) for s in self.sesje)},
            'ustawienia': self.ustawienia(), 'meta_ustawien': self.meta, 'opcje': self.opcje,
            'katalog': {'polecenia': {c: POLECENIA[c] for c in dostepne}, 'czulosc': SLOWNIK_CZULOSCI, 'flagi': FLAGI},
            'ostatnie_ustawienia': self.ostatnie_ustawienia,
            'ostatnie_przejscie': self.przejscie,
            'gniazdko_po_zaniku': self.po_zaniku,
        }
        zapisz_json(PLIK_STAN, stan)
        self.migawka = json.dumps(stan, ensure_ascii=False, separators=(',', ':')).encode('utf-8')

    def _zapisz_kubel(self):
        k = self.kubel
        if not k or not k['n']:
            return
        self.historia.append({
            't': k['m'] * 60, 'vin': round(k['vin_s'] / k['vin_n'], 1) if k['vin_n'] else None,
            'vmin': k['vin_min'], 'vmax': k['vin_max'], 'w': round(k['w_s'] / k['n'], 1),
            'pw': round(k['pw_s'] / k['pw_n'], 1) if k['pw_n'] else None,
            'ld': k['ld'], 'vb': k['vb'], 'rt': k['rt'], 'st': k['st'],
            'tb': k.get('tb'), 'a': k.get('a'), 'vo': k.get('vo')})
        granica = time.time() - HIST_DNI * 86400
        while self.historia and self.historia[0]['t'] < granica:
            self.historia.pop(0)
        zapisz_json(PLIK_HIST, self.historia)
        self.kubel = None

    # ---------------- sesja

    def nowa_sesja(self, teraz):
        self.sesja = {'start': int(teraz), 'ups_od': None, 'koniec': None, 'koniec_powod': '', 'czas_s': None,
                      'czas_odpowiedzi_s': None, 'ladunek_start': None, 'ladunek_min': None, 'ladunek_koniec': None,
                      'ladowanie_s': None, 'napiecie_float': None, 'vin_min': None, 'vin_max': None, 'vin_sr': None,
                      'obc_sr_w': None, 'obc_max_w': None, 'wh_wyjscie': 0.0, 'wh_wejscie': 0.0, 'zaniki': [],
                      'test_wynik': None, 'minitest': None, 'uspienie': None, 'runtime_pelny': None,
                      'przerwa_dni': None, 'samorozladowanie_proc_mies': None, 'korekty': {}, 'flagi': [],
                      'temp_min': None, 'temp_max': None, 'przyczyny': [],
                      '_vin_s': 0.0, '_vin_n': 0, '_w_s': 0.0, '_w_n': 0, '_vf': [], '_rt': []}
        self._reset_flag()

    def koniec_sesji(self, powod, teraz=None):
        teraz = teraz or time.time()
        s = self.sesja
        self._zapisz_kubel()
        if s is not None:
            s['koniec'], s['koniec_powod'] = int(teraz), powod
            s['czas_s'] = int(teraz - s['start'])
            if s['zaniki'] and s['zaniki'][-1]['do'] is None:   # zanik trwal do konca sesji
                s['zaniki'][-1]['do'] = int(teraz)
                s['zaniki'][-1]['s'] = int(teraz) - s['zaniki'][-1]['od']
            if s.get('_vin_n'):
                s['vin_sr'] = round(s['_vin_s'] / s['_vin_n'], 1)
            if s.get('_w_n'):
                s['obc_sr_w'] = round(s['_w_s'] / s['_w_n'], 1)
            s['napiecie_float'] = mediana(s.get('_vf', []))
            rt = s.get('_rt', [])
            if rt:
                s['runtime_pelny'] = [round(mediana([w for w, _ in rt]), 1), round(mediana([r for _, r in rt]))]
            s['wh_wyjscie'], s['wh_wejscie'] = round(s['wh_wyjscie'], 2), round(s['wh_wejscie'], 2)
            zapis = self._sesja_do_zapisu(s)
            if s.get('ups_od'):   # sesje bez UPS-a (gniazdko wlaczone na chwile) nie ida do statystyk
                self.sesje.append(zapis)
                del self.sesje[:-MAX_SESJI]
                zapisz_json(PLIK_SESJE, self.sesje)
            straty = s['wh_wejscie'] - s['wh_wyjscie']
            self.zdarzenie('sesja', f"Koniec sesji ({powod}): {czas_slownie(s['czas_s'])}, drukarka {s['wh_wyjscie']:.0f} Wh, "
                                    f"z gniazdka {s['wh_wejscie']:.0f} Wh (straty UPS-a {straty:.0f} Wh)", sesja=s['start'])
        self.ocena = ocena_baterii(self.sesje, self.flagi_poprz, (self.test_ost or {}).get('wynik'),
                                   self.info.get('battery.date') or self.info.get('battery.mfr.date'))
        self.sesja, self.stan, self.t_stan = None, 'wylaczony', teraz
        self.ost = self.ost_zmienne = None
        self.nut.zamknij()
        self._reset_flag()
        self.zapisz_stan()

    # ---------------- gniazdko

    def na_gniazdko(self, teraz):
        g = self.g['stan']
        if self.stan == 'wylaczony':
            if g == 'wl':
                self.nowa_sesja(teraz)
                self.stan, self.t_stan, self.nast_ups = 'start', teraz, teraz
                self.zdarzenie('gniazdko', f'Gniazdko „{NAZWA_GNIAZDKA}” włączone - szukam UPS-a')
                self.zapisz_stan()
        elif self.stan == 'start':
            if g == 'wyl':
                self.koniec_sesji('gniazdko wyłączone, zanim UPS odpowiedział', teraz)
        elif self.stan == 'praca':
            if g == 'wyl':
                if self.ob_czeka is not None:   # UPS przeszedl na baterie przez to gniazdko, nie przez zanik
                    self.ob_rodzaj = 'gniazdko'
                    self.przejscie = {'t': int(self.ob_czeka[0]), 'powod': 'gniazdko wyłączone', 'rodzaj': 'gniazdko'}
                    self.ob_czeka = None
                self.stan, self.t_stan, self.nast_ups = 'usypianie', teraz, teraz
                self.ob_od, self.mt, self.alarm_niezn, self.alarm_na_sieci = None, None, False, False
                self.zdarzenie('gniazdko', 'Gniazdko wyłączone - UPS powinien przejść na baterię; ' + (f'uśpię go po {czas_slownie(self.T.minitest)} pomiaru' if self.T.minitest else 'usypiam go od razu'))
        elif self.stan == 'usypianie':
            if g == 'wl':
                self.stan, self.t_stan = 'praca', teraz
                self.ob_od = self.mt = None
                self.zdarzenie('gniazdko', 'Gniazdko znów włączone - usypianie przerwane')
        elif self.stan == 'usypia':
            if g == 'wl' and not self.stop_wyslany:
                self.stop_wyslany = True
                try:
                    odp = polecenie_admin(self.sek, 'shutdown.stop')
                    self.zdarzenie('uspienie', f'Gniazdko włączone w trakcie zasypiania - odwołuję uśpienie ({odp})')
                except (NutBlad, OSError, ConnectionError) as e:
                    # 12.12 16:24: gniazdko wl. akurat, gdy UPS gasl - USB juz martwe, odwolac sie nie da; po shutdown.return
                    # UPS wstaje sam (cykl wyl./wl.) - czekaj na niego jak po wlaczeniu gniazdka, sesja trwa dalej
                    self.zdarzenie('blad', f'Nie udało się odwołać uśpienia ({getattr(e, "kod", e)}) - UPS może wyłączyć i włączyć wyjścia; czekam, aż odpowie')
                    self.stan, self.t_stan, self.nast_ups, self.alarm_start = 'start', teraz, teraz, False
                    self.po_odwolaniu = teraz
                    return
                self.stan, self.t_stan, self.ost_dane = 'praca', teraz, teraz

    # ---------------- UPS

    def krok_ups(self, teraz):
        self.nast_ups = teraz + (self.T.szybko if self.stan in ('start', 'usypianie') else self.T.praca)
        try:
            v = self.nut.zmienne()
            blad = None
        except NutBlad as e:
            v, blad = None, e.kod
        except (OSError, ConnectionError) as e:
            v, blad = None, f'sieć: {e.__class__.__name__}'
        if v is not None:
            self.blad = ''
            if self.stan == 'start':
                # sterownik tuz po starcie podaje czesc zmiennych - poczekaj chwile na pelny odczyt
                if not ('ups.status' in v and 'battery.charge' in v) and self.niepelne < 5:
                    self.niepelne += 1
                    self.nast_ups = teraz + self.T.niepelny
                    return
                self.niepelne = 0
                self.polaczony(v, teraz)
                self.stan, self.t_stan = 'praca', teraz
            self.ost_dane = teraz
            self.probka(v, teraz)
            if self.stan == 'usypianie':
                self.krok_usypiania(v, teraz)
            elif self.stan == 'usypia' and teraz - self.t_stan > self.T.usypia_limit and not self.alarm_na_sieci:
                self.alarm_na_sieci = True
                self.zdarzenie('blad', f'UPS nie zasnął {czas_slownie(teraz - self.t_stan)} po poleceniu - sprawdź go')
            return
        self.blad = blad
        if self.stan == 'start':
            if teraz - self.t_stan > self.T.start_limit:
                if not self.alarm_start:
                    self.alarm_start = True
                    self.zdarzenie('blad', f'UPS nie odpowiada {czas_slownie(teraz - self.t_stan)} po włączeniu gniazdka ({blad}) - szukam dalej co {czas_slownie(self.T.start_ponow)}')
                self.nast_ups = teraz + self.T.start_ponow
        elif self.stan == 'usypia':
            if teraz - self.ost_dane <= self.T.praca * 1.5:   # pierwszy brak odczytu - potwierdz nastepnym
                return
            s = self.sesja
            if s is not None:
                s['uspienie'] = f'uśpiony po {czas_slownie(teraz - self.t_stan)} od polecenia'
            self.zdarzenie('uspienie', f'UPS uśpiony ({czas_slownie(teraz - self.t_stan)} od polecenia) - 0 W; włączy się sam po włączeniu gniazdka')
            self.koniec_sesji('uśpiony', teraz)
        elif teraz - self.ost_dane > self.T.brak_lacznosci:
            if self.stan == 'usypianie' or self.g['stan'] == 'wyl':
                self.koniec_sesji('UPS wyłączył się sam (bez polecenia uśpienia)', teraz)
            elif self.po_wylaczeniu:   # wylaczony / restartowany poleceniem z panelu
                if self.po_wylaczeniu.startswith('load.off'):
                    # 12.12 12:28 SUA1500I fw 601: load.off = wyjscie wyl. po opoznieniu UPS-a (ok. 95 s), UPS w czuwaniu,
                    # USB martwe - tylko guzik
                    self.zdarzenie('ups', 'UPS wyłączył wyjście (polecenie z panelu) i przeszedł w czuwanie - drukarka bez prądu; '
                                          'włącz go guzikiem na UPS-ie')
                else:
                    self.zdarzenie('ups', 'UPS wyłączony poleceniem z panelu' + (' - włącz go guzikiem' if self.po_wylaczeniu == 'shutdown.stayoff' else ' - czekam, aż wstanie'))
                self.stan, self.t_stan, self.alarm_start = 'start', teraz, True
                self.po_wylaczeniu = None
            else:
                self.zdarzenie('blad', f'Utracono łączność z UPS-em ({blad}) - szukam dalej')
                self.stan, self.t_stan, self.alarm_start = 'start', teraz, False

    def polaczony(self, v, teraz):
        s = self.sesja
        info = {k: v[k] for k in ('device.model', 'device.mfr', 'device.serial', 'ups.firmware', 'ups.mfr.date', 'battery.date',
                                  'battery.mfr.date', 'battery.voltage.nominal', 'ups.realpower.nominal', 'input.transfer.low',
                                  'input.transfer.high', 'ups.delay.shutdown', 'ups.delay.start', 'battery.type') if k in v}
        self.info = info
        try:
            self.cmds = self.nut.polecenia()
        except (NutBlad, OSError, ConnectionError):
            self.cmds = []
        meta = self._czytaj_meta()
        if meta is not None:
            self.meta = meta
        if s is None:
            return
        if s.get('ups_od') is None:
            s['ups_od'] = int(teraz)
            s['czas_odpowiedzi_s'] = int(teraz - s['start'])
            lad = procent_z_napiecia(liczba(v, 'battery.voltage'), liczba(v, 'battery.voltage.nominal'))
            s['ladunek_start'] = lad
            s['vbat_start'] = liczba(v, 'battery.voltage')   # pierwszy odczyt po obudzeniu - blisko napiecia spoczynkowego
            pop = next((x for x in reversed(self.sesje) if x.get('ladunek_koniec') is not None and x.get('koniec')), None)
            if pop and lad is not None:
                dni = (teraz - pop['koniec']) / 86400
                s['przerwa_dni'] = round(dni, 1)
                if dni >= 1:
                    s['samorozladowanie_proc_mies'] = round(max(0.0, pop['ladunek_koniec'] - lad) / dni * 30, 1)
            self.zdarzenie('ups', f"UPS odpowiada po {czas_slownie(s['czas_odpowiedzi_s'])}: {info.get('device.model', 'UPS')}, "
                                  f"bateria {lad if lad is not None else '?'}%" +
                                  (f", przerwa {s['przerwa_dni']} dni" if s.get('przerwa_dni') is not None else ''))
        elif self.po_odwolaniu is not None:
            self.wyjscie_od = teraz   # Smart-UPS po wlaczeniu wyjsc robi autotest (ok. 11 s na baterii) - to nie zanik
            self.zdarzenie('ups', f'UPS znów odpowiada po {czas_slownie(teraz - self.po_odwolaniu)} od włączenia gniazdka '
                                  f'(zdążył zgasnąć i wstał sam), bateria {procent_z_napiecia(liczba(v, "battery.voltage"), liczba(v, "battery.voltage.nominal"))}%')
        else:
            self.zdarzenie('ups', 'Łączność z UPS-em wróciła' + (' (skrypt uruchomiony ponownie)' if self.wznowiona else ''))
        self.wznowiona = False
        self.po_odwolaniu = None

    def _czytaj_meta(self):
        """Ktore ustawienia UPS pozwala zmienic (LIST RW) i na jakie wartosci (LIST ENUM / LIST RANGE)."""
        try:
            rw = self.nut.rw()
        except (NutBlad, OSError, ConnectionError):
            return None
        meta = {}
        for k in USTAWIENIA:
            if k not in rw:
                continue
            m = {'zapis': True, 'dozwolone': None, 'zakres': None}
            try:
                m['dozwolone'] = self.nut.enum(k) or None
            except (NutBlad, OSError, ConnectionError):
                pass
            try:
                m['zakres'] = self.nut.zakres(k)
            except (NutBlad, OSError, ConnectionError):
                pass
            meta[k] = m
        return meta

    def moc(self, v):
        w = liczba(v, 'ups.realpower')
        if w is not None:
            return w
        ld = liczba(v, 'ups.load')
        nom = liczba(v, 'ups.realpower.nominal') or 980.0
        return None if ld is None else ld * nom / 100.0

    def _test_teraz(self, v, fl, teraz):
        """Wynik testu do pokazania. 12.12 14:47: SUA w trakcie testu (ok. 10 s na baterii) dalej podaje stary wynik
        ("No test initiated" = karta "nie było testu"); nowy przychodzi razem z powrotem na siec. Do tego czasu: w toku."""
        wynik = v.get('ups.test.result')
        if teraz - self.test_od < self.T.test_okno and ('OB' in fl or (teraz - self.test_od < self.T.test_start and wynik == self.test_przed)):
            return 'In progress'
        if (not wynik or 'no test' in wynik.lower()) and self.test_ost:
            return self.test_ost['wynik']   # UPS juz zapomnial - ostatni wynik wg skryptu (godzina: test_t)
        return wynik

    def probka(self, v, teraz):
        s = self.sesja
        fl = set(v.get('ups.status', '').split())
        vin, lad_ups, vb, rt = liczba(v, 'input.voltage'), liczba(v, 'battery.charge'), liczba(v, 'battery.voltage'), liczba(v, 'battery.runtime')
        lad = procent_z_napiecia(vb, liczba(v, 'battery.voltage.nominal'))   # 13.12: procent z napiecia (wyswietlany wszedzie)
        if lad is None:
            lad = lad_ups
        w = self.moc(v)
        pw = self.g.get('w') if self.g.get('stan') in ('wl', 'wyl') else None
        tb = liczba(v, 'battery.temperature')
        if tb is None:
            tb = liczba(v, 'ups.temperature')
        vo, ao = liczba(v, 'output.voltage'), liczba(v, 'output.current')
        # Smart-UPS 1500 (fw 601) przez USB nie podaje pradu wyjscia: szacunek z mocy i napiecia (oznaczony)
        ao_szac = ao is None and w is not None and vo is not None and vo > 50
        if ao_szac:
            ao = round(w / vo, 2)
        # ...ani mocy (W liczone z obciazenia x moc znamionowa 980 W), ani czestotliwosci sieci: UPS line-interactive
        # na sieci przepuszcza ja na wyjscie, wiec wtedy to czestotliwosc wyjscia (na baterii sieci nie ma - brak)
        w_szac = w is not None and liczba(v, 'ups.realpower') is None
        hz = liczba(v, 'input.frequency')
        hz_szac = hz is None and 'OL' in fl and 'OB' not in fl and liczba(v, 'output.frequency') is not None
        if hz_szac:
            hz = liczba(v, 'output.frequency')
        przyczyna = v.get('input.transfer.reason')
        self.ost_zmienne = v
        self.ost = {'t': int(teraz), 'status': ' '.join(sorted(fl)), 'flagi': {f: FLAGI.get(f, f) for f in sorted(fl)},
                    'vin': vin, 'hz': hz, 'hz_szac': hz_szac, 'w_szac': w_szac,
                    'vout': vo, 'aout': ao, 'aout_szac': ao_szac, 'hz_out': liczba(v, 'output.frequency'),
                    'ob_rodzaj': self.ob_rodzaj, 'przejscie': self.przejscie,   # uaktualniane po _flagi (bez okna bez tych pol)
                    'obc_proc': liczba(v, 'ups.load'), 'w': None if w is None else round(w, 1), 'w_gniazdko': pw,
                    'straty_w': None if (pw is None or w is None or self.g.get('stan') != 'wl') else round(pw - w, 1),
                    'ladunek': lad, 'ladunek_ups': lad_ups, 'vbat': vb, 'czas_pracy_s': rt, 'temp_bat': tb, 'temp': tb,
                    'przyczyna': przyczyna, 'czulosc': v.get('input.sensitivity'), 'alarm': v.get('ups.beeper.status'),
                    'prog_czas_s': liczba(v, 'battery.runtime.low'), 'prog_proc': liczba(v, 'battery.charge.low'),
                    'test': self._test_teraz(v, fl, teraz), 'test_t': (self.test_ost or {}).get('t'),
                    'odliczanie_s': next((x for x in (liczba(v, 'ups.timer.shutdown'), liczba(v, 'ups.timer.reboot')) if x is not None and x >= 0), None)}
        if s is not None:
            if tb is not None:
                s['temp_max'] = tb if s.get('temp_max') is None else max(s['temp_max'], tb)
                s['temp_min'] = tb if s.get('temp_min') is None else min(s['temp_min'], tb)
            if przyczyna and 'OB' in fl and przyczyna not in s.setdefault('przyczyny', []):
                s['przyczyny'].append(przyczyna)
        if s is not None:
            dt = teraz - self.t_ost_probki if self.t_ost_probki else None
            if dt is not None and 0 < dt <= self.T.max_krok:
                if w is not None:
                    s['wh_wyjscie'] += w * dt / 3600
                if pw is not None:
                    s['wh_wejscie'] += pw * dt / 3600
            if lad is not None:
                s['ladunek_koniec'] = lad
                s['ladunek_min'] = lad if s['ladunek_min'] is None else min(s['ladunek_min'], lad)
            if vin is not None and 'OB' not in fl:
                s['vin_min'] = vin if s['vin_min'] is None else min(s['vin_min'], vin)
                s['vin_max'] = vin if s['vin_max'] is None else max(s['vin_max'], vin)
                s['_vin_s'] += vin
                s['_vin_n'] += 1
            if w is not None:
                s['obc_max_w'] = round(w if s['obc_max_w'] is None else max(s['obc_max_w'], w), 1)
                s['_w_s'] += w
                s['_w_n'] += 1
            if s['ladowanie_s'] is None and s.get('ups_od') and 'OB' not in fl and 'CHRG' not in fl and (lad_ups or 0) >= 99:
                s['ladowanie_s'] = int(teraz - s['ups_od'])
            if 'OL' in fl and 'OB' not in fl and 'CHRG' not in fl and (lad_ups or 0) >= 100 and vb is not None and len(s['_vf']) < 2000:
                s['_vf'].append(vb)
            if 'OL' in fl and 'OB' not in fl and (lad_ups or 0) >= 99 and rt and w is not None and len(s['_rt']) < 2000:
                s['_rt'].append((w, rt))
            for f in fl:
                if f not in s['flagi']:
                    s['flagi'].append(f)
        if 'OL' in fl and 'OB' not in fl and vb is not None:
            self.ost_vbat_ol = vb
        self.t_ost_probki = teraz
        self._flagi(fl, v, teraz, lad, vb, w)
        self.ost['ob_rodzaj'] = self.ob_rodzaj
        self.ost['przejscie'] = self.przejscie
        self._kubel(teraz, vin, w, pw, lad, vb, rt, fl, tb, ao, vo)

    def _rodzaj_ob(self, v, teraz):
        """Dlaczego UPS przeszedl na baterie przy wlaczonym gniazdku: ('test' | 'zanik', opis).
        Smart-UPS sam robi autotest po wlaczeniu (i co 14 dni): kilka sekund na baterii przy obecnej sieci.
        Przyczyne (kod APC) i wynik testu UPS wysyla od razu; napiecie sieci NUT odswieza co ~30 s, wiec go tu nie uzywam."""
        r = (v.get('input.transfer.reason') or '').lower()
        if teraz - self.test_od < self.T.test_okno or 'progress' in (v.get('ups.test.result') or '').lower():
            return 'test', 'test baterii'
        ups_od = (self.sesja or {}).get('ups_od')
        if ups_od and teraz - ups_od < self.T.autotest:
            return 'test', 'autotest po włączeniu'
        if teraz - self.wyjscie_od < self.T.autotest:
            return 'test', 'autotest po włączeniu wyjścia'
        if 'frequency' in r:
            return 'zanik', 'zła częstotliwość sieci'
        if 'voltage' in r:
            return 'zanik', 'napięcie sieci poza zakresem'
        return 'zanik', 'zanik prądu'

    def _zanik_start(self, s, t_od, v, lad, vb, w, powod):
        przyczyna = v.get('input.transfer.reason')
        self.ob_rodzaj = 'zanik'
        if s is not None:
            s['zaniki'].append({'od': int(t_od), 'do': None, 's': None, 'ladunek_min': lad, 'vbat_min': vb, 'w': w,
                                'przyczyna': przyczyna, 'powod': powod})
        self.zdarzenie('zanik', f'Zanik prądu przy włączonym gniazdku - UPS na baterii ({lad}%, {w and round(w)} W)' +
                       (f', {powod}' if powod != 'zanik prądu' else '') +
                       (f', przyczyna wg UPS-a: {przyczyna}' if przyczyna else ''), przyczyna=przyczyna)

    def _flagi(self, fl, v, teraz, lad, vb, w):
        s, poprz = self.sesja, self.flagi_poprz
        usypiane = self.stan in ('usypianie', 'usypia')
        if 'OB' in fl and 'OB' not in poprz:
            if usypiane:
                self.ob_rodzaj = 'gniazdko'
                self.przejscie = {'t': int(teraz), 'powod': 'gniazdko wyłączone', 'rodzaj': 'gniazdko'}
            else:
                rodzaj, powod = self._rodzaj_ob(v, teraz)
                self.przejscie = {'t': int(teraz), 'powod': powod, 'rodzaj': rodzaj}
                if rodzaj == 'test':
                    self.ob_rodzaj = 'test'
                    self.zdarzenie('test', f'UPS na baterii: {powod} (sieć jest - to nie zanik)')
                else:
                    # moze to wlasnie wylaczone gniazdko, ktorego nowego stanu skrypt jeszcze nie przeczytal
                    self.g = czytaj_gniazdko(self.T, teraz)
                    self.nast_gniazdko = teraz + self.T.gniazdko
                    self.ob_czeka = (teraz, powod)
                    if self.g['stan'] == 'wyl':
                        self.na_gniazdko(teraz)   # -> usypianie (tam tez odwolanie ob_czeka)
        elif 'OB' in fl and self.ob_czeka is not None:
            if teraz - self.ob_czeka[0] >= self.T.zanik_potw:   # gniazdko dalej wlaczone (albo nieznane) = zanik od poczatku
                self.przejscie = {'t': int(self.ob_czeka[0]), 'powod': self.ob_czeka[1], 'rodzaj': 'zanik'}
                self._zanik_start(s, self.ob_czeka[0], v, lad, vb, w, self.ob_czeka[1])
                self.ob_czeka = None
        elif 'OB' in fl and self.ob_rodzaj == 'test' and self.przejscie and self.przejscie.get('powod') == 'autotest po włączeniu' \
                and teraz - self.przejscie['t'] > self.T.autotest_max:
            # autotest trwa kilkanascie sekund - tak dlugo na baterii to jednak zanik (od poczatku przejscia)
            self.przejscie = {'t': self.przejscie['t'], 'powod': 'zanik prądu', 'rodzaj': 'zanik'}
            self._zanik_start(s, self.przejscie['t'], v, lad, vb, w, 'zanik prądu')
        elif 'OB' not in fl and 'OB' in poprz:
            if self.ob_czeka is not None:   # krotki zanik, krotszy niz potwierdzenie - zapisany wstecz, zamkniety nizej
                self.przejscie = {'t': int(self.ob_czeka[0]), 'powod': self.ob_czeka[1], 'rodzaj': 'zanik'}
                self._zanik_start(s, self.ob_czeka[0], v, lad, vb, w, self.ob_czeka[1])
                self.ob_czeka = None
            if self.ob_rodzaj == 'test' and self.przejscie:
                self.zdarzenie('test', f"Koniec testu - UPS znów na sieci (po {czas_slownie(max(1, teraz - self.przejscie['t']))})")
            self.ob_rodzaj = None
        if 'OB' not in fl:
            self.ob_rodzaj = None
        if s is not None and s['zaniki'] and s['zaniki'][-1]['do'] is None:
            z = s['zaniki'][-1]
            if 'OB' in fl:
                if lad is not None:
                    z['ladunek_min'] = lad if z['ladunek_min'] is None else min(z['ladunek_min'], lad)
                if vb is not None:
                    z['vbat_min'] = vb if z['vbat_min'] is None else min(z['vbat_min'], vb)
            else:
                z['do'] = int(teraz)
                z['s'] = z['do'] - z['od']
                self.zdarzenie('zanik', f"Prąd wrócił po {czas_slownie(z['s'])} (bateria spadła do {z['ladunek_min']}%)")
        for f, tekst in (('LB', 'Niski poziom baterii (LB) - UPS niedługo się wyłączy'), ('RB', 'UPS zgłasza: wymień baterię (RB)'),
                         ('OVER', 'Przeciążenie UPS-a'), ('CAL', 'UPS kalibruje czas pracy'), ('FSD', 'Wymuszone wyłączenie (FSD)')):
            if f in fl and f not in poprz:
                self.zdarzenie('alarm' if f in ('LB', 'RB', 'OVER', 'FSD') else 'ups', tekst)
        for f, tekst in (('TRIM', 'Napięcie sieci za wysokie - UPS je obniża'), ('BOOST', 'Napięcie sieci za niskie - UPS je podnosi')):
            if f in fl and f not in poprz:
                if s is not None:
                    s['korekty'][f] = s['korekty'].get(f, 0) + 1
                if teraz - self.ostatnia_korekta.get(f, 0) > 600:
                    self.ostatnia_korekta[f] = teraz
                    self.zdarzenie('siec', f"{tekst} (wejście {v.get('input.voltage', '?')} V)")
        test = v.get('ups.test.result')
        if test and s is not None:
            nowy = False
            prawdziwy = 'no test' not in test.lower() and 'progress' not in test.lower()
            if self.test_poprz is None:   # start skryptu albo sesji: UPS moze jeszcze pamietac wynik sprzed
                if prawdziwy:
                    s['test_wynik'] = test
                    if (self.test_ost or {}).get('wynik') != test:
                        self.test_ost = {'wynik': test, 't': int(time.time())}
                    nowy = True
                elif self.test_ost and (self.test_ost.get('t') or 0) >= (s.get('start') or 0):
                    s['test_wynik'] = self.test_ost['wynik']   # 12.12 14:55: wznowiona sesja, UPS zapomnial jej test
                elif not s.get('test_wynik'):
                    s['test_wynik'] = test
            elif test != self.test_poprz and 'no test' not in test.lower():   # "No test initiated" = UPS wyczyscil wynik, nic nowego
                s['test_wynik'] = test
                self.zdarzenie('test', f'Test baterii: {test}')
                if prawdziwy:
                    self.test_ost = {'wynik': test, 't': int(time.time())}
                    nowy = True
            if nowy:   # ocena od razu, nie dopiero na koniec sesji (12.12: po tescie dalej "za malo danych")
                self.ocena = ocena_baterii(self.sesje, fl, test, self.info.get('battery.date') or self.info.get('battery.mfr.date'))
            self.test_poprz = test
        self.flagi_poprz = fl

    def _kubel(self, teraz, vin, w, pw, lad, vb, rt, fl, tb=None, ao=None, vo=None):
        m = int(teraz // 60)
        if self.kubel and self.kubel['m'] != m:
            self._zapisz_kubel()
        if not self.kubel:
            self.kubel = {'m': m, 'n': 0, 'vin_s': 0.0, 'vin_n': 0, 'vin_min': None, 'vin_max': None,
                          'w_s': 0.0, 'pw_s': 0.0, 'pw_n': 0, 'ld': None, 'vb': None, 'rt': None, 'st': '',
                          'tb': None, 'a': None, 'vo': None}
        k = self.kubel
        k['tb'] = tb if tb is not None else k['tb']
        k['a'] = ao if ao is not None else k['a']
        k['vo'] = vo if vo is not None else k['vo']
        k['n'] += 1
        if vin is not None:
            k['vin_s'] += vin
            k['vin_n'] += 1
            k['vin_min'] = vin if k['vin_min'] is None else min(k['vin_min'], vin)
            k['vin_max'] = vin if k['vin_max'] is None else max(k['vin_max'], vin)
        k['w_s'] += w or 0.0
        if pw is not None:
            k['pw_s'] += pw
            k['pw_n'] += 1
        k['ld'], k['vb'], k['rt'], k['st'] = lad, vb, rt, ' '.join(sorted(fl))

    def krok_usypiania(self, v, teraz):
        fl = set(v.get('ups.status', '').split())
        vb, w = liczba(v, 'battery.voltage'), self.moc(v)
        if 'OB' in fl:
            if self.ob_od is None:
                self.ob_od = teraz
                self.mt = {'v_przed': self.ost_vbat_ol, 'v_po': None, 'w': None, 's': 0, 'dv': None}
                if self.opcje.get('wycisz_przy_usypianiu', True) and (not self.cmds or 'beeper.mute' in self.cmds):
                    try:   # zamierzone przejscie na baterie - bez piszczenia (opcja ze strony WWW)
                        polecenie_admin(self.sek, 'beeper.mute')
                        log('alarm wyciszony (zamierzone usypianie)')
                    except (NutBlad, OSError, ConnectionError) as e:
                        log(f'nie udało się wyciszyć alarmu: {getattr(e, "kod", e.__class__.__name__)}')
            self.mt.update({'v_po': vb, 'w': None if w is None else round(w, 1), 's': round(teraz - self.ob_od)})
            if self.mt['v_przed'] is not None and vb is not None:
                self.mt['dv'] = round(self.mt['v_przed'] - vb, 2)
            if teraz - self.ob_od < self.T.minitest or teraz < self.nast_uspienie:
                return
            if self.g['stan'] != 'wyl':
                if not self.alarm_niezn:
                    self.alarm_niezn = True
                    self.zdarzenie('blad', f"UPS na baterii, ale stan gniazdka nieznany ({self.g.get('powod')}) - nie usypiam")
                return
            self.uspij(v, teraz)
        elif teraz - self.t_stan > self.T.na_sieci_limit and not self.alarm_na_sieci:
            self.alarm_na_sieci = True
            self.zdarzenie('blad', 'Gniazdko wyłączone, a UPS dalej na sieci - nie usypiam (czy UPS jest za tym gniazdkiem?)')

    def uspij(self, v, teraz):
        s = self.sesja
        if s is not None and self.mt:
            s['minitest'] = dict(self.mt)
        self.proby_uspienia += 1
        try:
            odp = polecenie_admin(self.sek, 'shutdown.return')
        except NutBlad as e:
            if s is not None:
                s['uspienie'] = f'odrzucone: {e.kod}'
            if e.kod in ('CMD-NOT-SUPPORTED', 'ACCESS-DENIED', 'INVALID-PASSWORD', 'USERNAME-REQUIRED') or self.proby_uspienia >= 3:
                self.nast_uspienie = float('inf')
                self.zdarzenie('blad', f'UPS odrzucił polecenie uśpienia ({e.kod}) - zostaje na baterii, wyłącz go przyciskiem')
            else:
                self.nast_uspienie = teraz + self.T.ponow_uspienie
                self.zdarzenie('blad', f'Polecenie uśpienia nieudane ({e.kod}) - ponowię za {czas_slownie(self.T.ponow_uspienie)}')
            return
        except (OSError, ConnectionError) as e:
            self.nast_uspienie = teraz + self.T.ponow_uspienie
            self.zdarzenie('blad', f'Polecenie uśpienia: brak łączności ({e.__class__.__name__}) - ponowię')
            return
        mt = self.mt or {}
        opis_mt = (f", spadek napięcia baterii {mt['dv']:.2f} V przy {mt.get('w')} W"
                   if mt.get('dv') is not None and (mt.get('s') or 0) >= self.T.minitest_ocena else '')
        if s is not None:
            s['uspienie'] = 'polecenie przyjęte'
        self.stan, self.t_stan = 'usypia', teraz
        self.stop_wyslany = False   # 12.12: kazde uspienie mozna odwolac (wczesniej tylko pierwsze w sesji)
        # 12.12: SUA1500I fw 601 gasl ok. 95-105 s po poleceniu - to jego rejestr HID UPS.Output.APCShutdownAfterDelay (90 s;
        # ups.delay.shutdown z NUT to co innego). 12.12 ok. 16:16 zapisany na 5 s z PC (hid_ups_opoznienie.py, odczyt „5”), ale
        # cykl 16:22 i tak 95 s - firmware tej wartosci nie uzywa; decyzja uzytkownika: zostaje ok. 1,5 min.
        self.zdarzenie('uspienie', f"Usypiam UPS ({odp}): wyłączy się za ok. 1,5 min{opis_mt}")

    # ---------------- UDP: blokada jednej kopii + polecenia

    def otworz_udp(self):
        self.udp = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        try:
            self.udp.bind(('127.0.0.1', PORT))
        except OSError:
            self.udp.close()
            self.udp = None
            return False
        self.udp.setblocking(False)
        return True

    def wykonaj(self, rodzaj, a='', b=''):
        """Polecenie / ustawienie z panelu WS albo strony WWW (zawsze w petli glownej). Zwraca (ok, tekst)."""
        if rodzaj == 'opcja':
            if a != 'wycisz_przy_usypianiu' or b not in ('0', '1'):
                return False, 'nieznana opcja'
            self.opcje[a] = b == '1'
            zapisz_json(PLIK_OPCJE, self.opcje)
            self.zdarzenie('ustawienie', 'Wyciszanie alarmu przy usypianiu przez gniazdko: ' + ('włączone' if b == '1' else 'wyłączone'))
            self.zapisz_stan()
            return True, 'zapisane'
        if self.stan not in ('praca', 'usypianie', 'usypia'):
            return False, f'UPS jest wyłączony - polecenia i ustawienia działają, gdy gniazdko „{NAZWA_GNIAZDKA}” jest włączone i UPS pracuje'
        teraz = time.time()
        if rodzaj == 'polecenie':
            if a not in POLECENIA:
                return False, 'nieznane polecenie'
            if self.cmds and a not in self.cmds:
                return False, 'UPS nie obsługuje tego polecenia'
            if a in TYLKO_NA_SIECI and 'OB' in self.flagi_poprz:
                return False, 'UPS jest na baterii - to tylko przy zasilaniu z sieci'
            if a == 'shutdown.return' and self.stan == 'usypianie':
                if 'OB' not in self.flagi_poprz or self.g['stan'] != 'wyl':
                    return False, 'uśpić teraz można dopiero, gdy UPS po wyłączeniu gniazdka jest na baterii'
                self.zdarzenie('polecenie', 'Z panelu: uśpij teraz (bez czekania na koniec pomiaru)')
                self.uspij(self.ost_zmienne or {}, teraz)
                return (True, 'usypiam') if self.stan == 'usypia' else (False, (self.sesja or {}).get('uspienie') or 'nie udało się')
            try:
                odp = polecenie_admin(self.sek, a)
            except NutBlad as e:
                return False, f'UPS odrzucił polecenie ({e.kod})'
            except (OSError, ConnectionError) as e:
                return False, f'brak łączności z serwerem NUT ({e.__class__.__name__})'
            if a in ('shutdown.return', 'shutdown.stayoff', 'shutdown.reboot', 'load.off', 'load.off.delay'):
                self.po_wylaczeniu = a
            if a in ('shutdown.stop', 'load.on'):   # odwolane / wyjscie znow wlaczone
                self.po_wylaczeniu = None
            if a.startswith('test.battery.start'):
                self.test_od = teraz   # przejscie na baterie zaraz po tym = ten test, nie zanik
                self.test_przed = self.test_poprz
            if a.startswith(('load.', 'shutdown.reboot')):
                # 12.12 12:24: wyjscie wyl./wl. z panelu -> Smart-UPS po wlaczeniu wyjscia robi autotest (11 s na baterii);
                # skrypt zapisal to jako zanik pradu
                self.wyjscie_od = teraz
            self.zdarzenie('polecenie', f'Z panelu: {POLECENIA[a]} ({odp})', polecenie=a)
            self.nast_ups = 0.0
            return True, POLECENIA[a]
        if rodzaj == 'ustaw':
            if a not in USTAWIENIA:
                return False, 'nieznane ustawienie'
            m = self.meta.get(a)
            if self.meta and not m:
                return False, 'UPS nie pozwala zmienić tego ustawienia'
            b = str(b).strip()
            if m and m.get('dozwolone') and b not in m['dozwolone']:
                return False, 'dozwolone: ' + ', '.join(m['dozwolone'])
            if m and m.get('zakres'):
                try:
                    x = float(b.replace(',', '.'))
                except ValueError:
                    return False, 'to musi być liczba'
                lo, hi = m['zakres']
                if not lo <= x <= hi:
                    return False, f'dozwolony zakres {lo:g}-{hi:g}'
            try:
                odp = ustaw_admin(self.sek, a, b)
            except NutBlad as e:
                return False, f'UPS odrzucił zmianę ({e.kod})'
            except (OSError, ConnectionError) as e:
                return False, f'brak łączności z serwerem NUT ({e.__class__.__name__})'
            pokaz = SLOWNIK_CZULOSCI.get(b, b) if a == 'input.sensitivity' else b
            self.zdarzenie('ustawienie', f'Z panelu: {USTAWIENIA[a]} = {pokaz} ({odp})', zmienna=a, wartosc=b)
            self.nast_ups = 0.0
            return True, 'zmienione'
        return False, 'nieznany rodzaj polecenia'

    def obsluz_kolejke(self):
        while True:
            try:
                zad = self.kolejka.get_nowait()
            except queue.Empty:
                return
            try:
                zad['wynik'] = self.wykonaj(*zad['args'])
            except Exception as e:   # strona dostaje opis zamiast wiszacego zapytania
                zad['wynik'] = (False, f'błąd skryptu: {e.__class__.__name__}')
                log('BLAD polecenia ' + traceback.format_exc().replace('\n', ' | '))
            zad['gotowe'].set()

    def obsluz_udp(self):
        if self.udp is None:
            return
        while True:
            try:
                dane, skad = self.udp.recvfrom(2048)
            except (BlockingIOError, OSError):
                return
            slowa = dane.decode('utf-8', 'replace').strip().split(None, 2)
            cmd = slowa[0] if slowa else ''
            if cmd in ('stop', 'przeladuj'):
                odp = 'ok'
                self.koniec = True
            elif cmd == 'stan':
                odp = json.dumps({'stan': self.stan, 'gniazdko': self.g.get('stan'), 'ladunek': (self.ost or {}).get('ladunek')}, ensure_ascii=False)
            else:
                if cmd == 'test':
                    args = ('polecenie', 'test.battery.start.quick')
                elif cmd == 'polecenie' and len(slowa) >= 2:
                    args = ('polecenie', slowa[1])
                elif cmd == 'ustaw' and len(slowa) == 3:
                    args = ('ustaw', slowa[1], slowa[2])
                elif cmd == 'wycisz_usypianie' and len(slowa) == 2:
                    args = ('opcja', 'wycisz_przy_usypianiu', slowa[1])
                else:
                    args = None
                if args is None:
                    odp = 'blad nieznane polecenie'
                else:
                    ok, tekst = self.wykonaj(*args)
                    odp = ('ok ' if ok else 'blad ') + tekst
            try:
                self.udp.sendto(odp.encode('utf-8'), skad)
            except OSError:
                pass

    def _po_zaniku(self):
        """Ustawienie gniazdka po powrocie pradu (relay_status) musi byc 'ostatni stan' (12.12, decyzja uzytkownika):
        wlaczone wraca wlaczone (druk trwa), wylaczone zostaje wylaczone (UPS spi dalej). 'Zawsze wylaczone' po zaniku
        w trakcie druku = gniazdko wyl. + UPS na baterii = skrypt uspi UPS-a i drukarka stanie; 'zawsze wlaczone' budzi
        uspionego UPS-a."""
        pz = self.g.get('po_zaniku')
        if not pz or pz == self.po_zaniku:
            return
        stare, self.po_zaniku = self.po_zaniku, pz
        if pz != 'last':
            skutek = {'power_off': 'po powrocie prądu w trakcie druku gniazdko zostanie wyłączone i skrypt uśpi UPS-a',
                      'power_on': 'po powrocie prądu gniazdko włączy się samo i obudzi uśpionego UPS-a'}.get(pz, '')
            self.zdarzenie('blad', f'Gniazdko „{NAZWA_GNIAZDKA}” po zaniku prądu: {PO_ZANIKU.get(pz, pz)} - powinno być '
                                   f'„ostatni stan”' + (f' ({skutek})' if skutek else ''))
        elif stare is not None:
            self.zdarzenie('gniazdko', f'Gniazdko „{NAZWA_GNIAZDKA}” po zaniku prądu: ostatni stan - OK')

    # ---------------- petla

    def krok(self, teraz=None):
        teraz = teraz or time.time()
        self.obsluz_udp()
        self.obsluz_kolejke()
        if teraz >= self.nast_gniazdko:
            self.g = czytaj_gniazdko(self.T, teraz)
            self.nast_gniazdko = teraz + self.T.gniazdko
            self._po_zaniku()
            self.na_gniazdko(teraz)
        if self.stan != 'wylaczony' and teraz >= self.nast_ups:
            self.krok_ups(teraz)
        if teraz >= self.nast_zapis:
            self.zapisz_stan()
            self.nast_zapis = teraz + (self.T.zapis if self.stan == 'wylaczony' else self.T.praca)

    def petla(self):
        while not self.koniec:
            try:
                self.krok()
            except Exception:   # jeden zly krok nie moze zatrzymac nadzoru
                log('BLAD ' + traceback.format_exc().replace('\n', ' | '))
                time.sleep(5)
            time.sleep(self.T.takt)
        self._zapisz_kubel()
        self.zapisz_stan()
        self.nut.zamknij()
        log('koniec pracy skryptu')


# ------------------------------------------------------------------ strona WWW i API (dla strony panelu WS i ekranu)

STRONA = '''<!doctype html><html lang=pl><head><meta charset=utf-8>
<meta name=viewport content="width=device-width, initial-scale=1"><title>UPS - Smart-UPS SUA1500I</title>
<style>body{font:15px system-ui,sans-serif;background:#111;color:#eee;margin:0;padding:20px;max-width:520px}</style>
</head><body><div id=ups></div><script src="/ups.js"></script></body></html>'''


class Www(BaseHTTPRequestHandler):
    monitor = None
    protocol_version = 'HTTP/1.1'

    def log_message(self, *a):
        pass

    def _odp(self, kod, dane, typ='application/json; charset=utf-8'):
        if isinstance(dane, (dict, list, tuple)):
            dane = json.dumps(dane, ensure_ascii=False, separators=(',', ':')).encode('utf-8')
        elif isinstance(dane, str):
            dane = dane.encode('utf-8')
        self.send_response(kod)
        self.send_header('Content-Type', typ)
        self.send_header('Content-Length', str(len(dane)))
        self.send_header('Access-Control-Allow-Origin', '*')   # strona panelu (192.168.0.234) pobiera stad dane
        self.send_header('Cache-Control', 'no-store')
        self.end_headers()
        self.wfile.write(dane)

    def do_OPTIONS(self):
        self.send_response(204)
        self.send_header('Access-Control-Allow-Origin', '*')
        self.send_header('Access-Control-Allow-Methods', 'GET, POST, OPTIONS')
        self.send_header('Access-Control-Allow-Headers', 'Content-Type')
        self.send_header('Content-Length', '0')
        self.end_headers()

    def do_GET(self):
        u = urlparse(self.path)
        q = parse_qs(u.query)
        try:
            n = max(1, min(5000, int(q.get('n', ['200'])[0])))
            od = float(q.get('od', ['0'])[0] or 0)
        except ValueError:
            return self._odp(400, {'ok': False, 'tekst': 'zły parametr'})
        if u.path in ('/', '/index.html'):
            return self._odp(200, STRONA, 'text/html; charset=utf-8')
        if u.path == '/ups.js':
            try:
                with open(os.path.join(DIR, 'ups_web.js'), encoding='utf-8') as f:
                    # the plug's name goes into the page here (it is not in the published file)
                    js = f.read().replace('"%GNIAZDKO%"', json.dumps(NAZWA_GNIAZDKA, ensure_ascii=False), 1)
                    return self._odp(200, js, 'application/javascript; charset=utf-8')
            except OSError:
                return self._odp(404, 'brak ups_web.js', 'text/plain; charset=utf-8')
        if u.path == '/api/stan':
            return self._odp(200, self.monitor.migawka)
        if u.path == '/api/historia':
            return self._odp(200, [r for r in czytaj_json(PLIK_HIST, []) if r.get('t', 0) >= od])
        if u.path == '/api/sesje':
            return self._odp(200, czytaj_json(PLIK_SESJE, [])[-n:])
        if u.path == '/api/zdarzenia':
            return self._odp(200, czytaj_json(PLIK_ZDARZ, [])[-n:])
        return self._odp(404, {'ok': False, 'tekst': 'nie ma takiej strony'})

    def do_POST(self):
        dl = int(self.headers.get('Content-Length') or 0)
        body = self.rfile.read(min(dl, 8192)).decode('utf-8', 'replace') if dl > 0 else ''
        p = {k: v[0] for k, v in parse_qs(body, keep_blank_values=True).items()}
        sciezki = {'/api/polecenie': lambda: ('polecenie', p.get('cmd', '')),
                   '/api/ustaw': lambda: ('ustaw', p.get('zmienna', ''), p.get('wartosc', '')),
                   '/api/opcja': lambda: ('opcja', p.get('klucz', ''), p.get('wartosc', ''))}
        f = sciezki.get(urlparse(self.path).path)
        if f is None:
            return self._odp(404, {'ok': False, 'tekst': 'nie ma takiego polecenia'})
        zad = {'args': f(), 'gotowe': threading.Event(), 'wynik': None}
        self.monitor.kolejka.put(zad)
        if not zad['gotowe'].wait(20):
            return self._odp(504, {'ok': False, 'tekst': 'skrypt UPS nie odpowiada'})
        ok, tekst = zad['wynik']
        return self._odp(200, {'ok': ok, 'tekst': tekst})


def uruchom_www(m, host=None, port=None):
    Www.monitor = m
    srv = ThreadingHTTPServer((host or os.environ.get('UPS_WWW_HOST', '0.0.0.0'), PORT_WWW if port is None else port), Www)
    srv.daemon_threads = True
    threading.Thread(target=srv.serve_forever, daemon=True).start()
    return srv


def main():
    os.makedirs(DANE, exist_ok=True)
    m = Monitor()
    if not m.otworz_udp():
        log('inna kopia ups.py już działa - wychodzę')
        return
    m.zapisz_stan()
    try:
        srv = uruchom_www(m)
        www = f', strona WWW na porcie {srv.server_address[1]}'
    except OSError as e:
        www = f', STRONA WWW NIEDOSTĘPNA ({e})'
    log(f"start ups.py (NUT {m.sek['host']}:{m.sek.get('port', 3493)} {m.sek['ups']}, dane {DANE}{www})" +
        (' - wznawiam sesję' if m.wznowiona else ''))
    m.petla()


if __name__ == '__main__':
    main()
