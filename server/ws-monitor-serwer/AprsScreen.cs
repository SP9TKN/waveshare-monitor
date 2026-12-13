using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using static CydMonitor.AprsData;

namespace CydMonitor;

/// <summary>
/// The panel's APRS screen (13.12.2026, user: "tak jak mam uproszczoną wersję skanera w ws panel tak samo chce
/// uproszczony aprs system"): APRSBox's map with its stations (a tap: the station's card), the frames Direwolf,
/// LoRa and APRS-IS brought, later the spectrum with PTT, messages, the daily reports, a beacon. All of it read
/// from APRSBox (AprsData), which stays the station's program.
/// Tabs at the bottom: Mapa | Pakiety | Widmo | Wiadomości | Raporty.
/// </summary>
internal static class AprsScreen
{
    // The tabs along the bottom 32 px high (13.12, user: "zwęź dolną belkę, zyskaj trochę miejsca"; was 40).
    private const int W = Proto.W, TabY = 416, TabW = W / 5, Bottom = TabY - 4;
    private const int HomeZoom = 11;                       // one wider than 12 (13.12, user: "widok podstawowy jeden szerzej, niezgodne z APRSBox")
    private const double FallLat = 52.0, FallLon = 19.0;   // and its view with no station set
    private const int FallZoom = 6;

