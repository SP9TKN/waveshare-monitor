# -*- coding: utf-8 -*-
"""Testy ups.py na symulatorze (czasy przyspieszone). python test_ups.py -> lista OK/BLAD, kod wyjscia 0 = wszystko OK."""
import json, os, socket, sys, tempfile, threading, time, urllib.error, urllib.parse, urllib.request

TMP = tempfile.mkdtemp(prefix='ups_test_')
os.environ.update({'UPS_DANE': TMP, 'UPS_TUYA_STAN': os.path.join(TMP, 'tuya-stan.json'),
                   'UPS_SEKRETY': os.path.join(TMP, 'ups.txt'), 'UPS_PORT': '0'})
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import ups_sym

swiat = ups_sym.Swiat()
srv, port = ups_sym.uruchom(swiat)
with open(os.environ['UPS_SEKRETY'], 'w', encoding='utf-8') as f:
    f.write(f'host = 127.0.0.1\nport = {port}\nups = sua1500\nmonitor_login = monitor\nmonitor_haslo = x\nadmin_login = admin\nadmin_haslo = tajne\ngniazdko = Gniazdko UPS\n')
import ups


class T(ups.Czasy):
    takt, gniazdko, praca = 0.02, 0.1, 0.1
    start_limit, start_ponow, brak_lacznosci, niepelny = 2.0, 0.3, 0.5, 0.05
    minitest, na_sieci_limit, usypia_limit, ponow_uspienie = 0.6, 1.0, 2.0, 0.3
    swiezosc, zapis, max_krok, wznow = 0.6, 0.3, 1.0, 5.0
    autotest, autotest_max, test_okno = 0.0, 1.5, 1.0   # autotest po wlaczeniu wlaczany tylko w swoim scenariuszu
    zanik_potw = 0.5
    szybko = 0.05
    minitest_ocena = 0.0
    test_start = 0.3


pisz = {'aktywny': True}


def pisarz():
    p = os.environ['UPS_TUYA_STAN']
    while True:
        if pisz['aktywny']:
            j = {'t': time.time(), 'plugs': [{'id': 'inne', 'name': 'Inne gniazdko', 'online': True, 'on': True, 'w': 80, 'age': 0},
                                             {'id': 'ups-test', 'name': 'Gniazdko UPS', 'online': True, 'src': 'lan',
                                              'on': swiat.gniazdko or pisz.get('wymus_wl', False),   # wymus_wl: stan gniazdka spozniony
                                              'w': (32.0 + swiat.load * 9.8) if swiat.gniazdko else 0.0, 'age': 0,
                                              'relay_status': pisz.get('po_zaniku', 'memory')}]}   # LAN: memory = last
            with open(p + '.t', 'w', encoding='utf-8') as f:
                json.dump(j, f)
            for _ in range(20):
                try:
                    os.replace(p + '.t', p)
                    break
                except PermissionError:
                    time.sleep(0.01)
        time.sleep(0.05)


threading.Thread(target=pisarz, daemon=True).start()
wyniki = []


def sprawdz(nazwa, warunek):
    wyniki.append((nazwa, bool(warunek)))
    print(('OK    ' if warunek else 'BLAD  ') + nazwa, flush=True)


def czekaj(warunek, limit=4.0):
    t0 = time.time()
    while time.time() - t0 < limit:
        if warunek():
            return True
        time.sleep(0.02)
    return False


def zdarz(m, rodzaj=None, fragment=None):
    return [e for e in m.zdarzenia if (rodzaj is None or e['rodzaj'] == rodzaj) and (fragment is None or fragment in e['tekst'])]


def polecen(nazwa):
    return sum(1 for _, c in swiat.polecenia if c == nazwa)


def start_monitora():
    m = ups.Monitor(T)
    assert m.otworz_udp()
    th = threading.Thread(target=m.petla, daemon=True)
    th.start()
    return m, th


# --- jednostkowe
w = ups._rozbij('VAR sua1500 device.serial "TEST \\"z\\" \\\\ x"')
sprawdz('parser NUT: cudzysłów i ukośnik w wartości', w == ['VAR', 'sua1500', 'device.serial', 'TEST "z" \\ x'])
_p = ups.procent_z_napiecia
sprawdz('procent z napięcia: 27,7 V (ładowarka) i 25,2 V = 100 %, 24,0 V = 71 %, 21,0 V i niżej = 0 %, brak = brak',
        (_p(27.7, 24.0), _p(25.2, 24.0), _p(24.0, 24.0), _p(21.0, 24.0), _p(19.5, 24.0), _p(None, 24.0), _p(12.0, 12.0))
        == (100, 100, 71, 0, 0, None, 71))
