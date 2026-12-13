using System.Runtime.InteropServices;
using System.Text;

namespace CydMonitor;

/// <summary>
/// APRSBox's database, read only (13.12.2026, the APRS screen): Windows' own SQLite (winsqlite3.dll,
/// in every Windows 10/11, so no package). Opened read-only with query_only on top: this server never
/// writes there. Every statement is finalized before the next one runs, so no read transaction is left
/// open (APRSBox writes the same file all the time, in WAL mode: an open reader would hold its WAL back).
/// </summary>
internal sealed class AprsDb : IDisposable
{
    private const string Lib = "winsqlite3.dll";
    private const int OpenReadOnly = 0x1, Row = 100, Done = 101, TypeInt = 1, TypeFloat = 2, TypeNull = 5;
    private static readonly IntPtr Transient = new(-1);

    [DllImport(Lib)] private static extern int sqlite3_open_v2(byte[] filename, out IntPtr db, int flags, IntPtr vfs);
    [DllImport(Lib)] private static extern int sqlite3_close_v2(IntPtr db);
    [DllImport(Lib)] private static extern int sqlite3_busy_timeout(IntPtr db, int ms);
    [DllImport(Lib)] private static extern int sqlite3_prepare_v2(IntPtr db, byte[] sql, int nByte, out IntPtr stmt, IntPtr tail);
    [DllImport(Lib)] private static extern int sqlite3_step(IntPtr stmt);
    [DllImport(Lib)] private static extern int sqlite3_finalize(IntPtr stmt);
    [DllImport(Lib)] private static extern int sqlite3_column_count(IntPtr stmt);
    [DllImport(Lib)] private static extern int sqlite3_column_type(IntPtr stmt, int i);
    [DllImport(Lib)] private static extern IntPtr sqlite3_column_text(IntPtr stmt, int i);
    [DllImport(Lib)] private static extern int sqlite3_column_bytes(IntPtr stmt, int i);
    [DllImport(Lib)] private static extern long sqlite3_column_int64(IntPtr stmt, int i);
    [DllImport(Lib)] private static extern double sqlite3_column_double(IntPtr stmt, int i);
    [DllImport(Lib)] private static extern int sqlite3_bind_text(IntPtr stmt, int i, byte[] text, int n, IntPtr destructor);
    [DllImport(Lib)] private static extern int sqlite3_bind_int64(IntPtr stmt, int i, long v);
    [DllImport(Lib)] private static extern int sqlite3_bind_double(IntPtr stmt, int i, double v);
    [DllImport(Lib)] private static extern IntPtr sqlite3_errmsg(IntPtr db);

    private IntPtr _db;

    private AprsDb(IntPtr db) => _db = db;

    /// <summary>The database file opened read-only; null (and why) when it cannot be.</summary>
    public static AprsDb? Open(string path, out string? error)
    {
        error = null;
        if (!File.Exists(path)) { error = "brak bazy APRSBox"; return null; }
        try
        {
            int rc = sqlite3_open_v2(Utf8(path), out var db, OpenReadOnly, IntPtr.Zero);
            if (rc != 0)
            {
                error = db != IntPtr.Zero ? Marshal.PtrToStringUTF8(sqlite3_errmsg(db)) : $"kod {rc}";
                if (db != IntPtr.Zero) sqlite3_close_v2(db);
                return null;
            }
            sqlite3_busy_timeout(db, 1500);
            var d = new AprsDb(db);
            d.Rows("PRAGMA query_only=1");
            return d;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            error = "brak winsqlite3.dll";
            return null;
        }
    }

    /// <summary>The rows of a query: each value a string, a long, a double or null. Arguments go as ?1, ?2...</summary>
    public List<object?[]> Rows(string sql, params object?[] args)
    {
        var rows = new List<object?[]>();
        if (_db == IntPtr.Zero) return rows;
        if (sqlite3_prepare_v2(_db, Utf8(sql), -1, out var st, IntPtr.Zero) != 0 || st == IntPtr.Zero)
            throw new InvalidOperationException(Marshal.PtrToStringUTF8(sqlite3_errmsg(_db)) ?? "błąd zapytania");
        try
        {
            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case null: break;
                    case long l: sqlite3_bind_int64(st, i + 1, l); break;
                    case int n: sqlite3_bind_int64(st, i + 1, n); break;
                    case double d: sqlite3_bind_double(st, i + 1, d); break;
                    default: { var b = Encoding.UTF8.GetBytes(args[i]!.ToString()!); sqlite3_bind_text(st, i + 1, b, b.Length, Transient); break; }
                }
            }
            int cols = sqlite3_column_count(st);
            while (true)
            {
                int rc = sqlite3_step(st);
                if (rc == Done) break;
                if (rc != Row) throw new InvalidOperationException(Marshal.PtrToStringUTF8(sqlite3_errmsg(_db)) ?? $"kod {rc}");
                var row = new object?[cols];
                for (int c = 0; c < cols; c++)
                {
                    row[c] = sqlite3_column_type(st, c) switch
                    {
                        TypeNull => null,
                        TypeInt => sqlite3_column_int64(st, c),
                        TypeFloat => sqlite3_column_double(st, c),
                        _ => Text(st, c),
                    };
                }
                rows.Add(row);
            }
        }
        finally { sqlite3_finalize(st); }
        return rows;
    }

    private static string Text(IntPtr st, int c)
    {
        IntPtr p = sqlite3_column_text(st, c);
        int n = sqlite3_column_bytes(st, c);
        return p == IntPtr.Zero || n <= 0 ? "" : Marshal.PtrToStringUTF8(p, n);
    }

    private static byte[] Utf8(string s)
    {
        var b = Encoding.UTF8.GetBytes(s);
        Array.Resize(ref b, b.Length + 1);   // the terminating zero
        return b;
    }

    public void Dispose()
    {
        if (_db != IntPtr.Zero) { sqlite3_close_v2(_db); _db = IntPtr.Zero; }
    }
}
