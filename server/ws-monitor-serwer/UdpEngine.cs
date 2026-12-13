using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;

namespace CydMonitor;

/// <summary>Where finished datagrams go: a real socket in production, a lossy channel in the simulator.</summary>
internal interface IDatagramSink
{
    void Send(ReadOnlySpan<byte> datagram);
}

/// <summary>
/// The protocol-v5 data plane, minus every socket and clock: packs the encoder's strips
/// into datagrams, paces them out, and turns the device's acknowledgements into
/// "which tiles must be sent again". Time comes in as an argument, so the same code runs
/// against real sockets and, deterministically and fast, against the simulator.
///
/// The idea (docs/PROTOKOL-V5-UDP.md, section 3): recovery is by *state*, not by bytes.
/// A strip's payload is absolute pixel content, so a lost datagram is never replayed;
/// the tiles it carried are simply marked dirty again and go out in whatever the next
/// frame is, with their current content. That is what removes TCP's head-of-line
/// blocking and its retransmission timeout, and it needs one piece of bookkeeping:
/// for every tile, the last datagram that carried it (<see cref="_carrier"/>). A lost
/// datagram only re-dirties tiles it is still the carrier of; a tile that has since
/// gone out in a newer datagram is that datagram's business.
/// </summary>
internal sealed class UdpEngine
{
    private const int Ring = 256;                                   // datagram records, power of two
    private const int TileCount = Proto.TilesX * Proto.TilesY;      // 300
    private const int TileWords = (TileCount + 63) / 64;            // 5 x 64 bits

    // The device keeps 32 datagram slots (DG_SLOTS in the firmware, 16 before 03.12); staying
    // short of that leaves room for the ones already in flight when the device's queue fills.
    // 20-28 lost 9-10% on the S3 on 27.11, but that was before udpRxTask went to priority 19.
    public const int DefaultMaxCwnd = 16;   // 12 until 03.12
    /// <summary>The window's ceiling; changeable while running only for measuring (7804 POST /api/diag okno=N).</summary>
    public static volatile int MaxCwnd = DefaultMaxCwnd;
    private const double InitialCwnd = 12;
    private const long KeepaliveUs = 500_000;
    private const long HoldUs = 300_000;        // see Pump: how long the first datagram waits for the device's opening acknowledgement
    // The device's UDP receive queue; 400-500 lost 10% on the S3 (27.11, before udpRxTask went to
    // priority 19). Changeable while running only for measuring (7804 POST /api/diag odstep=us).
    public const int DefaultSpacingUs = 800;   // 1000 until 03.12 (A/B: 700 = +29 % while backlogged, loss ~1 -> ~2 %)
    public static volatile int SpacingUs = DefaultSpacingUs;
    private const double MinRate = 150_000, MaxRate = 3_000_000, InitialRate = 1_000_000;  // bytes/s (700 kB/s was the CYD's 320x240 ceiling)
    private const double Burst = 6_000;                              // bytes the token bucket may bank

    // WiFi loses packets for reasons that have nothing to do with congestion (the ICMP probe
    // measured about 1% at 100 packets/s, plus outages of a few hundred ms), so a single
    // loss must not throttle the stream. The sender reacts to the *rate* of loss instead:
    // an exponentially weighted share of datagrams lost, checked four times a second.
    private const double LossAlpha = 0.02, LossHigh = 0.08, LossLow = 0.03;
    private const long RateTickUs = 250_000;

    private enum St : byte { Free, Queued, InFlight, Acked, Lost }

    private struct Dg
    {
        public uint Seq;
        public St State;
        public long SentUs;
        public bool Film;   // FILM datagram: outside the window (never resent, see SubmitFilm)
        public byte Band;   // its band, for TakeFilmLost
    }

    private readonly IDatagramSink _sink;
    private readonly ushort _session;
    private readonly object _lock = new();

