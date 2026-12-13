# Waveshare ESP32-S3-Touch-LCD-7 jako dotykowy monitor Windows

Port CYD-Monitor na 7-calowy panel Waveshare (800×480, pojemnościowy dotyk GT911 na 5 punktów).
Obraz i protokół są te same co w CYD (v4 po TCP, piksele po UDP w v5, strona skanera SDR Oxide),
a różnica jest w dotyku: **palec na panelu to prawdziwy dotyk w Windows**, więc lustro obsługuje
się jak monitor dotykowy.

```
┌──────────────────── PC ─────────────────────┐          ┌──── Waveshare 7" ────┐
│ DXGI Desktop Duplication (cały ekran        │          │ netTask, udpRxTask    │
│ albo wycinek po przybliżeniu) ─▶ 800x448    │   WiFi   │ (rdzeń 0)             │
│ kontrast/gamma ─▶ RGB565 ─▶ kafle 16x16 ────┼────────▶ │ drawTask ─▶ bufor     │
│                                             │          │ ramki w PSRAM ─▶ LCD  │
│ InjectTouchInput ◀── MSG_TOUCHES ───────────┼◀──────── │ touchTask (GT911)     │
│ widok (zoom/pan) ◀── MSG_VIEW ──────────────┼◀──────── │ dolny pasek, skaner   │
└─────────────────────────────────────────────┘          └──────────────────────┘
```

## Co jest inaczej niż w CYD

| | CYD | Waveshare |
|---|---|---|
| ekran | 320×240 SPI | 800×480 RGB; lustro 800×448 + własny pasek 32 px na dole |
| dotyk w lustrze | przesuwa/powiększa podgląd, nic nie trafia do Windows | **jeden palec = dotyk w Windows**, dwa palce = przybliżanie i przesuwanie obrazu |
| zoom | 1×/2×/4× przytrzymaniem, powiększa już pomniejszony obrazek 320×240 | płynny, dwoma palcami; serwer bierze wycinek pulpitu w pełnej rozdzielczości, więc tekst robi się ostrzejszy |
| wejście na skaner | dwuklik | przycisk **SKANER** na dolnym pasku; powrót przyciskiem **EKRAN** |
| podświetlenie | PWM | tylko wł./wył. (CH422G, ta płytka nie ma PWM) |
| przycisk BOOT | konfiguracja WiFi | niedostępny (GPIO0 to linia danych ekranu) — na ekranie jest przycisk USTAWIENIA WIFI |
| porty | 7787–7790 | 7797–7800, własne słowa wykrywania (`WSMON?`/`WSMON!`) |

Lustro ma 800×448, bo to prawie dokładnie 16:9 (różnica 0,5%): pulpit 1920×1080 wypełnia je
z ramką 2 px. Na pasek pod nim (32 px) zostaje miejsce, które przy 16:9 i tak byłoby czarne.

## Dotyk

| Gest w lustrze | Co robi |
|---|---|
| stuknięcie | klik |
| przytrzymanie | prawy klik (Windows, jak na ekranie dotykowym) |
| przeciągnięcie jednym palcem | przeciąganie / przewijanie (w programach obsługujących dotyk) |
| dwa palce: rozsuwanie | przybliża obraz wokół punktu między palcami (do 2 pikseli panelu na piksel pulpitu) |
| dwa palce: przesuwanie | przesuwa przybliżony obraz |
| dwa palce: zsuwanie | oddala, do całego pulpitu |
| **CALY EKRAN** na pasku | wraca do całego pulpitu |
| **SKANER** na pasku | otwiera stronę skanera |

Pierwszy palec trafia do Windows dopiero po 90 ms albo gdy się poruszy, żeby pierwszy palec
gestu dwoma palcami niczego nie kliknął. Drugi palec położony w trakcie przeciągania anuluje
dotyk w Windows (bez kliknięcia) i zaczyna przybliżanie. W ustawieniach panelu można zamiast
tego wysyłać wszystkie palce do Windows (wielodotyk: przewijanie i powiększanie w programach).

Serwer wstrzykuje dotyk przez `InjectTouchInput`. Windows tworzy przy tym wirtualne urządzenie
dotykowe i odtwarza dźwięk podłączenia, raz, przy pierwszym dotyku po starcie serwera. Gdy
Windows odmówi wstrzykiwania dotyku, pierwszy palec steruje myszą.

**Tryb gładzika** (ustawienie panelu „Sterowanie palcem: gładzik”, od 27.11.2026; serwer,
`TouchInjector.Pad`). Szyba działa jak gładzik laptopa:

| Gest | Co robi |
|---|---|
| przesuwanie palcem | przesuwa kursor o tyle, o ile przesuwa się palec na panelu (szybki ruch do 2× więcej) |
| stuknięcie | lewy klik tam, gdzie jest kursor (po 0,3 s, bo może to być początek przeciągania) |
| dwa stuknięcia | podwójny klik |
| stuknięcie i od razu palec z ruchem | przeciąganie z wciśniętym lewym przyciskiem |
| stuknięcie dwoma palcami | prawy klik |
| dwa palce w ruchu | przybliżanie i przesuwanie obrazu, jak w trybie dotyku |

Kursor nie wychodzi poza to, co pokazuje panel. Gdy był gdzie indziej (drugi monitor, poza
przybliżeniem), pierwszy dotyk przenosi go pod palec.

## Strona skanera

Taka sama jak w CYD, na cały ekran: dwa bloki radiów i pasek START, STOP, MUTE, NEXT, **EKRAN**.
Stuknięcie w blok radia od razu włącza albo wyłącza jego dźwięk (bez czekania na dwuklik).
Transmisja otwiera stronę sama, ale nie wtedy, gdy palec jest na lustrze: czeka, aż go
podniesiesz. Samo otwieranie można wyłączyć w ustawieniach panelu.

## Uruchomienie

### 1. Firmware

```powershell
powershell -ExecutionPolicy Bypass -File scripts\build-firmware.ps1
```

Bez parametrów używa własnego `tools\arduino-cli\arduino-cli.exe` z konfiguracją
`%LOCALAPPDATA%\ws-arduino\arduino-cli.yaml` (rdzeń esp32 **3.3.8**; z 3.3.11 obraz skacze), z
bibliotekami z `firmware\libraries` (LovyanGFX 1.2.29, JPEGDEC 1.8.4, esp_new_jpeg). Od 28.11
nic nie bierze z folderu CYD. PlatformIO nie jest potrzebne. Wgrywanie przez port **UART** płytki (CH343); port sam się wykrywa. Później można
wgrywać przez WiFi: `-Ota <IP panelu>` albo plik `.bin` na stronie ustawień panelu.

Gdy kolory są złe (czerwonawy, zaszumiony obraz), przebuduj z `-PclkPos`. Gdy dotyk trafia w
złe miejsce: `-TouchSwapXY`, `-TouchMirrorX`, `-TouchMirrorY`.

### 2. WiFi na panelu

Przy pierwszym starcie panel wystawia sieć **`WS-Monitor-Setup`**: połącz się i otwórz
`http://192.168.4.1`. Gdy panel później nie może się połączyć, pokazuje przycisk
**USTAWIENIA WIFI** (dotknij w ciągu 10 s).

### 3. Serwer

```powershell
dotnet build server\ws-monitor-serwer -c Release
scripts\open-firewall.cmd          # raz, jako administrator
scripts\start-ws.cmd               # albo: scripts\start-ws-watchdog.cmd (autostart)
```

Domyślnie serwer pokazuje główny ekran (`--monitor 1`); `--virtual` tworzy wirtualny monitor
Parsec VDD, czyli panel staje się osobnym ekranem Windows, jak podłączony mały monitor
(zapamiętuje się w `settings.json`; powrót: `--monitor 1`). Rozdzielczość wybiera się na stronie
panelu („Rozdzielczość ekranu panelu”): 640×360 (wszystko o 1/4 większe, powiększane do panelu
filtrem Catmull-Rom), 800×448 to obraz panelu piksel w piksel, dalej 1024×576 i tryby sterownika
1280×720–1920×1080. 640×360, 800×448 i 1024×576 nie są na liście sterownika: dodaje je raz
`scripts\rozdzielczosci-panelu.cmd` (administrator,
rejestr `HKLM\SOFTWARE\Parsec\vdd`). Rozdzielczości prawdziwego monitora serwer nigdy nie
zmienia. Ekran wirtualny istnieje tylko, gdy serwer działa: po restarcie serwera okna z niego
wracają na główny monitor.

Konsola serwera pisze w UTF-8 (od 12.12.2026). Wcześniej była w stronie kodowej 852, w której „…” zamienia się
w znak 0x07 (BEL): każdy wiersz logu z wielokropkiem (np. ponowne łączenie z kamerą co kilkanaście sekund) dawał
pikanie z głośnika komputera.

### 4. Usługi wspólne (dawniej serwer CYD)

Od **28.11.2026 serwer CYD jest wyłączony** (zadanie `CYD-Watchdog` usunięte, folder
`Documents\cyd-monitor` zostaje jako kopia). Jego usługi robi ten serwer, uruchomiony raz z
`--uslugi` (zapamiętane w `settings.json`, `SharedServices`):

| usługa | port | kto korzysta |
|---|---|---|
| mostek pokrętła Ulanzi (`DialBridge`) | 127.0.0.1:7792 | wtyczka `com.ulanzi.sdroxide` w Ulanzi Studio (GET na każde zdarzenie) |
| strona skanera (`ScannerWeb`, `skaner.html`, bufor) | 7793 | ekran skanera panelu, dymki, MUTE ALL, bufor; link „Skaner SDRoxide”; Tailscale `http://serwer-710q/` |
| pilnowanie widoku dzielonego Oxide (`OxideUi`) | – | Oxide |

Watchdog (`ws-watchdog.ps1`) pilnuje też **Ulanzi Studio**: gdy po wybudzeniu pokrętła Studio
nie połączy się z nim (`HidDeviceAuth failed` w logu Studio), uruchamia je od nowa (odstępy 60 s
… 15 min). Sprawdza co 5 s; serwer co 30 s.

Powrót do CYD: `ws-monitor-serwer --bez-uslug`, potem `start-cyd-watchdog.cmd` w projekcie CYD.

## Ustawienia panelu

`http://<IP panelu>/`: na górze sekcja **serwera** (rysuje ją skrypt `http://<serwer>:7804/panel.js`,
patrz „Strona ustawień serwera” niżej): wszystkie ustawienia z ekranu ustawień panelu i lista
urządzeń Tuya. Niżej ustawienia samego panelu: skalowanie, rozdzielczość ekranu wirtualnego, tryb
dwóch palców, „Cały ekran”, podświetlenie, samo otwieranie starej strony skanera, dithering,
odświeżenie, WiFi, aktualizacja firmware. Kontrast, gamma, wyostrzenie, statystyki i sterowanie
palcem są od 28.11 tylko w sekcji serwera (zakresy jak na ekranie). Do testów bez dotykania szyby:

| Adres | Co robi |
|---|---|
| `GET /api/state` | stan w JSON: połączenie, dotyk (`touchChip`, `serverTouch`, `touchesSent`, ostatni dotyk), zoom, UDP, RAM |
| `GET /api/screen.bmp` | zrzut tego, co jest na ekranie (BMP 800×480) |
| `POST /api/touch` `x=..&y=..[&ms=..][&x2=..&y2=..]` | udawany palec (ms = czas, x2/y2 = przeciągnięcie) przez tę samą drogę co prawdziwy; na lustrze **klika w Windows** (w trybie gładzika: klik tam, gdzie jest kursor). Nie używać, gdy ktoś korzysta z panelu: ekran mógł się zmienić. |
| `POST /api/set` `key=scan&value=1` | otwiera stronę skanera |
| `POST /api/set` `key=screenoff&value=1` / `0` | wygasza / zapala ekran jak ikona włącznika (do testów zużycia; `GET /api/state` podaje `screen` i `screenOff`) |

## Testy bez płytki

```powershell
ws-monitor-serwer --selftest 30     # kodek na własnym pulpicie, niezależnym dekoderem
ws-monitor-serwer --udpsim 8        # kanał UDP ze stratami na wirtualnym zegarze
ws-monitor-serwer --aprstest png    # ekran APRS do PNG z danych APRSBox (tylko odczyt, bez beaconu)
py -3 tools\fake_panel.py --port 7798 --zoom 2.5 --save test.png
```

`fake_panel.py` łączy się z serwerem jak panel 800×448, dekoduje obraz tak jak firmware i
zapisuje go do PNG; `--zoom` wykonuje gest dwoma palcami i zapisuje obraz po nim oraz po
„Cały ekran”. Dotyku do Windows nie wysyła.

## Zasilanie z baterii (od 1.12.2026)

Płytka ma złącze baterii Li-ion 3,7 V (PH2.0); układ CS8501 ładuje ją (ok. 580 mA) i na baterii podnosi jej
napięcie do 5 V. Pobór płytki według Waveshare: 5 V / 450 mA, czyli z baterii średnio ok. 0,7 A, w szczytach
(podświetlenie, WiFi) więcej. Płytka nie ma pomiaru baterii ani wykrywania USB.

1.12 rano po odłączeniu USB ekran zgasł i panel ożył dopiero po powrocie zasilania, z przyczyną startu „brownout”:
bateria 1000 mAh nie udźwignęła chwili przełączenia razem ze szczytami poboru (po południu, naładowana i w cieple,
przechodziła bez problemu). Firmware od teraz:

* **łagodny start po spadku napięcia:** po restarcie z przyczyną brownout panel najpierw śpi z wyłączonym
  podświetleniem — 3, 6, 12, 24 s, potem po 30 s przy każdym kolejnym spadku pod rząd — żeby bateria i przetwornica
  odetchnęły zamiast od razu znowu dusić napięcie (stąd brał się czarny ekran w kółko); potem startuje po kolei:
  ekran, przerwa, podświetlenie, przerwa, WiFi na 13 dBm aż do pierwszego połączenia z serwerem;
* **moc nadawania WiFi:** od 01.12 najwyżej 17 dBm (mniejsze szczyty prądu), od 03.12 z powrotem pełne 20 dBm
  na życzenie (szybsze łącze lustra); ustawiana po każdym połączeniu z siecią, bo przyłączenie do routera ją
  kasuje; po spadku napięcia nadal 13 dBm aż do pierwszego połączenia z serwerem. Gdyby zawieszanie przy
  przejściu na baterię wróciło, pierwsze do sprawdzenia: `WIFI_TX_NORMAL` z powrotem na 17 dBm;
* **zapis:** liczba spadków napięcia pod rząd i etap startu, który przerwał ostatni (start, ekran, podświetlenie,
  start WiFi, WiFi połączone, praca z serwerem) zostają w pamięci RTC; przy pierwszym połączeniu panel mówi to
  serwerowi (`panel: N restart(y) przez spadek napiecia pod rzad, ostatni przerwal etap: ...`), a `/api/state` ma
  `brownStreak`, `brownStage`, `brownWaitS`, `gentle`, `bootStage`, `txPowerDbm`.

Sprzętowo pomaga: większe, sprawne ogniwo (Waveshare zaleca do 2000 mAh), zasilacz co najmniej 2 A (płytka i ładowanie
razem ok. 1 A), ewentualnie kondensator 1000–2200 µF na 5 V albo złączu baterii na chwilę przełączenia. Do zasilania
oba gniazda USB są równoważne; UART przyda się do wgrywania kablem i logu.

## Gdy panel nie widzi serwera (od 30.11.2026)

30.11 panel przez 6 minut pokazywał „szukam serwera...”, choć serwer działał: WiFi panelu było „połączone”,
ale nie przechodziło nic — ani połączenie z zapamiętanym adresem, ani rozgłoszenie `WSMON?`. Firmware w takim stanie
tylko szukał dalej (WiFi łączył od nowa jedynie wtedy, gdy samo zgłosiło rozłączenie), aż panel odłączono od
zasilania. Teraz `netTask`:

* po **30 s bez serwera** przy „połączonym” WiFi łączy się z WiFi od nowa (nowe skojarzenie i DHCP), potem co minutę;
* po **3 minutach bez serwera** restartuje się sam (nie w trakcie aktualizacji przez WiFi); przyczyna przeżywa restart
  w pamięci RTC.

Po odzyskaniu serwera panel mówi mu, co się działo (log serwera: `panel: nie widzial serwera N s mimo WiFi
'connected', polaczyl sie z WiFi od nowa...` albo `panel: zrestartowal sie sam po N s bez serwera`). W `/api/state`:
`resetReason` (przyczyna ostatniego startu), `wifiRejoins`, `noServerMs`, `prevNoServerMs`, `prevRejoins`.

Uwaga do przyczyn startu: na tej płytce restart po aktualizacji przez WiFi zgłasza się jako „watchdog”
(`ESP_RST_WDT`, serwer pisze „inny watchdog”), tak było od początku. „brownout” w logu serwera 27.11–30.11 to jeden
start (27.11 21:23) powtarzany przy każdym ponownym połączeniu tej samej sesji pracy panelu.

Krótkie zerwania (ok. 4 s ciszy w obie strony, kilka razy na godzinę w dzień, w nocy prawie wcale) to sieć domowa:
o 16:04:40 30.11 komputer też chwilowo stracił DNS. Komputer jest na WiFi 5 GHz (sygnał 90%), panel na 2,4 GHz
(ok. −65 dBm).

## Zmiana rozdzielczości pulpitu (od 29.11.2026)

Gdy monitor w nocy zaśnie, Windows potrafi przełączyć pulpit na 1024×768, a po przebudzeniu wrócić do 1920×1080.
Serwer brał rozmiar z opisu wyjścia DXGI, który po takiej zmianie bywa nieaktualny, i pokazywał na panelu tylko lewy
górny wycinek 1024×768 (reszta czarna). Teraz `DuplicationSource` sprawdza rozmiar każdej klatki i przy zmianie
przebudowuje przechwytywanie od razu; w logu: `[ekran] rozmiar pulpitu 1024x768 -> 1920x1080`.

## Do sprawdzenia na sprzęcie

* Polaryzacja zegara (domyślnie opadające zbocze, jak w przykładach Waveshare).
* Kierunek osi dotyku (domyślnie bez zamiany, jak w konfiguracji Waveshare).
* Przepustowość: limity silnika UDP podniesione 26/27.11 (do 3 MB/s, klatka do 96 KB, odstęp
  1 ms); film idzie osobną drogą, patrz „Film (tryb FILM)” niżej.
* Rwanie obrazu: panel odświeża bufor ramki (ok. 39 Hz) niezależnie od zapisów, więc przy
  szybkim ruchu może być widoczna linia podziału. Podwójne buforowanie jest możliwe, ale kosztuje
  dwa razy więcej zapisu do PSRAM.

## Film (tryb FILM), od 27.11.2026

Cel: film na połowie ekranu płynnie, ostro, co najmniej 30 kl./s. Zwykła droga (paski JPEG
wysokości 16 px, każdy w osobnym datagramie, dekodowane JPEGDEC na jednym rdzeniu) dawała
6–7 kl./s: panel dekodował ok. 1 mln pikseli na sekundę, a połowa ekranu w 30 kl./s to 5,4 mln.

Jak działa:

* **Serwer** (`TileEncoder`) wykrywa prostokąt filmu z ruchu klatka po klatce: kafel zmieniony
  w co najmniej 6 z 8 ostatnich klatek, zwarty blok ≥ 6% ekranu, krawędzie przycinane do ≥ 80%
  ruchu, zmiana prostokąta dopiero po ok. 1 s. Prostokąt idzie w każdej klatce jako **pasy**
  64 px wysokości i do 400 px szerokości, każdy jako osobny skan JPEG 4:2:0 (`FilmCoder`, jakość
  `--film-quality`, domyślnie 70, kodowane równolegle). Kafle prostokąta nie idą zwykłą drogą;
  po końcu filmu obszar wraca bezstratnie sam.
* **Od 27.11 rano:** pasy filmu mają **własne tablice JPEG** (`MSG_FILMTABLES` 0x89, wysyłane po
  `OPT_FILM` 14 z panelu; bez tego serwer nie wysyła filmu). Wcześniej panel dekodował je
  tablicami kafli (jakość 85), więc film miał połowę kontrastu: szara mgła na filmie.
  Prostokąt **rośnie do całego okna filmu** przy pierwszym cięciu sceny (cały obraz zmienia się
  naraz; `GrowFilm`), więc nieruchome tło filmu nie idzie już wolną drogą kafli (16 kl./s,
  szarpanie przy każdym cięciu). Rośnie tylko po kaflach **tego samego okna Windows** co film
  (`WindowFromPoint`): bez tego cięcie sceny razem z przewijanym oknem obok dało prostokąt na cały
  ekran i przeciążenie panelu. Krawędź bez zmian przez 15 s albo leżąca na innym oknie wraca do
  kafli; zmiany prostokąta są w logu jako `[film]`. Idą tylko pasy,
  w których coś się zmieniło, plus pasy ze zgubionych datagramów i co trzecią klatkę jeden
  pozostały na zmianę.
* **Protokół:** datagram `DG_FILM` (0xD3, `protocol.h` / `Protocol.cs`): ten sam numer `seq`,
  potwierdzenia i tempo co `DG_DATA`, ale **poza oknem potwierdzeń, we własnej kolejce
  wysyłanej przed kaflami, nigdy nie ponawiany**. Numer datagramu nadawany przy wysyłce (nie przy
  kolejkowaniu), bo inaczej kafle wyprzedzone przez film wypadały z bitmapy potwierdzeń i serwer
  brał je za stracone.
* **Panel:** `udpRxTask` składa fragmenty pasów w buforach PSRAM (3 na pas), kompletny pas
  dekoduje **esp_new_jpeg** (biblioteka Espressif, `firmware\libraries\esp_new_jpeg`, ok. 2×
  szybsza od JPEGDEC) na jednym z **dwóch rdzeni** (do krótszej kolejki), blokami po 16 linii,
  z kontrolą `tileSeq` pod muteksem (nowszy datagram zawsze wygrywa). Starsza klatka pasa, gdy
  nowsza już czeka, jest pomijana.

