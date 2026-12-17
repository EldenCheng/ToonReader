using System.Buffers;

namespace ToonReader;

/// <summary>页脚重复标识候选：只在章节内部使用，不写缓存。真正生效的是被吸收掉的间隙。</summary>
internal sealed class FooterMarkCandidate
{
    public int PageIndex { get; init; }
    public int Y0 { get; init; }
    public int Y1 { get; init; }
    public byte[] Signature { get; init; } = Array.Empty<byte>();
    public double Aspect { get; init; }
}

/// <summary>检测器 v4 的二次复核。
///
/// 第一遍仍按 v2 的方式找"整行接近空白"的候选间隙；这里做四件保守的事：
/// 1. 如果某个候选间隙至少一侧基本是留白/文字/拟声词（不是画面），并且有同一对象的
///    墨迹跨过这个间隙；或者两侧都是横向对齐、邻近且尚无完整封闭外框的文字/拟声词
///    碎片，也合并。
///    合并后是否还能继续视为"留白/文字/拟声词"，按整组跨度重新判断，不沿用某一段的
///    旧结论。框线单独成段时可能暂时像画面，和框内文字合并后应继续接完同一对象内部的
///    其它间隙；真正并入画面后，整组也会重新判否。两侧都是画面时绝不删，避免把两个
///    大格接起来。
/// 2. 对白/旁白框被页边界切成两半时，框线会一直画到页边、框内只剩一段空白。页边间隙
///    没有上下两块内容，第 1 条看不到它；若相邻整段仍是留白/文字且框线贴到页边，就删掉
///    页边间隙，后续跨页拼接会把两半接回同一格。竖框线贴页面左右边缘的整页外框线不算。
/// 3. 在章节范围收集页尾小条，聚类出重复出现的低墨量标识；只吸收真正重复、且与画面
///    隔离的页尾条。单页标识、页码、重合在画面上的水印都不动。
/// 4. 为防把重复页尾水印接进上方内容，页尾候选处的无桥合并在首轮暂停；聚类确认不是
///    水印后，再对这几页补做一次。最终结果仍只来自间隙表。
///
/// 轻量、确定、只用局部像素；不依赖 OCR、模型或网络。所有修正都会落到间隙表里，
/// 因此从缓存重建的结果与现场分析一致。</summary>
internal static class PanelCleanup
{
    // 允许的对象内部间隙通常远小于这个长度；长的纯空白间隙只做连通性测试，不会因为
    // "面板很薄"就合并任何东西。
    private const int BridgePad = 4;
    // 页尾标识条的高度上限（相对页宽）。不把屏幕像素当阈值，避免缩放后的截图口径漂移。
    private const double FooterMaxHeightPerWidth = 0.25;
    // 页尾标识必须落在页面下部；分不清是页脚还是普通小格时宁可保留。
    private const double FooterMinBottomFraction = 0.60;
    private const int SignatureWidth = 32;
    private const int SignatureHeight = 12;
    private const double MaxAspectDiff = 0.28;
    private const double SignatureMaxError = 40.0;
    // 低于这条线的带子更可能是画面而不是留白/气泡边线；但气泡的圆角边框带只有
    // 约三分之一的墨迹，所以留一点余量，且仍要求几乎无彩色。
    private const double OverlayMinBackground = 0.65;
    private const double OverlayMaxColored = 0.10;
    private const double OverlayMaxDetail = 0.40;
    // 没有墨迹连通、但两块孤立文字/拟声词紧贴并上下对齐时，也视为同一对象被拆开。
    // 体量窄的竖排文字或拟声词允许稍大的字间缝；宽气泡/画格不允许。
    private const double FallbackGapPerWidth = 0.05;
    private const double FallbackNarrowGapPerWidth = 0.08;
    private const double FallbackNarrowWidthPerWidth = 0.35;
    private const double FallbackMinWidthOverlap = 0.25;
    // 带封闭外框的气泡/对话框：内部大洞说明它本身已经是一个完整对象，不能再靠
    // 邻近关系把另一块文字接进来。单个字形的洞通常很小。
    private const double CompleteFrameMinHoleFraction = 0.20;
    private const double CompleteFrameMinHoleAreaPerPage = 0.0005;
    private const double CompleteFrameMinHoleArea = 256.0;

