using System.Buffers;
using System.IO;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ToonReader;

/// <summary>一段连续纯色行（源像素坐标，Y1 为开区间）。</summary>
public sealed class PanelGapRun
{
    public int Y0 { get; set; }
    public int Y1 { get; set; }
    public int Length => Math.Max(0, Y1 - Y0);
}

/// <summary>一页的分析结果：源图高度 + 全部间隙。缓存里只存这个（几十字节级）。</summary>
public sealed class PanelPageGaps
{
    public int PageIndex { get; set; }
    public int Height { get; set; }
    /// <summary>生成这份间隙表时的检测器版本。旧缓存没有该字段，按 0 处理，读到后必须重扫。</summary>
    public int DetectorVersion { get; set; }
    public List<PanelGapRun> Gaps { get; set; } = new();
}

/// <summary>分格的一段来源：页号 + 纵向裁剪区间（0~1 的页面比例，解码宽度变化也稳定）。</summary>
public readonly record struct PanelSegment(int PageIndex, float Y0, float Y1)
{
    public float HeightFraction => Math.Max(0f, Y1 - Y0);
}

/// <summary>一个可显示的格子。条漫常在页边界把同一格截断，所以一格可能由相邻页的
/// 多段组成（自上而下拼接）；单页格只有一个 Segment。</summary>
public sealed class PanelSlice
{
    public IReadOnlyList<PanelSegment> Segments { get; }
    public int PageIndex => Segments[0].PageIndex;
    public int LastPageIndex => Segments[^1].PageIndex;
    public float Y0 => Segments[0].Y0;
    public float Y1 => Segments[^1].Y1;
    public bool SpansPages => Segments.Count > 1;

    public PanelSlice(int pageIndex, float y0, float y1)
        : this(new[] { new PanelSegment(pageIndex, y0, y1) })
    {
    }

    public PanelSlice(IReadOnlyList<PanelSegment> segments)
    {
        if (segments.Count == 0) throw new ArgumentException("分格至少需要一段", nameof(segments));
        Segments = segments;
    }

    public PanelSlice Append(PanelSlice next)
    {
        var all = new List<PanelSegment>(Segments.Count + next.Segments.Count);
        all.AddRange(Segments);
        all.AddRange(next.Segments);
        return new PanelSlice(all);
    }

    /// <summary>当前页的这一纵向位置是否落在本格内（跨页格每一段都要查）。</summary>
    public bool Contains(int pageIndex, float fraction)
    {
        foreach (var s in Segments)
            if (s.PageIndex == pageIndex && fraction >= s.Y0 && fraction < s.Y1) return true;
        return false;
    }

    /// <summary>本格在当前页覆盖的纵向范围；没有这一段时返回 false。</summary>
    public bool TryGetSegment(int pageIndex, out float y0, out float y1)
    {
        foreach (var s in Segments)
        {
            if (s.PageIndex == pageIndex)
            {
                y0 = s.Y0; y1 = s.Y1;
                return true;
            }
        }
        y0 = y1 = 0f;
        return false;
    }
}

/// <summary>提示卡和 HUD 用的摘要。</summary>
public sealed class PanelSummary
{
    public int PageCount { get; set; }
    public int PagesWithGaps { get; set; }
    public int PanelCount { get; set; }
    public double DetectionRate => PageCount <= 0 ? 0 : PagesWithGaps / (double)PageCount;
    public double Coverage { get; set; }
}

/// <summary>一次完整分析/从缓存重建后的结果。</summary>
public sealed class PanelAnalysisResult
{
    public string Fingerprint { get; set; } = "";
    public List<PanelPageGaps> Pages { get; set; } = new();
    public List<PanelSlice> Panels { get; set; } = new();
    public PanelSummary Summary { get; set; } = new();
}

/// <summary>数据库里一章的 PanelCache + PanelModeDecision 组合。</summary>
public sealed class PanelCacheRecord
{
    public string Fingerprint { get; set; } = "";
    public int Decision { get; set; }
    /// <summary>缓存是旧检测算法留下的：页面和决策可以读出来，但间隙不能继续用来生成格。</summary>
    public bool NeedsRescan { get; set; }
    public List<PanelPageGaps> Pages { get; set; } = new();
}

