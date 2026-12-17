using System.IO;
using System.Globalization;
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
                 updated_at TEXT NOT NULL,
                 in_library INTEGER NOT NULL DEFAULT 0,
                 cover_is_custom INTEGER NOT NULL DEFAULT 0);");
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
                 is_source INTEGER NOT NULL DEFAULT 0,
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
        Exec(@"CREATE TABLE IF NOT EXISTS Bookmark(
                 id INTEGER PRIMARY KEY AUTOINCREMENT,
                 book_id INTEGER NOT NULL,
                 chapter_id INTEGER NOT NULL DEFAULT 0,
                 chapter_label TEXT,
                 chapter_title TEXT,
                 page_in_chapter INTEGER NOT NULL DEFAULT 0,
                 global_page_index INTEGER NOT NULL DEFAULT 0,
                 chapter_page_count INTEGER NOT NULL DEFAULT 0,
                 note TEXT,
                 thumb_file TEXT,
                 created_at TEXT NOT NULL,
                 updated_at TEXT NOT NULL);");
        Exec("CREATE INDEX IF NOT EXISTS IX_Bookmark_Book ON Bookmark(book_id);");
        Exec("CREATE INDEX IF NOT EXISTS IX_Bookmark_Chapter ON Bookmark(chapter_id);");
        MigrateSchema();
        CleanupOrphanData(pruneDirectOpenDays: 30);
        _running = true;
        _lastFlushTs = Environment.TickCount64;
        _writer = new Thread(WriterLoop) { IsBackground = true, Name = "LibraryDbWriter" };
        _writer.Start();
        Log.W($"LibraryDb 就绪 {_dbPath}");
    }

    /// <summary>阶段 3：旧库的每一章都是"自动打开源"生成的容器章。把它们标成隐藏源章并挪走 file_path，
    /// 这样以后手工建档的真实章不会撞 UNIQUE(book_id,file_path)；章 id 不变，旧进度与分格缓存继续有效。</summary>
    private void MigrateSchema()
    {
        bool addInLibrary = !ColumnExists("Book", "in_library");
        bool addIsSource = !ColumnExists("Chapter", "is_source");
        bool addCoverCustom = !ColumnExists("Book", "cover_is_custom");
        if (!addInLibrary && !addIsSource && !addCoverCustom)
        {
            SetSchemaVersion(4);
            return;
        }

        using var tx = _conn!.BeginTransaction();
        if (addInLibrary)
        {
            using var a = _conn.CreateCommand();
            a.Transaction = tx;
            a.CommandText = "ALTER TABLE Book ADD COLUMN in_library INTEGER NOT NULL DEFAULT 0;";
            a.ExecuteNonQuery();
        }
        if (addIsSource)
        {
            using (var a = _conn.CreateCommand())
            {
                a.Transaction = tx;
                a.CommandText = "ALTER TABLE Chapter ADD COLUMN is_source INTEGER NOT NULL DEFAULT 0;";
                a.ExecuteNonQuery();
            }
            var legacy = new List<(long Id, long BookId)>();
            using (var q = _conn.CreateCommand())
            {
                q.Transaction = tx;
                q.CommandText = "SELECT id,book_id FROM Chapter;";
                using var r = q.ExecuteReader();
                while (r.Read()) legacy.Add((r.GetInt64(0), r.GetInt64(1)));
            }
            foreach (var (id, bookId) in legacy)
            {
                using var u = _conn.CreateCommand();
                u.Transaction = tx;
                u.CommandText = "UPDATE Chapter SET is_source=1, file_path=$p WHERE id=$id;";
                u.Parameters.AddWithValue("$p", SourceMarker(bookId));
                u.Parameters.AddWithValue("$id", id);
                u.ExecuteNonQuery();
            }
        }
        if (addCoverCustom)
        {
            using var a = _conn.CreateCommand();
            a.Transaction = tx;
            a.CommandText = "ALTER TABLE Book ADD COLUMN cover_is_custom INTEGER NOT NULL DEFAULT 0;";
            a.ExecuteNonQuery();
        }
        using (var v = _conn.CreateCommand())
        {
            v.Transaction = tx;
            v.CommandText = "PRAGMA user_version=4;";
            v.ExecuteNonQuery();
        }
        tx.Commit();
    }

    private void SetSchemaVersion(int version)
    {
        using var v = _conn!.CreateCommand();
        v.CommandText = $"PRAGMA user_version={version};";
        v.ExecuteNonQuery();
    }

    private bool ColumnExists(string table, string column)
    {
        using var q = _conn!.CreateCommand();
        q.CommandText = $"PRAGMA table_info({table});";
        using var r = q.ExecuteReader();
        while (r.Read())
        {
            if (string.Equals(r.GetString(1), column, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static string SourceMarker(long bookId) =>
        "\u0001src:" + bookId.ToString(CultureInfo.InvariantCulture);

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
            string fallback = Directory.Exists(sourcePath)
                ? LibraryScanner.InLibraryFolderTitle(sourcePath)
                : Path.GetFileNameWithoutExtension(sourcePath);
            if (string.IsNullOrWhiteSpace(fallback)) fallback = Path.GetFileName(sourcePath);
            string title = fallback;
            long bookId = 0;
            bool titleMissing = false;
            using (var q = _conn.CreateCommand())
            {
                q.CommandText = "SELECT id, title FROM Book WHERE root_path=$p COLLATE NOCASE LIMIT 1;";
                q.Parameters.AddWithValue("$p", sourcePath);
                using var r = q.ExecuteReader();
                if (r.Read())
                {
                    bookId = r.GetInt64(0);
                    if (!r.IsDBNull(1) && !string.IsNullOrWhiteSpace(r.GetString(1))) title = r.GetString(1)!;
                    else
                    {
                        titleMissing = true;
                        if (!string.IsNullOrWhiteSpace(metaTitle)) title = metaTitle!;
                    }
                }
            }
            if (bookId == 0)
            {
                if (!string.IsNullOrWhiteSpace(metaTitle)) title = metaTitle!;
                using var ins = _conn.CreateCommand();
                ins.CommandText = @"INSERT INTO Book(root_path,title,sort_title,created_at,updated_at)
                                    VALUES($p,$t,NULL,$now,$now); SELECT last_insert_rowid();";
                ins.Parameters.AddWithValue("$p", sourcePath);
                ins.Parameters.AddWithValue("$t", title);
                ins.Parameters.AddWithValue("$now", now);
                bookId = (long)(ins.ExecuteScalar() ?? 0L);
            }
            else
            {
                using var upd = _conn.CreateCommand();
                upd.CommandText = titleMissing
                    ? "UPDATE Book SET title=$t,sort_title=$t,updated_at=$now WHERE id=$id;"
                    : "UPDATE Book SET updated_at=$now WHERE id=$id;";
                if (titleMissing)
                {
                    upd.Parameters.AddWithValue("$t", title);
                    upd.Parameters.AddWithValue("$now", now);
                    upd.Parameters.AddWithValue("$id", bookId);
                }
                else
                {
                    upd.Parameters.AddWithValue("$now", now);
                    upd.Parameters.AddWithValue("$id", bookId);
                }
                upd.ExecuteNonQuery();
            }

            long chapterId = EnsureSourceChapterUnlocked(bookId, title, entryCount, sizeBytes, fingerprint);
            return (bookId, chapterId, title);
        }
    }

    /// <summary>取（没有就建）书的隐藏源章。书库阅读时的进度/分格缓存都锚定它，
    /// 真实章节的增删改不会让源章 id 变化。</summary>
    public long EnsureSourceChapter(long bookId, string title, int entryCount, long sizeBytes, string? fingerprint)
    {
        if (_conn is null) throw new InvalidOperationException("LibraryDb 未打开");
        lock (_conn) return EnsureSourceChapterUnlocked(bookId, title, entryCount, sizeBytes, fingerprint);
    }

    private long EnsureSourceChapterUnlocked(long bookId, string title, int entryCount, long sizeBytes, string? fingerprint)
    {
        long chapterId = 0;
        using (var q = _conn!.CreateCommand())
        {
            q.CommandText = "SELECT id FROM Chapter WHERE book_id=$b AND is_source=1 ORDER BY id LIMIT 1;";
            q.Parameters.AddWithValue("$b", bookId);
            var got = q.ExecuteScalar();
            chapterId = got is null ? 0 : (long)got;
        }
        if (chapterId == 0)
        {
            using var ins = _conn.CreateCommand();
            ins.CommandText = @"INSERT INTO Chapter(book_id,number,number_label,title,file_path,entry_count,size_bytes,file_fingerprint,sort_key,is_source)
                                VALUES($b,1,NULL,$t,$f,$n,$s,$fp,'0000',1); SELECT last_insert_rowid();";
            ins.Parameters.AddWithValue("$b", bookId);
            ins.Parameters.AddWithValue("$t", string.IsNullOrWhiteSpace(title) ? "整本" : title);
            ins.Parameters.AddWithValue("$f", SourceMarker(bookId));
            ins.Parameters.AddWithValue("$n", entryCount);
            ins.Parameters.AddWithValue("$s", sizeBytes);
            ins.Parameters.AddWithValue("$fp", (object?)fingerprint ?? DBNull.Value);
            chapterId = (long)(ins.ExecuteScalar() ?? 0L);
        }
        else
        {
            using var upd = _conn.CreateCommand();
            upd.CommandText = "UPDATE Chapter SET entry_count=$n,size_bytes=$s,file_fingerprint=$fp WHERE id=$id;";
            upd.Parameters.AddWithValue("$n", entryCount);
            upd.Parameters.AddWithValue("$s", sizeBytes);
            upd.Parameters.AddWithValue("$fp", (object?)fingerprint ?? DBNull.Value);
            upd.Parameters.AddWithValue("$id", chapterId);
            upd.ExecuteNonQuery();
        }
        return chapterId;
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

    // ---------- 阶段 3：书库 ----------

    private sealed class BookBaseRow
    {
        public long Id;
        public string? RootPath;
        public string? Title;
        public string? Author;
        public string? MetaJson;
        public long? CoverChapterId;
        public bool InLibrary;
        public bool CoverIsCustom;
        public string? CreatedAt;
        public string? UpdatedAt;
        public string? ProgressUpdatedAt;
        public string? HistoryAt;
        public ProgressSnapshot? Progress;
    }

    private static string NowIso() => DateTime.UtcNow.ToString("O");

    private static DateTime? ParseDbTime(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        return DateTime.TryParse(text, CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind, out var dt) ? dt : null;
    }

    private static LibraryBookRow ReadBookRow(SqliteDataReader r) => new()
    {
        Id = r.GetInt64(0),
        RootPath = r.IsDBNull(1) ? null : r.GetString(1),
        Title = r.IsDBNull(2) ? "" : r.GetString(2),
        Author = r.IsDBNull(3) ? null : r.GetString(3),
        MetaJson = r.IsDBNull(4) ? null : r.GetString(4),
        CoverChapterId = r.IsDBNull(5) ? null : r.GetInt64(5),
        InLibrary = !r.IsDBNull(6) && r.GetInt64(6) != 0,
        CreatedAt = r.IsDBNull(7) ? null : r.GetString(7),
        UpdatedAt = r.IsDBNull(8) ? null : r.GetString(8),
        CoverIsCustom = !r.IsDBNull(9) && r.GetInt64(9) != 0,
    };

    private const string BookRowSelect =
        "SELECT id,root_path,title,author,meta_json,cover_chapter_id,in_library,created_at,updated_at,cover_is_custom FROM Book";

    public LibraryBookRow? FindBookByRootPath(string rootPath)
    {
        if (_conn is null) return null;
        lock (_conn)
        {
            using var q = _conn.CreateCommand();
            q.CommandText = BookRowSelect + " WHERE root_path=$p COLLATE NOCASE LIMIT 1;";
            q.Parameters.AddWithValue("$p", rootPath);
            using var r = q.ExecuteReader();
            return r.Read() ? ReadBookRow(r) : null;
        }
    }

    public LibraryBookRow? GetBook(long bookId)
    {
        if (_conn is null) return null;
        lock (_conn)
        {
            using var q = _conn.CreateCommand();
            q.CommandText = BookRowSelect + " WHERE id=$id LIMIT 1;";
            q.Parameters.AddWithValue("$id", bookId);
            using var r = q.ExecuteReader();
            return r.Read() ? ReadBookRow(r) : null;
        }
    }

    /// <summary>新建一本"手工入库"（in_library=1）的书。rootPath 可为 null（多压缩包拼的无目录书）。</summary>
    public long CreateLibraryBook(string? rootPath, string title, string? author, string? metaJson, bool inLibrary = true)
    {
        if (_conn is null) throw new InvalidOperationException("LibraryDb 未打开");
        lock (_conn)
        {
            var now = NowIso();
            string finalTitle = string.IsNullOrWhiteSpace(title) ? "未命名" : title.Trim();
            using var ins = _conn.CreateCommand();
            ins.CommandText = @"INSERT INTO Book(root_path,title,sort_title,author,meta_json,created_at,updated_at,in_library)
                                VALUES($p,$t,$t,$a,$m,$now,$now,$inlib); SELECT last_insert_rowid();";
            ins.Parameters.AddWithValue("$p", (object?)rootPath ?? DBNull.Value);
            ins.Parameters.AddWithValue("$t", finalTitle);
            ins.Parameters.AddWithValue("$a", (object?)author ?? DBNull.Value);
            ins.Parameters.AddWithValue("$m", (object?)metaJson ?? DBNull.Value);
            ins.Parameters.AddWithValue("$now", now);
            ins.Parameters.AddWithValue("$inlib", inLibrary ? 1 : 0);
            return (long)(ins.ExecuteScalar() ?? 0L);
        }
    }

    public void UpdateBookInfo(long bookId, string title, string? author, string? metaJson)
    {
        if (_conn is null) return;
        lock (_conn)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = @"UPDATE Book SET title=$t,sort_title=$t,author=$a,meta_json=$m,updated_at=$now
                                WHERE id=$id;";
            cmd.Parameters.AddWithValue("$t", title);
            cmd.Parameters.AddWithValue("$a", (object?)author ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$m", (object?)metaJson ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$now", NowIso());
            cmd.Parameters.AddWithValue("$id", bookId);
            cmd.ExecuteNonQuery();
        }
    }

    public void MarkBookInLibrary(long bookId)
    {
        if (_conn is null) return;
        lock (_conn)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "UPDATE Book SET in_library=1, updated_at=$now WHERE id=$id;";
            cmd.Parameters.AddWithValue("$now", NowIso());
            cmd.Parameters.AddWithValue("$id", bookId);
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>某个真实章是否已属于书库里的书（手工多选压缩包时查重用）。0=不在书库。</summary>
    public long FindLibraryBookContainingChapter(string filePath)
    {
        if (_conn is null) return 0;
        lock (_conn)
        {
            using var q = _conn.CreateCommand();
            q.CommandText = @"SELECT b.id FROM Chapter c JOIN Book b ON b.id=c.book_id
                                WHERE c.is_source=0 AND b.in_library=1 AND c.file_path=$p COLLATE NOCASE LIMIT 1;";
            q.Parameters.AddWithValue("$p", filePath);
            var got = q.ExecuteScalar();
            return got is null || got is DBNull ? 0 : (long)got;
        }
    }

    /// <summary>把扫描出来的有序章节同步进 Chapter（is_source=0）：按路径 upsert（保留旧章 id），
    /// 删除本次扫描不再存在的章；再把 cover_chapter_id 指向第一章。返回第一章 id。</summary>
    public long SyncLibraryChapters(long bookId, IReadOnlyList<ScannedChapter> chapters)
    {
        if (_conn is null) throw new InvalidOperationException("LibraryDb 未打开");
        if (chapters.Count == 0) throw new InvalidOperationException("没有可入库的章节");
        lock (_conn)
        {
            using var tx = _conn.BeginTransaction();
            try
            {
                var existing = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                using (var q = _conn.CreateCommand())
                {
                    q.Transaction = tx;
                    q.CommandText = "SELECT id,file_path FROM Chapter WHERE book_id=$b AND is_source=0;";
                    q.Parameters.AddWithValue("$b", bookId);
                    using var r = q.ExecuteReader();
                    while (r.Read()) existing[r.GetString(1)] = r.GetInt64(0);
                }

                long sourceId;
                using (var q = _conn.CreateCommand())
                {
                    q.Transaction = tx;
                    q.CommandText = "SELECT id FROM Chapter WHERE book_id=$b AND is_source=1 ORDER BY id LIMIT 1;";
                    q.Parameters.AddWithValue("$b", bookId);
                    var got = q.ExecuteScalar();
                    sourceId = got is null || got is DBNull ? 0 : (long)got;
                }

                int order = 1;
                foreach (var ch in chapters)
                {
                    string sortKey = order.ToString("D8", CultureInfo.InvariantCulture);
                    order++;
                    if (existing.Remove(ch.FilePath, out long id))
                    {
                        using var upd = _conn.CreateCommand();
                        upd.Transaction = tx;
                        upd.CommandText = @"UPDATE Chapter SET number=$n,number_label=$l,title=$t,file_path=$f,
                                              entry_count=$e,size_bytes=$s,file_fingerprint=$fp,sort_key=$k,is_source=0
                                            WHERE id=$id;";
                        upd.Parameters.AddWithValue("$id", id);
                        BindScannedChapter(upd, ch, sortKey);
                        upd.ExecuteNonQuery();
                    }
                    else
                    {
                        using var ins = _conn.CreateCommand();
                        ins.Transaction = tx;
                        ins.CommandText = @"INSERT INTO Chapter(book_id,number,number_label,title,file_path,
                                              entry_count,size_bytes,file_fingerprint,sort_key,is_source)
                                            VALUES($b,$n,$l,$t,$f,$e,$s,$fp,$k,0);";
                        ins.Parameters.AddWithValue("$b", bookId);
                        BindScannedChapter(ins, ch, sortKey);
                        ins.ExecuteNonQuery();
                    }
                }

                foreach (var (_, id) in existing)
                {
                    if (sourceId != 0)
                    {
                        using var fix = _conn.CreateCommand();
                        fix.Transaction = tx;
                        fix.CommandText = "UPDATE ReadProgress SET chapter_id=$src WHERE book_id=$b AND chapter_id=$old;";
                        fix.Parameters.AddWithValue("$src", sourceId);
                        fix.Parameters.AddWithValue("$b", bookId);
                        fix.Parameters.AddWithValue("$old", id);
                        fix.ExecuteNonQuery();
                    }
                    DeleteChapterAuxUnlocked(tx, id);
                    using var del = _conn.CreateCommand();
                    del.Transaction = tx;
                    del.CommandText = "DELETE FROM Chapter WHERE id=$id;";
                    del.Parameters.AddWithValue("$id", id);
                    del.ExecuteNonQuery();
                }

                long firstId;
                using (var q = _conn.CreateCommand())
                {
                    q.Transaction = tx;
                    q.CommandText = @"SELECT id FROM Chapter WHERE book_id=$b AND is_source=0
                                      ORDER BY sort_key,id LIMIT 1;";
                    q.Parameters.AddWithValue("$b", bookId);
                    var got = q.ExecuteScalar();
                    firstId = got is null || got is DBNull ? 0 : (long)got;
                }
                using (var upd = _conn.CreateCommand())
                {
                    upd.Transaction = tx;
                    upd.CommandText = "UPDATE Book SET cover_chapter_id=$c, updated_at=$now WHERE id=$b;";
                    upd.Parameters.AddWithValue("$c", firstId == 0 ? (object)DBNull.Value : firstId);
                    upd.Parameters.AddWithValue("$now", NowIso());
                    upd.Parameters.AddWithValue("$b", bookId);
                    upd.ExecuteNonQuery();
                }
                tx.Commit();
                return firstId;
            }
            catch
            {
                try { tx.Rollback(); } catch { }
                throw;
            }
        }
    }

    private void DeleteChapterAuxUnlocked(SqliteTransaction tx, long chapterId)
    {
        using (var cache = _conn!.CreateCommand())
        {
            cache.Transaction = tx;
            cache.CommandText = "DELETE FROM PanelCache WHERE chapter_id=$id;";
            cache.Parameters.AddWithValue("$id", chapterId);
            cache.ExecuteNonQuery();
        }
        using (var mode = _conn.CreateCommand())
        {
            mode.Transaction = tx;
            mode.CommandText = "DELETE FROM PanelModeDecision WHERE chapter_id=$id;";
            mode.Parameters.AddWithValue("$id", chapterId);
            mode.ExecuteNonQuery();
        }
        using (var bookmark = _conn.CreateCommand())
        {
            bookmark.Transaction = tx;
            bookmark.CommandText = "DELETE FROM Bookmark WHERE chapter_id=$id;";
            bookmark.Parameters.AddWithValue("$id", chapterId);
            bookmark.ExecuteNonQuery();
        }
    }

    private static void BindScannedChapter(SqliteCommand cmd, ScannedChapter ch, string sortKey)
    {
        cmd.Parameters.AddWithValue("$n", ch.Number.HasValue ? (object)ch.Number.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("$l", (object?)ch.NumberLabel ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$t", ch.Title);
        cmd.Parameters.AddWithValue("$f", ch.FilePath);
        cmd.Parameters.AddWithValue("$e", ch.EntryCount);
        cmd.Parameters.AddWithValue("$s", ch.SizeBytes);
        cmd.Parameters.AddWithValue("$fp", (object?)ch.FileFingerprint ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$k", sortKey);
    }

    public long GetSourceChapterId(long bookId)
    {
        if (_conn is null) return 0;
        lock (_conn)
        {
            using var q = _conn.CreateCommand();
            q.CommandText = "SELECT id FROM Chapter WHERE book_id=$b AND is_source=1 ORDER BY id LIMIT 1;";
            q.Parameters.AddWithValue("$b", bookId);
            var got = q.ExecuteScalar();
            return got is null || got is DBNull ? 0 : (long)got;
        }
    }

    private List<LibraryChapterInfo> LoadChaptersUnlocked(long bookId, bool includeSource)
    {
        var list = new List<LibraryChapterInfo>();
        using var q = _conn!.CreateCommand();
        q.CommandText = @"SELECT id,book_id,number,number_label,title,file_path,entry_count,size_bytes,
                                file_fingerprint,sort_key,is_source
                          FROM Chapter WHERE book_id=$b " + (includeSource ? "" : "AND is_source=0 ") +
                        "ORDER BY is_source,sort_key,id;";
        q.Parameters.AddWithValue("$b", bookId);
        using var r = q.ExecuteReader();
        while (r.Read())
        {
            list.Add(new LibraryChapterInfo
            {
                Id = r.GetInt64(0),
                BookId = r.GetInt64(1),
                Number = r.IsDBNull(2) ? null : r.GetDouble(2),
                NumberLabel = r.IsDBNull(3) ? null : r.GetString(3),
                Title = r.IsDBNull(4) ? "" : r.GetString(4),
                FilePath = r.GetString(5),
                EntryCount = r.IsDBNull(6) ? 0 : r.GetInt32(6),
                SizeBytes = r.IsDBNull(7) ? 0 : r.GetInt64(7),
                FileFingerprint = r.IsDBNull(8) ? null : r.GetString(8),
                SortKey = r.IsDBNull(9) ? null : r.GetString(9),
                IsSource = !r.IsDBNull(10) && r.GetInt64(10) != 0,
            });
        }
        return list;
    }

    public List<LibraryChapterInfo> GetLibraryChapters(long bookId, bool includeSource = false)
    {
        if (_conn is null) return new List<LibraryChapterInfo>();
        lock (_conn) return LoadChaptersUnlocked(bookId, includeSource);
    }

    public List<LibraryBookInfo> ListLibraryBooks()
    {
        if (_conn is null) return new List<LibraryBookInfo>();
        lock (_conn) return LoadLibraryBooksUnlocked(null);
    }

    public LibraryBookInfo? GetLibraryBook(long bookId)
    {
        if (_conn is null) return null;
        lock (_conn) return LoadLibraryBooksUnlocked(bookId).FirstOrDefault();
    }

    /// <summary>读书库列表（含每本书的当前章推导与最近进度）。书籍、章节量级是个人收藏，
    /// 用主查询+逐书章查询换取代码简单；这些查询都在后台线程调用。</summary>
    private List<LibraryBookInfo> LoadLibraryBooksUnlocked(long? onlyBookId)
    {
        var bases = new List<BookBaseRow>();
        using (var q = _conn!.CreateCommand())
        {
            q.CommandText = $@"SELECT b.id,b.root_path,b.title,b.author,b.meta_json,b.cover_chapter_id,b.in_library,
                                      b.created_at,b.updated_at,b.cover_is_custom,
                                      p.chapter_id,p.page_index,p.canvas_offset_px,p.zoom_scale,p.mode,p.updated_at,
                                      h.last_read_at
                               FROM Book b
                               LEFT JOIN ReadProgress p ON p.book_id=b.id
                               LEFT JOIN ReadHistory h ON h.book_id=b.id
                               WHERE b.in_library=1 {(onlyBookId.HasValue ? "AND b.id=$id" : "")}
                               ORDER BY COALESCE(h.last_read_at,p.updated_at,b.updated_at) DESC, b.id DESC;";
            if (onlyBookId.HasValue) q.Parameters.AddWithValue("$id", onlyBookId.Value);
            using var r = q.ExecuteReader();
            while (r.Read())
            {
                var baseRow = new BookBaseRow
                {
                    Id = r.GetInt64(0),
                    RootPath = r.IsDBNull(1) ? null : r.GetString(1),
                    Title = r.IsDBNull(2) ? null : r.GetString(2),
                    Author = r.IsDBNull(3) ? null : r.GetString(3),
                    MetaJson = r.IsDBNull(4) ? null : r.GetString(4),
                    CoverChapterId = r.IsDBNull(5) ? null : r.GetInt64(5),
                    InLibrary = !r.IsDBNull(6) && r.GetInt64(6) != 0,
                    CreatedAt = r.IsDBNull(7) ? null : r.GetString(7),
                    UpdatedAt = r.IsDBNull(8) ? null : r.GetString(8),
                    CoverIsCustom = !r.IsDBNull(9) && r.GetInt64(9) != 0,
                    ProgressUpdatedAt = r.IsDBNull(15) ? null : r.GetString(15),
                    HistoryAt = r.IsDBNull(16) ? null : r.GetString(16),
                };
                if (!r.IsDBNull(11))
                {
                    baseRow.Progress = new ProgressSnapshot
                    {
                        BookId = baseRow.Id,
                        ChapterId = r.IsDBNull(10) ? 0 : r.GetInt64(10),
                        PageIndex = r.GetInt32(11),
                        CanvasOffsetPx = (float)r.GetDouble(12),
                        ZoomScale = (float)r.GetDouble(13),
                        Mode = r.GetInt32(14),
                    };
                }
                bases.Add(baseRow);
            }
        }

        var result = new List<LibraryBookInfo>(bases.Count);
        foreach (var b in bases)
        {
            var chapters = LoadChaptersUnlocked(b.Id, includeSource: false);
            string title = !string.IsNullOrWhiteSpace(b.Title) ? b.Title!.Trim() : "未命名";
            if (title == "未命名" && !string.IsNullOrWhiteSpace(b.RootPath))
            {
                try
                {
                    string fallback = File.Exists(b.RootPath) || Directory.Exists(b.RootPath)
                        ? LibraryScanner.InLibraryFolderTitle(b.RootPath)
                        : Path.GetFileName(Path.TrimEndingDirectorySeparator(b.RootPath!));
                    if (!string.IsNullOrWhiteSpace(fallback)) title = fallback;
                }
                catch { }
            }

            long currentId = 0;
            string currentLabel = "";
            int currentPage = 0, currentPages = 0;
            if (b.Progress is not null)
            {
                int remaining = Math.Max(0, b.Progress.PageIndex);
                LibraryChapterInfo? hit = null;
                bool beyond = false;
                foreach (var c in chapters)
                {
                    int count = Math.Max(0, c.EntryCount);
                    if (remaining < count)
                    {
                        hit = c;
                        currentPage = remaining + 1;
                        break;
                    }
                    remaining -= count;
                }
                if (hit is null)
                {
                    beyond = true;
                    hit = chapters.LastOrDefault(c => c.EntryCount > 0) ?? chapters.LastOrDefault();
                }
                if (hit is not null)
                {
                    currentId = hit.Id;
                    currentLabel = hit.Label;
                    currentPages = Math.Max(0, hit.EntryCount);
                    if (beyond) currentPage = currentPages > 0 ? currentPages : Math.Max(1, remaining + 1);
                    b.Progress.ChapterId = currentId;
                    b.Progress.ChapterLabel = currentLabel;
                }
                else
                {
                    currentPage = b.Progress.PageIndex + 1;
                }
                b.Progress.Title = title;
            }

            var meta = LibraryMeta.FromJson(b.MetaJson);
            int totalPages = chapters.Sum(c => Math.Max(0, c.EntryCount));
            result.Add(new LibraryBookInfo
            {
                Id = b.Id,
                RootPath = b.RootPath,
                Title = title,
                Author = string.IsNullOrWhiteSpace(b.Author) ? null : b.Author,
                Meta = meta,
                InLibrary = b.InLibrary,
                CoverChapterId = b.CoverChapterId,
                Progress = b.Progress,
                LastReadAt = ParseDbTime(b.HistoryAt) ?? ParseDbTime(b.ProgressUpdatedAt),
                CreatedAt = ParseDbTime(b.CreatedAt) ?? ParseDbTime(b.UpdatedAt),
                CoverIsCustom = b.CoverIsCustom,
                ChapterCount = chapters.Count,
                CurrentChapterId = currentId,
                CurrentChapterLabel = currentLabel,
                CurrentPage = currentPage,
                CurrentChapterPages = currentPages,
                TotalPages = totalPages,
            });
        }
        return result;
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

    // ---------- 书签 ----------

    public long AddBookmark(long bookId, long chapterId, string? chapterLabel, string? chapterTitle,
        int pageInChapter, int chapterPageCount, int globalPageIndex, string? note, string? thumbFile)
    {
        if (_conn is null) return 0;
        lock (_conn)
        {
            string now = NowIso();
            using var ins = _conn.CreateCommand();
            ins.CommandText = @"INSERT INTO Bookmark(book_id,chapter_id,chapter_label,chapter_title,
                                      page_in_chapter,global_page_index,chapter_page_count,note,thumb_file,
                                      created_at,updated_at)
                                VALUES($b,$c,$l,$t,$p,$g,$pc,$n,$f,$created,$updated);
                                SELECT last_insert_rowid();";
            ins.Parameters.AddWithValue("$b", bookId);
            ins.Parameters.AddWithValue("$c", chapterId);
            ins.Parameters.AddWithValue("$l", (object?)chapterLabel ?? DBNull.Value);
            ins.Parameters.AddWithValue("$t", (object?)chapterTitle ?? DBNull.Value);
            ins.Parameters.AddWithValue("$p", Math.Max(0, pageInChapter));
            ins.Parameters.AddWithValue("$g", Math.Max(0, globalPageIndex));
            ins.Parameters.AddWithValue("$pc", Math.Max(0, chapterPageCount));
            ins.Parameters.AddWithValue("$n", (object?)NormalizeNote(note) ?? DBNull.Value);
            ins.Parameters.AddWithValue("$f", (object?)thumbFile ?? DBNull.Value);
            ins.Parameters.AddWithValue("$created", now);
            ins.Parameters.AddWithValue("$updated", now);
            return (long)(ins.ExecuteScalar() ?? 0L);
        }
    }

    public List<LibraryBookmarkInfo> GetBookmarks(long bookId)
    {
        var list = new List<LibraryBookmarkInfo>();
        if (_conn is null) return list;
        lock (_conn)
        {
            using var q = _conn.CreateCommand();
            q.CommandText = @"SELECT id,book_id,chapter_id,chapter_label,chapter_title,page_in_chapter,
                                     global_page_index,chapter_page_count,note,thumb_file,created_at,updated_at
                              FROM Bookmark WHERE book_id=$b ORDER BY created_at DESC,id DESC;";
            q.Parameters.AddWithValue("$b", bookId);
            using var r = q.ExecuteReader();
            while (r.Read())
            {
                list.Add(new LibraryBookmarkInfo
                {
                    Id = r.GetInt64(0),
                    BookId = r.GetInt64(1),
                    ChapterId = r.GetInt64(2),
                    ChapterLabel = r.IsDBNull(3) ? "" : r.GetString(3),
                    ChapterTitle = r.IsDBNull(4) ? "" : r.GetString(4),
                    PageInChapter = r.IsDBNull(5) ? 0 : r.GetInt32(5),
                    GlobalPageIndex = r.IsDBNull(6) ? 0 : r.GetInt32(6),
                    ChapterPageCount = r.IsDBNull(7) ? 0 : r.GetInt32(7),
                    Note = r.IsDBNull(8) ? null : r.GetString(8),
                    ThumbFile = r.IsDBNull(9) ? null : r.GetString(9),
                    CreatedAt = ParseDbTime(r.IsDBNull(10) ? null : r.GetString(10)) ?? DateTime.MinValue,
                    UpdatedAt = ParseDbTime(r.IsDBNull(11) ? null : r.GetString(11)) ?? DateTime.MinValue,
                });
            }
        }
        return list;
    }

    public bool UpdateBookmarkNote(long bookmarkId, string? note)
    {
        if (_conn is null) return false;
        lock (_conn)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "UPDATE Bookmark SET note=$n, updated_at=$now WHERE id=$id;";
            cmd.Parameters.AddWithValue("$n", (object?)NormalizeNote(note) ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$now", NowIso());
            cmd.Parameters.AddWithValue("$id", bookmarkId);
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    /// <summary>删除一枚书签，返回其缩略图文件名（由调用方删除磁盘文件）。</summary>
    public string? DeleteBookmark(long bookmarkId)
    {
        if (_conn is null) return null;
        lock (_conn)
        {
            string? thumb = null;
            using (var q = _conn.CreateCommand())
            {
                q.CommandText = "SELECT thumb_file FROM Bookmark WHERE id=$id;";
                q.Parameters.AddWithValue("$id", bookmarkId);
                var got = q.ExecuteScalar();
                if (got is string s && !string.IsNullOrWhiteSpace(s)) thumb = s;
            }
            using var del = _conn.CreateCommand();
            del.CommandText = "DELETE FROM Bookmark WHERE id=$id;";
            del.Parameters.AddWithValue("$id", bookmarkId);
            del.ExecuteNonQuery();
            return thumb;
        }
    }

    private static string? NormalizeNote(string? note)
    {
        if (string.IsNullOrWhiteSpace(note)) return null;
        string trimmed = note.Trim();
        return trimmed.Length > 4000 ? trimmed[..4000] : trimmed;
    }

    // ---------- 书库删除 / 派生资源清理 ----------

    /// <summary>从书库删除一本书及其进度、书签、分格缓存；绝不删除源漫画文件。</summary>
    public LibraryDeleteResult DeleteLibraryBook(long bookId)
    {
        if (_conn is null) return new LibraryDeleteResult();
        lock (_conn)
        {
            bool exists;
            using (var check = _conn.CreateCommand())
            {
                check.CommandText = "SELECT 1 FROM Book WHERE id=$id AND in_library=1 LIMIT 1;";
                check.Parameters.AddWithValue("$id", bookId);
                exists = check.ExecuteScalar() is not null;
            }
            if (!exists) return new LibraryDeleteResult();

            var thumbs = new List<string>();
            using var tx = _conn.BeginTransaction();
            try
            {
                using (var q = _conn.CreateCommand())
                {
                    q.Transaction = tx;
                    q.CommandText = @"SELECT thumb_file FROM Bookmark
                                      WHERE book_id=$b AND thumb_file IS NOT NULL AND thumb_file<>'';";
                    q.Parameters.AddWithValue("$b", bookId);
                    using var r = q.ExecuteReader();
                    while (r.Read()) thumbs.Add(r.GetString(0));
                }
                string[] sql =
                {
                    "DELETE FROM PanelCache WHERE chapter_id IN (SELECT id FROM Chapter WHERE book_id=$b);",
                    "DELETE FROM PanelModeDecision WHERE chapter_id IN (SELECT id FROM Chapter WHERE book_id=$b);",
                    "DELETE FROM Bookmark WHERE book_id=$b;",
                    "DELETE FROM ReadProgress WHERE book_id=$b;",
                    "DELETE FROM ReadHistory WHERE book_id=$b;",
                    "DELETE FROM Chapter WHERE book_id=$b;",
                    "DELETE FROM Book WHERE id=$b AND in_library=1;",
                };
                foreach (var text in sql)
                {
                    using var cmd = _conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = text;
                    cmd.Parameters.AddWithValue("$b", bookId);
                    cmd.ExecuteNonQuery();
                }
                tx.Commit();
                return new LibraryDeleteResult { Deleted = true, ThumbFiles = thumbs };
            }
            catch
            {
                try { tx.Rollback(); } catch { }
                throw;
            }
        }
    }

    public void MarkCoverCustom(long bookId, bool custom)
    {
        if (_conn is null) return;
        lock (_conn)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "UPDATE Book SET cover_is_custom=$c, updated_at=$now WHERE id=$id;";
            cmd.Parameters.AddWithValue("$c", custom ? 1 : 0);
            cmd.Parameters.AddWithValue("$now", NowIso());
            cmd.Parameters.AddWithValue("$id", bookId);
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>启动时清理孤立记录，并回收非书库直开书超过 30 天的旧分格缓存（书库缓存保留）。</summary>
    public void CleanupOrphanData(int pruneDirectOpenDays = 30)
    {
        if (_conn is null) return;
        lock (_conn)
        {
            try
            {
                using var tx = _conn.BeginTransaction();
                int changed = 0;
                string[] orphanSql =
                {
                    "DELETE FROM PanelCache WHERE chapter_id NOT IN (SELECT id FROM Chapter);",
                    "DELETE FROM PanelModeDecision WHERE chapter_id NOT IN (SELECT id FROM Chapter);",
                    "DELETE FROM Bookmark WHERE book_id NOT IN (SELECT id FROM Book) OR (chapter_id<>0 AND chapter_id NOT IN (SELECT id FROM Chapter));",
                    "DELETE FROM ReadProgress WHERE book_id NOT IN (SELECT id FROM Book);",
                    "DELETE FROM ReadHistory WHERE book_id NOT IN (SELECT id FROM Book);",
                };
                foreach (var text in orphanSql)
                {
                    using var cmd = _conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = text;
                    changed += cmd.ExecuteNonQuery();
                }
                if (pruneDirectOpenDays > 0)
                {
                    string cutoff = DateTime.UtcNow.AddDays(-pruneDirectOpenDays).ToString("O");
                    using (var c = _conn.CreateCommand())
                    {
                        c.Transaction = tx;
                        c.CommandText = @"DELETE FROM PanelCache WHERE analyzed_at < $cut
                                          AND chapter_id IN (SELECT c.id FROM Chapter c JOIN Book b ON b.id=c.book_id
                                                             WHERE b.in_library=0);";
                        c.Parameters.AddWithValue("$cut", cutoff);
                        changed += c.ExecuteNonQuery();
                    }
                    using (var c = _conn.CreateCommand())
                    {
                        c.Transaction = tx;
                        c.CommandText = @"DELETE FROM PanelModeDecision WHERE updated_at < $cut
                                          AND chapter_id IN (SELECT c.id FROM Chapter c JOIN Book b ON b.id=c.book_id
                                                             WHERE b.in_library=0);";
                        c.Parameters.AddWithValue("$cut", cutoff);
                        changed += c.ExecuteNonQuery();
                    }
                }
                tx.Commit();
                if (changed > 0) Log.W($"分格/阅读孤立缓存已清理 {changed} 条");
            }
            catch (Exception ex) { Log.W($"孤立缓存清理失败：{ex.Message}"); }
        }
    }

    public PanelCacheStats GetPanelCacheStats()
    {
        if (_conn is null) return new PanelCacheStats();
        lock (_conn)
        {
            int pages = 0, chapters = 0, decisions = 0;
            long bytes = 0;
            using (var q = _conn.CreateCommand())
            {
                q.CommandText = @"SELECT COUNT(*),COUNT(DISTINCT chapter_id),COALESCE(SUM(LENGTH(gaps_json)),0)
                                  FROM PanelCache;";
                using var r = q.ExecuteReader();
                if (r.Read())
                {
                    pages = r.GetInt32(0);
                    chapters = r.GetInt32(1);
                    bytes = r.GetInt64(2);
                }
            }
            using (var q = _conn.CreateCommand())
            {
                q.CommandText = "SELECT COUNT(*) FROM PanelModeDecision;";
                decisions = Convert.ToInt32(q.ExecuteScalar() ?? 0);
            }
            return new PanelCacheStats { Pages = pages, Chapters = chapters, Decisions = decisions, JsonBytes = bytes };
        }
    }

    public HashSet<long> GetAllBookIds()
    {
        var ids = new HashSet<long>();
        if (_conn is null) return ids;
        lock (_conn)
        {
            using var q = _conn.CreateCommand();
            q.CommandText = "SELECT id FROM Book;";
            using var r = q.ExecuteReader();
            while (r.Read()) ids.Add(r.GetInt64(0));
        }
        return ids;
    }

    public HashSet<string> GetBookmarkThumbFiles()
    {
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (_conn is null) return files;
        lock (_conn)
        {
            using var q = _conn.CreateCommand();
            q.CommandText = "SELECT thumb_file FROM Bookmark WHERE thumb_file IS NOT NULL AND thumb_file<>'';";
            using var r = q.ExecuteReader();
            while (r.Read()) files.Add(r.GetString(0));
        }
        return files;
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
