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

## Testy bez płytki

```powershell
ws-monitor-serwer --selftest 30     # kodek na własnym pulpicie, niezależnym dekoderem
ws-monitor-serwer --udpsim 8        # kanał UDP ze stratami na wirtualnym zegarze
py -3 tools\fake_panel.py --port 7798 --zoom 2.5 --save test.png
```

`fake_panel.py` łączy się z serwerem jak panel 800×448, dekoduje obraz tak jak firmware i
zapisuje go do PNG; `--zoom` wykonuje gest dwoma palcami i zapisuje obraz po nim oraz po
„Cały ekran”. Dotyku do Windows nie wysyła.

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

### Pasek u góry

| ikona (od lewej) | działanie |
|---|---|
| monitor, skaner, pogoda, prąd, **kamera**, ustawienia | ekrany 0, 1, 2, 3, 5, 4 (`OPT_SCREEN 16`; kolejność `BAR_LEFT_ORDER`) |
| głośnik (MUTE ALL) | wyciszenie całego dźwięku: karta dźwiękowa PC, jak MUTE na stronie skanera (`OPT_MUTEALL 19`, serwer: `POST 127.0.0.1:7793/api/karta/0` lub `1`); czerwona i przekreślona, gdy wyciszone |
| lupa | powiększenie 1:1 wokół kursora / cały ekran |
| księżyc | **tryb jasny/ciemny całego panelu** (`OPT_DARK 17`, od 28.11; pogoda ma swój) |
| włącznik | wygaszenie ekranu; dotyk budzi |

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
| Prąd: *gniazdko* | ukryte / poz. 1…N (1 = lewy górny kafelek, 5 = lewy w drugim rzędzie) |

Zapis w `settings.json` serwera (kontrast, gamma, wyostrzenie należą do serwera: panel ich nie
zapisuje, a jego wartości przy łączeniu są ignorowane przez 4 s). To samo jest na stronie www
(niżej).

### Dymek skanera

Gdy radio skanera zatrzyma się na transmisji (stan `tx` w strumieniu zdarzeń strony skanera),
serwer rysuje na tyle sekund, ile ustawiono, dymek z radiem, nazwą kanału i częstotliwością: w
prawym górnym rogu, na ekranie skanera w lewym górnym (waterfalle rysuje tam sam panel). Każde
radio ma swój dymek: dwa naraz stoją **jeden pod drugim** (2 m nad 70 cm). Szerokość według tekstu
(200–360 px). Dymek przechodzi przez krzywą obrazu (jasność, kontrast, gamma). Pokazuje się na
każdym ekranie oprócz ustawień. W logu serwera: `[dymek] ...`.

### Ekran skanera i bufor I/Q

Karty obu radiów: duża nazwa kanału, częstotliwość mniejsza, sygnał, widmo i waterfall (wiersze
`MSG_WFLINE`, przewija panel). Przyciski: START, STOP, NEXT, MUTE (czerwony, gdy wyciszone),
BUFOR.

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
odczytu). Więcej niż 8 kafelków przewija się (palcem albo paskiem). Dotknięcie kafelka = karta
gniazdka: odczyty, szacunek na 30 dni, włącz / wyłącz (wyłączenie z potwierdzeniem), wykresy 24 h
i 30 dni.

Odczyty robi `tuya\poller.py` (uruchamiany przez serwer, **także gdy panel jest wyłączony**, od
28.11; jedna kopia, blokada UDP 127.0.0.1:7801, która jest też kanałem poleceń):

* gniazdka w sieci domowej **co 5 s**, równolegle; po każdym odczycie prośba o świeży pomiar
  (`UPDATEDPS`: bez niej gniazdka Tuya podają stare W/A/V);
* starsze gniazdka (protokół 3.3) na **jednym stałym połączeniu**
  (nowe połączenie co 5 s zawieszało je po ok. godzinie); wiadomości, które gniazdko wysyła samo,
  są odbierane wszystkie w każdym obiegu;
* gniazdko, które przestało odpowiadać, idzie przez chmurę Tuya (co 3 min; darmowy limit nie
  pozwala częściej) i wraca do sieci domowej samo: z ogłoszeń UDP 6666/6667/7000 (starsze gniazdka)
  albo z próby ostatniego adresu co 30 s (nowsze, protokół 3.5, nie ogłaszają się);
* energia = całka mocy (trapezy) w `tuya-energia.json`; historia minutowa 24 h w
  `tuya-historia.json`; stan w `tuya-stan.json`; log `tuya.log` (wszystko w
  `%LOCALAPPDATA%\ws-monitor-serwer`);
* lista urządzeń i klucze: `tuya\urzadzenia.py` (chmura → `urzadzenia.json`; urządzenie dodane
  w aplikacji od nowa rozpoznaje po MAC); dane projektu chmury w `tuya.txt` (**nie udostępniać**).

Pomocnicze skrypty w `tuya\`: `nasluch.py` (kto się ogłasza w sieci), `sonda.py`, `kamera_*.py`.

## Kamera, od 27.11.2026

Ekran **kamera** (ikona kamery): obraz z kamery Tuya (192.168.0.46) przez RTSP
**bez loginu** `rtsp://<ip>:8554/profile1` (640×360; `/profile0` = 1280×720), dekodowany przez
`tools\ffmpeg\ffmpeg.exe` tylko wtedy, gdy ekran jest otwarty (opóźnienie ok. 0,3 s). ONVIF (6688)
wymaga loginu, którego aplikacja nie ustawia, więc nie jest używany. Strzałki (przytrzymaj =
obrót, puść = stop; DP 119/116) i przełączniki: prywatność 105, noktowizja 108 (auto/wył./wł.),
dioda 101, śledzenie 161, obrót obrazu 103 - przez `poller.py` (sieć lokalna, a gdy nie odpowiada,
chmura).

## Strona ustawień serwera (port 7804), od 27.11.2026

`http://<serwer>:7804/` (i sekcja na stronie panelu): wiersze ekranu ustawień panelu (zmiana jak
dotknięcie na panelu), lista urządzeń Tuya z miejscem na ekranie prądu i skąd jest odczyt, oraz
**„Szukaj nowych urządzeń”**: pobiera z chmury urządzenia dodane w aplikacji Tuya (z kluczami),
uruchamia `poller.py` od nowa, a ten sam znajduje je w sieci domowej. API: `GET /api/ustawienia`,
`POST /api/ustaw` (`row`, `value`), `POST /api/szukaj`. Bez logowania, jak strona panelu - tylko
sieć lokalna (reguła zapory programu: LocalSubnet).

## Kopia zapasowa

`scripts\kopia-zapasowa.ps1` robi zip z projektem (bez `bin`, `obj`, `firmware\build`, pobranego
zipu ffmpeg) i danymi serwera (`settings.json`, energia i historia Tuya, bez logów) do
`Desktop\RADIO\moje programy zipy`. Zip zawiera klucze Tuya: **nie udostępniać**.