/// <summary>阶段 2：自动分格算法与面板提取。
/// 先找整行纯色间隙；水印/压缩噪声会让整行无法完全同色，因此另加"近似背景行"：
/// 以该行各通道中位色为背景，≥ nearRatio 的像素在 tolerance 内就视为空白。
/// 纯色间隙（≥ minGap）与近似空白连续段取并集：并集段 ≥ minNearGap，或包含一段
/// 纯色间隙（≥ minGap）时才成立。这样能容忍页脚水印、文字和噪声，又不会把整行
/// 接近平涂的画面误判成空白。只把间隙表写缓存，像素用完即丢。</summary>
public static class PanelAnalyzer
{
    public const int DefaultTolerance = 12;
    public const int DefaultMinGap = 5;
    public const double DefaultNearRatio = 0.98;
    public const int DefaultMinNearGap = 20;
    /// <summary>间隙检测算法版本；间隙语义改变时加一。旧缓存没有版本字段（0）会失效重扫。</summary>
    public const int DetectorVersion = 4;

    // 页面底部独立水印带：高度小、整带墨量低、左右两端都有字/标。页尾站点水印只占
    // 很小面积且不是剧情；保留它既会多出一个无意义的小格，也可能把相邻页误接起来。
    private const int WatermarkMinHeight = 24;
    private const int WatermarkMaxHeight = 100;
    private const double WatermarkMaxInk = 0.40;
    private const double WatermarkMinSideInk = 0.05;
    // 小于这个高度的内容视为压缩/抗锯齿残渣，不单独成格；不向上合并，避免吞掉相邻间隙。
    private const int MinContentHeight = 8;

    /// <summary>逐行容错检测。BGRA32（stride 可大于 w*4）。返回源像素坐标的间隙表。</summary>
    public static List<PanelGapRun> DetectGaps(byte[] bgra, int w, int h, int stride,
        int tolerance = DefaultTolerance, int minGap = DefaultMinGap,
        double nearRatio = DefaultNearRatio, int minNearGap = DefaultMinNearGap)
    {
        var result = new List<PanelGapRun>();
        if (w <= 0 || h <= 0 || stride < w * 4) return result;
        nearRatio = Math.Clamp(nearRatio, 0.5, 1.0);
        int minClose = (int)Math.Ceiling(w * nearRatio);
        var histB = new int[256];
        var histG = new int[256];
        var histR = new int[256];
        int runStart = -1, pureStart = -1;
        bool hasPureGap = false;
        for (int y = 0; y < h; y++)
        {
            int off = y * stride;
            int minB = 255, maxB = 0, minG = 255, maxG = 0, minR = 255, maxR = 0;
            bool pure = true;
            for (int x = 0; x < w; x++)
            {
                int i = off + x * 4;
                int b = bgra[i], g = bgra[i + 1], r = bgra[i + 2];
                if (b < minB) minB = b; if (b > maxB) maxB = b;
                if (g < minG) minG = g; if (g > maxG) maxG = g;
                if (r < minR) minR = r; if (r > maxR) maxR = r;
                if (maxB - minB > tolerance || maxG - minG > tolerance || maxR - minR > tolerance)
                {
                    pure = false;
                    break;
                }
            }
            bool near = pure;
            if (!pure)
            {
                Array.Clear(histB, 0, 256);
                Array.Clear(histG, 0, 256);
                Array.Clear(histR, 0, 256);
                for (int x = 0; x < w; x++)
                {
                    int i = off + x * 4;
                    histB[bgra[i]]++;
                    histG[bgra[i + 1]]++;
                    histR[bgra[i + 2]]++;
                }
                double mb = HistogramMedian(histB, w);
                double mg = HistogramMedian(histG, w);
                double mr = HistogramMedian(histR, w);
                int close = 0;
                for (int x = 0; x < w; x++)
                {
                    int i = off + x * 4;
                    if (Math.Abs(bgra[i] - mb) <= tolerance &&
                        Math.Abs(bgra[i + 1] - mg) <= tolerance &&
                        Math.Abs(bgra[i + 2] - mr) <= tolerance)
                        close++;
                }
                near = close >= minClose;
            }

            bool isGap = pure || near;
            if (isGap)
            {
                if (runStart < 0) { runStart = y; pureStart = -1; hasPureGap = false; }
                if (pure)
                {
                    if (pureStart < 0) pureStart = y;
                    if (y - pureStart + 1 >= minGap) hasPureGap = true;
                }
                else pureStart = -1;
            }
            else if (runStart >= 0)
            {
                int len = y - runStart;
                // 并集长度 ≥ minNearGap，或者包含一段旧算法就能确认的纯色间隙。
                if (len >= minGap && (len >= minNearGap || hasPureGap))
                    result.Add(new PanelGapRun { Y0 = runStart, Y1 = y });
                runStart = -1;
                pureStart = -1;
                hasPureGap = false;
            }
        }
        if (runStart >= 0)
        {
            int len = h - runStart;
            if (len >= minGap && (len >= minNearGap || hasPureGap))
                result.Add(new PanelGapRun { Y0 = runStart, Y1 = h });
        }

        AbsorbWatermarkFooter(result, bgra, w, h, stride, tolerance);
        return result;
    }