Wynik (27.11, 240 MHz, WiFi −45 dBm): animacja 60 Hz na lewej połowie ekranu (400×432 px) —
**30,0 kl./s wysłane, 29,9 kl./s na panelu** (mediana; serwer przechwytuje najwyżej 30),
strata 0–3%; film z YouTube 25 kl./s (480×320 px) — 26–28 kl./s na panelu, czyli wszystko, co
materiał ma. Rdzenie panelu przy tym 85–95%: zapas jest mały.

Przełączniki i liczniki:

| | |
|---|---|
| `--no-film` | wyłącza tryb FILM (film idzie starą drogą); na jedno uruchomienie |
| `--film-quality <1..100>` | jakość JPEG pasów filmu (domyślnie 70) |
| licznik serwera | `%LOCALAPPDATA%\ws-monitor-serwer\gauge.txt`: `FILM n/s [tx,ty wxh] qN kod ms` |
| `/api/state` `film` | [zdekodowane rdzeń 0, rdzeń 1, µs rdzeń 0, rdzeń 1, porzucone (brak fragmentu), odrzucone (dekodery zajęte), stare (nowsze już narysowane), błędy, wolny stos 0, 1, pominięte (nowsza klatka czekała), bufor bloku w RAM 0/1] |
| `tools\film-sim.html` | cichy film testowy (bez dźwięku; komputer ma karty w torach radiowych) |
| `tools\pomiar-filmu.ps1` | pomiar kl./s, dekodowania i obciążenia rdzeni (tylko odczyt) |

Ograniczenia:

* ~~Rozdarcie między pasami~~ - usunięte 27.11 przełączaniem buforów ekranu (niżej).
* Cały ekran filmu (800×448) to ok. 16–19 kl./s: tyle daje dekodowanie na dwóch rdzeniach.
* Firmware budować **tylko** rdzeniem ESP32 3.3.8 (`AppData\Local\ws-arduino`); 3.3.11 daje
  skoki obrazu. `scripts\build-firmware.ps1` bierze go sam (patrz „1. Firmware” wyżej).

## Bufory ekranu, pasek ikon i ekrany panelu, od 27.11.2026

### Przełączanie buforów (koniec "pasów")

Panel ma trzy bufory ramki (`WS_LCD_FBS 3` w `board.h`, 3 × 768 KB PSRAM). Klatka filmu dekoduje
się do bufora, którego ekran nie pokazuje. Gdy wszystkie jej pasy są gotowe, `filmPresentTask`
przełącza ekran na ten bufor od następnego odświeżenia (`esp_lcd_panel_draw_bitmap` z adresem
bufora sterownika niczego nie kopiuje). Przed przełączeniem nowy bufor dociąga z pokazywanego
kafle, w których jest do tyłu (`g_tver`: numer ostatniego zapisu każdego kafla w każdym buforze).
Kafle, waterfall i paski TCP idą do bufora pokazywanego i do tego, na który czeka przełączenie.
Pasek (gfx) jest rysowany w buforze 0 i kopiowany do pozostałych. Strona skanera panelu i
napisy powitalne najpierw wracają na bufor 0 (`fbHome`). Przełączanie działa tylko na ekranie 0
(lustro).

Zmierzono: film w oknie 24 pełne klatki/s, lustro 31/s, 0 niepełnych, 0 skoków LCD.
W `/api/state`: `fbs`, `fbShown`, `flips`, `flipDrops`, `flipTiles`.

### UDP po awarii

Gdy panel przez 3 s nie potwierdza UDP, serwer przechodzi na TCP. Teraz po 5 s, potem po 10, 20
i najwyżej co 60 s, sam proponuje UDP ponownie. Panel trzyma gniazdo UDP i przyjmuje nową sesję.

### Okno UDP i przepustowość lustra (od 3.12.2026)

* Okno: najwyżej 16 datagramów w locie (do 2.12: 12); panel ma 32 miejsca na datagramy (`DG_SLOTS`, było 16).
* Licznik `gauge.txt` ma pole `z kolejka N kB/s (M% czasu)`: jak szybko schodzi kolejka, gdy jest co wysyłać
  (czyli prawdziwa przepustowość łącza, niezależnie od obrazu), i jak długo była kolejka.
* Pomiar bez restartu: `POST http://<serwer>:7804/api/diag` z `okno=N` (4..28) zmienia okno do restartu serwera.
  Obciążenie niezależne od pulpitu: `POST http://<panel>/api/set` z `key=refresh&value=1&commit=0` co 0,2 s
  (panel prosi o cały obraz; nic nie zapisuje we flash, na ekranie nic się nie zmienia).
* Zmierzone 3.12 (20 dBm, odświeżanie co 0,2 s, na przemian): okno 12 → 844 i 863 kB/s, okno 16 → 897 i 904 kB/s
  (ok. +5 %), straty 0-0,1 %. Hamulcem nie jest okno, tylko odstęp 1 ms między datagramami (`MinSpacingUs`,
  najwyżej ~1000 datagramów/s) razem z wypełnieniem datagramów (średnio ok. 950 B z 1391 B miejsca).
* Od 3.12: paski klatki pakowane „od największych” do pierwszego datagramu z miejscem (`UdpEngine.Packing`,
  `pakuj=0|1`): średnio ok. 1190 B zamiast ok. 1000 B, łącze z kolejką +13-22 %, straty bez zmian. Odstęp
  przełączany (`odstep=us`): 700 µs dało +29 %, ale straty ok. 2 % zamiast 1 %; domyślnie 800 µs.

### Zużycie procesora (od 7.12.2026)

Przed 7.12 serwer brał ok. 22 % procesora całego 710q (prawie cały rdzeń) przy samym lustrze. Zmiany:

* Obróbka obrazu (`FrameProcessor`) tylko w zmienionych fragmentach wierszy względem zapamiętanej
  poprzedniej klatki; wynik piksel w piksel ten sam (test równoważności: 800 klatek, 0 różnic).
* Okno pod kaflem: jedna lista okien (`EnumWindows`) co 250 ms zamiast `WindowFromPoint` (0,24 ms każde, 50 na klatkę).
* Odmierzanie czasu precyzyjnym timerem Windows (`HiResTimer`, `CREATE_WAITABLE_TIMER_HIGH_RESOLUTION`)
  zamiast kręcenia się w pętli: pętla klatek i wysyłka UDP. Wysyłka prosi o rozdzielczość zegara 0,5 ms
  (`NtSetTimerResolution`, tylko dla tego procesu) i kręci się tylko ostatnie 500 µs przed datagramem;
  bez kolejki śpi do następnego datagramu (`UdpEngine.Kick`), z pełnym oknem do potwierdzenia.
* Porównanie kafli wierszami (`TileEncoder.DiffTiles`), bez mipmap na GPU.
* Wygaszony ekran panelu wstrzymuje serwer (`OPT_PAUSE`): 0,3 % procesora.
* **Lustro, gdy nikogo nie ma**: 2 min bez klawiatury i myszy na komputerze i bez dotyku panelu, lustro
  idzie 15 kl./s zamiast 30; każdy ruch od razu przywraca 30. `--fps-bezczynny N` (zapamiętuje się
  w `settings.json` jako `IdleFps`; `0` wyłącza). Licznik pokazuje wtedy `nikogo nie ma: lustro 15 kl./s`.

Zmierzone 7.12 (cały komputer, 4 rdzenie): lustro przy ruchliwym pulpicie ok. 7-8 %, przy spokojnym
3,5-3,8 %, gdy nikogo nie ma 2,4-2,7 %, ekran skanera ok. 7 %, wygaszony ekran 0,3 %.

## Lupa skanera: panel rozszerzony (od 3.12.2026)

Strona kart 2 m / 70 cm to panel podstawowy, lupa (solo 2 m / 70 cm) to rozszerzony z ustawieniami:

* **pasek u góry:** radio, stan (ODBIÓR na czerwono), poziom w dBm na zielono, kanał i częstotliwość, suwak
  szerokości filtra (BW) z wartością, krok 0,5 kHz (FM/AM 3-25 kHz, USB/LSB 0,5-6 kHz) – zmienia filtr w Oxide
  (strona skanera `/api/bw` = rigctld `M <tryb> <szerokość>`; następny kanał skanowania przynosi swoją szerokość);