o = ups.ocena_baterii([])
sprawdz('ocena bez danych = za mało danych', o['ocena'] == 'za mało danych')
o = ups.ocena_baterii([], flagi_teraz={'OL', 'RB'})
sprawdz('ocena z flagą RB = do wymiany', o['ocena'] == 'do wymiany')
ses = [{'minitest': {'dv': dv, 'w': 50}, 'test_wynik': 'Done and passed'} for dv in (0.30, 0.31, 0.29, 0.30, 0.62, 0.65)]
o = ups.ocena_baterii(ses)
sprawdz('ocena: spadek napięcia ×2 = do wymiany', o['ocena'] == 'do wymiany')
ses = [{'minitest': {'dv': 0.3, 'w': 50}, 'runtime_pelny': [50, 3000], 'test_wynik': 'Done and passed'} for _ in range(5)]
o = ups.ocena_baterii(ses)
sprawdz('ocena: stabilne pomiary + test OK = dobra', o['ocena'] == 'dobra')
# 12.12 14:47: test zaliczony w trwajacej sesji, a ostatnia zamknieta sesja ma "No test initiated"
o = ups.ocena_baterii([{'test_wynik': 'No test initiated'}], test_teraz='Done and passed')
sprawdz('ocena: bieżący test zaliczony = dobra', o['ocena'] == 'dobra' and 'test baterii UPS-a: zaliczony' in o['powody'])
o = ups.ocena_baterii([{'test_wynik': 'Done and passed'}, {'test_wynik': 'No test initiated'}])
sprawdz('ocena: „No test initiated” nie zasłania starszego testu', o['ocena'] == 'dobra')
z = [{'t': 1, 'rodzaj': 'test', 'tekst': 'Test baterii: Done and passed'}, {'t': 2, 'rodzaj': 'test', 'tekst': 'UPS na baterii: test baterii'},
     {'t': 3, 'rodzaj': 'test', 'tekst': 'Test baterii: In progress'}]
sprawdz('ostatni test z dziennika: wynik i godzina (bez „w toku”)', ups.ostatni_test(z) == {'wynik': 'Done and passed', 't': 1})
# 12.12: punkty 1-10 (slowo z punktow)
_t = time.mktime(time.strptime('2026/12/12', '%Y/%m/%d'))
o = ups.ocena_baterii([], (), 'Done and passed', '2025/01/01', teraz=_t)
sprawdz('punkty: test zaliczony + bateria 1,9 roku = 9/10 dobra', o.get('punkty') == 9 and o['ocena'] == 'dobra')
o = ups.ocena_baterii([], {'OL', 'RB'}, 'Done and passed')
sprawdz('punkty: RB = najwyżej 2/10, do wymiany', o.get('punkty') <= 2 and o['ocena'] == 'do wymiany')
o = ups.ocena_baterii([], (), 'Done and warning')
sprawdz('punkty: ostrzeżenie w teście = 5/10, do obserwacji', o.get('punkty') == 5 and o['ocena'] == 'do obserwacji')
o = ups.ocena_baterii([], (), 'Done and passed', '2020/01/01', teraz=_t)
sprawdz('punkty: bateria prawie 7 lat = do obserwacji, 4/10', o.get('punkty') == 4 and o['ocena'] == 'do obserwacji')
o = ups.ocena_baterii([])
sprawdz('punkty: bez danych - bez punktów', 'punkty' not in o)
o = ups.ocena_baterii([{'test_wynik': 'Done and error'}], test_teraz='In progress')
sprawdz('ocena: test w toku nie liczy się, starszy nieudany tak', o['ocena'] == 'do wymiany')

# --- scenariusze na symulatorze
m, th = start_monitora()
time.sleep(1.5)
sprawdz('gniazdko wyłączone: zero połączeń i zapytań do UPS-a', swiat.polaczenia == 0 and swiat.zapytania == 0)
sprawdz('gniazdko wyłączone: stan „wyłączony” w ups-stan.json',
        czekaj(lambda: (ups.czytaj_json(ups.PLIK_STAN, {}) or {}).get('stan') == 'wylaczony', 1))

swiat.gniazdko = True
sprawdz('gniazdko włączone: UPS znaleziony, stan „praca”', czekaj(lambda: m.stan == 'praca'))
sprawdz('zdarzenie „UPS odpowiada”', bool(zdarz(m, 'ups', 'UPS odpowiada')))
_odp = (zdarz(m, 'ups', 'UPS odpowiada') or [{'tekst': ''}])[0]['tekst']
sprawdz('„UPS odpowiada” po pełnym odczycie (model + ładunek), mimo niepełnych pierwszych odczytów',
        'Smart-UPS 1500' in _odp and '?%' not in _odp)
if '?%' in _odp or 'Smart-UPS' not in _odp:
    print('      tekst:', _odp)