    /// <summary>删除"同一对象内部的假间隙"，包括框内被页边界切开的空白。
    /// 返回删掉的间隙数。只删间隙，不新建间隙。</summary>
    public static int RemoveFalseGaps(List<PanelGapRun> gaps, byte[] bgra, int w, int h, int stride, int tolerance,
        int protectFallbackBelowY0 = -1)
    {
        if (gaps.Count == 0) return 0;
        var runs = BuildRuns(gaps, h);
        // 只有一段内容的页仍可能是被页边界切开的框：它需要在后面的页边处理里检查
        // 框线是否一直画到页边，所以不能因为内部只有一段就提前返回。
        if (runs.Count == 0) return 0;

        var runEndingAt = new Dictionary<int, int>(runs.Count);
        var runStartingAt = new Dictionary<int, int>(runs.Count);
        for (int i = 0; i < runs.Count; i++)
        {
            runEndingAt[runs[i].Y1] = i;
            runStartingAt[runs[i].Y0] = i;
        }

        int n = runs.Count;
        var parent = new int[n];
        var firstRun = new int[n];
        var lastRun = new int[n];
        var overlayOnly = new bool[n];
        var overlayKnown = new bool[n];
        var shapeKnown = new bool[n];
        var shapes = new OverlayShape[n];
        for (int i = 0; i < n; i++)
        {
            parent[i] = i;
            firstRun[i] = i;
            lastRun[i] = i;
        }

        int Find(int x)
        {
            while (parent[x] != x)
            {
                parent[x] = parent[parent[x]];
                x = parent[x];
            }
            return x;
        }

        // 初始 run 的"只剩留白/文字/线条"属性。合并组是否仍属于这类对象不沿用某一段的
        // 旧判断，而是按整组跨度重算：否则一条较宽的框线独自成段时会被判成画面，
        // 第一处桥接后整组都被锁死，同一个框后面的间隙就再也合不上。
        bool IsOverlay(int runIndex)
        {
            int root = Find(runIndex);
            if (!overlayKnown[root])
            {
                var span = new Run(runs[firstRun[root]].Y0, runs[lastRun[root]].Y1);
                overlayOnly[root] = IsOverlayLike(span, bgra, w, h, stride, tolerance);
                overlayKnown[root] = true;
            }
            return overlayOnly[root];
        }

        OverlayShape GetShape(int runIndex)
        {
            int root = Find(runIndex);
            if (!shapeKnown[root])
            {
                shapes[root] = AnalyzeOverlayShape(runs[firstRun[root]].Y0, runs[lastRun[root]].Y1,
                    bgra, w, h, stride, tolerance);
                shapeKnown[root] = true;
            }
            return shapes[root];
        }

        void Union(int a, int b)
        {
            int ra = Find(a), rb = Find(b);
            if (ra == rb) return;
            int first = Math.Min(firstRun[ra], firstRun[rb]);
            int last = Math.Max(lastRun[ra], lastRun[rb]);
            parent[rb] = ra;
            overlayKnown[ra] = false;
            firstRun[ra] = first;
            lastRun[ra] = last;
            shapeKnown[ra] = false;
            shapes[ra] = default;
        }

        var remove = new HashSet<PanelGapRun>();
        foreach (var gap in gaps.OrderBy(g => g.Y0))
        {
            int g0 = Math.Clamp(gap.Y0, 0, h);
            int g1 = Math.Clamp(gap.Y1, 0, h);
            if (g1 <= g0) continue;
            if (!runEndingAt.TryGetValue(gap.Y0, out int above) ||
                !runStartingAt.TryGetValue(gap.Y1, out int below))
                continue;

            int ra = Find(above), rb = Find(below);
            if (ra == rb) continue;
            bool aboveOverlay = IsOverlay(above);
            bool belowOverlay = IsOverlay(below);
            bool bridge = false;
            // 正常分格缝可能被页框线等跨过；两侧都是画面时一律不动。
            if (!aboveOverlay && !belowOverlay) continue;
            bridge = HasObjectBridge(gap.Y0, gap.Y1, bgra, w, h, stride, tolerance);
            bool fallback = false;
            if (!bridge && aboveOverlay && belowOverlay &&
                gap.Y1 != protectFallbackBelowY0)
            {
                var a = GetShape(above);
                var b = GetShape(below);
                fallback = CanFallbackMerge(a, b, gap.Y1 - gap.Y0, w);
            }
            if (!bridge && !fallback) continue;
            Union(ra, rb);
            remove.Add(gap);
        }

        if (remove.Count > 0) gaps.RemoveAll(remove.Contains);

        // 章与章之间常把同一个对白/旁白框切在页边界上：框内文字可能都在上一页，也可能
        // 都在下一页，甚至某一页只剩一段空白和框线。由于页边间隙没有上下两块内容，
        // 上面的内部桥接看不到它；若框线一直画到页边，这段空白本来就在框内，不是格间
        // 留白。把这种页边间隙删掉，后续的跨页拼接才会把两半接回同一格。仍然要求框内
        // 整段是留白/文字，且竖框线不在页面左右边缘（排除整页外框线）。
        int edgeRemoved = 0;
        bool leading = gaps.Count > 0 && gaps[0].Y0 == 0;
        if (leading)
        {
            var edgeRuns = BuildRuns(gaps, h);
            if (edgeRuns.Count > 0)
            {
                var edgeFirst = edgeRuns[0];
                var span = new Run(0, edgeFirst.Y1);
                if (IsOverlayLike(span, bgra, w, h, stride, tolerance) &&
                    HasObjectBridge(gaps[0].Y0, gaps[0].Y1, bgra, w, h, stride, tolerance, topPageEdge: true))
                {
                    gaps.Remove(gaps[0]);
                    edgeRemoved++;
                }
            }
        }
        bool trailing = gaps.Count > 0 && gaps[^1].Y1 == h;
        if (trailing)
        {
            var edgeRuns = BuildRuns(gaps, h);
            if (edgeRuns.Count > 0)
            {
                var edgeLast = edgeRuns[^1];
                var span = new Run(edgeLast.Y0, h);
                if (IsOverlayLike(span, bgra, w, h, stride, tolerance) &&
                    HasObjectBridge(gaps[^1].Y0, gaps[^1].Y1, bgra, w, h, stride, tolerance, bottomPageEdge: true))
                {
                    gaps.Remove(gaps[^1]);
                    edgeRemoved++;
                }
            }
        }

        return remove.Count + edgeRemoved;
    }

