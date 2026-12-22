using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;

namespace ToonReader;

/// <summary>一个去重后的待处理源：单章文件夹/压缩包，或整本书中的一章。</summary>
public sealed record UpscaleChapterSource(int Ordinal, string Label, string SourcePath, string Fingerprint, int StartPage, int PageCount);

public sealed class UpscalePlan
{
    public bool IsBook { get; init; }
    public int TotalPages { get; init; }
    public IReadOnlyList<UpscaleChapterSource> Chapters { get; init; } = Array.Empty<UpscaleChapterSource>();

    /// <summary>范围完全取自当前打开的内容：单个压缩包=一个源；整本书=其真实章清单，不扫描别的书。</summary>
    public static UpscalePlan FromProvider(IPageProvider provider, int expectedPages)
    {
        var list = new List<UpscaleChapterSource>();
        bool isBook = false;
        if (provider is BookProvider book)
        {
            isBook = book.ChapterCount > 1;
            for (int i = 0; i < book.ChapterCount; i++)
            {
                int count = book.ChapterPageCount(i);
                if (count <= 0) continue;
                string path = Path.GetFullPath(book.Chapters[i].Path);
                list.Add(new UpscaleChapterSource(i + 1, book.Chapters[i].Label, path, UpscaleSourceFingerprint.Of(path),
                    book.ChapterPageStart(i), count));
            }
        }
        else
        {
            string path = Path.GetFullPath(provider.SourcePath);
            list.Add(new UpscaleChapterSource(1, provider.Title ?? Path.GetFileNameWithoutExtension(path), path,
                UpscaleSourceFingerprint.Of(path), 0, provider.Pages.Count));
        }
        int total = list.Sum(c => c.PageCount);
        if (total <= 0 || total != provider.Pages.Count) throw new InvalidDataException("超分范围与当前页清单不一致");
        if (total != expectedPages) throw new InvalidDataException("内容页数已变化，请重新打开后再试");
        int cursor = 0;
        foreach (var c in list)
        {
            if (c.StartPage != cursor) throw new InvalidDataException("超分章节范围不连续");
            cursor += c.PageCount;
        }
        if (cursor != total) throw new InvalidDataException("超分章节范围不完整");
        return new UpscalePlan { IsBook = isBook, TotalPages = total, Chapters = list };
    }
}

public enum UpscaleJobPhase { Preparing, LoadingModel, Running, Completed, Cancelled, Failed }

/// <summary>供 UI 显示的不可变快照。页号在内部均从 0 起，UI 加 1 展示。</summary>
public sealed record UpscaleProgress
{
    public UpscaleJobPhase Phase { get; init; }
    public bool IsBook { get; init; }
    public int ChapterCount { get; init; }
    public int PagesTotal { get; init; }
    public int PagesReady { get; init; }
    public int PagesFromCache { get; init; }
    public int PagesNew { get; init; }
    /// <summary>从第 1 页起连续可用的页数；进度条最多跳到这里。</summary>
    public int AllowedPrefixPages { get; init; }
    public int CurrentChapterIndex { get; init; }
    public int CurrentChapterOrdinal { get; init; }
    public string CurrentChapterLabel { get; init; } = "";
    public int CurrentChapterPagesDone { get; init; }
    public int CurrentChapterPagesTotal { get; init; }
    public int CurrentPageIndex { get; init; }
    public int TileDone { get; init; }
    public int TileTotal { get; init; }
    public TimeSpan Elapsed { get; init; }
    public TimeSpan CurrentPageElapsed { get; init; }
    public double? AveragePageSeconds { get; init; }
    public TimeSpan? EstimatedRemaining { get; init; }
    public string ProviderName { get; init; } = "准备中";
    public bool FallbackOccurred { get; init; }
    public string Message { get; init; } = "";
}