czekaj(lambda: (m.ost or {}).get('ladunek') == 100, 3)
sprawdz('ładunek z napięcia (100 %) + szacunek UPS-a osobno (ladunek_ups)', (m.ost or {}).get('ladunek') == 100 and (m.ost or {}).get('ladunek_ups') is not None)
time.sleep(0.3)
_n = len(zdarz(m, 'test'))
swiat.test = 'No test initiated'      # UPS czysci wynik testu - to nie nowe zdarzenie
time.sleep(0.5)
sprawdz('„No test initiated” nie trafia do zdarzeń', len(zdarz(m, 'test')) == _n)
swiat.test = 'Done and passed'
time.sleep(0.3)
sprawdz('ustawienie gniazdka po zaniku („ostatni stan”) w ups-stan.json, bez ostrzeżenia',
        czekaj(lambda: (ups.czytaj_json(ups.PLIK_STAN, {}) or {}).get('gniazdko_po_zaniku') == 'last', 2)
        and not zdarz(m, 'blad', 'po zaniku prądu'))
pisz['po_zaniku'] = 'off'          # LAN: off = power_off
sprawdz('gniazdko po zaniku „zawsze wyłączone” → ostrzeżenie (uśpi UPS-a w trakcie druku)',
        czekaj(lambda: bool(zdarz(m, 'blad', 'po zaniku prądu: zawsze wyłączone')), 2))
_n = len(zdarz(m, 'blad', 'po zaniku prądu'))
time.sleep(0.5)
sprawdz('… ostrzeżenie tylko raz, nie przy każdym odczycie', len(zdarz(m, 'blad', 'po zaniku prądu')) == _n)
pisz['po_zaniku'] = 'last'
sprawdz('… po poprawieniu na „ostatni stan”: wpis OK', czekaj(lambda: bool(zdarz(m, 'gniazdko', 'po zaniku prądu: ostatni stan - OK')), 2))

swiat.siec = False   # zanik pradu przy wlaczonym gniazdku
time.sleep(1.5)      # dluzej niz minitest
sprawdz('zanik prądu przy włączonym gniazdku: zdarzenie „zanik”', bool(zdarz(m, 'zanik', 'Zanik prądu')))
sprawdz('zanik prądu przy włączonym gniazdku: BRAK polecenia uśpienia', polecen('shutdown.return') == 0)
swiat.siec = True
sprawdz('powrót prądu: zdarzenie „Prąd wrócił”', czekaj(lambda: bool(zdarz(m, 'zanik', 'Prąd wrócił')), 2))
czekaj(lambda: m.ob_rodzaj is None and 'OB' not in m.flagi_poprz, 2)

# 12.12: gniazdko wyl. -> UPS od razu na baterii, a skrypt widzi jeszcze stary stan gniazdka (odczyt co 5 s)
nz = len(zdarz(m, 'zanik', 'Zanik prądu'))
pisz['wymus_wl'] = True
t_wyl = time.time()
swiat.gniazdko = False
time.sleep(0.25)            # krocej niz zanik_potw (0.5 s): UPS na baterii, plik gniazdek mowi jeszcze „wl”
pisz['wymus_wl'] = False
sprawdz('gniazdko wył., stan gniazdka spóźniony: bez fałszywego zaniku, usypianie',
        czekaj(lambda: m.stan in ('usypianie', 'usypia', 'wylaczony'), 2) and len(zdarz(m, 'zanik', 'Zanik prądu')) == nz)
sprawdz('gniazdko wyłączone: polecenie uśpienia wysłane', czekaj(lambda: polecen('shutdown.return') == 1, 4))
t_cmd = next(t for t, c in swiat.polecenia if c == 'shutdown.return')
sprawdz(f'uśpienie dopiero po mini-teście ({t_cmd - t_wyl:.2f} s >= {T.minitest} s)', t_cmd - t_wyl >= T.minitest)
sprawdz('UPS uśpiony, sesja zakończona', czekaj(lambda: m.stan == 'wylaczony' and swiat.stan == 'off', 4))
s = m.sesje[-1] if m.sesje else {}
sprawdz('sesja zapisana: energia drukarki i gniazdka > 0', s.get('wh_wyjscie', 0) > 0 and s.get('wh_wejscie', 0) > 0)
sprawdz('sesja: zanik zapisany i zamknięty', len(s.get('zaniki', [])) == 1 and s['zaniki'][0]['s'] is not None)
sprawdz('sesja: mini-test (spadek napięcia) zmierzony', (s.get('minitest') or {}).get('dv') is not None)
sprawdz('sesja: czas ładowania i napięcie spoczynkowe', s.get('ladowanie_s') is not None and s.get('napiecie_float') is not None)
sprawdz('sesja: wynik testu baterii', s.get('test_wynik') == 'Done and passed')
sprawdz('usypianie gniazdkiem: alarm wyciszony (beeper.mute, opcja domyślnie wł.)', polecen('beeper.mute') == 1)
z0 = swiat.zapytania
time.sleep(1.5)
sprawdz('po uśpieniu: zero zapytań do UPS-a', swiat.zapytania == z0)


def udp(m, tekst):
    u = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    u.settimeout(8)
    u.sendto(tekst.encode('utf-8'), m.udp.getsockname())
    try:
        return u.recvfrom(4096)[0].decode('utf-8')
    finally:
        u.close()


