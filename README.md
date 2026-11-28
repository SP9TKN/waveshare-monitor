# Waveshare Monitor

Bezprzewodowy dotykowy monitor i panel sterowania dla komputera z Windows, zrobiony z płytki
**Waveshare ESP32-S3-Touch-LCD-7** (7", 800×480, dotyk GT911). Panel pokazuje ekran komputera
przez WiFi, a palec na szybie to prawdziwy dotyk w Windows. Obok lustra ma własne ekrany: skaner
SDR, pogodę, zużycie prądu z gniazdek Tuya, kamerę i ustawienia.

> **English summary.** A Waveshare ESP32-S3-Touch-LCD-7 panel as a wireless touch mirror of a
> Windows PC (DXGI capture, 16×16 RGB565 tiles over UDP, real Windows touch input, two-finger zoom,
> a ~30 fps JPEG "film" path decoded on both cores), plus the panel's own screens: SDR Oxide
> scanner, weather, Tuya smart-plug power meter, Tuya camera and settings. Server in C# (.NET 10,
> Windows), firmware for Arduino-ESP32 3.3.8, Tuya poller in Python. Docs are in Polish:
> [docs/WAVESHARE-MONITOR.md](docs/WAVESHARE-MONITOR.md).

## Co potrafi

* **Lustro ekranu**: cały pulpit albo jego powiększony wycinek (dwa palce: rozsuwanie,
  przesuwanie; lupa 1:1 wokół kursora), obraz w pełnej rozdzielczości pulpitu, więc tekst po
  powiększeniu jest ostry. Do wyboru wirtualny monitor (Parsec VDD): panel jako osobny ekran
  Windows.
* **Dotyk w Windows**: stuknięcie = klik, przytrzymanie = prawy klik, przeciąganie; albo
  **tryb gładzika** jak w laptopie.
* **Tryb FILM**: serwer sam wykrywa okno z filmem i wysyła je jako pasy JPEG, które panel
  dekoduje na obu rdzeniach (ok. 30 kl./s na połowie ekranu, bez rwania obrazu dzięki trzem
  buforom ekranu).
* **Ekran skanera** dla SDR Oxide: karty dwóch radiów z widmem i waterfallem, START / STOP /
  NEXT / MUTE, bufor I/Q z kolorowym paskiem czasu i listą transmisji, dymki z kanałem przy
  każdej transmisji.
* **Ekran prądu**: gniazdka Tuya odczytywane w sieci domowej co 5 s (chmura Tuya tylko jako
  zapas), moc, prąd, napięcie, kWh i koszt dziś i w miesiącu, wykresy 24 h i 30 dni,
  włączanie i wyłączanie.
* **Ekran kamery**: kamera Tuya przez RTSP (ffmpeg), obrót i przełączniki kamery.
* **Pogoda**: strony pogodowe z osobnej stacji (u autora Heltec V3 w sieci domowej).
* Tryb jasny i ciemny, obrót ekranu o 180° albo do pionu, strona ustawień www.
* **Usługi wspólne**: mostek pokrętła Ulanzi Dial (127.0.0.1:7792) i strona skanera www (7793).

## Co jest w repo

