using System.IO;

namespace ToonReader;

/// <summary>多章合订来源：把"一本书的若干章（含图片的文件夹 / 压缩包）"拼成一条连续长卷。
/// 实现成普通 IPageProvider 的**装饰器**，因此解码管线、布局、进度、渲染全部零改动——
/// 跨章无缝就是"页清单首尾相接"的自然结果（章尾滚入视口时下一页已属于下一章）。</summary>
public sealed class BookProvider : IPageProvider
{
    public sealed record Chapter(string Path, string Label);

    private readonly List<Chapter> _chapters = new();
    private readonly List<(int Chapter, int IndexInChapter, string Name)> _flat = new();
    private readonly List<IPageProvider> _open;     // 与章同长，未打开为 null
    private readonly LinkedList<int> _lru = new();
    private const int LruSize = 3;                  // 同时只留 3 个压缩包句柄（当前 + 前后各一）
    private readonly object _gate = new();

    public string SourcePath { get; }
    public IReadOnlyList<string> Pages { get; }
    public string? Title { get; }
    public IReadOnlyList<Chapter> Chapters => _chapters;
    public int ChapterCount => _chapters.Count;
    public int ChapterPageStart(int chapterIndex) =>
        _chapterStart[Math.Clamp(chapterIndex, 0, _chapterStart.Length - 1)];
    public int ChapterPageCount(int chapterIndex) =>
        _chapterPageCount[Math.Clamp(chapterIndex, 0, _chapterPageCount.Length - 1)];

    public BookProvider(string path)
        : this(Directory.Exists(path)
            ? DiscoverChapters(path)
            : new List<Chapter> { new(path, Path.GetFileNameWithoutExtension(path)) },
            path, null)
    {
    }

    /// <summary>书库用：显式章列表（路径 + 标签）+ 书根路径。章顺序由调用方（数据库 sort_key）决定。
    /// 打开失败的章仍占一个下标但 0 页，章节跳转时映射到下一章的起点。</summary>
    public BookProvider(IReadOnlyList<Chapter> chapters, string sourcePath, string? title = null)
        : this(chapters.ToList(), sourcePath, title)
    {
    }

    private readonly int[] _chapterStart;
    private readonly int[] _chapterPageCount;

    private BookProvider(List<Chapter> chapters, string sourcePath, string? title)
    {
        if (chapters.Count == 0) throw new InvalidDataException("这本书没有任何章节");
        SourcePath = sourcePath;
        Title = title;
        var sw = System.Diagnostics.Stopwatch.StartNew();

        _chapters = chapters;

        // 逐章列清单（只读目录/中央目录，不解压）。章多时这步是打开耗时大头，
        // 所以**并行打开**（26 章 rar 单线程 2.8s → 并行 ~0.4s），最后只保留 LRU 个句柄。
        var opened = new IPageProvider?[_chapters.Count];
        Parallel.For(0, _chapters.Count,
            new ParallelOptions { MaxDegreeOfParallelism = Math.Min(8, Math.Max(2, Environment.ProcessorCount)) },
            ci =>
            {
                try { opened[ci] = PageSourceFactory.OpenSingle(_chapters[ci].Path); }
                catch (Exception ex) { Log.W($"章打开失败（跳过）：{_chapters[ci].Path} — {ex.Message}"); }
            });

        var names = new List<string>(4096);
        var starts = new int[_chapters.Count];
        var counts = new int[_chapters.Count];
        _open = new List<IPageProvider>(new IPageProvider?[_chapters.Count].Select(x => x!));
        int pageStart = 0;
        for (int ci = 0; ci < _chapters.Count; ci++)
        {
            starts[ci] = pageStart;
            var p = opened[ci];
            if (p is null) { _chapters[ci] = _chapters[ci] with { Label = _chapters[ci].Label + "(跳过)" }; continue; }
            for (int i = 0; i < p.Pages.Count; i++)
            {
                _flat.Add((ci, i, p.Pages[i]));
                names.Add(_chapters.Count > 1 ? $"{_chapters[ci].Label}/{p.Pages[i]}" : p.Pages[i]);
            }
            counts[ci] = p.Pages.Count;
            pageStart += p.Pages.Count;
            _open[ci] = p;
        }
        _chapterStart = starts;
        _chapterPageCount = counts;
        // 只留开头 3 章句柄（滚动时会按需重开）
        for (int ci = 0; ci < _chapters.Count; ci++)
        {
            if (ci < LruSize) _lru.AddLast(ci);
            else { _open[ci]?.Dispose(); _open[ci] = null!; }
        }

        Pages = names;
        if (_flat.Count == 0) throw new InvalidDataException("这本书里没有任何图片页");
        sw.Stop();
        Log.W($"BookProvider 打开 {Path.GetFileName(sourcePath)} 章数={_chapters.Count} 总页数={_flat.Count} 耗时={sw.ElapsedMilliseconds}ms");
    }