odp = udp(m, 'polecenie test.battery.start.quick')
sprawdz('UPS wyłączony: polecenie odrzucone bez łączenia z UPS-em', odp.startswith('blad UPS jest wyłączony') and swiat.zapytania == z0)

swiat.boot_s = 1.5
n0 = len(m.sesje)
swiat.gniazdko = True
time.sleep(0.4)
swiat.gniazdko = False
sprawdz('gniazdko wł./wył. zanim UPS wstał: sesja zamknięta', czekaj(lambda: bool(zdarz(m, 'sesja', 'zanim UPS odpowiedział')), 2))
sprawdz('krótka sesja bez UPS-a nie trafia do statystyk', len(m.sesje) == n0)
swiat.boot_s = 0.4
time.sleep(0.5)

swiat.gniazdko = True
czekaj(lambda: m.stan == 'praca')
swiat.gniazdko = False
czekaj(lambda: m.stan == 'usypianie' and 'OB' in m.flagi_poprz, 2)
time.sleep(0.2)
swiat.gniazdko = True
sprawdz('gniazdko znów włączone w trakcie mini-testu: usypianie przerwane',
        czekaj(lambda: m.stan == 'praca' and bool(zdarz(m, 'gniazdko', 'usypianie przerwane')), 2))
time.sleep(1.0)
sprawdz('… i bez polecenia uśpienia', polecen('shutdown.return') == 1)

pisz['aktywny'] = False   # poller Tuya przestaje pisac (stan gniazdka nieznany)
time.sleep(0.8)
swiat.gniazdko = False    # UPS przechodzi na baterie, ale skrypt nie wie, ze gniazdko wylaczone
time.sleep(1.5)
sprawdz('stan gniazdka nieznany + UPS na baterii: BRAK uśpienia (traktowane jak zanik)',
        polecen('shutdown.return') == 1 and m.stan in ('praca', 'start'))
pisz['aktywny'] = True
sprawdz('stan gniazdka znów znany (wyłączone): UPS uśpiony', czekaj(lambda: polecen('shutdown.return') == 2 and m.stan == 'wylaczony', 5))

swiat.gniazdko = True
czekaj(lambda: m.stan == 'praca')
T.minitest = 2.0          # dluzszy mini-test, zeby stan zdazyl stac sie nieznany w jego trakcie
swiat.gniazdko = False
czekaj(lambda: m.stan == 'usypianie', 2)
pisz['aktywny'] = False   # gniazdko bylo wylaczone, ale w trakcie mini-testu stan staje sie nieznany
sprawdz('mini-test, potem stan gniazdka nieznany: alarm i BRAK uśpienia',
        czekaj(lambda: bool(zdarz(m, 'blad', 'stan gniazdka nieznany')), 3) and polecen('shutdown.return') == 2)
pisz['aktywny'] = True
sprawdz('… po powrocie odczytów: uśpiony', czekaj(lambda: polecen('shutdown.return') == 3 and m.stan == 'wylaczony', 5))
T.minitest = 0.6

# 12.12 16:0x (uzytkownik: "ma jak najszybciej gasnac"): produkcyjnie bez mini-testu
T.minitest = 0.0
swiat.gniazdko = True
czekaj(lambda: m.stan == 'praca', 3)
_t0 = time.time()
swiat.gniazdko = False
sprawdz('bez mini-testu: polecenie uśpienia od razu po wyłączeniu gniazdka', czekaj(lambda: polecen('shutdown.return') == 4, 2))
_tc = [t for t, c in swiat.polecenia if c == 'shutdown.return'][-1]
sprawdz(f'… po {_tc - _t0:.2f} s (odczyt gniazdka + UPS-a)', _tc - _t0 < 1.0)
sprawdz('… i uśpiony', czekaj(lambda: m.stan == 'wylaczony', 4))
T.minitest = 0.6

swiat.offdelay = 1.5
swiat.gniazdko = True
czekaj(lambda: m.stan == 'praca')
swiat.gniazdko = False
czekaj(lambda: m.stan == 'usypia', 4)
swiat.gniazdko = True
sprawdz('gniazdko włączone w trakcie zasypiania: shutdown.stop wysłane', czekaj(lambda: polecen('shutdown.stop') == 1, 2))
time.sleep(2.0)
sprawdz('… UPS nie zrobił cyklu wył./wł. i dalej pracuje', swiat.stan == 'on' and m.stan == 'praca')
swiat.offdelay = 0.4

