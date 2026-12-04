using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Numerics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace CydMonitor;

/// <summary>
/// The scanner as a web page, for any browser on the network: what each radio is doing, its
/// channels, spectrum and waterfall, and the controls. It lives here and not on the panel's
/// own page because the ESP32 has neither the memory nor the time for it while it draws, so
/// that page only links here.
///
/// All of this costs nothing while nobody looks: rigctld is polled and the IQ streams are open
/// only with a viewer connected. rigctld is what <see cref="ScannerBridge"/> reads as well, on
/// connections of its own. The spectrum comes from Oxide's TCI servers, the one thing they
/// have that rigctld lacks, and is computed here, a bounded amount of it per frame. A client
/// of TCI only ever asks for IQ, so the transmitter stays out of reach of this page.
///
/// There is no sign-in, as on the panel's page, so the port is for the local network.
/// </summary>
internal static class ScannerWeb
{
    // The port everything knows the scanner page by (the panel's screen, its www link, Tailscale
    // serve 80 -> 7793): the CYD server's until 28.11, when this server took the shared services over.
    private const int Port = 7793;
    private static readonly int[] TciPorts = [50001, 50002];
    // One reading of both radios every this many milliseconds, however long the reading took:
    // the scanner moves on every ~100 ms, and a page that read every 100 ms plus the reading's own
    // time (some 150 ms all told) missed a third of the channels and looked slower than Oxide.
    private const int PollMs = 50;
    // The same reading of the numbers as in ScannerBridge: see the notes there.
    private const int HoldMs = 400;
    private const int TxDropMs = 3000;
    private const int S9Dbm = -73;
    private const int MuteEveryMs = 500;
    private const int StampEveryMs = 5000;
    // A page being reloaded comes straight back, so the polling need not stop for it.
    private const int ViewerGraceMs = 5000;
    private const int WriteTimeoutMs = 1500;
    private const int IqRetryMs = 3000;
    private const int IqRate = 250_000;
    private const int AudioRate = 16_000, AudioDecimate = 3, AudioTickMs = 40;
    private const int AudioHeld = AudioRate / 10, AudioMaxHeld = AudioRate / 2;
    // What Oxide itself tells a TCI client it can tune.
    private const long MinHz = 100_000, MaxHz = 1_766_000_000;

    private sealed class Viewer(TcpClient client, bool spectrum, bool fine = false)
    {
        public readonly TcpClient Client = client;
        public readonly bool Spectrum = spectrum;
        /// <summary>Wants the spectrum at 1024 points (biny=1024: the panel, 3.12) instead of the page's 512.</summary>
        public readonly bool Fine = fine;
    }

    private sealed class RadioView
    {
        public long Hz, SinceMs, AboveMs;
        public bool Held, Online, Transmitting, SoundOff, Open, Heard;
        // Tuned by hand (a frequency, a channel, a dial's step asked for here) at ManualMs: the frequency
        // change that follows is the radio put there, not a scan moving on (Manual until the next change).
        public long ManualMs = long.MinValue / 2;
        public bool Manual;
        // Whether the radio's own scanner runs, as Oxide says it (null: it can't say).
        public bool? Scanning;
        // When the poll last read the radio (TickCount64): an older read is no answer (no viewer, the poll stopped).
        public long ReadAt = long.MinValue / 2;
        public int Dbm, Memory, Bandwidth;
        public double Volume;
        public double? Squelch;
        public string Mode = "";
    }

