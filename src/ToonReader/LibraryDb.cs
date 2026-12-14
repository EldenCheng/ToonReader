using System.IO;
using Microsoft.Data.Sqlite;

namespace ToonReader;

/// <summary>阅读进度快照（UI 只持有它，不碰数据库）。</summary>
public sealed class ProgressSnapshot
{
    public long BookId;
    public long ChapterId;
    public int PageIndex;
    public float CanvasOffsetPx;
    public float ZoomScale = 1f;
    public int Mode;               // 0=条漫连续 1=页漫单页 2=页漫双页
    public string? Title;
    public string? ChapterLabel;
}

/// <summary>书库/进度持久化（SQLite 单文件 library.db，Schema 见系统设计.md 第 9 章）。
/// 线程原则：**所有数据库读写都在后台线程**，UI 线程只拿 ProgressSnapshot 快照；
/// 进度写入按 30 秒节流（决策 9 + 第 1.3 节红线：滚动回调零磁盘 IO）。</summary>
public sealed class LibraryDb : IDisposable
{
    private readonly string _dbPath;
    private readonly object _gate = new();
    private SqliteConnection? _conn;
    private ProgressSnapshot? _pending;    // 待落盘的进度（volatile 语义由 _gate 保证）
    private volatile bool _dirty;
    private Thread? _writer;
    private volatile bool _running;
    private double _lastFlushTs;
    private long _sessionWrites;

    public string DbPath => _dbPath;
    public long SessionWrites => Interlocked.Read(ref _sessionWrites);

    private LibraryDb(string path) { _dbPath = path; }

    /// <summary>打开（或创建）库并启动节流写线程。失败返回 null（进度功能降级，不影响阅读）。</summary>
    public static LibraryDb? Open(string? path = null)
    {
        try
        {
            var p = path ?? Path.Combine(AppPaths.DataDir, "library.db");
            var db = new LibraryDb(p);
            db.Init();
            return db;
        }
        catch (Exception ex)
        {
            Log.W($"LibraryDb 打开失败（进度功能降级）：{ex.Message}");
            return null;
        }
    }