# 12.12 16:24 na zywo: gniazdko wl. akurat, gdy UPS gasl -> shutdown.stop: DRIVER-NOT-CONNECTED, UPS wstaje sam
swiat.offdelay = 30.0     # UPS „odlicza” dlugo - gasimy go recznie w chwili wlaczenia gniazdka
czekaj(lambda: m.stan == 'praca', 3)
swiat.gniazdko = False
czekaj(lambda: m.stan == 'usypia', 4)
T.praca = 1.0             # rzadsze odpytywanie: wlaczenie gniazdka zauwazone, zanim skrypt uzna UPS za uspiony
time.sleep(0.15)
_nu, _ns = len(zdarz(m, 'uspienie', 'UPS uśpiony')), len(m.sesje)
swiat.wyl_o = None
swiat.stan = 'off'        # UPS gasnie (USB martwe) ...
swiat.gniazdko = True     # ... a gniazdko wlaczone w tej samej chwili
sprawdz('gniazdko wł. w chwili gaśnięcia: odwołanie nieudane, czekam na UPS',
        czekaj(lambda: bool(zdarz(m, 'blad', 'czekam, aż odpowie')), 2))
T.praca = 0.1
sprawdz('… UPS wstał sam: wpis „UPS znów odpowiada” i praca',
        czekaj(lambda: m.stan == 'praca' and bool(zdarz(m, 'ups', 'znów odpowiada')), 4))
sprawdz('… bez „UPS uśpiony”, sesja trwa dalej', len(zdarz(m, 'uspienie', 'UPS uśpiony')) == _nu and len(m.sesje) == _ns
        and m.sesja is not None)
swiat.offdelay = 0.4

# --- odczyty i ustawienia dodane 12.12 (temperatura, wyjscie, czulosc, alarm, progi), polecenia z panelu
czekaj(lambda: (m.ost or {}).get('temp_bat') is not None, 2)
o = m.ost or {}
sprawdz('odczyt: temperatura baterii, wyjście V / Hz', o.get('temp_bat') == 22.9 and o.get('vout') == 230.4 and o.get('hz_out') == 50.0)
sprawdz('odczyt: prądu UPS nie podaje - szacunek z mocy i napięcia, oznaczony',
        o.get('aout_szac') is True and o.get('w') and abs(o.get('aout', 0) - o['w'] / o['vout']) < 0.01)
sprawdz('odczyt: moc W z obciążenia × 980 W, częstotliwość sieci = wyjścia (na sieci), oznaczone',
        o.get('w_szac') is True and abs(o.get('w', 0) - swiat.load * 9.8) < 0.2 and o.get('hz') == 50.0 and o.get('hz_szac') is True)
sprawdz('odczyt: czułość, alarm, próg niskiej baterii', o.get('czulosc') == 'medium' and o.get('alarm') == 'enabled' and o.get('prog_czas_s') == 120)
czekaj(lambda: 'input.sensitivity' in (ups.czytaj_json(ups.PLIK_STAN, {}).get('ustawienia') or {}), 2)
us = ups.czytaj_json(ups.PLIK_STAN, {}).get('ustawienia') or {}
sprawdz('ups-stan.json: czułość zapisywalna z listą wartości (LIST RW / ENUM)',
        us.get('input.sensitivity', {}).get('zapis') is True and us['input.sensitivity'].get('dozwolone') == ['high', 'medium', 'low'])
sprawdz('ups-stan.json: zakres progu % (LIST RANGE), ostrzeżenie tylko do odczytu',
        us.get('battery.charge.low', {}).get('zakres') == [5.0, 50.0] and us.get('battery.charge.warning', {}).get('zapis') is False)
kat = ups.czytaj_json(ups.PLIK_STAN, {}).get('katalog') or {}
sprawdz('ups-stan.json: katalog poleceń wg UPS-a', 'beeper.mute' in kat.get('polecenia', {}) and 'load.on.delay' not in kat.get('polecenia', {}))
odp = udp(m, 'ustaw input.sensitivity high')
sprawdz('UDP „ustaw” czułość: UPS zmieniony', odp.startswith('ok') and swiat.ust['input.sensitivity'] == 'high')
sprawdz('… zdarzenie „ustawienie”', bool(zdarz(m, 'ustawienie', 'czułość')))
sprawdz('UDP „ustaw” wartość spoza listy: odrzucone bez wysyłania', udp(m, 'ustaw input.sensitivity bardzo').startswith('blad dozwolone')
        and swiat.ust['input.sensitivity'] == 'high')
sprawdz('UDP „ustaw” poza zakresem: odrzucone', udp(m, 'ustaw battery.charge.low 70').startswith('blad dozwolony zakres') and swiat.ust['battery.charge.low'] == '10')
sprawdz('UDP „ustaw” w zakresie: UPS zmieniony', udp(m, 'ustaw battery.charge.low 20').startswith('ok') and swiat.ust['battery.charge.low'] == '20')
sprawdz('UDP „ustaw” tylko do odczytu: odrzucone', udp(m, 'ustaw battery.charge.warning 40').startswith('blad UPS nie pozwala'))
sprawdz('UDP „ustaw” nieznane ustawienie: odrzucone', udp(m, 'ustaw ups.id cokolwiek').startswith('blad nieznane ustawienie'))
sprawdz('UDP „polecenie” alarm wyłączony', udp(m, 'polecenie beeper.disable').startswith('ok') and swiat.beeper == 'disabled')
sprawdz('UDP „polecenie” spoza listy: odrzucone', udp(m, 'polecenie driver.killpower').startswith('blad nieznane polecenie'))
sprawdz('UDP „wycisz_usypianie 0”: zapisane w ups-ustawienia.json', udp(m, 'wycisz_usypianie 0').startswith('ok')
        and ups.czytaj_json(ups.PLIK_OPCJE, {}).get('wycisz_przy_usypianiu') is False)