    private static readonly List<Viewer> Viewers = [];
    // Those listening over the network; guarded by the same lock.
    private static readonly List<TcpClient> Listeners = [];
    private static readonly AudioRing[] Audio = [new(), new()];
    private static bool _polling;
    private static readonly RadioView[] Radios = [new(), new()];
    private static readonly ScannerBridge.RigLink[] Rigs =
        ScannerBridge.RigPorts.Select(p => new ScannerBridge.RigLink(p)).ToArray();
    private static readonly ScannerBridge.OxideConfig Config = new();
    private static readonly SoundCard Card = new();
    private static readonly Channel<Action> UiWork = Channel.CreateBounded<Action>(
        new BoundedChannelOptions(4) { FullMode = BoundedChannelFullMode.DropWrite });
    private static readonly HttpClient PanelHttp = new() { Timeout = TimeSpan.FromSeconds(3) };
    private static readonly string OxideConfigDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "sdroxide", "sdroxide", "config");

    private static readonly object PanelLock = new();
    private static object? _panelOwner;
    private static IPAddress? _panelIp;
    private static volatile bool _panelScanner;
    private static volatile bool _cardMuted, _oxideMuted;
    private const string OxideProcess = "sdroxide";

    /// <summary>Starts listening; this lives as long as the server.</summary>
    public static void Start()
    {
        new Thread(AcceptLoop) { IsBackground = true, Name = "www-listen" }.Start();
        _ = Task.Run(UiLoop);
    }

    /// <summary>A panel session began; <paramref name="owner"/> is what may end it, so a late goodbye from an old session changes nothing.</summary>
    public static void PanelUp(object owner, IPAddress ip)
    {
        lock (PanelLock) { _panelOwner = owner; _panelIp = ip; }
        _panelScanner = false;
    }

    public static void PanelDown(object owner)
    {
        lock (PanelLock)
            if (ReferenceEquals(_panelOwner, owner)) { _panelOwner = null; _panelIp = null; }
    }

    public static void PanelPage(bool scanner) => _panelScanner = scanner;

    private static IPAddress? PanelIp() { lock (PanelLock) return _panelIp; }

    // ---------------------------------------------------------------- HTTP

    /// <summary>As with the dial: the server being replaced can hold the port for a moment.</summary>
    private static TcpListener Listen()
    {
        for (bool told = false; ; Thread.Sleep(2000))
        {
            var listener = new TcpListener(IPAddress.Any, Port);
            try
            {
                listener.Start();
                if (told) Console.WriteLine($"[www] port {Port} odzyskany");
                return listener;
            }
            catch (SocketException e)
            {
                listener.Stop();
                if (!told) Console.WriteLine($"[www] port {Port} niedostepny, ponawiam: {e.Message}");
                told = true;
            }
        }
    }

    private static void AcceptLoop()
    {
        var listener = Listen();
        while (true)
        {
            try
            {
                var client = listener.AcceptTcpClient();
                // On its own: a browser may well connect first and speak later.
                _ = Task.Run(() => Serve(client));
            }
            catch (SocketException e) { Console.WriteLine($"[www] accept: {e.Message}"); }
        }
    }

    private static void Serve(TcpClient client)
    {
        bool keep = false;
        try
        {
            client.NoDelay = true;
            client.ReceiveTimeout = 2000;
            client.SendTimeout = WriteTimeoutMs;
            var stream = client.GetStream();
            var input = new StreamReader(stream, Encoding.ASCII);
            // "GET /api/kanaly HTTP/1.1", then the headers.
            string? request = input.ReadLine();
            string origin = "", host = "";
            for (string? line = input.ReadLine(); !string.IsNullOrEmpty(line); line = input.ReadLine())
            {
                if (line.StartsWith("Origin:", StringComparison.OrdinalIgnoreCase)) origin = line[7..].Trim();
                else if (line.StartsWith("Host:", StringComparison.OrdinalIgnoreCase)) host = line[5..].Trim();
            }
            if (request?.Split(' ') is not [var method, var target, ..]) return;
            string path = target.Split('?')[0];

            if (method == "GET" && path == "/")
            {
                Reply(stream, "200 OK", "text/html; charset=utf-8", Page.Value);
            }
            else if (method == "GET" && path == "/api/kanaly")
            {
                try { Reply(stream, "200 OK", "application/json", Encoding.UTF8.GetBytes(ChannelsJson())); }
                // Oxide may be saving right now; the page asks again.
                catch (Exception e) when (e is IOException or JsonException or KeyNotFoundException or InvalidOperationException or UnauthorizedAccessException)
                {
                    Reply(stream, "503 Service Unavailable", "text/plain", []);
                }
            }
            else if (method == "GET" && path == "/api/zdarzenia")
            {
                stream.Write("HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nCache-Control: no-store\r\nConnection: keep-alive\r\n\r\nretry: 2000\n\n"u8);
                AddViewer(new Viewer(client, target.Contains("widmo=1"), target.Contains("biny=1024")));
                keep = true;
            }
            else if (method == "GET" && path == "/api/dzwiek.wav")
            {
                // The same stream behind a WAV header with no end, for the page's <audio>: a
                // phone keeps that playing in the background, where it puts Web Audio to sleep.
                stream.Write("HTTP/1.1 200 OK\r\nContent-Type: audio/wav\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n"u8);
                stream.Write(WavHeader());
                AddListener(client);
                keep = true;
            }
            else if (method == "GET" && path == "/api/dzwiek")
            {
                stream.Write("HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n"u8);
                AddListener(client);
                keep = true;
            }
            // The I/Q buffer tab: where its playback is, and its sound (see BufferWeb).
            else if (method == "GET" && path == "/api/bufor/os" && BufferWeb.Buffer(Query(target, "b")) is int osB)
            {
                Reply(stream, "200 OK", "application/json", Encoding.UTF8.GetBytes(BufferWeb.TimelineJson(osB)));
            }
            else if (method == "GET" && path == "/api/bufor/stan" && BufferWeb.Buffer(Query(target, "b")) is int stanB)
            {
                Reply(stream, "200 OK", "application/json", Encoding.UTF8.GetBytes(BufferWeb.StatusJson(stanB)));
            }
            else if (method == "GET" && path == "/api/bufor/dzwiek" && BufferWeb.Buffer(Query(target, "b")) is int dzwiekB)
            {
                stream.Write("HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n"u8);
                BufferWeb.AddListener(dzwiekB, client);
                keep = true;
            }
            else if (method == "POST" && path.StartsWith("/api/"))
            {
                // No browser sends a page's clicks from another site, so no other site may press these. Nor a page
                // with no origin ("null": a file, a sandboxed frame), nor one reaching this PC under a foreign name
                // (DNS rebinding) - 3.12, test.
                if ((origin.Length > 0 && (origin == "null" || !Uri.TryCreate(origin, UriKind.Absolute, out var from) || from.Authority != host))
                    || !LocalHost(host))
                {
                    Reply(stream, "403 Forbidden", "text/plain", []);
                    return;
                }
                Reply(stream, Handle(path) ? "204 No Content" : "404 Not Found", "text/plain", []);
            }
            else
            {
                Reply(stream, "404 Not Found", "text/plain", []);
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or SocketException) { }
        finally
        {
            if (!keep) client.Dispose();
        }
    }

    private static void Reply(Stream stream, string status, string type, byte[] body)
    {
        stream.Write(Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status}\r\nContent-Type: {type}\r\nContent-Length: {body.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n"));
        stream.Write(body);
    }

    private static readonly Lazy<byte[]> Page = new(() =>
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("skaner.html")!;
        using var m = new MemoryStream();
        s.CopyTo(m);
        return m.ToArray();
    });

    /// <summary>Quick ones are done here; whatever needs Oxide's window waits its turn, a press can take a while.</summary>
    /// <summary>One parameter of a request's query string, or null.</summary>
    private static string? Query(string target, string name)
    {
        int q = target.IndexOf('?');
        if (q < 0) return null;
        foreach (var pair in target[(q + 1)..].Split('&'))
        {
            var kv = pair.Split('=', 2);
            if (kv[0] == name) return kv.Length > 1 ? Uri.UnescapeDataString(kv[1]) : "";
        }
        return null;
    }

    private static bool Handle(string path)
    {
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        switch (parts)
        {
            case ["api", "bufor", var bb, var bwhat, ..] when BufferWeb.Buffer(bb) is int buf:
                return BufferWeb.Command(buf, bwhat, parts.Length > 4 ? parts[4] : null);
            // The panel cards' NEXT (3.12, user: "jak jest start skan to next ma dać kolejny kanał i skanować dalej,
            // a jak jest stop - kolejny kanał i nie skanować"): Oxide's NEXT for a running scan, a step otherwise.
            case ["api", "skan", var r, "kolejny"] when Radio(r) is int radio:
                OnRadio(radio, () => NextChannel(radio));
                return true;

            case ["api", "skan", var r, var what] when Radio(r) is int radio:
                // przelacz: started or stopped as Oxide itself says it is (3.12, the panel's lupa).
                byte? cmd = what switch
                {
                    "start" => Proto.ScanCmdStart, "stop" => Proto.ScanCmdStop, "next" => Proto.ScanCmdNext,
                    "przelacz" => OxideUi.ScanToggle, _ => null,
                };
                if (cmd is not byte c) return false;
                OnRadio(radio, () => ScanCommand(radio, c));
                return true;

            // CENTER of the panel's lupa (3.12, user: "center ma centrować widok"): the radio's IQ centre - Oxide's
            // hardware centre, TCI dds - onto its tuned frequency. On an RTL-SDR Oxide moves that centre only once
            // the dial leaves the span, so a frequency moved by hand stood off the lupa's middle, out of it even.
            case ["api", "srodek", var r] when Radio(r) is int radio:
                OnRadio(radio, () => AskCenter(radio));
                return true;

            // Values as numbers only: "NaN" parses as a double and went to Oxide as a volume (3.12, test).
            case ["api", "glos", var r, var v] when Radio(r) is int radio &&
                    double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out double volume) && double.IsFinite(volume):
                OnRadio(radio, () => Rigs[radio].SetVolume(Math.Clamp(volume, 0, 1)));
                return true;

            case ["api", "czest", var r, var v] when Radio(r) is int radio && long.TryParse(v, out long hz) && hz is >= MinHz and <= MaxHz:
                OnRadio(radio, () =>
                {
                    ByHand(radio);
                    Rigs[radio].SetFrequency(hz);
                    Commanded(radio, false);   // Oxide ends a scan on a radio told a frequency
                });
                return true;

            // The previous / next channel of the radio's scan list, as the Ulanzi dial steps them (3.12: the
            // panel's lupa arrows while the scan is stopped, its cards' NEXT): the folders its scanner has selected,
            // wrapping. In words, not -1 / 1: a number there is a channel's id (the page recalls channel 1 so).
            case ["api", "kanal", var r, var dir] when Radio(r) is int radio && dir is "nastepny" or "poprzedni":
                OnRadio(radio, () => StepChannel(radio, dir == "nastepny" ? 1 : -1));
                return true;

            // A dial's steps; none at all ("0") is no step (it used to round the frequency to the step), and the
            // radio is not tuned past what it takes (RigLink.Tune).
            case ["api", "krok", var r, var n, var s] when Radio(r) is int radio && int.TryParse(n, out int ticks) && ticks != 0 &&
                    long.TryParse(s, out long step) && step is >= 100 and <= 10_000_000:
                OnRadio(radio, () =>
                {
                    ByHand(radio);
                    Rigs[radio].Tune(Math.Clamp(ticks, -100, 100), step);
                    Commanded(radio, false);
                });
                return true;

            case ["api", "sql", var r, var v] when Radio(r) is int radio &&
                    double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out double squelch) && double.IsFinite(squelch):
                OnRadio(radio, () => Rigs[radio].SetSquelch(Math.Clamp(squelch, -150, 0)));
                return true;

            case ["api", "bw", var r, var v] when Radio(r) is int radio && int.TryParse(v, out int width) && width > 0:
                OnRadio(radio, () =>
                {
                    var now = Fresh(radio);
                    if (now.Mode.Length > 0) Rigs[radio].SetBandwidth(now.Mode, width);
                });
                return true;

            case ["api", "wycisz", var r] when Radio(r) is int radio:
                OnRadio(radio, () => Rigs[radio].SetMute(!Fresh(radio).SoundOff));
                return true;

            case ["api", "karta"]:
                string card = Config.AudioOutput();
                if (Card.Toggle(card)) _cardMuted = Card.IsMuted(card) == true;
                else Console.WriteLine($"[www] nie ma karty dzwiekowej '{card}'");
                return true;

            case ["api", "karta", var on] when on is "0" or "1":
                string named = Config.AudioOutput();
                if (Card.IsMuted(named) != (on == "1") && Card.Toggle(named)) _cardMuted = on == "1";
                return true;

            // Cichy dom: only Oxide quiet in the house, by its own slider in the volume mixer.
            // The card, the PC's other sound and the page's own sound stay as they are.
            case ["api", "cichy"]:
                string output = Config.AudioOutput();
                bool quiet = Card.IsAppMuted(output, OxideProcess) != true;
                if (Card.SetAppMute(output, OxideProcess, quiet)) _oxideMuted = quiet;
                else Console.WriteLine($"[www] Oxide nie gra na '{output}', nie ma czego wyciszyc");
                return true;

            // Only a channel Oxide has (3.12, test: a recall of any other id ended the scan on whatever channel it stood).
            case ["api", "kanal", var r, var i] when Radio(r) is int radio && int.TryParse(i, out int id) && id > 0 && Config.HasMemory(id):
                OnRadio(radio, () =>
                {
                    ByHand(radio);
                    Recall(radio, id);
                    Commanded(radio, false);
                });
                return true;

            // A channel clicked on the page: in or out of the memory scan, and the radio onto it.
            case ["api", "pomin", var r, var i] when Radio(r) is int radio && int.TryParse(i, out int id) && id > 0 && Config.HasMemory(id):
                OnRadio(radio, () =>
                {
                    bool skip = !Skipped(radio, id);
                    if (!Rigs[radio].TryScanSkip(id, skip))
                        Console.WriteLine($"[www] radio {radio}: Oxide nie zmienil skanowania kanalu {id} (brak latka_pomin.py?)");
                    ByHand(radio);
                    Recall(radio, id);
                    Commanded(radio, false);
                });
                return true;

            case ["api", "ekran", var which] when which is "lustro" or "skaner":
                _ = SetPanelPage(which == "skaner");
                return true;

            case ["api", "oxide", "pokaz", var r] when Radio(r) is int radio:
                UiWork.Writer.TryWrite(() => OxideUi.Summon(Rigs[radio].ReadHz()));
                return true;

            case ["api", "oxide", "schowaj"]:
                UiWork.Writer.TryWrite(OxideUi.Hide);
                return true;

            case ["api", "oxide", "uruchom"]:
                UiWork.Writer.TryWrite(() => { if (!OxideUi.IsRunning()) OxideUi.StartApp(); });
                return true;

            case ["api", "oxide", "zamknij"]:
                UiWork.Writer.TryWrite(OxideUi.CloseApp);
                return true;

            default:
                return false;
        }
    }

    private static int? Radio(string s) => int.TryParse(s, out int r) && r >= 0 && r < Radios.Length ? r : null;

    /// <summary>A Host header naming this PC: an address, localhost, a name of one label (the PC's own, the tailnet's
    /// short name) or a Tailscale / mDNS name - not a public domain, which is what DNS rebinding needs.</summary>
    private static bool LocalHost(string host)
    {
        if (host.Length == 0) return true;   // an old client without Host: as before
        string name = host;
        if (name.StartsWith('['))
        {
            int end = name.IndexOf(']');
            return end > 0 && System.Net.IPAddress.TryParse(name[1..end], out _);
        }
        int colon = name.LastIndexOf(':');
        if (colon >= 0) name = name[..colon];
        if (System.Net.IPAddress.TryParse(name, out _)) return true;
        name = name.TrimEnd('.').ToLowerInvariant();
        return !name.Contains('.') || name.EndsWith(".ts.net") || name.EndsWith(".local");
    }

    // A radio about to be tuned by hand (Oxide ends its scan for that): the change is no scan's.
    private const int ManualHoldMs = 2000;
    internal static void ByHand(int radio)
    {
        if (radio < 0 || radio >= Radios.Length) return;
        Interlocked.Exchange(ref Radios[radio].ManualMs, Environment.TickCount64);
        Commanded(radio, false);   // Oxide ends a scan on a hand's tune or recall
    }

    private static async Task UiLoop()
    {
        await foreach (var work in UiWork.Reader.ReadAllAsync())
        {
            // The mirror must outlive anything that goes wrong here, and the next press may work.
            try { work(); }
            catch (Exception e) { Console.WriteLine($"[www] {e.GetType().Name}: {e.Message}"); }
        }
    }

    // The centre asked for (AskCenter) and when: the radio's IQ feed sends it on its own TCI connection (dds),
    // within a few seconds or not at all (a feed started later must not move the radio to an old frequency).
    private static readonly long[] CenterAsk = new long[TciPorts.Length], CenterAskAt = new long[TciPorts.Length];
    private const int CenterAskMs = 3000;

    private static void AskCenter(int radio)
    {
        if (radio >= CenterAsk.Length) return;
        long hz = Rigs[radio].ReadHz();
        if (hz <= 0) return;
        Interlocked.Exchange(ref CenterAskAt[radio], Environment.TickCount64);
        Interlocked.Exchange(ref CenterAsk[radio], hz);
    }

    private static bool _oxideRunning;
    private static long _oxideCheckedAt = long.MinValue / 2;

    // Whether Oxide runs, looked at once a second (3.12, test: a process listing 20 times a second, ~6% of a core).
    private static bool OxideRunning()
    {
        long now = Environment.TickCount64;
        if (now - _oxideCheckedAt >= 1000)
        {
            _oxideRunning = OxideUi.IsRunning();
            _oxideCheckedAt = now;
        }
        return _oxideRunning;
    }

    // ---- each radio's commands one after another, on a thread of its own (3.12, test): quick taps came as requests in
    // parallel, each waiting on Oxide's rigctld from a thread of the pool, a step held a lock meanwhile, a connection
    // timed out, the radio read "off" for 2 s and presses were lost. A request is answered at once; the radio carries
    // its commands out in the order they came. ----
    private static readonly System.Threading.Channels.Channel<Action>[] RadioWork =
        [System.Threading.Channels.Channel.CreateUnbounded<Action>(), System.Threading.Channels.Channel.CreateUnbounded<Action>()];
    private static readonly int[] RadioWorkStarted = new int[2];

    private static void OnRadio(int radio, Action work)
    {
        if (radio < 0 || radio >= RadioWork.Length) return;
        if (Interlocked.Exchange(ref RadioWorkStarted[radio], 1) == 0)
            new Thread(() =>
            {
                var reader = RadioWork[radio].Reader;
                while (reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult())
                    while (reader.TryRead(out var w))
                    {
                        try { w(); }
                        catch (Exception e) { Console.WriteLine($"[www] radio {radio}: {e.GetType().Name}: {e.Message}"); }
                    }
            }) { IsBackground = true, Name = $"www-radio{radio}" }.Start();
        RadioWork[radio].Writer.TryWrite(work);
    }

    // What the server itself last told each radio's scanner, and when (3.12, test: Oxide's rigctld said "scanning" for up
    // to ~5 s after a STOP on a busy channel - it republishes its state only when the S-meter moves -, so a START pressed
    // meanwhile was dropped as "already scanning" and NEXT did nothing). Until Oxide says the same (Update) or for at
    // most CmdTrustMs, the server goes by its own command.
    private static readonly bool[] CmdScan = new bool[TciPorts.Length];
    private static readonly long[] CmdScanAt = [long.MinValue / 2, long.MinValue / 2];
    private const int CmdTrustMs = 8000, ReadFreshMs = 1500;

    private static void Commanded(int radio, bool scanning)
    {
        if (radio < 0 || radio >= CmdScan.Length) return;
        CmdScan[radio] = scanning;
        Interlocked.Exchange(ref CmdScanAt[radio], Environment.TickCount64);
        // A scan started: nothing is "tuned by hand" any more.
        if (scanning) Interlocked.Exchange(ref Radios[radio].ManualMs, long.MinValue / 2);
    }

    /// <summary>Whether the radio's scanner runs: the server's own recent command, else Oxide's fresh word; null: not known.</summary>
    private static bool? Scanning(int radio)
    {
        long now = Environment.TickCount64;
        if (radio < CmdScan.Length && now - Interlocked.Read(ref CmdScanAt[radio]) < CmdTrustMs) return CmdScan[radio];
        var r = Radios[radio];
        return r.Online && now - Interlocked.Read(ref r.ReadAt) < ReadFreshMs ? r.Scanning : null;
    }

    // The poll's last read, or a read now when that one is old (no viewer: the poll stopped) - so a command never
    // goes on a stale mode, channel or mute (3.12, test: /api/bw could have sent "M <old mode>").
    private static RadioView Fresh(int radio)
    {
        var r = Radios[radio];
        long now = Environment.TickCount64;
        if (!r.Online || now - Interlocked.Read(ref r.ReadAt) >= ReadFreshMs) Update(radio, now);
        return r;
    }

    // ---- the panel's buttons, quicker (3.12, user: "guziki trochę zamulają, next i previous bardziej responsywne"):
    // Oxide answers a rigctld connection on its own tick, ~50 ms each, and a press used to ask the radio's frequency,
    // channel and whether it scans first, each on a connection of its own (three or four, 150-200 ms before anything
    // happened). Now on what the server knows (Scanning, the poll's read every ~60-100 ms): one connection. ----

    /// <summary>START / STOP / NEXT / toggle straight to the radio's rigctld (on the radio's own thread, OnRadio).
    /// START and STOP always go: Oxide does nothing with a start of a running scanner or a stop of a stopped one, and
    /// skipping them on a stale "scanning" lost the press (3.12, test). The toggle and NEXT go by Scanning; not known
    /// there, or this Oxide can't take it: the old way (PressScan, which asks and may press its window's buttons).</summary>
    private static void ScanCommand(int radio, byte cmd)
    {
        var rig = Rigs[radio];
        bool? on = Scanning(radio) ?? rig.ReadScanning();
        string? what = cmd switch
        {
            Proto.ScanCmdStart => "MEM",
            Proto.ScanCmdStop => "STOP",
            OxideUi.ScanToggle => on is bool t ? (t ? "STOP" : "MEM") : null,
            // A stopped scanner is started and moved on at once (as PressByRig does it).
            Proto.ScanCmdNext => on is bool n ? (n ? "NEXT" : "MEM+NEXT") : null,
            _ => null,
        };
        bool sent = what is not null && what.Split('+').All(rig.TryScan);
        Console.WriteLine($"[skaner] radio {radio}, komenda {cmd}: skaner {(on is bool b ? (b ? "chodzi" : "stoi") : "?")}, rigctld g {what ?? "?"}{(sent ? "" : " NIE PRZESZLO")}");
        if (sent) Commanded(radio, what != "STOP");
        else UiWork.Writer.TryWrite(() => PressScan(radio, cmd));
    }

    // The channel a step went to and when: a second press before the poll has read it steps on from there.
    private static readonly int[] StepMem = new int[TciPorts.Length];
    private static readonly long[] StepAt = new long[TciPorts.Length];
    private const int StepFreshMs = 800;

    /// <summary>The previous / next channel of the radio's scan list (the lupa's arrows, the cards' NEXT on a stopped
    /// scan): a recall, which ends a running scan in Oxide. On the radio's own thread (OnRadio), one at a time.</summary>
    private static void StepChannel(int radio, int by)
    {
        if (radio >= StepMem.Length) return;
        var rig = Rigs[radio];
        var r = Fresh(radio);
        long now = Environment.TickCount64;
        int mem = now - StepAt[radio] < StepFreshMs ? StepMem[radio] : r.Memory;
        // Past the channels taken out of the scan, as the scan itself goes (3.12, test: the arrows and NEXT stopped on
        // them). The dial keeps every channel (DialBridge).
        var skip = SkipSet(radio);
        int id = Config.MemoryFrom(radio, mem, r.Hz, by);
        for (int tries = 0; id > 0 && skip.Contains(id) && tries < 1000; tries++)
            id = Config.MemoryFrom(radio, id, 0, by);
        if (id <= 0 || skip.Contains(id)) return;
        ByHand(radio);
        rig.Recall(id);
        Commanded(radio, false);
        StepMem[radio] = id;
        StepAt[radio] = Environment.TickCount64;
    }

    private static void NextChannel(int radio)
    {
        bool? scanning = Scanning(radio) ?? Rigs[radio].ReadScanning();
        // Running, or an Oxide that can't say: its own NEXT (the next channel, and the scan goes on).
        if (scanning != false)
        {
            ScanCommand(radio, Proto.ScanCmdNext);
            return;
        }
        StepChannel(radio, 1);
        Console.WriteLine($"[skaner] radio {radio}: NEXT przy zatrzymanym skanie = nastepny kanal, bez skanowania");
    }

    private static void PressScan(int radio, byte cmd)
    {
        long hz = Rigs[radio].ReadHz();
        if (hz == 0) return;
        bool pressed = false;
        var left = ScannerBridge.PressByRig(cmd, [(radio, hz)], ref pressed);
        if (left.Count == 0) return;
        foreach (var (r, problem) in OxideUi.Press(cmd, left, out _))
            Console.WriteLine($"[www] radio {r}, komenda {cmd}: {problem}");
    }

    /// <summary>
    /// With all a channel stores where Oxide can, and otherwise its frequency and mode: only
    /// the patched Oxide knows how to recall. Either way it ends a scan on this radio.
    /// </summary>
    private static void Recall(int radio, int id)
    {
        if (Rigs[radio].TryRecall(id)) return;
        foreach (var c in Json(Path.Combine(OxideConfigDir, "memories.json")).AsArray())
            if (c!["id"]!.GetValue<int>() == id)
            {
                string mode = c["mode"]?.GetValue<string>() switch
                {
                    "Am" => "AM", "Sam" => "AMS", "Wfm" => "WFM", "Usb" => "USB", "Lsb" => "LSB", "Cw" => "CW", _ => "FM",
                };
                Rigs[radio].TuneTo((long)c["freq_hz"]!.GetValue<double>(), mode);
                return;
            }
    }

    /// <summary>The panel's own page does this already, and only the panel can draw its screen.</summary>
    private static async Task SetPanelPage(bool scanner)
    {
        if (PanelIp() is not { } ip) return;
        try
        {
            using var form = new FormUrlEncodedContent([new("key", "scan"), new("value", scanner ? "1" : "0")]);
            using var answer = await PanelHttp.PostAsync($"http://{ip}/api/set", form);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            Console.WriteLine($"[www] panel nie odpowiada: {e.Message}");
        }
    }

    // ---------------------------------------------------------------- channels

    private static JsonNode Json(string path) =>
        JsonNode.Parse(File.ReadAllBytes(path)) ?? throw new JsonException(path);

    /// <summary>Oxide's own lists, as they stand: the page does the rest.</summary>
    private static string ChannelsJson()
    {
        var radios = new JsonArray();
        foreach (var r in Json(Path.Combine(OxideConfigDir, "radios.json"))["radios"]!.AsArray())
        {
            int id = r!["id"]!.GetValue<int>();
            // A radio switched off in Oxide (one receiver for both bands) has no card on the page.
            if (id >= Radios.Length || r["enabled"]?.GetValue<bool>() == false) continue;
            var scanner = Json(Path.Combine(id == 0 ? OxideConfigDir : Path.Combine(OxideConfigDir, $"radio-{id}"), "scanner.json"));
            radios.Add(new JsonObject
            {
                ["id"] = id,
                ["nazwa"] = r["name"]!.GetValue<string>(),
                ["foldery"] = scanner["folders"]?.DeepClone() ?? new JsonArray(),
                ["pomijane"] = scanner["skip"]?.DeepClone() ?? new JsonArray(),
            });
        }
        var channels = new JsonArray();
        foreach (var c in Json(Path.Combine(OxideConfigDir, "memories.json")).AsArray())
            channels.Add(new JsonObject
            {
                ["id"] = c!["id"]!.GetValue<int>(),
                ["nazwa"] = c["name"]!.GetValue<string>(),
                ["hz"] = (long)Math.Round(c["freq_hz"]!.GetValue<double>()),
                ["tryb"] = c["mode"]?.GetValue<string>() ?? "",
                ["folder"] = c["folder"]?.DeepClone(),
            });
        return new JsonObject
        {
            ["radia"] = radios,
            ["foldery"] = Json(Path.Combine(OxideConfigDir, "memory_folders.json")),
            ["kanaly"] = channels,
        }.ToJsonString();
    }

    /// <summary>16-bit mono PCM at <see cref="AudioRate"/>, its lengths at the maximum: a stream with no end.</summary>
    private static byte[] WavHeader()
    {
        var h = new byte[44];
        Encoding.ASCII.GetBytes("RIFF").CopyTo(h, 0);
        BitConverter.GetBytes(-1).CopyTo(h, 4);
        Encoding.ASCII.GetBytes("WAVEfmt ").CopyTo(h, 8);
        BitConverter.GetBytes(16).CopyTo(h, 16);
        BitConverter.GetBytes((short)1).CopyTo(h, 20);
        BitConverter.GetBytes((short)1).CopyTo(h, 22);
        BitConverter.GetBytes(AudioRate).CopyTo(h, 24);
        BitConverter.GetBytes(AudioRate * 2).CopyTo(h, 28);
        BitConverter.GetBytes((short)2).CopyTo(h, 32);
        BitConverter.GetBytes((short)16).CopyTo(h, 34);
        Encoding.ASCII.GetBytes("data").CopyTo(h, 36);
        BitConverter.GetBytes(-1).CopyTo(h, 40);
        return h;
    }

    /// <summary>Whether memory <paramref name="id"/> is on this radio's skip list, as Oxide last saved it.</summary>
    private static HashSet<int> SkipSet(int radio)
    {
        try
        {
            var scanner = Json(Path.Combine(radio == 0 ? OxideConfigDir : Path.Combine(OxideConfigDir, $"radio-{radio}"), "scanner.json"));
            return scanner["skip"] is JsonArray skip
                ? skip.Where(n => n is not null).Select(n => n!.GetValue<int>()).ToHashSet() : [];
        }
        catch (Exception e) when (e is IOException or System.Text.Json.JsonException or InvalidOperationException or FormatException) { return []; }
    }

    private static bool Skipped(int radio, int id)
    {
        var scanner = Json(Path.Combine(radio == 0 ? OxideConfigDir : Path.Combine(OxideConfigDir, $"radio-{radio}"), "scanner.json"));
        return scanner["skip"] is JsonArray skip && skip.Any(n => n?.GetValue<int>() == id);
    }

    private static long ChannelsStamp()
    {
        try
        {
            string[] files =
            [
                Path.Combine(OxideConfigDir, "memories.json"), Path.Combine(OxideConfigDir, "memory_folders.json"),
                Path.Combine(OxideConfigDir, "scanner.json"), Path.Combine(OxideConfigDir, "radio-1", "scanner.json"),
                Path.Combine(OxideConfigDir, "radios.json"),
            ];
            return files.Max(f => File.GetLastWriteTimeUtc(f).Ticks);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return 0; }
    }

    // ---------------------------------------------------------------- viewers

    private static void AddViewer(Viewer viewer)
    {
        bool start;
        lock (Viewers)
        {
            Viewers.Add(viewer);
            start = !_polling;
            _polling = true;
        }
        if (start) new Thread(PollLoop) { IsBackground = true, Name = "www-poll" }.Start();
    }

    private static void AddListener(TcpClient client)
    {
        bool start;
        lock (Viewers)
        {
            Listeners.Add(client);
            start = !_polling;
            _polling = true;
        }
        if (start) new Thread(PollLoop) { IsBackground = true, Name = "www-poll" }.Start();
    }

    /// <summary>A spectrum row: the page's 512 points to most viewers, the 1024 to those that asked (biny=1024).</summary>
    private static void BroadcastSpectrum(string page, string fine)
    {
        byte[] forPage = Encoding.UTF8.GetBytes($"event: widmo\ndata: {page}\n\n");
        byte[] forFine = Encoding.UTF8.GetBytes($"event: widmo\ndata: {fine}\n\n");
        Viewer[] now;
        lock (Viewers) now = Viewers.ToArray();
        foreach (var v in now)
        {
            if (!v.Spectrum) continue;
            try
            {
                lock (v) v.Client.GetStream().Write(v.Fine ? forFine : forPage);
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException or SocketException)
            {
                lock (Viewers) Viewers.Remove(v);
                v.Client.Dispose();
            }
        }
    }

    private static void Broadcast(string kind, string json, bool spectrum)
    {
        byte[] message = Encoding.UTF8.GetBytes($"event: {kind}\ndata: {json}\n\n");
        Viewer[] now;
        lock (Viewers) now = Viewers.ToArray();
        foreach (var v in now)
        {
            if (spectrum && !v.Spectrum) continue;
            try
            {
                // Both the poll and the IQ threads end up here.
                lock (v) v.Client.GetStream().Write(message);
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException or SocketException)
            {
                lock (Viewers) Viewers.Remove(v);
                v.Client.Dispose();
            }
        }
    }

    private static void PollLoop()
    {
        CancellationTokenSource? feeds = null, sound = null;
        long lastViewer = Environment.TickCount64, lastMute = 0, lastStamp = 0, stamp = 0;
        try
        {
            while (true)
            {
                long now = Environment.TickCount64;
                bool any, spectrum, listening;
                lock (Viewers)
                {
                    listening = Listeners.Count > 0;
                    any = Viewers.Count > 0;
                    spectrum = Viewers.Any(v => v.Spectrum);
                    if (any || listening) lastViewer = now;
                    else if (now - lastViewer >= ViewerGraceMs)
                    {
                        _polling = false;
                        return;
                    }
                }

                if (spectrum && feeds is null)
                {
                    feeds = new CancellationTokenSource();
                    for (int i = 0; i < TciPorts.Length; i++)
                    {
                        int radio = i;
                        var token = feeds.Token;
                        new Thread(() => IqFeed(radio, token)) { IsBackground = true, Name = $"www-iq{radio}" }.Start();
                    }
                }
                else if (!spectrum && feeds is not null)
                {
                    feeds.Cancel();
                    feeds = null;
                }

                if (listening && sound is null)
                {
                    sound = new CancellationTokenSource();
                    var token = sound.Token;
                    for (int i = 0; i < TciPorts.Length; i++)
                    {
                        int radio = i;
                        new Thread(() => AudioFeed(radio, token)) { IsBackground = true, Name = $"www-audio{radio}" }.Start();
                    }
                    new Thread(() => AudioMix(token)) { IsBackground = true, Name = "www-mix", Priority = ThreadPriority.AboveNormal }.Start();
                }
                else if (!listening && sound is not null)
                {
                    sound.Cancel();
                    sound = null;
                }

                // Both radios at once: each has its own rigctld and its own state.
                Parallel.For(0, Radios.Length, i => Update(i, now));
                if (now - lastMute >= MuteEveryMs)
                {
                    lastMute = now;
                    _cardMuted = Card.IsMuted(Config.AudioOutput()) == true;
                    _oxideMuted = Card.IsAppMuted(Config.AudioOutput(), OxideProcess) == true;
                }
                if (now - lastStamp >= StampEveryMs)
                {
                    lastStamp = now;
                    stamp = ChannelsStamp();
                }
                if (any) Broadcast("stan", StateJson(stamp), false);
                Thread.Sleep((int)Math.Max(5, PollMs - (Environment.TickCount64 - now)));
            }
        }
        catch (Exception e)
        {
            // The mirror must outlive anything that goes wrong here; the next viewer starts it again.
            Console.WriteLine($"[www] petla odczytu zakonczona: {e.GetType().Name}: {e.Message}");
            lock (Viewers) _polling = false;
        }
        finally
        {
            feeds?.Cancel();
            sound?.Cancel();
        }
    }

    private static void Update(int i, long now)
    {
        var r = Radios[i];
        if (!Rigs[i].TryReadAll(out long hz, out string mode, out int strength, out bool soundOff, out double volume, out int memory, out int bandwidth, out double? squelch, out bool? scanning))
        {
            r.Online = r.Held = r.Transmitting = r.Open = false;
            r.Scanning = null;
            r.Hz = 0;
            return;
        }
        r.Online = true;
        r.Dbm = S9Dbm + strength;
        r.SoundOff = soundOff;
        r.Volume = volume;
        r.Memory = memory;
        r.Mode = mode;
        r.Bandwidth = bandwidth;
        r.Squelch = squelch;
        r.Scanning = scanning;
        Interlocked.Exchange(ref r.ReadAt, now);
        // Oxide now says what the server told it: its own word counts again (Scanning).
        if (i < CmdScan.Length && scanning is bool said && said == CmdScan[i]) Interlocked.Exchange(ref CmdScanAt[i], long.MinValue / 2);
        if (hz != r.Hz)
        {
            r.Hz = hz;
            r.SinceMs = now;
            r.Held = r.Transmitting = false;
            // Put there by hand: standing still at once (3.12: the panel's lupa read SKAN for every move of
            // its red line and hid its channel arrows). The level is read from HoldMs on, as after a scan's stop.
            // Not while the scanner runs: a scan started within the window moves on by itself (3.12, test).
            r.Manual = now - Interlocked.Read(ref r.ManualMs) < ManualHoldMs && Scanning(i) != true;
        }
        if (!r.Held && now - r.SinceMs >= HoldMs) r.Held = true;
        r.Open = r.Held && r.Dbm >= Config.SquelchDbm(i, mode);
        if (!r.Held) return;
        if (r.Open)
        {
            r.AboveMs = now;
            r.Transmitting = true;
        }
        else if (now - r.AboveMs >= TxDropMs)
        {
            r.Transmitting = false;
        }
    }

    private static string StateJson(long stamp)
    {
        var radios = new JsonArray();
        for (int i = 0; i < Radios.Length; i++)
        {
            var r = Radios[i];
            bool? scanning = Scanning(i);
            radios.Add(new JsonObject
            {
                // A stopped scanner never reads "skan" (3.12, test: ~400 ms after a STOP, or after a missed read).
                ["stan"] = !r.Online ? "off" : r.Transmitting ? "tx" : r.Held || r.Manual || scanning == false ? "stop" : "skan",
                ["trzymaj"] = r.Held || r.Manual || scanning == false,   // "tx" says only that someone is on air: is the scan held there or running (3.12)
                // The scanner's own state (3.12, the panel's START green / STOP red): "stan" only reads the frequency,
                // so a scan waiting on a busy channel looked stopped there. As the server knows it best (Scanning).
                ["skanuje"] = scanning,
                ["hz"] = r.Hz,
                ["tryb"] = r.Mode,
                ["dbm"] = r.Dbm,
                ["mem"] = r.Memory,
                ["glos"] = r.Volume,
                ["cisza"] = r.SoundOff,
                ["bw"] = r.Bandwidth,
                ["sql"] = r.Squelch,
            });
        }
        return new JsonObject
        {
            ["oxide"] = OxideRunning(),
            ["karta"] = _cardMuted,
            ["cichy"] = _oxideMuted,
            ["ekran"] = PanelIp() is null ? null : _panelScanner ? "skaner" : "lustro",
            ["kanaly"] = stamp,
            ["radia"] = radios,
        }.ToJsonString();
    }

    // ---------------------------------------------------------------- sound

    /// <summary>
    /// One radio's demodulated audio, which never reaches the sound card: that is what lets the
    /// house stay quiet. Plain TCI hands over the decoders' tap, from before the squelch, so the
    /// Oxide built here is asked for what the squelch let through instead, and its echo says so.
    /// Either way it comes before the volume and the mute, and <see cref="AudioMix"/> applies those.
    /// </summary>
    private static void AudioFeed(int radio, CancellationToken stop)
    {
        var buffer = new byte[64 * 1024];
        float sum = 0;
        int summed = 0;
        while (!stop.IsCancellationRequested)
        {
            try
            {
                using var ws = new ClientWebSocket();
                ws.ConnectAsync(new Uri($"ws://127.0.0.1:{TciPorts[radio]}"), stop).GetAwaiter().GetResult();
                bool streaming = false;
                while (!stop.IsCancellationRequested && ws.State == WebSocketState.Open)
                {
                    int length = 0;
                    WebSocketReceiveResult got;
                    do
                    {
                        got = ws.ReceiveAsync(new ArraySegment<byte>(buffer, length, buffer.Length - length), stop).GetAwaiter().GetResult();
                        length += got.Count;
                    }
                    while (!got.EndOfMessage && length < buffer.Length);

                    if (got.MessageType == WebSocketMessageType.Close) break;
                    if (got.MessageType == WebSocketMessageType.Text)
                    {
                        if (!streaming && Encoding.ASCII.GetString(buffer, 0, length).Contains("ready;"))
                        {
                            streaming = true;
                            Say(ws, "audio_samplerate:48000;audio_heard:true;audio_start:0;", stop);
                        }
                        if (Encoding.ASCII.GetString(buffer, 0, length).Contains("audio_heard:true")) Radios[radio].Heard = true;
                        continue;
                    }
                    if (length < SpectrumFrame.HeaderBytes) continue;
                    var words = MemoryMarshal.Cast<byte, uint>(buffer.AsSpan(0, SpectrumFrame.HeaderBytes));
                    if (words[6] != 1) continue;
                    var samples = MemoryMarshal.Cast<byte, float>(buffer.AsSpan(SpectrumFrame.HeaderBytes, length - SpectrumFrame.HeaderBytes));
                    int count = Math.Min((int)words[5], samples.Length);
                    // Stereo with both sides alike; averaging three takes 48 kHz down to what speech needs.
                    for (int i = 0; i + 1 < count; i += 2)
                    {
                        sum += samples[i];
                        if (++summed < AudioDecimate) continue;
                        Audio[radio].Write(sum / AudioDecimate);
                        sum = 0;
                        summed = 0;
                    }
                }
            }
            catch (Exception e) when (e is WebSocketException or OperationCanceledException or IOException or HttpRequestException or ObjectDisposedException) { }
            Radios[radio].Heard = false;
            stop.WaitHandle.WaitOne(IqRetryMs);
        }
        Audio[radio].Clear();
    }

    /// <summary>Both radios into one stream of 16-bit little-endian samples at <see cref="AudioRate"/>, silence included, so a player's clock never runs dry.</summary>
    private static void AudioMix(CancellationToken stop)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        long sent = 0;
        var mix = new float[AudioRate];
        while (!stop.WaitHandle.WaitOne(AudioTickMs))
        {
            int need = (int)Math.Min(clock.ElapsedMilliseconds * AudioRate / 1000 - sent, mix.Length);
            if (need <= 0) continue;
            sent += need;
            Array.Clear(mix, 0, need);
            for (int r = 0; r < Audio.Length; r++)
            {
                var radio = Radios[r];
                // Without Oxide's own squelch in the audio, the level stands in for it, a poll late.
                Audio[r].MixInto(mix, need, radio.SoundOff || !(radio.Heard || radio.Open) ? 0 : (float)radio.Volume);
            }

            var bytes = new byte[need * 2];
            for (int i = 0; i < need; i++)
            {
                short s = (short)(Math.Clamp(mix[i], -1f, 1f) * short.MaxValue);
                bytes[i * 2] = (byte)s;
                bytes[i * 2 + 1] = (byte)(s >> 8);
            }
            TcpClient[] now;
            lock (Viewers) now = Listeners.ToArray();
            foreach (var c in now)
            {
                try { c.GetStream().Write(bytes); }
                catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException or SocketException)
                {
                    lock (Viewers) Listeners.Remove(c);
                    c.Dispose();
                }
            }
        }
    }

    /// <summary>What has arrived and not been played. Oxide delivers in bursts, so a little is held back first.</summary>
    private sealed class AudioRing
    {
        private readonly float[] _ring = new float[AudioRate * 2];
        private int _read, _count;
        private bool _playing;

        public void Write(float sample)
        {
            lock (_ring)
            {
                _ring[(_read + _count) % _ring.Length] = sample;
                if (_count < _ring.Length) _count++;
                else _read = (_read + 1) % _ring.Length;
            }
        }

        public void Clear()
        {
            lock (_ring) { _read = _count = 0; _playing = false; }
        }

        public void MixInto(float[] mix, int need, float gain)
        {
            lock (_ring)
            {
                // Two clocks drift apart: past this much the delay is dropped rather than kept.
                if (_count > AudioMaxHeld)
                {
                    _read = (_read + _count - AudioHeld) % _ring.Length;
                    _count = AudioHeld;
                }
                if (!_playing && _count < AudioHeld) return;
                _playing = true;
                int take = Math.Min(need, _count);
                for (int i = 0; i < take; i++) mix[i] += _ring[(_read + i) % _ring.Length] * gain;
                _read = (_read + take) % _ring.Length;
                _count -= take;
                if (_count == 0) _playing = false;
            }
        }
    }

    // ---------------------------------------------------------------- spectrum

    /// <summary>
    /// The spectrum of an I/Q buffer's playback (see <see cref="BufferWeb"/>), from its own TCI,
    /// sent as radio 2 + <paramref name="b"/>: the page draws it in that receiver's card while
    /// the card's buffer strip is open, the way Oxide's playback tab shows the buffer's waterfall.
    /// </summary>
    internal static void BufferSpectrum(int b, CancellationToken stop) => IqFeed(2 + b, stop, 50003 + b);

    /// <summary>One radio's IQ stream for as long as anyone wants a spectrum. Oxide can be closed and reopened at will.</summary>
    private static void IqFeed(int radio, CancellationToken stop, int port = 0)
    {
        if (port == 0) port = TciPorts[radio];
        var buffer = new byte[256 * 1024];
        var spectrum = new SpectrumFrame();
        while (!stop.IsCancellationRequested)
        {
            try
            {
                using var ws = new ClientWebSocket();
                ws.ConnectAsync(new Uri($"ws://127.0.0.1:{port}"), stop).GetAwaiter().GetResult();
                long center = 0, vfo = 0;
                bool streaming = false;
                while (!stop.IsCancellationRequested && ws.State == WebSocketState.Open)
                {
                    int length = 0;
                    WebSocketReceiveResult got;
                    do
                    {
                        got = ws.ReceiveAsync(new ArraySegment<byte>(buffer, length, buffer.Length - length), stop).GetAwaiter().GetResult();
                        length += got.Count;
                    }
                    while (!got.EndOfMessage && length < buffer.Length);

                    if (got.MessageType == WebSocketMessageType.Close) break;
                    // CENTER from the panel's lupa (AskCenter): the IQ centre onto the tuned frequency, if still fresh.
                    // Only a radio's own feed (the buffers' feeds are 2 and 3, on their own ports).
                    if (radio < CenterAsk.Length && port == TciPorts[radio])
                    {
                        long ask = Interlocked.Exchange(ref CenterAsk[radio], 0);
                        if (ask > 0 && Environment.TickCount64 - Interlocked.Read(ref CenterAskAt[radio]) < CenterAskMs)
                        {
                            Say(ws, $"dds:0,{ask};", stop);
                            Console.WriteLine($"[skaner] radio {radio}: srodek odbiornika na {ask} Hz (CENTER w lupie)");
                        }
                    }
                    if (got.MessageType == WebSocketMessageType.Text)
                    {
                        foreach (var line in Encoding.ASCII.GetString(buffer, 0, length).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        {
                            if (line == "ready" && !streaming)
                            {
                                streaming = true;
                                Say(ws, $"iq_samplerate:{IqRate};iq_start:0;", stop);
                            }
                            else if (line.StartsWith("dds:0,") && long.TryParse(line[6..], out long d))
                            {
                                if (d != center) spectrum.Retune();
                                center = d;
                            }
                            else if (line.StartsWith("vfo:0,0,") && long.TryParse(line[8..], out long f))
                            {
                                vfo = f;
                            }
                        }
                        continue;
                    }

                    // 16 little-endian u32 and then the samples: rate in [1], float count in [5], type in [6], 0 for IQ.
                    if (length < SpectrumFrame.HeaderBytes) continue;
                    var words = MemoryMarshal.Cast<byte, uint>(buffer.AsSpan(0, SpectrumFrame.HeaderBytes));
                    if (words[6] != 0) continue;
                    var samples = MemoryMarshal.Cast<byte, float>(buffer.AsSpan(SpectrumFrame.HeaderBytes, length - SpectrumFrame.HeaderBytes));
                    int count = Math.Min((int)words[5], samples.Length);
                    if (spectrum.Add(samples[..count], words[1], center, vfo) is { } frames)
                        foreach (var (frame, mean, rowCenter, rowVfo) in frames)
                        {
                            // 1024 points for the panel (biny=1024, Oxide's own resolution here) with the averaged
                            // row for its spectrum line ("a"); every second pair joined (the stronger) for the
                            // page's 512, as before.
                            var page = new byte[frame.Length / 2];
                            for (int i = 0; i < page.Length; i++) page[i] = Math.Max(frame[2 * i], frame[2 * i + 1]);
                            uint span = words[1];
                            // The row's own centre and VFO: one made of the samples before a retune keeps theirs.
                            string head = $"{{\"r\":{radio},\"c\":{rowCenter},\"v\":{rowVfo},\"s\":{span},\"d\":\"";
                            BroadcastSpectrum($"{head}{Convert.ToBase64String(page)}\"}}",
                                              $"{head}{Convert.ToBase64String(frame)}\",\"a\":\"{Convert.ToBase64String(mean)}\"}}");
                        }
                }
            }
            catch (Exception e) when (e is WebSocketException or OperationCanceledException or IOException or HttpRequestException or ObjectDisposedException) { }
            stop.WaitHandle.WaitOne(IqRetryMs);
        }
    }

    private static void Say(ClientWebSocket ws, string line, CancellationToken stop)
    {
        foreach (var command in line.Split(';', StringSplitOptions.RemoveEmptyEntries))
            ws.SendAsync(Encoding.ASCII.GetBytes(command + ";"), WebSocketMessageType.Text, true, stop).GetAwaiter().GetResult();
    }

    /// <summary>
    /// The strongest of two transforms per bin into one row for the page and the panel (held peaks, as
    /// Oxide draws its rows; until 3.12 their average, which drew the noise smoother and darker than
    /// Oxide's - user: "nie umiem ustawić takiego samego widoku jak w Oxide"), a row every
    /// <see cref="RowSeconds"/> of signal (about 15 a second at any sample rate; the samples between
    /// rows are passed over, so the work stays the same at any rate). One byte a bin, 0 to 255 for
    /// <see cref="FloorDb"/> to 0 dB of full scale. Until 2.12 it was up to four transforms and a row
    /// at most every 100 ms of wall clock - Oxide's I/Q comes in lumps, so the rows came 100-480 ms
    /// apart and the panel's waterfall scrolled in jerks (user: "lekko przycina").
    /// </summary>
    private sealed class SpectrumFrame
    {
        public const int HeaderBytes = 64;
        private const int Size = 2048, Bins = 1024, PerRow = 2;   // 512 until 3.12 (1024 = 61 Hz, as Oxide's 4096 at 250 kS/s)
        private const double RowSeconds = 0.066;
        private const double FloorDb = -150;
        private long _skip;

        // 3.12 (user: the spectrum line on the panel "chujnia", a comb next to Oxide's): a transform every Hop
        // samples (75 % overlap, as Oxide keeps its analyser running) and, besides the waterfall's held peaks of
        // the two non-overlapping ones (as until now - its colours are calibrated on them), the MEAN of all eight
        // for the spectrum line, which Oxide draws from an averaged power too (its avg_power).
        private const int Hop = Size / 4, FftsPerRow = PerRow * Size / Hop;
        private readonly Complex[] _ring = new Complex[Size];
        private readonly double[] _sum = new double[Size];
        private int _ringPos, _ringFill, _sinceHop, _ffts;

        private readonly Complex[] _in = new Complex[Size];
        private readonly Complex[] _twiddle = new Complex[Size / 2];
        private readonly double[] _window = new double[Size];
        private readonly double[] _power = new double[Size];
        private readonly double _scale;

        public SpectrumFrame()
        {
            double sum = 0;
            for (int i = 0; i < Size; i++)
            {
                _window[i] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / Size);
                sum += _window[i];
            }
            for (int i = 0; i < Size / 2; i++) _twiddle[i] = Complex.FromPolarCoordinates(1, -2 * Math.PI * i / Size);
            _scale = 1 / (sum * sum);
        }

        // The rows' clock (4.12, user: the waterfall's pace while scanning "drażni mnie"): a full row takes ~0.09 s of
        // one centre, and the scanner retunes the receiver every ~0.05-0.1 s - each retune started the row again, so a
        // scanning radio gave 2-10 uneven rows a second against a staying one's 15. Now a row is also due every
        // RowSeconds of samples counted across retunes: made of the transforms this centre has (one at least, ~33 ms),
        // or of those the last centre had when the scanner left it (_cut, with its own centre and VFO). A staying
        // radio's full rows come at that same moment, so they are as before.
        private long _clock;                          // samples since the last row, retunes included
        private (byte[] Peak, byte[] Mean, long C, long V)? _cut;
        private int _cutFfts;
        private long _tagC, _tagV;                    // the centre and VFO the samples now are for

        /// <summary>The old window's samples say nothing about the new one.</summary>
        private void Reset()
        {
            _skip = 0;
            _ringPos = _ringFill = _sinceHop = _ffts = 0;
            Array.Clear(_power);
            Array.Clear(_sum);
        }

        /// <summary>The receiver's centre moved (the scanner): this centre's transforms kept for the row due next, the ring anew.</summary>
        public void Retune()
        {
            if (_ffts > 0)
            {
                _cutFfts = _ffts;
                var (peak, mean) = MakeRow();
                _cut = (peak, mean, _tagC, _tagV);
            }
            Reset();
        }

        /// <summary>
        /// Interleaved I and Q at rate samples a second, for that centre and VFO. Returns the rows finished in it, if
        /// any: the waterfall's (held peaks) and the spectrum line's (the mean), each with the centre and VFO it is of.
        /// </summary>
        public List<(byte[] Peak, byte[] Mean, long C, long V)>? Add(ReadOnlySpan<float> iq, uint rate, long center, long vfo)
        {
            List<(byte[], byte[], long, long)>? rows = null;
            _tagC = center;
            _tagV = vfo;
            long due = (long)(rate * RowSeconds);
            for (int i = 0; i + 1 < iq.Length; i += 2)
            {
                // A row's time is up and no full row came (a full one comes at exactly due): what there is, the
                // centre's own if it has as many transforms as the one cut short, else that one; nothing yet - the
                // first transform of this centre makes it.
                if (++_clock > due)
                {
                    if (_ffts > 0 && (_cut is null || _ffts >= _cutFfts))
                    {
                        var (peak, mean) = MakeRow();
                        (rows ??= new()).Add((peak, mean, _tagC, _tagV));
                        _cut = null;
                        _clock = 0;
                    }
                    else if (_cut is { } cut)
                    {
                        (rows ??= new()).Add(cut);
                        _cut = null;
                        _clock = 0;
                    }
                }
                if (_skip > 0) { _skip--; continue; }
                _ring[_ringPos] = new Complex(iq[i], iq[i + 1]);
                _ringPos = (_ringPos + 1) % Size;
                if (_ringFill < Size)
                {
                    if (++_ringFill < Size) continue;
                    _sinceHop = Hop - 1;   // the first whole window: a transform now
                }
                if (++_sinceHop < Hop) continue;
                _sinceHop = 0;
                for (int k = 0; k < Size; k++)
                {
                    var c = _ring[(_ringPos + k) % Size];
                    _in[k] = new Complex(c.Real * _window[k], c.Imaginary * _window[k]);
                }
                Transform();
                bool held = _ffts % (Size / Hop) == 0;   // the two non-overlapping ones: the waterfall's peaks
                for (int k = 0; k < Size; k++)
                {
                    double p = _in[k].Real * _in[k].Real + _in[k].Imaginary * _in[k].Imaginary;
                    _sum[k] += p;
                    if (held) _power[k] = Math.Max(_power[k], p);
                }
                if (++_ffts < FftsPerRow) continue;
                var (full, fullMean) = MakeRow();
                (rows ??= new()).Add((full, fullMean, _tagC, _tagV));
                _cut = null;
                _clock = 0;
                long gap = Math.Max(0, due - (long)PerRow * Size);
                // A real gap (a faster stream): the next row's first transform on fresh samples only - its ring would
                // join samples from before the gap to new ones (3.12, review) -, at the same pace (the ring's refill
                // takes Size - Hop samples more than a hop). A few samples (~30 at 62.5 kS/s): the ring goes on.
                if (gap >= Size - Hop) { _skip = gap - (Size - Hop); _ringFill = 0; }
                else _skip = gap;
            }
            return rows;
        }

        private (byte[] Peak, byte[] Mean) MakeRow()
        {
            for (int k = 0; k < Size; k++) _sum[k] /= _ffts;
            var peak = Pack(_power);
            var mean = Pack(_sum);
            Array.Clear(_power);
            Array.Clear(_sum);
            _ffts = 0;
            return (peak, mean);
        }

        // A row of power per natural bin into Bins bytes (the strongest of each group), the middle in the middle.
        private byte[] Pack(double[] power)
        {
            var row = new byte[Bins];
            int per = Size / Bins;
            // The receiver's LO leaking in at DC - the middle, where Oxide's TCI centres the I/Q on the tuned
            // frequency - as Oxide hides it in its own spectrum ("DC spike suppression": the bins around DC read
            // as their neighbours' average): +-3 bins here (its +-2 at half our resolution, the spike is a
            // little wider). 3.12, user: "na 70cm pojawia się pasek którego nie ma w Oxide".
            double near = 0;
            for (int d = 5; d <= 10; d++) near += power[d] + power[Size - d];
            near /= 12;
            for (int d = -3; d <= 3; d++) power[(d + Size) % Size] = near;
            for (int b = 0; b < Bins; b++)
            {
                double peak = 0;
                // Negative frequencies first, so the centre of the window is the middle of the row.
                for (int k = 0; k < per; k++) peak = Math.Max(peak, power[(b * per + k + Size / 2) % Size]);
                double db = 10 * Math.Log10(peak * _scale + 1e-20);
                row[b] = (byte)Math.Clamp((db - FloorDb) * 255 / -FloorDb, 0, 255);
            }
            return row;
        }

        private void Transform()
        {
            for (int i = 1, j = 0; i < Size; i++)
            {
                int bit = Size >> 1;
                for (; (j & bit) != 0; bit >>= 1) j ^= bit;
                j ^= bit;
                if (i < j) (_in[i], _in[j]) = (_in[j], _in[i]);
            }
            for (int len = 2; len <= Size; len <<= 1)
            {
                int half = len / 2, step = Size / len;
                for (int start = 0; start < Size; start += len)
                    for (int k = 0; k < half; k++)
                    {
                        var odd = _in[start + k + half] * _twiddle[k * step];
                        _in[start + k + half] = _in[start + k] - odd;
                        _in[start + k] += odd;
                    }
            }
        }
    }
}