    /// <summary>发现章：含图片的文件夹 / 压缩包 / epub 各算一章；含图片的目录不再下钻。</summary>
    private static List<Chapter> DiscoverChapters(string root)
    {
        var list = new List<Chapter>();
        var files = new List<string>();

        void Walk(string dir)
        {
            bool hasImages = false;
            try
            {
                foreach (var f in Directory.EnumerateFiles(dir))
                {
                    if (ImageFile.IsImageName(f)) { hasImages = true; break; }
                }
            }
            catch (Exception ex) { Log.W($"枚举跳过 {dir}: {ex.Message}"); return; }

            if (hasImages) { list.Add(new Chapter(dir, Path.GetFileName(dir))); return; }

            foreach (var f in Directory.EnumerateFiles(dir))
            {
                var ext = Path.GetExtension(f).ToLowerInvariant();
                if (ext is ".cbz" or ".zip" or ".epub" or ".rar" or ".cbr" or ".7z" or ".cb7" or ".tar" or ".cbt")
                    files.Add(f);
            }
            foreach (var d in Directory.EnumerateDirectories(dir)) Walk(d);
        }

        Walk(root);
        var rel = new List<(string Key, Chapter Ch)>();
        // 根目录下的压缩包 = 一章（文件名即章名）
        foreach (var f in files)
        {
            if (!ImageFile.IsImageName(f))
                rel.Add((MakeKey(root, f), new Chapter(f, Path.GetFileNameWithoutExtension(f))));
        }
        foreach (var c in list) rel.Add((MakeKey(root, c.Path), c));
        return rel.OrderBy(t => t.Key, NaturalOrderComparer.Instance).Select(t => t.Ch).ToList();
    }

    private static string MakeKey(string root, string p)
    {
        var r = Path.GetRelativePath(root, p).Replace('\\', '/');
        return r;
    }

    /// <summary>打开某全局页所在章（必要时按 LRU 关掉别的章）。</summary>
    private IPageProvider OpenChapter(int ci)
    {
        var p = _open[ci];
        if (p is not null)
        {
            _lru.Remove(ci); _lru.AddLast(ci);
            return p;
        }
        p = PageSourceFactory.OpenSingle(_chapters[ci].Path);
        _open[ci] = p;
        _lru.AddLast(ci);
        while (_lru.Count > LruSize)
        {
            var first = _lru.First!.Value;
            _lru.RemoveFirst();
            if (first == ci) continue;
            _open[first]?.Dispose();
            _open[first] = null!;
        }
        return p;
    }

    public Stream OpenPage(int index)
    {
        lock (_gate)
        {
            var (ci, ii, _) = _flat[index];
            return OpenChapter(ci).OpenPage(ii);
        }
    }

    /// <summary>某全局页属于第几章（HUD/过渡卡显示用）。</summary>
    public (int ChapterIndex, string Label) ChapterOf(int pageIndex)
    {
        if (_flat.Count == 0) return (0, "");
        int ci = _flat[Math.Clamp(pageIndex, 0, _flat.Count - 1)].Chapter;
        return (ci, _chapters[ci].Label);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            foreach (var p in _open) p?.Dispose();
            for (int i = 0; i < _open.Count; i++) _open[i] = null!;
        }
    }
}