udp(m, 'wycisz_usypianie 1')

# strona WWW / API (tylko 127.0.0.1)
srv_www = ups.uruchom_www(m, '127.0.0.1', 0)
WWW = f'http://127.0.0.1:{srv_www.server_address[1]}'


def http(path, dane=None, metoda=None):
    req = urllib.request.Request(WWW + path, data=urllib.parse.urlencode(dane).encode() if dane is not None else None, method=metoda)
    try:
        with urllib.request.urlopen(req, timeout=25) as r:
            return r.status, dict(r.headers), r.read()
    except urllib.error.HTTPError as e:
        return e.code, dict(e.headers), e.read()


kod, nag, body = http('/api/stan')
js = json.loads(body)
sprawdz('HTTP /api/stan: stan + nagłówek CORS dla strony panelu', kod == 200 and js.get('stan') == 'praca' and nag.get('Access-Control-Allow-Origin') == '*')
kod, nag, body = http('/')
sprawdz('HTTP /: strona z ups.js', kod == 200 and b'/ups.js' in body)
kod, nag, body = http('/ups.js')
sprawdz('HTTP /ups.js: skrypt strony', kod == 200 and b'ups-box' in body and 'javascript' in nag.get('Content-Type', ''))
kod, nag, body = http('/api/polecenie', {'cmd': 'beeper.enable'})
sprawdz('HTTP POST polecenie: wykonane w pętli skryptu', kod == 200 and json.loads(body).get('ok') is True and swiat.beeper == 'enabled')
kod, nag, body = http('/api/ustaw', {'zmienna': 'input.sensitivity', 'wartosc': 'zla'})
sprawdz('HTTP POST ustaw: zła wartość -> ok=false z opisem', kod == 200 and json.loads(body).get('ok') is False and 'dozwolone' in json.loads(body).get('tekst', ''))
kod, nag, body = http('/api/opcja', {'klucz': 'nieznana', 'wartosc': '1'})
sprawdz('HTTP POST opcja: nieznana -> ok=false', json.loads(body).get('ok') is False)
kod, nag, body = http('/api/historia?od=0')
sprawdz('HTTP /api/historia: minuty z nowymi polami', kod == 200 and len(json.loads(body)) >= 1 and 'tb' in json.loads(body)[-1])
kod, nag, body = http('/api/sesje?n=1')
sprawdz('HTTP /api/sesje?n=1: jedna sesja', kod == 200 and len(json.loads(body)) == 1)
kod, nag, body = http('/api/zdarzenia?n=abc')
sprawdz('HTTP zły parametr: 400', kod == 400)
kod, nag, body = http('/api/stan', metoda='OPTIONS')
sprawdz('HTTP OPTIONS (CORS): 204', kod == 204 and 'POST' in nag.get('Access-Control-Allow-Methods', ''))
sprawdz('HTTP nieznana ścieżka: 404', http('/nie-ma')[0] == 404 and http('/api/nie-ma', {})[0] == 404)
srv_www.shutdown()
srv_www.server_close()

# wylaczenie na stale z panelu: to nie "utrata lacznosci", tylko wylaczony poleceniem
swiat.offdelay = 0.2
sprawdz('UDP „polecenie shutdown.stayoff”: przyjęte', udp(m, 'polecenie shutdown.stayoff').startswith('ok'))
sprawdz('… UPS wyłączony poleceniem z panelu (nie alarm utraty łączności)',
        czekaj(lambda: bool(zdarz(m, 'ups', 'wyłączony poleceniem z panelu')), 4) and not zdarz(m, 'blad', 'Utracono łączność'))
swiat.stayoff = False   # guzik na UPS-ie
sprawdz('… po włączeniu guzikiem łączność wraca', czekaj(lambda: m.stan == 'praca', 4))
swiat.offdelay = 0.4

# --- przejscia na baterie przy wlaczonym gniazdku: autotest po wlaczeniu / test z panelu / zanik (jak prawdziwy SUA1500I)
swiat.gniazdko = False
czekaj(lambda: m.stan == 'wylaczony', 5)
T.autotest = 3.0
swiat.autotest_s = 0.6     # Smart-UPS po wlaczeniu: chwila na baterii, siec jest
nz = len(zdarz(m, 'zanik'))
swiat.gniazdko = True
sprawdz('autotest po włączeniu (chwila na baterii, sieć jest): zdarzenie „test”, nie zanik',
        czekaj(lambda: bool(zdarz(m, 'test', 'autotest po włączeniu')), 4) and len(zdarz(m, 'zanik')) == nz)