    /// <summary>页尾小条若是低墨量的孤立对象，给出形旁签名供章节聚类。只收集，不删除。</summary>
    public static FooterMarkCandidate? TryCollectFooterMark(List<PanelGapRun> gaps, byte[] bgra, int w, int h,
        int stride, int tolerance, int pageIndex)
    {
        var runs = BuildRuns(gaps, h);
        if (runs.Count < 2) return null;   // 整页只有一条内容时不猜它是水印
        var last = runs[^1];
        int bh = last.Y1 - last.Y0;
        int maxH = Math.Max(16, (int)Math.Round(w * FooterMaxHeightPerWidth));
        if (bh < 8 || bh > maxH) return null;
        if (last.Y1 < h * FooterMinBottomFraction) return null;

        // 背景取本条的众数色。页尾标识通常压在大面积留白上；取不到稳定背景时跳过。
        var histB = new int[256];
        var histG = new int[256];
        var histR = new int[256];
        for (int y = last.Y0; y < last.Y1; y++)
        {
            int off = y * stride;
            for (int x = 0; x < w; x++)
            {
                int i = off + x * 4;
                histB[bgra[i]]++;
                histG[bgra[i + 1]]++;
                histR[bgra[i + 2]]++;
            }
        }
        double mb = HistogramMedian(histB, w * bh);
        double mg = HistogramMedian(histG, w * bh);
        double mr = HistogramMedian(histR, w * bh);

        var rawMask = new bool[w * bh];
        long ink = 0;
        int sigTol = tolerance + 6;
        for (int y = last.Y0; y < last.Y1; y++)
        {
            int off = y * stride;
            int moff = (y - last.Y0) * w;
            for (int x = 0; x < w; x++)
            {
                int i = off + x * 4;
                int db = Math.Abs(bgra[i] - (int)Math.Round(mb));
                int dg = Math.Abs(bgra[i + 1] - (int)Math.Round(mg));
                int dr = Math.Abs(bgra[i + 2] - (int)Math.Round(mr));
                if (db > tolerance || dg > tolerance || dr > tolerance) ink++;
                if (db > sigTol || dg > sigTol || dr > sigTol) rawMask[moff + x] = true;
            }
        }

        double inkRatio = ink / (double)((long)w * bh);
        if (inkRatio > 0.38 || inkRatio < 0.0005) return null;
        var signature = BuildSignature(rawMask, w, bh, out int bw, out int sigH);
        if (signature is null || bw < 8 || sigH < 4) return null;

        return new FooterMarkCandidate
        {
            PageIndex = pageIndex,
            Y0 = last.Y0,
            Y1 = last.Y1,
            Signature = signature,
            Aspect = bw / (double)sigH,
        };
    }