| folder | co to jest |
|---|---|
| `server/ws-monitor-serwer` | serwer na PC: przechwytywanie ekranu, kodowanie, dotyk, ekrany panelu (C#, .NET 10, Windows) |
| `firmware/waveshare-monitor` | firmware panelu (Arduino-ESP32) |
| `firmware/libraries/esp_new_jpeg` | dekoder JPEG Espressif (gotowa biblioteka, bez zmian, własna licencja) |
| `tuya` | `poller.py` (odczyt gniazdek i kamery Tuya), `urzadzenia.py` (lista urządzeń z chmury), skrypty pomocnicze |
| `scripts` | budowa firmware, start i stop serwera, watchdog, zapora, kopia zapasowa |
| `tools` | testy bez płytki (`fake_panel.py`), pomiar trybu FILM |
| `docs` | pełna dokumentacja (po polsku) |

## Wymagania

* Płytka Waveshare ESP32-S3-Touch-LCD-7 (800×480).
* Windows 10 lub 11, [.NET 10 SDK](https://dotnet.microsoft.com/download).
* [arduino-cli](https://arduino.github.io/arduino-cli/) z rdzeniem **esp32 3.3.8** (dokładnie
  ta wersja: z 3.3.11 obraz na panelu skacze) i bibliotekami **LovyanGFX 1.2.29** oraz
  **JPEGDEC 1.8.4**.
* Ekran prądu i kamery: Python 3 z `tinytuya` i projekt w chmurze Tuya (iot.tuya.com).
* Ekran kamery: `ffmpeg.exe` w `tools\ffmpeg\` (np. „release essentials” z gyan.dev).
* Ekran skanera: [SDR Oxide](https://github.com/dividebysandwich/sdroxide).

## Uruchomienie

### 1. Firmware

```powershell
$esp = 'https://espressif.github.io/arduino-esp32/package_esp32_index.json'
arduino-cli core update-index --additional-urls $esp
arduino-cli core install esp32:esp32@3.3.8 --additional-urls $esp
arduino-cli lib install "LovyanGFX@1.2.29" "JPEGDEC@1.8.4"
powershell -ExecutionPolicy Bypass -File scripts\build-firmware.ps1
```

Skrypt sam znajduje płytkę na porcie UART (CH343) i ją programuje. Później można wgrywać przez
WiFi: `-Ota <IP panelu>`. Złe kolory: `-PclkPos`; dotyk w złym miejscu: `-TouchSwapXY`,
`-TouchMirrorX`, `-TouchMirrorY`.

### 2. WiFi panelu

Przy pierwszym starcie panel wystawia sieć **`WS-Monitor-Setup`**. Połącz się z nią i otwórz
`http://192.168.4.1`, żeby podać swoją sieć WiFi.

### 3. Serwer

```powershell
dotnet build server\ws-monitor-serwer -c Release
scripts\open-firewall.cmd          # raz, jako administrator
scripts\start-ws.cmd               # albo scripts\start-ws-watchdog.cmd: autostart i pilnowanie
```

Panel sam znajduje serwer w sieci lokalnej (porty 7797–7800). Ustawienia serwera są na
`http://<serwer>:7804/` i w sekcji serwera na stronie panelu `http://<IP panelu>/`. Dane serwera
(ustawienia, energia gniazdek, logi) są w `%LOCALAPPDATA%\ws-monitor-serwer`.

### 4. Gniazdka i kamera Tuya (opcjonalnie)

1. Skopiuj `tuya.txt.przyklad` jako `tuya.txt` i wpisz dane swojego projektu chmury Tuya.
2. `py -3 tuya\urzadzenia.py` pobiera listę urządzeń z kluczami do `tuya\urzadzenia.json`
   (później robi to też przycisk „Szukaj nowych urządzeń” na stronie ustawień).
3. Serwer sam uruchamia `tuya\poller.py`.

`tuya.txt` i `urzadzenia.json` mają klucze do Twoich urządzeń: są w `.gitignore`, nie wrzucaj
ich nigdzie.

## Ustawienia na mojej stacji

Projekt powstał dla jednej konkretnej stacji (SP9TKN), więc niektóre domyślne wartości pochodzą
z jej sieci: kamera `192.168.0.46`, strony pogody `http://192.168.0.24/gallery`, panel
`192.168.0.234` w narzędziach pomiarowych. Ekran skanera, mostek Ulanzi Dial i pilnowanie okien
SDR Oxide zakładają, że SDR Oxide jest zainstalowany. Bez tych urządzeń ich ekrany po prostu
zostają puste.

## Licencja

Kod projektu: **GNU GPL v3.0**, pełny tekst w [LICENSE](LICENSE).

Składniki z zewnątrz mają własne licencje:

* `firmware/libraries/esp_new_jpeg`: Espressif, licencja ESPRESSIF MIT (tylko na układach
  Espressif), plik `LICENSE` w tym folderze;
* LovyanGFX (FreeBSD), JPEGDEC (Apache 2.0), arduino-cli i ffmpeg nie są w repo; instaluje się
  je osobno.