    private readonly Dg[] _dg = new Dg[Ring];
    private readonly ulong[] _dgTiles = new ulong[Ring * TileWords];   // tiles each datagram carries
    private readonly uint[] _carrier = new uint[TileCount];            // last datagram to carry each tile
    private readonly bool[] _forced = new bool[TileCount];             // tiles to send again
    // Queued datagrams get their seq (and their record in the ring) only when sent, so seqs go
    // out in order even though FILM jumps the DATA queue: assigned at queueing, a DATA datagram
    // overtaken by 30+ film datagrams fell outside the panel's 32-bit acknowledgement bitmap and
    // was written off as lost although it had arrived (27.11: 25-53% false loss, rate at minimum).
    private readonly Queue<(byte[] Buf, int Len, ulong[]? Tiles)> _queue = new();
    // FILM datagrams wait apart from DATA, so a DATA datagram held by a full window at the
    // head of one queue cannot hold the film behind it (27.11: that capped a film at ~12 fps
    // whenever text was streaming beside it). Sent first: the film has a deadline, tiles can wait.
    private readonly Queue<(byte[] Buf, int Len, ulong[]? Tiles)> _filmQueue = new();
    private const int FilmQueueMax = 40;   // more waiting than this: the next film frame is skipped

    // The datagram being assembled by Submit.
    private byte[]? _bBuf;
    private int _bN, _bRects;
    private readonly ulong[] _bTiles = new ulong[TileWords];

    private uint _nextSeq = 1;
    private uint _oldest = 1;               // smallest seq still Queued or InFlight
    private int _inflight;

    private double _cwnd = InitialCwnd;
    private double _rate = InitialRate;
    private double _tokens = Burst;
    private long _lastRefillUs, _nextSendUs, _lastSendUs, _lastAckUs, _lastRateTickUs, _startUs;
    private long _silenceFromUs = -1;       // first datagram sent since the last acknowledgement; -1 = none outstanding
    private long _srtt = 20_000, _rttvar = 10_000;
    private bool _haveRtt;
    private double _lossEwma;

    public UdpEngine(IDatagramSink sink, ushort session, long nowUs)
    {
        _sink = sink;
        _session = session;
        _startUs = _lastRefillUs = _lastSendUs = _lastAckUs = _lastRateTickUs = nowUs;
    }

    /// <summary>Share of recent datagrams that were lost, smoothed; for the log.</summary>
    public double LossShare => _lossEwma;

    // Counters for the log; only ever read for diagnostics.
    public long SentDatagrams, SentBytes, LostDatagrams, SpuriousLosses, ResentTiles, AckCount, AckedDatagrams, FilmRefused;
    public ushort PanelFps10, PanelBlitMs;
    public byte PanelFree = 16;
    public long PanelDrops;
    public long SrttUs => _srtt;
    public double Cwnd => Math.Min(_cwnd, MaxCwnd);
    public double RateBytesPerSec => _rate;

    // Diagnostics (03.12, window 12 vs 16): how fast the queue drains while there is a backlog -
    // the link's own capacity, whatever the desktop shows - and how much of the time there was one.
    // Each second's figures; time between two pumps counts as busy when the first left a backlog.
    private long _busyUs, _busyBytes, _busyDgs, _busyMarkAt, _busyMarkUs, _busyMarkBytes, _busyMarkDgs, _lastPumpUs;
    private bool _wasBusy;
    public double BusyKBs { get; private set; }
    public double BusyShare { get; private set; }
    /// <summary>Bytes in an average datagram of the last second (how full the packing gets them).</summary>
    public double AvgDgBytes { get; private set; }

    private int Window => Math.Min((int)_cwnd, PanelFree < 3 && AckCount > 0 ? 4 : MaxCwnd);

    // The device holds an acknowledgement for up to 16 ms (its ACK timer), and a datagram
    // that is settled through the bitmap of a later acknowledgement waits that long on top of
    // the round trip - so the timeout has to include it, or ordinary delayed acknowledgements
    // get mistaken for losses (QUIC's PTO adds max_ack_delay for the same reason).
    private const long AckDelayUs = 16_000;
    private long Rto => Math.Clamp(_srtt + 4 * _rttvar + AckDelayUs + 10_000, 50_000, 300_000);

    // ---------------------------------------------------------------- sending

    /// <summary>True when there is room to encode another frame; otherwise the tiles just stay dirty.</summary>
    public bool CanAccept()
    {
        lock (_lock) return _queue.Count <= 1 && _inflight < Window && _filmQueue.Count < FilmQueueMax && RingRoom();
    }

    // Records still outstanding (queued, in flight, or not yet settled) must stay well inside
    // the ring: a lost datagram stays outstanding until its timeout (up to 300 ms), and a frame
    // encoded past the ring overwrote records still in flight - 27.11 that stopped all sending.
    private bool RingRoom() => (int)(_nextSeq - _oldest) < Ring - 128;   // a frame adds up to ~100

