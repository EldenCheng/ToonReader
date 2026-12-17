using System.Diagnostics;
using System.IO;

namespace ToonReader;

/// <summary>书库建档与增量扫描的服务层（不碰 UI）。所有方法都在后台线程调用：
/// 手工添加文件夹/多选压缩包、读取 ComicInfo/OPF、生成封面、刷新同文件夹新增章。</summary>
public static class LibraryService
{
    private const int MetadataProbeChapters = 6;

    /// <summary>方式 A：选一个文件夹，递归收集章节并建档。书名取文件夹名。</summary>
    public static LibraryAddResult AddFolder(LibraryDb db, string folderPath, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        string full = Path.GetFullPath(folderPath);
        if (!Directory.Exists(full)) throw new DirectoryNotFoundException("找不到这个文件夹");

        var existing = db.FindBookByRootPath(full);
        var previous = existing is null ? new List<LibraryChapterInfo>() : db.GetLibraryChapters(existing.Id);
        var known = BuildKnown(previous);
        var scanned = LibraryScanner.ScanFolder(full, known, ct);
        ct.ThrowIfCancellationRequested();

        var raw = new ScannedMetadata();
        raw.MergeFrom(LibraryMetadataReader.ReadRootComicInfo(full));
        raw.MergeFrom(LibraryMetadataReader.ReadFromChapters(
            scanned.Select(c => c.FilePath).ToList(), MetadataProbeChapters));

        string title = NormalizeTitle(LibraryScanner.InLibraryFolderTitle(full), "未命名");
        string? author = !string.IsNullOrWhiteSpace(raw.Author) ? raw.Author : existing?.Author;
        var finalMeta = MergeMeta(existing, raw);
        bool already = existing?.InLibrary == true;
        var result = CommitScanned(db, existing, previous, scanned, full, title, author, finalMeta, already);
        Log.W($"书库入库文件夹《{result.Title}》章数={scanned.Count} 耗时={sw.ElapsedMilliseconds}ms");
        return result;
    }

    /// <summary>方式 B：多选压缩包/epub。单个压缩包按"单文件书"建档；多选按"无目录书"（root_path=NULL）。
    /// 书名取首个（按章节排序）压缩包的 ComicInfo/OPF 的 Series/Title，读不到再用文件名。</summary>
    public static LibraryAddResult AddArchives(LibraryDb db, IReadOnlyList<string> files, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var unique = files
            .Where(f => !string.IsNullOrWhiteSpace(f))
            .Select(f => Path.GetFullPath(f))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (unique.Count == 0) throw new FileNotFoundException("没有选择任何压缩包");
        int missing = unique.Count(f => !File.Exists(f));
        if (missing > 0) throw new FileNotFoundException($"选中的压缩包有 {missing} 个已不存在");
        foreach (var f in unique)
        {
            if (!LibraryScanner.IsArchiveFile(f))
                throw new InvalidDataException($"不是支持的书包格式：{Path.GetFileName(f)}");
        }

        if (unique.Count == 1) return AddSingleArchive(db, unique[0], ct);

        int duplicates = unique.Count(f => IsFileAlreadyInLibrary(db, f));
        if (duplicates > 0)
            throw new InvalidOperationException($"选中的压缩包里有 {duplicates} 个已经在书库里，请只选择尚未入库的文件。");

        var scanned = LibraryScanner.ScanArchiveFiles(unique, null, ct);
        ct.ThrowIfCancellationRequested();
        var raw = ReadArchiveMetadata(scanned);
        string title = NormalizeTitle(ChooseArchiveTitle(raw, scanned), "未命名");
        string? author = string.IsNullOrWhiteSpace(raw.Author) ? null : raw.Author;
        var meta = new LibraryMeta();
        meta.MergeFrom(raw.ToLibraryMeta());
        var result = CommitScanned(db, null, new List<LibraryChapterInfo>(), scanned, null, title, author, meta, false);
        Log.W($"书库入库无目录书《{result.Title}》章数={scanned.Count} 耗时={sw.ElapsedMilliseconds}ms");
        return result;
    }