sprawdz('… w trakcie: rodzaj „test” dla panelu (złoty, nie czerwony)', czekaj(lambda: (m.ost or {}).get('ob_rodzaj') == 'test', 1)
        or bool(zdarz(m, 'test', 'Koniec testu')))
# oba warunki razem: skrypt najpierw zapisuje wpis (zapis pliku), potem zeruje ob_rodzaj (12.12: wyscig na wolniejszym 710q)
sprawdz('… koniec testu zapisany, UPS znów na sieci', czekaj(lambda: bool(zdarz(m, 'test', 'Koniec testu')) and m.ob_rodzaj is None, 3))
sprawdz('… przyczyna ostatniego przejścia w ups-stan.json',
        czekaj(lambda: (ups.czytaj_json(ups.PLIK_STAN, {}).get('ostatnie_przejscie') or {}).get('powod') == 'autotest po włączeniu', 2))
sprawdz('… sesja bez zaniku', not (m.sesja or {}).get('zaniki'))
swiat.gniazdko = False
czekaj(lambda: m.stan == 'wylaczony', 5)
swiat.autotest_s = 3.0     # "autotest" dluzszy niz autotest_max (1,5 s) = jednak zanik
nw = len(zdarz(m, 'zanik', 'Prąd wrócił'))
nzp = len(zdarz(m, 'zanik', 'Zanik prądu'))
swiat.gniazdko = True
sprawdz('na baterii po włączeniu dłużej niż autotest: jednak zanik', czekaj(lambda: len(zdarz(m, 'zanik', 'Zanik prądu')) == nzp + 1, 5))
sprawdz('… zamknięty po powrocie na sieć, liczony od początku przejścia',
        czekaj(lambda: len(zdarz(m, 'zanik', 'Prąd wrócił')) == nw + 1, 5) and (m.sesja or {}).get('zaniki', [{}])[-1].get('s', 0) >= 2)
swiat.autotest_s, T.autotest = 0.0, 0.0

swiat.test_s = 0.5
nz = len(zdarz(m, 'zanik'))
nt = polecen('test.battery.start.quick')
sprawdz('test baterii z panelu: przyjęty', udp(m, 'polecenie test.battery.start.quick').startswith('ok') and polecen('test.battery.start.quick') == nt + 1)
sprawdz('… w trakcie testu stan pokazuje „w toku” (12.12 14:47: było „nie było testu”)',
        czekaj(lambda: (m.ost or {}).get('test') == 'In progress', 2))
sprawdz('… UPS na baterii podczas testu: zdarzenie „test”, nie zanik',
        czekaj(lambda: bool(zdarz(m, 'test', 'UPS na baterii: test baterii')), 3) and len(zdarz(m, 'zanik')) == nz)
czekaj(lambda: m.ob_rodzaj is None and 'OB' not in m.flagi_poprz, 3)
sprawdz('… po teście stan pokazuje wynik UPS-a', czekaj(lambda: (m.ost or {}).get('test') == 'Done and passed', 2))
swiat.test = 'No test initiated'   # 12.12 14:55: SUA po kilku minutach zapomina wynik
sprawdz('… UPS zapomniał wynik: stan dalej pokazuje ostatni test z godziną',
        czekaj(lambda: (m.ost_zmienne or {}).get('ups.test.result') == 'No test initiated', 2)
        and (m.ost or {}).get('test') == 'Done and passed' and bool((m.ost or {}).get('test_t'))
        and (ups.czytaj_json(ups.PLIK_STAN, {}).get('test_ostatni') or {}).get('wynik') == 'Done and passed')
swiat.test = 'Done and passed'
swiat.test_s = 0.0
time.sleep(T.test_okno + 0.2)

# 12.12 12:24 na prawdziwym SUA: wyjscie wl. z panelu -> autotest 11 s na baterii, skrypt zapisal "zanik pradu"
swiat.autotest_s, T.autotest = 0.5, 3.0
nz = len(zdarz(m, 'zanik'))
sprawdz('wyjście włączone z panelu: przyjęte', udp(m, 'polecenie load.on').startswith('ok'))
sprawdz('… autotest po włączeniu wyjścia: zdarzenie „test”, nie zanik',
        czekaj(lambda: bool(zdarz(m, 'test', 'autotest po włączeniu wyjścia')), 3) and len(zdarz(m, 'zanik')) == nz)
czekaj(lambda: m.ob_rodzaj is None and 'OB' not in m.flagi_poprz, 3)
swiat.autotest_s, T.autotest = 0.0, 0.0

