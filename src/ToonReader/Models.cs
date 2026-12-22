using System.Collections.Concurrent;
using Vortice.Direct2D1;

namespace ToonReader;

/// <summary>一页（解码后按 DecodeHint 目标宽度降采样，长图切成条带）。</summary>
public sealed class PageModel
{
    public string Name = "";
    public int W = -1, H = -1;          // 解码尺寸（物理像素）
    public bool Decoded;                 // 曾完整解码过
    public bool Failed;                  // 解码失败（不重试）
    // 以下字段由 PageStore.Gate 保护。读者开启 AI 超分、某页刚处理完或关闭增强时，
    // UI 只递增 DecodeRevision；后台解码线程如果已取到旧版本，会按新版本重解，避免丢通知。
    public int DecodeRevision, DecodedRevision;
    public bool IsEnhanced;              // 当前条带来自已验证的 AI 衍生缓存
    public List<StripModel> Strips = new();
    // 布局（UI 线程计算，无锁读的前提是只在 UI 线程访问）
    public float WorldY, WorldH;
    public bool HasContent => Decoded && Strips.Any(s => s.Raw is not null || s.Gpu is not null);
}

/// <summary>条带：长图中的一段横条。Raw = CPU 像素（上传后释放），Gpu = D2D 位图（离屏后释放）。</summary>
public sealed class StripModel
{
    public int Y0;              // 在页内的起始行
    public int H;                // 条带行数
    public int W;                // 页宽
    public int Stride;          // W*4
    public byte[]? Raw;
    public ID2D1Bitmap? Gpu;
}

/// <summary>页面仓库：UI 线程与后台解码线程共享，全部访问走 Gate 锁。
/// GpuDispose：后台线程换装条带时排队的旧 GPU 位图，由 UI 线程逐帧释放（D2D 单线程工厂）。</summary>
public sealed class PageStore
{
    public readonly List<PageModel> Pages = new();
    public readonly object Gate = new();
    public readonly ConcurrentQueue<ID2D1Bitmap> GpuDispose = new();
    public int Version;         // 结构性变化计数（增页/解码完成/清空）——UI 据此重排布局

    public int Count { get { lock (Gate) return Pages.Count; } }

    public void BuildFrom(IReadOnlyList<string> names)
    {
        lock (Gate)
        {
            Pages.Clear();
            foreach (var n in names) Pages.Add(new PageModel { Name = n });
            Version++;
        }
    }

    public PageModel? Peek(int i)
    {
        lock (Gate) return i >= 0 && i < Pages.Count ? Pages[i] : null;
    }
}