    private static LibraryAddResult AddSingleArchive(LibraryDb db, string file, CancellationToken ct)
    {
        long owner = db.FindLibraryBookContainingChapter(file);
        if (owner != 0) return ExistingResult(db, owner);

        var existing = db.FindBookByRootPath(file);
        var previous = existing is null ? new List<LibraryChapterInfo>() : db.GetLibraryChapters(existing.Id);
        var known = BuildKnown(previous);
        var scanned = LibraryScanner.ScanArchiveFiles(new[] { file }, known, ct);
        ct.ThrowIfCancellationRequested();
        var raw = ReadArchiveMetadata(scanned);
        string title = NormalizeTitle(ChooseArchiveTitle(raw, scanned), "未命名");
        string? author = !string.IsNullOrWhiteSpace(raw.Author) ? raw.Author : existing?.Author;
        var meta = MergeMeta(existing, raw);
        bool already = existing?.InLibrary == true;
        return CommitScanned(db, existing, previous, scanned, file, title, author, meta, already);
    }

    /// <summary>打开/展示一本书前做增量校验：同文件夹新增章自动补录，已变更章更新页数与封面，
    /// 已删除章从库内移除（进度保持页码，不丢）。多选压缩包拼成的无目录书没有单一根路径，跳过自动刷新。</summary>
    public static LibraryRefreshResult RefreshBook(LibraryDb db, long bookId, CancellationToken ct = default)
    {
        var existing = db.GetBook(bookId) ?? throw new InvalidOperationException("这本书已不在书库中");
        var previous = db.GetLibraryChapters(bookId);
        var noRoot = new LibraryRefreshResult
        {
            BookId = bookId,
            HasRoot = false,
            BeforeChapterCount = previous.Count,
            AfterChapterCount = previous.Count,
        };
        if (string.IsNullOrWhiteSpace(existing.RootPath)) return noRoot;
        string root = existing.RootPath!;
        var known = BuildKnown(previous);
        List<ScannedChapter> scanned;
        if (Directory.Exists(root))
            scanned = LibraryScanner.ScanFolder(root, known, ct);
        else if (File.Exists(root) && LibraryScanner.IsArchiveFile(root))
            scanned = LibraryScanner.ScanArchiveFiles(new[] { root }, known, ct);
        else
            return noRoot;

        var old = previous.ToDictionary(c => c.FilePath, StringComparer.OrdinalIgnoreCase);
        var fresh = scanned.ToDictionary(c => c.FilePath, StringComparer.OrdinalIgnoreCase);
        int added = fresh.Keys.Count(k => !old.ContainsKey(k));
        int removed = old.Keys.Count(k => !fresh.ContainsKey(k));
        int updated = scanned.Count(c =>
            old.TryGetValue(c.FilePath, out var prev) &&
            !string.Equals(prev.FileFingerprint, c.FileFingerprint, StringComparison.Ordinal));
        bool same = previous.Count == scanned.Count;
        if (same)
        {
            for (int i = 0; i < previous.Count; i++)
            {
                if (!string.Equals(previous[i].FilePath, scanned[i].FilePath, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(previous[i].FileFingerprint, scanned[i].FileFingerprint, StringComparison.Ordinal))
                {
                    same = false;
                    break;
                }
            }
        }
        bool reordered = false;
        if (added == 0 && removed == 0 && previous.Count == scanned.Count)
        {
            for (int i = 0; i < previous.Count; i++)
            {
                if (!string.Equals(previous[i].FilePath, scanned[i].FilePath, StringComparison.OrdinalIgnoreCase))
                {
                    reordered = true;
                    break;
                }
            }
        }

        if (!same)
        {
            ct.ThrowIfCancellationRequested();
            db.EnsureSourceChapter(bookId, existing.Title, scanned.Sum(c => c.EntryCount),
                scanned.Sum(c => c.SizeBytes), LibraryScanner.LibraryFingerprint(scanned));
            db.SyncLibraryChapters(bookId, scanned);
        }
        // 即使章节完全没变，也检查一下封面文件是否被手工删掉；不会重复写。
        EnsureCover(db, bookId, existing.CoverIsCustom, existing.CoverChapterId ?? 0, previous, scanned);

        return new LibraryRefreshResult
        {
            BookId = bookId,
            HasRoot = true,
            BeforeChapterCount = previous.Count,
            AfterChapterCount = scanned.Count,
            Added = added,
            Removed = removed,
            Updated = updated,
            Reordered = reordered,
        };
    }

    private static LibraryAddResult CommitScanned(
        LibraryDb db,
        LibraryBookRow? existing,
        IReadOnlyList<LibraryChapterInfo> previous,
        IReadOnlyList<ScannedChapter> scanned,
        string? rootPath,
        string title,
        string? author,
        LibraryMeta meta,
        bool alreadyExisted)
    {
        string titleFinal = NormalizeTitle(title, "未命名");
        string metaJson = meta.ToJson();
        long bookId;
        if (existing is null)
        {
            bookId = db.CreateLibraryBook(rootPath, titleFinal, author, metaJson, inLibrary: false);
        }
        else
        {
            bookId = existing.Id;
            db.UpdateBookInfo(bookId, titleFinal, author, metaJson);
        }

        db.EnsureSourceChapter(bookId, titleFinal, scanned.Sum(c => c.EntryCount),
            scanned.Sum(c => c.SizeBytes), LibraryScanner.LibraryFingerprint(scanned));
        db.SyncLibraryChapters(bookId, scanned);
        db.MarkBookInLibrary(bookId);
        EnsureCover(db, bookId, existing?.CoverIsCustom ?? false, existing?.CoverChapterId ?? 0, previous, scanned);
        return new LibraryAddResult
        {
            BookId = bookId,
            Title = titleFinal,
            ChapterCount = scanned.Count,
            AlreadyExisted = alreadyExisted,
        };
    }

    private static LibraryAddResult ExistingResult(LibraryDb db, long bookId)
    {
        var info = db.GetLibraryBook(bookId);
        return new LibraryAddResult
        {
            BookId = bookId,
            Title = info?.Title ?? "",
            ChapterCount = info?.ChapterCount ?? 0,
            AlreadyExisted = true,
        };
    }

    private static ScannedMetadata ReadArchiveMetadata(IReadOnlyList<ScannedChapter> scanned) =>
        LibraryMetadataReader.ReadFromChapters(scanned.Select(c => c.FilePath).ToList(), MetadataProbeChapters);

    private static string ChooseArchiveTitle(ScannedMetadata meta, IReadOnlyList<ScannedChapter> scanned)
    {
        if (!string.IsNullOrWhiteSpace(meta.Series)) return meta.Series!.Trim();
        if (!string.IsNullOrWhiteSpace(meta.Title)) return meta.Title!.Trim();
        if (scanned.Count > 0)
        {
            string name = LibraryScanner.BaseName(scanned[0].FilePath, scanned[0].IsDirectory);
            if (!string.IsNullOrWhiteSpace(name)) return name;
        }
        return "未命名";
    }

    private static LibraryMeta MergeMeta(LibraryBookRow? existing, ScannedMetadata incoming)
    {
        var meta = new LibraryMeta();
        meta.MergeFrom(incoming.ToLibraryMeta());
        meta.MergeFrom(LibraryMeta.FromJson(existing?.MetaJson));
        return meta;
    }

    private static string NormalizeTitle(string? title, string fallback)
    {
        string value = string.IsNullOrWhiteSpace(title) ? fallback : title.Trim();
        return string.IsNullOrWhiteSpace(value) ? fallback : value;
    }

    private static Dictionary<string, ScannedChapter> BuildKnown(IReadOnlyList<LibraryChapterInfo> previous)
    {
        var known = new Dictionary<string, ScannedChapter>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in previous)
        {
            if (string.IsNullOrWhiteSpace(c.FilePath) || string.IsNullOrWhiteSpace(c.FileFingerprint)) continue;
            known[c.FilePath] = new ScannedChapter
            {
                FilePath = c.FilePath,
                Title = c.Title,
                NumberLabel = c.NumberLabel,
                Number = c.Number,
                EntryCount = c.EntryCount,
                SizeBytes = c.SizeBytes,
                FileFingerprint = c.FileFingerprint,
                IsDirectory = Directory.Exists(c.FilePath),
            };
        }
        return known;
    }