    private static readonly Rectangle MapR = new(0, 0, 590, Bottom);
    private const int ColX = 594, ColW = W - ColX;
    private static readonly Rectangle ColR = new(ColX, 0, ColW, Bottom);
    // The map's buttons (13.12, user: no + / - - two fingers, a double tap, a long press zoom -, the row to the left, 20 % smaller).
    private static readonly Rectangle BtnHome = new(5, 5, 34, 30), BtnLayer = new(42, 5, 98, 30), BtnFilter = new(143, 5, 70, 30);
    private static readonly Rectangle CardCenter = new(ColX, Bottom - 42, 78, 42), CardPk = new(ColX + 82, Bottom - 42, 74, 42),
                                      CardClose = new(ColX + 160, Bottom - 42, ColW - 160, 42);
    private const int PkTop = 46, PkRowH = 24;   // 13.12, user: "pakiety czcionka większa" (was 19)
    // The spectrum: the map column's small waterfall, the Widmo tab's lamps, scale and waterfall.
    // Both waterfalls on whole 16 px tiles (the panel may draw them itself, AprsAudio.BigH): the small one the column's
    // whole width (from 592, 2 px left of the column), y 80-127; the big one y 80-399.
    private static readonly Rectangle MiniWf = new(592, 80, AprsAudio.MiniW, AprsAudio.MiniH);
    private static readonly Rectangle LampRx = new(ColX + 5, 36, 96, 28), LampTx = new(ColX + 105, 36, 96, 28);
    private static readonly Rectangle BigRx = new(8, 8, 210, 44), BigTx = new(226, 8, 210, 44);
    private const int ScaleY = 58;
    private static readonly Rectangle BigWf = new(0, 80, AprsAudio.BigW, AprsAudio.BigH);
    // Lower (13.12, user: "beacon teraz, zmniejsz pasek, napis niżej, daj miejsce na więcej pakietów"; was 40).
    // Then smaller still, narrower too ("jeszcze zmniejsz, na szerokość też, wciśnij jeszcze jedną linię pakietu").
    private static readonly Rectangle BeaconBtn = new(ColX + 33, Bottom - 23, ColW - 66, 26);   // then a little taller, down to the tabs
    // Messages: the conversations on the left, the one picked on the right.
    private const int ConvW = 300, ConvRowH = 62, ThreadX = 304, ThreadTop = 44;
    private static readonly Rectangle ConvList = new(0, 0, ConvW, Bottom), ThreadBody = new(ThreadX, ThreadTop, W - ThreadX, Bottom - ThreadTop);
    // Reports: back / forward, day / month, the text.
    private static readonly Rectangle RepPrev = new(6, 4, 54, 38), RepNext = new(330, 4, 54, 38), RepDay = new(400, 4, 100, 38),
                                      RepMonth = new(504, 4, 110, 38), RepText = new(0, 46, W, Bottom - 46);
    private static readonly Rectangle PkList = new(0, PkTop, W, Bottom - PkTop);
    private static Rectangle PkFilterBtn(int i) => new(6 + i * 96, 4, 92, 38);
    private static readonly Rectangle PkChip = new(398, 4, 230, 38);
    private static readonly string[] Tabs = { "Mapa", "Pakiety", "Widmo", "Wiadomości", "Raporty" };
    private static readonly string[] FilterNames = { "wszystko", "2 m", "LoRa", "APRS-IS" };

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private static readonly object DrawLock = new();
    private static readonly Color Bg = Color.FromArgb(14, 16, 20), Panel = Color.FromArgb(24, 27, 33), BtnC = Color.FromArgb(44, 48, 56);
    private static readonly Color Gold = Color.FromArgb(255, 205, 80), Ok = Color.FromArgb(90, 210, 110), Bad = Color.FromArgb(235, 80, 70),
                                  Dim = Color.FromArgb(150, 156, 166), Amber = Color.FromArgb(255, 185, 60), TxC = Color.FromArgb(255, 110, 90),
                                  LoraC = Color.FromArgb(120, 220, 200), IsC = Color.FromArgb(140, 160, 185), RxC = Color.FromArgb(225, 228, 232);
    private static readonly Font FBtn = new("Segoe UI", 15, FontStyle.Bold, GraphicsUnit.Pixel),
                                 FBig = new("Segoe UI", 24, FontStyle.Bold, GraphicsUnit.Pixel),
                                 FCall = new("Segoe UI", 20, FontStyle.Bold, GraphicsUnit.Pixel),
                                 FText = new("Segoe UI", 14, FontStyle.Regular, GraphicsUnit.Pixel),
                                 FBold = new("Segoe UI", 14, FontStyle.Bold, GraphicsUnit.Pixel),
                                 FMapBtn = new("Segoe UI", 12, FontStyle.Bold, GraphicsUnit.Pixel),
                                 // Messages and reports ~30 % bigger (13.12, user: "w raporcie i wiadomościach większa czcionka").
                                 FRead = new("Segoe UI", 18, FontStyle.Regular, GraphicsUnit.Pixel),
                                 FReadHead = new("Segoe UI", 19, FontStyle.Bold, GraphicsUnit.Pixel),
                                 FReadTitle = new("Segoe UI", 24, FontStyle.Bold, GraphicsUnit.Pixel),
                                 FReadCall = new("Segoe UI", 17, FontStyle.Bold, GraphicsUnit.Pixel),
                                 FReadSmall = new("Segoe UI", 14, FontStyle.Regular, GraphicsUnit.Pixel),
                                 FReadTiny = new("Segoe UI", 12, FontStyle.Regular, GraphicsUnit.Pixel),
                                 FPacket = new("Consolas", 17, FontStyle.Regular, GraphicsUnit.Pixel),
                                 // The tabs along the bottom (13.12, user: "dolna belka, powiększ czcionkę"; was 14 / 15 bold).
                                 FTab = new("Segoe UI", 19, FontStyle.Regular, GraphicsUnit.Pixel),
                                 FTabOn = new("Segoe UI", 19, FontStyle.Bold, GraphicsUnit.Pixel),
                                 FSmall = new("Segoe UI", 12, FontStyle.Regular, GraphicsUnit.Pixel),
                                 FLabel = new("Segoe UI", 11, FontStyle.Bold, GraphicsUnit.Pixel),
                                 FTiny = new("Segoe UI", 10, FontStyle.Regular, GraphicsUnit.Pixel),
                                 FMono = new("Consolas", 13, FontStyle.Regular, GraphicsUnit.Pixel),
                                 FMonoS = new("Consolas", 12, FontStyle.Regular, GraphicsUnit.Pixel);
    private static readonly StringFormat Center = new() { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
    private static readonly StringFormat CenterOne = new(StringFormatFlags.NoWrap)
        { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter };
    private static readonly StringFormat NoWrap = new(StringFormatFlags.NoWrap) { Trimming = StringTrimming.EllipsisCharacter, LineAlignment = StringAlignment.Center };
    private static readonly StringFormat Wrap = new() { Trimming = StringTrimming.EllipsisWord };
    private static readonly StringFormat Right = new() { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center };

    // What shows: the tab, the map's view and layer, the filters, the station picked.
    private static int _tab, _z = FallZoom, _layerId = -1, _mapFilter, _pkFilter = 1, _pkScroll, _version;
    private static double _lat = FallLat, _lon = FallLon;
    private static bool _viewSet;
    private static string? _sel, _pkCall, _toast;
    private static long _toastUntil;
    // A finger on the map or the list.
    private static int _x0, _y0, _z0, _pkScroll0;
    // The packets sideways too (13.12, user: "pakiety chcę przesuwać w pionie i w poziomie, bo się nie mieszczą"): the
    // time, radio and direction stay, the frame moves; how far it can (the longest frame of the list) and where it was.
    private static int _pkScrollX, _pkMaxX, _scrollX0;
    private static double _wx0, _wy0;
    private static bool _onMap, _dragging;
    // A list dragged: 1 the packets, 2 the conversations, 3 a conversation's messages, 4 a report; its scroll then.
    private static int _drag, _scroll0;
    private static long _convSel = -1, _armedUntil;
    private static int _convScroll, _threadScroll, _repIndex = -1, _repScroll;
    private static bool _repMonth;
    // The column's frames drawn last (a tap on one: its station).
    private static List<(Rectangle R, string Call)> _colRows = new();

    /// <summary>Changes when the picture would (the data, a tile come, a touch, every 15 s for the "min temu").</summary>
    public static string Version
    {
        get
        {
            bool toast = _toast is not null && Environment.TickCount64 < _toastUntil;
            // The waterfall: the map's small one 4 times a second, the Widmo tab's 8 (it comes 19.5 lines a second) - not at
            // all while the panel draws it itself (PanelWf).
            int pw = PanelWf;
            int wf = _tab == 0 ? (pw == 1 ? 0 : AprsAudio.Lines / 4) : _tab == 2 ? (pw == 2 ? 0 : AprsAudio.Lines / 2) : 0;
            return $"{_version}.{AprsData.Version}.{AprsData.JournalNew}.{AprsMap.Version}.{(toast ? 1 : 0)}.{DateTime.UtcNow.Ticks / (15 * TimeSpan.TicksPerSecond)}" +
                   $".{AprsPtt.Version}.{wf}.{(Environment.TickCount64 < _armedUntil ? 1 : 0)}.{AprsBeacon.Ready}";
        }
    }

    /// <summary>What stays dark in the panel's light mode: the map.</summary>
    public static Rectangle[] KeepAreas => _tab == 0 ? (_sel is null ? new[] { MapR, MiniWf } : new[] { MapR }) : _tab == 2 ? new[] { BigWf } : Array.Empty<Rectangle>();

    /// <summary>The screen is shown: its data read on; the first time the station known, the map on it.</summary>
    public static void Want()
    {
        long nowW = Environment.TickCount64;
        if (nowW - _shownAt > 1500) _mapFresh = true;   // the screen shown again
        _shownAt = nowW;
        AprsData.Want();
        AprsAudio.Want();
        AprsPtt.Want();
        if (!_viewSet && MyStation is { } me)
        {
            _viewSet = true;
            _lat = me.Lat; _lon = me.Lon; _z = HomeZoom;
            _version++;
        }
        MarkWhatIsRead();
    }

    // ---- read on the panel = read everywhere (13.12, user: "jak odczytam wiadomości na panelu ws albo w mirrorze ... ma się
    // aktualizować ... na ws panelu, na ws mirrorze i w aprsboxie", "dziennik na pomarańcz"): a conversation with unread
    // messages, or the journal's tab with a report not read yet, on show for 1.5 s - read in APRSBox through its own
    // functions (AprsBeacon). Read there, the panel sees it in APRSBox's data. ----
    private static long _readConv = -1, _readConvSince, _readConvAsked = long.MinValue / 2, _repSince, _repAsked = long.MinValue / 2;
    private static long _readAskedId = -1;
    private const int ReadAfterMs = 400;   // 13.12: was 1.5 s (user: read "po czasie")
    public static readonly Color JournalC = Color.FromArgb(255, 159, 26);   // the journal's new report: orange

    private static void MarkWhatIsRead()
    {
        long now = Environment.TickCount64;
        // Messages: the conversation on show (the newest one unless another was picked).
        var conv = _tab == 3 ? Convs.FirstOrDefault(c => c.Id == _convSel) ?? Convs.FirstOrDefault() : null;
        if (conv is { Unread: > 0 })
        {
            if (conv.Id != _readConv) { _readConv = conv.Id; _readConvSince = now; }
            else if (now - _readConvSince >= ReadAfterMs && (conv.Id != _readAskedId || now - _readConvAsked >= 20_000))
            {
                _readConvAsked = now;   // the same one again in 20 s if APRSBox's data still has it unread
                _readAskedId = conv.Id;
                if (!AprsBeacon.Offline) AprsData.MarkReadLocal(conv.Id);   // read on the panel at once
                AprsBeacon.MarkRead(conv.Id);
            }
        }
        else _readConv = -1;
        // The journal: its tab on show while a report is new.
        if (_tab == 4 && AprsData.JournalNew)
        {
            if (_repSince == 0) _repSince = now;
            else if (now - _repSince >= ReadAfterMs && now - _repAsked >= 20_000 && AprsData.Folder is { } f)
            {
                _repAsked = now;
                var (d, m) = AprsData.JournalNewest;
                AprsBeacon.JournalRead(Path.Combine(f, "config", "desktop.ini"), d, m);
                if (!AprsBeacon.Offline) AprsData.JournalMarked(d, m);
                _version++;
            }
        }
        else _repSince = 0;
    }

    // ================================================================ drawing

    public static void Draw(Graphics g)
    {
        lock (DrawLock)
        {
            g.Clear(Bg);
            switch (_tab)
            {
                case 0: DrawMapTab(g); break;
                case 1: DrawPackets(g); break;
                case 2: DrawSpectrum(g); break;
                case 3: DrawMessages(g); break;
                case 4: DrawReports(g); break;
                default: DrawLater(g); break;
            }
            DrawTabs(g);
            if (_toast is { } t && Environment.TickCount64 < _toastUntil)
            {
                var size = g.MeasureString(t, FBold);
                var r = new Rectangle((W - (int)size.Width) / 2 - 16, 170, (int)size.Width + 32, 40);
                using (var b = new SolidBrush(Color.FromArgb(235, 40, 44, 52))) g.FillRectangle(b, r);
                using (var p = new Pen(Gold)) g.DrawRectangle(p, r);
                g.DrawString(t, FBold, Brushes.White, r, Center);
            }
        }
    }

    private static void DrawTabs(Graphics g)
    {
        using var normal = new SolidBrush(Panel);
        using var active = new SolidBrush(Color.FromArgb(40, 45, 54));
        using var accent = new SolidBrush(Color.FromArgb(80, 170, 255));
        using var dim = new SolidBrush(Dim);
        for (int i = 0; i < Tabs.Length; i++)
        {
            var r = new Rectangle(i * TabW, TabY, i < Tabs.Length - 1 ? TabW - 2 : TabW, Proto.H - TabY);
            PressLight.Fill(g, i == _tab ? active : normal, r);
            if (i == _tab) g.FillRectangle(accent, r.X, r.Y, r.Width, 3);
            string label = i == 3 && Unread > 0 ? $"{Tabs[i]} ({Unread})" : Tabs[i];
            // The journal's report not read yet: its tab lit orange (13.12), as APRSBox lights its journal button.
            bool journal = i == 4 && AprsData.JournalNew;
            if (journal)
            {
                using var jb = new SolidBrush(Color.FromArgb(70, JournalC));
                g.FillRectangle(jb, r);
                using var ja = new SolidBrush(JournalC);
                g.FillRectangle(ja, r.X, r.Y, r.Width, 3);
            }
            using var jt = new SolidBrush(JournalC);
            g.DrawString(label, i == _tab || journal ? FTabOn : FTab,
                         journal ? jt : i == 3 && Unread > 0 ? Brushes.Gold : i == _tab ? Brushes.White : dim, r, Center);
        }
    }

    private static void DrawLater(Graphics g)
    {
        using var dim = new SolidBrush(Dim);
        g.DrawString(Tabs[_tab], FBig, Brushes.White, new Rectangle(0, 150, W, 40), Center);
        g.DrawString("ta zakładka będzie w następnym etapie budowy", FText, dim, new Rectangle(0, 196, W, 26), Center);
    }

    // ---------------------------------------------------------------- the map tab

    private static AprsMap.Layer? CurLayer()
    {
        var layers = MapLayers;
        return layers.FirstOrDefault(l => l.Id == _layerId) ?? layers.FirstOrDefault(l => l.IsDefault) ?? layers.FirstOrDefault();
    }

    private static PointF ToScreen(double lat, double lon, int z, double cwx, double cwy) =>
        new((float)(MapR.X + MapR.Width / 2.0 + AprsMap.WorldX(lon, z) - cwx), (float)(MapR.Y + MapR.Height / 2.0 + AprsMap.WorldY(lat, z) - cwy));

    /// <summary>
    /// The stations of the map's filter as APRSBox's map shows them: heard within its hour ("Historia obiektów"), a
    /// station with a track at the track's newest place (not the own one: that is drawn from the station settings).
    /// </summary>
    private static List<Station> MapStations()
    {
        string key = $"{AprsData.Version}|{_mapFilter}";
        if (key == _msKey) return _msList;
        string own = MyStation?.Call ?? "";
        var cut = DateTime.UtcNow.AddSeconds(-Cfg.ObjectS);
        var list = new List<Station>();
        foreach (var s in Stations)
            if (s.Call != own && (s.Seen == DateTime.MinValue || s.Seen >= cut) && Passes(s, _mapFilter)) list.Add(Shown(s));
        list.Sort((a, b) => a.Heard.CompareTo(b.Heard));   // the newest drawn last, on top
        _msList = list;
        _msKey = key;
        return list;
    }

    private static List<Station> _msList = new();
    private static string _msKey = "";

    /// <summary>Where APRSBox's map puts a station: one with a track at its newest place of the shown sources, heard then.</summary>
    private static Station Shown(Station s)
    {
        if (TrackOf(s.Call) is not { Count: > 0 } pts) return s;
        var last = pts[^1];
        if (last.Lat == s.Lat && last.Lon == s.Lon && last.At == s.Heard) return s;
        var c = s.Copy();
        c.Lat = last.Lat;
        c.Lon = last.Lon;
        c.Heard = last.At;
        return c;
    }

    /// <summary>
    /// A station's track as APRSBox's map draws it: its places of the shown sources, one per place in a row, the last
    /// 60 (null: no track - fewer than 2 places in APRSBox's last 8000 frames).
    /// </summary>
    private static List<TrackPt>? TrackOf(string call)
    {
        if (!TrackPoints.TryGetValue(call, out var raw) || raw.Length < 2) return null;
        var list = new List<TrackPt>();
        foreach (var p in raw)
        {
            if (!IfaceShown(p.Iface)) continue;
            if (list.Count > 0 && Math.Abs(list[^1].Lat - p.Lat) < 1e-6 && Math.Abs(list[^1].Lon - p.Lon) < 1e-6) { list[^1] = p; continue; }
            list.Add(p);
        }
        if (list.Count > 60) list.RemoveRange(0, list.Count - 60);
        return list;
    }

    /// <summary>Frames of an interface the map's filter shows (APRS-IS: also our uplink's, with none).</summary>
    private static bool IfaceShown(int? iface) => _mapFilter switch
    {
        1 => iface == Iface2m,
        2 => iface == IfaceLora,
        3 => iface != Iface2m && iface != IfaceLora,
        _ => true,
    };

    private static bool Passes(Station s, int filter) => filter switch
    {
        1 => s.Rf2mAt is not null,
        2 => s.LoraAt is not null,
        3 => s.IsAt is not null || s.Rf2mAt is null && s.LoraAt is null,
        _ => true,
    };

    private static void DrawMapTab(Graphics g)
    {
        var layer = CurLayer();
        int z = _z;
        double lat = _lat, lon = _lon;
        var stations = MapStations();
        Station? sel = Selected();
        // The tiles and the stations: drawn again only when they change (the waterfall beside redraws the screen
        // 4 times a second - the map's tiles every time would cost the PC for nothing).
        string key = $"{layer?.Id}|{z}|{lat:R}|{lon:R}|{AprsData.Version}|{AprsMap.Version}|{_sel}|{_mapFilter}|{Error}";
        // The map shown anew, moved or zoomed is still noted (MapMoving, MapBurstTiles), but nothing reads it now: a JPEG
        // burst and film while the map moves were tried on 13.12 and taken back at the user's word - the map goes to the
        // panel as lossless tiles, as every panel screen does.
        string view = $"{layer?.Id}|{z}|{lat:R}|{lon:R}|{_pinchScale:R}";
        if (view != _mapViewKey && !_mapFresh && _mapViewKey.Length > 0) Volatile.Write(ref _mapMovedAt, Environment.TickCount64);
        else if (_mapFresh) Volatile.Write(ref _mapBurstAt, Environment.TickCount64);
        _mapViewKey = view;
        _mapFresh = false;
        if (_mapPic is null || key != _mapKey)
        {
            _mapPic ??= new Bitmap(MapR.Width, MapR.Height, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
            using var mg = Graphics.FromImage(_mapPic);
            mg.SmoothingMode = SmoothingMode.AntiAlias;
            mg.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            mg.InterpolationMode = InterpolationMode.HighQualityBicubic;
            DrawMapPicture(mg, layer, z, lat, lon, stations, sel);
            _mapKey = key;
        }
        if (Magnified)
        {
            // Under the panel's lupa (13.12): drawn afresh at twice the size - stations, labels and lines sharp.
            var ms = g.Save();
            g.SetClip(MapR);
            DrawMapPicture(g, layer, z, lat, lon, stations, sel);
            g.Restore(ms);
        }
        else if (_pinchScale == 1) g.DrawImageUnscaled(_mapPic, MapR.X, MapR.Y);
        else
        {
            // Two fingers zooming: the picture of the zoom below stretched about the map's middle (1 to 2 times), the
            // tiles' own zoom when the fingers lift (Gesture).
            var st = g.Save();
            g.SetClip(MapR);
            g.InterpolationMode = InterpolationMode.Bilinear;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            float s = (float)_pinchScale, mx = MapR.X + MapR.Width / 2f, my = MapR.Y + MapR.Height / 2f;
            g.DrawImage(_mapPic, new RectangleF(mx - MapR.Width / 2f * s, my - MapR.Height / 2f * s, MapR.Width * s, MapR.Height * s));
            g.Restore(st);
        }
        DrawMapOverlay(g, layer, z, lat, stations.Count);
        if (sel is not null) DrawCard(g, sel); else DrawColumn(g);
    }

    private static Bitmap? _mapPic;
    /// <summary>The panel's lupa is on this screen (PanelScreens.Render sets it before drawing): the map drawn afresh, not its picture.</summary>
    public static bool Magnified;
    private static string _mapKey = "", _mapViewKey = "";
    private static long _mapBurstAt = long.MinValue / 2, _shownAt = long.MinValue / 2, _mapMovedAt = long.MinValue / 2;

    /// <summary>The map moves (a finger, two fingers, a zoom) or did within 0.6 s. NOT USED NOW (13.12: sending the moving
    /// map as film was tried and taken back; measured then: as JPEG tiles a moving map took the panel's one decoder 40-85 %
    /// of the time and it dropped datagrams).</summary>
    public static bool MapMoving => Environment.TickCount64 - Volatile.Read(ref _mapMovedAt) < 600;
    private static bool _mapFresh = true;   // the map comes on show (the screen or its tab): a burst

    /// <summary>The map's tiles (16 px, panel canvas) while it has just been shown anew, moved or zoomed (0.4 s); empty
    /// otherwise. NOT USED NOW (13.12: the JPEG burst it was for was taken back).</summary>
    public static System.Drawing.Rectangle MapBurstTiles =>
        Environment.TickCount64 - Volatile.Read(ref _mapBurstAt) < 400
            ? new System.Drawing.Rectangle(0, 0, MapR.Right / Proto.TileW, MapR.Bottom / Proto.TileH)   // whole tiles of the map only
            : System.Drawing.Rectangle.Empty;

    private static bool DimmedLayer(string url) =>
        url.Contains("tile.openstreetmap.org", StringComparison.OrdinalIgnoreCase) ||
        url.Contains("opentopomap.org", StringComparison.OrdinalIgnoreCase) ||
        url.Contains("light_all", StringComparison.OrdinalIgnoreCase);

    /// <summary>The tiles and the stations, into the map's picture (MapR is at 0, 0: the same coordinates).</summary>
    private static void DrawMapPicture(Graphics g, AprsMap.Layer? layer, int z, double lat, double lon, List<Station> stations, Station? sel)
    {
        double cwx = AprsMap.WorldX(lon, z), cwy = AprsMap.WorldY(lat, z);
        if (layer is not null)
        {
            AprsMap.Draw(g, MapR, layer, lat, lon, z);
            // The light layers' tiles 15 % darker, only the tiles (13.12, user: "mapę osm, tylko mapę, 10 procent ciemniejszą",
            // then "mapy ściemnij 15 procent osm, opentopo, carto jasna też"): OpenStreetMap, OpenTopoMap, CARTO light.
            if (DimmedLayer(layer.Url))
                using (var shade = new SolidBrush(Color.FromArgb(38, 0, 0, 0))) g.FillRectangle(shade, MapR);
        }
        else
        {
            using var bg = new SolidBrush(Color.FromArgb(32, 35, 40));
            g.FillRectangle(bg, MapR);
            g.DrawString(Error ?? "czekam na dane z APRSBox…", FText, Brushes.LightGray, MapR, Center);
        }

        var state = g.Save();
        g.SetClip(MapR);
        bool labels = z >= 10 || stations.Count(s => MapR.Contains(Point.Round(ToScreen(s.Lat, s.Lon, z, cwx, cwy)))) <= 40;
        DrawTracks(g, z, cwx, cwy);
        DrawPaths(g, z, cwx, cwy);
        if (sel is not null) DrawRfPath(g, z, cwx, cwy, sel);
        var stale = DateTime.UtcNow.AddMinutes(-30);   // APRSBox's map greys a station not heard for 30 min
        foreach (var s in stations)
        {
            var p = ToScreen(s.Lat, s.Lon, z, cwx, cwy);
            if (p.X < MapR.Left - 60 || p.X > MapR.Right + 20 || p.Y < MapR.Top - 20 || p.Y > MapR.Bottom + 20) continue;
            DrawStation(g, s.Table, s.Code, s.Call, p, labels, Color.White, s.Heard < stale);
        }
        if (MyStation is { } me)
            DrawStation(g, me.Table, me.Code, me.Call, ToScreen(me.Lat, me.Lon, z, cwx, cwy), true, Gold, false);
        if (sel is not null)
        {
            var p = ToScreen(sel.Lat, sel.Lon, z, cwx, cwy);
            using var ring = new Pen(Gold, 3);
            g.DrawEllipse(ring, p.X - 17, p.Y - 17, 34, 34);
        }
        g.Restore(state);
    }

    /// <summary>
    /// The tracks as APRSBox's map draws them (map_layers.track_shapes): every station with 2 places or more within its
    /// window ("Historia ruchu"), in the station's own colour, a white edge, a dot on each place but the newest one.
    /// </summary>
    private static void DrawTracks(Graphics g, int z, double cwx, double cwy)
    {
        var cfg = Cfg;
        if (!cfg.Tracks) return;
        var cut = DateTime.UtcNow.AddSeconds(-cfg.TrackS);
        var done = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var halo = new Pen(Color.FromArgb(235, 255, 255, 255), 3f) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round };
        using var dotEdge = new Pen(Color.FromArgb(235, 255, 255, 255), 2f);
        foreach (var s in Stations)
        {
            if (!done.Add(s.Call) || TrackOf(s.Call) is not { } pts) continue;
            var p = pts.Where(t => t.At >= cut).Select(t => ToScreen(t.Lat, t.Lon, z, cwx, cwy)).ToArray();
            if (p.Length < 2) continue;
            float x0 = p.Min(q => q.X), x1 = p.Max(q => q.X), y0 = p.Min(q => q.Y), y1 = p.Max(q => q.Y);
            if (x1 < MapR.Left - 20 || x0 > MapR.Right + 20 || y1 < MapR.Top - 20 || y0 > MapR.Bottom + 20) continue;
            var col = CallColor(s.Call);
            using var pen = new Pen(Color.FromArgb(245, col), 1.75f) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round };
            using var dot = new SolidBrush(col);
            g.DrawLines(halo, p);
            g.DrawLines(pen, p);
            for (int k = 0; k < p.Length - 1; k++)
            {
                g.FillEllipse(dot, p[k].X - 4, p[k].Y - 4, 8, 8);
                g.DrawEllipse(dotEdge, p[k].X - 4, p[k].Y - 4, 8, 8);
            }
        }
    }