    /// <summary>把候选条的墨迹归一化成形状签名。
    /// 先剔除页边细框线（整页外框常常穿过页尾条），再把字形内部的留白填上：
    /// 同一站点标识在浅色页上是空心描边、在深色页上是实心，不填洞会被误分成两类。
    /// 只做形状比较，不把这一过程写回页面像素。</summary>
    private static byte[]? BuildSignature(bool[] raw, int w, int bh, out int boxW, out int boxH)
    {
        boxW = 0;
        boxH = 0;
        int edge = Math.Max(1, (int)Math.Round(w / 720.0));
        int top = edge, bottom = bh - edge, left = edge, right = w - edge;
        if (bottom - top < 3 || right - left < 8) return null;

        // 页框线：贴着候选条边缘、几乎横向贯通的整行，或纵向贯通的整列。
        bool RowIsFrame(int y)
        {
            int count = 0;
            int off = y * w;
            for (int x = left; x < right; x++) if (raw[off + x]) count++;
            return count > 0.80 * (right - left);
        }
        bool ColIsFrame(int x)
        {
            int count = 0;
            for (int y = top; y < bottom; y++) if (raw[y * w + x]) count++;
            return count > 0.80 * (bottom - top);
        }
        while (bottom - top > 4 && RowIsFrame(bottom - 1)) bottom--;
        while (bottom - top > 4 && RowIsFrame(top)) top++;
        while (right - left > 8 && ColIsFrame(right - 1)) right--;
        while (right - left > 8 && ColIsFrame(left)) left++;

        int bx0 = w, by0 = bh, bx1 = -1, by1 = -1;
        for (int y = top; y < bottom; y++)
        {
            int off = y * w;
            for (int x = left; x < right; x++)
            {
                if (!raw[off + x]) continue;
                if (x < bx0) bx0 = x;
                if (x > bx1) bx1 = x;
                if (y < by0) by0 = y;
                if (y > by1) by1 = y;
            }
        }
        if (bx1 < bx0 || by1 < by0) return null;
        int bw = bx1 - bx0 + 1;
        int boxHeight = by1 - by0 + 1;
        boxW = bw;
        boxH = boxHeight;

        // 只在外接框范围内填洞，避免把框外的大块留白也当标识的一部分。
        var cellMask = new bool[bw * boxHeight];
        for (int y = 0; y < boxHeight; y++)
            Array.Copy(raw, (by0 + y) * w + bx0, cellMask, y * bw, bw);

        var reachable = new bool[bw * boxHeight];
        var stack = new Stack<int>();
        void Seed(int x, int y)
        {
            int p = y * bw + x;
            if (cellMask[p] || reachable[p]) return;
            reachable[p] = true;
            stack.Push(p);
        }
        for (int x = 0; x < bw; x++)
        {
            Seed(x, 0);
            Seed(x, boxHeight - 1);
        }
        for (int y = 0; y < boxHeight; y++)
        {
            Seed(0, y);
            Seed(bw - 1, y);
        }
        while (stack.Count > 0)
        {
            int p = stack.Pop();
            int py = p / bw, px = p - py * bw;
            if (py > 0) Seed(px, py - 1);
            if (py + 1 < boxHeight) Seed(px, py + 1);
            if (px > 0) Seed(px - 1, py);
            if (px + 1 < bw) Seed(px + 1, py);
        }

        // 每格统计"描边或填实后的墨迹"占比。位置不参与比较，因此左/右页脚、不同横向
        // 位置、不同缩放都会归到同一模板。
        var cells = new int[SignatureWidth * SignatureHeight];
        var totals = new int[SignatureWidth * SignatureHeight];
        for (int y = 0; y < boxHeight; y++)
        {
            int gy = y * SignatureHeight / boxHeight;
            for (int x = 0; x < bw; x++)
            {
                int gx = x * SignatureWidth / bw;
                int cell = gy * SignatureWidth + gx;
                totals[cell]++;
                int p = y * bw + x;
                if (cellMask[p] || !reachable[p]) cells[cell]++;
            }
        }
        var signature = new byte[SignatureWidth * SignatureHeight];
        for (int i = 0; i < signature.Length; i++)
            signature[i] = totals[i] == 0
                ? (byte)0
                : (byte)Math.Clamp(cells[i] * 255L / totals[i], 0L, 255L);
        return signature;
    }

