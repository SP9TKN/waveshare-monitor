namespace CydMonitor;

/// <summary>
/// Mirror of firmware/waveshare-monitor/protocol.h. The two files are the same contract written
/// twice, so any change here needs the matching change there. It is the CYD monitor's protocol
/// (v4 over TCP, v5 pixels over UDP) with an 800x448 canvas, its own ports and discovery words,
/// and two new device -> server messages for touch.
/// </summary>
internal static class Proto
{
    public const byte Version = 4;
    /// <summary>Ten above the CYD monitor's 7788, so both servers can run on one PC.</summary>
    public const int  Port    = 7798;
    public const int  DiscoveryPort = Port - 1;
    public const string DiscoveryAsk    = "WSMON?";
    public const string DiscoveryAnswer = "WSMON!";

    /// <summary>
    /// The canvas: the panel's full width, minus the 32 rows at the bottom that are its own bar.
    /// 800x448 is within 0.5% of 16:9, so a 1920x1080 desktop fills it with a 2 px border.
    /// </summary>
    public const int W = 800;
    public const int H = 448;

    /// <summary>
    /// Rows reserved at the bottom in Stretch mode for a stats overlay. The CYD drew its stats
    /// over the picture; this panel draws them in its own bar below the canvas, so nothing is
    /// reserved.
    /// </summary>
    public const int StatsMarginPx = 0;

    public const int TileW  = 16;
    public const int TileH  = 16;
    public const int TilesX = W / TileW;   // 50
    public const int TilesY = H / TileH;   // 28

    // device -> server
    public const byte MsgHello = 0x01;
    public const byte MsgAck   = 0x02;
    public const byte MsgTouch = 0x03;
    public const byte MsgOpt   = 0x04;
    public const byte MsgPing  = 0x05;
    public const byte MsgDiag  = 0x06;
    public const byte MsgUdpHello = 0x07;
    public const byte MsgScanCmd = 0x08;
    /// <summary>
    /// u8 flags (<see cref="TouchesCancel"/>), u8 n, then n x { u8 id, u16 x, u16 y }: every contact
    /// that is down for Windows right now, in canvas pixels. A contact missing from a set has
    /// been lifted, or cancelled with the flag (no click). Sent on every change and at least
    /// every 50 ms while anything is down; the empty set is repeated after the last lift.
    /// </summary>
    public const byte MsgTouches = 0x09;
    /// <summary>u8 phase (View*), u16 cx, u16 cy, u16 dist: a two-finger zoom/pan of the mirrored view.</summary>
    public const byte MsgView = 0x0A;

    // server -> device
    public const byte MsgConfig = 0x81;
    public const byte MsgFrame  = 0x82;
    public const byte MsgOptAck = 0x83;
    public const byte MsgText   = 0x84;
    public const byte MsgJpegTables = 0x85;
    public const byte MsgTransport = 0x86;
    public const byte MsgScan = 0x87;
    public const byte MsgScanPop = 0x88;
    /// <summary>
    /// u16 len, bytes[len]: the JPEG tables of the FILM bands. They have a quality of their own
    /// (--film-quality), and decoded with MSG_JPEGTABLES' tables instead they came out at about half
    /// the contrast - the grey veil over the film of 27.11. Sent only once the panel has said
    /// (OPT_FILM) that it keeps this second set; until then no FILM datagram goes out.
    /// </summary>
    public const byte MsgFilmTables = 0x89;
    /// <summary>
    /// u16 x, u16 y, u16 w, u16 h, then w pixels RGB565 big-endian: a new top row for a waterfall the
    /// panel scrolls itself (the scanner screen, 27.11 - sent as tiles, a waterfall that moved
    /// every line was the whole rectangle again each time). The rectangle is in canvas pixels.
    /// </summary>
    public const byte MsgWfLine = 0x8A;

    /// <summary>
    /// u16 x, u16 y, u16 w, u16 h, then h rows of w pixels RGB565 big-endian, the top row first: a whole
    /// waterfall the panel scrolls itself, drawn at once (2.12: the scanner's lupa redrawn from its
    /// history when it opens, changes radio or zooms, instead of starting empty).
    /// </summary>
    public const byte MsgWfImage = 0x8B;