# 12.12 12:28 na prawdziwym SUA: wyjscie wyl. z panelu -> po ~95 s UPS w czuwaniu, USB martwe; skrypt wpisal "Utracono lacznosc"
nb = len(zdarz(m, 'blad', 'Utracono łączność'))
sprawdz('wyjście wyłączone z panelu: przyjęte', udp(m, 'polecenie load.off').startswith('ok'))
sprawdz('… UPS zgasł: wpis „wyłączył wyjście … włącz go guzikiem”, nie „Utracono łączność”',
        czekaj(lambda: bool(zdarz(m, 'ups', 'wyłączył wyjście')), 4) and len(zdarz(m, 'blad', 'Utracono łączność')) == nb
        and 'guzikiem' in zdarz(m, 'ups', 'wyłączył wyjście')[-1]['tekst'])
swiat.stayoff = False   # guzik na UPS-ie
sprawdz('… po guziku łączność wraca', czekaj(lambda: m.stan == 'praca', 4))

nz = len(zdarz(m, 'zanik', 'Zanik prądu'))
nw = len(zdarz(m, 'zanik', 'Prąd wrócił'))
swiat.siec = False
time.sleep(0.25)            # krotszy niz zanik_potw
swiat.siec = True
sprawdz('krótki zanik (krótszy niż potwierdzenie): zapisany wstecz i zamknięty',
        czekaj(lambda: len(zdarz(m, 'zanik', 'Prąd wrócił')) == nw + 1, 3) and len(zdarz(m, 'zanik', 'Zanik prądu')) == nz + 1)
czekaj(lambda: m.ob_rodzaj is None and 'OB' not in m.flagi_poprz, 2)

swiat.przyczyna = 'input voltage out of range'
swiat.siec = False
sprawdz('zanik z przyczyną wg UPS-a: „napięcie sieci poza zakresem”', czekaj(lambda: bool(zdarz(m, 'zanik', 'napięcie sieci poza zakresem')), 3))
sprawdz('… w trakcie: rodzaj „zanik” dla panelu', czekaj(lambda: (m.ost or {}).get('ob_rodzaj') == 'zanik', 2))
swiat.siec = True
wrocil = czekaj(lambda: 'OB' not in m.flagi_poprz and m.stan == 'praca', 5)
swiat.przyczyna = None
if not wrocil:
    print('   (stan:', m.stan, sorted(m.flagi_poprz), 'symulator:', swiat.stan, swiat.zasilanie(), swiat.ladunek, ')')
sprawdz('… po powrocie: ostatnia przyczyna zostaje w odczycie',
        wrocil and czekaj(lambda: ((m.ost or {}).get('przejscie') or {}).get('powod') == 'napięcie sieci poza zakresem', 2))

u = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
u.settimeout(2)
u.sendto(b'stan', m.udp.getsockname())
odp = json.loads(u.recvfrom(2048)[0].decode('utf-8'))
sprawdz('UDP „stan” odpowiada', odp.get('stan') == 'praca' and odp.get('gniazdko') == 'wl')
nt = polecen('test.battery.start.quick')
u.settimeout(8)
u.sendto(b'test', m.udp.getsockname())
odp_t = u.recvfrom(2048)[0]
if not odp_t.startswith(b'ok'):
    print('   (odpowiedź na „test”:', odp_t.decode('utf-8', 'replace'), '| stan:', m.stan, sorted(m.flagi_poprz), ')')
sprawdz('UDP „test” uruchamia szybki test baterii', odp_t.startswith(b'ok') and polecen('test.battery.start.quick') == nt + 1)

start_sesji = m.sesja['start']
u.sendto(b'stop', m.udp.getsockname())
u.recvfrom(2048)
th.join(3)
sprawdz('UDP „stop” kończy skrypt', not th.is_alive())
m2, th2 = start_monitora()
sprawdz('restart skryptu w trakcie druku: sesja wznowiona', m2.wznowiona and m2.sesja and m2.sesja['start'] == start_sesji)
sprawdz('… łączność odzyskana', czekaj(lambda: m2.stan == 'praca', 3))
swiat.gniazdko = False
sprawdz('… i normalne uśpienie na koniec', czekaj(lambda: m2.stan == 'wylaczony', 5))
sprawdz('… sesja zapisana z tym samym początkiem', m2.sesje[-1]['start'] == start_sesji)

st = ups.czytaj_json(ups.PLIK_STAN, {})
sprawdz('ups-stan.json: ocena baterii', bool(st.get('ocena', {}).get('ocena')))
sprawdz('ups-historia.json: minuty zapisane', len(ups.czytaj_json(ups.PLIK_HIST, [])) >= 1)
sprawdz('ups-zdarzenia.json i ups.log istnieją', len(ups.czytaj_json(ups.PLIK_ZDARZ, [])) > 5 and os.path.exists(os.path.join(TMP, ups.PLIK_LOG)))
m2.koniec = True
th2.join(3)

zle = [n for n, ok in wyniki if not ok]
print(f'\n{len(wyniki) - len(zle)}/{len(wyniki)} OK' + ('' if not zle else ' - BLEDY: ' + '; '.join(zle)))
print('ocena na koniec:', st.get('ocena'))
sys.exit(1 if zle else 0)