    /// <summary>该行各通道的中位数（偶数宽度取中间两值的平均，与常见图像统计一致）。</summary>
    private static double HistogramMedian(int[] hist, int count)
    {
        int k1 = (count - 1) / 2, k2 = count / 2;
        int v1 = -1, v2 = -1, cumulative = 0;
        for (int i = 0; i < 256; i++)
        {
            cumulative += hist[i];
            if (v1 < 0 && cumulative > k1) v1 = i;
            if (v2 < 0 && cumulative > k2) { v2 = i; break; }
        }
        return (v1 + v2) / 2.0;
    }

    /// <summary>页面底部若只剩一条低墨量、左右两端都有内容的孤立水印带，把它并入上方间隙。
    /// 只处理高度 ≤100px 的页尾带；与上方画面连在一起的页尾（高度更大或含画面）
    /// 绝不吞掉，以免误删真正的格。</summary>
    private static void AbsorbWatermarkFooter(List<PanelGapRun> gaps, byte[] bgra, int w, int h, int stride, int tolerance)
    {
        // 最后一段内容：间隙表之后若还有内容，它就是页尾段。
        int lastY0 = -1, lastY1 = -1;
        int cursor = 0;
        foreach (var g in gaps)
        {
            int g0 = Math.Clamp(g.Y0, 0, h), g1 = Math.Clamp(g.Y1, 0, h);
            if (g0 > cursor) { lastY0 = cursor; lastY1 = g0; }
            cursor = Math.Max(cursor, g1);
        }
        if (cursor < h) { lastY0 = cursor; lastY1 = h; }
        if (lastY0 < 0 || lastY1 != h) return;
        int bh = lastY1 - lastY0;
        if (bh < WatermarkMinHeight || bh > WatermarkMaxHeight) return;
        // 必须确实由上方间隙隔开；否则可能是整页只有一条水印，不能直接当空白删。
        if (gaps.Count == 0 || gaps[^1].Y1 != lastY0) return;

        var histB = new int[256];
        var histG = new int[256];
        var histR = new int[256];
        long ink = 0, leftInk = 0, rightInk = 0;
        int leftW = Math.Max(1, w / 4), rightX = w - leftW;
        for (int y = lastY0; y < lastY1; y++)
        {
            int off = y * stride;
            Array.Clear(histB, 0, 256);
            Array.Clear(histG, 0, 256);
            Array.Clear(histR, 0, 256);
            for (int x = 0; x < w; x++)
            {
                int i = off + x * 4;
                histB[bgra[i]]++;
                histG[bgra[i + 1]]++;
                histR[bgra[i + 2]]++;
            }
            double mb = HistogramMedian(histB, w);
            double mg = HistogramMedian(histG, w);
            double mr = HistogramMedian(histR, w);
            for (int x = 0; x < w; x++)
            {
                int i = off + x * 4;
                bool isInk = Math.Abs(bgra[i] - mb) > tolerance ||
                             Math.Abs(bgra[i + 1] - mg) > tolerance ||
                             Math.Abs(bgra[i + 2] - mr) > tolerance;
                if (!isInk) continue;
                ink++;
                if (x < leftW) leftInk++;
                if (x >= rightX) rightInk++;
            }
        }
        double total = ink / (double)(w * bh);
        double left = leftInk / (double)(leftW * bh);
        double right = rightInk / (double)(leftW * bh);
        if (total <= WatermarkMaxInk && left >= WatermarkMinSideInk && right >= WatermarkMinSideInk)
            gaps[^1].Y1 = h;
    }