    /// <summary>
    /// Coded waterfalls (3.12, after <see cref="OptWfCodes"/>): the panel keeps one byte per pixel (the
    /// signal in dB, <see cref="OxideLook"/>'s code) and draws them through a colour table, so a new
    /// floor or contrast is 512 bytes instead of the whole picture again.
    /// MSG_WFLUT: u16 x, u16 y, 256 x u16 RGB565 BE - the colours of the waterfall at (x, y), redrawn at once.
    /// </summary>
    public const byte MsgWfLut = 0x8C;
    /// <summary>u16 x, u16 y, u16 w, u16 h (top bit: clear first), w codes: a coded waterfall's new top row.</summary>
    public const byte MsgWfLine8 = 0x8D;
    /// <summary>u16 x, u16 y, u16 w, u16 h, h rows of w codes, the top row first: a whole coded waterfall, shown once all in.</summary>
    public const byte MsgWfImage8 = 0x8E;
    /// <summary>u16 x, u16 y, i32 a, i32 b (16.16): the coded waterfall at (x, y) shown stretched while two fingers zoom -
    /// screen column i takes kept column (a + i * b) >> 16; the next MSG_WFIMAGE8 ends it (OPT_WFCODES 2).</summary>
    public const byte MsgWfView = 0x8F;
    /// <summary>(no body): the scanner's layout changed - the old waterfall rectangles take tiles again at once (OPT_WFCODES 2).</summary>
    public const byte MsgWfReset = 0x90;
    /// <summary>
    /// A spectrum line the panel draws itself (OPT_WFCODES 4, 3.12): u16 x, y, w, h; u8 rgb line, gradient top,
    /// gradient bottom, grid; u8 nGrid, nGrid x u16 row; u8 nMarks, nMarks x { u16 x, u8 rgb[3], u8 width };
    /// w x u16 the line's row per column (0xFFFF none). Little-endian.
    /// </summary>
    public const byte MsgSpecLine = 0x91;
    /// <summary>
    /// The scanner cards' bubbles kept on top of the panel's own spectrum lines and waterfalls (OPT_WFCODES 6, 4.12):
    /// u16 x, y, w, h (w 0: none), u32 n, n bytes of runs, row by row - u16 c: bit 15 = c &amp; 0x7FFF pixels not the
    /// bubble, else c pixels of the u16 colour that follows (as the panel's frame buffer holds it, = the canvas's
    /// value). Canvas pixels as drawn, turned already when upside down. Little-endian.
    /// </summary>
    public const byte MsgOverlay = 0x92;
    /// <summary>In <see cref="MsgOverlay"/>'s picture the panel never takes this colour as the bubble's.</summary>
    public const ushort OverlayKey = 0x2108;

    /// <summary>CONFIG flag bit 0: this server can carry pixels over UDP (protocol v5 data plane).</summary>
    public const byte ConfigFlagUdp = 0x01;
    /// <summary>CONFIG flag bit 1: this server injects <see cref="MsgTouches"/> into Windows and takes <see cref="MsgView"/>.</summary>
    public const byte ConfigFlagTouch = 0x02;

    public const int  TouchMax = 5;
    public const byte TouchesCancel = 0x01;

    public const byte ViewBegin  = 0;
    public const byte ViewUpdate = 1;
    public const byte ViewEnd    = 2;
    public const byte ViewReset  = 3;

    public const int ScanRadios    = 2;
    public const int ScanNameBytes = 32;
    public const int ScanFreqBytes = 16;
    public const int ScanRecBytes  = 1 + 2 + ScanNameBytes + ScanFreqBytes;
    public const byte ScanOffline = 0;
    public const byte ScanRunning = 1;
    public const byte ScanHold    = 2;
    public const byte ScanFlagMuted = 0x01;
    public const byte ScanFlagRadio0Off = 0x02;
    public const byte ScanCmdStart = 1;
    public const byte ScanCmdStop  = 2;
    public const byte ScanCmdNext  = 3;
    public const byte ScanCmdMute  = 4;
    public const byte ScanCmdSound = 5;

    public const int UdpDataPort   = Port + 1;
    public const int UdpDevicePort = Port + 2;

    public const byte DgData = 0xD1;
    public const byte DgAck  = 0xD2;
    public const byte DgFlagRepaint  = 0x01;
    public const byte DgFlagFrameEnd = 0x02;
    /// <summary>On a frame's last datagram (13.12): the frame stopped at the byte budget, more of the picture follows.
    /// Not sent now and not read by the firmware (the off-screen composing it was for was taken back).</summary>
    public const byte DgFlagMore     = 0x08;
    /// <summary>FILM: the band's scan is half the size (tw*8 x th*8 px); the panel doubles it.</summary>
    public const byte DgFlagFilmHalf = 0x04;
    /// <summary>DATA and FILM (13.12): the picture is for screen (flags &gt;&gt; DgScreenShift) &amp; 7 - the panel drops what was
    /// drawn for a screen it no longer shows (user: "zawias to połowa ekranu w skanerze a połowa w aprs").</summary>
    public const byte DgFlagScreen   = 0x80;
    public const int  DgScreenShift  = 4;
    public const int DgHeaderBytes = 9;
    public const int DgRectHeaderBytes = 6;
    public const int DgMaxBytes = 1400;
    public const int DgAckBytes = 18;

    public const byte TouchDown = 0;
    public const byte TouchMove = 1;
    public const byte TouchUp   = 2;