    private static bool IsFileAlreadyInLibrary(LibraryDb db, string file)
    {
        if (db.FindLibraryBookContainingChapter(file) != 0) return true;
        return db.FindBookByRootPath(file)?.InLibrary == true;
    }

    private static void EnsureCover(
        LibraryDb db,
        long bookId,
        bool coverIsCustom,
        long previousCoverChapterId,
        IReadOnlyList<LibraryChapterInfo> previous,
        IReadOnlyList<ScannedChapter> scanned)
    {
        if (scanned.Count == 0) return;
        var first = scanned[0];
        var oldCover = previousCoverChapterId != 0
            ? previous.FirstOrDefault(c => c.Id == previousCoverChapterId)
            : null;
        string coverPath = LibraryCover.PathFor(bookId);
        if (coverIsCustom)
        {
            // 用户手工选过当前页当封面：刷新章节/书库时不要用第一章覆盖它。
            if (File.Exists(coverPath)) return;
            db.MarkCoverCustom(bookId, false);
        }
        bool sameChapter = oldCover is not null &&
                           string.Equals(oldCover.FilePath, first.FilePath, StringComparison.OrdinalIgnoreCase) &&
                           string.Equals(oldCover.FileFingerprint, first.FileFingerprint, StringComparison.Ordinal);
        if (sameChapter && File.Exists(coverPath)) return;
        LibraryScanner.GenerateCover(first.FilePath, coverPath);
    }