    /// <summary>
    /// The RF paths as APRSBox's map draws them (map_layers.path_shapes): the hops of the frames of its window - green the
    /// last hop to our station, amber a hop to a digi, teal a station heard by an iGate (APRS-IS); dashed over an unknown digi.
    /// </summary>
    private static void DrawPaths(Graphics g, int z, double cwx, double cwy)
    {
        var cfg = Cfg;
        if (!cfg.Paths) return;
        foreach (var sg in AprsData.Segments(IfaceShown, cfg.PathsRf, cfg.PathsIs))
        {
            var a = ToScreen(sg.PA.Lat, sg.PA.Lon, z, cwx, cwy);
            var b = ToScreen(sg.PB.Lat, sg.PB.Lon, z, cwx, cwy);
            if (Math.Max(a.X, b.X) < MapR.Left || Math.Min(a.X, b.X) > MapR.Right || Math.Max(a.Y, b.Y) < MapR.Top || Math.Min(a.Y, b.Y) > MapR.Bottom) continue;
            float w = sg.Kind == AprsData.KindDirect ? 2.2f : 1.8f;
            // See-through (13.12, user: "linie ścieżek mają duże wypełnienie daj przezroczystość, 70%", then "dodaj 30
            // procent koloru", "jeszcze 20% jaśniejsze", "-10% przezroczystości"): APRSBox's 0.92 / 0.30 (line / white
            // edge), here 0.90 / 0.30.
            using var halo = new Pen(Color.FromArgb(77, 255, 255, 255), w + 2.2f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            using var pen = new Pen(Color.FromArgb(230, PathColor(sg.Kind)), w) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            if (sg.Uncertain) pen.DashPattern = new[] { 4f, 3f };
            g.DrawLine(halo, a, b);
            g.DrawLine(pen, a, b);
        }
    }

    private static readonly Color PathDirect = Color.FromArgb(0x8b, 0xcf, 0x9b), PathDigi = Color.FromArgb(0xd9, 0xb5, 0x65), PathIs = Color.FromArgb(0x53, 0xb9, 0xc8);
    private static Color PathColor(int kind) => kind == AprsData.KindDirect ? PathDirect : kind == AprsData.KindDigi ? PathDigi : PathIs;

    /// <summary>
    /// How the picked station reached us on RF, in the RF paths' colours (APRSBox: the last hop, to our station, green;
    /// a hop to a digi amber; dashed over a digi of unknown place), wider, with a shadow: above the other lines.
    /// </summary>
    private static void DrawRfPath(Graphics g, int z, double cwx, double cwy, Station s)
    {
        if (MyStation is not { } me || s.Key == "#own" || s.Rf2mAt is null && s.LoraAt is null) return;
        var pos = KnownPositions();
        string own = StripZero(me.Call), station = StripZero(s.Call);
        var hops = s.RfDirect ? new List<string?>() : Hops(PathOf("X>Y," + s.RfPath + ":"), station);
        if (hops.Count > 0 && hops[^1] == own) hops.RemoveAt(hops.Count - 1);
        if (!s.RfDirect && hops.Count == 0) hops.Add(null);   // through a digi, which one not known
        var start = s.RfLat != 0 || s.RfLon != 0 ? (s.RfLat, s.RfLon) : (s.Lat, s.Lon);
        var nodes = new List<(PointF P, bool GapBefore, bool Own)> { (ToScreen(start.Item1, start.Item2, z, cwx, cwy), false, false) };
        bool gap = false;
        foreach (var h in hops)
        {
            if (h is null || !pos.TryGetValue(h, out var hp)) { gap = true; continue; }
            nodes.Add((ToScreen(hp.Lat, hp.Lon, z, cwx, cwy), gap, false));
            gap = false;
        }
        nodes.Add((ToScreen(me.Lat, me.Lon, z, cwx, cwy), gap, true));
        // No black shadow, as see-through as the other RF path lines (13.12, user: "usuń czarne obwódki i daj
        // przezroczystość jak innych linii pakietów").
        for (int k = 1; k < nodes.Count; k++)
        {
            var (a, b) = (nodes[k - 1].P, nodes[k].P);
            if (a == b) continue;
            using var pen = new Pen(Color.FromArgb(230, nodes[k].Own ? PathDirect : PathDigi), 3.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            if (nodes[k].GapBefore) pen.DashPattern = new[] { 4f, 3f };
            g.DrawLine(pen, a, b);
        }
    }

    /// <summary>A station's colour on APRSBox's map (geo.callsign_color_hsl, its web map's colorForCallsign): FNV-1a of the call -> a bright HSL.</summary>
    private static Color CallColor(string call)
    {
        if (_callColors.TryGetValue(call, out var known)) return known;
        (int H, int S, int L)[] palette =
        {
            (302, 100, 56), (188, 100, 51), (272, 94, 63), (334, 100, 60), (203, 100, 55), (287, 90, 68),
            (352, 100, 63), (170, 100, 46), (248, 100, 67), (318, 100, 54), (194, 100, 47), (283, 100, 50),
        };
        (int H, int S, int L)[] variants = { (0, 0, 0), (6, -5, 7), (-7, 5, -6) };
        uint h = 2166136261;
        foreach (char ch in call.Trim().ToUpperInvariant()) { h ^= ch; h *= 16777619; }
        var b = palette[h % (uint)palette.Length];
        var v = variants[(h >> 8) % (uint)variants.Length];
        int hue = (int)((b.H + v.H + (int)((h >> 16) % 5) - 2 + 360) % 360);
        double sat = Math.Clamp(b.S + v.S, 86, 100) / 100.0, light = Math.Clamp(b.L + v.L, 44, 72) / 100.0;
        // HSL -> RGB (as QColor.fromHslF).
        double c = (1 - Math.Abs(2 * light - 1)) * sat, hp = hue / 60.0, x = c * (1 - Math.Abs(hp % 2 - 1)), m = light - c / 2;
        var (r, gr, bl) = hp switch { < 1 => (c, x, 0.0), < 2 => (x, c, 0.0), < 3 => (0.0, c, x), < 4 => (0.0, x, c), < 5 => (x, 0.0, c), _ => (c, 0.0, x) };
        var col = Color.FromArgb((int)Math.Round((r + m) * 255), (int)Math.Round((gr + m) * 255), (int)Math.Round((bl + m) * 255));
        if (_callColors.Count > 4000) _callColors.Clear();
        _callColors[call] = col;
        return col;
    }

    private static readonly Dictionary<string, Color> _callColors = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>What lies on the map: its buttons, the scale, the attribution, an error.</summary>
    private static void DrawMapOverlay(Graphics g, AprsMap.Layer? layer, int z, double lat, int count)
    {
        DrawMapButtons(g, layer, z);
        // A scale and what the map shows, bottom left; the tiles' attribution bottom right.
        double mpp = 156543.03392 * Math.Cos(lat * Math.PI / 180) / (1 << z);
        double maxM = mpp * 110, nice = Math.Pow(10, Math.Floor(Math.Log10(maxM)));
        nice = maxM >= 5 * nice ? 5 * nice : maxM >= 2 * nice ? 2 * nice : nice;
        int px = (int)Math.Round(nice / mpp), sy = MapR.Bottom - 12;
        using (var shade = new SolidBrush(Color.FromArgb(170, 14, 16, 20)))
        {
            g.FillRectangle(shade, 4, sy - 32, Math.Max(px, 104) + 14, 40);
            g.DrawString($"{count} stacji · zoom {z}", FSmall, Brushes.White, 10, sy - 30);
            using var pen = new Pen(Color.White, 2);
            g.DrawLine(pen, 10, sy, 10 + px, sy);
            g.DrawLine(pen, 10, sy - 5, 10, sy);
            g.DrawLine(pen, 10 + px, sy - 5, 10 + px, sy);
            g.DrawString(nice >= 1000 ? $"{nice / 1000:0.#} km".Replace('.', ',') : $"{nice:0} m", FTiny, Brushes.White, 14 + px, sy - 12);
            if (layer?.Attribution is { Length: > 0 } attr)
            {
                var sz = g.MeasureString(attr, FTiny);
                var ar = new RectangleF(MapR.Right - sz.Width - 8, MapR.Bottom - sz.Height - 4, sz.Width + 6, sz.Height + 2);
                g.FillRectangle(shade, ar);
                g.DrawString(attr, FTiny, Brushes.LightGray, ar.X + 3, ar.Y + 1);
            }
        }
        if (Error is { } err && layer is not null)
        {
            using var b = new SolidBrush(Color.FromArgb(220, 120, 30, 30));
            var r = new Rectangle(MapR.X + 40, MapR.Bottom - 84, MapR.Width - 80, 30);
            g.FillRectangle(b, r);
            g.DrawString(err, FSmall, Brushes.White, r, Center);
        }
    }

    private static void DrawStation(Graphics g, char table, char code, string call, PointF p, bool label, Color text, bool old)
    {
        int x = (int)Math.Round(p.X), y = (int)Math.Round(p.Y);
        if (!AprsMap.Symbol(g, table, code, x, y, 22))
        {
            using var b = new SolidBrush(Color.FromArgb(230, 60, 60));
            g.FillEllipse(b, x - 6, y - 6, 12, 12);
            g.DrawEllipse(Pens.White, x - 6, y - 6, 12, 12);
        }
        if (!label) return;
        var sz = g.MeasureString(call, FLabel);
        var r = new RectangleF(x + 12, y - sz.Height / 2, sz.Width, sz.Height);
        using (var bg = new SolidBrush(Color.FromArgb(old ? 120 : 175, 10, 12, 16))) g.FillRectangle(bg, r);
        using var tb = new SolidBrush(old ? Color.FromArgb(170, 175, 185) : text);
        g.DrawString(call, FLabel, tb, r.X, r.Y);
    }

    private static void DrawMapButtons(Graphics g, AprsMap.Layer? layer, int z)
    {
        using var b = new SolidBrush(Color.FromArgb(225, 30, 34, 40));
        using var edge = new Pen(Color.FromArgb(120, 200, 205, 215));
        foreach (var r in new[] { BtnHome, BtnLayer, BtnFilter })
        {
            PressLight.Fill(g, b, r);
            g.DrawRectangle(edge, r.X, r.Y, r.Width - 1, r.Height - 1);
        }
        // The default view: a GPS crosshair, as on the bar.
        int cx = BtnHome.X + BtnHome.Width / 2, cy = BtnHome.Y + BtnHome.Height / 2;
        using (var pen = new Pen(Color.White, 2))
        {
            g.DrawEllipse(pen, cx - 6, cy - 6, 12, 12);
            g.DrawLine(pen, cx, cy - 10, cx, cy - 7); g.DrawLine(pen, cx, cy + 7, cx, cy + 10);
            g.DrawLine(pen, cx - 10, cy, cx - 7, cy); g.DrawLine(pen, cx + 7, cy, cx + 10, cy);
        }
        g.FillEllipse(Brushes.White, cx - 2, cy - 2, 5, 5);
        g.DrawString(layer?.Short ?? "mapa", FMapBtn, Brushes.White, BtnLayer, CenterOne);
        g.DrawString(FilterNames[_mapFilter], FMapBtn, Brushes.White, BtnFilter, CenterOne);
    }

    // ---------------------------------------------------------------- the column beside the map

    private static void DrawColumn(Graphics g)
    {
        using (var bg = new SolidBrush(Panel)) g.FillRectangle(bg, ColR);
        int y = 6;
        // The links: Direwolf (2 m), LoRa, APRS-IS.
        var (d2m, lora, isUp) = Links;
        int x = ColX + 6;
        foreach (var (name, up) in new[] { ("Direwolf", d2m), ("LoRa", lora), ("APRS-IS", isUp) })
        {
            using (var dot = new SolidBrush(up is null ? Dim : up.Value ? Ok : Bad)) g.FillEllipse(dot, x, y + 4, 10, 10);
            g.DrawString(name, FSmall, Brushes.White, x + 12, y);
            x += 14 + (int)g.MeasureString(name, FSmall).Width + 6;
        }
        // Direwolf's PTT (listening / transmitting) and the radio's audio.
        DrawLamp(g, LampRx, "nasłuch", AprsPtt.Now == AprsPtt.State.Rx, Ok, FSmall);
        DrawLamp(g, LampTx, "nadawanie", AprsPtt.Now == AprsPtt.State.Tx, Bad, FSmall);
        if (PanelWf == 1) g.FillRectangle(Brushes.Black, MiniWf); else AprsAudio.Draw(g, MiniWf, false);
        DrawMarkers(g, MiniWf, false);
        if (AprsAudio.Status is { } ast) g.DrawString(ast, FTiny, Brushes.LightGray, new RectangleF(MiniWf.X, MiniWf.Y, MiniWf.Width, MiniWf.Height), Center);
        y = MiniWf.Bottom + 4;
        Sep(g, ref y);

        // The own beacon's echo: who repeated it.
        string echo;
        Color ec;
        if (LastEcho is not { } e) { echo = "beacon: brak w ostatniej 1,5 h"; ec = Dim; }
        else if (e.Via is { } via) { echo = $"beacon {Hm(e.BeaconAt)}, echo: {via}"; ec = Ok; }
        else if (e.Waiting) { echo = $"beacon {Hm(e.BeaconAt)} – czekam na echo"; ec = Dim; }
        else { echo = $"beacon {Hm(e.BeaconAt)} – bez echa"; ec = Amber; }
        using (var eb = new SolidBrush(ec)) g.DrawString(echo, FSmall, eb, new RectangleF(ColX + 6, y, ColW - 10, 18), NoWrap);
        y += 20;
        // The counters.
        var st = Stats;
        g.DrawString($"stacje RF: {st.H1} w 1 h · {st.H24} w 24 h", FSmall, Brushes.White, new RectangleF(ColX + 6, y, ColW - 10, 18), NoWrap);
        y += 18;
        g.DrawString($"ramek RF/h: {st.FramesH} · digi {(DigiFrom is { } df ? "od " + Hm(df) : "dziś")}: {st.DigiToday}", FSmall, Brushes.White, new RectangleF(ColX + 6, y, ColW - 10, 18), NoWrap);
        y += 22;
        Sep(g, ref y);

        // The latest frames (of the map's filter; "wszystko": RF), the newest on top; a tap: the station.
        using var dim = new SolidBrush(Dim);
        g.DrawString("ostatnie pakiety", FSmall, dim, ColX + 6, y);
        y += 18;
        var rows = new List<(Rectangle, string)>();
        var frames = Frames;
        string own = MyStation?.Call ?? "";
        const int rowH = 16;   // 13.12: rows more above the beacon button (was 18, 17)
        using var colBg = new SolidBrush(Panel);
        for (int i = frames.Length - 1; i >= 0 && y + rowH <= BeaconBtn.Y; i--)
        {
            var f = frames[i];
            if (!FramePasses(f, _mapFilter == 0 ? -1 : _mapFilter, null)) continue;
            var r = new Rectangle(ColX, y, ColW, rowH);
            PressLight.Fill(g, colBg, r);   // a tap opens its station: lit while held
            using (var fb = new SolidBrush(FrameColor(f, own))) g.DrawString($"{Hm(f.At)} {f.From} {InfoOf(f.Line)}", FMonoS, fb, new RectangleF(ColX + 4, y, ColW - 6, rowH), NoWrap);
            rows.Add((r, f.From));
            y += rowH;
        }
        if (rows.Count == 0) g.DrawString("—", FSmall, dim, ColX + 6, y);
        _colRows = rows;
        DrawBeaconButton(g);
    }

    /// <summary>"Beacon teraz": a first tap asks (red, 5 s), a second one queues it in APRSBox; then 10 s of rest.</summary>
    private static void DrawBeaconButton(Graphics g)
    {
        bool armed = Environment.TickCount64 < _armedUntil, ready = AprsBeacon.Ready;
        // Dark grey with a lighter edge, to be seen on the column (13.12, user: "zrób ciemnoszary, bo go nie widać").
        using var b = new SolidBrush(armed ? Color.FromArgb(150, 32, 32) : Color.FromArgb(70, 75, 85));
        PressLight.Fill(g, b, BeaconBtn, ready);
        using (var edge = new Pen(Color.FromArgb(120, 127, 140)))
            g.DrawRectangle(edge, BeaconBtn.X, BeaconBtn.Y, BeaconBtn.Width - 1, BeaconBtn.Height - 1);
        g.DrawString(armed ? "Nadać? Stuknij!" : ready ? "Beacon teraz" : "beacon – chwila…", armed ? FMapBtn : FBold,
                     ready ? Brushes.White : Brushes.Gray, BeaconBtn, CenterOne);
    }

    private static void TapBeacon()
    {
        long now = Environment.TickCount64;
        if (!AprsBeacon.Ready) return;
        if (now >= _armedUntil) { _armedUntil = now + 5000; _version++; return; }
        _armedUntil = 0;
        AprsBeacon.Send((ok, text) => Toast(text));
        _version++;
    }

    /// <summary>A lamp: lit in its colour, else dark; grey both when the PTT is not known.</summary>
    private static void DrawLamp(Graphics g, Rectangle r, string label, bool on, Color c, Font f)
    {
        bool known = AprsPtt.Now != AprsPtt.State.Unknown;
        using (var bg = new SolidBrush(on ? Color.FromArgb(c.R / 3, c.G / 3, c.B / 3) : Color.FromArgb(32, 36, 42))) g.FillRectangle(bg, r);
        int d = r.Height - 12;
        using (var dot = new SolidBrush(on ? c : known ? Color.FromArgb(c.R / 4 + 30, c.G / 4 + 30, c.B / 4 + 30) : Color.FromArgb(70, 74, 80)))
            g.FillEllipse(dot, r.X + 6, r.Y + 6, d, d);
        using var tb = new SolidBrush(on ? Color.White : Dim);
        g.DrawString(label, f, tb, new RectangleF(r.X + d + 10, r.Y, r.Width - d - 12, r.Height), NoWrap);
    }

    /// <summary>The AFSK tones on a waterfall: 1200 and 2200 Hz, a bracket just above it (the panel may draw the waterfall itself).</summary>
    private static void DrawMarkers(Graphics g, Rectangle wf, bool big)
    {
        float x1 = wf.X + 1200f * wf.Width / AprsAudio.MaxHz, x2 = wf.X + 2200f * wf.Width / AprsAudio.MaxHz;
        using var pen = new Pen(Color.FromArgb(230, 255, 70, 70), 2);
        int y = big ? wf.Y - 4 : wf.Y - 3;
        g.DrawLine(pen, x1, y, x2, y);
        g.DrawLine(pen, x1, y - (big ? 5 : 3), x1, y + 2);
        g.DrawLine(pen, x2, y - (big ? 5 : 3), x2, y + 2);
    }

    // ---- the waterfalls the panel draws itself (13.12, user: "wodospad audio przycina, mógłby chodzić płynnie"): the panel
    // scrolls them, one row of codes a line from DeviceSession; this server's picture is black there and does not change
    // with the lines (a whole waterfall 8 times a second over Wi-Fi was more than the link carries). ----

    /// <summary>The waterfall the panel draws now (DeviceSession sets it before each picture): 0 none (drawn here), 1 the map
    /// column's small one, 2 the Widmo tab's.</summary>
    public static int PanelWf { get => Volatile.Read(ref _panelWf); set => Volatile.Write(ref _panelWf, value); }
    private static int _panelWf;

    /// <summary>The waterfall on show that a panel could draw (0 none: another tab, a station's card, the audio not running).</summary>
    public static int WantPanelWf => AprsAudio.Status is not null ? 0 : _tab == 0 && _sel is null ? 1 : _tab == 2 ? 2 : 0;

    /// <summary>Waterfall k's rectangle (1 small, 2 big).</summary>
    public static Rectangle PanelWfRect(int k) => k == 2 ? BigWf : MiniWf;

    /// <summary>The panel in a browser (PanelWeb): the waterfall the panel draws, drawn into its picture; its rectangle.</summary>
    public static Rectangle[] DrawPanelParts(Graphics g)
    {
        int k = PanelWf;
        if (k == 0) return Array.Empty<Rectangle>();
        AprsAudio.Draw(g, PanelWfRect(k), k == 2);
        return new[] { PanelWfRect(k) };
    }

    // ---------------------------------------------------------------- the spectrum tab

    private static void DrawSpectrum(Graphics g)
    {
        DrawLamp(g, BigRx, "NASŁUCH", AprsPtt.Now == AprsPtt.State.Rx, Ok, FCall);
        DrawLamp(g, BigTx, "NADAWANIE", AprsPtt.Now == AprsPtt.State.Tx, Bad, FCall);
        using var dim = new SolidBrush(Dim);
        string ptt = AprsPtt.Now == AprsPtt.State.Unknown ? (AprsPtt.Info.Length > 0 ? AprsPtt.Info : "PTT: szukam…") : "PTT: " + AprsPtt.Info;
        g.DrawString(ptt, FSmall, AprsPtt.Now == AprsPtt.State.Unknown ? Brushes.Orange : dim, new RectangleF(448, 8, W - 454, 20), NoWrap);
        string audio = AprsAudio.Status ?? "wejście: " + AprsAudio.Device;
        g.DrawString(audio, FSmall, AprsAudio.Status is null ? dim : Brushes.Orange, new RectangleF(448, 30, W - 454, 20), NoWrap);

        // The scale: 0-3000 Hz, a label every 500.
        using (var tick = new Pen(Color.FromArgb(120, 126, 136)))
            for (int f = 0; f <= AprsAudio.MaxHz; f += 100)
            {
                float x = Math.Min(BigWf.Right - 1, BigWf.X + f * (float)BigWf.Width / AprsAudio.MaxHz);
                bool major = f % 500 == 0;
                g.DrawLine(tick, x, BigWf.Y - (major ? 7 : 3), x, BigWf.Y - 1);
                if (major)
                {
                    string s = f.ToString(Inv);
                    var sz = g.MeasureString(s, FTiny);
                    float tx = Math.Clamp(x - sz.Width / 2, 0, W - sz.Width);
                    g.DrawString(s, FTiny, dim, tx, ScaleY);
                }
            }
        if (PanelWf == 2) g.FillRectangle(Brushes.Black, BigWf); else AprsAudio.Draw(g, BigWf, true);
        DrawMarkers(g, BigWf, true);
        if (AprsAudio.Status is { } st)
        {
            using var b = new SolidBrush(Color.FromArgb(220, 30, 34, 40));
            var r = new Rectangle(BigWf.X + 200, BigWf.Y + 130, BigWf.Width - 400, 50);
            g.FillRectangle(b, r);
            g.DrawString(st, FText, Brushes.White, r, Center);
        }
    }

    private static void Sep(Graphics g, ref int y)
    {
        using var p = new Pen(Color.FromArgb(55, 60, 70));
        g.DrawLine(p, ColX + 4, y, ColX + ColW - 4, y);
        y += 6;
    }

    // ---------------------------------------------------------------- the station's card

    private static Station? Selected()
    {
        if (_sel is null) return null;
        if (_sel == "#own") return OwnStation();
        foreach (var s in Stations) if (s.Key == _sel) return Shown(s);
        return null;
    }

    /// <summary>The own station: as APRSBox's map has it, else from the station settings.</summary>
    private static Station? OwnStation()
    {
        if (MyStation is not { } me) return null;
        var s = Stations.FirstOrDefault(s => s.Call == me.Call);
        return new Station
        {
            Key = "#own", Call = me.Call, Lat = me.Lat, Lon = me.Lon, Table = me.Table, Code = me.Code,
            Comment = s?.Comment ?? "", Path = s?.Path ?? "", Heard = s?.Heard ?? DateTime.MinValue, IsAt = s?.IsAt,
            Rf2mAt = s?.Rf2mAt, LoraAt = s?.LoraAt, RfPath = s?.RfPath ?? "", RfDirect = s?.RfDirect ?? false, Device = s?.Device ?? "",
        };
    }

    private static void DrawCard(Graphics g, Station s)
    {
        using (var bg = new SolidBrush(Panel)) g.FillRectangle(bg, ColR);
        using var dim = new SolidBrush(Dim);
        bool own = s.Key == "#own";
        if (!AprsMap.Symbol(g, s.Table, s.Code, ColX + 20, 22, 28)) g.FillEllipse(Brushes.IndianRed, ColX + 10, 12, 20, 20);
        using (var cb = new SolidBrush(own ? Gold : Color.White))
            g.DrawString(s.Call, FCall, cb, new RectangleF(ColX + 40, 6, ColW - 44, 32), NoWrap);
        int y = 40, limit = CardCenter.Y - 4;
        string kind = own ? "twoja stacja" : s.Object ? "obiekt" + (s.Raw.IndexOf('>') is > 0 and var gt ? " od " + s.Raw[..gt] : "") : "";
        if (s.Device.Length > 0) kind += (kind.Length > 0 ? " · " : "") + s.Device;
        if (kind.Length > 0) Line(g, kind, FSmall, dim, ref y, limit, 1);

        // When it was heard, and how.
        if (s.Rf2mAt is { } a) Line(g, $"2 m: {Hm(a)}, {Ago(a)}", FText, Brushes.White, ref y, limit, 1);
        if (s.LoraAt is { } b) Line(g, $"LoRa: {Hm(b)}, {Ago(b)}", FText, Brushes.White, ref y, limit, 1);
        if (s.IsAt is { } c) Line(g, $"APRS-IS: {Hm(c)}, {Ago(c)}", FText, Brushes.White, ref y, limit, 1);
        if (own)
        {
            // The own station: what its last beacon did on 2 m.
            if (LastEcho is { } e)
            {
                using var eb = new SolidBrush(e.Via is not null ? Ok : e.Waiting ? Dim : Amber);
                Line(g, $"beacon {Hm(e.BeaconAt)}: " + (e.Via is { } ev ? "powtórzył " + ev : e.Waiting ? "czekam na echo" : "bez echa"), FBold, eb, ref y, limit, 2);
            }
        }
        else if (s.Rf2mAt is not null || s.LoraAt is not null)
        {
            var digis = Digis(s.RfPath);
            string route = s.RfDirect ? "słyszana bezpośrednio" : digis.Count > 0 ? "przez " + string.Join(" → ", digis) : "przez digi";
            using var rb = new SolidBrush(s.RfDirect ? Ok : Amber);
            Line(g, route, FBold, rb, ref y, limit, 1);
            if (s.RfPath.Length > 0) Line(g, s.RfPath, FSmall, dim, ref y, limit, 2);
        }
        else Line(g, "tylko przez APRS-IS", FBold, dim, ref y, limit, 1);

        // Where: distance and bearing from the own station.
        if (!own && MyStation is { } me)
        {
            var (km, brg) = DistBearing(me.Lat, me.Lon, s.Lat, s.Lon);
            Line(g, $"{(km < 10 ? N1(km) : km.ToString("0", Inv))} km, {brg:0}° {Compass(brg)}", FText, Brushes.White, ref y, limit, 1);
        }
        // Moving, height.
        var move = new List<string>();
        if (s.SpeedKmh is double v && v > 0) move.Add($"{v:0} km/h");
        if (s.Course is double co && s.SpeedKmh > 0) move.Add($"kurs {co:0}°");
        if (s.AltM is double alt) move.Add($"{alt:0} m n.p.m.");
        if (move.Count > 0) Line(g, string.Join(", ", move), FText, Brushes.White, ref y, limit, 2);
        // Weather.
        if (s.Wx)
        {
            var wx = new List<string>();
            if (s.TempC is double t) wx.Add(N1(t) + " °C");
            if (s.Hum is double h) wx.Add($"{h:0} %");
            if (s.PressHpa is double pr) wx.Add($"{pr:0} hPa");
            if (wx.Count > 0) Line(g, string.Join(" · ", wx), FBold, Brushes.LightSkyBlue, ref y, limit, 1);
            if (s.WindKmh is double wk)
                Line(g, $"wiatr {wk:0} km/h{(s.WindDir is double wd ? $" z {wd:0}° {Compass(wd)}" : "")}{(s.GustKmh is double gk ? $", porywy {gk:0}" : "")}",
                     FText, Brushes.LightSkyBlue, ref y, limit, 1);
            if (s.Rain1hMm is double r1 && (r1 > 0 || s.Rain24hMm > 0))
                Line(g, $"deszcz 1 h {N1(r1)} mm{(s.Rain24hMm is double r24 ? $", 24 h {N1(r24)} mm" : "")}", FText, Brushes.LightSkyBlue, ref y, limit, 1);
        }
        if (s.QsyMhz is double q) Line(g, $"QSY {q.ToString("0.000", Inv).Replace('.', ',')} MHz", FText, Brushes.White, ref y, limit, 1);
        if (s.Comment.Length > 0) Line(g, s.Comment, FText, Brushes.Gainsboro, ref y, limit, 4);
        if (s.Status.Length > 0) Line(g, s.Status, FSmall, dim, ref y, limit, 2);
        int n = Frames.Count(f => f.From == s.Call && f.Iface is int i && (i == Iface2m || i == IfaceLora));
        if (n > 0) Line(g, $"na RF w 1,5 h: {n} {(n == 1 ? "ramka" : n % 10 is >= 2 and <= 4 && n % 100 is < 12 or > 14 ? "ramki" : "ramek")}", FSmall, dim, ref y, limit, 1);

        using var btn = new SolidBrush(BtnC);
        PressLight.Fill(g, btn, CardCenter);
        PressLight.Fill(g, btn, CardPk);
        PressLight.Fill(g, btn, CardClose);
        g.DrawString("Środek", FBtn, Brushes.White, CardCenter, Center);
        g.DrawString("Pakiety", FBtn, Brushes.White, CardPk, Center);
        g.DrawString("✕", FBtn, Brushes.White, CardClose, Center);
    }

    /// <summary>A line (or a few, wrapped) of the card at y, moving y on; nothing past limit.</summary>
    private static void Line(Graphics g, string text, Font f, Brush b, ref int y, int limit, int maxLines)
    {
        if (y >= limit) return;
        int w = ColW - 12, lineH = (int)Math.Ceiling(f.GetHeight(g));
        var size = g.MeasureString(text, f, w);
        int h = Math.Min((int)Math.Ceiling(size.Height), lineH * maxLines);
        h = Math.Min(h, limit - y);
        if (h < lineH) return;
        h = h / lineH * lineH;
        g.DrawString(text, f, b, new RectangleF(ColX + 6, y, w, h), maxLines == 1 ? NoWrap : Wrap);
        y += h + 2;
    }

    // ---------------------------------------------------------------- the messages tab (read only)

    private static void DrawMessages(Graphics g)
    {
        var convs = Convs;
        using var panel = new SolidBrush(Panel);
        using var selB = new SolidBrush(Color.FromArgb(38, 54, 76));
        using var dim = new SolidBrush(Dim);
        g.FillRectangle(panel, ConvList);
        long sel = convs.Any(c => c.Id == _convSel) ? _convSel : convs.FirstOrDefault()?.Id ?? -1;
        _convSel = sel;
        WantThread(sel);
        _convScroll = Math.Clamp(_convScroll, 0, Math.Max(0, convs.Length * ConvRowH - ConvList.Height));
        var state = g.Save();
        g.SetClip(ConvList);
        using var badge = new SolidBrush(Color.FromArgb(0, 120, 200));
        for (int i = _convScroll / ConvRowH; i < convs.Length; i++)
        {
            int y = ConvList.Y + i * ConvRowH - _convScroll;
            if (y >= ConvList.Bottom) break;
            var c = convs[i];
            var r = new Rectangle(0, y, ConvW, ConvRowH - 2);
            PressLight.Fill(g, c.Id == sel ? selB : panel, r);
            g.DrawString(c.Call, FReadCall, c.Group ? Brushes.LightSkyBlue : Brushes.White, 8, y + 5);
            if (c.Group) g.DrawString("grupa", FReadTiny, dim, 12 + g.MeasureString(c.Call, FReadCall).Width, y + 9);
            g.DrawString(When(c.Last), FReadSmall, dim, new RectangleF(ConvW - 120, y + 5, 112, 22), Right);
            g.DrawString((c.LastRx ? "" : "› ") + c.LastText, FReadSmall, dim, new RectangleF(8, y + 32, ConvW - (c.Unread > 0 ? 50 : 14), 22), NoWrap);
            if (c.Unread > 0)
            {
                var br = new Rectangle(ConvW - 42, y + 32, 34, 22);
                g.FillEllipse(badge, br);
                g.DrawString(c.Unread > 99 ? "99+" : c.Unread.ToString(Inv), FReadTiny, Brushes.White, br, Center);
            }
        }
        if (convs.Length == 0) g.DrawString(Error ?? "brak wiadomości", FText, dim, ConvList, Center);
        g.Restore(state);
        ScrollBar(g, ConvList, convs.Length * ConvRowH, _convScroll, false);
        DrawThread(g, convs.FirstOrDefault(c => c.Id == sel));
    }

    private static void DrawThread(Graphics g, Conv? conv)
    {
        using var dim = new SolidBrush(Dim);
        if (conv is null) return;
        g.DrawString(conv.Call, FCall, conv.Group ? Brushes.LightSkyBlue : Brushes.White, ThreadX + 6, 6);
        g.DrawString($"{(conv.Group ? "grupa" : "rozmowa")} · {conv.Count} wiad. · tylko podgląd", FReadSmall, dim,
                     new RectangleF(ThreadX + 10 + g.MeasureString(conv.Call, FCall).Width, 8, W - ThreadX - 14 - g.MeasureString(conv.Call, FCall).Width, 24), NoWrap);
        var msgs = ThreadId == conv.Id ? ThreadMsgs : Array.Empty<Msg>();
        if (ThreadId != conv.Id) { g.DrawString("wczytuję…", FText, dim, ThreadBody, Center); return; }
        const int maxW = 390, gap = 6;
        var items = new List<(Msg M, string Meta, SizeF Text, int H, int Bw)>();
        int total = 0;
        foreach (var m in msgs)
        {
            string meta = m.Rx
                ? $"{When(m.At)}  {m.From}{(conv.Group ? " → " + m.To : "")}"
                : $"{When(m.At)}  " + m.Status switch { "acked" => "✓ potwierdzona", "failed" => "✗ nie doszła", "sent" => "wysłana", "queued" => "w kolejce", _ => m.Status };
            var ts = g.MeasureString(m.Text, FRead, maxW - 16);
            var ms = g.MeasureString(meta, FReadTiny);
            int h = (int)Math.Ceiling(ts.Height) + 27, bw = (int)Math.Ceiling(Math.Max(ts.Width, ms.Width)) + 18;
            items.Add((m, meta, ts, h, Math.Min(maxW, bw)));
            total += h + gap;
        }
        int max = Math.Max(0, total - ThreadBody.Height + 8);
        _threadScroll = Math.Clamp(_threadScroll, 0, max);
        var state = g.Save();
        g.SetClip(ThreadBody);
        using var rxB = new SolidBrush(Color.FromArgb(44, 48, 56));
        using var txB = new SolidBrush(Color.FromArgb(0, 70, 125));
        using var gold = new SolidBrush(Gold);
        // The newest on top, the older ones below (13.12, user: "wiadomości, najnowsze na górze").
        int y = ThreadBody.Top + 4 - _threadScroll;
        for (int i = items.Count - 1; i >= 0; i--)
        {
            var it = items[i];
            if (y > ThreadBody.Bottom) break;
            if (y + it.H < ThreadBody.Top) { y += it.H + gap; continue; }
            int x = it.M.Rx ? ThreadX + 8 : W - 12 - it.Bw;
            var r = new Rectangle(x, y, it.Bw, it.H);
            g.FillRectangle(it.M.Rx ? rxB : txB, r);
            if (it.M.Rx && it.M.Unread) g.FillRectangle(gold, x, y, 3, it.H);
            g.DrawString(it.Meta, FReadTiny, it.M.Rx ? dim : Brushes.LightGray, x + 8, y + 4);
            g.DrawString(it.M.Text, FRead, Brushes.White, new RectangleF(x + 8, y + 22, maxW - 16, it.Text.Height + 2));
            y += it.H + gap;
        }
        if (msgs.Length == 0) g.DrawString("brak wiadomości", FText, dim, ThreadBody, Center);
        g.Restore(state);
        ScrollBar(g, ThreadBody, total, _threadScroll, false);
    }

    /// <summary>"14:32" today, "12.12 14:32" before.</summary>
    private static string When(DateTime utc)
    {
        var l = utc.ToLocalTime();
        return l.Date == DateTime.Today ? l.ToString("HH:mm", Inv) : l.ToString("dd.MM HH:mm", Inv);
    }

    /// <summary>A thin scroll bar at the right of a list's area (content px, scrolled px from the top).</summary>
    private static void ScrollBar(Graphics g, Rectangle area, int content, int scroll, bool _)
    {
        if (content <= area.Height) return;
        int bar = Math.Max(30, area.Height * area.Height / content);
        int max = content - area.Height;
        int by = area.Y + (int)((area.Height - bar) * Math.Clamp(scroll / (double)max, 0, 1));
        using var sb = new SolidBrush(Color.FromArgb(90, 96, 106));
        g.FillRectangle(sb, area.Right - 6, by, 4, bar);
    }

    // ---------------------------------------------------------------- the reports tab

    private static void DrawReports(Graphics g)
    {
        var files = AprsReports.Files(_repMonth);
        int idx = _repIndex < 0 || _repIndex >= files.Length ? files.Length - 1 : _repIndex;
        using var btn = new SolidBrush(BtnC);
        using var on = new SolidBrush(Color.FromArgb(0, 95, 160));
        using var dim = new SolidBrush(Dim);
        PressLight.Fill(g, btn, RepPrev, idx > 0);
        PressLight.Fill(g, btn, RepNext, idx >= 0 && idx < files.Length - 1);
        g.DrawString("◀", FBtn, idx > 0 ? Brushes.White : Brushes.DimGray, RepPrev, Center);
        g.DrawString("▶", FBtn, idx >= 0 && idx < files.Length - 1 ? Brushes.White : Brushes.DimGray, RepNext, Center);
        PressLight.Fill(g, _repMonth ? btn : on, RepDay);
        PressLight.Fill(g, _repMonth ? on : btn, RepMonth);
        g.DrawString("Doba", FBtn, Brushes.White, RepDay, Center);
        g.DrawString("Miesiąc", FBtn, Brushes.White, RepMonth, Center);
        if (idx < 0)
        {
            g.DrawString(AprsData.Folder is null ? "brak aprsbox_folder w tuya.txt" : "brak raportów w data\\dziennik", FText, dim, RepText, Center);
            return;
        }
        string label = (_repMonth ? "miesiąc " : "doba do 21:00, ") + AprsReports.Label(files[idx]);
        g.DrawString(label, FBold, Brushes.White, new RectangleF(RepPrev.Right, 4, RepNext.X - RepPrev.Right, 38), CenterOne);
        g.DrawString($"{idx + 1} z {files.Length}", FSmall, dim, new RectangleF(RepMonth.Right + 6, 4, W - RepMonth.Right - 12, 38), Right);

        // The text: the title, the lines under it, the sections (a line followed by "- " points), the points.
        var lines = AprsReports.Lines(files[idx]);
        const int left = 12, width = W - 30;
        var items = new List<(string T, Font F, Brush B, int X, int H)>();
        bool head = true;
        for (int i = 0; i < lines.Length; i++)
        {
            string t = lines[i].TrimEnd();
            if (t.Length == 0) { head = false; items.Add(("", FSmall, dim, 0, 10)); continue; }
            Font f; Brush b; int x = left;
            if (i == 0) { f = FReadTitle; b = Brushes.Gold; }
            else if (head) { f = FRead; b = dim; }
            else if (t.StartsWith("- ")) { t = "• " + t[2..]; f = FRead; b = Brushes.Gainsboro; x = left + 10; }
            else if (i + 1 < lines.Length && lines[i + 1].StartsWith("- ")) { f = FReadHead; b = Brushes.LightSkyBlue; }
            else { f = FRead; b = dim; }
            int h = (int)Math.Ceiling(g.MeasureString(t, f, width - (x - left)).Height) + 2;
            items.Add((t, f, b, x, h));
        }
        int total = items.Sum(i => i.H) + 10;
        _repScroll = Math.Clamp(_repScroll, 0, Math.Max(0, total - RepText.Height));
        var state = g.Save();
        g.SetClip(RepText);
        int y = RepText.Y + 4 - _repScroll;
        foreach (var it in items)
        {
            if (y + it.H >= RepText.Top && y <= RepText.Bottom && it.T.Length > 0)
                g.DrawString(it.T, it.F, it.B, new RectangleF(it.X, y, width - (it.X - left), it.H + 2));
            y += it.H;
        }
        g.Restore(state);
        ScrollBar(g, RepText, total, _repScroll, false);
    }

    // ---------------------------------------------------------------- the packets tab

    /// <summary>A frame of the filter: -1 RF (2 m, LoRa), 0 all, 1 2 m, 2 LoRa, 3 APRS-IS (with the own uplink); call: only its frames.</summary>
    private static bool FramePasses(Frame f, int filter, string? call)
    {
        if (call is not null && f.From != call) return false;
        bool rf2 = f.Iface == Iface2m, lora = f.Iface == IfaceLora;
        return filter switch
        {
            -1 => rf2 || lora,
            1 => rf2,
            2 => lora,
            3 => !rf2 && !lora,
            _ => true,
        };
    }

    private static bool IsDigipeat(Frame f, string own) =>
        f.Tx && own.Length > 0 && PathOf(f.Line).Any(p => p == own + "*");

    private static Color FrameColor(Frame f, string own) =>
        IsDigipeat(f, own) ? Amber : f.Tx ? TxC : f.Iface == IfaceLora ? LoraC : f.Iface == Iface2m ? RxC : IsC;

    private static Frame[] PacketRows()
    {
        var frames = Frames;
        var list = new List<Frame>();
        for (int i = frames.Length - 1; i >= 0; i--)
            if (FramePasses(frames[i], _pkFilter, _pkCall)) list.Add(frames[i]);
        return list.ToArray();
    }

    private static int PkMaxScroll(int rows) => Math.Max(0, rows * PkRowH - PkList.Height);

    private static void DrawPackets(Graphics g)
    {
        using var btn = new SolidBrush(BtnC);
        using var on = new SolidBrush(Color.FromArgb(0, 95, 160));
        for (int i = 0; i < 4; i++)
        {
            var r = PkFilterBtn(i);
            int filter = (i + 1) % 4;   // 2 m, LoRa, APRS-IS, wszystko
            PressLight.Fill(g, filter == _pkFilter ? on : btn, r);
            g.DrawString(FilterNames[filter], FBtn, Brushes.White, r, Center);
        }
        if (_pkCall is { } call)
        {
            PressLight.Fill(g, btn, PkChip);
            using var gb = new SolidBrush(Gold);
            g.DrawString($"tylko {call}  ✕", FBtn, gb, PkChip, Center);
        }
        var rows = PacketRows();
        _pkScroll = Math.Clamp(_pkScroll, 0, PkMaxScroll(rows.Length));
        using var dim = new SolidBrush(Dim);
        string head = $"{rows.Length} {(rows.Length == 1 ? "ramka" : "ramek")}" + (_pkFilter is 0 or 3 ? " (APRS-IS: ostatnie 400)" : " z 1,5 h");
        g.DrawString(head, FSmall, dim, new RectangleF(640, 4, W - 646, 38), Right);

        var state = g.Save();
        g.SetClip(PkList);
        string own = MyStation?.Call ?? "";
        int first = _pkScroll / PkRowH;
        using var bgRow = new SolidBrush(Bg);
        // Monospaced: the frame starts after the fixed part ("16:14:36 LoRa TX "), one character's width each.
        float cw = g.MeasureString("0000000000", FPacket, PointF.Empty, StringFormat.GenericTypographic).Width / 10;
        float frameX = 4 + 18 * cw, frameW = W - 16 - frameX;
        int longest = rows.Length == 0 ? 0 : rows.Max(r => r.Line.Length);
        _pkMaxX = Math.Max(0, (int)Math.Ceiling(longest * cw - frameW) + 8);
        _pkScrollX = Math.Clamp(_pkScrollX, 0, _pkMaxX);
        for (int i = first; i < rows.Length; i++)
        {
            int y = PkTop + i * PkRowH - _pkScroll;
            if (y >= Bottom) break;
            var f = rows[i];
            string ifc = f.Iface == Iface2m ? "2m  " : f.Iface == IfaceLora ? "LoRa" : f.Iface is null ? "IS↑ " : "IS  ";
            string dir = IsDigipeat(f, own) ? "DG" : f.Tx ? "TX" : "  ";
            PressLight.Fill(g, bgRow, new Rectangle(0, y, W - 10, PkRowH));   // a tap opens its station: lit while held
            using var fb = new SolidBrush(FrameColor(f, own));
            g.DrawString($"{f.At.ToLocalTime():HH:mm:ss} {ifc} {dir}", FPacket, fb, new PointF(4, y + 2), StringFormat.GenericTypographic);
            var fs = g.Save();
            g.IntersectClip(new RectangleF(frameX, y, frameW, PkRowH));
            g.DrawString(f.Line, FPacket, fb, new PointF(frameX - _pkScrollX, y + 2), StringFormat.GenericTypographic);
            g.Restore(fs);
        }
        if (rows.Length == 0) g.DrawString("brak ramek", FText, dim, PkList, Center);
        g.Restore(state);
        int max = PkMaxScroll(rows.Length);
        if (max > 0)
        {
            int track = PkList.Height, bar = Math.Max(30, track * PkList.Height / (rows.Length * PkRowH));
            int by = PkTop + (int)((track - bar) * (_pkScroll / (double)max));
            using var sb = new SolidBrush(Color.FromArgb(90, 96, 106));
            g.FillRectangle(sb, W - 8, by, 5, bar);
        }
        if (_pkMaxX > 0)
        {
            // Sideways: a thin bar along the bottom, as wide as the part of the frames shown.
            float track = frameW, bar = Math.Max(30, track * frameW / (frameW + _pkMaxX));
            float bx = frameX + (track - bar) * (_pkScrollX / (float)_pkMaxX);
            using var sb = new SolidBrush(Color.FromArgb(90, 96, 106));
            g.FillRectangle(sb, bx, Bottom - 5, bar, 4);
        }
    }

    // ================================================================ touch

    public static void Down(int x, int y)
    {
        if (_pinchScale != 1) { _pinchScale = 1; _pinch = false; _version++; }   // two fingers whose end never came
        _x0 = x; _y0 = y; _z0 = _z; _dragging = false;
        _onMap = _tab == 0 && MapR.Contains(x, y) && !OnMapButton(x, y);
        _drag = _tab == 1 && PkList.Contains(x, y) ? 1
              : _tab == 3 && ConvList.Contains(x, y) ? 2
              : _tab == 3 && ThreadBody.Contains(x, y) ? 3
              : _tab == 4 && RepText.Contains(x, y) ? 4 : 0;
        _scroll0 = _drag switch { 1 => _pkScroll, 2 => _convScroll, 3 => _threadScroll, 4 => _repScroll, _ => 0 };
        _wx0 = AprsMap.WorldX(_lon, _z); _wy0 = AprsMap.WorldY(_lat, _z);
        _pkScroll0 = _pkScroll;
        _scrollX0 = _pkScrollX;
    }

    /// <summary>The finger moved: the map follows it, the list scrolls; true once it does (no tap then).</summary>
    public static bool Move(int x, int y)
    {
        int dx = x - _x0, dy = y - _y0;
        if (_onMap && _z == _z0)
        {
            if (!_dragging && Math.Abs(dx) + Math.Abs(dy) < 10) return false;
            _dragging = true;
            double lon = AprsMap.Lon(_wx0 - dx, _z0);
            _lon = ((lon + 180) % 360 + 360) % 360 - 180;
            _lat = Math.Clamp(AprsMap.Lat(_wy0 - dy, _z0), -85, 85);
            _version++;
            return true;
        }
        if (_drag != 0)
        {
            if (!_dragging && Math.Abs(dy) < 10 && (_drag != 1 || Math.Abs(dx) < 10)) return false;
            _dragging = true;
            switch (_drag)
            {
                case 1: _pkScroll = Math.Max(0, _scroll0 - dy); _pkScrollX = Math.Clamp(_scrollX0 - dx, 0, _pkMaxX); break;
                case 2: _convScroll = Math.Max(0, _scroll0 - dy); break;
                case 3: _threadScroll = Math.Max(0, _scroll0 - dy); break;   // counted from the newest, on top
                default: _repScroll = Math.Max(0, _scroll0 - dy); break;
            }
            _version++;
            return true;
        }
        return false;
    }

    public static void Up() { _onMap = false; _drag = 0; }

    private static bool OnMapButton(int x, int y) => BtnHome.Contains(x, y) || BtnLayer.Contains(x, y) || BtnFilter.Contains(x, y);

    // ---- zoom without + / - (13.12, user): two fingers, a double tap (in), a long press (out) - on the glass and in the
    // browser (/ekran: its mouse's double click and long click come as the panel's finger, its two fingers as Gesture).

    private const int MinZoom = 3;
    private static int MaxZoom => Math.Min(CurLayer()?.MaxZ ?? 18, 18);
    private static double MapMidX => MapR.X + MapR.Width / 2.0;
    private static double MapMidY => MapR.Y + MapR.Height / 2.0;

    /// <summary>The map's middle at world pixel (wx, wy) of zoom z.</summary>
    private static void SetCenter(double wx, double wy, int z)
    {
        double lon = AprsMap.Lon(wx, z);
        _lon = ((lon + 180) % 360 + 360) % 360 - 180;
        _lat = Math.Clamp(AprsMap.Lat(wy, z), -85, 85);
    }

    /// <summary>Zoom z, the place under (x, y) staying where it is.</summary>
    private static void ZoomAt(int z, double x, double y)
    {
        z = Math.Clamp(z, MinZoom, MaxZoom);
        if (z == _z) return;
        double f = Math.Pow(2, z - _z);
        double wx = AprsMap.WorldX(_lon, _z) + (x - MapMidX), wy = AprsMap.WorldY(_lat, _z) + (y - MapMidY);
        SetCenter(wx * f - (x - MapMidX), wy * f - (y - MapMidY), z);
        _z = z;
        _version++;
    }

    // A tap on the map: when, where, and the station picked before it (a second tap soon after is a double tap - the
    // first one's pick or unpick undone, the map zoomed in there).
    private static long _mapTapAt = long.MinValue / 2;
    private static int _mapTapX, _mapTapY;
    private static string? _selBeforeTap;
    private const int DoubleTapMs = 500, DoubleTapPx = 40;

    /// <summary>A finger held still and lifted (DeviceSession: longer than a tap): on the map, zoom out there. True when taken.</summary>
    public static bool Hold(int x, int y)
    {
        if (_tab != 0 || !MapR.Contains(x, y) || OnMapButton(x, y)) return false;
        lock (DrawLock) ZoomAt(_z - 1, x, y);
        return true;
    }

    // Two fingers on the map: the place between them when they came (anchor), the zoom and their distance then.
    private static bool _pinch;
    private static double _pLat, _pLon, _pZ0, _pD0, _pinchScale = 1;

    /// <summary>
    /// Two fingers (DeviceSession.HandleView: the panel's MSG_VIEW, or the browser's two fingers): spreading them zooms in
    /// about the place between them, which stays under them as they move (so they also move the map). Meanwhile the
    /// picture is the zoom below stretched (1 to 2 times); lifted, the nearest whole zoom, drawn from its tiles.
    /// </summary>
    public static void Gesture(byte phase, int cx, int cy, int dist)
    {
        lock (DrawLock)
        {
            if (phase == Proto.ViewBegin)
            {
                _pinch = _tab == 0 && MapR.Contains(cx, cy);
                if (!_pinch) return;
                _onMap = false; _drag = 0;
                double wx = AprsMap.WorldX(_lon, _z) + (cx - MapMidX), wy = AprsMap.WorldY(_lat, _z) + (cy - MapMidY);
                _pLon = AprsMap.Lon(wx, _z);
                _pLat = AprsMap.Lat(wy, _z);
                _pZ0 = _z;
                _pD0 = Math.Max(20, dist);
                return;
            }
            if (!_pinch || phase is not (Proto.ViewUpdate or Proto.ViewEnd)) return;
            bool end = phase == Proto.ViewEnd;
            double zf = Math.Clamp(_pZ0 + Math.Log2(Math.Max(20, dist) / _pD0), MinZoom, MaxZoom);
            int z = end ? (int)Math.Round(zf) : (int)Math.Floor(zf);
            double s = end ? 1 : Math.Pow(2, zf - z);
            SetCenter(AprsMap.WorldX(_pLon, z) - (cx - MapMidX) / s, AprsMap.WorldY(_pLat, z) - (cy - MapMidY) / s, z);
            _z = z;
            _pinchScale = s;
            if (end) _pinch = false;
            _version++;
        }
    }

    public static void Tap(int x, int y)
    {
        if (y >= TabY)
        {
            int t = Math.Clamp(x / TabW, 0, Tabs.Length - 1);
            if (t != _tab) { _tab = t; _version++; if (t == 0) _mapFresh = true; }
            return;
        }
        if (_tab == 0) TapMap(x, y);
        else if (_tab == 1) TapPackets(x, y);
        else if (_tab == 3) TapMessages(x, y);
        else if (_tab == 4) TapReports(x, y);
    }

    private static void TapMap(int x, int y)
    {
        var layer = CurLayer();
        if (BtnHome.Contains(x, y)) { Home(); return; }
        if (BtnLayer.Contains(x, y))
        {
            var layers = MapLayers;
            if (layers.Length > 0)
            {
                int i = Array.FindIndex(layers, l => l.Id == (layer?.Id ?? -1));
                var next = layers[(i + 1) % layers.Length];
                _layerId = next.Id;
                _z = Math.Clamp(_z, 3, Math.Min(next.MaxZ, 18));
            }
            _version++;
            return;
        }
        if (BtnFilter.Contains(x, y)) { _mapFilter = (_mapFilter + 1) % 4; _version++; return; }
        if (MapR.Contains(x, y))
        {
            long now = Environment.TickCount64;
            if (now - _mapTapAt < DoubleTapMs && Math.Abs(x - _mapTapX) < DoubleTapPx && Math.Abs(y - _mapTapY) < DoubleTapPx)
            {
                _mapTapAt = long.MinValue / 2;
                _sel = _selBeforeTap;
                ZoomAt(_z + 1, x, y);
                _version++;
                return;
            }
            _mapTapAt = now; _mapTapX = x; _mapTapY = y; _selBeforeTap = _sel;
            var hit = StationAt(x, y);
            if (hit is not null) _sel = hit;
            else if (_sel is not null) _sel = null;
            _version++;
            return;
        }
        if (!ColR.Contains(x, y)) return;
        if (Selected() is { } s)
        {
            if (CardCenter.Contains(x, y)) { _lat = s.Lat; _lon = s.Lon; if (_z < 9) _z = HomeZoom; }
            else if (CardPk.Contains(x, y)) { _pkCall = s.Call; _pkFilter = 0; _pkScroll = 0; _tab = 1; }
            else if (CardClose.Contains(x, y)) _sel = null;
            _version++;
            return;
        }
        if (BeaconBtn.Contains(x, y)) { TapBeacon(); return; }
        foreach (var (r, call) in _colRows)
            if (r.Contains(x, y)) { GoTo(call); return; }
    }

    private static void TapMessages(int x, int y)
    {
        if (!ConvList.Contains(x, y)) return;
        var convs = Convs;
        int i = (y - ConvList.Y + _convScroll) / ConvRowH;
        if (i < 0 || i >= convs.Length) return;
        _convSel = convs[i].Id;
        _threadScroll = 0;
        WantThread(_convSel);
        _version++;
    }

    private static void TapReports(int x, int y)
    {
        var files = AprsReports.Files(_repMonth);
        int idx = _repIndex < 0 || _repIndex >= files.Length ? files.Length - 1 : _repIndex;
        if (RepPrev.Contains(x, y) && idx > 0) { _repIndex = idx - 1; _repScroll = 0; }
        else if (RepNext.Contains(x, y) && idx < files.Length - 1) { _repIndex = idx + 1; _repScroll = 0; }
        else if (RepDay.Contains(x, y) && _repMonth) { _repMonth = false; _repIndex = -1; _repScroll = 0; }
        else if (RepMonth.Contains(x, y) && !_repMonth) { _repMonth = true; _repIndex = -1; _repScroll = 0; }
        else return;
        _version++;
    }

    /// <summary>APRSBox's default view: the own station at zoom 12 (no station set: Poland).</summary>
    private static void Home()
    {
        if (MyStation is { } me) { _lat = me.Lat; _lon = me.Lon; _z = HomeZoom; }
        else { _lat = FallLat; _lon = FallLon; _z = FallZoom; }
        _version++;
    }

    /// <summary>The station under (x, y) on the map: the nearest within 20 px, the own one too.</summary>
    private static string? StationAt(int x, int y)
    {
        double cwx = AprsMap.WorldX(_lon, _z), cwy = AprsMap.WorldY(_lat, _z), best = 20 * 20;
        string? key = null;
        if (MyStation is { } me)
        {
            var p = ToScreen(me.Lat, me.Lon, _z, cwx, cwy);
            double d = (p.X - x) * (p.X - x) + (p.Y - y) * (p.Y - y);
            if (d < best) { best = d; key = "#own"; }
        }
        foreach (var s in MapStations())
        {
            var p = ToScreen(s.Lat, s.Lon, _z, cwx, cwy);
            double d = (p.X - x) * (p.X - x) + (p.Y - y) * (p.Y - y);
            if (d <= best) { best = d; key = s.Key; }   // equal: the one drawn on top
        }
        return key;
    }

    /// <summary>A frame's station picked: its card on the map, the map on it.</summary>
    private static void GoTo(string call)
    {
        Station? s = MyStation?.Call == call ? OwnStation() : Stations.Where(s => s.Call == call).OrderBy(s => s.Object).FirstOrDefault();
        if (s is null) { Toast($"{call} – brak pozycji na mapie"); return; }
        _sel = s.Key;
        _tab = 0;
        _lat = s.Lat; _lon = s.Lon;
        if (_z < 9) _z = HomeZoom;
        _version++;
    }

    private static void TapPackets(int x, int y)
    {
        for (int i = 0; i < 4; i++)
            if (PkFilterBtn(i).Contains(x, y)) { _pkFilter = (i + 1) % 4; _pkScroll = 0; _version++; return; }
        if (_pkCall is not null && PkChip.Contains(x, y)) { _pkCall = null; _pkScroll = 0; _version++; return; }
        if (!PkList.Contains(x, y)) return;
        var rows = PacketRows();
        int i2 = (y - PkTop + _pkScroll) / PkRowH;
        if (i2 >= 0 && i2 < rows.Length && rows[i2].From.Length > 0) GoTo(rows[i2].From);
    }

    private static void Toast(string text)
    {
        _toast = text;
        _toastUntil = Environment.TickCount64 + 3000;
        _version++;
    }

    // ================================================================ a check offline

    /// <summary>
    /// --aprstest [folder for the PNGs] [APRSBox's folder]: the screen drawn here, not on the panel - the map, the next
    /// layer, a station's card, a weather station's, the packets, zoomed out. Reads APRSBox's database (read-only).
    /// </summary>
    internal static int Test(string dir, string? folder)
    {
        AprsBeacon.Offline = true;   // only drawn: nothing is marked read in APRSBox, nothing sent
        if (folder is not null) AprsData.FolderOverride = folder;
        Directory.CreateDirectory(dir);
        long t0 = Environment.TickCount64;
        while (Environment.TickCount64 - t0 < 20_000)
        {
            Want();
            if (Stations.Length > 0 && MapLayers.Length > 0 && Frames.Length > 0 && LastEcho is not null) break;
            Thread.Sleep(300);
        }
        Want();
        int decoded = Frames.Count(f => Position(f.Line) is not null);
        // The tracks and the RF paths as APRSBox's map has them now (its settings, its window) - for comparing with it.
        var cfg = Cfg;
        var tcut = DateTime.UtcNow.AddSeconds(-cfg.TrackS);
        var drawn = Stations.Select(s => s.Call).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(c => (Call: c, Pts: TrackOf(c))).Where(t => t.Pts is not null && t.Pts.Count(p => p.At >= tcut) >= 2)
            .OrderBy(t => t.Call, StringComparer.Ordinal).ToList();
        var mapSt = MapStations();
        var movedSt = mapSt.Where(m => Stations.FirstOrDefault(s => s.Key == m.Key) is { } o && (Math.Abs(o.Lat - m.Lat) > 1e-5 || Math.Abs(o.Lon - m.Lon) > 1e-5)).ToList();
        int moved = movedSt.Count;
        foreach (var m in movedSt) Console.WriteLine($"  przesunieta {m.Call} -> {m.Lat:F5},{m.Lon:F5}");
        var segs = AprsData.Segments(IfaceShown, cfg.PathsRf, cfg.PathsIs);
        Console.WriteLine($"ustawienia APRSBox {cfg}; pozycje w ramkach {decoded} z {Frames.Length}; punkty sladow {TrackPoints.Count} stacji");
        Console.WriteLine($"na mapie {mapSt.Count} z {Stations.Length} stacji (godzina), {moved} przesunietych na koniec sladu");
        Console.WriteLine($"slady w oknie {drawn.Count}: " + string.Join(", ", drawn.Select(t => $"{t.Call} ({t.Pts!.Count(p => p.At >= tcut)})")));
        Console.WriteLine($"sciezki: ramek {Routes.Length}, odcinkow {segs.Count} (IS {segs.Count(s => s.Kind == AprsData.KindIs)}, digi {segs.Count(s => s.Kind == AprsData.KindDigi)}, " +
                          $"bezposr. {segs.Count(s => s.Kind == AprsData.KindDirect)}, niepewnych {segs.Count(s => s.Uncertain)})");
        foreach (var s in segs.OrderBy(s => s.A, StringComparer.Ordinal).ThenBy(s => s.B, StringComparer.Ordinal))
            Console.WriteLine($"  odcinek {s.A} -> {s.B} {(s.Kind == AprsData.KindIs ? "IS" : s.Kind == AprsData.KindDigi ? "digi" : "bezp")}{(s.Uncertain ? " niepewny" : "")}");
        // Every track point, for comparing with APRSBox's own (its mobile_tracks): station|lat|lon|interface|heard.
        using (var dump = new StreamWriter(Path.Combine(dir, "slady-panel.txt")))
            foreach (var call in Stations.Select(s => s.Call).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(c => c, StringComparer.Ordinal))
                if (TrackPoints.TryGetValue(call, out var tp) && tp.Length >= 2)
                    foreach (var q in tp)
                        dump.Write($"{call}|{q.Lat.ToString("F5", Inv)}|{q.Lon.ToString("F5", Inv)}|{(q.Iface is int qi ? qi.ToString(Inv) : "-")}|{q.At.ToString("yyyy-MM-dd'T'HH:mm:ss'+00:00'", Inv)}\n");
        if (drawn.FirstOrDefault() is { Call: { } tc } && mapSt.FirstOrDefault(s => s.Call == tc) is { } tcs) { _sel = tcs.Key; _lat = tcs.Lat; _lon = tcs.Lon; _z = 13; Shot("0-slad"); _sel = null; }
        Console.WriteLine($"stacje {Stations.Length}, ramki {Frames.Length}, warstwy {MapLayers.Length}, stacja {MyStation}, echo {LastEcho}, " +
                          $"statystyki {Stats}, lacza {Links}, blad {Error ?? "-"}");
        void Shot(string name)
        {
            for (int k = 0; k < 2; k++)
            {
                Want();
                using var bmp = new Bitmap(Proto.W, Proto.H);
                using (var g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    Draw(g);
                }
                if (k == 1) bmp.Save(Path.Combine(dir, name + ".png"));
                else Thread.Sleep(3000);   // the missing tiles fetched meanwhile
            }
            Console.WriteLine(name);
        }
        Shot("1-mapa");
        Tap(BtnLayer.X + 5, BtnLayer.Y + 5);
        Shot("2-warstwa");
        _layerId = -1;
        if (Stations.Where(s => s.Rf2mAt is not null && !s.RfDirect).OrderByDescending(s => s.Heard).FirstOrDefault() is { } via)
        {
            GoTo(via.Call);
            Shot("3-karta-digi");
        }
        if ((Stations.FirstOrDefault(s => s.Wx && s.Rf2mAt is not null) ?? Stations.FirstOrDefault(s => s.Wx)) is { } wx)
        {
            GoTo(wx.Call);
            Shot("4-karta-wx");
        }
        _sel = "#own";
        Shot("5-karta-wlasna");
        _sel = null;
        _tab = 1;
        Shot("6-pakiety");
        _pkFilter = 0;
        Shot("7-pakiety-wszystko");
        _pkScrollX = 300;
        Shot("7b-pakiety-w-bok");
        _pkScrollX = 0;
        _tab = 0;
        _z = 8;
        Home();
        _z = 8;
        Shot("8-zoom8");
        _tab = 2;
        for (int i = 0; i < 4; i++) { Want(); Thread.Sleep(2500); }
        Shot("9-widmo");
        _tab = 3;
        Shot("10-wiadomosci");
        if (Convs.FirstOrDefault(c => !c.Group) is { } dc) { _convSel = dc.Id; Shot("11-rozmowa"); }
        _tab = 4;
        Shot("12-raport-doba");
        _repMonth = true; _repIndex = -1;
        Shot("13-raport-miesiac");
        _repMonth = false;
        _tab = 0; _sel = null;
        _armedUntil = Environment.TickCount64 + 20_000;   // only drawn: nothing is sent (no TapBeacon here)
        Shot("14-beacon-pyta");
        _armedUntil = 0;
        // Zoom without + / -: a double tap in, a long press out, two fingers (the place between them stays under them).
        Home();
        int zA = _z;
        Tap(300, 220); Tap(300, 220);
        int zB = _z;
        Hold(300, 220);
        int zC = _z;
        Gesture(Proto.ViewBegin, 300, 220, 100);
        Gesture(Proto.ViewUpdate, 330, 200, 170);
        Shot("16-dwa-palce");
        Console.WriteLine($"zoom: start {zA}, dwuklik {zB}, dlugi {zC}, dwa palce w trakcie {_z} x{_pinchScale:F2}");
        Gesture(Proto.ViewEnd, 330, 200, 170);
        Shot("17-dwa-palce-koniec");
        Console.WriteLine($"zoom po dwoch palcach {_z}, wybrana stacja {_sel ?? "-"}");
        // The elevation layer (APRSBox paints it; its cache keeps .jpg, a missing tile painted here the same way).
        if (MapLayers.FirstOrDefault(l => l.Painted) is { } elev)
        {
            _layerId = elev.Id;
            Home();
            Shot("18-wysokosci");
            _z = 14;
            Shot("19-wysokosci-z14");
            _layerId = -1;
            Home();
        }
        Console.WriteLine($"PTT {AprsPtt.Now} ({AprsPtt.Info}), dzwiek {AprsAudio.Status ?? "ok"} {AprsAudio.Device}, linie {AprsAudio.Lines}");
        // The message bubble (the other screens), on a grey picture: as DeviceSession puts it over a frame.
        var cur = new ushort[Proto.W * Proto.H];
        var rgb = Enumerable.Repeat((byte)60, Proto.W * Proto.H * 3).ToArray();
        var lut = Enumerable.Range(0, 256).Select(v => (byte)v).ToArray();
        var pop = new ScannerScreen.PopInfo(-1001, "APRS · WIADOMOŚĆ", "SP9XYZ-9", 0, "", Environment.TickCount64, "Czesc, test wiadomosci z trasy - bede o 18");
        ScanBubble.Apply(new[] { pop }, ScanBubble.Corner, cur, rgb, lut);
        using (var bb = new Bitmap(Proto.W, Proto.H))
        {
            for (int y = 0; y < Proto.H; y++)
                for (int x = 0; x < Proto.W; x++) { int o = (y * Proto.W + x) * 3; bb.SetPixel(x, y, Color.FromArgb(rgb[o], rgb[o + 1], rgb[o + 2])); }
            bb.Save(Path.Combine(dir, "15-dymek.png"));
        }
        return 0;
    }

    // ================================================================ helpers

    private static string Hm(DateTime utc) => utc.ToLocalTime().ToString("HH:mm", Inv);

    private static string Ago(DateTime utc)
    {
        var d = DateTime.UtcNow - utc;
        if (d.TotalSeconds < 60) return "teraz";
        if (d.TotalMinutes < 60) return $"{(int)d.TotalMinutes} min temu";
        if (d.TotalHours < 24) return $"{(int)d.TotalHours} h {d.Minutes} min temu";
        return $"{(int)d.TotalDays} d temu";
    }

    private static string N1(double v) => v.ToString("0.0", Inv).Replace('.', ',');

    private static readonly string[] Points = { "N", "NNE", "NE", "ENE", "E", "ESE", "SE", "SSE", "S", "SSW", "SW", "WSW", "W", "WNW", "NW", "NNW" };
    private static string Compass(double deg) => Points[(int)Math.Round(((deg % 360) + 360) % 360 / 22.5) % 16];

    /// <summary>Great-circle distance (km) and the initial bearing (degrees) from one point to another.</summary>
    private static (double Km, double Brg) DistBearing(double lat1, double lon1, double lat2, double lon2)
    {
        const double R = 6371.0, D = Math.PI / 180;
        double f1 = lat1 * D, f2 = lat2 * D, df = (lat2 - lat1) * D, dl = (lon2 - lon1) * D;
        double a = Math.Sin(df / 2) * Math.Sin(df / 2) + Math.Cos(f1) * Math.Cos(f2) * Math.Sin(dl / 2) * Math.Sin(dl / 2);
        double km = 2 * R * Math.Asin(Math.Min(1, Math.Sqrt(a)));
        double brg = Math.Atan2(Math.Sin(dl) * Math.Cos(f2), Math.Cos(f1) * Math.Sin(f2) - Math.Sin(f1) * Math.Cos(f2) * Math.Cos(dl)) / D;
        return (km, (brg + 360) % 360);
    }
}