* **pasek poziomów po prawej** (jak w SDR#): skala -120..0 dB pomalowana kolorami wodospadu (legenda), uchwyt
  podłogi i uchwyt góry; bliżej siebie = większy kontrast; palec łapie tylko uchwyt (do 18 px od niego). Poziomy są własne panelu
  (settings.json `WaterFloorDb`/`WaterRangeDb`), niezależne od Oxide; paleta i wyrównanie tła nadal z Oxide;
* **przycisk widoku** pod paskiem: WODOSPAD / WIDMO / OBA (widmo rysuje serwer, w OBA górne 128 px);
* **częstotliwość palcem:** przytrzymaj 500 ms do 25 px od czerwonej linii, linia robi się złota i idzie za palcem
  po stojącym obrazie (krok 0,5 kHz); radio dostaje częstotliwość raz, po puszczeniu palca (`/api/czest`). Nie w trakcie
  ruchu: Oxide trzyma widmo wyśrodkowane na strojonej częstotliwości (CTR), więc każde przestrojenie przesuwało obraz
  pod palcem i częstotliwość uciekała jak przy skanowaniu (3.12). Chwycenie linii zatrzymuje działający skan, żeby
  obraz stał; palec puszczony tam, gdzie chwycił, niczego nie zmienia;
* **wodospady kodowane** (firmware 3.12, `OPT_WFCODES`): panel trzyma wodospad jako 1 bajt na piksel (dB) i rysuje
  przez tabelę kolorów (`MSG_WFLUT`), więc zmiana podłogi/kontrastu to 512 B i przerysowanie z pamięci panelu,
  a nie cały obraz (~560 KB) rysowany pas po pasie. Obraz przy zoomie/zmianie radia idzie o połowę mniejszy
  i pokazuje się w całości. Starszy firmware dostaje dalej piksele;
* podgląd bez dotykania panelu: `GET http://<serwer>:7804/api/diag/lupa0` (2 m) i `lupa1` (70 cm), PNG.
* **płynność (firmware `OPT_WFCODES` 3):** zoom dwoma palcami = panel rozciąga to, co ma (`MSG_WFVIEW`), ostry obraz
  po puszczeniu palców; panel trzyma lupę obu radiów i karty na bieżąco (wiersze „tylko do pamięci”), więc otwarcie
  lupy i 2 m ↔ 70 cm rysuje się z pamięci panelu od razu – cały obraz (288 KB) idzie tylko po zoomie lub zmianie
  widoku, bo TCP panelu ma okno ok. 5 KB (ok. 190 KB/s, ~1,5 s na obraz); zmiana układu = `MSG_WFRESET` zamiast
  czekania 3 s; widmo z Oxide działa jeszcze 3 min po wyjściu ze skanera (start strumieni I/Q trwał 1-2 s);
* **pasek u góry ma stały układ** (3.12): radio („2M”/„70CM”), stan, poziom i strzałki stoją w miejscach
  szerokich jak najszerszy tekst, takich samych dla obu radiów, więc strzałki nie skaczą przy zmianie stanu
  ani poziomu; miejsca strzałek są trzymane także w czasie skanu. Gdy na nazwę kanału przy częstotliwości jest
  za mało miejsca, widać samą częstotliwość;
* **okno lupy trzyma swoje częstotliwości** (3.12): nic nie przestawia się samo. Oxide przestawia środek strumienia
  I/Q odbiornika sam (po przesunięciu częstotliwości palcem, przy brzegu swojego pasma), a okno lupy jest wycinkiem
  tego strumienia - dlatego dawniej linia wracała na środek. Teraz okno zostaje na tych samych częstotliwościach;
  gdzie wychodzi poza dane I/Q (62,5 kHz), jest ciemno. Samo idzie za radiem tylko w czasie skanu albo gdy strojona
  częstotliwość wypadnie z okna (inny kanał) - bez przerysowania całego wodospadu;
* **CENTER** (między suwakiem BW a 2 m / 70 cm): czerwona linia na środek przy każdym zoomie - środek I/Q odbiornika
  na strojoną częstotliwość (`/api/srodek/<r>` = TCI `dds:0,<Hz>;` przez połączenie widma) i okno lupy na nią;
  niebieski, póki palec go trzyma, jak NEXT; strzałki i przycisk stanu też podświetlają się przy dotknięciu;
* **cyfrowe** (DMR, D-Star, ...): napis dekodera Oxide (jego plik `dsd-status.txt`: radio 1 w katalogu ustawień,
  następne w `radio-N`, np. „DMR 2601234 > TG 260”) w lupie po lewej na linii dymka, na karcie w pierwszej linii za
  stanem; znika, gdy plik jest pusty;
* **linie BW przy SSB jak w Oxide**: USB od 150 Hz nad częstotliwością na szerokość filtra, LSB w dół od 150 Hz pod
  nią, PKTUSB/PKTLSB od 200 Hz; FM/AM symetrycznie;
* **szybsze przyciski**: Oxide odpowiada na każde połączenie rigctld po ~50 ms; NEXT, strzałki i START/STOP pytały
  najpierw o częstotliwość, kanał i stan skanera osobnymi połączeniami (150-200 ms przed poleceniem). Teraz biorą stan
  z ostatniego odczytu (oba radia co ~60-100 ms) i wysyłają jedno polecenie; drugie szybkie stuknięcie strzałki idzie
  od kanału, na który przeszło pierwsze;
* **poprawki po pełnym teście (3.12 po południu)**:
  - polecenia każdego radia idą po kolei w jego własnym wątku (strona odpowiada od razu): równoległe stuknięcia gubiły
    kroki, a jedno przeterminowane połączenie z rigctld wyłączało radio na 2 s (WYŁ.); takie połączenie psuje teraz
    tylko siebie, 2 s przerwy jest tylko po odmowie (Oxide nie działa);
  - START i STOP idą zawsze (Oxide nic nie robi ze startem chodzącego i stopem stojącego skanera): Oxide po STOP na
    zajętym kanale mówi „skanuje” jeszcze do ~5 s (rigctld odświeża stan dopiero, gdy ruszy S-metr), a START w tym czasie
    przepadał; przełącznik stanu i NEXT kierują się poleceniem, które serwer sam wysłał, aż Oxide powie to samo
    (najwyżej 8 s), potem znowu Oxide; `"skanuje"` w strumieniu zdarzeń tak samo;
  - stojący skaner nigdy nie ma stanu „skan”; znacznik ręcznego strojenia nie działa, gdy skaner chodzi;
  - `/api/kanal/<r>/<numer>` i `/api/pomin` tylko dla kanałów, które Oxide ma (inny numer zatrzymywał skan), głośność
    i blokada tylko jako liczby (nie „NaN”), krok pokrętła 0 odrzucony, strojenie nie poza zakres Oxide;
  - polecenia POST tylko spod nazw tego komputera (adres, localhost, nazwa bez kropek, `.ts.net`, `.local`) i nie ze
    stron bez pochodzenia (`Origin: null`);
  - panel wysyła swoje polecenia po kolei (szerokość filtra nie przegrywa już z wcześniejszą); suwak BW łapie tylko
    gałka, jak pasek poziomów (stuknięcie w napis „BW” ustawiało filtr na minimum); zerwane połączenie albo inny ekran
    zeruje stan dotyku (złota linia, gest dwoma palcami); odczyt liczb ze strumienia zdarzeń nie wywraca serwera
    (ułamkowa blokada szumów kładła cały proces);
  - koniec sesji zamyka gniazdo od razu (dawniej 17-19 s czekania na zapis do martwego łącza), limit zapisu 10 s;
  - linia BW za brzegiem okna nie jest rysowana na jego krawędzi; kolumny bez danych nie psują wyrównania tła;
    po wyjściu z ekranu skanera lupa rysuje się od nowa (pamięć panelu nie dostawała wierszy);
  - firmware: przesuwanie wodospadu robi co 8 wierszy przerwę 100 µs dla PSRAM - przy otwartej lupie spóźnione
    napełnienia bufora LCD (`lcdJumps`) spadły z ~280 do ~10 na minutę;
  - okno lupy w czasie skanu i po zmianie kanału (strzałki, NEXT, przywołanie) staje z częstotliwością na środku;
    trzyma swoje częstotliwości tylko po przesunięciu linii palcem; pas, w którym po takim przesunięciu nie ma danych
    I/Q (Oxide przestawił środek), pokazuje ostatni obraz tych częstotliwości (wodospad 8 dB ciemniej) do CENTER;
  - strzałki i NEXT omijają kanały wyłączone ze skanu (pokrętło nie); napis cyfrowy (DMR...) tylko na częstotliwości,
    na której się pojawił; dymki na stronie bufora pod przyciskiem „↩ SKANER”, na kamerze w lewym górnym rogu obrazu;
  - pogoda: szablony we własnych proporcjach (bez rozciągania); przy otwartym ekranie pogody odświeżają się wszystkie
    cztery, a stary obraz ma napis z godziną zdjęcia;
  - pogoda od 4.12: zdjęcia **w tle od startu serwera**, zawsze komplet 4 szablonów z rzędu (widoczny pierwszy): co
    10 min przy zamkniętym ekranie pogody, co 5 min przy otwartym - po włączeniu od razu aktualny obraz; napis „obraz
    z …” dopiero po 12 min (gdy tło zawiodło). Heltec milczy (szybki GET `/tpldata`) - bez zdjęcia, zostaje ostatnie
    dobre (Edge fotografowałby swoją stronę błędu), następna próba za 2 min. Edge czasem kończy się ~1 s przed zapisem
    pliku - serwer czeka na plik do 5 s;
  - **pamięć wykresów** (`WeatherHistory`, od 4.12): Heltec trzyma 12 h odczytów Bresser (`ourHist` w `/tpldata`:
    temp, hum, press, rain, minuta na punkt, ostatni = teraz) tylko w RAM - restart zeruje wykresy. Serwer czyta
    `/tpldata` co 5 min (i przy każdym zdjęciu) i trzyma 13 h minut w `pogoda-historia.json` (w kopii zapasowej).
    Edge fotografuje szablony przez serwer: `http://127.0.0.1:7804/gallery1..4` (strony Heltec bez zmian) i
    `/tpldata` (dane Heltec, puste minuty wykresów uzupełnione z pamięci; własne wartości Heltec mają pierwszeństwo).
    Strona samego Heltec w przeglądarce bez zmian;
  - częstotliwość palcem także **przytrzymaniem w dowolnym miejscu** wodospadu lub widma: po 500 ms linia przychodzi pod
    palec, można ją dalej przesuwać, puszczenie stroi radio (także bez ruchu); przy samej linii (do 25 px) jak dotąd -
    puszczenie w miejscu niczego nie zmienia; złota kreska w widmie (rysuje ją panel) idzie za palcem od razu, razem z
    kreską na skali (dawniej dopiero z następnym wierszem danych - kreska wyglądała na złamaną);
  - kreska strojenia jedna od skali do dołu widma (3.12 wieczór, użytkownik: „załamuje się zgodnie z poziomymi
    kreskami, nad widmem nie licuje się z tym co pod”):
    - firmware: przesunięty znacznik widma przerysowuje tylko swoje kolumny, stare i nowe, całe naraz pod jedną blokadą
      (`specMarkCols`); dawniej całe widmo szło od nowa po 16 wierszy prosto w pokazywany bufor i LCD łapał je
      w połowie: kreska pocięta pasami na wysokości linii siatki;
    - serwer: kreska na skali i znacznik w widmie w tej samej kolumnie (`VfoMarkCol`), skala rysowana co do piksela
      (`SmoothingMode.None` + `PixelOffsetMode.Half`; przy wygładzaniu prostokąt od kolumny 250 dawał po pół jasności
      na 249 i 252: pół piksela obok kreski panelu, zmierzone zrzutem panelu), z pominięciem filtrów obrazu
      (`ExactAreas`); ekrany panelu (skaner, pogoda, prąd, ustawienia) bez JPEG i filmu (`TileEncoder.LossyAllowed`,
      tylko lustro i kamera);
    - znacznik w widmie wysyłany zaraz po narysowaniu obrazu, w kolumnie kreski z tego obrazu, a przesunięty bez
      czekania 40 ms między liniami widma: pod palcem obie części idą razem (dawniej widmo ~25 razy/s, skala z obrazem
      ~11 razy/s);
* **linie BW** (krawędzie filtra) o 15% jaśniejsze i przerywane: w wodospadach 4 wiersze z linią, 4 bez (po
  numerze wiersza, więc kreski płyną z wodospadem), na widmie co 4 px (firmware `OPT_WFCODES 5`: bit 7
  szerokości znacznika `MSG_SPECLINE` = przerywany; starszy firmware dostaje ciągłe);
* pasek poziomów reaguje tylko na uchwyty; stan w pasku (SKAN/STOP/ODBIÓR) to przycisk start/stop skanowania
  według stanu samego Oxide (`/api/skan/<r>/przelacz`, rigctld `u SCAN`), bo napis czyta tylko ruch częstotliwości:
  skan zatrzymany na transmisji (ODBIÓR) da się nim zatrzymać;
* strojenie ręczne (czerwona linia, strzałki kanałów, pokrętło, kanał ze strony) strona skanera liczy jako stanie
  w miejscu, a nie skanowanie: stan od razu STOP, strzałki zostają.

### Pasek u góry

| ikona (od lewej) | działanie |
|---|---|
| monitor, **APRS** (celownik GPS), skaner, pogoda, prąd, kamera, ustawienia | ekrany 0, 6, 1, 2, 3, 5, 4 (`OPT_SCREEN 16`; kolejność `BAR_LEFT_ORDER`, ikona APRS `BAR_APRS`) |
| głośnik (MUTE ALL) | wyciszenie całego dźwięku: karta dźwiękowa PC, jak MUTE na stronie skanera (`OPT_MUTEALL 19`, serwer: `POST 127.0.0.1:7793/api/karta/0` lub `1`); czerwona i przekreślona, gdy wyciszone |
| lupa | na lustrze powiększenie 1:1 wokół kursora / cały ekran; na ekranach panelu (od 13.12) obraz ×2, przesuwany palcem, ostro (rysowany od nowa w powiększeniu), wyłącza się przy zmianie ekranu |
| księżyc | **tryb jasny/ciemny całego panelu** (`OPT_DARK 17`, od 28.11; pogoda ma swój) |
| włącznik | wygaszenie ekranu; dotyk budzi. Wygaszony ekran (też samoczynnie, po czasie z ustawień) wstrzymuje serwer (`OPT_PAUSE`, od 7.12): nic nie jest przechwytywane ani wysyłane, po dotyku od razu cały obraz |

Kolory paska idą przez tę samą krzywą co obraz (jasność, kontrast, gamma; `barCol`) i przez tryb
jasny/ciemny (`BAR_BG/BAR_BTN/BAR_FG/BAR_ZOOM`). Przy powiększeniu zamiast IP stoi `zoom NNN%`.

### Ekran ustawień (ikona koła zębatego)

Suwaki (wartość przyjmowana po podniesieniu palca) i przyciski; lista się przewija (palcem po
lewej części albo paskiem z prawej; ruch w pionie zaczęty na suwaku też przewija, suwak zostaje):

| wiersz | zakres |
|---|---|
| Wygaszanie ekranu | 0 (nigdy) – 60 min |
| Sterowanie palcem | dotyk Windows / gładzik |
| Tryb ciemny | wył. / wł. – cały panel (jak księżyc) |
| Wyostrzenie obrazu | 0–60 (powyżej obraz „dzwoni”) |
| Statystyki na pasku | wył. / wł. |
| Jasność | 10–100 % (programowo, krzywa obrazu) |
| Kontrast | −32…+32 |
| Gamma | 0,50–2,00 |
| Dymek skanera | wył., 1–10 s |
| Orientacja ekranu | normalna / 180° / pion 90° w prawo |
| Cena prądu (za kWh) | 0,30–2,50 zł |
| Pogoda: tryb ciemny | wył. / wł. (osobno od trybu panelu) |
| Prąd: *gniazdko* | ukryte / poz. 1…N (1 = lewy górny kafelek, 5 = lewy w drugim rzędzie); od 2.12 lista rozwijana zamiast suwaka: stuknięcie w pole otwiera listę, stuknięcie pozycji ustawia, stuknięcie obok zamyka |

Zapis w `settings.json` serwera (kontrast, gamma, wyostrzenie należą do serwera: panel ich nie
zapisuje, a jego wartości przy łączeniu są ignorowane przez 4 s). To samo jest na stronie www
(niżej).

### Dymek skanera

Gdy radio skanera zatrzyma się na transmisji (stan `tx` w strumieniu zdarzeń strony skanera),
serwer rysuje na tyle sekund, ile ustawiono, dymek z radiem, nazwą kanału i częstotliwością: w
prawym górnym rogu. Każde
radio ma swój dymek: dwa naraz stoją **jeden pod drugim** (2 m nad 70 cm). Szerokość według tekstu
(200–360 px). Dymek przechodzi przez krzywą obrazu (jasność, kontrast, gamma). Pokazuje się na
każdym ekranie oprócz ustawień. W lupie (od 3.12) jedna linia „● 2M kanał częstotliwość” w dolnym
rzędzie paska, **pod suwakiem BW, do prawej krawędzi** (nad skalą częstotliwości; dwa dymki obok
siebie): stan, strzałki i kanał nad nim zostają wolne, a niżej wodospad i widmo rysuje panel. W logu
serwera: `[dymek] ...`.

Na kartach skanera (od 4.12) dymki też stoją w prawym górnym rogu, jak na mirrorze, choć widmo i
wodospad 2 m rysuje tam sam panel i kafle serwera tam nie wchodzą. Serwer wysyła panelowi gotowy
obrazek dymków jako nakładkę (`MSG_OVERLAY` 0x92, pikseli z gotowej klatki, spakowane seriami; od
`OPT_WFCODES` 6): przy nowym dymku, przy jego zniknięciu i co 5 s, dopóki jest (ten sam obrazek
panel pomija). Panel trzyma ją na wierzchu swojego widma i wodospadu; to, co dymek zasłania, ma w
osobnej kopii, w której wodospad przewija się dalej. Kiedy dymek znika, wodospad i widmo są w tym
miejscu całe, bez dziury. Zmiana ekranu, układu skanera (lupa, bufor), obrotu czy nowa sesja kasują
nakładkę na panelu, a serwer wysyła ją wtedy od nowa. Panel ze starszym firmware dostaje dymki jak
dawniej w lewym górnym rogu kart. W pionie serwer rysuje wszystko sam, więc dymki są po prawej bez
nakładki.

### Ekran skanera i bufor I/Q

**Tempo wodospadu przy skanowaniu** (od 4.12.2026, `ScannerWeb.SpectrumFrame`): pełny wiersz to ok.
0,09 s I/Q jednego środka odbiornika, a skaner przestawia środek (`dds`) co 0,05-0,1 s - dawniej każdy
przeskok zaczynał wiersz od nowa i skanujące radio dawało 2-9 nierównych wierszy/s (70CM 2,3/s, przerwy
do 2,5 s) wobec 15/s stojącego. Teraz zegar wierszy liczy próbki także przez przeskoki: co 0,066 s próbek
wychodzi wiersz z transformat, które są (bieżącego środka, min. jedna = ok. 33 ms, albo poprzedniego,
przerwanego przeskokiem - z jego własnym `c`/`v`). Stojące radio bez zmian (pełny wiersz wypada dokładnie
w tym terminie). Postoje krótsze niż ~33 ms nadal nie dają wiersza.

Karty obu radiów: duża nazwa kanału, częstotliwość mniejsza, sygnał, widmo i waterfall (wiersze
`MSG_WFLINE`, przewija panel). Przyciski: START, STOP, NEXT, MUTE (czerwony, gdy wyciszone),
BUFOR. Od 3.12:

* **START zielony, gdy skaner chodzi, STOP czerwony, gdy stoi**; tak samo stan w nagłówku karty i w
  pasku lupy: SKAN zielony, STOP czerwony, ODBIÓR czerwony. Stan skanera mówi sam Oxide (rigctld
  `u SCAN`, w strumieniu zdarzeń `"skanuje"`), bo `"stan"` czyta tylko ruch częstotliwości: skan
  czekający na zajętym kanale wyglądał na zatrzymany;
* **NEXT według stanu Oxide w chwili wciśnięcia** (`/api/skan/<r>/kolejny`): skan chodzi = następny kanał
  i skanuje dalej (NEXT Oxide); skan stoi = następny kanał listy i dalej stoi (przywołanie kanału, jak strzałka
  w lupie). Niebieski, póki palec go trzyma. NEXT strony www i pokrętła działa jak dawniej (NEXT Oxide, który
  zatrzymany skan uruchamia);
* nazwa kanału tylko na jego częstotliwości: Oxide pamięta ostatni kanał po ręcznym strojeniu (strzałki
  idą od niego dalej), ale karta pokazuje wtedy „VFO”, a pasek lupy samą częstotliwość. Między strzałkami
  lupy jedna częstotliwość: nazwa, która ją zawiera („SX 144.775”), stoi sama; przy innej nazwie
  częstotliwość ma stałe miejsce z prawej, a skraca się nazwa;
* krok kanału na stronie skanera: `POST /api/kanal/<r>/nastepny` i `/poprzedni` (słownie, bo liczba w
  tym miejscu to numer kanału, który strona przywołuje); strzałki strony www też go używają (podwójne kliknięcie =
  dwa kroki).

BUFOR otwiera bufor I/Q tego radia (zakładki 2 m / 70 cm), wyglądem jak na stronie skanera www:

* **pasek czasu** od najstarszej sekundy bufora do teraz: znaczniki co godzinę / 10 min / minutę,
  każda transmisja kolorowym odcinkiem (kolor z nazwy kanału, jak `kolor()` w `skaner.html`:
  odcień = (h·31 + znak) mod 360, hsl(h, 85%, 55%)), nazwa w środku, gdy się mieści, biała kreska
  = miejsce odtwarzania; dotknięcie przewija tam;
* **lista wszystkich transmisji** w buforze (z `transmissions.tsv` Oxide, od najstarszej sekundy
  bufora; stan odtwarzacza podaje tylko 80 ostatnich), najnowsze u góry: godzina, czas trwania,
  kolorowa nazwa, częstotliwość; przewijana palcem albo paskiem z prawej; grająca (albo
  najbliższa) w pomarańczowej ramce i sama wraca w widok, gdy odtwarzanie przejdzie do następnej;
  dotknięcie przewija do niej;
* przyciski POPRZ., −10 s, GRAJ/PAUZA, +10 s, NAST., NA ŻYWO.

Każde odtworzenie otwiera słuchanie przez stronę skanera (`/api/bufor/dzwiek`): usługa skanera
włącza odtwarzacz i wycisza jego głośniki w Oxide, a dźwięk gra `PcmPlayer` (winmm) tylko na
karcie, na której gra Oxide (nigdy na domyślnej: komputer ma karty w torach nadawczych radia).
Słuchanie kończy się przyciskiem ↩ SKANER albo 5 s po wyjściu z ekranu skanera.

## Tryb jasny / ciemny, od 28.11.2026

Księżyc (albo wiersz „Tryb ciemny”) przełącza **cały panel**: ekrany skanera, prądu, kamery i
ustawień oraz pasek. Serwer rysuje ekrany jak zawsze, a w trybie jasnym przepuszcza gotowy obraz
przez odwrócenie z obrotem barw o 180° (`PanelScreens.Lighten`): tło jasne, tekst ciemny, kolory
zachowują odcień. Ciemne zostają widmo i wodospad skanera (`ScannerScreen.DarkAreas`) i obraz
kamery. Pasek przełącza firmware. Pogoda ma własny tryb (jej wysuwany pasek, wiersz „Pogoda: tryb
ciemny”).

## Orientacja ekranu i powiększenie

* **180°**: serwer obraca obraz, panel rysuje pasek na dole odwrócony, obraca dotyk i wiersze
  waterfalla (`OPT_ROTATE 20` = 1).
* **Pion 90° w prawo** (`OPT_ROTATE` = 2): cały pulpit pomniejszony (×0,56) i obrócony, czarne pola
  nad i pod; pasek zostaje na fizycznie górnych wierszach (bok dla patrzącego), ikony obrócone,
  bez statystyk; dotyk przelicza serwer (`FromPortrait`); waterfall rysuje serwer.
* **Powiększenie** (dwa palce / lupa): podgląd **płynnie dogania** kursor (stała czasowa 0,25 s,
  najwyżej 600 px panelu na sekundę), zamiast skakać razem z nim; w czasie ruchu widoku cały obraz
  idzie jako film (szybciej), po zatrzymaniu wraca ostry.

## Prąd (gniazdka Tuya), od 27.11.2026

Ekran **prąd**: belka SUMA (W, A, dziś kWh, zł / miesiąc; dotknięcie = karta SUMA z wykresem 24 h,
udziałami i suwakiem ceny), kafelki gniazdek (W, A, V, wykres 24 h, dziś i miesiąc w kWh i zł;
zielona kropka = gniazdko włączone, „offline” / „co 3 min” tylko gdy odbiega od zwykłego
odczytu). Więcej niż 8 kafelków przewija się (palcem albo paskiem); lista „Ten miesiąc —
urządzenia” na karcie SUMA też (od 4.12.2026: wiersze min. 19 px, ponad 9 urządzeń pasek po prawej,
palec w górę / w dół na liście albo na pasku; po otwarciu karty od góry). Dotknięcie kafelka = karta
gniazdka: odczyty, szacunek na 30 dni, włącz / wyłącz (wyłączenie z potwierdzeniem), wykresy 24 h
i 30 dni.

**Gniazdka wpięte w inne** (od 4.12.2026, np. gniazdko pomiarowe wpięte za innym gniazdkiem pomiarowym):
na stronie ustawień (port 7804, sekcja „Zasilanie”) przy każdym gniazdku „ze ściany” albo „wpięte
w: …” (`PlugParents` w settings.json; pętla odrzucana). Kafelki, karty gniazdek i „Ten miesiąc —
urządzenia” bez zmian - każde gniazdko swój pomiar. Sumy (belka SUMA, karta SUMA: W, A, kWh, zł,
średnia, wykres „Moc wszystkich”) liczą wpięte gniazdko tylko wtedy, gdy żadne nad nim w łańcuchu
nie ma odczytu: W i A - gdy tamto jest offline, wykres - w minutach bez jego wartości; kWh / zł
zawsze bez wpiętego (jego energia jest w liczniku tamtego).

**Osuszacze** (od 4.12.2026, dwa Anslut 20 L, kategoria Tuya `cs`): kafelki między gniazdkami, bez
watów (nie mierzą mocy; nie liczą się do SUMY): wilgotność w pomieszczeniu (duża), temperatura,
ustawiona wilgotność, wentylator, wykres wilgotności 24 h, tryb i timer (wyłączony: „wyłączony”),
usterki (FULL = „PEŁNY ZBIORNIK”). Karta osuszacza: wilgotność docelowa − / + (30–80 % co 5;
polecenie idzie 0,8 s po ostatnim stuknięciu), wentylator wolno / szybko, „Wyłącz po”: „nie” i
− / + co 1 h (1–24 h, też 0,8 s po ostatnim stuknięciu; − od 1 h = nie), włącz / wyłącz
(wyłączenie z potwierdzeniem), wykres wilgotności 24 h z linią celu, **tryb** ciągły / auto /
nocny (`mode`: Continuities / Auto / Sleep), usterki. Stuknięte ustawienie widać od razu (do
20 s, aż stan je potwierdzi). Osuszacze zrywają każde połączenie w sieci domowej (przyjmują je i
od razu resetują), więc idą przez chmurę: odczyt co 3 min (zbiorczy, razem z gniazdkami poza
siecią), polecenia od razu i odczyt sprawdzający 4 s po każdym. Trybu i timera ponad 3 h nie ma
w standardowych instrukcjach chmury (tylko w modelu urządzenia): tryb nie przychodzi w odczycie
zbiorczym, czyta go osobne zapytanie („shadow”, jedno na osuszacz) przy starcie programu, po
otwarciu karty (`odswiez <id>`, najwyżej co 30 s) i po każdym poleceniu - wybór użytkownika
zamiast odczytu co 15 min (limit darmowego planu Tuya); ustawiany przez shadow
(`/v2.0/cloud/thing/<id>/shadow/properties/issue`). Polecenie programu: `ustaw <id> <kod> <json>`
- tylko `switch`, `dehumidify_set_value`, `fan_speed_enum`, `countdown_set`, `mode` i tylko
wartości z modelu / mapy urządzenia (reszta: „nie wolno”).

**Ostrzeżenie o chmurze Tuya** (od 4.12.2026): każde zapytanie do chmury idzie przez
`cloud_call`, który zapisuje wynik w `tuya-stan.json` pod `cloud` (`warn`, `kind`, `msg`,
`since`). Rodzaje: `limit` (wyczerpany miesięczny limit zapytań), `plan` (wygasł darmowy plan
projektu), `siec` (brak odpowiedzi, wyjątek - najpierw, bo „Max retries exceeded” z requests to
nie limit), `inny` (tinytuya: brak tokenu, nieczytelna odpowiedź). Odmowa dotycząca jednego
urządzenia (brak uprawnień do niego, wartość, której nie przyjmuje) się nie liczy. Ostrzeżenie
włącza się od razu dla limitu i planu, dla reszty po 3 nieudanych z rzędu; gaśnie po pierwszym
udanym zapytaniu. Na panelu: kafelki urządzeń idących przez chmurę (i osuszaczy) mają czerwony
napis zamiast „co 3 min” („limit chmury”, „plan wygasł”, „brak chmury”, „błąd chmury”), nagłówek
karty dłuższy, a karta osuszacza wyjaśnienie zamiast usterek (przy wygasłym planie z drogą do
przedłużenia: platform.tuya.com → Cloud → Cloud Services → IoT Core → View details → Extend).
Brak tokenu (program uruchomiony bez internetu) - o nowy co 5 min (tinytuya sama nie pyta drugi
raz, chmura była martwa do restartu programu).

**Przypomnienie o przedłużeniu planu Tuya** (od 4.12.2026): API Tuya nie podaje daty końca
darmowego planu (IoT Core + „Cloud Develop Base Resource Trial”), więc serwer trzyma ją w
`tuya-plan.json` (`{"koniec": "yyyy-MM-dd HH:mm:ss"}`, wpisywany ręcznie z daty na stronie Tuya; bez
pliku nie ma przypomnienia). Od **7 dni przed końcem** nad kafelkami ekranu Prąd jest złoty pasek („kończy się za N
dni”), po terminie czerwony („wygasł”); dotknięcie otwiera kartę z drogą do przedłużenia i
przyciskiem „przedłużone +6 mies.” (pyta jeszcze raz, pokazując nową datę). Po „tak” data idzie o
6 miesięcy (Tuya przedłuża dokładnie o pół roku) i pasek znika do następnego
razu. Przycisk jest tylko, gdy pasek się pokazuje - drugie dotknięcie nie doda kolejnego pół roku.
Inna data na stronie Tuya: wpisać ją w `tuya-plan.json` (serwer czyta plik przy starcie).

**Usuwanie gniazdka** (od 12.12.2026): na ekranie ustawień, na liście miejsc gniazdka na ekranie prądu, pod
ostatnim miejscem jest „usuń”. Najpierw pyta („Usunąć …?”: „nie, zostaw” / „tak, usuń”; bez odpowiedzi przez
60 s albo po stuknięciu obok listy nic się nie dzieje). Po „tak” gniazdko znika z ekranów od razu (jego karta się
zamyka, gniazdka wpięte w nie przechodzą „ze ściany”), a `poller.py` dostaje `usun <id>`: zapisuje urządzenie
w `usuniete.json` razem z jego energią i historią 24 h (da się je przywrócić) i uruchamia się od nowa bez niego.
Kafelka UPS-a ani drukarki nie da się usunąć (to nie gniazdka konta Tuya), można je tylko ukryć.

Odczyty robi `tuya\poller.py` (uruchamiany przez serwer, **także gdy panel jest wyłączony**, od
28.11; jedna kopia, blokada UDP 127.0.0.1:7801, która jest też kanałem poleceń):

* gniazdka w sieci domowej **co 5 s**, równolegle; po każdym odczycie prośba o świeży pomiar
  (`UPDATEDPS`: bez niej gniazdka Tuya podają stare W/A/V);
* starsze gniazdka (protokół 3.3) na **jednym stałym połączeniu**
  (nowe połączenie co 5 s zawieszało je po ok. godzinie); wiadomości, które gniazdko wysyła samo,
  są odbierane wszystkie w każdym obiegu;
* gniazdko, które przestało odpowiadać, idzie przez chmurę Tuya (co 3 min; darmowy limit nie
  pozwala częściej) i wraca do sieci domowej samo: z ogłoszeń UDP 6666/6667/7000 (starsze gniazdka)
  albo z próby ostatniego adresu co 30 s (nowsze, protokół 3.5, nie ogłaszają się); próba liczy
  się tylko wtedy, gdy port 6668 przyjmie połączenie i je trzyma (od 4.12: osuszacze przyjmowały
  i resetowały, a sam „connect” wracał je do sieci co 15 s, by znów trzy razy zawieść);
* energia = całka mocy (trapezy) w `tuya-energia.json`; historia minutowa 24 h w
  `tuya-historia.json` (osuszacze: wilgotność w `tuya-wilgotnosc.json`); stan w `tuya-stan.json`
  (osuszacze pod `dehumidifiers`); log `tuya.log` (wszystko w
  `%LOCALAPPDATA%\ws-monitor-serwer`);
* lista urządzeń i klucze: `tuya\urzadzenia.py` (chmura → `urzadzenia.json`; urządzenie dodane
  w aplikacji od nowa rozpoznaje po MAC); dane projektu chmury w `tuya.txt` (**nie udostępniać**).

Pomocnicze skrypty w `tuya\`: `nasluch.py` (kto się ogłasza w sieci), `sonda.py`, `kamera_*.py`.

## Kamera, od 27.11.2026

Ekran **kamera** (ikona kamery): obraz z kamery Tuya (192.168.0.46) przez RTSP
`rtsp://<ip>:8554/profile1` (640×360; `/profile0` = 1280×720), dekodowany przez
`tools\ffmpeg\ffmpeg.exe` tylko wtedy, gdy ekran jest otwarty (opóźnienie ok. 0,3 s). Jeśli kamera
żąda loginu (zależnie od firmware i ustawienia ONVIF w aplikacji), wpisz `kamera_login`
i `kamera_haslo` w `tuya.txt`; bez nich adres jest bez loginu. ffmpeg ma limit 5 s na odpowiedź,
więc po zaniku sieci sam kończy i serwer łączy się ponownie. ONVIF (6688) wymaga loginu i nie jest
używany do obrazu. Strzałki (przytrzymaj =
obrót, puść = stop; DP 119/116) i przełączniki: prywatność 105, noktowizja 108 (auto/wył./wł.),
dioda 101, śledzenie 161, obrót obrazu 103 - przez `poller.py` (sieć lokalna, a gdy nie odpowiada,
chmura).

**Sterowanie „od pierwszego dotknięcia”** (od 12.12.2026): kamera po dłuższej ciszy w sieci domowej przestaje
odpowiadać na pierwsze polecenia, a pierwsza próba czekała na odpowiedź tak długo, że strzałki ruszały dopiero
po kilku stuknięciach. Teraz `poller.py` pamięta, czy kamera odpowiada w sieci domowej: gdy nie, polecenie idzie
od razu przez chmurę, a w tle (osobne połączenie, nie wstrzymuje poleceń) najwyżej co 10 s sprawdza, czy sieć
domowa wróciła. Wejście na ekran kamery (po co najmniej 5 s poza nim) wysyła `kamera_sprawdz`, więc sprawdzenie
jest gotowe, zanim padnie pierwsze stuknięcie. W `tuya.log`: `kamera <dp>=<wartość>: lan|chmura, N ms, odpowiedź`.

## Mini kamera, od 7.12.2026

Druga kamera: mała kamera Wi-Fi na baterii (typu „A9”, aplikacja Linklemo, platforma XC Things, 640×480 MJPEG,
ok. 8 kl./s). Obraz i dźwięk idą prosto z niej w sieci domowej, bez aplikacji, konta i chmury (`MiniCam.cs`,
protokół PPRPC na porcie 20190, opisany na podstawie otwartych projektów DevLn/aiopprpc i
IvanFogel/ino-a9-local-bridge; ta kamera dzieli każdą klatkę na ok. 7 pakietów, które serwer skleja). Router
nie wpuszcza jej do internetu. Adres: `mini_kamera_ip` w `tuya.txt` albo w `ustawienia kamery.txt`.

Na ekranie kamery mała kamera jest dużym obrazem 4:3, a kamera Tuya małym obrazem z prawej (stuknięcie zamienia
je miejscami). Pod małym obrazem: obrót o 180° i noktowizja (zawsze / wyłączona / automatycznie) tej kamery oraz
**nagrania z jej karty SD**: oś czasu z przewijaniem (skok o 5 min), odtwarzanie od wybranej chwili. Kamera
obsługuje jednego widza naraz. Od 9.12 serwer trzyma połączenie z nią przez cały czas, gdy jest włączona (pilnuje
ruchu, niżej), a ekran z niego korzysta. „Wyłącz” na jej ekranie wyłącza szukanie jej w sieci (wtedy dostaje ją
aplikacja w telefonie), a jej mały obraz staje się przyciskiem, który ją włącza z powrotem (`mini-kamera.txt`). Kamera stoi na ładowarce: na baterii śpi i budzi się tylko dla swojej aplikacji.

### Nagrywanie ruchu przez serwer (od 9.12.2026)

Sama kamera nie umie nagrywać tylko ruchu: jej karta nagrywa cały czas (w kółko, ok. dwie godziny), plan
nagrywania i nagrania „po zdarzeniu” ignoruje, a jej alarm ruchu idzie tylko do chmury producenta. Dlatego ruchu
pilnuje serwer (`CameraScreen.Ruch.cs`), cały czas, gdy kamera jest włączona (także przy zgaszonym panelu):

* ok. 2,5 razy na sekundę najnowsza klatka, zmniejszona do 80×60 w odcieniach szarości, jest porównywana z tłem,
  które wolno nadąża za obrazem; zmiana jasności całego obrazu (naświetlanie, przygasająca lampa, przełączenie
  noktowizji) jest najpierw odejmowana;
* ruch = piksele zmienione o ponad 16 poziomów szarości na co najmniej 1,2 % obrazu, dwa razy z rzędu (zmierzone
  9.12: spokojny obraz do 0,08 %, machnięcie ręką 15–29 %);
* wtedy zaczyna się klip z dźwiękiem: 5 s sprzed ruchu (trzymane w pamięci) i do 30 s po ostatnim ruchu,
  najwyżej 10 min na plik — `ruch yyyy-MM-dd HH.mm.ss.mp4` w `Documents\Nagrania mini kamery\ruch` (ffmpeg);
* chwile ruchu idą do `mini-ruch.txt`: pomarańczowe znaczniki na osi czasu nagrań z karty i wiersz „ruch: dziś”
  na panelu; klipy starsze niż 30 dni są kasowane.

Wszystkie te liczby (włączone / wyłączone, próg %, różnica poziomów, sekundy przed i po, najdłuższy klip, dni
trzymania, adres kamery) są w zwykłym pliku tekstowym obok nagrań, `ustawienia kamery.txt`, z objaśnieniem przy
każdej linii. Brakujący plik serwer tworzy sam, a zmiany czyta do 5 s po zapisaniu.

## Strona ustawień serwera (port 7804), od 27.11.2026

`http://<serwer>:7804/` (i sekcja na stronie panelu): wiersze ekranu ustawień panelu (zmiana jak
dotknięcie na panelu), lista urządzeń Tuya z miejscem na ekranie prądu i skąd jest odczyt, oraz
**„Szukaj nowych urządzeń”**: pobiera z chmury urządzenia dodane w aplikacji Tuya (z kluczami),
uruchamia `poller.py` od nowa, a ten sam znajduje je w sieci domowej. API: `GET /api/ustawienia`,
`POST /api/ustaw` (`row`, `value`), `POST /api/szukaj`. Bez logowania, jak strona panelu - tylko
sieć lokalna (reguła zapory programu: LocalSubnet). Od 12.12.2026 strona (i strona samego panelu) stoi na
środku okna przeglądarki na komputerze; na telefonie wypełnia ekran jak dotąd. U góry strony serwera jest, jak na
stronie panelu, link **„Podgląd ekranu panelu”** (prowadzi do `/ekran`), a pod nim sekcje UPS i drukarki.

## Panel w przeglądarce (`/ekran`), od 12.12.2026

![Panel w przeglądarce](images/web-panel-mirror.png)

`http://<serwer>:7804/ekran` pokazuje panel w przeglądarce i pozwala go obsługiwać myszą (`PanelWeb.cs`):

* u góry pasek panelu, rysowany przez stronę tak jak rysuje go firmware (ikony ekranów, który ekran jest
  otwarty, tryb ciemny, dźwięk, lupa);
* pod nim obraz dokładnie taki, jaki serwer wysyła panelowi (JPEG, najwyżej ok. 11 na sekundę, i tylko wtedy,
  gdy jakaś strona patrzy: po 6 s bez pytań serwer przestaje je robić);
* gdy panel pokazuje swój własny ekran skanera na całą szerokość (serwer niczego wtedy nie wysyła), zrzut
  z samego panelu (jego `/api/screen.bmp`, ok. co 0,8 s).

Kliknięcie, przytrzymanie, przeciągnięcie i kółko myszy idą do panelu jako palec testowy (jego
`POST /api/touch`), więc przechodzą przez całą jego obsługę dotyku: pasek (ekrany, księżyc, dźwięk, lupa,
wygaszenie) działa jak na szybie, zgaszony ekran się budzi, a ekrany panelu i lustro Windows biorą to za
palec. Firmware nie trzeba było zmieniać.

Na telefonie trzymanym pionowo strona wygląda jak dotąd. Obrócony poziomo pokazuje tylko panel (bez suwaka jasności
i stopki); pierwsze dotknięcie w poziomie włącza pełny ekran i nie idzie do panelu. Po obróceniu z powrotem do pionu
pełny ekran się wyłącza.

## Podświetlenie wciskanych przycisków, od 12.12.2026

Przycisk, który trzyma palec, świeci na niebiesko, jak NEXT skanera i przełączniki kamery: na ekranie prądu
(przyciski wszystkich kart, nie kafelki), na ekranie ustawień, na pasku pogody i przy przełącznikach kamery
(`PressLight.cs`). Pod palcem może leżeć kilka przycisków naraz (np. pytanie nad przyciskami karty): świeci ten
narysowany ostatni, czyli widoczny na wierzchu. Po puszczeniu świeci jeszcze 250 ms, żeby było widać też krótkie
stuknięcie; gaśnie, gdy palec odjedzie o 30 px, przewinie listę albo trzyma za długo jak na stuknięcie.

## UPS, od 12.12.2026

![Ekran prądu z kafelkiem UPS-a i drukarki](images/power-ups-printer.png)

UPS (APC Smart-UPS) stoi przed drukarką 3D, za gniazdkiem Tuya, które włącza go tylko na czas druku (sam bierze
ok. 30 W). Czyta go `ups\ups.py` przez serwer NUT na routerze (UPS na USB routera), uruchamiany przez serwer jak
`poller.py`; jedna kopia naraz (blokada i kanał poleceń: UDP 127.0.0.1:7806), strona i API na porcie 7807.

* Gniazdko wyłączone: UPS-a nie odpytuje wcale (czyta tylko `tuya-stan.json`, który `poller.py` pisze co 5 s).
* Gniazdko włączone: szuka UPS-a i potem co 5 s zapisuje stan, minuty historii, statystyki sesji i zdarzenia
  (`ups-stan.json`, `ups-historia.json` — 30 dni, `ups-sesje.json`, `ups-zdarzenia.json`, `ups.log`; wszystko
  w `%LOCALAPPDATA%\ws-monitor-serwer`).
* Gniazdko wyłączone, UPS na baterii: przez chwilę mierzy spadek napięcia baterii pod obciążeniem (do oceny
  baterii) i wysyła `shutdown.return` — UPS usypia (0 W, bateria się nie rozładowuje) i sam włącza wyjście po
  ponownym włączeniu gniazdka. **Tylko** gdy gniazdko świeżo (w sieci domowej) wyłączono **i** UPS jest na
  baterii; zanik prądu przy włączonym gniazdku to zdarzenie, nigdy powód do usypiania, a nieznany stan gniazdka
  też nie. Gniazdko włączone w trakcie usypiania = `shutdown.stop` (drukarka nie dostaje cyklu wył./wł.).

Na ekranie prądu UPS ma swój kafelek obok swojego gniazdka (naładowanie, zapas czasu, jego obciążenie; miejsce
i ukrycie jak u gniazdka). Karta: z lewej odczyty (sieć, wyjście A / V / Hz, bateria: naładowanie, napięcie,
temperatura, zapas czasu, ostatnia przyczyna przejścia na baterię) i włącz / wyłącz gniazdka, z prawej cztery
zakładki:

| | |
|---|---|
| ![Wykresy](images/ups-card-charts.png) | ![Historia](images/ups-card-history.png) |
| **Wykresy**: napięcie sieci, moc drukarki obok mocy pobieranej z gniazdka (różnica = straty samego UPS-a), naładowanie, napięcie i temperatura baterii; sesja, 24 h, 7 albo 30 dni | **Historia**: sesje druku, ile zużył sam UPS, ocena baterii (z jej testów i z czasu pracy) i zdarzenia |
| ![Polecenia](images/ups-card-commands.png) | |
| **Polecenia**: testy baterii (szybki, głęboki), test diod i brzęczyka, wyjście wł. / wył. / restart, uśpij; ryzykowne pytają drugi raz, jak wyłączenie gniazdka | **Ustawienia**: czułość na zakłócenia sieci, alarm dźwiękowy (wł. / wył. / wycisz), wyciszanie alarmu przy zamierzonym usypianiu, niska bateria (zostało sekund, poziom %) i poziom ostrzeżenia |

Polecenia i ustawienia są sprawdzane z tym, co UPS sam zgłasza (`LIST CMD`, `LIST RW`, `LIST ENUM`,
`LIST RANGE`); testy tylko przy zasilaniu z sieci. Bez powiadomień i bez wstrzymywania druku (decyzja autora).
To samo jest na stronie panelu (sekcja UPS, zwinięta do jednego wiersza stanu) i na `http://<serwer>:7807/`.

![UPS na stronie www](images/web-ups.png)

Ustawienia: `ups\ups.txt` (wzór `ups\ups.txt.przyklad`: adres i port serwera NUT, nazwa UPS-a, loginy
`monitor` i `admin`, `gniazdko` = nazwa gniazdka z aplikacji Tuya albo jego id; **nie udostępniać**) oraz
`ups_gniazdko` w `tuya.txt` (to samo gniazdko, dla serwera). Testy: `python -X utf8 ups\test_ups.py`.

## Drukarka 3D (Prusa), od 12.12.2026

| | |
|---|---|
| ![Karta drukarki](images/printer-card.png) | ![Wykresy drukarki](images/printer-card-charts.png) |

Prusa MK3S+ podłączona do USB routera, obsługiwana przez most prusa-wifi na routerze (osobny program, nie ma go
w tym repozytorium: przyjmuje pliki z PrusaSlicera, kopiuje je na kartę drukarki i drukuje z niej albo przez
USB). Na ekranie prądu kafelek „Prusa — wydruk” obok gniazdka drukarki: postęp, czas do końca, dysza i stół.
Odczyt tylko wtedy, gdy widać ekran prądu (albo ustawienia): co 3 s, a przy otwartej karcie co 1,5 s.

Karta: z lewej odczyty (stan, temperatury z zadanymi, moc gniazdka), z prawej zakładki:

* **Wydruk**: plik, postęp, czas do końca i godzina końca; pauza / wznów i anulowanie (pyta), a w czasie
  kopiowania pliku na kartę drukarki — przerwanie kopiowania;
* **Sterowanie**: pauza / wznów / anuluj, grzanie pod materiał (PLA, PET, FLEX, ASA, ABS) i wyłączenie grzania,
  bazowanie osi, wyłączenie silników, rozłączenie drukarki;
* **Karta SD**: pliki z karty drukarki, najnowsze u góry, przewijane palcem; stuknięcie drukuje (po pytaniu);
* **Wykresy**: dysza i stół (przerywana linia = temperatura zadana) i moc gniazdka — sesja, wydruk albo 24 h;
* **Konsola**: ostatnie wiersze, które drukarka wysłała.

To samo na stronie panelu (sekcja drukarki, `PrusaWeb.cs`: `/prusa.js` i `/api/prusa/*` na porcie 7804).

![Drukarka na stronie www](images/web-printer.png)

Ustawienia w `tuya.txt`: `prusa_adres` (adres mostu) i `prusa_gniazdko` (nazwa gniazdka drukarki z aplikacji
Tuya albo jego id).

## Ekran APRS, od 13.12.2026

Uproszczony podgląd stacji APRS z tego samego komputera, tak jak ekran skanera jest uproszczonym SDR Oxide.
Programem stacji zostaje APRSBox: serwer tylko czyta jego bazę (`data\aprsbox.db`, SQLite przez `winsqlite3.dll`,
tylko do odczytu) i jego pliki (`AprsData.cs`, `AprsDb.cs`). Folder APRSBox: `aprsbox_folder` w `tuya.txt`.

| zakładka | co pokazuje |
|---|---|
| Mapa | warstwy włączone w APRSBox (kafelki najpierw z jego pamięci na dysku, potem z pamięci serwera `%LOCALAPPDATA%\ws-monitor-serwer\aprs-kafelki`, na końcu pobrane; warstwa wysokości malowana jak w APRSBox, gdy jej kafelka brak); zoom dwoma palcami, dwuklik = przybliżenie w tym miejscu, przytrzymanie = oddalenie (w podglądzie www myszą tak samo, dwa palce też); ⌖ = widok domyślny jak w APRSBox (własna stacja, zoom 11), przełącznik warstw, filtr źródła (wszystko / 2 m / LoRa / APRS-IS); stuknięcie stacji otwiera kartę: którędy doszła, ścieżka, odległość i kierunek, ruch, pogoda, QSY, komentarz, status. Obok mapy: łącza Direwolf / LoRa / APRS-IS, lampki nasłuch / nadawanie, mały wodospad, echo ostatniego beaconu, liczniki, ostatnie pakiety i **Beacon teraz** |
| Pakiety | ramki jak w oknie Direwolfa (RX, TX, powtórzone przez digi, LoRa, APRS-IS) z filtrem źródła, przewijane w pionie i w poziomie; stuknięcie wiersza otwiera kartę stacji na mapie |
| Widmo | duże lampki NASŁUCH / NADAWANIE i wodospad 0–3000 Hz z pasmem 1200/2200 Hz, jak w Audio PTT |
| Wiadomości | rozmowy i wiadomości z APRSBox, najnowsze na górze; nieprzeczytane liczone tak jak w APRSBox. Rozmowa otwarta na panelu lub w podglądzie www (0,4 s) jest przeczytana także w APRSBox: jego własne `mark_conversation_read` przez Pythona z `.venv` APRSBox (`aprs-beacon.py read`, `AprsBeacon.cs`); panel pokazuje to od razu, nie czekając na zapis |
| Raporty | dobowe i miesięczne raporty dziennika APRS (`data\dziennik`), ◀ ▶ między nimi. Zakładka świeci na pomarańczowo, gdy jest nowy raport; przeczytanie gdziekolwiek (panel, www, APRSBox) ją gasi — `[journal] read_daily / read_monthly` w `config\desktop.ini` APRSBox, zapis przez jego QSettings (`aprs-beacon.py journal`); APRSBox odświeża swoją ikonę dziennika co 10 s |

**Ślady i ścieżki RF** są przeniesione z mapy APRSBox (jej `map_service`, `map_page`, `rf_paths`) i biorą jej ustawienia
z `config\desktop.ini` (sekcja `[map]`): ślady i ich okres („Historia ruchu”), godzinę obiektów (na mapie są stacje
słyszane w tym czasie), ścieżki RF, ich okno i RF / APRS-IS. Zmiana w APRSBox jest na panelu po około 20 s. Ślad: ostatnie
8000 ramek, najwyżej 60 miejsc na stację i interfejs, kolor stacji jak w APRSBox, kropka w każdym miejscu. Ikona stacji ze
śladem stoi na najnowszym miejscu śladu; stacja niesłyszana od 30 min jest szara. Ścieżki: zielona — ostatni odcinek do
własnej stacji, bursztynowa — odcinek do digi, turkusowa — stacja usłyszana przez iGate (APRS-IS); przerywana — przez digi
o nieznanym położeniu; linie mają 90 % krycia. Stuknięta stacja ma swoją grubszą linię (bez cienia, to samo krycie).
Sprawdzone na kopii bazy z kodem samego APRSBox: te same ślady, odcinki ścieżek i położenia stacji. Jasne warstwy
(OpenStreetMap, OpenTopoMap, CARTO jasna) są przyciemnione o 15 %.

**Dźwięk i PTT**: karta z `ADEVICE` w `direwolf.conf` (obok działającego `direwolf.exe`), 12 kHz, FFT i paleta jak w
Audio PTT (`AprsAudio.cs`); stan nadawania to linia DTR portu z `PTT` w `direwolf.conf`, odczytana przez kopię uchwytu
Direwolfa do tego portu — portu nie otwiera (`AprsPtt.cs`). Dźwięk, PTT i odczyt bazy działają tylko przy widocznym
ekranie (i 5–10 s po nim). Poza nim serwer co 10 s sprawdza tylko nowe wiadomości do własnej stacji: taka wiadomość
pokazuje na innych ekranach niebieski dymek (nadawca i treść) przez 30 s.

**Wodospady APRS rysuje panel** (`OPT_WFCODES 7`, jak wodospady skanera: kody poziomu + tablica kolorów). Serwer
wysyła wiersz co 51,25 ms (krok FFT 615 próbek przy 12 kHz = 19,5 wiersza/s, prosto z wątku przechwytywania dźwięku).
Panel trzyma je w kolejce (16 wierszy) i zadanie `wfPresentTask` rysuje cały następny wodospad do bufora, którego
nie widać, a przy co drugim odświeżeniu LCD (25,6 ms) przełącza na niego ekran: każdy wiersz stoi dokładnie dwa
odświeżenia, bez rwania. Prostokąty wodospadów leżą na całych kafelkach 16 px (mały 592,80 208×48, duży 0,80 800×320).
W podglądzie www wodospad rysuje przeglądarka (`GET /api/panel/wodospad?od=N`, kanwa nad obrazem, płynne przesuwanie).

**Powrót na ekran APRS**: panel przy wyjściu zapamiętuje jego obraz (PSRAM, kopia po wysłaniu `OPT_SCREEN`, żeby
nie opóźniać nowego ekranu) i przy powrocie od razu go pokazuje; serwer i tak przysyła cały obraz, więc to, co się
zmieniło, dochodzi w ułamku sekundy. Do tego czasu panel wyrzuca pakiety poprzedniego ekranu (`g_skipOld`, aż do
pakietu z `DG_FLAG_REPAINT`, najwyżej 0,5 s).

**Pakiety obrazu niosą numer ekranu** (od 13.12): `DG_FLAG_SCREEN 0x80 | ekran << 4` w bajcie flag każdego DATA i FILM.
Panel wyrzuca to, co było rysowane dla ekranu, którego już nie pokazuje (licznik `rxOtherScreen` w `/api/state`), a
serwer nie wysyła klatki, jeśli ekran zmienił się w trakcie jej rysowania. Wcześniej obraz skanera potrafił przyjść jako
„cały nowy obraz” i pół ekranu APRS było skanerem. Wodospady, linie widma i dymki idą TCP osobną kolejką: po zmianie
ekranu serwer wyrzuca z niej zaległości i wysyła w niej znacznik `MSG_OPTACK OPT_SCREEN = ekran`; panel od przełączenia
do znacznika (zwykle < 0,1 s, najwyżej 3 s) nie rysuje żadnych wodospadów (`g_wfWait`, `wfWaitMaxMs`). Cały obraz
(nowy ekran, odświeżenie) idzie w kolejności ekranu, od góry — w kawałkach pakowanych według rozmiaru przychodził
rozrzuconymi kwadratami.

**Pomiar przełączeń**: log serwera ma przy każdej zmianie linię `[ekran] a->b: znacznik po … ms, rysowanie … ms,
pierwsza klatka … ms, cały obraz … ms (n klatek, kB)`, a `/api/state` panelu pole `sw` — ostatnie 8 przełączeń:
`[z, na, zapis obrazu APRS µs, przywrócenie µs, całe przełączenie µs, pierwszy pakiet nowego ekranu ms, odrzucone pakiety]`.

**Beacon teraz**: pierwsze stuknięcie pyta (czerwony przycisk przez 5 s), drugie wkłada beacon do kolejki APRSBox
(`enqueue_beacon_job` przez Pythona z `.venv` APRSBox, `AprsBeacon.cs`); potem 10 s przerwy. Serwer niczego nie nadaje sam.

Zużycie: mapa APRS kosztuje około 1 punktu procentowego procesora więcej niż lustro.

## Kopia zapasowa

`scripts\kopia-zapasowa.ps1` robi zip z projektem (bez `bin`, `obj`, `firmware\build`, pobranego
zipu ffmpeg) i danymi serwera (`settings.json`, energia i historia Tuya, bez logów) do
`Desktop\RADIO\moje programy zipy`. Zip zawiera klucze Tuya: **nie udostępniać**.
