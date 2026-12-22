using System.Diagnostics;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ToonReader;

/// <summary>后台解码管线：WIC 解码（DecodePixelWidth 解码期降采样）→ BGRA → 条带切片。
/// 只跑在后台线程；UI 线程零 IO 红线由此保证。优先级按"世界距离"（当前视口 ±2 屏内且未解码的最近页）。</summary>
public sealed class DecodePipeline : IDisposable
{
    private const int TargetStripBytes = 4 * 1024 * 1024;   // 每条目标 ≤4MB
    private const int MaxPageRange = 12;                      // 当前页 ±12 页范围内寻找候选

    public readonly record struct ViewInfo(int Cur, float Top, float Bottom);

    private readonly IPageProvider _provider;
    private readonly PageStore _store;
    private readonly Func<ViewInfo> _view;
    private readonly int _decodeTargetWidth;
    private readonly Func<int, string?>? _enhancedPath;
    private volatile int _hintOverride = -1;
    /// <summary>动态解码宽度（跟随窗口物理宽度分桶）。只影响之后的解码，不使已解码页失效。</summary>
    public int DecodeTargetWidth
    {
        get => _hintOverride > 0 ? _hintOverride : _decodeTargetWidth;
        set => _hintOverride = value;
    }
    private int HintNow => _hintOverride > 0 ? _hintOverride : _decodeTargetWidth;
    private readonly Thread _thread;
    private volatile bool _running = true;
    private long _decodedCount, _failedCount;
    private double _lastDecodeMs;
    private string _lastDecodeInfo = "";
    private int _attemptRevision; // 仅解码线程读写；异常路径也必须只确认本次取到的版本

    public DecodePipeline(IPageProvider provider, PageStore store, Func<ViewInfo> view, int decodeTargetWidth,
        Func<int, string?>? enhancedPath = null)
    {
        _provider = provider;
        _store = store;
        _view = view;
        _decodeTargetWidth = decodeTargetWidth;
        _enhancedPath = enhancedPath;
        _thread = new Thread(Loop) { IsBackground = true, Name = "decode" };
    }

    public void Start() => _thread.Start();

    public string Status => $"解码 {_decodedCount}页/失败 {_failedCount} 最近 {_lastDecodeMs:F0}ms {_lastDecodeInfo}";

    private void Loop()
    {
        while (_running)
        {
            var v = _view();
            int pick = -1;
            for (int d = 0; d <= MaxPageRange && pick < 0; d++)
            {
                foreach (var i in (d == 0 ? new[] { v.Cur } : new[] { v.Cur - d, v.Cur + d }))
                {
                    if (i < 0 || i >= _store.Count) continue;
                    var p = _store.Peek(i);
                    if (p is null) continue;
                    bool needsDecode;
                    lock (_store.Gate) needsDecode = p.DecodeRevision != p.DecodedRevision || (!p.Decoded && !p.Failed);
                    if (!needsDecode) continue;
                    // 页矩形须与"视口 ±2 屏"相交（Top/Bottom 已含余量，由 UI 计算）
                    if (p.WorldY + p.WorldH < v.Top || p.WorldY > v.Bottom) continue;
                    pick = i;
                    break;
                }
            }
            if (pick < 0) { Thread.Sleep(80); continue; }
            try { DecodePage(pick); }
            catch (Exception ex)
            {
                var p = _store.Peek(pick);
                if (p is not null) { lock (_store.Gate) { p.Failed = true; p.DecodedRevision = _attemptRevision; } }
                Interlocked.Increment(ref _failedCount);
                Log.W($"解码失败 page#{pick} {_provider.Pages[Math.Max(0, Math.Min(pick, _provider.Pages.Count - 1))]}: {ex.Message}");
            }
        }
    }