    /// <summary>No backlog on the wire, but the window is full: a frame of film only may go (its datagrams are outside the window).</summary>
    public bool FilmOnlyRoom()
    {
        lock (_lock) return _filmQueue.Count < FilmQueueMax && RingRoom();
    }

    /// <summary>Hands the encoder every tile a lost datagram was the last carrier of.</summary>
    public int TakeForced(TileEncoder enc)
    {
        int n = 0;
        lock (_lock)
        {
            for (int t = 0; t < TileCount; t++)
            {
                if (!_forced[t]) continue;
                _forced[t] = false;
                enc.ForceTile(t);
                n++;
            }
        }
        return n;
    }

    /// <summary>
    /// Packs the strips into as few datagrams as fit (first fit, largest first) instead of in screen
    /// order; changeable while running only for measuring (7804 POST /api/diag pakuj=0|1).
    /// </summary>
    // 3.12: in screen order a strip that did not fit the rest of a datagram opened the next one, and
    // datagrams went out ~950 B full of 1391 - with at most one datagram a millisecond (SpacingUs) that
    // fill is the mirror's throughput. Order inside a frame does not matter: every strip is absolute
    // pixels for its own tiles, no tile is in two strips of a frame, and the panel takes a tile only
    // from a datagram newer than the one it last drew it from.
    public static volatile bool Packing = true;

    private const int DgRoom = Proto.DgMaxBytes - Proto.DgHeaderBytes;
    private readonly int[] _pkNeed = new int[TileCount], _pkOrder = new int[TileCount], _pkNext = new int[TileCount];
    private readonly int[] _binFree = new int[TileCount], _binRects = new int[TileCount], _binHead = new int[TileCount], _pkBin = new int[TileCount];

    /// <summary>Packs one encoded frame into datagrams and queues them; <see cref="Pump"/> sends them.</summary>
    public void Submit(ReadOnlySpan<byte> payload, IReadOnlyList<StripRef> strips, bool repaint, bool more = false)
    {
        lock (_lock)
        {
            _more = more;
            int n = strips.Count;
            for (int i = 0; i < n; i++)
                if (Proto.DgRectHeaderBytes + strips[i].Length > DgRoom)
                    throw new InvalidOperationException($"pasek {strips[i].Length} B nie miesci sie w datagramie (SplitLimit?)");

            // A whole picture (a new screen, a repaint) in screen order, top row first (13.12, user: "nadal z aprs inne ekrany
            // ładują się jakimiś kwadratami", chose "1"): packed by size it came in squares scattered over the screen, plain
            // over the APRS screen's bright map; in order it comes as a quick wipe from the top. A few datagrams more.
            if (!Packing || repaint || n < 3 || n > TileCount)
            {
                for (int i = 0; i < n; i++)
                {
                    int need = Proto.DgRectHeaderBytes + strips[i].Length;
                    if (_bBuf is not null && (_bN + need > Proto.DgMaxBytes || _bRects == 255))
                        Flush(frameEnd: false, repaint);
                    if (_bBuf is null) Begin();
                    Append(payload, strips[i]);
                }
                Flush(frameEnd: true, repaint);
                return;
            }

            // First fit decreasing: each strip, largest first, into the first datagram with room.
            if (_bBuf is not null) Flush(frameEnd: false, repaint);
            for (int i = 0; i < n; i++) { _pkNeed[i] = -(Proto.DgRectHeaderBytes + strips[i].Length); _pkOrder[i] = i; }
            Array.Sort(_pkNeed, _pkOrder, 0, n);   // most negative = largest first
            int bins = 0;
            for (int k = 0; k < n; k++)
            {
                int i = _pkOrder[k], need = -_pkNeed[k], b = 0;
                while (b < bins && (_binFree[b] < need || _binRects[b] == 255)) b++;
                if (b == bins) { _binFree[b] = DgRoom; _binRects[b] = 0; _binHead[b] = -1; bins++; }
                _binFree[b] -= need;
                _binRects[b]++;
                _pkBin[i] = b;
            }
            // Each datagram's strips in screen order (a list per datagram, built back to front).
            for (int i = n - 1; i >= 0; i--) { int b = _pkBin[i]; _pkNext[i] = _binHead[b]; _binHead[b] = i; }
            for (int b = 0; b < bins; b++)
            {
                Begin();
                for (int i = _binHead[b]; i >= 0; i = _pkNext[i]) Append(payload, strips[i]);
                Flush(frameEnd: b == bins - 1, repaint);
            }
        }
    }

