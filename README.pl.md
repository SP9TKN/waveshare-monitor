# WS-Monitor

> 🇬🇧 English version: [README.md](README.md)

<!-- ecosystem-link:aprs -->
📡 Część **stacji APRS SP9TKN** — zobacz, [jak elementy działają razem](#część-stacji-aprs-sp9tkn).

<!-- ecosystem-link:sdr -->
📻 Część **skanera SDR SP9TKN** — zobacz, [jak elementy działają razem](#część-skanera-sdr-sp9tkn).

**Waveshare ESP32-S3-Touch-LCD-7 (7", 800×480) jako bezprzewodowy dotykowy monitor i panel sterowania dla komputera
z Windows.** Pulpit idzie przez WiFi, pomniejszany z pełnej rozdzielczości na karcie graficznej; palec na szybie to
prawdziwy dotyk w Windows; film w oknie gra w ok. 30 kl./s. Obok lustra panel ma własne ekrany: skaner SDR Oxide
z buforem I/Q, pogodę, zużycie prądu z gniazdek Tuya (a wśród nich UPS i drukarkę 3D), dwie kamery i ustawienia.
Wyrósł z
[CYD-Monitor](https://github.com/SP9TKN/cyd-monitor) (panel 2,8") i 28 listopada 2026 przejął jego zadania na stacji
autora. Pełny opis techniczny: [docs/WAVESHARE-MONITOR.md](docs/WAVESHARE-MONITOR.md).

<p align="center">
  <img src="docs/images/mirror-sdr-oxide.png" width="49%" alt="Panel jako lustro komputera: SDR Oxide z oboma odbiornikami, pod własnym paskiem panelu">
  <img src="docs/images/scanner.png" width="49%" alt="Ekran skanera na panelu: radia 2 m i 70 cm skanują, z widmem i wodospadem">
</p>
<p align="center"><sub>Z lewej: lustro — SDR Oxide na monitorze komputera, tak jak pokazuje go panel pod swoim paskiem.
Z prawej: ekran skanera na panelu — oba radia z widmem, wodospadem i przyciskami, tu zatrzymane na kanałach
amatorskich (STOP na czerwono; gdy skan idzie, START jest zielony). Każdy obraz panelu w tym README to jego własny
zrzut (<code>/api/screen.bmp</code>).</sub></p>

## Co potrafi

| | |
|---|---|
| **Lustro** | pulpit Windows na panelu przez WiFi: 1920×1080 uśrednione do 800×448 na karcie graficznej; przybliżanie dwoma palcami czyta pulpit w pełnej rozdzielczości, więc tekst robi się ostrzejszy, a nie bardziej rozmyty; lupa 1:1 wokół kursora |
| **Prawdziwy dotyk** | jeden palec to dotyk w Windows (stuknięcie = klik, przytrzymanie = prawy klik, przeciąganie); albo **tryb gładzika** jak w laptopie |
| **Tryb FILM** | sam znajduje okno z filmem i wysyła je jako pasy JPEG, które panel dekoduje na obu rdzeniach: ok. 30 kl./s na połowie ekranu, bez rwania obrazu (trzy bufory ekranu) |
| **APRS** | uproszczony podgląd stacji [APRSBox](https://github.com/SP9TKN/APRSBox) na tym samym komputerze: mapa z warstwami APRSBox i karty stacji (ścieżka, odległość, ruch, pogoda), ślady i ścieżki RF rysowane dokładnie tak jak na mapie APRSBox i z jej ustawieniami; pakiety Direwolfa; wodospad audio z lampkami nasłuchu / nadawania jak w Audio PTT; wiadomości oraz dobowe i miesięczne raporty dziennika APRS do czytania; beacon na żądanie przez kolejkę samego APRSBox (dwa stuknięcia); dymek na każdym ekranie, gdy przyjdzie wiadomość do własnej stacji. Mapę przybliża się dwoma palcami, dwuklik przybliża, długie przytrzymanie oddala (myszą w podglądzie www tak samo); wodospad audio rysuje sam panel, płynnie; wiadomości i raporty przeczytane na panelu są przeczytane też w APRSBox, a zakładka Raporty świeci na pomarańczowo, gdy czeka nowy raport. Powrót na ten ekran od razu pokazuje jego ostatni obraz. Serwer tylko czyta bazę APRSBox (a przeczytanie wiadomości i raportów zapisuje własnym kodem APRSBox) |
| **Skaner** | SDR Oxide: oba radia z widmem i wodospadem w palecie samego SDR Oxide, START / STOP / NEXT / MUTE według prawdziwego stanu skanera SDR Oxide, linia emisji cyfrowej (grupa DMR, D-Star) z dekodera SDR Oxide; podwójne stuknięcie otwiera **lupę** — jedno radio na cały ekran (wodospad, widmo albo oba), pasek poziomów, suwak BW, CENTER i częstotliwość palcem; bufor I/Q z kolorowym paskiem czasu i listą transmisji; dymek z kanałem przy każdej transmisji, na każdym ekranie oprócz ustawień |
| **Prąd** | gniazdka Tuya odczytywane w sieci domowej co 5 s (chmura Tuya tylko jako zapas): W, A, V, kWh i koszt dziś i w miesiącu, wykresy 24 h i 30 dni, włączanie i wyłączanie |
| **UPS** | APC Smart-UPS odczytywany przez serwer NUT na routerze: czas pracy, bateria, obciążenie, sieć i wyjście, wykresy sesji, 24 h, 7 i 30 dni, ocena baterii, testy, polecenia i ustawienia; po wyłączeniu jego gniazdka Tuya zasypia (0 W) i budzi się razem z nim |
| **Drukarka 3D** | Prusa MK3S+ przez mały most na routerze: postęp, czas do końca, temperatury, pliki na jej karcie (stuknięcie drukuje), grzanie, bazowanie, pauza / wznów / anuluj, konsola i wykresy |
| **Kamery** | kamera Tuya przez RTSP (obrót, noktowizja, prywatność i pozostałe przełączniki) i mała kamera na baterii (PPRPC): obraz i dźwięk na żywo, jej karta SD odtwarzana z osią czasu oraz **nagrywanie ruchu przez serwer** — klipy MP4 z 5 s sprzed ruchu |
| **Panel w przeglądarce** | `http://<serwer>:7804/ekran` pokazuje dokładnie to, co panel, a kliknięcia, przytrzymania, przeciągnięcia i kółko myszy przekazuje panelowi jako palec |
| **Pogoda** | strony pogodowe stacji [BresserWX](https://github.com/SP9TKN/bresser-weather-receiver) w sieci domowej |
| **Ustawienia** | na panelu, na stronie www panelu i na stronie serwera; tryb jasny albo ciemny dla wszystkich ekranów; obrót o 180° albo do pionu |
| **Usługi wspólne** | mostek pokrętła Ulanzi D100H i strona www skanera, przejęte od CYD-Monitor |

## Ekrany

Ikony na pasku u góry przełączają ekrany: lustro, APRS, skaner, pogoda, prąd, kamera i ustawienia; dalej wyciszenie
wszystkiego, lupa, tryb jasny / ciemny i wygaszenie ekranu. Lupa działa na każdym ekranie: na własnych ekranach panelu
powiększa obraz dwa razy, a palcem przesuwa się ją po ekranie.

<p align="center"><img src="docs/images/lupa.png" width="80%" alt="Lupa: radio 70 cm na cały ekran, widmo nad wodospadem, z prawej pasek poziomów"></p>
<p align="center"><sub><b>Lupa</b> — jedno radio na cały ekran, tu 70 cm w trakcie odbioru na 438,3625 MHz. Pasek: stan
(stuknięcie = start / stop skanu), poziom, częstotliwość między strzałkami kanałów, suwak BW, CENTER i przełącznik
2 m / 70 cm. Czerwona linia to częstotliwość strojenia: przytrzymana pół sekundy robi się złota i idzie za palcem
(albo przytrzymaj gdziekolwiek, a przyjdzie pod palec); radio przestraja się, gdy palec się podniesie. Linie
przerywane to krawędzie filtra (przy SSB po jednej stronie). Z prawej: podłoga i górny kolor wodospadu, jak w SDR# —
panel przemalowuje wodospad, który trzyma, więc zmianę widać od razu; pod nimi paleta i WODOSPAD / WIDMO / OBA. Dwa
palce przybliżają do 10×.</sub></p>

| | |
|---|---|
| <img src="docs/images/buffer-dark.png" width="400" alt="Bufor I/Q, tryb ciemny"><br>**Bufor I/Q** — nagrania jednego radia z SDR Oxide, najnowsze u góry; stuknięcie odtwarza przez głośniki komputera | <img src="docs/images/buffer-light.png" width="400" alt="Bufor I/Q, tryb jasny"><br>**To samo w trybie jasnym** — księżyc przełącza wszystkie ekrany naraz |
| <img src="docs/images/weather.png" width="400" alt="Ekran pogody"><br>**Pogoda** — strona stacji BresserWX z własnym przełącznikiem trybu; w prawym górnym rogu dymek skanera (zamazany: kanał spoza pasm amatorskich) | <img src="docs/images/power.png" width="400" alt="Ekran prądu z ośmioma gniazdkami"><br>**Prąd** — osiem gniazdek Tuya odczytywanych co 5 s, każde z wykresem 24 h (nazwy i odczyty zamazane) |
| <img src="docs/images/power-card-light.png" width="400" alt="Karta jednego gniazdka"><br>**Jedno gniazdko** — odczyty, wykresy 24 h i 30 dni, włączanie i wyłączanie (tryb jasny; nazwa i odczyty zamazane) | <img src="docs/images/settings-light.png" width="400" alt="Ekran ustawień, tryb jasny"><br>**Ustawienia** — suwaki przyjmują wartość po podniesieniu palca; lista się przewija |

Ekranu kamery tu nie ma: widać na nim dom autora.

### UPS i drukarka 3D

Oba są na ekranie prądu jako dwa kolejne kafelki, obok gniazdek, które je zasilają; stuknięcie otwiera kartę ułożoną
jak karta gniazdka: odczyty z lewej, zakładki z prawej. Te same dwa panele sterowania są na stronie www panelu.

<p align="center"><img src="docs/images/power-ups-printer.png" width="80%" alt="Ekran prądu z kafelkiem UPS-a i kafelkiem drukarki; pozostałe gniazdka zamazane"></p>
<p align="center"><sub>Ekran prądu: u góry z prawej UPS (naładowanie, zapas czasu, jego obciążenie), na dole kafelek
drukarki (postęp, dysza i stół, czas do końca). Pozostałe gniazdka, sumy i nazwa pliku są zamazane.</sub></p>

| | |
|---|---|
| <img src="docs/images/ups-card-charts.png" width="400" alt="Karta UPS-a, wykresy"><br>**UPS — wykresy**: napięcie sieci, moc drukarki obok mocy pobieranej z gniazdka (różnica to straty samego UPS-a), naładowanie (liczone z napięcia baterii), napięcie i temperatura baterii — dla sesji, 24 h, 7 albo 30 dni | <img src="docs/images/ups-card-history.png" width="400" alt="Karta UPS-a, historia"><br>**UPS — historia**: sesje druku, ile zużył sam UPS, ocena baterii (z jej testów i czasu pracy w czasie) i zdarzenia |
| <img src="docs/images/ups-card-commands.png" width="400" alt="Karta UPS-a, polecenia"><br>**UPS — polecenia**: testy baterii, test diod i brzęczyka, zasilanie drukarki (wyjście UPS-a) wł. / wył. / restart, uśpij teraz; ryzykowne wymagają drugiego stuknięcia | <img src="docs/images/printer-card.png" width="400" alt="Karta drukarki, wydruk"><br>**Drukarka — wydruk**: postęp, czas do końca i godzina końca, temperatury, moc; pauza i anulowanie |
| <img src="docs/images/printer-card-charts.png" width="400" alt="Karta drukarki, wykresy"><br>**Drukarka — wykresy**: dysza i stół (przerywana: temperatura zadana) i moc gniazdka — dla sesji, wydruku albo 24 h | <img src="docs/images/web-panel-mirror.png" width="400" alt="Panel w przeglądarce"><br>**Panel w przeglądarce** (`/ekran`): pasek i obraz panelu; kliknięcie to stuknięcie w panel |

<p align="center">
  <img src="docs/images/web-ups.png" width="45%" alt="Panel sterowania UPS-a na stronie www">
  <img src="docs/images/web-printer.png" width="45%" alt="Panel sterowania drukarki na stronie www">
</p>
<p align="center"><sub>To samo na stronie www panelu: UPS (z lewej) i drukarka (z prawej), każde zwinięte do jednej linii
stanu, dopóki się go nie rozwinie.</sub></p>

Jak pilnowany jest UPS: przez większość czasu jest wyłączony (sam bierze ok. 30 W), a jego gniazdko Tuya włącza go
tylko na czas druku. Gdy gniazdko jest włączone, `ups\ups.py` czyta go co 5 s; po wyłączeniu gniazdka UPS przechodzi
na baterię, skrypt przez chwilę mierzy spadek napięcia baterii pod obciążeniem i usypia UPS-a (`shutdown.return`):
0 W, bateria się nie rozładowuje, a wyjście wraca samo po ponownym włączeniu gniazdka. Robi to wyłącznie wtedy, gdy
gniazdko właśnie wyłączono w sieci domowej **i** UPS jest na baterii — zanik prądu przy włączonym gniazdku to
zdarzenie, nigdy powód do usypiania.

### Mini kamera: nagrywanie ruchu przez serwer

Mała kamera na baterii nagrywa na swoją kartę cały czas (w kółko, ok. dwie godziny), a ruch zgłasza tylko do chmury
producenta. Dlatego ruchu pilnuje serwer: co 0,4 s klatka zmniejszona do 80×60 w odcieniach szarości jest porównywana
z wolno nadążającym tłem (zmiana jasności całego obrazu, np. przy przełączeniu noktowizji, jest odejmowana), a gdy
ponad 1,2 % obrazu zmieni się dwa razy z rzędu, zaczyna się klip MP4 — z 5 s sprzed ruchu i do 30 s po ostatnim
ruchu, najwyżej 10 minut. Klipy są trzymane 30 dni. Wszystkie liczby są w zwykłym pliku tekstowym obok nagrań
(`ustawienia kamery.txt`, czytany ponownie do 5 s po zmianie), a chwile ruchu widać jako pomarańczowe znaczniki na osi
czasu nagrań z karty na panelu. Kamera stoi na ładowarce: na baterii śpi i budzi się tylko dla swojej aplikacji.

## Szybki start — gotowe pliki

1. Pobierz obraz firmware z **[Releases](https://github.com/SP9TKN/waveshare-monitor/releases)** i wgraj go **od adresu
   0x0** przez port USB płytki opisany **UART** (CH343): w przeglądarce przez
   [esptool-js](https://espressif.github.io/esptool-js/) albo
   `python -m esptool --chip esp32s3 --port COMx --baud 921600 write_flash 0x0 <plik>.bin`.
2. Panel wystawia sieć WiFi **`WS-Monitor-Setup`** — połącz się z nią telefonem, otwórz `http://192.168.4.1` i wpisz
   swoją sieć 2,4 GHz (IP serwera zostaw puste).
3. Na komputerze rozpakuj zip serwera z Releases (np. do `C:\WS-Monitor`; .NET nie trzeba instalować), raz uruchom
   `scripts\open-firewall.cmd` jako administrator, potem `scripts\start-ws.cmd` — albo `scripts\start-ws-watchdog.cmd`,
   żeby startował sam. Panel znajdzie serwer w kilka sekund.

Ekrany prądu i kamery potrzebują projektu w chmurze Tuya i Pythona — patrz
[Gniazdka i kamera Tuya](#4-gniazdka-i-kamera-tuya-opcjonalnie) niżej.

## Jak to działa

```mermaid
flowchart TB
    subgraph PC["komputer z Windows — ws-monitor-serwer (C#, .NET 10)"]
        DUP["DXGI Desktop<br/>Duplication"] --> GPU["średnia z pola na GPU<br/>→ 800×448"] --> LUT["jasność / kontrast / gamma<br/>→ RGB565"] --> ENC["zmienione kafle 16×16<br/>(bezstratnie)"]
        FILM["wykryte okno z ruchem<br/>→ pasy JPEG 64 px"]
        SCR["ekrany panelu rysowane przez serwer:<br/>skaner, prąd, kamera, ustawienia"]
        INJ["wstrzykiwanie dotyku<br/>(InjectTouchInput)"]
        POLL["tuya/poller.py<br/>gniazdka co 5 s"]
    end
    subgraph WS["Waveshare 7 cali — firmware ESP32-S3"]
        RX["udpRxTask<br/>odbiór WiFi"] --> DEC["dekoder kafli<br/>+ esp_new_jpeg na obu rdzeniach"] --> FB["3 bufory ekranu<br/>w PSRAM → LCD RGB"]
        BAR["pasek u góry, wiersze wodospadu"]
        TOUCH["dotyk GT911<br/>5 punktów"]
    end
    ENC -->|"UDP piksele (zapas: TCP)"| RX
    FILM -->|"UDP pasy filmu"| RX
    SCR --> ENC
    POLL --> SCR
    TOUCH -->|"TCP dotyk, gesty"| INJ
```

Serwer przechwytuje pulpit przez DXGI Desktop Duplication, pomniejsza go na karcie graficznej dokładną średnią z pola
(pulpit 1920×1080 jest 2,4× większy od panelu) i wysyła tylko zmienione kafle 16×16, bezstratnie, po UDP
z potwierdzeniami; gdy UDP milknie na 3 s, przechodzi na TCP i po 5, 10, 20… 60 s sam proponuje UDP ponownie. Własne
ekrany panelu serwer rysuje w tym samym obrazie, więc panel tylko dekoduje kafle, rysuje swój pasek i przewija
wodospad skanera. Protokół i wszystkie liczby z tego README: [docs/WAVESHARE-MONITOR.md](docs/WAVESHARE-MONITOR.md).

## Dlaczego tak

### Tryb FILM: z 6–7 do 30 klatek na sekundę

Film wysyłany zwykłą drogą — paski JPEG wysokości 16 px, każdy w osobnym datagramie, dekodowane JPEGDEC na jednym
rdzeniu — dawał **6–7 kl./s**: panel dekodował ok. 1 mln pikseli na sekundę, a połowa ekranu w 30 kl./s to 5,4 mln.
Tryb FILM zmienia trzy rzeczy:

* **Serwer sam znajduje film:** kafel zmieniony w co najmniej 6 z 8 ostatnich klatek, zwarty blok ≥ 6% ekranu,
  krawędzie przycinane do ≥ 80% ruchu. Przy pierwszym cięciu sceny prostokąt rośnie do całego okna filmu (tylko w tym
  samym oknie Windows, więc przewijane okno obok się nie liczy).
* **Pasy zamiast pasków:** prostokąt idzie jako pasy 64 px wysokości i do 400 px szerokości, każdy jako osobny JPEG
  4:2:0 z własnymi tablicami, poza oknem potwierdzeń, nigdy nie ponawiany — spóźniony pas jest po prostu pomijany.
* **Dekodują oba rdzenie:** panel dekoduje biblioteką Espressif **esp_new_jpeg** (ok. 2× szybszą od JPEGDEC), po 16
  linii, na tym rdzeniu, który ma krótszą kolejkę.

| Zmierzone 27.11.2026 (240 MHz, WiFi −45 dBm) | wysłane | na panelu |
|---|---|---|
| animacja 60 Hz, lewa połowa ekranu (400×432) | 30,0 kl./s | **29,9 kl./s** |
| film z YouTube 25 kl./s (480×320) | 25–28 kl./s | **26–28 kl./s** |
| cały ekran jako film (800×448) | — | 16–19 kl./s (oba rdzenie zajęte w 85–95%) |

### Trzy bufory ekranu: bez rwania i skoków

LCD odświeża swój bufor ok. 39 razy na sekundę niezależnie od zapisów, więc przy szybkiej zmianie widać było linię
podziału. Panel ma teraz **trzy bufory ekranu** (3 × 768 KB PSRAM): klatka filmu dekoduje się do bufora, którego ekran
nie pokazuje, a panel przełącza się na niego przy następnym odświeżeniu, gdy są już wszystkie pasy. Zmierzono: film
w oknie 24 pełne klatki/s, lustro 31/s, 0 rozdartych klatek.

### Wodospady i widmo rysuje panel

Wodospady skanera szły kiedyś kafelkami jak wszystko inne. Teraz panel sam trzyma każdy wodospad jako kody dB, bajt
na piksel, z tablicą kolorów od serwera: nowy wiersz to bajt na kolumnę, a przesunięcie podłogi albo górnego koloru
wysyła tylko nową tablicę — panel przemalowuje od razu cały wodospad, który ma. Linia widma to około kilobajta (jej
wiersz w każdej kolumnie, wiersze siatki, krawędzie filtra i częstotliwość strojenia jako znaczniki) zamiast ~500 KB/s
kafelków, a panel przerysowuje tylko to, co się ruszyło: przesunięty znacznik dostaje stare i nowe kolumny
przerysowane w całości za jednym razem, więc linia nigdy nie stoi w połowie w starym miejscu. Gdy dwa palce
przybliżają lupę, panel rozciąga to, co trzyma, i trzyma na bieżąco lupę obu radiów, więc lupa otwiera się z jego
własnej pamięci.

### arduino-esp32 3.3.8, nie nowszy

Zbudowany rdzeniem **3.3.11** obraz co jakiś czas **skacze**; z **3.3.8** nie. `scripts\build-firmware.ps1` używa
własnych narzędzi z 3.3.8, a panel liczy skoki, które mimo to zobaczy (`lcdJumps` w `/api/state`).

### Gniazdka w sieci domowej, nie w chmurze

Darmowy limit chmury Tuya (ok. 26 000 zapytań na miesiąc) pozwala na jeden odczyt co kilka minut, więc gniazdka są
czytane w sieci domowej co 5 s, równolegle, biblioteką [tinytuya](https://github.com/jasonacox/tinytuya). Żeby odczyty
nie kłamały, trzeba było trzech rzeczy:

* **Prosić o świeże wartości.** Gniazdko Tuya z pomiarem na zwykłe pytanie o stan podaje **te same stare W / A / V**,
  dopóki nie poprosi się o odświeżenie (`UPDATEDPS`); jedno gniazdko pokazywało 167,7 W przez godzinę, a pobierało
  138–144 W.
* **Jedno połączenie dla starszych gniazdek.** Gniazdka z protokołem 3.3 zawieszały się po ok. godzinie nowego
  połączenia co 5 s; teraz mają **jedno stałe połączenie**, a wszystko, co same przyślą, jest z niego odbierane
  w każdym obiegu.
* **Powrót bez pomocy.** Gniazdko, które przestało odpowiadać, jest czytane z chmury (co 3 min), dopóki znów nie
  odezwie się w sieci: z ogłoszeń UDP (protokół 3.3 / 3.4) albo z próby jego ostatniego adresu co 30 s (gniazdka
  z protokołem 3.5 nigdy się nie ogłaszają).

Energia to całka mocy, zapisywana w `%LOCALAPPDATA%\ws-monitor-serwer`; odczyt działa także przy wyłączonym panelu,
więc nic nie ginie.

## Dotyk i gesty

| Na lustrze | Tryb dotyku (domyślny) | Tryb gładzika |
|---|---|---|
| jeden palec, stuknięcie | klik | lewy klik tam, gdzie jest kursor |
| jeden palec, przytrzymanie | prawy klik | — |
| jeden palec, ruch | przeciąganie / przewijanie w programach obsługujących dotyk | przesuwa kursor (szybki ruch do 2× dalej) |
| dwa szybkie stuknięcia | podwójny klik | podwójny klik |
| stuknięcie i od razu ruch | — | przeciąganie z wciśniętym lewym przyciskiem |
| stuknięcie dwoma palcami | — | prawy klik |
| dwa palce: rozsuwanie / zsuwanie / przesuwanie | przybliżanie i przesuwanie obrazu (do 2 pikseli panelu na piksel pulpitu) | to samo |

Pierwszy palec trafia do Windows dopiero po 90 ms albo gdy się poruszy, więc pierwszy palec gestu dwoma palcami
niczego nie klika. Przy przybliżeniu widok **płynnie dogania** kursor (stała czasowa 0,25 s, najwyżej 600 px panelu
na sekundę), zamiast skakać razem z nim.

| Na skanerze | |
|---|---|
| podwójne stuknięcie w wodospad radia | lupa tego radia (lupa na pasku u góry: lupa 2 m); podwójne stuknięcie w lupie wraca |
| w lupie: przytrzymanie czerwonej linii 0,5 s | robi się złota i idzie za palcem; radio przestraja się po podniesieniu palca (podniesiony tam, gdzie dotknął: nic się nie zmienia) |
| w lupie: przytrzymanie gdziekolwiek 0,5 s | linia przychodzi pod palec, dalej jak wyżej |
| w lupie: dwa palce | przybliżenie do 10× i przesuwanie po paśmie |
| strzałki na pasku lupy | poprzedni / następny kanał, z pominięciem wyłączonych ze skanu |
| stan na pasku lupy | start albo stop skanu |
| CENTER | okno wokół częstotliwości strojenia — po przesunięciu linii palcem nic samo się nie przestawia |

## Uruchomienie ze źródeł

### 1. Firmware

```powershell
$esp = 'https://espressif.github.io/arduino-esp32/package_esp32_index.json'
arduino-cli core update-index --additional-urls $esp
arduino-cli core install esp32:esp32@3.3.8 --additional-urls $esp
arduino-cli lib install "LovyanGFX@1.2.29" "JPEGDEC@1.8.4"
powershell -ExecutionPolicy Bypass -File scripts\build-firmware.ps1
```

esp_new_jpeg jest w tym repozytorium (`firmware/libraries/esp_new_jpeg`). Skrypt sam znajduje płytkę na porcie
**UART** (CH343, VID 1A86 PID 55D3) i nie rusza innych urządzeń szeregowych. Kolejne wersje idą przez WiFi:
`-Ota <IP panelu>` albo plik `.bin` na stronie panelu. Złe kolory: `-PclkPos`; dotyk w złym miejscu: `-TouchSwapXY`,
`-TouchMirrorX`, `-TouchMirrorY`.

### 2. WiFi na panelu

Przy pierwszym starcie panel wystawia sieć **`WS-Monitor-Setup`**: połącz się i otwórz `http://192.168.4.1`. Gdy
później nie może się połączyć, przez 10 s pokazuje przycisk **USTAWIENIA WIFI**.

### 3. Serwer

```powershell
dotnet build server\ws-monitor-serwer -c Release
scripts\open-firewall.cmd          # raz, jako administrator
scripts\start-ws.cmd               # albo scripts\start-ws-watchdog.cmd: autostart i ponowny start, gdy stanie
```

| Plik | Co robi |
|---|---|
| `start-ws` / `stop-ws` | uruchamia / zatrzymuje sam serwer (ukryty, niezależny od okien) |
| `start-ws-watchdog` / `stop-ws-watchdog` | włącza / wyłącza zadanie *WS-Monitor-Serwer-Watchdog*: przy logowaniu, a potem co 30 s sprawdza, czy serwer działa, i go uruchamia; uruchamia też od nowa Ulanzi Studio, gdy pokrętło straci połączenie |
| `open-firewall` | reguły zapory dla serwera, tylko sieć lokalna |
| `rozdzielczosci-panelu` | dodaje 640×360, 800×448 i 1024×576 do wirtualnego monitora Parsec (tylko z `--virtual`) |
| `build-firmware` | buduje i wgrywa firmware (USB albo `-Ota`) |
| `kopia-zapasowa` | zip z kopią projektu i danych serwera (są w nim klucze Tuya — nie udostępniać) |

Domyślnie serwer pokazuje główny ekran (`--monitor 1`); `--virtual` tworzy wirtualny monitor Parsec VDD, więc panel
staje się osobnym ekranem Windows. `--uslugi` włącza usługi wspólne (mostek pokrętła i stronę skanera); wybór się
zapamiętuje.

### 4. Gniazdka i kamera Tuya (opcjonalnie)

1. Załóż projekt w chmurze na [iot.tuya.com](https://iot.tuya.com) i połącz z nim konto aplikacji Tuya / Smart Life.
2. Skopiuj `tuya.txt.przyklad` jako `tuya.txt` i wpisz `access_id` oraz `access_secret` projektu.
3. `py -3 -m pip install tinytuya`, potem `py -3 tuya\urzadzenia.py` pobiera urządzenia z kluczami lokalnymi do
   `tuya\urzadzenia.json` (później to samo robi przycisk **Szukaj nowych urządzeń** na stronie serwera).
4. Serwer sam uruchamia `tuya\poller.py`. Do ekranu kamery włóż `ffmpeg.exe` do `tools\ffmpeg\`.
5. **UPS** (opcjonalnie): serwer NUT, który widzi UPS-a (np. na routerze z OpenWrt, z UPS-em na jego USB); skopiuj
   `ups\ups.txt.przyklad` jako `ups\ups.txt` i wpisz jego adres, nazwę UPS-a, loginy i `gniazdko` — gniazdko Tuya,
   które zasila UPS-a (nazwa z aplikacji albo id). To samo gniazdko wpisz do `tuya.txt` jako `ups_gniazdko`. Serwer
   sam uruchamia `ups\ups.py`.
6. **Drukarka 3D** (opcjonalnie): `prusa_adres` w `tuya.txt` — adres mostu prusa-wifi, do którego drukarka jest
   podłączona (osobny program, nie ma go w tym repozytorium) — i `prusa_gniazdko`, gniazdko drukarki.
7. **Mini kamera** (opcjonalnie): `mini_kamera_ip` w `tuya.txt`; ustawienia nagrywania ruchu serwer tworzy przy
   pierwszym starcie w `Documents\Nagrania mini kamery\ustawienia kamery.txt`, z objaśnieniem każdej linii.

`tuya.txt`, `ups\ups.txt` i `urzadzenia.json` mają klucze do Twoich urządzeń: wszystkie trzy są w `.gitignore`.

### 5. Ekran APRS (opcjonalnie)

Potrzebny jest [APRSBox dla Windows](https://github.com/SP9TKN/APRSBox) na tym samym komputerze (z Direwolfem na 2 m).
Jego folder wpisz do `tuya.txt` jako `aprsbox_folder`. Serwer tylko czyta: bazę APRSBox (`data\aprsbox.db`), jego
kafelki mapy i symbole APRS, jego `config\desktop.ini` (ustawienia śladów i ścieżek RF mapy) i raporty dziennika APRS.
Dźwięk idzie z karty wpisanej w `direwolf.conf` Direwolfa (`ADEVICE`); lampka nadawania czyta linię DTR przez uchwyt,
który Direwolf ma do swojego portu PTT, bez otwierania portu. Nic nie jest nadawane oprócz beaconu, a ten tylko przez
kolejkę samego APRSBox, po dwóch stuknięciach na panelu. Jedyne, co serwer zapisuje w APRSBox, to „przeczytane”:
rozmowa otwarta na panelu (własne `mark_conversation_read` APRSBox) i przeczytany raport (`[journal]` w jego
`config\desktop.ini`), oba przez Pythona z `.venv` APRSBox.

## Ustawienia

<p align="center">
  <img src="docs/images/settings-dark.png" width="600" alt="Ekran ustawień panelu, tryb ciemny">
</p>
<p align="center">
  <img src="docs/images/server-settings-page.png" width="300" alt="Strona ustawień serwera">
  <img src="docs/images/panel-web-page.png" width="300" alt="Strona www samego panelu">
</p>
<p align="center"><sub>U góry: ekran ustawień na panelu. Z lewej: strona serwera (port 7804) — te same wiersze i lista
gniazdek Tuya (zamazana). Z prawej: strona samego panelu — jego stan, potem (po sekcji serwera, której tu nie
powtarzam) skalowanie, tryb dwóch palców, podświetlenie, WiFi i aktualizacja firmware.</sub></p>

Każdy wiersz ekranu ustawień panelu jest też na stronie serwera `http://<serwer>:7804/` i na stronie samego panelu
`http://<IP panelu>/` (która pobiera go z serwera). Kontrast, gamma i wyostrzenie należą do serwera; podświetlenie,
skalowanie, tryb dwóch palców i WiFi do panelu.

| Wiersz | Zakres |
|---|---|
| Wygaszanie ekranu | nigdy, 1–60 min |
| Sterowanie palcem | dotyk Windows / gładzik |
| Tryb ciemny | cały panel; ikona księżyca robi to samo |
| Wyostrzenie obrazu | 0–60 |
| Statystyki na pasku | wył. / wł. |
| Jasność / Kontrast / Gamma | 10–100%, −32…+32, 0,50–2,00 (programowo, przez krzywą obrazu) |
| Dymek skanera | wył., 1–10 s |
| Orientacja ekranu | normalna / 180° / pion 90° |
| Cena prądu (za kWh) | 0,30–2,50 zł |
| Pogoda: tryb ciemny | osobny tryb ekranu pogody |
| Prąd: *gniazdko* | ukryte / poz. 1…N na ekranie prądu |

## Porty

| Port | Co |
|---|---|
| UDP 7797 | wykrywanie (`WSMON?` / `WSMON!`) |
| TCP 7798 | sterowanie: ustawienia, dotyk, obraz, gdy UDP nie działa |
| UDP 7799 / 7800 | piksele (serwer / panel) |
| TCP 7804 | strona ustawień serwera i jej API; `/ekran` — panel w przeglądarce |
| TCP 7807 | strona UPS-a i jej API (`ups\ups.py`) |
| UDP 127.0.0.1:7806 | blokada i kanał poleceń `ups.py` |
| TCP 7793 | strona www skanera (z `--uslugi`) |
| 127.0.0.1:7792 | mostek pokrętła Ulanzi (z `--uslugi`) |
| UDP 127.0.0.1:7801 | blokada i kanał poleceń odczytu gniazdek Tuya |

## Diagnostyka

| | |
|---|---|
| `http://<IP panelu>/api/state` | stan panelu w JSON: połączenie, dotyk, zoom, UDP, dekodery filmu, skoki LCD, RAM |
| `http://<IP panelu>/api/screen.bmp` | to, co jest teraz na panelu (BMP 800×480) — z niego są wszystkie zrzuty w tym README |
| `%LOCALAPPDATA%\ws-monitor-serwer\log.txt` | log serwera; `gauge.txt` to bieżąca linia (kl./s, kB/s, straty UDP, film) |
| `http://<IP serwera>:7804/api/diag/lupa0` (`lupa1`) | lupa jednego radia tak, jak serwer narysowałby ją teraz (PNG) |
| `ws-monitor-serwer --selftest 30` | kodek na własnym pulpicie, sprawdzany niezależnym dekoderem |
| `ws-monitor-serwer --udpsim 8` | kanał UDP ze stratami na wirtualnym zegarze |
| `ws-monitor-serwer --aprstest png [folder APRSBox]` | wszystkie zakładki ekranu APRS narysowane do plików PNG z danych APRSBox (tylko odczyt, bez beaconu) |
| `py -3 tools\fake_panel.py --save test.png` | łączy się jak panel (gdy prawdziwy jest wyłączony) i zapisuje, co by pokazał |

## Na stacji autora

Projekt powstał dla jednej stacji (SP9TKN), więc kilka domyślnych wartości pochodzi z jej sieci domowej: kamera
`192.168.0.46`, strony pogody `http://192.168.0.25/gallery`, panel `192.168.0.234` w narzędziach pomiarowych. Ekran
skanera, mostek pokrętła i pilnowanie okien SDR Oxide zakładają, że SDR Oxide jest zainstalowany; bez tych urządzeń ich
ekrany po prostu zostają puste.

## Podziękowania

* [LovyanGFX](https://github.com/lovyan03/LovyanGFX) (FreeBSD) — pasek u góry i własne rysowanie panelu;
  [JPEGDEC](https://github.com/bitbank2/JPEGDEC) (Apache 2.0) — dekoder JPEG drogi kafli;
  [esp_new_jpeg](https://github.com/espressif/esp-adf-libs/tree/master/esp_new_jpeg) (Espressif) — dekoder filmu.
* [Vortice.Windows](https://github.com/amerkoleci/Vortice.Windows) (MIT) — Direct3D 11 / DXGI dla C#.
* [nomi-san/parsec-vdd](https://github.com/nomi-san/parsec-vdd) (MIT) — sterownik wirtualnego monitora i jego interfejs.
* [tinytuya](https://github.com/jasonacox/tinytuya) (MIT) — lokalny protokół Tuya; [FFmpeg](https://ffmpeg.org) —
  strumień RTSP kamery.
* [CYD-Monitor](https://github.com/SP9TKN/cyd-monitor) — serwer, od którego ten się zaczął.
* Zrzuty ekranu to obrazy samego panelu (`/api/screen.bmp`); nazwy i odczyty gniazdek oraz kanały spoza pasm
  amatorskich są zamazane.

<!-- ecosystem:aprs:start -->

## Część stacji APRS SP9TKN

Pięć projektów działa razem jako jedna stacja APRS na komputerze z Windows i radiu Yaesu FT-290R II (2 m). Każda część robi jedną rzecz i działa też osobno.

| Projekt | Rola |
|---|---|
| [Wyzwalacz PTT ESP32](https://github.com/SP9TKN/esp32-ptt-pc818) | kluczuje PTT radia przez transoptor PC818 (separacja galwaniczna), diody TX/RX |
| [Audio PTT](https://github.com/SP9TKN/audio-ptt) | dźwięk z radia jako wodospad jak w UZ7HO + lampki PTT, tylko odczyt |
| [APRSBox dla Windows](https://github.com/SP9TKN/APRSBox) | program APRS: iGate, digipeater, beacony, wiadomości, mapa (port APRSBox SQ9MDD na Windows) |
| [CYD-Monitor](https://github.com/SP9TKN/cyd-monitor) albo [WS-Monitor](https://github.com/SP9TKN/waveshare-monitor) **← tu jesteś** | wyświetlacz ESP32 jako monitor bezprzewodowy: ekran stacji przez WiFi, z dotykiem — „Cheap Yellow Display” 2,8" albo Waveshare ESP32-S3 7" |
| [Direwolf — paczka SP9TKN](https://github.com/SP9TKN/direwolf) | modem / TNC na karcie dźwiękowej (AFSK 1200): Direwolf 1.8.1 WB2OSZ z ciemnym oknem konsoli i konfiguracją stacji (PTT na DTR, KISS TCP dla APRSBox) |

![Stacja w pracy: Audio PTT (u góry po lewej), Direwolf (na dole po lewej) i APRSBox z mapą. Współrzędne innych stacji w oknie Direwolfa są zamazane.](docs/images/aprs-station-desktop.jpg)
*Stacja w pracy: Audio PTT (u góry po lewej), Direwolf (na dole po lewej) i APRSBox z mapą. Współrzędne innych stacji w oknie Direwolfa są zamazane.*

```mermaid
flowchart LR
    RIG["Yaesu FT-290R II<br/>radio 2 m"]
    SC["karta dźwiękowa USB"]
    PTT["wyzwalacz PTT ESP32<br/>transoptor PC818"]
    NET(("APRS-IS"))
    PANEL["panel CYD-Monitor 2,8 cala<br/>albo WS-Monitor 7 cali<br/>WiFi, dotyk"]
    subgraph PC["komputer z Windows"]
        DW["Direwolf<br/>modem AFSK 1200"]
        AB["APRSBox dla Windows"]
        AP["Audio PTT"]
        SRV["serwer CYD-Monitor<br/>albo WS-Monitor"]
    end
    RIG <-->|"dźwięk"| SC
    SC <--> DW
    DW <-->|"KISS TCP"| AB
    AB <--> NET
    DW -->|"DTR"| PTT
    PTT -->|"PTT, z separacją"| RIG
    SC -.->|"ten sam dźwięk"| AP
    DW -.->|"stan DTR, tylko odczyt"| AP
    AB -.->|"ekran"| SRV
    AP -.->|"ekran"| SRV
    SRV -->|"WiFi"| PANEL
```

**Jak to działa**

1. **Odbiór.** Dźwięk z FT-290R II idzie przez kartę dźwiękową USB do **Direwolfa**, który dekoduje pakiety AFSK 1200
   i przekazuje je do **APRSBox** przez KISS TCP. APRSBox zapisuje je, rysuje na mapie, wysyła do APRS-IS (iGate)
   i powtarza według reguł digipeatera.
2. **Nadawanie.** APRSBox kolejkuje beacon, wiadomość albo ramkę do powtórzenia i przekazuje ją Direwolfowi przez KISS.
   Direwolf podnosi linię **DTR** na porcie szeregowym USB **wyzwalacza PTT ESP32** (`PTT COMx DTR`); płytka zwiera
   PTT radia przez transoptor PC818 i zapala czerwoną diodę, a Direwolf odtwarza dźwięk pakietu.
3. **Podgląd.** **Audio PTT** pokazuje ten sam dźwięk z radia jako wodospad, z dwiema lampkami, które idą za linią PTT.
   Stan DTR czyta z portu trzymanego przez Direwolfa, bez otwierania portu, więc nigdy nie przeszkadza w nadawaniu.
4. **Z każdego pokoju.** **CYD-Monitor** albo **WS-Monitor** pokazuje pulpit stacji (mapę APRSBox, Audio PTT, okno
   Direwolfa) przez WiFi, z dotykiem: na wyświetlaczu ESP32 „Cheap Yellow Display” 2,8" albo na 7-calowym
   wyświetlaczu Waveshare ESP32-S3. Ten sam panel jest też wyświetlaczem [skanera SDR SP9TKN](https://github.com/SP9TKN/waveshare-monitor/blob/main/README.pl.md#część-skanera-sdr-sp9tkn): CYD-Monitor
   przeskakuje na stronę skanera, gdy SDR Oxide coś usłyszy, a WS-Monitor pokazuje dymek z kanałem.
5. **Bez nadzoru.** Skrypty watchdoga (w repozytorium APRSBox) uruchamiają ponownie program, który się zatrzymał,
   i odstawiają okna na miejsce po uśpieniu monitora; wirtualny ekran trzyma pulpit w 1920×1080, gdy fizyczny
   monitor jest wyłączony.

<!-- ecosystem:aprs:end -->

<!-- ecosystem:sdr:start -->

## Część skanera SDR SP9TKN

SDR Oxide, WS-Monitor i pokrętło Ulanzi działają razem jako jeden skaner na dwa pasma: SDR Oxide słucha, panel 7" i strona www pokazują, co słychać, a pokrętło steruje nim jak gałka radia. Do 28 listopada 2026 robił to serwer CYD-Monitor ze swoim panelem 2,8"; nadal działają samodzielnie.

| Projekt | Rola |
|---|---|
| [SDR Oxide — wersja SP9TKN](https://github.com/SP9TKN/sdroxide-brown) | odbiornik: dwa SDR-y (2 m i 70 cm) skanujące kanały pamięci; łatki dodają sterowanie skanerem przez rigctld, dźwięk po blokadzie szumów przez TCI i bufor I/Q |
| [WS-Monitor](https://github.com/SP9TKN/waveshare-monitor) — serwer **← tu jesteś** | czyta SDR Oxide i obsługuje panel, stronę www skanera i pokrętło |
| [WS-Monitor](https://github.com/SP9TKN/waveshare-monitor) — panel **← tu jesteś** | dotykowy ekran Waveshare ESP32-S3 7": ekran skanera z widmem, wodospadem, START / STOP / NEXT / MUTE i buforem I/Q; dymek z kanałem przy każdej transmisji, na każdym ekranie oprócz ustawień |
| [Wtyczka Ulanzi](https://github.com/SP9TKN/cyd-monitor/tree/main/ulanzi-plugin) | wtyczka Ulanzi Studio do pokrętła D100H: strojenie, wybór radia, skan, pamięci, szerokość filtra, zoom |
| [CYD-Monitor](https://github.com/SP9TKN/cyd-monitor) | wcześniejszy panel 2,8" ESP32 „Cheap Yellow Display” z serwerem, który robił to samo do 28 listopada 2026 |

![Strona www skanera: oba radia SDR Oxide z widmem, wodospadem i listą kanałów.](docs/images/web-scanner-desktop.png)
*Strona www skanera wystawiana przez serwer WS-Monitor (do 28 listopada 2026 przez CYD-Monitor): oba radia SDR Oxide z widmem, wodospadem i listą kanałów.*

```mermaid
flowchart LR
    S1["odbiornik SDR<br/>2 m"]
    S2["odbiornik SDR<br/>70 cm"]
    DIAL["pokrętło Ulanzi D100H"]
    WS["panel WS-Monitor<br/>7 cali, ekran skanera"]
    WEB["strona www<br/>telefon / komputer"]
    subgraph PC["komputer z Windows"]
        OX["SDR Oxide<br/>wersja SP9TKN"]
        SRV["serwer WS-Monitor"]
        ST["Ulanzi Studio<br/>+ wtyczka SDR Oxide"]
    end
    S1 --> OX
    S2 --> OX
    OX <-->|"rigctld: stan, polecenia"| SRV
    OX -->|"TCI: I/Q, dźwięk"| SRV
    SRV <-->|"WiFi"| WS
    SRV <-->|"HTTP"| WEB
    DIAL -->|"USB"| ST
    ST -->|"HTTP"| SRV
```

**Jak to działa**

1. **SDR Oxide** prowadzi dwa odbiorniki, *SDR 2M* i *SDR 70CM*; każdy skanuje swoje kanały pamięci. Każde radio ma
   wbudowany serwer Hamlib **rigctld** i serwer **TCI** na localhost. Łatki SP9TKN dodają to, czego potrzebuje zdalny
   skaner: start / stop / następny, przywołanie pamięci, pomijanie kanałów, blokadę szumów i szerokość filtra przez
   rigctld, dźwięk po blokadzie szumów przez TCI oraz bufor I/Q, który trzyma ostatnie transmisje do odsłuchu.
2. **Serwer WS-Monitor** kilka razy na sekundę pyta rigctld o częstotliwość i poziom. Częstotliwość, która stoi,
   z poziomem ponad blokadą szumów, to transmisja: **panel 7"** pokazuje dymek z radiem, nazwą kanału z pamięci
   SDR Oxide i częstotliwością, na każdym ekranie oprócz ustawień. Jego ekran skanera ma oba radia z widmem i wodospadem,
   START / STOP / NEXT / MUTE oraz bufor I/Q z kolorowym paskiem czasu transmisji.
3. Ten sam serwer wystawia **stronę www** dla telefonu albo komputera w sieci domowej: oba radia z widmem
   i wodospadem z I/Q przez TCI, lista kanałów, sterowanie skanerem i dźwięk skanera w przeglądarce, także w tle
   na Androidzie.
4. **Pokrętło Ulanzi D100H** każde zdarzenie przycisku i gałki wysyła przez wtyczkę jako zapytanie HTTP do serwera.
   Gdy SDR Oxide jest na wierzchu, gałka stroi wybrane radio, a przyciski wybierają radio, włączają i zatrzymują skan,
   przechodzą po pamięciach i zmieniają szerokość filtra; przy każdym innym oknie te same elementy są klawiszami
   multimediów i głośnością Windows.
5. Między transmisjami panel pokazuje pulpit komputera; u autora jest to [stacja APRS SP9TKN](https://github.com/SP9TKN/cyd-monitor/blob/main/README.pl.md#część-stacji-aprs-sp9tkn).

<!-- ecosystem:sdr:end -->

## Licencja

[GPL-3.0](LICENSE) © 2026 SP9TKN.

Jako dodatkowe pozwolenie w rozumieniu sekcji 7 licencji GNU GPL w wersji 3 wolno łączyć ten program z biblioteką
Espressif **esp_new_jpeg** (licencja ESPRESSIF MIT, `firmware/libraries/esp_new_jpeg`) oraz z binarnymi składnikami
ESP-IDF / arduino-esp32 i rozpowszechniać wynik, bez obejmowania kodu tych składników licencją GPL. Biblioteki
z zewnątrz mają własne licencje; LovyanGFX, JPEGDEC, arduino-cli i FFmpeg nie są częścią tego repozytorium.

**Narzędzia:** napisane z pomocą [Claude Code](https://claude.com/claude-code) (Anthropic) — asystenta AI użytego do
programowania, testów i dokumentacji.