    private void DecodePage(int idx)
    {
        var p = _store.Peek(idx)!;
        var sw = Stopwatch.StartNew();
        int revision;
        lock (_store.Gate) revision = p.DecodeRevision;
        _attemptRevision = revision;
        string? enhanced = null;
        try { enhanced = _enhancedPath?.Invoke(idx); }
        catch (Exception ex) { Log.W($"AI超分缓存定位失败 page#{idx}，回退原图：{ex.Message}"); }
        (int w, int h, List<StripModel> strips)? decoded = null;
        bool usedEnhanced = false;
        if (!string.IsNullOrEmpty(enhanced))
        {
            try
            {
                if (!File.Exists(enhanced)) throw new FileNotFoundException("增强缓存已不存在", enhanced);
                using var enhancedStream = File.OpenRead(enhanced);
                decoded = DecodeStream(enhancedStream);
                usedEnhanced = true;
            }
            catch (Exception ex)
            {
                Log.W($"AI超分缓存页无法解码 page#{idx}，本次回退原图：{ex.Message}");
            }
        }
        if (decoded is null)
        {
            using var original = _provider.OpenPage(idx);
            decoded = DecodeStream(original);
        }
        var (w, h, strips) = decoded.Value;
        lock (_store.Gate)
        {
            foreach (var old in p.Strips)
                if (old.Gpu is not null) _store.GpuDispose.Enqueue(old.Gpu);   // UI 线程统一释放
            p.W = w; p.H = h;
            p.Strips = strips;
            p.Decoded = true;
            p.Failed = false;
            p.IsEnhanced = usedEnhanced;
            // 只确认本次取到的版本；若解码期间 UI 又通知了新增强页/关闭增强，下一次循环会再换装。
            p.DecodedRevision = revision;
            _store.Version++;
        }
        Interlocked.Increment(ref _decodedCount);
        // 条带是 4MB 级 LOH 对象，解码流量大，定期压缩大对象堆防工作集膨胀
        if (_decodedCount % 8 == 0)
        {
            System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect();
        }
        _lastDecodeMs = sw.Elapsed.TotalMilliseconds;
        _lastDecodeInfo = $"{(usedEnhanced ? "AI " : "")}{w}x{h}→{strips.Count}条";
        Log.W($"解码 page#{idx} {(usedEnhanced ? "AI增强" : "原图")}→{w}x{h} 条带={strips.Count} 耗时={sw.ElapsedMilliseconds}ms");
    }

    private (int w, int h, List<StripModel> strips) DecodeStream(Stream stream)
    {

        // 关键：DecodePixelWidth 是**强制**宽度，源图更窄时会放大（实测 400px 的图被放大到 2560px，
        // 白烧 40 倍内存与解码时间）。所以先探一次源尺寸，只在"源比目标宽"时才降采样。
        int hint = HintNow;
        int srcW = 0;
        try
        {
            var probe = BitmapFrame.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
            srcW = probe.PixelWidth;
            stream.Position = 0;
        }
        catch { try { stream.Position = 0; } catch { } }

        var bi = new BitmapImage();
        bi.BeginInit();
        bi.StreamSource = stream;
        bi.CacheOption = BitmapCacheOption.OnLoad;      // 解码期内加载，流随后可释放
        if (hint > 0 && srcW > hint) bi.DecodePixelWidth = hint;   // 只在需要时降采样
        bi.EndInit();
        bi.Freeze();

        var fcb = new FormatConvertedBitmap(bi, PixelFormats.Bgra32, null, 0);
        fcb.Freeze();
        int w = fcb.PixelWidth, h = fcb.PixelHeight, stride = w * 4;
        if (w <= 0 || h <= 0) throw new InvalidDataException($"非法尺寸 {w}x{h}");

        var full = new byte[stride * h];
        fcb.CopyPixels(full, stride, 0);

        var strips = Slice(w, h, stride, full);
        return (w, h, strips);
    }

    /// <summary>条带化：页高/宽 &gt; 2（明显长图）才切；每条目标 ≤4MB。</summary>
    private static List<StripModel> Slice(int w, int h, int stride, byte[] full)
    {
        var result = new List<StripModel>();
        if ((float)h / w <= 2f)
        {
            result.Add(new StripModel { Y0 = 0, H = h, W = w, Stride = stride, Raw = full });
            return result;
        }
        int rowsPerStrip = Math.Max(256, TargetStripBytes / stride);
        for (int y = 0; y < h; y += rowsPerStrip)
        {
            int rows = Math.Min(rowsPerStrip, h - y);
            var buf = new byte[rows * stride];
            Buffer.BlockCopy(full, y * stride, buf, 0, rows * stride);
            result.Add(new StripModel { Y0 = y, H = rows, W = w, Stride = stride, Raw = buf });
        }
        return result;
    }

    public void Dispose()
    {
        _running = false;
        if (_thread.IsAlive) _thread.Join(3000);
    }
}