    private void Append(ReadOnlySpan<byte> payload, in StripRef s)
    {
        var b = _bBuf!.AsSpan(_bN);
        b[0] = (byte)s.Tx; b[1] = (byte)s.Ty; b[2] = (byte)s.Tw; b[3] = s.Mode;
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(4, 2), (ushort)s.Length);
        payload.Slice(s.Offset, s.Length).CopyTo(b.Slice(Proto.DgRectHeaderBytes));
        _bN += Proto.DgRectHeaderBytes + s.Length;
        _bRects++;

        // This datagram is now the last carrier of every tile the strip covers.
        for (int k = 0; k < s.Tw; k++)
        {
            int t = s.Ty * Proto.TilesX + s.Tx + k;
            _bTiles[t >> 6] |= 1UL << (t & 63);
        }
    }

    /// <summary>
    /// Queues one FILM datagram: <paramref name="body"/> is everything after the common 8-byte
    /// header (see Proto.DgFilm). It goes through the same seq space, window, pacing and
    /// acknowledgements as DATA, but carries no tiles, so losing it forces nothing: the next film
    /// frame replaces the band.
    /// </summary>
    public bool SubmitFilm(ReadOnlySpan<byte> body, bool frameEnd, bool half = false)
    {
        lock (_lock)
        {
            if (_bBuf is not null) Flush(frameEnd: false, repaint: false);
            if (_filmQueue.Count >= FilmQueueMax + 32) { FilmRefused++; return false; }
            var buf = ArrayPool<byte>.Shared.Rent(Proto.DgMaxBytes);
            buf[0] = Proto.DgFilm;
            buf[1] = (byte)((frameEnd ? Proto.DgFlagFrameEnd : 0) | (half ? Proto.DgFlagFilmHalf : 0) | _screenMark);
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(2, 2), _session);
            body.CopyTo(buf.AsSpan(8));
            _filmQueue.Enqueue((buf, 8 + body.Length, null));
        }
        Kick?.Invoke();
        return true;
    }

    // Bands (bit = band index) of FILM datagrams lost since the last TakeFilmLost.
    private uint _filmLost;

    /// <summary>
    /// The film bands a lost FILM datagram belonged to, since the last call: FilmCoder sends them
    /// again with the next frame even if they did not change (a band that stays still is otherwise
    /// only as good as the one set of datagrams that last carried it).
    /// </summary>
    public uint TakeFilmLost()
    {
        lock (_lock)
        {
            uint b = _filmLost;
            _filmLost = 0;
            return b;
        }
    }

    private bool _more;   // the frame being packed is not the whole picture (DgFlagMore on its last datagram; never set now)

    private byte _screenMark;   // DgFlagScreen | screen << DgScreenShift on what is packed from now on (ScreenMark)

    /// <summary>
    /// The screen the pictures queued from now on were drawn for (13.12): carried in every DATA and FILM datagram's
    /// flags, so the panel drops what was drawn for the screen it just left. Set by the frame loop before it submits.
    /// </summary>
    public int ScreenMark
    {
        set { lock (_lock) _screenMark = (byte)(Proto.DgFlagScreen | ((value & 7) << Proto.DgScreenShift)); }
    }

    private void Begin()
    {
        _bBuf = ArrayPool<byte>.Shared.Rent(Proto.DgMaxBytes);
        _bN = Proto.DgHeaderBytes;
        _bRects = 0;
        Array.Clear(_bTiles);
    }

    private void Flush(bool frameEnd, bool repaint)
    {
        if (_bBuf is null) return;
        _bBuf[0] = Proto.DgData;
        _bBuf[1] = (byte)((repaint ? Proto.DgFlagRepaint : 0) | (frameEnd ? Proto.DgFlagFrameEnd : 0) | (frameEnd && _more ? Proto.DgFlagMore : 0) | _screenMark);
        BinaryPrimitives.WriteUInt16LittleEndian(_bBuf.AsSpan(2, 2), _session);
        _bBuf[8] = (byte)_bRects;
        var tiles = ArrayPool<ulong>.Shared.Rent(TileWords);
        Array.Copy(_bTiles, tiles, TileWords);
        _queue.Enqueue((_bBuf, _bN, tiles));
        _bBuf = null;
        Kick?.Invoke();
    }

    /// <summary>
    /// Releases queued datagrams that the window, the rate and the minimum spacing allow; runs the loss timers.
    /// Returns true while datagrams are still waiting, so the caller knows whether to come back soon.
    /// </summary>
    /// <summary>
    /// After <see cref="Pump"/>: when the next waiting datagram may go (its spacing, or the tokens it
    /// needs); long.MaxValue when only an acknowledgement can free it (the window). For the pump's sleep.
    /// </summary>
    public long DueUs { get; private set; } = long.MaxValue;

    /// <summary>Called when a datagram is queued: wakes a pump that sleeps while there is nothing to send (UdpLink).</summary>
    public Action? Kick { get; set; }

    public bool Pump(long nowUs)
    {
        lock (_lock)
        {
            DueUs = long.MaxValue;
            if (_wasBusy) _busyUs += nowUs - _lastPumpUs;
            _lastPumpUs = nowUs;
            if (nowUs - _busyMarkAt >= 1_000_000)
            {
                long us = _busyUs - _busyMarkUs;
                if (us >= 50_000) BusyKBs = (_busyBytes - _busyMarkBytes) * 1e6 / us / 1024;
                BusyShare = _busyMarkAt == 0 ? 0 : (double)us / (nowUs - _busyMarkAt);
                if (_busyDgs > _busyMarkDgs) AvgDgBytes = (double)(_busyBytes - _busyMarkBytes) / (_busyDgs - _busyMarkDgs);
                _busyMarkAt = nowUs; _busyMarkUs = _busyUs; _busyMarkBytes = _busyBytes; _busyMarkDgs = _busyDgs;
            }

            // Token bucket.
            _tokens = Math.Min(Burst, _tokens + (nowUs - _lastRefillUs) * _rate / 1e6);
            _lastRefillUs = nowUs;
            if (nowUs - _lastRateTickUs >= RateTickUs)
            {
                _lastRateTickUs = nowUs;
                if (_lossEwma > LossHigh) { _rate = Math.Max(MinRate, _rate * 0.85); _cwnd = Math.Max(6, _cwnd * 0.85); }
                else if (_lossEwma < LossLow) _rate = Math.Min(MaxRate, _rate * 1.10);
            }

            CheckTimeouts(nowUs);

            // The device only starts listening when it has read TRANSPORT over TCP, which can take
            // a while behind a busy or stalled TCP stream, and what arrives before that is ignored
            // - a whole first burst written off as lost, and the loss controller with it. So the
            // first datagram waits for the device's opening acknowledgement (it sends one the moment
            // it has the session), or for HoldUs, in case that acknowledgement never comes.
            if (AckCount == 0 && nowUs - _startUs < HoldUs) return _queue.Count + _filmQueue.Count > 0;

            int limit = Window;
            // FILM datagrams skip the window: they are never resent, so there is nothing for the
            // window to protect, and the acknowledgement clock (one per 4 datagrams or 16 ms)
            // held a film to ~13 fps at a window of 12 while the panel was receiving everything
            // (27.11); a wider window drew false losses from late acknowledgements. They still
            // keep the spacing and the rate, and their acknowledgements still feed both.
            while (true)
            {
                if (nowUs < _nextSendUs) { DueUs = _nextSendUs; break; }
                bool film = _filmQueue.Count > 0;
                if (!film && (_queue.Count == 0 || _inflight >= limit)) break;
                var q = film ? _filmQueue : _queue;
                var (buf, len, tiles) = q.Peek();
                if (_tokens < len) { DueUs = nowUs + (long)((len - _tokens) * 1e6 / _rate) + 1; break; }
                // Room for its record: the oldest unsettled one must not be overwritten.
                if ((int)(_nextSeq - _oldest) >= Ring - 4) break;
                q.Dequeue();
                _tokens -= len;

                uint seq = _nextSeq++;
                BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), seq);
                int slot = (int)(seq & (Ring - 1));
                _dg[slot] = new Dg { Seq = seq, State = St.InFlight, SentUs = nowUs, Film = film, Band = film ? buf[10] : (byte)0 };
                if (tiles is null) Array.Clear(_dgTiles, slot * TileWords, TileWords);
                else
                {
                    Array.Copy(tiles, 0, _dgTiles, slot * TileWords, TileWords);
                    // This datagram is now the last carrier of every tile it holds.
                    for (int w = 0; w < TileWords; w++)
                    {
                        ulong bits = tiles[w];
                        while (bits != 0)
                        {
                            _carrier[w * 64 + BitOperations.TrailingZeroCount(bits)] = seq;
                            bits &= bits - 1;
                        }
                    }
                    ArrayPool<ulong>.Shared.Return(tiles);
                }
                if (!film) _inflight++;
                SentDatagrams++;
                SentBytes += len;
                _busyBytes += len;
                _busyDgs++;
                if (_silenceFromUs < 0) _silenceFromUs = nowUs;
                _sink.Send(buf.AsSpan(0, len));
                ArrayPool<byte>.Shared.Return(buf);
                _lastSendUs = nowUs;
                _nextSendUs = nowUs + SpacingUs;
            }

            // Nothing to say for a while: an empty datagram keeps the device's picture of
            // the link alive and doubles as a probe, so a lost tail of a burst is noticed
            // by the timer instead of waiting for the next frame.
            if (_queue.Count == 0 && _filmQueue.Count == 0 && nowUs - _lastSendUs >= KeepaliveUs && _inflight < limit + 2)
                SendEmpty(nowUs);
            _wasBusy = _queue.Count + _filmQueue.Count > 0;
            return _wasBusy;
        }
    }

    private void SendEmpty(long nowUs)
    {
        uint seq = _nextSeq++;
        Span<byte> b = stackalloc byte[Proto.DgHeaderBytes];
        b[0] = Proto.DgData;
        b[1] = 0;
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(2, 2), _session);
        BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(4, 4), seq);
        b[8] = 0;

        int slot = (int)(seq & (Ring - 1));
        _dg[slot] = new Dg { Seq = seq, State = St.InFlight, SentUs = nowUs };
        Array.Clear(_dgTiles, slot * TileWords, TileWords);
        _inflight++;
        SentDatagrams++;
        SentBytes += b.Length;
        if (_silenceFromUs < 0) _silenceFromUs = nowUs;
        _sink.Send(b);
        _lastSendUs = nowUs;
    }

    // ---------------------------------------------------------------- acknowledgements

    public void OnAck(ReadOnlySpan<byte> pkt, long nowUs)
    {
        if (pkt.Length < Proto.DgAckBytes || pkt[0] != Proto.DgAck) return;
        if (BinaryPrimitives.ReadUInt16LittleEndian(pkt.Slice(2, 2)) != _session) return;
        uint highest = BinaryPrimitives.ReadUInt32LittleEndian(pkt.Slice(4, 4));
        uint bitmap = BinaryPrimitives.ReadUInt32LittleEndian(pkt.Slice(8, 4));

        lock (_lock)
        {
            AckCount++;
            _lastAckUs = nowUs;
            PanelFps10 = BinaryPrimitives.ReadUInt16LittleEndian(pkt.Slice(12, 2));
            PanelBlitMs = BinaryPrimitives.ReadUInt16LittleEndian(pkt.Slice(14, 2));
            PanelFree = pkt[16];
            PanelDrops += pkt[17];

            if (highest != 0 && Known(highest)) Settle(highest, nowUs, sample: true);
            for (int k = 0; k < 32; k++)
            {
                if ((bitmap >> k & 1) == 0) continue;
                uint s = highest - 1 - (uint)k;
                if (s != 0 && Known(s)) Settle(s, nowUs, sample: false);
            }

            // Packet-threshold loss: an outstanding datagram three or more behind an
            // acknowledged one has been overtaken, not just delayed - but only once it has
            // also been out longer than a round trip, because datagrams sent 0.7 ms apart
            // routinely swap places under jitter (the time threshold of QUIC's detector).
            // The bitmap only reaches 32 back, so older ones are lost as well.
            for (uint s = _oldest; s != _nextSeq && (int)(highest - s) >= 3; s++)
            {
                ref Dg d = ref _dg[s & (Ring - 1)];
                if (d.State == St.InFlight && d.Seq == s && nowUs - d.SentUs >= _srtt + _rttvar) MarkLost(s, nowUs);
            }
            Advance();

            // The silence clock restarts from this acknowledgement if anything is still out.
            _silenceFromUs = _inflight > 0 ? nowUs : -1;
        }
    }

    private bool Known(uint seq) => (int)(_nextSeq - seq) > 0 && (int)(seq - _oldest) >= -Ring + 1 && _dg[seq & (Ring - 1)].Seq == seq;

    private void Settle(uint seq, long nowUs, bool sample)
    {
        ref Dg d = ref _dg[seq & (Ring - 1)];
        switch (d.State)
        {
            case St.InFlight:
                d.State = St.Acked;
                if (!d.Film) _inflight--;
                AckedDatagrams++;
                _lossEwma -= LossAlpha * _lossEwma;
                if (sample) AddRtt(nowUs - d.SentUs);
                _cwnd = Math.Min(MaxCwnd, _cwnd + 1.0 / _cwnd);
                break;
            case St.Lost:
                // Its tiles were already queued again (a wasted resend, nothing worse), and it
                // was not a loss after all: take it back out of the loss share, so a jittery
                // link cannot throttle the stream through false alarms.
                d.State = St.Acked;
                SpuriousLosses++;
                _lossEwma = Math.Max(0, _lossEwma - LossAlpha * (1 - _lossEwma));
                break;
        }
    }

    private void AddRtt(long r)
    {
        if (!_haveRtt) { _srtt = r; _rttvar = r / 2; _haveRtt = true; return; }
        _rttvar = (3 * _rttvar + Math.Abs(_srtt - r)) / 4;
        _srtt = (7 * _srtt + r) / 8;
    }

    private void CheckTimeouts(long nowUs)
    {
        long rto = Rto;
        for (uint s = _oldest; s != _nextSeq; s++)
        {
            ref Dg d = ref _dg[s & (Ring - 1)];
            if (d.Seq == s && d.State == St.InFlight && nowUs - d.SentUs > rto) MarkLost(s, nowUs);
        }
        Advance();
    }

    private void Advance()
    {
        while (_oldest != _nextSeq && _dg[_oldest & (Ring - 1)].State is St.Acked or St.Lost or St.Free)
            _oldest++;
    }

    private void MarkLost(uint seq, long nowUs)
    {
        ref Dg d = ref _dg[seq & (Ring - 1)];
        if (d.State != St.InFlight) return;
        d.State = St.Lost;
        if (!d.Film) _inflight--;
        else if (d.Band < 32) _filmLost |= 1u << d.Band;
        LostDatagrams++;

        int baseWord = (int)(seq & (Ring - 1)) * TileWords;
        for (int w = 0; w < TileWords; w++)
        {
            ulong bits = _dgTiles[baseWord + w];
            while (bits != 0)
            {
                int t = w * 64 + BitOperations.TrailingZeroCount(bits);
                bits &= bits - 1;
                if (_carrier[t] == seq) { _forced[t] = true; ResentTiles++; }
            }
        }

        // No rate cut here: see LossAlpha. The tiles are already marked; the rate reacts to how
        // *often* datagrams are lost, in Pump.
        _lossEwma += LossAlpha * (1 - _lossEwma);
    }

    // ---------------------------------------------------------------- health

    /// <summary>
    /// No acknowledgement for 3 s although something was sent since (a firewall dropping
    /// the device's UDP, or a device that lost the plot): the caller falls back to TCP.
    /// </summary>
    public bool IsFailed(long nowUs)
    {
        lock (_lock)
        {
            if (AckCount == 0) return nowUs - _startUs > 3_000_000;
            return _lastSendUs > _lastAckUs && nowUs - _lastAckUs > 3_000_000;
        }
    }

    /// <summary>
    /// How long the device has been silent although it owes an acknowledgement: time since the
    /// last acknowledgement (or since the first datagram sent after it), 0 when nothing is outstanding.
    /// This is the server's view of a stutter; it spans a whole outage, where the age of a single
    /// datagram is cut short each time the timer declares that datagram lost.
    /// </summary>
    public long AckSilenceUs(long nowUs)
    {
        lock (_lock) return _silenceFromUs < 0 ? 0 : nowUs - _silenceFromUs;
    }

    /// <summary>Age of the oldest datagram nobody has acknowledged yet: the visible stutter, seen from the server.</summary>
    public long OldestInflightAgeUs(long nowUs)
    {
        lock (_lock)
        {
            for (uint s = _oldest; s != _nextSeq; s++)
            {
                ref Dg d = ref _dg[s & (Ring - 1)];
                if (d.Seq == s && d.State == St.InFlight) return nowUs - d.SentUs;
            }
            return 0;
        }
    }

    public int InFlight { get { lock (_lock) return _inflight; } }
    public int Queued { get { lock (_lock) return _queue.Count + _filmQueue.Count; } }
}