/// <summary>
/// 阅读器进程内的按需任务：一个后台线程顺序推理，每完成一页立即原子缓存并通知 UI；
/// 取消只在页/块间生效；任何异常都保留已完成页并回退显示原图；模型释放后不留推理会话。
/// </summary>
public sealed class UpscaleJob
{
    private readonly string _sourcePath;
    private readonly IReadOnlyList<BookProvider.Chapter>? _chapters;
    private readonly int _expectedPages;
    private readonly UpscaleCacheStore _store;
    private readonly Stopwatch _clock = new(), _pageClock = new();
    private readonly ConcurrentDictionary<int, string> _ready = new();
    private readonly Queue<double> _recentPageSeconds = new();
    private readonly HashSet<string> _activeKeys = new(StringComparer.Ordinal);
    private Action<UpscaleProgress>? _notify;
    private UpscalePlan? _plan;
    private UpscaleJobPhase _phase = UpscaleJobPhase.Preparing;
    private UpscaleProgress? _latest;
    private int _pagesNew, _pagesFromCache;
    private int _currentPage = -1, _tileDone, _tileTotal;
    private int _currentChapter = -1, _chapterDone;
    private string _currentLabel = "";
    private string _providerName = "准备中", _fallbackMessage = "";
    private bool _fallbackOccurred;

    public UpscaleJob(string sourcePath, IReadOnlyList<BookProvider.Chapter>? chapters, int expectedPages, UpscaleCacheStore store)
    {
        _sourcePath = Path.GetFullPath(sourcePath);
        _chapters = chapters?.ToArray();
        _expectedPages = expectedPages;
        _store = store;
    }

    public UpscaleProgress Latest => _latest ?? new UpscaleProgress { Phase = UpscaleJobPhase.Preparing, PagesTotal = _expectedPages, Message = "准备中" };
    public TimeSpan Elapsed => _clock.Elapsed;
    public TimeSpan CurrentPageElapsed => _pageClock.Elapsed;
    public bool IsFallback => _fallbackOccurred;
    public string FallbackMessage => _fallbackMessage;
    internal Func<bool, IUpscaleBackend>? TestBackendFactory { get; set; }

    /// <summary>解码线程调用：仅返回已经提交到磁盘的增强页；没有则调用方回退原图。</summary>
    public string? GetReadyPath(int pageIndex) =>
        _ready.TryGetValue(pageIndex, out string? path) && File.Exists(path) ? path : null;

    /// <summary>已提交的页号（按升序）。UI 只把这个集合交给画布递增换装版本，不读盘。</summary>
    /// <summary>不触碰文件系统；返回的路径仍由后台解码器在打开前验证。供 UI 回调线程安全地取已提交页号。</summary>
    public IReadOnlyList<int> GetReadyPageIndices() => _ready.Keys.OrderBy(i => i).ToArray();

    private void PruneReadyFiles()
    {
        foreach (var pair in _ready)
            if (!File.Exists(pair.Value)) _ready.TryRemove(pair.Key, out _);
    }

    private UpscaleProgress BuildSnapshot(UpscaleJobPhase phase, string message)
    {
        int total = _plan?.TotalPages ?? _expectedPages;
        int allowed = 0;
        while (allowed < total && _ready.ContainsKey(allowed)) allowed++;
        double? avg = _recentPageSeconds.Count > 0 ? _recentPageSeconds.Average() : null;
        TimeSpan? eta = null;
        if (phase == UpscaleJobPhase.Running && avg is double a)
        {
            int remaining = Math.Max(0, total - _ready.Count);
            if (remaining > 0)
            {
                double fraction = _tileTotal > 0 ? Math.Clamp((double)_tileDone / _tileTotal, 0, 1) : 0;
                double equivalent = Math.Max(0, remaining - 1) + (1 - fraction);
                eta = TimeSpan.FromSeconds(Math.Min(a * equivalent, TimeSpan.MaxValue.TotalSeconds / 2));
            }
        }
        return new UpscaleProgress
        {
            Phase = phase, IsBook = _plan?.IsBook ?? false, ChapterCount = _plan?.Chapters.Count ?? 1,
            PagesTotal = total, PagesReady = _ready.Count, PagesFromCache = _pagesFromCache, PagesNew = _pagesNew,
            AllowedPrefixPages = allowed, CurrentChapterIndex = _currentChapter,
            CurrentChapterOrdinal = _currentChapter >= 0 && _plan is not null ? _plan.Chapters[_currentChapter].Ordinal : 0,
            CurrentChapterLabel = _currentLabel, CurrentChapterPagesDone = _chapterDone,
            CurrentChapterPagesTotal = _currentChapter >= 0 && _plan is not null ? _plan.Chapters[_currentChapter].PageCount : 0,
            CurrentPageIndex = _currentPage, TileDone = _tileDone, TileTotal = _tileTotal,
            Elapsed = _clock.Elapsed, CurrentPageElapsed = _pageClock.Elapsed,
            AveragePageSeconds = avg, EstimatedRemaining = eta, ProviderName = _providerName,
            FallbackOccurred = _fallbackOccurred, Message = message,
        };
    }