    /// <summary>章节内对页尾候选聚类。至少重复 minRepeat 页才视为站点标识；确认后把
    /// 该页尾内容条并入它前面的空白间隙（只改间隙表，不改源图）。</summary>
    public static int RemoveRepeatedFooterMarks(List<PanelPageGaps> pages, List<FooterMarkCandidate> candidates)
    {
        if (pages.Count == 0 || candidates.Count < 3) return 0;
        int minRepeat = Math.Max(3, (int)Math.Ceiling(pages.Count * 0.05));
        var clusters = new List<List<FooterMarkCandidate>>();
        var centroids = new List<float[]>();
        foreach (var c in candidates.OrderBy(c => c.PageIndex))
        {
            int best = -1;
            double bestError = double.MaxValue;
            for (int ci = 0; ci < clusters.Count; ci++)
            {
                var centroid = centroids[ci];
                double aspectError = Math.Abs(c.Aspect - clusters[ci][0].Aspect) /
                                     Math.Max(0.01, clusters[ci][0].Aspect);
                if (aspectError > MaxAspectDiff) continue;
                double error = SignatureError(c.Signature, centroid);
                if (error <= SignatureMaxError && error < bestError)
                {
                    best = ci;
                    bestError = error;
                }
            }
            if (best < 0)
            {
                clusters.Add(new List<FooterMarkCandidate> { c });
                centroids.Add(c.Signature.Select(v => (float)v).ToArray());
            }
            else
            {
                clusters[best].Add(c);
                // 用组内均值作为下一次比较的质心，容忍逐页 JPEG/重编码差异。
                var centroid = centroids[best];
                int n = clusters[best].Count;
                for (int i = 0; i < centroid.Length; i++)
                    centroid[i] = (centroid[i] * (n - 1) + c.Signature[i]) / n;
            }
        }

        int removed = 0;
        foreach (var cluster in clusters)
        {
            if (cluster.Count < minRepeat) continue;
            foreach (var c in cluster)
            {
                var page = pages[c.PageIndex];
                if (AbsorbFooterRun(page, c.Y0, c.Y1)) removed++;
            }
        }
        return removed;
    }

    /// <summary>确认是重复页尾标识后，把该条内容一直到页底都改成空白间隙的尾部。
    /// 前提是该条仍然是当前间隙表的最后一段；否则说明它和画面连在一起，放弃。</summary>
    private static bool AbsorbFooterRun(PanelPageGaps page, int y0, int y1)
    {
        if (page.Height <= 0) return false;
        var h = page.Height;
        var runs = BuildRuns(page.Gaps, h);
        if (runs.Count < 2) return false;
        var last = runs[^1];
        if (last.Y0 != y0 || last.Y1 != y1) return false;
        // 该条前面必须有一个真实间隙；把间隙延长到页底，即把这条标识视作空白。
        var prevGap = page.Gaps.Where(g => g.Y0 < last.Y0 && g.Y1 == last.Y0).OrderBy(g => g.Y0).LastOrDefault();
        if (prevGap is null) return false;
        prevGap.Y1 = h;
        page.Gaps.RemoveAll(g => g.Y0 >= last.Y1);
        return true;
    }

    /// <summary>章节聚类后，判断某页的候选尾巴是否还作为最后一段留在间隙表里。
    /// 若还在，说明它不是被确认的重复页尾，之前为防误删而暂停的无桥合并需要补做。</summary>
    public static bool FooterRunStillPresent(PanelPageGaps page, int y0, int y1)
    {
        if (page.Height <= 0) return false;
        var runs = BuildRuns(page.Gaps, page.Height);
        return runs.Count >= 2 && runs[^1].Y0 == y0 && runs[^1].Y1 == y1;
    }

    private readonly record struct Run(int Y0, int Y1);

    private readonly record struct OverlayShape(int X0, int X1, bool HasInk, bool CompleteFrame)
    {
        public int Width => X1 - X0 + 1;
    }

    private static List<Run> BuildRuns(List<PanelGapRun> gaps, int h)
    {
        var runs = new List<Run>();
        int cursor = 0;
        foreach (var g in gaps.OrderBy(g => g.Y0))
        {
            int g0 = Math.Clamp(g.Y0, 0, h), g1 = Math.Clamp(g.Y1, 0, h);
            if (g0 > cursor) runs.Add(new Run(cursor, g0));
            cursor = Math.Max(cursor, g1);
        }
        if (cursor < h) runs.Add(new Run(cursor, h));
        return runs;
    }