    /// <summary>从书库删除（只删数据库记录、封面、书签缩略图；源文件绝不会被触碰）。</summary>
    public static LibraryDeleteResult DeleteFromLibrary(LibraryDb db, long bookId)
    {
        var result = db.DeleteLibraryBook(bookId);
        if (!result.Deleted) return result;
        try { File.Delete(LibraryCover.PathFor(bookId)); } catch { }
        foreach (var thumb in result.ThumbFiles)
        {
            try
            {
                string path = BookmarkAssets.PathFor(thumb);
                if (!string.IsNullOrEmpty(path)) File.Delete(path);
            }
            catch { }
        }
        Log.W($"书库删除 bookId={bookId}，书签缩略图清理 {result.ThumbFiles.Count} 个");
        return result;
    }

    /// <summary>启动时清理没有数据库引用的封面/书签缩略图，并修复缺失封面上的“自定义封面”标记。</summary>
    public static int CleanupAssetFiles(LibraryDb db)
    {
        int removed = 0;
        try
        {
            var bookIds = db.GetAllBookIds();
            if (Directory.Exists(LibraryCover.Directory))
            {
                foreach (var file in Directory.EnumerateFiles(LibraryCover.Directory, "*.jpg"))
                {
                    string name = Path.GetFileNameWithoutExtension(file);
                    if (!long.TryParse(name, out long id) || !bookIds.Contains(id))
                    {
                        try { File.Delete(file); removed++; } catch { }
                    }
                }
            }
        }
        catch (Exception ex) { Log.W($"清理孤立封面失败：{ex.Message}"); }

        try
        {
            var referenced = db.GetBookmarkThumbFiles();
            if (Directory.Exists(BookmarkAssets.Directory))
            {
                foreach (var file in Directory.EnumerateFiles(BookmarkAssets.Directory, "*"))
                {
                    if (!referenced.Contains(Path.GetFileName(file)))
                    {
                        try { File.Delete(file); removed++; } catch { }
                    }
                }
            }
        }
        catch (Exception ex) { Log.W($"清理孤立书签缩略图失败：{ex.Message}"); }

        try
        {
            foreach (var book in db.ListLibraryBooks())
            {
                if (book.CoverIsCustom && !File.Exists(book.CoverPath)) db.MarkCoverCustom(book.Id, false);
            }
        }
        catch (Exception ex) { Log.W($"修复自定义封面标记失败：{ex.Message}"); }

        if (removed > 0) Log.W($"已清理孤立图片资源 {removed} 个");
        return removed;
    }
}