    private void Report(UpscaleJobPhase phase, string message)
    {
        _phase = phase;
        var snap = BuildSnapshot(phase, message);
        _latest = snap;
        try { _notify?.Invoke(snap); }
        catch (Exception ex) { Log.W("AI超分进度回调异常（不影响任务）：" + ex.Message); }
    }

    private static IPageProvider OpenProvider(string path, IReadOnlyList<BookProvider.Chapter>? chapters) =>
        chapters is { Count: > 0 } ? new BookProvider(chapters, path) : PageSourceFactory.Open(path);

    public void Run(CancellationToken token, Action<UpscaleProgress> notify)
    {
        _notify = notify;
        _clock.Restart();
        UpscaleJobPhase terminal = UpscaleJobPhase.Failed;
        string finalMessage = "处理中断";
        try
        {
            Report(UpscaleJobPhase.Preparing, "正在检查当前内容与本地缓存…");
            token.ThrowIfCancellationRequested();
            using IPageProvider provider = OpenProvider(_sourcePath, _chapters);
            var plan = UpscalePlan.FromProvider(provider, _expectedPages);
            _plan = plan;
            _pagesFromCache = 0;
            // 先取回条目（指纹只读源文件元数据）。活动条目在运行中不被 LRU 回收。
            var entries = new List<UpscaleCacheEntry>();
            foreach (var chapter in plan.Chapters)
            {
                var entry = _store.GetOrOpenEntry(chapter.SourcePath, chapter.Fingerprint);
                entries.Add(entry);
                _activeKeys.Add(entry.Key);
            }
            _store.EnforceLimit(_activeKeys);

            for (int ci = 0; ci < plan.Chapters.Count; ci++)
            {
                var chapter = plan.Chapters[ci];
                for (int local = 0; local < chapter.PageCount; local++)
                {
                    if (_store.TryGetPagePath(entries[ci], local, out string path))
                        _ready[chapter.StartPage + local] = path;
                }
            }
            PruneReadyFiles();
            _pagesFromCache = _ready.Count;
            Report(UpscaleJobPhase.Preparing, $"本地已有 {_pagesFromCache}/{plan.TotalPages} 页可复用");

            if (_ready.Count == plan.TotalPages)
            {
                terminal = UpscaleJobPhase.Completed;
                finalMessage = "全部页已命中本地缓存，未重新推理";
            }
            else
            {
                token.ThrowIfCancellationRequested();
                Report(UpscaleJobPhase.LoadingModel, "正在载入内置模型并热身（首次可能较慢）…");
                byte[] model = UpscaleModelInfo.LoadVerifiedModel();
                using var upscaler = new AdaptiveUpscaler(model) { BackendFactory = TestBackendFactory };
                upscaler.FallbackNotice = message =>
                {
                    _providerName = "CPU"; _fallbackOccurred = true; _fallbackMessage = message;
                    _recentPageSeconds.Clear();
                    Report(_phase, message);
                };
                upscaler.Prepare(token);
                _providerName = upscaler.ProviderName;
                _fallbackOccurred = upscaler.FallbackOccurred;
                _fallbackMessage = upscaler.FallbackMessage;
                Report(UpscaleJobPhase.Running, upscaler.FallbackOccurred ? _fallbackMessage : "模型已就绪，开始逐页处理");

                for (int ci = 0; ci < plan.Chapters.Count; ci++)
                {
                    var chapter = plan.Chapters[ci];
                    _currentChapter = ci; _currentLabel = chapter.Label; _chapterDone = 0;
                    var entry = entries[ci];
                    for (int local = 0; local < chapter.PageCount; local++)
                    {
                        int global = chapter.StartPage + local;
                        if (_ready.ContainsKey(global)) { _chapterDone++; continue; }
                        token.ThrowIfCancellationRequested();
                        _currentPage = global; _tileDone = 0; _tileTotal = 0;
                        _pageClock.Restart();
                        Report(UpscaleJobPhase.Running, "正在读取并处理当前页…");
                        SourcePixels pixels;
                        using (Stream stream = provider.OpenPage(global))
                            pixels = UpscaleImageCodec.Decode(stream);
                        _tileTotal = ((pixels.Width + UpscaleModelInfo.Tile - 1) / UpscaleModelInfo.Tile) *
                                     ((pixels.Height + UpscaleModelInfo.Tile - 1) / UpscaleModelInfo.Tile);
                        Report(UpscaleJobPhase.Running, $"正在推理第 {local + 1}/{chapter.PageCount} 页");
                        var result = upscaler.Upscale(pixels, (done, total) =>
                        {
                            _tileDone = done;
                            _providerName = upscaler.ProviderName;
                            Report(UpscaleJobPhase.Running, $"正在推理第 {local + 1}/{chapter.PageCount} 页");
                        }, token);
                        byte[] jpeg = UpscaleImageCodec.EncodeJpeg(result.Pixels, result.Width, result.Height, result.IsGray);
                        double seconds = _pageClock.Elapsed.TotalSeconds;
                        string path = _store.CommitPage(entry, local, result.Width, result.Height, result.IsGray, jpeg, seconds, _providerName);
                        _ready[global] = path;
                        _pagesNew++; _chapterDone++;
                        _recentPageSeconds.Enqueue(seconds);
                        while (_recentPageSeconds.Count > 3) _recentPageSeconds.Dequeue();
                        _tileDone = _tileTotal;
                        Report(UpscaleJobPhase.Running, $"已完成第 {local + 1}/{chapter.PageCount} 页，可立即阅读");
                    }
                }
                terminal = UpscaleJobPhase.Completed;
                finalMessage = $"全部 {plan.TotalPages} 页已处理完成：本次新处理 {_pagesNew} 页，复用缓存 {_pagesFromCache} 页";
            }
        }
        catch (OperationCanceledException)
        {
            terminal = UpscaleJobPhase.Cancelled;
            finalMessage = "已取消。已完成的页已保留在缓存，下次可继续；当前页保持原图。";
        }
        catch (Exception ex)
        {
            terminal = UpscaleJobPhase.Failed;
            finalMessage = "处理中断：" + ex.Message + "。已完成的页保留，当前页回退原图。";
            Log.W("AI超分任务失败：" + ex);
        }
        finally
        {
            _pageClock.Stop();
            // 结束后释放活动保护，严格按总上限回收最久未用条目（当前书通常小于 2GB，不受影响）。
            if (_activeKeys.Count > 0)
            {
                try
                {
                    _store.EnforceLimit();
                    int before = _ready.Count;
                    PruneReadyFiles();
                    if (_ready.Count < before) finalMessage += $" 缓存上限已回收 {before - _ready.Count} 页，重新打开可再生成。";
                }
                catch (Exception ex) { Log.W("AI超分缓存回收失败：" + ex.Message); }
            }
            Report(terminal, finalMessage);
            _notify = null;
        }
    }
}
