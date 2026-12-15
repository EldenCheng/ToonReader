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
        // 阶段 2：分格结果按 章+页 缓存；决策按章缓存。文件指纹变化时读取端判失效。
        Exec(@"CREATE TABLE IF NOT EXISTS PanelCache(
                 chapter_id INTEGER NOT NULL,
                 page_index INTEGER NOT NULL,
                 gaps_json TEXT NOT NULL,
                 analyzed_at TEXT NOT NULL,
                 decision INTEGER NOT NULL DEFAULT 0,
                 PRIMARY KEY(chapter_id,page_index));");
        Exec(@"CREATE TABLE IF NOT EXISTS PanelModeDecision(
                 chapter_id INTEGER PRIMARY KEY,
                 decision INTEGER NOT NULL,
                 file_fingerprint TEXT,
                 updated_at TEXT NOT NULL);");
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

    // ---------- 自动分格缓存 ----------

    /// <summary>保存一章的全部分析结果与决策（0=未分析待确认 1=不适用 2=已启用 3=用户忽略）。
    /// 由分析后台线程调用；整批写入一个事务，避免半份缓存。</summary>
    public void SavePanelAnalysis(long chapterId, string fingerprint, int decision, List<PanelPageGaps> pages)
    {
        if (_conn is null) return;
        lock (_conn)
        {
            try
            {
                using var tx = _conn.BeginTransaction();
                var now = DateTime.UtcNow.ToString("O");
                using (var del = _conn.CreateCommand())
                {
                    del.Transaction = tx;
                    del.CommandText = "DELETE FROM PanelCache WHERE chapter_id=$c;";
                    del.Parameters.AddWithValue("$c", chapterId);
                    del.ExecuteNonQuery();
                }
                foreach (var pg in pages)
                {
                    using var ins = _conn.CreateCommand();
                    ins.Transaction = tx;
                    ins.CommandText = @"INSERT INTO PanelCache(chapter_id,page_index,gaps_json,analyzed_at,decision)
                                        VALUES($c,$p,$j,$t,$d);";
                    ins.Parameters.AddWithValue("$c", chapterId);
                    ins.Parameters.AddWithValue("$p", pg.PageIndex);
                    ins.Parameters.AddWithValue("$j", PanelAnalyzer.SerializePages(new List<PanelPageGaps> { pg }));
                    ins.Parameters.AddWithValue("$t", now);
                    ins.Parameters.AddWithValue("$d", decision);
                    ins.ExecuteNonQuery();
                }
                using (var dec = _conn.CreateCommand())
                {
                    dec.Transaction = tx;
                    dec.CommandText = @"INSERT INTO PanelModeDecision(chapter_id,decision,file_fingerprint,updated_at)
                                        VALUES($c,$d,$f,$t)
                                        ON CONFLICT(chapter_id) DO UPDATE SET
                                          decision=$d, file_fingerprint=$f, updated_at=$t;";
                    dec.Parameters.AddWithValue("$c", chapterId);
                    dec.Parameters.AddWithValue("$d", decision);
                    dec.Parameters.AddWithValue("$f", fingerprint);
                    dec.Parameters.AddWithValue("$t", now);
                    dec.ExecuteNonQuery();
                }
                tx.Commit();
            }
            catch (Exception ex) { Log.W($"分格缓存写入失败：{ex.Message}"); }
        }
    }

    /// <summary>读取一章缓存；文件指纹不符视作没有缓存（触发重分析）。
    /// 旧检测算法生成的缓存仍返回决策和旧间隙，但 NeedsRescan=true，调用方不得再用旧间隙建格。</summary>
    public PanelCacheRecord? LoadPanelCache(long chapterId, string fingerprint)
    {
        if (_conn is null) return null;
        lock (_conn)
        {
            try
            {
                int decision = 0;
                string? dbFp = null;
                using (var d = _conn.CreateCommand())
                {
                    d.CommandText = "SELECT decision,file_fingerprint FROM PanelModeDecision WHERE chapter_id=$c;";
                    d.Parameters.AddWithValue("$c", chapterId);
                    using var r = d.ExecuteReader();
                    if (r.Read())
                    {
                        decision = r.GetInt32(0);
                        dbFp = r.IsDBNull(1) ? null : r.GetString(1);
                    }
                }
                if (dbFp != fingerprint) return null;

                var pages = new List<PanelPageGaps>();
                using (var q = _conn.CreateCommand())
                {
                    q.CommandText = "SELECT gaps_json FROM PanelCache WHERE chapter_id=$c ORDER BY page_index;";
                    q.Parameters.AddWithValue("$c", chapterId);
                    using var r = q.ExecuteReader();
                    while (r.Read())
                    {
                        var one = PanelAnalyzer.DeserializePages(r.GetString(0));
                        if (one is not null) pages.AddRange(one);
                    }
                }
                if (pages.Count == 0) return null;
                return new PanelCacheRecord
                {
                    Fingerprint = dbFp,
                    Decision = decision,
                    NeedsRescan = !PanelAnalyzer.PagesAreCurrent(pages),
                    Pages = pages,
                };
            }
            catch (Exception ex)
            {
                Log.W($"分格缓存读取失败：{ex.Message}");
                return null;
            }
        }
    }

    /// <summary>只更新某章的用户决策（分析结果沿用缓存）。</summary>
    public void SetPanelDecision(long chapterId, string fingerprint, int decision)
    {
        if (_conn is null) return;
        lock (_conn)
        {
            try
            {
                using var cmd = _conn.CreateCommand();
                cmd.CommandText = @"INSERT INTO PanelModeDecision(chapter_id,decision,file_fingerprint,updated_at)
                                    VALUES($c,$d,$f,$t)
                                    ON CONFLICT(chapter_id) DO UPDATE SET
                                      decision=$d, file_fingerprint=$f, updated_at=$t;
                                    UPDATE PanelCache SET decision=$d WHERE chapter_id=$c;";
                cmd.Parameters.AddWithValue("$c", chapterId);
                cmd.Parameters.AddWithValue("$d", decision);
                cmd.Parameters.AddWithValue("$f", fingerprint);
                cmd.Parameters.AddWithValue("$t", DateTime.UtcNow.ToString("O"));
                cmd.ExecuteNonQuery();
            }
            catch (Exception ex) { Log.W($"分格决策写入失败：{ex.Message}"); }
        }
    }

    /// <summary>清空分格缓存与决策；chapterId 为 null 时清全部。设置面板的“重新分析”入口。</summary>
    public void ClearPanelCache(long? chapterId = null)
    {
        if (_conn is null) return;
        lock (_conn)
        {
            try
            {
                using var cmd = _conn.CreateCommand();
                if (chapterId is { } c)
                {
                    cmd.CommandText = "DELETE FROM PanelCache WHERE chapter_id=$c; DELETE FROM PanelModeDecision WHERE chapter_id=$c;";
                    cmd.Parameters.AddWithValue("$c", c);
                }
                else
                {
                    cmd.CommandText = "DELETE FROM PanelCache; DELETE FROM PanelModeDecision;";
                }
                cmd.ExecuteNonQuery();
            }
            catch (Exception ex) { Log.W($"分格缓存清理失败：{ex.Message}"); }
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