    private void Init()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_dbPath))!);
        _conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
        }.ToString());
        _conn.Open();
        Exec("PRAGMA journal_mode=WAL;");
        Exec("PRAGMA synchronous=NORMAL;");
        Exec(@"CREATE TABLE IF NOT EXISTS Book(
                 id INTEGER PRIMARY KEY AUTOINCREMENT,
                 root_path TEXT UNIQUE,
                 title TEXT,
                 sort_title TEXT,
                 author TEXT,
                 cover_chapter_id INTEGER,
                 meta_json TEXT,
                 created_at TEXT NOT NULL,
                 updated_at TEXT NOT NULL);");
        Exec(@"CREATE TABLE IF NOT EXISTS Chapter(
                 id INTEGER PRIMARY KEY AUTOINCREMENT,
                 book_id INTEGER NOT NULL,
                 number REAL,
                 number_label TEXT,
                 title TEXT,
                 file_path TEXT NOT NULL,
                 entry_count INTEGER,
                 size_bytes INTEGER,
                 file_fingerprint TEXT,
                 sort_key TEXT,
                 UNIQUE(book_id, file_path));");
        Exec(@"CREATE TABLE IF NOT EXISTS ReadProgress(
                 book_id INTEGER PRIMARY KEY,
                 chapter_id INTEGER,
                 page_index INTEGER NOT NULL DEFAULT 0,
                 canvas_offset_px REAL NOT NULL DEFAULT 0,
                 zoom_scale REAL NOT NULL DEFAULT 1,
                 mode INTEGER NOT NULL DEFAULT 0,
                 updated_at TEXT NOT NULL);");
        Exec(@"CREATE TABLE IF NOT EXISTS Settings(key TEXT PRIMARY KEY, value TEXT);");
        Exec(@"CREATE TABLE IF NOT EXISTS ReadHistory(
                 book_id INTEGER PRIMARY KEY, last_read_at TEXT NOT NULL);");
        _running = true;
        _lastFlushTs = Environment.TickCount64;
        _writer = new Thread(WriterLoop) { IsBackground = true, Name = "LibraryDbWriter" };
        _writer.Start();
        Log.W($"LibraryDb 就绪 {_dbPath}");
    }

    private void Exec(string sql)
    {
        using var cmd = _conn!.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    // ---------- 写：节流 ----------

    /// <summary>提交最新进度快照（仅内存赋值，绝不写盘）。可在滚动回调里高频调用。</summary>
    public void PostProgress(ProgressSnapshot s)
    {
        lock (_gate) { _pending = s; _dirty = true; }
    }

    /// <summary>立即落盘（切书 / 关窗时调用）。</summary>
    public void Flush()
    {
        lock (_gate) { if (_pending is not null) { WriteProgress(_pending); _dirty = false; _lastFlushTs = Environment.TickCount64; } }
    }

    private void WriterLoop()
    {
        while (_running)
        {
            Thread.Sleep(500);
            try
            {
                bool due;
                lock (_gate)
                {
                    due = _dirty && Environment.TickCount64 - _lastFlushTs >= 30_000;
                    if (due && _pending is not null) { WriteProgress(_pending); _dirty = false; _lastFlushTs = Environment.TickCount64; }
                }
            }
            catch (Exception ex) { Log.W($"进度落盘失败：{ex.Message}"); }
        }
    }

    private void WriteProgress(ProgressSnapshot s)
    {
        if (_conn is null) return;
        lock (_conn)
        {
            try
            {
                using var cmd = _conn.CreateCommand();
                cmd.CommandText = @"INSERT INTO ReadProgress(book_id, chapter_id, page_index, canvas_offset_px, zoom_scale, mode, updated_at)
                                    VALUES($b,$c,$p,$o,$z,$m,$t)
                                    ON CONFLICT(book_id) DO UPDATE SET
                                      chapter_id=$c, page_index=$p, canvas_offset_px=$o, zoom_scale=$z, mode=$m, updated_at=$t;";
                cmd.Parameters.AddWithValue("$b", s.BookId);
                cmd.Parameters.AddWithValue("$c", s.ChapterId);
                cmd.Parameters.AddWithValue("$p", s.PageIndex);
                cmd.Parameters.AddWithValue("$o", s.CanvasOffsetPx);
                cmd.Parameters.AddWithValue("$z", s.ZoomScale);
                cmd.Parameters.AddWithValue("$m", s.Mode);
                cmd.Parameters.AddWithValue("$t", DateTime.UtcNow.ToString("O"));
                cmd.ExecuteNonQuery();

                using var h = _conn.CreateCommand();
                h.CommandText = @"INSERT INTO ReadHistory(book_id,last_read_at) VALUES($b,$t)
                                  ON CONFLICT(book_id) DO UPDATE SET last_read_at=$t;";
                h.Parameters.AddWithValue("$b", s.BookId);
                h.Parameters.AddWithValue("$t", DateTime.UtcNow.ToString("O"));
                h.ExecuteNonQuery();
                Interlocked.Increment(ref _sessionWrites);
            }
            catch (Exception ex) { Log.W($"进度写入失败：{ex.Message}"); }
        }
    }

    // ---------- 读/建档：后台线程调用 ----------

    /// <summary>建档或取回已有书/章 id（按 源路径 唯一）。</summary>
    public (long bookId, long chapterId, string? title) EnsureBook(string sourcePath, string? metaTitle, int entryCount, long sizeBytes, string? fingerprint)
    {
        if (_conn is null) throw new InvalidOperationException("LibraryDb 未打开");
        lock (_conn)
        {
            var now = DateTime.UtcNow.ToString("O");
            var title = metaTitle ?? Path.GetFileName(sourcePath);
            long bookId;
            using (var q = _conn.CreateCommand())
            {
                q.CommandText = "SELECT id, title FROM Book WHERE root_path=$p";
                q.Parameters.AddWithValue("$p", sourcePath);
                using var r = q.ExecuteReader();
                if (r.Read())
                {
                    bookId = r.GetInt64(0);
                    if (!string.IsNullOrEmpty(metaTitle) && r.IsDBNull(1) && metaTitle is not null)
                        Exec($"UPDATE Book SET updated_at='{now}' WHERE id={bookId}");
                }
                else
                {
                    bookId = 0;
                }
            }
            if (bookId == 0)
            {
                using var ins = _conn.CreateCommand();
                ins.CommandText = @"INSERT INTO Book(root_path,title,sort_title,created_at,updated_at)
                                    VALUES($p,$t,NULL,$now,$now); SELECT last_insert_rowid();";
                ins.Parameters.AddWithValue("$p", sourcePath);
                ins.Parameters.AddWithValue("$t", title);
                ins.Parameters.AddWithValue("$now", now);
                bookId = (long)(ins.ExecuteScalar() ?? 0L);
            }

            long chapterId;
            using (var q = _conn.CreateCommand())
            {
                q.CommandText = "SELECT id FROM Chapter WHERE book_id=$b AND file_path=$f";
                q.Parameters.AddWithValue("$b", bookId);
                q.Parameters.AddWithValue("$f", sourcePath);
                var got = q.ExecuteScalar();
                chapterId = got is null ? 0 : (long)got;
            }
            if (chapterId == 0)
            {
                using var ins = _conn.CreateCommand();
                ins.CommandText = @"INSERT INTO Chapter(book_id,number,number_label,title,file_path,entry_count,size_bytes,file_fingerprint,sort_key)
                                    VALUES($b,1,'第1话',$t,$f,$n,$s,$fp,'0001'); SELECT last_insert_rowid();";
                ins.Parameters.AddWithValue("$b", bookId);
                ins.Parameters.AddWithValue("$t", Path.GetFileNameWithoutExtension(sourcePath));
                ins.Parameters.AddWithValue("$f", sourcePath);
                ins.Parameters.AddWithValue("$n", entryCount);
                ins.Parameters.AddWithValue("$s", sizeBytes);
                ins.Parameters.AddWithValue("$fp", (object?)fingerprint ?? DBNull.Value);
                chapterId = (long)(ins.ExecuteScalar() ?? 0L);
            }
            else
            {
                using var upd = _conn.CreateCommand();
                upd.CommandText = "UPDATE Chapter SET entry_count=$n,size_bytes=$s,file_fingerprint=$fp WHERE id=$id";
                upd.Parameters.AddWithValue("$n", entryCount);
                upd.Parameters.AddWithValue("$s", sizeBytes);
                upd.Parameters.AddWithValue("$fp", (object?)fingerprint ?? DBNull.Value);
                upd.Parameters.AddWithValue("$id", chapterId);
                upd.ExecuteNonQuery();
            }
            return (bookId, chapterId, title);
        }
    }

    public ProgressSnapshot? LoadProgress(long bookId)
    {
        if (_conn is null) return null;
        lock (_conn)
        {
            using var q = _conn.CreateCommand();
            q.CommandText = "SELECT chapter_id,page_index,canvas_offset_px,zoom_scale,mode FROM ReadProgress WHERE book_id=$b";
            q.Parameters.AddWithValue("$b", bookId);
            using var r = q.ExecuteReader();
            if (!r.Read()) return null;
            return new ProgressSnapshot
            {
                BookId = bookId,
                ChapterId = r.GetInt64(0),
                PageIndex = r.GetInt32(1),
                CanvasOffsetPx = (float)r.GetDouble(2),
                ZoomScale = (float)r.GetDouble(3),
                Mode = r.GetInt32(4),
            };
        }
    }

    // ---------- 全局设置（键值 JSON） ----------

    public string? GetSetting(string key)
    {
        if (_conn is null) return null;
        lock (_conn)
        {
            using var q = _conn.CreateCommand();
            q.CommandText = "SELECT value FROM Settings WHERE key=$k";
            q.Parameters.AddWithValue("$k", key);
            return q.ExecuteScalar() as string;
        }
    }

    public void SetSetting(string key, string value)
    {
        if (_conn is null) return;
        lock (_conn)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "INSERT INTO Settings(key,value) VALUES($k,$v) ON CONFLICT(key) DO UPDATE SET value=$v;";
            cmd.Parameters.AddWithValue("$k", key);
            cmd.Parameters.AddWithValue("$v", value);
            cmd.ExecuteNonQuery();
        }
    }

    public void Dispose()
    {
        try { Flush(); } catch { }
        _running = false;
        try { _writer?.Join(1500); } catch { }
        lock (_conn ?? new object()) { try { _conn?.Dispose(); } catch { } _conn = null; }
    }
}