    /// <summary>把一页拆成可显示的格子。用户实测要求“尽量逐格切开”：不再把短内容段
    /// 并进相邻段（短段合并会吞掉已经检出的间隙，重新把相邻画面粘在一起）。
    /// 每个内容段独立成格；小于 8px 的压缩残渣忽略。</summary>
    public static List<PanelSlice> BuildPanels(int pageIndex, PanelPageGaps pg)
    {
        // 解码失败的页仍保留为一个整页格（与 Summary 的覆盖口径一致）；空白页则跳过。
        if (pg.Height <= 0) return new List<PanelSlice> { new(pageIndex, 0f, 1f) };
        int h = Math.Max(1, pg.Height);
        var gaps = pg.Gaps.Where(g => g.Y1 > g.Y0).OrderBy(g => g.Y0).ToList();
        var runs = new List<(int Y0, int Y1)>();
        int cursor = 0;
        foreach (var g in gaps)
        {
            int g0 = Math.Clamp(g.Y0, 0, h), g1 = Math.Clamp(g.Y1, 0, h);
            if (g0 > cursor) runs.Add((cursor, g0));
            cursor = Math.Max(cursor, g1);
        }
        if (cursor < h) runs.Add((cursor, h));
        if (runs.Count == 0) return new List<PanelSlice>();

        var result = new List<PanelSlice>(runs.Count);
        foreach (var (y0, y1) in runs)
        {
            if (y1 - y0 < MinContentHeight) continue;
            result.Add(new PanelSlice(pageIndex, Math.Clamp(y0 / (float)h, 0f, 1f),
                                                    Math.Clamp(y1 / (float)h, 0f, 1f)));
        }
        return result;
    }

    public static PanelAnalysisResult BuildResult(string fingerprint, List<PanelPageGaps> pages)
    {
        var r = new PanelAnalysisResult { Fingerprint = fingerprint, Pages = pages };
        int withGaps = 0;
        double contentRows = 0;
        // 条漫的一格可能被切在两张图片的交界处：上一页内容顶到页底、下一页内容又从页顶
        // 直接开始，且两页都没有留白间隙。若不合并，同一格会被拆成上下两半分别放大显示。
        // 这里把这种"页底 + 下一页页顶"的相邻段接成一格；只有真正顶到页底的才继续向后接。
        const float EdgeEps = 0.0005f;
        PanelSlice? pending = null;
        foreach (var pg in pages.OrderBy(p => p.PageIndex))
        {
            if (pg.Gaps.Count > 0) withGaps++;
            var panels = BuildPanels(pg.PageIndex, pg);
            if (panels.Count == 0)
            {
                // 空白页/只剩水印的页面会产出零格；上一页贴底的格不能跨过一页空白去接下一页。
                if (pending is not null) { r.Panels.Add(pending); pending = null; }
            }
            else for (int i = 0; i < panels.Count; i++)
            {
                var panel = panels[i];
                bool canContinue = pg.Height > 0 && i == panels.Count - 1 && panel.Y1 >= 1f - EdgeEps;
                if (pending is not null)
                {
                    bool join = pg.Height > 0 && panel.Y0 <= EdgeEps
                        && pending.LastPageIndex + 1 == pg.PageIndex;
                    if (join)
                    {
                        pending = pending.Append(panel);
                        if (!canContinue) { r.Panels.Add(pending); pending = null; }
                        continue;
                    }
                    r.Panels.Add(pending);
                    pending = null;
                }
                if (canContinue) pending = panel;
                else r.Panels.Add(panel);
            }
            // “覆盖”指画面里真正有内容的部分（1 - 空白间隙占比）；解码失败/无高度页按整页有内容算。
            int h = Math.Max(1, pg.Height);
            int gapRows = pg.Gaps.Sum(g => Math.Max(0, Math.Min(g.Y1, h) - Math.Max(g.Y0, 0)));
            contentRows += 1.0 - Math.Clamp(gapRows / (double)h, 0.0, 1.0);
        }
        if (pending is not null) r.Panels.Add(pending);
        r.Summary = new PanelSummary
        {
            PageCount = pages.Count,
            PagesWithGaps = withGaps,
            PanelCount = r.Panels.Count,
            Coverage = pages.Count == 0 ? 0 : Math.Clamp(contentRows / pages.Count, 0, 1),
        };
        return r;
    }