    public const byte OptBrightness = 1;
    public const byte OptContrast   = 2;
    public const byte OptGamma      = 3;
    public const byte OptScaleMode  = 4;
    public const byte OptSrcRes     = 5;
    public const byte OptDither     = 6;
    public const byte OptPause      = 7;
    public const byte OptRefresh    = 8;
    public const byte OptStats      = 9;
    public const byte OptSharpen    = 10;
    public const byte OptScanner    = 11;
    /// <summary>Server -> device only, in OPTACK: the mirrored view's zoom x100 (100 = whole desktop).</summary>
    public const byte OptZoom       = 12;
    /// <summary>Device -> server: 0 = fingers are Windows touch, 1 = the first finger drives the mouse.</summary>
    public const byte OptTouchMode  = 13;
    /// <summary>Device -> server, in its hello: 1 = it takes FILM datagrams and keeps their own tables (MSG_FILMTABLES).</summary>
    public const byte OptFilm       = 14;
    /// <summary>Server -> device only, in OPTACK: 1 = the panel shows a copy of the active window, 0 = the whole monitor.</summary>
    public const byte OptViewMode   = 15;
    /// <summary>Device -> server: the screen on show (PanelScreens: 0 monitor, 1 scanner, 2 weather, 3 power, 4 settings).</summary>
    public const byte OptScreen     = 16;
    /// <summary>Device -> server: 1 = switch dark mode. Server -> device (OPTACK): dark mode on / off.</summary>
    public const byte OptDark       = 17;
    /// <summary>Server -> device (OPTACK): put the backlight out after this many minutes without a touch; 0 = never.</summary>
    public const byte OptAutoOff    = 18;
    /// <summary>Device -> server: 1 = switch all sound (the PC's card, as the scanner page's mute does). Server -> device (OPTACK): muted / not.</summary>
    public const byte OptMuteAll    = 19;
    /// <summary>Server -> device (OPTACK): the panel stands upside down (1) - the server turns the picture, the panel its bar and touch.</summary>
    public const byte OptRotate     = 20;
    /// <summary>Device -> server, in the hello: 1 = it keeps coded waterfalls (MSG_WFLUT / WFLINE8 / WFIMAGE8, 3.12).</summary>
    public const byte OptWfCodes    = 21;

    // FILM datagram: one fragment of a film band (standalone 4:2:0 JPEG scan of tw x th tiles,
    // tables from MSG_FILMTABLES). Same seq space and acknowledgement as DATA, never resent.
    //   u8 type, u8 flags, u16 session, u32 seq, u16 filmFrame, u8 band, u8 frag, u8 fragCount,
    //   u8 tx, u8 ty, u8 tw, u8 th, u16 scanLen, u16 frameBands, payload. Mirror of protocol.h.
    // frameBands (27.11): every band this film frame has (bit = band); the panel draws a frame's
    // bands together once all of them are in (or the next frame starts), so bands of different
    // frames no longer show side by side.
    public const byte DgFilm          = 0xD3;
    public const int  FilmHdrBytes    = 21;
    public const int  FilmFragBytes   = 1376;
    public const int  FilmMaxBands    = 16;
    public const int  FilmMaxFrags    = 24;
    public const int  FilmScanMax     = FilmMaxFrags * FilmFragBytes;
    public const int  FilmBandHTiles  = 4;    // 64 px
    public const int  FilmMaxWTiles   = 25;   // 400 px

    public const int StripHeaderBytes = 13;

    public const byte EncSolid = 0;
    public const byte EncRaw   = 1;
    public const byte EncRle   = 2;
    public const byte EncPal1  = 3;
    public const byte EncPal4  = 4;
    public const byte EncJpeg  = 5;

    /// <summary>Longest ENC_JPEG scan the device can rebuild a header around; mirrors JPEG_MAX_SCAN.</summary>
    public const int JpegMaxScan = W * TileH * 2 - 640 - 2;

    /// <summary>
    /// Resolutions for a virtual monitor (--virtual), indexed by OPT_SRC_RES. All 16:9, which the
    /// canvas matches, and all in the Parsec virtual display's own preset list (it silently
    /// ignores anything else, see Monitors.SetResolution). 1280x720 is the default: text at 0.62
    /// of its size is still readable on 7 inches; the larger ones trade that for desktop area.
    /// A real monitor's resolution is never changed (see DeviceSession.ApplyResolution).
    /// </summary>
    public static readonly (int W, int H)[] ResTable =
    [
        (1280, 720), (1366, 768), (1600, 900), (1920, 1080),
        // The panel as a small monitor of its own: 800x448 is its picture pixel for pixel, 1024x576
        // a little more room, 640x360 everything a quarter larger (enlarged to the panel). None is
        // in the driver's presets: scripts\rozdzielczosci-panelu.ps1 adds them as its custom
        // modes (HKLM\SOFTWARE\Parsec\vdd), read when a display is added.
        (800, 448), (1024, 576), (640, 360),
    ];
}

internal enum ScaleMode : byte
{
    /// <summary>Whole source, aspect preserved, black bars if it doesn't divide evenly.</summary>
    Fit = 0,
    /// <summary>Whole source stretched to fill the canvas regardless of aspect.</summary>
    Stretch = 1,
    /// <summary>No scaling: a canvas-sized window of the source, panning with the cursor.</summary>
    OneToOne = 2,
}