    /// <summary>判断一条内容是否"只剩留白/文字/线条"，不是有画面的格。
    /// 这是用于"不把两个画面接起来"的保护条件，所以宁可把黑白画面误当有画面；
    /// 真正识别对象是否内部被切，靠的是跨间隙的墨迹连通。</summary>
    private static bool IsOverlayLike(Run run, byte[] bgra, int w, int h, int stride, int tolerance)
    {
        int y0 = Math.Clamp(run.Y0, 0, h), y1 = Math.Clamp(run.Y1, 0, h);
        int bh = y1 - y0;
        if (bh <= 0) return false;
        // 大画面直接快速判否前也先算背景；完全留白的页面仍可能由对象组成，但通常
        // 不会成为内部切缝的一侧。
        long area = (long)w * bh;
        int step = area > 160_000 ? (int)Math.Ceiling(Math.Sqrt(area / 80_000.0)) : 1;

        var histB = new int[256];
        var histG = new int[256];
        var histR = new int[256];
        long bg = 0, colored = 0, detail = 0;
        for (int y = y0; y < y1; y += step)
        {
            int off = y * stride;
            // 逐行取背景：气泡带的阴影/渐变大多沿垂直方向变化，整块取一个中位色会把
            // 正常底色误当成大量细节。横向的背景变化仍会被当作细节保留下来。
            Array.Clear(histB, 0, 256);
            Array.Clear(histG, 0, 256);
            Array.Clear(histR, 0, 256);
            int rowSamples = 0;
            for (int x = 0; x < w; x += step)
            {
                int i = off + x * 4;
                histB[bgra[i]]++;
                histG[bgra[i + 1]]++;
                histR[bgra[i + 2]]++;
                rowSamples++;
            }
            int mb = (int)Math.Round(HistogramMedian(histB, rowSamples));
            int mg = (int)Math.Round(HistogramMedian(histG, rowSamples));
            int mr = (int)Math.Round(HistogramMedian(histR, rowSamples));
            for (int x = 0; x < w; x += step)
            {
                int i = off + x * 4;
                int b = bgra[i], g = bgra[i + 1], r = bgra[i + 2];
                int db = Math.Abs(b - mb), dg = Math.Abs(g - mg), dr = Math.Abs(r - mr);
                if (db <= tolerance && dg <= tolerance && dr <= tolerance)
                {
                    bg++;
                    continue;
                }
                int mx = Math.Max(b, Math.Max(g, r)), mn = Math.Min(b, Math.Min(g, r));
                if (mx - mn > 32) colored++;
                detail++;
            }
        }
        if (bg + detail <= 0) return false;
        double bgFrac = bg / (double)(bg + detail);
        double colorFrac = colored / (double)(bg + detail);
        double detailFrac = detail / (double)(bg + detail);
        // 页面上的文字/拟声词、空白气泡都满足"背景占绝大多数"。彩色画格通常背景占比
        // 低或细节色块多；黑白画格可能误入这里，所以跨间隙必须真的连通且两侧都不是画面。
        return bgFrac >= OverlayMinBackground && colorFrac <= OverlayMaxColored &&
               detailFrac <= OverlayMaxDetail;
    }