    /// <summary>在后台线程分析整个来源（当前实现把一部合订本视为一章）。
    /// 单独打开一个 provider：避免与解码线程同时读同一个压缩包。
    /// 单页失败/取消都不影响其它页：失败页退化成整页一格。</summary>
    public static PanelAnalysisResult Analyze(IPageProvider provider, string fingerprint,
        Action<int, int>? progress, CancellationToken token,
        int tolerance = DefaultTolerance, int minGap = DefaultMinGap)
    {
        var pages = AnalyzeRangeCore(provider, 0, provider.Pages.Count, progress, token, tolerance, minGap);
        return BuildResult(fingerprint, pages);
    }

    /// <summary>只分析一段连续页（通常是一章）。页脚重复标识只在本段内聚类；
    /// 返回的 PageIndex 是来源里的全局页号，可直接与其它章的结果合并。</summary>
    public static List<PanelPageGaps> AnalyzeRange(IPageProvider provider, int startPage, int pageCount,
        Action<int, int>? progress, CancellationToken token,
        int tolerance = DefaultTolerance, int minGap = DefaultMinGap)
    {
        if (startPage < 0 || pageCount < 0 || startPage + pageCount > provider.Pages.Count)
            throw new ArgumentOutOfRangeException(nameof(startPage));
        return AnalyzeRangeCore(provider, startPage, pageCount, progress, token, tolerance, minGap);
    }

    private static List<PanelPageGaps> AnalyzeRangeCore(IPageProvider provider, int startPage, int total,
        Action<int, int>? progress, CancellationToken token,
        int tolerance, int minGap)
    {
        var pages = new List<PanelPageGaps>(total);
        // 页脚重复标识只在章节内聚类，像素用完即丢；真正生效的是被吸收的间隙。
        var footerMarks = new List<FooterMarkCandidate>();
        var removedByPage = new int[total];
        int removedFalseGaps = 0;
        for (int i = 0; i < total; i++)
        {
            token.ThrowIfCancellationRequested();
            byte[]? buf = null;
            try
            {
                int pageIndex = startPage + i;
                buf = DecodePage(provider, pageIndex, out int w, out int h);
                int stride = w * 4;
                var gaps = DetectGaps(buf, w, h, stride, tolerance, minGap);
                // 二次复核只删"同一对象内部"的假间隙，并把页尾小条交给章级聚类。
                // 先看原始页尾条：它若是重复水印，后面的无桥合并不能把它和上方拟声词接走。
                var footerProbe = PanelCleanup.TryCollectFooterMark(gaps, buf, w, h, stride, tolerance, i);
                removedByPage[i] = PanelCleanup.RemoveFalseGaps(gaps, buf, w, h, stride, tolerance,
                    footerProbe?.Y0 ?? -1);
                removedFalseGaps += removedByPage[i];
                var footerMark = PanelCleanup.TryCollectFooterMark(gaps, buf, w, h, stride, tolerance, i);
                if (footerMark is not null) footerMarks.Add(footerMark);
                pages.Add(new PanelPageGaps
                {
                    PageIndex = i,
                    Height = h,
                    DetectorVersion = DetectorVersion,
                    Gaps = gaps,
                });
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                Log.W($"分格分析 page#{startPage + i + 1} 失败，按整页一格处理：{ex.Message}");
                pages.Add(new PanelPageGaps
                {
                    PageIndex = i,
                    Height = 0,
                    DetectorVersion = DetectorVersion,
                });
            }
            finally
            {
                if (buf is not null) ArrayPool<byte>.Shared.Return(buf);
            }
            progress?.Invoke(i + 1, total);
        }
        int removedFooterMarks = PanelCleanup.RemoveRepeatedFooterMarks(pages, footerMarks);
        // 无桥合并在页尾候选处暂时让了路，免得把真正的重复水印接进上方内容。
        // 聚类后确认不是水印的候选，再让这些页按正常路径合一次；只有少数页需要重解码。
        foreach (var candidate in footerMarks)
        {
            if (!PanelCleanup.FooterRunStillPresent(pages[candidate.PageIndex], candidate.Y0, candidate.Y1))
                continue;
            token.ThrowIfCancellationRequested();
            byte[]? buf = null;
            try
            {
                buf = DecodePage(provider, startPage + candidate.PageIndex, out int w, out int h);
                int stride = w * 4;
                var gaps = DetectGaps(buf, w, h, stride, tolerance, minGap);
                int removedHere = PanelCleanup.RemoveFalseGaps(gaps, buf, w, h, stride, tolerance);
                removedFalseGaps += Math.Max(0, removedHere - removedByPage[candidate.PageIndex]);
                var page = pages[candidate.PageIndex];
                page.Gaps = gaps;
                page.Height = h;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                Log.W($"分格复核 page#{startPage + candidate.PageIndex + 1} 补合并失败，保留保守结果：{ex.Message}");
            }
            finally
            {
                if (buf is not null) ArrayPool<byte>.Shared.Return(buf);
            }
        }
        if (removedFalseGaps > 0 || removedFooterMarks > 0)
            Log.W($"分格复核：删除对象内部假间隙 {removedFalseGaps} 处，吸收重复页尾标识 {removedFooterMarks} 处 " +
                  $"（候选 {footerMarks.Count}）");
        if (startPage != 0)
        {
            foreach (var page in pages) page.PageIndex += startPage;
        }
        return pages;
    }

    private static byte[] DecodePage(IPageProvider provider, int pageIndex, out int w, out int h)
    {
        using var stream = provider.OpenPage(pageIndex);
        var bi = new BitmapImage();
        bi.BeginInit();
        bi.StreamSource = stream;
        bi.CacheOption = BitmapCacheOption.OnLoad;
        bi.EndInit();
        bi.Freeze();

        var fcb = new FormatConvertedBitmap(bi, PixelFormats.Bgra32, null, 0);
        fcb.Freeze();
        w = fcb.PixelWidth;
        h = fcb.PixelHeight;
        if (w <= 0 || h <= 0) throw new InvalidDataException($"非法尺寸 {w}x{h}");
        int stride = w * 4;
        var buf = ArrayPool<byte>.Shared.Rent(stride * h);
        try
        {
            fcb.CopyPixels(buf, stride, 0);
            return buf;
        }
        catch
        {
            ArrayPool<byte>.Shared.Return(buf);
            throw;
        }
    }

    public static string SerializePages(List<PanelPageGaps> pages) =>
        JsonSerializer.Serialize(pages);

    public static List<PanelPageGaps>? DeserializePages(string json)
    {
        try { return JsonSerializer.Deserialize<List<PanelPageGaps>>(json); }
        catch { return null; }
    }

    /// <summary>缓存里的间隙是否由当前检测算法生成。空列表或任一页版本不符都算过期。</summary>
    public static bool PagesAreCurrent(List<PanelPageGaps> pages) =>
        pages.Count > 0 && pages.All(p => p.DetectorVersion == DetectorVersion);
}