    /// <summary>局部检查候选间隙是否被同一对象的墨迹跨过。
    /// 只在该间隙上下各扩 BridgePad 行；要求连通块同时碰到上下两侧的内容。页边的
    /// 竖直框线（常见于整页外框）不作为对象桥梁，避免外框把相邻格错误接起来。
    /// topPageEdge/bottomPageEdge 用于识别"框被切在页边界"：此时目标不是页缘内容，
    /// 而是页边的框线本身，连通块还必须碰到贴边的那一行。</summary>
    private static bool HasObjectBridge(int gapY0, int gapY1, byte[] bgra, int w, int h, int stride, int tolerance,
        bool topPageEdge = false, bool bottomPageEdge = false)
    {
        int g0 = Math.Clamp(gapY0, 0, h), g1 = Math.Clamp(gapY1, 0, h);
        if (g1 <= g0 || (topPageEdge && bottomPageEdge)) return false;
        if (topPageEdge ? g0 != 0 : g0 <= 0) return false;
        if (bottomPageEdge ? g1 != h : g1 >= h) return false;
        int top = topPageEdge ? 0 : Math.Max(0, g0 - BridgePad);
        int bottom = bottomPageEdge ? h : Math.Min(h, g1 + BridgePad);
        int rows = bottom - top;
        if (rows <= 0) return false;

        byte[] mask = ArrayPool<byte>.Shared.Rent(w * rows);
        try
        {
            Array.Clear(mask, 0, w * rows);
            var histB = new int[256];
            var histG = new int[256];
            var histR = new int[256];
            // 逐行背景：块漫/彩漫的空白区可能带缓慢渐变，整块统一背景会制造假墨迹。
            for (int y = top; y < bottom; y++)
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
                int mb = (int)Math.Round(HistogramMedian(histB, w));
                int mg = (int)Math.Round(HistogramMedian(histG, w));
                int mr = (int)Math.Round(HistogramMedian(histR, w));
                int moff = (y - top) * w;
                bool any = false;
                for (int x = 0; x < w; x++)
                {
                    int i = off + x * 4;
                    if (Math.Abs(bgra[i] - mb) > tolerance ||
                        Math.Abs(bgra[i + 1] - mg) > tolerance ||
                        Math.Abs(bgra[i + 2] - mr) > tolerance)
                    {
                        mask[moff + x] = 1;
                        any = true;
                    }
                }
                // 真正的桥必须穿过间隙的每一行；大片纯空白间隙不必做连通搜索。
                if (!any) return false;
            }

            int edge = Math.Max(4, (int)Math.Round(w * 52 / 2000.0));   // 2.6% 页宽，抓整页外框线
            var stack = new Stack<int>();
            for (int start = 0; start < w * rows; start++)
            {
                if (mask[start] != 1) continue;
                stack.Clear();
                stack.Push(start);
                mask[start] = 2;
                bool touchesTop = false, touchesBottom = false;
                int x0 = w, x1 = -1;
                while (stack.Count > 0)
                {
                    int p = stack.Pop();
                    int py = p / w, px = p - py * w;
                    int y = top + py;
                    if (topPageEdge ? y == 0 : y < g0) touchesTop = true;
                    if (bottomPageEdge ? y == h - 1 : y >= g1) touchesBottom = true;
                    if (px < x0) x0 = px;
                    if (px > x1) x1 = px;

                    int ym = py - 1 < 0 ? -1 : py - 1, yp = py + 1 >= rows ? rows - 1 : py + 1;
                    int xm = px - 1 < 0 ? -1 : px - 1, xp = px + 1 >= w ? w : px + 1;
                    for (int ny = ym; ny <= yp; ny++)
                    {
                        if (ny < 0) continue;
                        for (int nx = xm; nx <= xp; nx++)
                        {
                            if (nx < 0 || nx >= w) continue;
                            int q = ny * w + nx;
                            if (mask[q] != 1) continue;
                            mask[q] = 2;
                            stack.Push(q);
                        }
                    }
                }
                if (!touchesTop || !touchesBottom) continue;
                // 整块都在页左/右边缘的连通块按外框线处理。
                if (x1 < edge || x0 >= w - edge) continue;
                return true;
            }
            return false;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(mask);
        }
    }

    /// <summary>两块都是孤立文字/线条时，用纵向邻近、横向对齐作为最后的合并依据。
    /// 这条路径没有墨迹穿过间隙，所以额外要求它们都不是已经带封闭外框的完整对象，
    /// 以免把上下相邻的两个气泡接在一起。</summary>
    private static bool CanFallbackMerge(OverlayShape above, OverlayShape below, int gapHeight, int w)
    {
        if (!above.HasInk || !below.HasInk) return false;
        if (above.CompleteFrame || below.CompleteFrame) return false;

        int unionX0 = Math.Min(above.X0, below.X0);
        int unionX1 = Math.Max(above.X1, below.X1);
        int unionWidth = unionX1 - unionX0 + 1;
        double maxGap = w * (unionWidth <= w * FallbackNarrowWidthPerWidth
            ? FallbackNarrowGapPerWidth
            : FallbackGapPerWidth);
        if (gapHeight > maxGap) return false;

        int overlap = Math.Min(above.X1, below.X1) - Math.Max(above.X0, below.X0) + 1;
        int minWidth = Math.Min(above.Width, below.Width);
        return overlap > 0 && minWidth > 0 &&
               overlap >= minWidth * FallbackMinWidthOverlap;
    }

    /// <summary>量一条（或已合并的一组合并段）的墨迹外接框和最大封闭留白块。
    /// 气泡/对话框能围出很大的内部洞；单个字形或拟声词笔画里的洞既小又分散。
    /// 这是为了避免无桥合并把已经完整的气泡再接上别的东西。</summary>
    private static OverlayShape AnalyzeOverlayShape(int y0, int y1, byte[] bgra, int w, int h, int stride,
        int tolerance)
    {
        y0 = Math.Clamp(y0, 0, h);
        y1 = Math.Clamp(y1, 0, h);
        int bh = y1 - y0;
        if (w <= 0 || bh <= 0) return default;

        var histB = new int[256];
        var histG = new int[256];
        var histR = new int[256];
        for (int y = y0; y < y1; y++)
        {
            int off = y * stride;
            for (int x = 0; x < w; x++)
            {
                int i = off + x * 4;
                histB[bgra[i]]++;
                histG[bgra[i + 1]]++;
                histR[bgra[i + 2]]++;
            }
        }
        int mb = (int)Math.Round(HistogramMedian(histB, w * bh));
        int mg = (int)Math.Round(HistogramMedian(histG, w * bh));
        int mr = (int)Math.Round(HistogramMedian(histR, w * bh));

        int total = w * bh;
        byte[] mask = ArrayPool<byte>.Shared.Rent(total);
        try
        {
            Array.Clear(mask, 0, total);
            int x0 = w, x1 = -1, top = bh, bottom = -1;
            for (int y = y0; y < y1; y++)
            {
                int off = y * stride;
                int moff = (y - y0) * w;
                for (int x = 0; x < w; x++)
                {
                    int i = off + x * 4;
                    if (Math.Abs(bgra[i] - mb) <= tolerance &&
                        Math.Abs(bgra[i + 1] - mg) <= tolerance &&
                        Math.Abs(bgra[i + 2] - mr) <= tolerance)
                        continue;
                    mask[moff + x] = 1;
                    if (x < x0) x0 = x;
                    if (x > x1) x1 = x;
                    if (moff / w < top) top = moff / w;
                    if (moff / w > bottom) bottom = moff / w;
                }
            }
            if (x1 < x0 || bottom < top) return default;

            int width = x1 - x0 + 1;
            int height = bottom - top + 1;
            var stack = new Stack<int>(Math.Min(total, 4096));

            void Seed(int x, int y)
            {
                int p = y * w + x;
                if (mask[p] != 0) return;
                mask[p] = 2;
                stack.Push(p);
            }

            for (int x = x0; x <= x1; x++)
            {
                Seed(x, top);
                Seed(x, bottom);
            }
            for (int y = top; y <= bottom; y++)
            {
                Seed(x0, y);
                Seed(x1, y);
            }
            while (stack.Count > 0)
            {
                int p = stack.Pop();
                int py = p / w, px = p - py * w;
                if (py > top) Seed(px, py - 1);
                if (py < bottom) Seed(px, py + 1);
                if (px > x0) Seed(px - 1, py);
                if (px < x1) Seed(px + 1, py);
            }

            int largestHole = 0;
            for (int y = top; y <= bottom; y++)
            {
                int row = y * w;
                for (int x = x0; x <= x1; x++)
                {
                    int start = row + x;
                    if (mask[start] != 0) continue;
                    int count = 0;
                    stack.Push(start);
                    mask[start] = 3;
                    while (stack.Count > 0)
                    {
                        int p = stack.Pop();
                        count++;
                        int py = p / w, px = p - py * w;
                        if (py > top)
                        {
                            int q = p - w;
                            if (mask[q] == 0) { mask[q] = 3; stack.Push(q); }
                        }
                        if (py < bottom)
                        {
                            int q = p + w;
                            if (mask[q] == 0) { mask[q] = 3; stack.Push(q); }
                        }
                        if (px > x0)
                        {
                            int q = p - 1;
                            if (mask[q] == 0) { mask[q] = 3; stack.Push(q); }
                        }
                        if (px < x1)
                        {
                            int q = p + 1;
                            if (mask[q] == 0) { mask[q] = 3; stack.Push(q); }
                        }
                    }
                    if (count > largestHole) largestHole = count;
                }
            }

            long bboxArea = (long)width * height;
            double minHoleArea = Math.Max(CompleteFrameMinHoleArea, (double)w * h * CompleteFrameMinHoleAreaPerPage);
            bool complete = largestHole >= minHoleArea &&
                            largestHole >= bboxArea * CompleteFrameMinHoleFraction;
            return new OverlayShape(x0, x1, true, complete);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(mask);
        }
    }

    private static double SignatureError(byte[] a, float[] b)
    {
        if (a.Length != b.Length) return double.MaxValue;
        double sum = 0;
        for (int i = 0; i < a.Length; i++) sum += Math.Abs(a[i] - b[i]);
        return sum / a.Length;
    }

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
}
