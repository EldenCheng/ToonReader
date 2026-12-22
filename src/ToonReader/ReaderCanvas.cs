using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Diagnostics;
using Vortice.Direct3D11;
using Vortice.Direct2D1;
using Vortice.DXGI;
using Vortice.Mathematics;
using D3D9 = Vortice.Direct3D9;
using DriverType = Vortice.Direct3D.DriverType;
using FeatureLevel = Vortice.Direct3D.FeatureLevel;
using DXGIFormat = Vortice.DXGI.Format;
using DCommonPixelFormat = Vortice.DCommon.PixelFormat;
using DCommonAlphaMode = Vortice.DCommon.AlphaMode;

namespace ToonReader;

/// <summary>渲染核心：D3D11 设备 + D2D1 设备上下文 + D3D9Ex 共享面 → D3DImage 桥接。
/// 全部 D2D/D3D 调用仅在 UI 线程；解码在后台线程（见 DecodePipeline）。</summary>
public sealed class ReaderCanvas : IDisposable
{
    private readonly Image _host;
    private D3DImage _d3dImage = new();   // 每次 backbuffer 重建都换新实例（对同一实例反复 SetBackBuffer 是脆弱路径）

    // 设备（打开第一个源时创建）
    private ID3D11Device? _device11;
    private ID2D1Factory1? _d2dFactory;
    private ID2D1Device? _d2dDevice;
    private ID2D1DeviceContext? _ctx;
    private IDirect3D9ExWrapper? _d3d9;
    private D3D9.IDirect3DDevice9Ex? _device9;
    private uint _adapterOrdinal;
    private IntPtr _hwnd;
    private string _gpuName = "";

    // 后缓冲（随窗口大小重建；条带位图不受影响）
    private ID3D11Texture2D? _tex11;
    private ID2D1Bitmap1? _target;
    private D3D9.IDirect3DTexture9? _tex9;
    private D3D9.IDirect3DSurface9? _surf9;
    private int _backW, _backH;
    private int _bbCount;

    // 数据
    private IPageProvider? _provider;
    private readonly PageStore _store = new();
    private DecodePipeline? _pipeline;
    // AI 超分是“显示层”：只选择已验证的衍生缓存文件，从不写源图。后台解码线程读取以下状态；
    // 所有换装通过 DecodeRevision 通知，旧解码结果不会把刚换上的增强页覆盖回去。
    private volatile Func<int, string?>? _upscaleLookup;
    private volatile bool _upscaleDisplayEnabled;
    private int _upscaleNavLimit = -1;   // -1 不限，-2 尚无已处理页，>=0 最大可跳页号
    private int _layoutVer = -1;
    private int _layoutForBackW = -1;
    private float _totalH;
    private volatile int _curPageIdx;
    private int _decodeTargetWidth = 1920;
    private int _readMode;              // 0=条漫连续 1=页漫单页 2=页漫双页
    private bool _rtl;                  // 双页右开
    private int _pageCursor;            // 页漫当前页
    private int _lastDrawnCursor = -1, _lastDrawnMode = -1;
    private double _autoPageAcc;         // 页漫自动翻页累加器
    // 共享面时序保护：翻页后补画 + 强制等待 GPU 写完
    private int _settleRemaining;
    private double _settleAt = -1;
    private ID3D11Texture2D? _syncStaging;   // 1x1 staging：Map 时强制等 GPU 完成
    private bool _surfaceLocked;             // 本帧是否持有 D3DImage.Lock（渲染期间禁止合成器读共享面）
    private bool _drawBegun;                 // 本帧是否已调用 D2D BeginDraw
    private float _pagePanX, _pagePanY;   // 页漫放大后的横/竖向平移
    // 阶段 2：分格模式。与 _readMode 正交：进入时快照原状态，退出精确复位。
    private readonly List<PanelSlice> _panels = new();
    private bool _panelMode;
    private int _panelCursor;
    private float _panelPanX, _panelPanY;
    private PanelSnapshot? _panelSnapshot;
    private int _lastDrawnPanelCursor = -1;
    private bool _lastDrawnPanelMode;
    private float _lastDrawnPagePanX, _lastDrawnPagePanY, _lastDrawnPanelPanX, _lastDrawnPanelPanY;
    private int _lastGoodPanel = -1, _panelSkip;
    // 阶段 4：超长格阅读。只对当前满足 LongPanelLayout 的格启用；滚动量用视口物理像素，
    // 普通格的 _longPanelActive 恒为 false，所有绘制与输入仍走原来的分支。
    private bool _longPanelActive;
    private int _longPanelCursor = -1;
    private float _longPanelScroll;
    private float _longPanelMaxScroll;
    private float _longPanelContentHeight;
    private float _longPanelScale;
    private float _longPanelViewHeight;
    // 切格/重排/结果原位更新后，若目标格尚未解码出尺寸，先把“进入位置”挂起，
    // 等 RefreshLongPanelState 能算出真实滚动范围时再消费，避免落到错误的 0。
    private int _longPanelPendingCursor = -1;
    private bool _longPanelPendingBottom;
    private int _longPanelPendingPage = -1;
    private float _longPanelPendingFraction;
    private bool _lastDrawnLongPanel;
    private float _lastDrawnLongScroll = float.MinValue;
    private float _lastDrawnLongMax = float.MinValue;
    public const float PanelHeightRatio = LongPanelLayout.NormalHeightRatio;
    /// <summary>分格最多放大到源像素的 1.5 倍（按物理像素算）。低分辨率条漫的小格
    /// 若强行铺满窗口会放大三四倍，线条和文字都会糊；宁可留少量黑边也保住清晰度。</summary>
    public const float PanelMaxUpscale = LongPanelLayout.MaxUpscale;
    private int _skipNotReady, _settleDraws;   // 诊断计数：页未就绪跳过帧 / 翻页补画帧
    private int _lastEvictPage = -1, _lastEvictPanelLast = -1, _gapRedecode, _emptyDraws, _lastGoodPage = -1;

    // 进度持久化（DB 读写全在后台线程，画布只推快照）
    private LibraryDb? _db;
    private long _bookId, _chapterId;
    private Func<int, long>? _chapterIdForPage;   // 书库多章书：按页映射回真实章节 id
    private string _bookKey = "";        // 缩放记忆的键（整本书 = 所在目录）
    private int _pendingRestorePage = -1;       // 待恢复的页（-1 = 无）
    private float _pendingRestoreLocal;         // 待恢复的页内纵向偏移
    private bool _restoreWarned;
    private double _lastProgressTs = -1;
    private int _lastProgressPage = -1;
    private float _lastProgressOffset = -1;
    private int _lastProgressPanel = -1;
    private float _lastProgressLongScroll = -1;

    // 视图状态
    private float _offset;         // 世界像素（视口顶边，实际渲染位置）
    private float _scrollTarget;   // 平滑滚动的目标偏移（滚轮/键盘只动它，帧内缓动逼近）
    private float _zoom = 1f;     // 相对 fit-width 的缩放
    private float _hx0;           // 世界像素（水平平移；zoom<1 时为居中值）
    private float _visH => _backH / _zoom;
    private float _maxOffset => Math.Max(0, _totalH - _visH);

    private sealed class PanelSnapshot
    {
        public int ReadMode, PageCursor, CurPageIdx;
        public float Zoom, Hx0, Offset, ScrollTarget, PagePanX, PagePanY;
    }

    // 自动化与统计
    public float AutoScrollScreensPerSec { get; set; }
    public bool IsPanelMode => _panelMode;
    public int PanelCount => _panels.Count;
    public int PanelCursor => _panelCursor;
    public float PanelHeightPercent => PanelHeightRatio * 100f;
    public int PanelPageIndex => _panelMode && _panelCursor >= 0 && _panelCursor < _panels.Count
        ? _panels[_panelCursor].PageIndex : -1;
    public bool IsLongPanel => _longPanelActive;
    public float LongPanelScroll => _longPanelScroll;
    public float LongPanelMaxScroll => _longPanelMaxScroll;
    public float LongPanelScale => _longPanelScale;
    public float LongPanelContentHeight => _longPanelContentHeight;
    public int LongPanelPercent => _longPanelActive && _longPanelMaxScroll > 0.5f
        ? (int)MathF.Round(100f * _longPanelScroll / _longPanelMaxScroll)
        : 0;
    public bool LongPanelHasMoreAbove => _longPanelActive && _longPanelScroll > 0.5f;
    public bool LongPanelHasMoreBelow => _longPanelActive && _longPanelScroll < _longPanelMaxScroll - 0.5f;
    public bool ZoomTest { get; set; }
    /// <summary>硬看门狗：N 秒后强制请求关窗。在渲染循环内检查（Render 优先级），
    /// 不依赖 DispatcherTimer——UI 线程被渲染占满时 Background 级定时器会饿死，永远不触发。</summary>
    public double AutoCloseAfterSec { get; set; } = -1;
    public event Action? RequestClose;
    /// <summary>诊断导出：DumpAtSec 秒后把后缓冲像素存 PNG（DumpPath），并统计非背景像素占比。</summary>
    public double DumpAtSec { get; set; } = -1;
    /// <summary>诊断 A/B：为 true 时 D2D 只做一次纯色 Clear（跳过所有 DrawBitmap），
    /// 用于区分"桥接/合成坏了"与"绘制路径坏了"。</summary>
    public bool ProbeMagenta { get; set; }
    /// <summary>前缓冲恢复待重挂标记：便于 dump/HUD 诊断"当前是否处于失去合成关联状态"。</summary>
    public bool RebindPending { get; private set; }
    public string? DumpPath { get; set; }
    /// <summary>诊断截图默认同时抓桌面；离屏自动测试只读自己的 D3D 后缓冲时关闭。</summary>
    public bool DumpDesktop { get; set; } = true;
    private bool _dumped;
    private long _frameDrawCalls, _lastFrameDrawCalls;
    private double _autoCloseAtMs = -1;
    private double _lastStatusLogTs = -1;
    private long _statusFrames;
    // 空闲跳绘的"上次绘制"快照
    private float _lastDrawnOffset = float.MinValue, _lastDrawnZoom = float.MinValue, _lastDrawnHx0;
    private int _lastDrawnBackW = -1, _lastDrawnVer = -1;
    private long _lastDrawnUploads = -1;
    private int _zoomToggleCounter;
    private double _zoomMaxFrameMs; private long _zoomSwitchCount; private double _zoomFrameSum;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private double _lastFrameTs;
    private long _frames;
    public double Fps { get; private set; }
    private double _avgFrameMs, _maxFrameMs;
    private long _stripsOnGpu;
    private long _gpuUploads;
    private double _openT, _firstPaintMs = -1;

    public ReaderCanvas(Image host)
    {
        _host = host;
        _host.Source = _d3dImage;
        _host.Stretch = Stretch.Fill;
        _readMode = BookPrefs.ReadMode;
        _rtl = BookPrefs.Rtl;
        CompositionTarget.Rendering += OnRendering;
    }

    // 供 dump 探针与绘制循环使用的当前 D3DImage 实例（随 backbuffer 重建而更换）

    public int PageCount => _store.Count;
    public int CurrentPageIdx => _curPageIdx;
    public bool IsOpen => _provider is not null;
    public bool IsUpscaleDisplayEnabled => _upscaleDisplayEnabled;
    public int ReadMode => _readMode;
    public bool Rtl => _rtl;
    public int DecodeHintNow => _decodeTargetWidth;
    /// <summary>缩放范围：5% ~ 500%（1.0 = 适合宽度）。
    /// 下限取 5%：其他桌面阅读/看图软件普遍落在 8~10%（IrfanView/CDisplayEx 10%、SumatraPDF 8%），
    /// 再往下就没有实用价值了；上限 500% 足够看清 8K 图的小字。</summary>
    public const float ZoomMin = 0.05f, ZoomMax = 5f;
    public float Zoom => _zoom;

    // ---------- 缩放：数值 / 三种预设 ----------

    /// <summary>直接设定缩放（0.2~5 倍，1.0 = 适合宽度）。</summary>
    public void SetZoomAbs(float z)
    {
        if (_panelMode) return;   // 分格模式的倍率固定为“格高 85% 屏高”，先恢复原样再调缩放
        z = Math.Clamp(z, ZoomMin, ZoomMax);
        if (Math.Abs(z - _zoom) < 0.002f) return;
        _zoom = z;
        _hx0 = Hx0For(z);
        _pagePanX = 0; _pagePanY = 0;
        _offset = Math.Clamp(_offset, 0, _maxOffset);
        _scrollTarget = Math.Clamp(_scrollTarget, 0, _maxOffset);
        Wake();
    }

    /// <summary>当前页在 zoom=1 时的世界高度（页未解码时用可视高度兜底）。</summary>
    private float CurrentPageWorldH()
    {
        var p = _store.Peek(Math.Clamp(_curPageIdx, 0, Math.Max(0, _store.Count - 1)));
        return p is { WorldH: > 1 } ? p.WorldH : _backH;
    }

    /// <summary>页漫当前窗口的"页宽/页高"之和（双页为两张；末页只有一张）。</summary>
    private float CurrentPageAspectSum()
    {
        int n = _store.Count;
        if (n <= 0) return 0.7f;
        int cnt = _readMode == 2 ? Math.Min(2, n - Math.Clamp(_pageCursor, 0, n - 1)) : 1;
        float sum = 0f;
        for (int k = 0; k < cnt; k++)
        {
            var p = _store.Peek(_pageCursor + k);
            float aspect = p is not null && p.Decoded && p.H > 0 ? p.W / (float)p.H : 0.7f;
            sum += Math.Clamp(aspect, 0.2f, 4f);
        }
        return Math.Max(sum, 0.01f);
    }

    /// <summary>页漫在 zoom=1 时的基准高度（与 DrawPageMode 的 fitH 保持一致）。</summary>
    private float PageFitHeight() => Math.Max(1f, Math.Min(_backH, _backW / CurrentPageAspectSum()));

    /// <summary>适合宽度：条漫为 1.0 基准；页漫把当前页（双页为两张）铺满窗口宽度。</summary>
    public void ZoomFitWidth()
    {
        if (_readMode == 0) { SetZoomAbs(1f); return; }
        float fitH = PageFitHeight();
        SetZoomAbs(_backW / (CurrentPageAspectSum() * fitH));
    }

    /// <summary>适合高度：让当前页（双页为两张）高度正好铺满窗口高度。</summary>
    public void ZoomFitHeight()
    {
        if (_readMode == 0) { SetZoomAbs(_backH / Math.Max(1f, CurrentPageWorldH())); return; }
        SetZoomAbs(_backH / PageFitHeight());
    }

    /// <summary>适合页面：整页（双页为整对）完整可见，不超出窗口。</summary>
    public void ZoomFitPage()
    {
        // 条漫以"整页高度放得下"为目标，宽度本来就是适宽（不会再超出）；同一页比屏幕矮时保持适宽不放大。
        if (_readMode == 0) { SetZoomAbs(Math.Min(1f, _backH / Math.Max(1f, CurrentPageWorldH()))); return; }
        // 页漫以 zoom=1 为"适合页面"基准。
        SetZoomAbs(1f);
    }

    // ---------- 进度（供底部滑条） ----------

    /// <summary>0~1 的进度 + 展示文本。**两种模式都按页**：条漫也用当前页序号显示进度、
    /// 拖进度条也按页跳转（与其它条漫阅读器一致）；精确到页内偏移的续读信息仍由数据库
    /// 以"页 + 页内偏移"保存，不参与界面展示。</summary>
    public (double Fraction, string Label) Progress
    {
        get
        {
            if (_panelMode && _panels.Count > 0)
            {
                int pn = _panels.Count;
                double pf = pn <= 1 ? 0 : _panelCursor / (double)(pn - 1);
                string pl = PanelLabel;
                int ppi = _panelCursor >= 0 && _panelCursor < _panels.Count ? _panels[_panelCursor].PageIndex : -1;
                if (ppi >= 0) { var pp = _store.Peek(ppi); if (pp is { IsEnhanced: true }) pl += " · AI增强"; }
                return (Math.Clamp(pf, 0, 1), pl);
            }
            int n = Math.Max(1, _store.Count);
            int cur = Math.Clamp(_readMode != 0 ? _pageCursor : _curPageIdx, 0, n - 1);
            double f = n <= 1 ? 0 : cur / (double)(n - 1);
            string label = $"第 {cur + 1} / {n} 页";
            var pg = _store.Peek(cur);
            if (pg is { IsEnhanced: true }) label += " · AI增强";
            return (Math.Clamp(f, 0, 1), label);
        }
    }

    /// <summary>拖进度条跳转。分格模式下按格定位；其余模式按页定位到页首。</summary>
    public void JumpToFraction(double f)
    {
        f = Math.Clamp(f, 0, 1);
        if (_upscaleNavLimit != -1)
        {
            if (_upscaleNavLimit < 0) return;
            if (_panelMode && _panels.Count > 0)
            {
                int wanted = (int)Math.Round(f * (_panels.Count - 1));
                int at = wanted;
                while (at >= 0 && _panels[at].LastPageIndex > _upscaleNavLimit) at--;
                if (at >= 0) JumpToPanel(at);
                return;
            }
            int nAllowed = Math.Max(1, _store.Count);
            JumpToPage(Math.Min(_upscaleNavLimit, (int)Math.Round(f * (nAllowed - 1))));
            return;
        }
        if (_panelMode && _panels.Count > 0)
        {
            JumpToPanel((int)Math.Round(f * (_panels.Count - 1)));
            return;
        }
        int n = Math.Max(1, _store.Count);
        JumpToPage((int)Math.Round(f * (n - 1)));
    }

    /// <summary>AI 进度限制下的滑条最大值（0..1）。不限制时恒为 1。</summary>
    public double ProgressMaxFraction
    {
        get
        {
            if (_upscaleNavLimit == -1) return 1;
            if (_upscaleNavLimit < 0 || _store.Count <= 1) return 0;
            if (_panelMode && _panels.Count > 0)
            {
                int at = _panels.Count - 1;
                while (at >= 0 && _panels[at].LastPageIndex > _upscaleNavLimit) at--;
                return at < 0 || _panels.Count <= 1 ? 0 : at / (double)(_panels.Count - 1);
            }
            return Math.Clamp(_upscaleNavLimit / (double)(_store.Count - 1), 0, 1);
        }
    }

    /// <summary>主窗口设置的跳转上限：只允许进度条跳至已处理前缀；-1 不限。-2 表示尚无可用页。</summary>
    public void SetUpscaleNavigationLimit(int maxPageInclusive) => _upscaleNavLimit = maxPageInclusive < -1 ? -2 : Math.Min(maxPageInclusive, Math.Max(-1, _store.Count - 1));

    /// <summary>把“从头连续可用的页数”换成跳转限制：-1 全部可用，-2 尚无可用页，否则为最大页号。</summary>
    public static int UpscaleNavigationLimitForPrefix(int totalPages, int readyPrefixPages)
    {
        if (totalPages <= 0 || readyPrefixPages <= 0) return -2;
        return readyPrefixPages >= totalPages ? -1 : Math.Min(readyPrefixPages, totalPages) - 1;
    }

    /// <summary>指定显示层使用哪个只读缓存路径解析器；实际文件存在性与解码都在后台线程检查。</summary>
    public void SetUpscaleResolver(Func<int, string?>? lookup) => _upscaleLookup = lookup;

    private string? ResolveUpscalePathForDecode(int idx)
    {
        if (!_upscaleDisplayEnabled) return null;
        try { return _upscaleLookup?.Invoke(idx); } catch { return null; }
    }

    /// <summary>开启/关闭当前内容的 AI 显示。只递增版本让后台按需换装，不在 UI 线程读缓存文件。</summary>
    public void SetUpscaleDisplay(bool enabled)
    {
        if (enabled == _upscaleDisplayEnabled) return;
        _upscaleDisplayEnabled = enabled;
        lock (_store.Gate)
            foreach (var p in _store.Pages) p.DecodeRevision++;
    }

    /// <summary>任务刚提交的页立即可读：通知后台检查是否在视口窗口，远页等滚动到附近再换装。</summary>
    public void NotifyUpscalePagesReady(IEnumerable<int> pages)
    {
        if (!_upscaleDisplayEnabled) return;
        lock (_store.Gate)
            foreach (int i in pages)
                if (i >= 0 && i < _store.Pages.Count) _store.Pages[i].DecodeRevision++;
    }

    /// <summary>跳转到指定页页首。条漫按世界坐标定位到该页起点，页漫同时移动页游标。
    /// 分格模式下跳到该页的第一格。</summary>
    public void JumpToPage(int idx)
    {
        int n = _store.Count;
        if (n <= 0) return;
        idx = Math.Clamp(idx, 0, n - 1);
        if (_panelMode)
        {
            int at = _panels.FindIndex(p => p.PageIndex >= idx);
            if (at >= 0) JumpToPanel(at);
            return;
        }
        _pendingRestorePage = -1;
        float pageTop = _store.Peek(idx)?.WorldY ?? 0;
        // 条漫末页可能比屏幕矮：页首坐标会超过 maxOffset，夹住后避免底部露一大块背景；
        // 页漫的 _offset 只是逻辑游标，下一页 Frame 会按页游标重置，保持页首值即可。
        _offset = _readMode == 0 ? Math.Clamp(pageTop, 0, _maxOffset) : pageTop;
        _scrollTarget = _offset;
        if (_readMode != 0)
        {
            _pageCursor = idx;
            _pagePanX = 0; _pagePanY = 0;
        }
        else _curPageIdx = idx;
        ScheduleSettleRedraw();
        ForceFullRedraw();
    }

    /// <summary>切换阅读模式（0=条漫 1=单页 2=双页）。切换时保持当前位置并把模式落盘。</summary>
    public void SetReadMode(int mode, bool? rtl = null)
    {
        if (_panelMode) { Log.W("分格模式的阅读模式固定，先“恢复原样”再切换"); return; }
        mode = Math.Clamp(mode, 0, 2);
        if (mode == _readMode && rtl is null) return;
        if (_readMode == 0) _pageCursor = Locate(_offset).page;
        _readMode = mode;
        if (rtl is { } r) _rtl = r;
        BookPrefs.SetReadMode(mode);
        BookPrefs.SetRtl(_rtl);
        if (mode == 0) { _offset = _store.Peek(_pageCursor)?.WorldY ?? _offset; _scrollTarget = _offset; }
        _pagePanX = 0; _pagePanY = 0;
        Log.W($"阅读模式 → {ModeName} {(mode == 2 ? (_rtl ? "右开" : "左开") : "")}");
        ForceFullRedraw();
    }

    public string ModeName => _panelMode ? "分格" : _readMode switch { 1 => "单页", 2 => "双页", _ => "条漫" };

    /// <summary>按抽样结果自动建议模式——只在用户从未手动选过模式时生效（设计：只建议，不打扰）。
    /// 注意：**不要**在这里用偏移反推页码 —— 此刻布局还是估算态，会把刚恢复的阅读位置覆盖掉
    /// （实测：恢复页 4 却被甩到页 6）。页码已由 SetProvider 按进度设好，直接沿用。</summary>
    public bool ApplySuggestedMode(int suggested)
    {
        if (BookPrefs.ModeUserSet || suggested == _readMode) return false;
        _readMode = Math.Clamp(suggested, 0, 2);
        Log.W($"按建议自动切换模式 → {ModeName}（用户可用 Ctrl+M 改，改过后不再自动建议）");
        ForceFullRedraw();
        return true;
    }

    /// <summary>页漫翻页（step 由模式决定：双页跳 2 页）。</summary>
    public void StepPage(int dir)
    {
        if (_panelMode) { StepPanel(dir); return; }
        if (_readMode == 0) return;   // 条漫模式不翻页（连续滚动）
        int step = (_readMode == 2 ? 2 : 1) * Math.Sign(dir);
        int max = Math.Max(0, _store.Count - 1);
        _pageCursor = Math.Clamp(_pageCursor + step, 0, max);
        _pagePanX = 0; _pagePanY = 0;
        _offset = _store.Peek(_pageCursor)?.WorldY ?? 0;
        _scrollTarget = _offset;
        ScheduleSettleRedraw();
        ForceFullRedraw();
    }

    // ---------- 阶段 2：分格模式 ----------

    /// <summary>进入分格模式。首次进入先快照当前缩放/模式/位置，退出时原样复位。
    /// 当前页定位到该页的第一格（含当前阅读页）。</summary>
    public void EnterPanelMode(IReadOnlyList<PanelSlice> panels)
    {
        if (panels.Count == 0 || _store.Count == 0) return;
        // 日志里的“原状态”必须取进入前的快照；_panelMode 一置位，ModeName 就变了。
        int prevModeCode = _panelMode ? (_panelSnapshot?.ReadMode ?? _readMode) : _readMode;
        string prevModeName = prevModeCode switch { 1 => "单页", 2 => "双页", _ => "条漫" };
        float prevZoom = _panelMode ? (_panelSnapshot?.Zoom ?? _zoom) : _zoom;
        float prevOffset = _panelMode ? (_panelSnapshot?.Offset ?? _offset) : _offset;
        int currentPage;
        float localFrac = -1f;
        if (_readMode != 0) currentPage = _pageCursor;
        else
        {
            var (lp, ll) = Locate(_offset);
            currentPage = lp;
            float wh = _store.Peek(lp)?.WorldH ?? 0f;
            if (wh > 0f) localFrac = Math.Clamp(ll / wh, 0f, 1f);
        }
        if (!_panelMode)
        {
            _panelSnapshot = new PanelSnapshot
            {
                ReadMode = _readMode,
                PageCursor = _pageCursor,
                CurPageIdx = _curPageIdx,
                Zoom = _zoom,
                Hx0 = _hx0,
                Offset = _offset,
                ScrollTarget = _scrollTarget,
                PagePanX = _pagePanX,
                PagePanY = _pagePanY,
            };
        }
        _panelMode = true;
        _panels.Clear();
        _panels.AddRange(panels);
        int at = localFrac >= 0f
            ? _panels.FindIndex(p => p.Contains(currentPage, localFrac))
            : -1;
        if (at < 0) at = _panels.FindIndex(p => p.LastPageIndex >= currentPage);
        if (at < 0) at = _panels.Count - 1;
        _panelCursor = at;
        _panelPanX = 0; _panelPanY = 0;
        _lastGoodPanel = -1;
        _lastEvictPage = -1;
        _panelSkip = 0;
        // 连续模式进入分格时若正落在某个超长格内部，从同一源位置接着读，而不是跳回格首。
        // 页漫或没有精确页内位置时仍落在格首；普通格不使用这个待机值。
        if (localFrac >= 0f) SetLongPanelPending(at, false, currentPage, localFrac);
        else SetLongPanelPending(at);
        RefreshLongPanelState();
        SyncPanelPage();
        Log.W($"进入分格模式：{_panels.Count} 格 / {_store.Count} 页，当前第 {_panelCursor + 1} 格（页 {_panels[_panelCursor].PageIndex + 1}），" +
              $"原状态 {prevModeName} {prevZoom:F2}x 偏移{prevOffset:F0}");
        ScheduleSettleRedraw();
        ForceFullRedraw();
    }

    /// <summary>逐章分析完成时原位扩充分格列表：保持当前页/格大致位置，不重建阅读器。</summary>
    public void UpdatePanels(IReadOnlyList<PanelSlice> panels)
    {
        if (!_panelMode || panels.Count == 0 || _store.Count == 0) return;
        int anchorIndex = Math.Clamp(_panelCursor, 0, Math.Max(0, _panels.Count - 1));
        int page = _panels.Count > 0 ? _panels[anchorIndex].PageIndex : Math.Clamp(_curPageIdx, 0, _store.Count - 1);
        float frac = _panels.Count > 0 ? _panels[anchorIndex].Y0 : 0f;
        // 正在超长格里往下读时，原位扩充分格列表要锚在“当前屏幕顶端的源位置”，
        // 不能只锚格首，否则后台逐章分析一完成就会把读者拉回这一格的开头。
        if (_longPanelActive && TryGetLongPanelTopSource(out int topPage, out float topFrac))
        {
            page = topPage;
            frac = topFrac;
        }
        _panels.Clear();
        _panels.AddRange(panels);
        int at = _panels.FindIndex(p => p.Contains(page, frac));
        if (at < 0) at = _panels.FindIndex(p => p.LastPageIndex >= page);
        if (at < 0) at = _panels.Count - 1;
        _panelCursor = at;
        _panelPanX = 0; _panelPanY = 0;
        _lastGoodPanel = -1;
        _lastEvictPage = -1;
        _panelSkip = 0;
        SetLongPanelPending(at, false, page, frac);
        RefreshLongPanelState();
        SyncPanelPage();
        Log.W($"分格结果原位更新：{_panels.Count} 格 / {_store.Count} 页，当前第 {_panelCursor + 1} 格");
        ScheduleSettleRedraw();
        ForceFullRedraw();
    }

    /// <summary>退出分格模式并精确恢复进入前的缩放、模式、位置、双轴平移。</summary>
    public void RestorePanelMode()
    {
        if (!_panelMode) return;
        var s = _panelSnapshot;
        _panelMode = false;
        _panels.Clear();
        _panelCursor = 0;
        _panelPanX = 0; _panelPanY = 0;
        _panelSnapshot = null;
        _lastGoodPanel = -1;
        ResetLongPanelState();
        if (s is not null)
        {
            _readMode = s.ReadMode;
            _zoom = s.Zoom;
            _hx0 = s.Hx0;
            _offset = s.Offset;
            _scrollTarget = s.ScrollTarget;
            _pageCursor = s.PageCursor;
            _curPageIdx = s.CurPageIdx;
            _pagePanX = s.PagePanX;
            _pagePanY = s.PagePanY;
        }
        Log.W("退出分格模式：已恢复进入前的缩放/模式/位置");
        ScheduleSettleRedraw();
        ForceFullRedraw();
    }

    public void StepPanel(int dir)
    {
        if (!_panelMode || _panels.Count == 0) return;
        int step = Math.Sign(dir);
        if (step == 0) return;
        JumpToPanelCore(_panelCursor + step, false);
    }

    /// <summary>鼠标滚轮入口。普通格维持“一格一次”的原行为；超长格先滚格内，
    /// 到达本格顶部/底部后才换格，向后越过格首时上一超长格从尾部进入，接得上反向滚动。</summary>
    public void PanelWheel(int wheelDelta, float wheelPx)
    {
        if (!_panelMode || _panels.Count == 0 || wheelDelta == 0) return;
        RefreshLongPanelState();
        int dir = wheelDelta > 0 ? -1 : 1;
        if (_longPanelActive)
        {
            float amount = Math.Max(1f, Math.Abs(wheelDelta) / 120f * Math.Max(1f, wheelPx));
            if (ScrollLongPanelPx(dir * amount)) return;
        }
        StepPanelForScroll(dir);
    }

    /// <summary>空格、PgUp/PgDn、上下键入口：普通格按格步进；超长格先按屏幕比例滚动，
    /// 到边界才换格。screens 的绝对值表示当前视口高度的比例（0.25 小步、0.92/1.0 翻屏）。</summary>
    public void PanelStepOrScroll(float screens)
    {
        if (!_panelMode || _panels.Count == 0 || screens == 0f) return;
        RefreshLongPanelState();
        int dir = screens > 0f ? 1 : -1;
        if (_longPanelActive)
        {
            float amount = Math.Max(1f, Math.Abs(screens) * _backH);
            if (ScrollLongPanelPx(dir * amount)) return;
        }
        StepPanelForScroll(dir);
    }

    private void StepPanelForScroll(int dir)
    {
        if (!_panelMode || _panels.Count == 0 || dir == 0) return;
        int step = Math.Sign(dir);
        int at = _panelCursor + step;
        if (at < 0 || at >= _panels.Count) return;
        // 向前换格落在新格顶部；反向滚轮进入上一格时，若上一格是超长格则落到尾部。
        JumpToPanelCore(at, step < 0);
    }

    public void JumpToPanel(int index)
    {
        if (!_panelMode || _panels.Count == 0) return;
        JumpToPanelCore(Math.Clamp(index, 0, _panels.Count - 1), false);
    }

    private bool JumpToPanelCore(int index, bool enterAtBottom, int sourcePage = -1, float sourceFraction = 0f)
    {
        if (!_panelMode || _panels.Count == 0) return false;
        int at = Math.Clamp(index, 0, _panels.Count - 1);
        if (at == _panelCursor) return false;
        _panelCursor = at;
        _panelPanX = 0; _panelPanY = 0;
        _panelSkip = 0;
        SetLongPanelPending(at, enterAtBottom, sourcePage, sourceFraction);
        RefreshLongPanelState();
        SyncPanelPage();
        ScheduleSettleRedraw();
        ForceFullRedraw();
        return true;
    }

    private bool ScrollLongPanelPx(float delta)
    {
        if (!_longPanelActive || Math.Abs(delta) < 0.001f) return false;
        if (delta > 0f)
        {
            if (_longPanelScroll >= _longPanelMaxScroll - 0.25f) return false;
            _longPanelScroll = Math.Min(_longPanelMaxScroll, _longPanelScroll + delta);
        }
        else
        {
            if (_longPanelScroll <= 0.25f) return false;
            _longPanelScroll = Math.Max(0f, _longPanelScroll + delta);
        }
        ForceFullRedraw();
        return true;
    }

    private void SetLongPanelPending(int cursor, bool atBottom = false, int sourcePage = -1, float sourceFraction = 0f)
    {
        _longPanelPendingCursor = cursor;
        _longPanelPendingBottom = atBottom;
        _longPanelPendingPage = sourcePage;
        _longPanelPendingFraction = sourceFraction;
    }

    private void ClearLongPanelPending()
    {
        _longPanelPendingCursor = -1;
        _longPanelPendingBottom = false;
        _longPanelPendingPage = -1;
        _longPanelPendingFraction = 0f;
    }

    private void ResetLongPanelState()
    {
        _longPanelActive = false;
        _longPanelCursor = -1;
        _longPanelScroll = 0f;
        _longPanelMaxScroll = 0f;
        _longPanelContentHeight = 0f;
        _longPanelScale = 0f;
        _longPanelViewHeight = 0f;
        ClearLongPanelPending();
        _lastDrawnLongPanel = false;
        _lastDrawnLongScroll = float.MinValue;
        _lastDrawnLongMax = float.MinValue;
    }

    private static float RemapLongPanelScroll(float oldScroll, float oldMax, float newMax)
    {
        if (oldMax <= 0.5f || oldScroll <= 0.5f) return 0f;
        if (oldScroll >= oldMax - 0.5f) return newMax;
        return Math.Clamp(oldScroll / oldMax * newMax, 0f, newMax);
    }

    private bool TryMeasurePanel(PanelSlice slice, out float sourceW, out float sourceH)
    {
        sourceW = 0f;
        sourceH = 0f;
        foreach (var seg in slice.Segments)
        {
            var pg = _store.Peek(seg.PageIndex);
            if (pg is null || pg.W <= 0 || pg.H <= 0) return false;
            sourceW = Math.Max(sourceW, pg.W);
            sourceH += Math.Max(1f,
                (Math.Clamp(seg.Y1, 0f, 1f) - Math.Clamp(seg.Y0, 0f, 1f)) * pg.H);
        }
        return sourceW > 0f && sourceH > 0f;
    }

    /// <summary>当前屏幕顶边对应的源页 + 页内比例（用于进度保存、结果原位更新时保持读者位置）。
    /// 只在当前格为超长格时调用；普通格请直接用格首。</summary>
    private bool TryGetLongPanelTopSource(out int page, out float fraction)
    {
        page = -1;
        fraction = 0f;
        if (!_panelMode || _panels.Count == 0) return false;
        var slice = _panels[Math.Clamp(_panelCursor, 0, _panels.Count - 1)];
        if (!_longPanelActive || _longPanelScale <= 0f)
        {
            page = slice.PageIndex;
            fraction = slice.Y0;
            return true;
        }

        float scroll = Math.Clamp(_longPanelScroll, 0f, Math.Max(0f, _longPanelMaxScroll));
        float cumulative = 0f;
        for (int i = 0; i < slice.Segments.Count; i++)
        {
            var seg = slice.Segments[i];
            var pg = _store.Peek(seg.PageIndex);
            if (pg is null || pg.W <= 0 || pg.H <= 0) continue;
            float cropH = Math.Max(1f,
                (Math.Clamp(seg.Y1, 0f, 1f) - Math.Clamp(seg.Y0, 0f, 1f)) * pg.H);
            float displayH = cropH * _longPanelScale;
            float localTop = (scroll - cumulative) / _longPanelScale;
            if (localTop < cropH - 0.01f || i == slice.Segments.Count - 1)
            {
                page = seg.PageIndex;
                fraction = Math.Clamp(seg.Y0 + Math.Clamp(localTop / pg.H, 0f, seg.Y1 - seg.Y0),
                    seg.Y0, seg.Y1);
                return true;
            }
            cumulative += displayH;
        }
        return false;
    }

    /// <summary>把“某页页内位置”换算成当前超长格内的纵向滚动像素；不在该格时返回 0。</summary>
    private float ScrollForSourceInPanel(PanelSlice slice, int page, float fraction, float scale)
    {
        if (scale <= 0f || fraction < 0f) return 0f;
        float cumulative = 0f;
        foreach (var seg in slice.Segments)
        {
            var pg = _store.Peek(seg.PageIndex);
            if (pg is null || pg.W <= 0 || pg.H <= 0) continue;
            float cropH = Math.Max(1f,
                (Math.Clamp(seg.Y1, 0f, 1f) - Math.Clamp(seg.Y0, 0f, 1f)) * pg.H);
            float displayH = cropH * scale;
            if (seg.PageIndex == page && fraction >= seg.Y0 - 0.0001f && fraction <= seg.Y1 + 0.0001f)
            {
                float rel = seg.Y1 > seg.Y0
                    ? Math.Clamp((fraction - seg.Y0) / (seg.Y1 - seg.Y0), 0f, 1f)
                    : 0f;
                return cumulative + rel * displayH;
            }
            cumulative += displayH;
        }
        return 0f;
    }

    private float PendingLongPanelScroll(int cursor, float scale)
    {
        if (_longPanelPendingPage < 0 || _longPanelPendingFraction < 0f) return 0f;
        return ScrollForSourceInPanel(_panels[cursor], _longPanelPendingPage, _longPanelPendingFraction, scale);
    }

    /// <summary>按当前格与当前视口刷新超长格状态。每帧、换格、重排后调用；普通格立即清空状态且零副作用。
    /// 同一超长格遇到窗口/解码尺寸变化时按滚动比例重映射，顶部和底部分别精确保持顶端和末端。</summary>
    private void RefreshLongPanelState()
    {
        if (!_panelMode || _panels.Count == 0 || _backW <= 0 || _backH <= 0)
        {
            _longPanelActive = false;
            _longPanelScroll = 0f;
            _longPanelMaxScroll = 0f;
            _longPanelContentHeight = 0f;
            _longPanelScale = 0f;
            _longPanelViewHeight = 0f;
            ClearLongPanelPending();
            return;
        }

        _panelCursor = Math.Clamp(_panelCursor, 0, _panels.Count - 1);
        int cursor = _panelCursor;
        if (_longPanelPendingCursor >= 0 && _longPanelPendingCursor != cursor)
            ClearLongPanelPending();

        bool hasGeometry = TryMeasurePanel(_panels[cursor], out float sourceW, out float sourceH);
        var metrics = hasGeometry ? LongPanelLayout.Measure(sourceW, sourceH, _backW, _backH) : default;
        bool active = hasGeometry && metrics.IsLong;
        bool sameActive = _longPanelActive && _longPanelCursor == cursor;

        if (active)
        {
            bool geometryChanged = sameActive
                && (Math.Abs(metrics.Height - _longPanelContentHeight) > 0.25f
                    || Math.Abs(metrics.Scale - _longPanelScale) > 0.0001f
                    || Math.Abs(_backH - _longPanelViewHeight) > 0.25f
                    || Math.Abs(metrics.MaxScroll - _longPanelMaxScroll) > 0.25f);
            bool hasPending = _longPanelPendingCursor == cursor;
            float next;
            if (hasPending)
            {
                next = _longPanelPendingBottom ? metrics.MaxScroll : PendingLongPanelScroll(cursor, metrics.Scale);
                ClearLongPanelPending();
            }
            else if (geometryChanged)
                next = RemapLongPanelScroll(_longPanelScroll, _longPanelMaxScroll, metrics.MaxScroll);
            else if (sameActive)
                next = Math.Clamp(_longPanelScroll, 0f, metrics.MaxScroll);
            else
                next = 0f;

            _longPanelActive = true;
            _longPanelCursor = cursor;
            _longPanelScroll = Math.Clamp(next, 0f, metrics.MaxScroll);
            _longPanelMaxScroll = metrics.MaxScroll;
            _longPanelContentHeight = metrics.Height;
            _longPanelScale = metrics.Scale;
            _longPanelViewHeight = _backH;

            if (!sameActive)
                Log.W($"超长格阅读：第 {cursor + 1}/{_panels.Count} 格，源高宽比 {sourceH / sourceW:F1}:1，" +
                      $"原宽 {metrics.RegularWidth:F0}px，放大后 {metrics.Width:F0}px（{metrics.Scale / Math.Max(0.0001f, metrics.RegularScale):F2} 倍），" +
                      $"内容高 {metrics.Height / Math.Max(1f, _backH):F2} 屏，可滚动 {metrics.MaxScroll:F0}px");
            else if (geometryChanged)
                Log.W($"超长格随窗口/解码尺寸重排：第 {cursor + 1} 格，放大后 {metrics.Width:F0}px，" +
                      $"滚动 {_longPanelScroll:F0}/{metrics.MaxScroll:F0}px");
            return;
        }

        if (hasGeometry && _longPanelPendingCursor == cursor) ClearLongPanelPending();
        _longPanelActive = false;
        _longPanelCursor = cursor;
        _longPanelScroll = 0f;
        _longPanelMaxScroll = 0f;
        _longPanelContentHeight = 0f;
        _longPanelScale = 0f;
        _longPanelViewHeight = _backH;
    }

    private void SyncPanelPage()
    {
        if (_panels.Count == 0) return;
        int page = _panels[Math.Clamp(_panelCursor, 0, _panels.Count - 1)].PageIndex;
        _curPageIdx = page;
        if (_readMode != 0) _pageCursor = page;
    }

    public bool PositionRestorePending => _pendingRestorePage >= 0;
    public bool HasLayout => _backW > 0 && _backH > 0;
    public long BookId => _bookId;
    public long ChapterId => _chapterId;

    public string PanelLabel
    {
        get
        {
            if (!_panelMode || _panels.Count == 0) return "";
            var slice = _panels[_panelCursor];
            string pageText = slice.SpansPages
                ? $"第 {slice.PageIndex + 1}–{slice.LastPageIndex + 1} / {_store.Count} 页"
                : $"第 {slice.PageIndex + 1} / {_store.Count} 页";
            string label = $"第 {_panelCursor + 1} / {_panels.Count} 格（{pageText}）";
            return _longPanelActive ? label + $" · 长格 {LongPanelPercent}%" : label;
        }
    }

    /// <summary>翻页/跳转后补画两帧：GPU 写入共享面与 DWM 读取之间存在时序窗口，
    /// 快速翻页时可能读到半张（实测"斜切一角/局部黑"），补画一帧即可覆盖。
    /// 代价是翻页后多做 1~2 次全屏重绘，页漫本来就不是高频场景。</summary>
    private void ScheduleSettleRedraw()
    {
        _settleRemaining = 2;
        _settleAt = _clock.Elapsed.TotalMilliseconds + 90;
    }
    public string GpuName => _gpuName;
    public double FirstPaintMs => _firstPaintMs;

    // ---------- 初始化与后缓冲 ----------

    public void InitDevices(IntPtr hwnd)
    {
        _hwnd = hwnd;
        try
        {
            var sw = Stopwatch.StartNew();
            try
            {
                _device11 = D3D11.D3D11CreateDevice(DriverType.Hardware, DeviceCreationFlags.BgraSupport,
                    new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0, FeatureLevel.Level_10_1, FeatureLevel.Level_10_0 });
            }
            catch (Exception ex) { Log.W($"D3D11CreateDevice 失败：{ex.Message}"); throw; }
            try
            {
                var dxgiDevice = _device11.QueryInterface<IDXGIDevice>();
                var adapter = dxgiDevice.GetAdapter();
                var adapterDesc = adapter.Description;
                _gpuName = adapterDesc.Description;
                _d2dFactory = D2D1.D2D1CreateFactory<ID2D1Factory1>(FactoryType.SingleThreaded, DebugLevel.None);
                _d2dDevice = _d2dFactory.CreateDevice(dxgiDevice);
                _ctx = _d2dDevice.CreateDeviceContext(DeviceContextOptions.None);
            }
            catch (Exception ex) { Log.W($"D2D 初始化失败：{ex.Message}"); throw; }
            try
            {
                _d3d9 = new IDirect3D9ExWrapper();
                uint ordinal = 0;
                for (uint i = 0; i < _d3d9.AdapterCount; i++)
                {
                    if (_d3d9.GetAdapterIdentifier(i).Description == _gpuName) { ordinal = i; break; }
                }
                _adapterOrdinal = ordinal;
                _device9 = _d3d9.CreateDeviceEx(ordinal, D3D9.DeviceType.Hardware, hwnd,
                    D3D9.CreateFlags.Multithreaded | D3D9.CreateFlags.FpuPreserve | D3D9.CreateFlags.HardwareVertexProcessing,
                    new D3D9.PresentParameters { Windowed = true, SwapEffect = D3D9.SwapEffect.Discard });
            }
            catch (Exception ex) { Log.W($"D3D9 初始化失败：{ex.Message}"); throw; }
            Log.W($"设备初始化 GPU=“{_gpuName}” 耗时={sw.ElapsedMilliseconds}ms");
        }
        catch (Exception ex)
        {
            Log.W($"设备初始化失败：{ex.Message}");
            _gpuName = "初始化失败：" + ex.Message;
        }
    }

    public void Resize(int physW, int physH)
    {
        if (_ctx is null || _device9 is null) return;
        physW = Math.Max(8, physW); physH = Math.Max(8, physH);
        if (physW == _backW && physH == _backH) return;
        CreateBackbuffer(physW, physH);
        _layoutForBackW = -1; // fit 比例随宽度变化 → 重排
        UpdateDecodeHint();
        Wake();
    }

    private void CreateBackbuffer(int w, int h)
    {
        _bbCount++;
        // 文档化互操作方向：D3D9Ex 创建共享纹理（RenderTarget + Default 池，传零句柄创建共享）
        // → D3D11 OpenSharedResource 打开 → D2D 以 DXGI surface 为绘制目标。
        // （此前是 D3D11 创建 / D3D9 打开的反方向，未定义行为，在部分驱动上表现为持续闪烁）
        // 【关键】先把上下文的 Target 解除再 Dispose 旧位图：直接销毁仍被 ctx 持有的 target
        // 会让 D2D 上下文进入坏状态，之后所有绘制静默失效（重建后画面全黑的元凶）
        _ctx!.Target = null;
        _target?.Dispose();
        _tex11?.Dispose();
        _surf9?.Dispose();
        _tex9?.Dispose();
        IntPtr handle = IntPtr.Zero;   // 零入 = 创建新共享纹理，句柄由 D3D9 写回
        _tex9 = _device9!.CreateTexture((uint)w, (uint)h, 1, D3D9.Usage.RenderTarget, D3D9.Format.A8R8G8B8, D3D9.Pool.Default, ref handle);
        _tex11 = _device11!.OpenSharedResource<ID3D11Texture2D>(handle);

        using var dxgiSurface = _tex11.QueryInterface<IDXGISurface>();
        _target = _ctx!.CreateBitmapFromDxgiSurface(dxgiSurface, new BitmapProperties1(
            new DCommonPixelFormat(DXGIFormat.B8G8R8A8_UNorm, DCommonAlphaMode.Ignore), 96, 96,
            BitmapOptions.Target | BitmapOptions.CannotDraw));

        _surf9 = _tex9.GetSurfaceLevel(0);

        // 换新 D3DImage 实例：Lock→SetBackBuffer→Unlock 后作为 Source 绑定，旧实例随 GC 走
        var img = new D3DImage();
        img.Lock();
        img.SetBackBuffer(D3DResourceType.IDirect3DSurface9, _surf9.NativePointer);
        img.Unlock();
        _d3dImage = img;
        _host.Source = img;
        _backW = w; _backH = h;
        int tier = System.Windows.Media.RenderCapability.Tier >> 16;
        Log.W($"[合成] 渲染层级={tier}（0=纯软件，软件渲染下 D3DImage 不上屏）");
        // 合成可用性探针：IsFrontBufferAvailable=false 时 WPF 直接把它画成黑（内容在面里但上不了屏）
        img.IsFrontBufferAvailableChanged += (_, _) =>
        {
            bool ok = img.IsFrontBufferAvailable;
            Log.W($"[前缓冲] IsFrontBufferAvailable={ok}（变化）{(_d3dImage == img ? "" : " (旧实例，忽略)")}");
            if (_d3dImage != img) return;   // 重建期间的旧实例事件，别去挂过期的面
            // ★关键：前缓冲从不可用恢复时，WPF 已经丢弃了我们之前 SetBackBuffer 建立的表面关联。
            // 表面内容仍完好，但之后所有 AddDirtyRect 都落到旧关联上 → 内容在面里、屏幕永远黑。
            // 必须在恢复瞬间重新 SetBackBuffer 并整屏标脏（空闲跳绘下没有"下一帧"来兜底）。
            if (ok) _host.Dispatcher.BeginInvoke(
                System.Windows.Threading.DispatcherPriority.Render, new Action(() => RebindBackbuffer()));
            else RebindPending = true;
        };
        // 落定重挂：启动阶段前缓冲会抖一次 True→False→True，如果抖动发生在我们订阅之前
        // 或时序更刁，补一次兜底重挂（幂等、极廉价，只重设同一表面 + 整屏标脏）
        var settle = new System.Windows.Threading.DispatcherTimer(
            System.Windows.Threading.DispatcherPriority.Render, _host.Dispatcher)
        { Interval = TimeSpan.FromMilliseconds(600) };
        settle.Tick += (_, _) =>
        {
            settle.Stop();
            if (_d3dImage == img) RebindBackbuffer("落定");
        };
        settle.Start();
        Log.W($"[前缓冲] 第{_bbCount}次创建 IsFrontBufferAvailable={img.IsFrontBufferAvailable} " +
              $"Image尺寸={_host.ActualWidth:F0}x{_host.ActualHeight:F0} D3DImage像素={img.PixelWidth}x{img.PixelHeight}");

        // 出生自检：立即 Clear 灰 + 从 D3D9 侧读回首像素——判断新建 target 是"生来坏"还是"后来坏"
        try
        {
            _ctx!.Target = _target;
            _ctx.BeginDraw();
            _ctx.Clear(new Color4(0.5f, 0.5f, 0.5f, 1f));
            _ctx.EndDraw();
            _device11?.ImmediateContext?.Flush();
            using var sys = _device9!.CreateOffscreenPlainSurface((uint)w, (uint)h, D3D9.Format.A8R8G8B8, D3D9.Pool.SystemMemory);
            _device9.GetRenderTargetData(_surf9, sys);
            var lr = sys.LockRect(D3D9.LockFlags.ReadOnly);
            int one = System.Runtime.InteropServices.Marshal.ReadInt32(lr.DataPointer);
            sys.UnlockRect();
            Log.W($"[出生自检] 第{_bbCount}次创建 {w}x{h} D3D9侧读回像素=0x{one:X8}（期望≈0xFF808080）");
        }
        catch (Exception ex) { Log.W($"[出生自检] 异常：{ex.Message}"); }
    }

    /// <summary>把当前共享面重新挂到 D3DImage 上，并强制下一帧整屏重绘+标脏。
    /// 用于前缓冲从不可用恢复后重建关联（否则内容在面里、屏幕恒黑）。</summary>
    private void RebindBackbuffer(string why = "恢复")
    {
        if (_surf9 is null) return;
        try
        {
            _d3dImage.Lock();
            _d3dImage.SetBackBuffer(D3DResourceType.IDirect3DSurface9, _surf9.NativePointer);
            _d3dImage.AddDirtyRect(new Int32Rect(0, 0, _backW, _backH));
            _d3dImage.Unlock();
            ForceFullRedraw();
            RebindPending = false;
            Log.W($"[前缓冲] 已重挂共享面 {_backW}x{_backH} 并整屏标脏（{why}）");
        }
        catch (Exception ex) { Log.W($"[前缓冲] 重挂失败：{ex.Message}"); }
    }

    /// <summary>让下一帧必定重绘（清空"上次绘制"快照）。</summary>
    private void ForceFullRedraw()
    {
        _lastDrawnOffset = float.MinValue;
        _lastDrawnZoom = float.MinValue;
        _lastDrawnBackW = -1;
        _lastDrawnVer = -1;
        _lastDrawnUploads = -1;
        Wake();
    }

    // ---------- 打开源 ----------

    public void SetProvider(IPageProvider provider, LibraryDb? db = null, long bookId = 0, long chapterId = 0,
        ProgressSnapshot? progress = null, Func<int, long>? chapterIdForPage = null)
    {
        SaveProgressNow();   // 换书前把上一本的进度落盘
        _panelMode = false; _panels.Clear(); _panelCursor = 0; _panelSnapshot = null;
        _panelPanX = _panelPanY = 0; _pagePanX = _pagePanY = 0;
        _lastDrawnPanelMode = false; _lastDrawnPanelCursor = -1; _lastGoodPanel = -1;
        ResetLongPanelState();
        _pipeline?.Dispose();
        _pipeline = null;
        _upscaleDisplayEnabled = false;
        _upscaleLookup = null;
        _upscaleNavLimit = -1;
        lock (_store.Gate)
        {
            foreach (var p in _store.Pages) foreach (var s in p.Strips) s.Gpu?.Dispose();
            _store.BuildFrom(provider.Pages);
        }
        _provider?.Dispose();
        _provider = provider;
        _db = db; _bookId = bookId; _chapterId = chapterId; _chapterIdForPage = chapterIdForPage;
        _offset = 0; _scrollTarget = 0; _zoom = 1; _hx0 = 0;
        _layoutVer = -1;
        _openT = _clock.Elapsed.TotalMilliseconds;
        _firstPaintMs = -1;
        _pendingRestorePage = -1;
        _pendingRestoreLocal = 0;
        _lastGoodPage = -1;
        _lastEvictPage = -1;
        _restoreWarned = false;
        _lastProgressPage = -1; _lastProgressPanel = -1; _lastProgressLongScroll = -1;

        // 缩放记忆按"整本书"（同一部漫画的各话共享）+ 迁移旧版按章节存的记录
        _bookKey = BookPrefs.ZoomKeyFor(provider.SourcePath);
        float? savedZoom = BookPrefs.GetZoom(_bookKey);
        if (savedZoom is null && progress is { ZoomScale: > 0.2f } && Math.Abs(progress.ZoomScale - 1f) > 0.001f)
        {
            savedZoom = progress.ZoomScale;          // DB 里有但 settings.json 没有 → 回填
            BookPrefs.SetZoom(_bookKey, savedZoom.Value);
        }
        if (savedZoom is { } sz && Math.Abs(sz - 1f) > 0.001f)
        {
            _zoom = Math.Clamp(sz, ZoomMin, ZoomMax);
            _hx0 = Hx0For(_zoom);
            Log.W($"恢复本书缩放 {_zoom:F2}x（{Path.GetFileName(_bookKey)}）");
        }
        // 阅读位置：按"页 + 页内偏移"恢复（页高此时未知，延后到布局完成再应用）
        if (progress is not null && progress.PageIndex >= 0)
        {
            _pendingRestorePage = Math.Clamp(progress.PageIndex, 0, Math.Max(0, provider.Pages.Count - 1));
            _pendingRestoreLocal = Math.Max(0f, progress.CanvasOffsetPx);
            _pageCursor = _pendingRestorePage;
            Log.W($"待恢复阅读位置 页{_pendingRestorePage + 1} 页内 {_pendingRestoreLocal:F0}px（缩放 {progress.ZoomScale:F2}x）");
        }
        else
        {
            _pageCursor = 0;
        }
        // 解码窗口以 _curPageIdx 为起点。换书/恢复时必须同步，否则它停在上一本的页码
        // （或 0），后台只会去解码旧位置，恢复页永远不解码 → 首次打开黑屏，滚一下才出图。
        _curPageIdx = _pageCursor;
        Log.W($"阅读模式={ModeName}{(_readMode == 2 ? (_rtl ? "·右开" : "·左开") : "")}（Ctrl+M 切换）");

        UpdateDecodeHint();
        _pipeline = new DecodePipeline(provider, _store, GetViewInfo, _decodeTargetWidth, ResolveUpscalePathForDecode);
        _pipeline.Start();
        Wake();
    }

    /// <summary>关闭当前漫画：保存进度，释放解码线程、页面仓库、provider 与分格状态。
    /// D3D 设备保留供下一次打开复用；书库/菜单/空状态由主窗口切换。</summary>
    public void CloseProvider()
    {
        if (_provider is null && _store.Count == 0) return;
        SaveProgressNow();
        _panelMode = false;
        _panels.Clear();
        _panelCursor = 0;
        _panelSnapshot = null;
        _panelPanX = _panelPanY = 0;
        _pagePanX = _pagePanY = 0;
        _lastDrawnPanelMode = false;
        _lastDrawnPanelCursor = -1;
        _lastGoodPanel = -1;
        ResetLongPanelState();
        _panelSkip = 0;
        _pipeline?.Dispose();
        _pipeline = null;
        _upscaleDisplayEnabled = false;
        _upscaleLookup = null;
        _upscaleNavLimit = -1;
        lock (_store.Gate)
        {
            foreach (var p in _store.Pages) foreach (var s in p.Strips) s.Gpu?.Dispose();
            _store.BuildFrom(Array.Empty<string>());
        }
        while (_store.GpuDispose.TryDequeue(out var stale)) stale?.Dispose();
        _provider?.Dispose();
        _provider = null;
        _db = null;
        _bookId = 0;
        _chapterId = 0;
        _chapterIdForPage = null;
        _bookKey = "";
        _pendingRestorePage = -1;
        _pendingRestoreLocal = 0;
        _restoreWarned = false;
        _lastProgressPage = -1;
        _lastProgressPanel = -1;
        _lastProgressOffset = -1;
        _lastProgressLongScroll = -1;
        _lastGoodPage = -1;
        _lastEvictPage = -1;
        _curPageIdx = 0;
        _pageCursor = 0;
        _offset = 0;
        _scrollTarget = 0;
        _zoom = 1f;
        _hx0 = 0;
        _totalH = 0;
        _layoutVer = -1;
        _layoutForBackW = -1;
        _firstPaintMs = -1;
        ForceFullRedraw();
        Log.W("已关闭当前漫画，解码与分格资源已释放");
    }

    /// <summary>动态解码宽度：跟随窗口物理宽度分 256 桶（避免 resize 抖动导致频繁变化）。</summary>
    private static int DecodeHintFor(int backW) =>
        Math.Clamp((Math.Clamp(backW, 1080, 2560) + 127) / 256 * 256, 1024, 2560);

    private void UpdateDecodeHint()
    {
        if (_backW <= 0) return;
        int hint = DecodeHintFor(_backW);
        if (hint == _decodeTargetWidth) return;
        _decodeTargetWidth = hint;
        if (_pipeline is not null) _pipeline.DecodeTargetWidth = hint;
        Log.W($"解码宽度动态调整 → {hint}（窗口物理宽 {_backW}）");
    }

    /// <summary>给定缩放下的默认水平偏移：zoom&gt;1 取可平移范围中点（居中），zoom&lt;1 为对称居中值（两侧同宽黑边）。</summary>
    private float Hx0For(float z) => z > 1f ? (_backW - _backW / z) / 2f : -(_backW / z - _backW) / 2f;

    private void SaveZoomPref()
    {
        if (_provider is not null && _bookKey.Length > 0) BookPrefs.SetZoom(_bookKey, _zoom);
    }

    /// <summary>把当前阅读位置推给 LibraryDb（纯内存赋值，节流落盘；绝不在这里碰磁盘）。
    /// 记录的是"页 + 页内纵向偏移"——比裸世界坐标稳（未解码页高度只是估算）。</summary>
    private void PostProgress()
    {
        if (_db is null || _bookId == 0) return;
        if (_panelMode && _panels.Count > 0)
        {
            var slice = _panels[Math.Clamp(_panelCursor, 0, _panels.Count - 1)];
            int savePage = slice.PageIndex;
            float saveFraction = slice.Y0;
            // 超长格可能滚了很多屏：把屏幕顶端的源页 + 页内位置写进现有进度字段，
            // 重开/恢复分格时据此回到同一格内的同一段，而不是回到格首。
            if (_longPanelActive && TryGetLongPanelTopSource(out int topPage, out float topFraction))
            {
                savePage = topPage;
                saveFraction = topFraction;
            }
            float worldH = _store.Peek(savePage)?.WorldH ?? 0f;
            _db.PostProgress(new ProgressSnapshot
            {
                BookId = _bookId,
                ChapterId = ChapterIdForPage(savePage),
                PageIndex = savePage,
                // 普通格存格首；超长格存当前视口顶端，重开时据此落回同一格
                CanvasOffsetPx = Math.Max(0f, saveFraction * worldH),
                ZoomScale = _panelSnapshot?.Zoom ?? _zoom,
                Mode = _panelSnapshot?.ReadMode ?? _readMode,
            });
            return;
        }
        var (page, local) = Locate(_offset);
        _db.PostProgress(new ProgressSnapshot
        {
            BookId = _bookId,
            ChapterId = ChapterIdForPage(page),
            PageIndex = page,
            CanvasOffsetPx = Math.Max(0f, local),
            ZoomScale = _zoom,
            Mode = _readMode,
        });
    }

    private long ChapterIdForPage(int page)
    {
        if (_chapterIdForPage is null) return _chapterId;
        try
        {
            long id = _chapterIdForPage(page);
            return id != 0 ? id : _chapterId;
        }
        catch { return _chapterId; }
    }

    /// <summary>切书/退出时：缩放写 settings.json（人可读备份）+ 进度立即落盘。</summary>
    public void SaveProgressNow()
    {
        if (!_panelMode) SaveZoomPref();
        PostProgress();
        _db?.Flush();
    }

    private DecodePipeline.ViewInfo GetViewInfo()
    {
        // 分格模式：按当前格的页号预取 ±2 页（同一页可能有多个格，切格不换页也不掉图）
        if (_panelMode && _panels.Count > 0)
        {
            int n = _store.Count;
            var slice = _panels[Math.Clamp(_panelCursor, 0, _panels.Count - 1)];
            // 跨页格（尤其跨多页的超长格）每一段都要可画：解码窗口必须覆盖整格，
            // 不能只看格子的第一页 ±2，否则后面的段永远不解码、整格一直停在占位画面。
            int pi = Math.Clamp(slice.PageIndex, 0, n - 1);
            int a = Math.Clamp(slice.PageIndex - 2, 0, n - 1);
            int b = Math.Clamp(slice.LastPageIndex + 2, 0, n - 1);
            float top = _store.Peek(a)?.WorldY ?? 0;
            var pb = _store.Peek(b);
            float bottom = (pb?.WorldY ?? 0) + (pb?.WorldH ?? _backH);
            return new DecodePipeline.ViewInfo(pi, top, bottom);
        }
        // 页漫模式：预取窗口按**页**算（±2 页）。若按"±2 屏"算，条漫的单页往往有 3~6 屏高，
        // 窗口根本覆盖不到下一页 → 双页模式的第二页永远不解码（实测踩中）。
        if (_readMode != 0 && _store.Count > 0)
        {
            int n = _store.Count;
            int a = Math.Clamp(_curPageIdx - 2, 0, n - 1);
            int b = Math.Clamp(_curPageIdx + 2, 0, n - 1);
            float top = _store.Peek(a)?.WorldY ?? 0;
            var pb = _store.Peek(b);
            float bottom = (pb?.WorldY ?? 0) + (pb?.WorldH ?? _backH);
            return new DecodePipeline.ViewInfo(_curPageIdx, top, bottom);
        }
        float visH = _visH;
        return new DecodePipeline.ViewInfo(_curPageIdx, _offset - 2f * visH, _offset + visH + 2f * visH);
    }

    // ---------- 布局 ----------

    private void EnsureLayout()
    {
        if (_store.Count == 0 || _backW <= 0) return;
        int ver;
        lock (_store.Gate) ver = _store.Version;
        if (ver == _layoutVer && _layoutForBackW == _backW) return;

        // 重排前锚定（页号+页内偏移），避免解码导致滚动位置跳变
        int anchorPage = 0; float anchorLocal = 0;
        if (_layoutVer >= 0) (anchorPage, anchorLocal) = Locate(_offset);

        lock (_store.Gate)
        {
            float y = 0;
            foreach (var p in _store.Pages)
            {
                float worldH = p.Decoded && p.W > 0
                    ? p.H * (_backW / (float)p.W)
                    : 1.2f * _backH;
                p.WorldY = y; p.WorldH = worldH;
                y += worldH;
            }
            _totalH = y;
        }
        _layoutVer = ver;
        _layoutForBackW = _backW;
        var anchorP = _store.Peek(anchorPage);
        float newOffset = (anchorP?.WorldY ?? 0) + Math.Min(anchorLocal, anchorP?.WorldH ?? 0);
        // 恢复上次阅读位置：按"页 + 页内偏移"定位，而不是直接用世界坐标——
        // 未解码页的高度只是估算（1.2 屏），世界坐标会指错地方；页+页内偏移则在
        // 该页真正解码后依然稳定（后续重排靠页锚定自然保持）。
        if (_pendingRestorePage >= 0)
        {
            var rp = _store.Peek(_pendingRestorePage);
            if (rp is not null)
            {
                newOffset = rp.WorldY + Math.Min(_pendingRestoreLocal, rp.WorldH);
                if (rp.Decoded)
                {
                    Log.W($"恢复阅读位置 页{_pendingRestorePage + 1} 页内 {_pendingRestoreLocal:F0}px → 世界 {newOffset:F0}px（页已解码，定位精确）");
                    _pendingRestorePage = -1;
                }
                else if (!_restoreWarned)
                {
                    _restoreWarned = true;
                    Log.W($"恢复阅读位置 页{_pendingRestorePage + 1} 页内 {_pendingRestoreLocal:F0}px（该页尚未解码，先落在估算位置，解码后自动校正）");
                }
            }
        }
        _offset = Math.Clamp(newOffset, 0, _maxOffset);
        _scrollTarget = _offset;
        // 重排/恢复后偏移已变，但这里绕过了 Offset 属性的 setter，必须自己同步页码；
        // 解码管线按 _curPageIdx 找候选页，页码不同步会让恢复页永不解码（首次打开黑屏）。
        _curPageIdx = Locate(_offset).page;
    }

    private (int page, float local) Locate(float worldY)
    {
        int lo = 0, hi = _store.Count - 1;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) / 2;
            var pm = _store.Peek(mid);
            if (pm is null) break;
            if (pm.WorldY <= worldY) lo = mid; else hi = mid - 1;
        }
        var p = _store.Peek(lo);
        return (lo, worldY - (p?.WorldY ?? 0));
    }

    private float Offset
    {
        get => _offset;
        set
        {
            _offset = Math.Clamp(value, 0, _maxOffset);
            _curPageIdx = Locate(_offset).page;
            // 恢复页尚未解码时用户已经自己滚走了：放弃"解码后再校正回旧位置"，以用户操作为准。
            if (_pendingRestorePage >= 0)
            {
                _pendingRestorePage = -1;
                Log.W("用户已滚动/跳转，取消恢复位置的后续自动校正");
            }
        }
    }

    // ---------- 渲染 ----------

    private void OnRendering(object? sender, EventArgs e)
    {
        if (_ctx is null || _target is null || _backW == 0) return;
        double now = _clock.Elapsed.TotalSeconds;
        double dt = _lastFrameTs <= 0 ? 1 / 60.0 : Math.Min(0.25, now - _lastFrameTs);
        _lastFrameTs = now;

        try { Frame(dt); }
        catch (Exception ex)
        {
            Log.W($"渲染异常 {ex.Message}");
            // 异常可能停在 Lock 与 FinishFrame 之间：先把 D2D 收尾、释放合成锁，
            // 否则下一帧 Lock 永远等不到，整个画面冻结。
            try
            {
                if (_drawBegun) { _ctx?.EndDraw(); _drawBegun = false; }
            }
            catch { /* 已经坏掉的 EndDraw 不再掩盖原始异常 */ }
            ReleaseSurfaceLock();
        }

        // 诊断导出（在渲染回调里，不受空闲跳绘影响——纹理里存着最后一次绘制结果）
        if (!_dumped && DumpPath is not null && DumpAtSec >= 0 && _clock.Elapsed.TotalSeconds >= DumpAtSec)
        {
            _dumped = true;
            DumpTarget();
        }
    }

    private void Frame(double dt)
    {
        // 后台线程排队的旧 GPU 位图 → UI 线程统一释放（D2D 单线程工厂约束）
        while (_store.GpuDispose.TryDequeue(out var stale)) stale?.Dispose();

        // 硬看门狗（渲染回调内检查，不会被 UI 繁忙饿死）
        if (_autoCloseAtMs < 0 && AutoCloseAfterSec > 0)
            _autoCloseAtMs = _clock.Elapsed.TotalMilliseconds + AutoCloseAfterSec * 1000;
        if (_autoCloseAtMs > 0 && _clock.Elapsed.TotalMilliseconds >= _autoCloseAtMs)
        {
            _autoCloseAtMs = -2;
            Log.W($"autoclose 看门狗触发（{AutoCloseAfterSec:F0}s）");
            RequestClose?.Invoke();
        }

        EnsureLayout();
        if (_panelMode && _panels.Count > 0)
        {
            _panelCursor = Math.Clamp(_panelCursor, 0, _panels.Count - 1);
            RefreshLongPanelState();
            SyncPanelPage();
            if (AutoScrollScreensPerSec > 0)
            {
                _autoPageAcc += dt * AutoScrollScreensPerSec;
                if (_autoPageAcc >= 1.0)
                {
                    _autoPageAcc = 0;
                    if (_longPanelActive && _longPanelScroll < _longPanelMaxScroll - 0.5f)
                        ScrollLongPanelPx(_backH);
                    else
                        StepPanel(1);
                }
            }
            var curSlice = _panels[_panelCursor];
            int pi = curSlice.PageIndex;
            if (pi != _lastEvictPage || curSlice.LastPageIndex != _lastEvictPanelLast)
            {
                _lastEvictPage = pi;
                _lastEvictPanelLast = curSlice.LastPageIndex;
                int lo = curSlice.PageIndex - 2, hi = curSlice.LastPageIndex + 2;
                if (_lastGoodPanel >= 0 && _lastGoodPanel < _panels.Count)
                {
                    var goodSlice = _panels[_lastGoodPanel];
                    lo = Math.Min(lo, goodSlice.PageIndex - 1);
                    hi = Math.Max(hi, goodSlice.LastPageIndex + 1);
                }
                EvictOutsidePages(lo, hi);
            }
        }
        else if (_readMode != 0)
        {
            // 页漫模式：世界坐标吸附到当前页起点——解码预取窗口沿用同一条管线，零改动
            _pageCursor = Math.Clamp(_pageCursor, 0, Math.Max(0, _store.Count - 1));
            // 自动翻页（诊断/演示：--autoscroll 在页漫下解释为"每秒翻几页"）
            if (AutoScrollScreensPerSec > 0)
            {
                _autoPageAcc += dt * AutoScrollScreensPerSec;
                if (_autoPageAcc >= 1.0)
                {
                    _autoPageAcc = 0;
                    int step = _readMode == 2 ? 2 : 1;
                    int maxP = Math.Max(0, _store.Count - step);
                    _pageCursor = _pageCursor + step > maxP ? 0 : _pageCursor + step;
                }
            }
            _offset = _store.Peek(_pageCursor)?.WorldY ?? 0;
            _scrollTarget = _offset;
            _curPageIdx = _pageCursor;
            if (_pageCursor != _lastDrawnCursor) ScheduleSettleRedraw();   // 自动翻页也要补画
            // 窗口维护放在这里（每帧都跑）：绘制路径在"页没就绪"时会提前返回，
            // 把逐出写在那里会导致快翻时永远不逐出 → 8K 图内存一路涨到 1.2GB
            if (_pageCursor != _lastEvictPage)
            {
                _lastEvictPage = _pageCursor;
                int lo = _pageCursor - 2, hi = _pageCursor + (_readMode == 2 ? 3 : 2);
                if (_lastGoodPage >= 0) { lo = Math.Min(lo, _lastGoodPage - 1); hi = Math.Max(hi, _lastGoodPage + 1); }
                EvictOutsidePages(lo, hi);
            }
        }
        else if (AutoScrollScreensPerSec > 0)
        {
            Offset = _offset + AutoScrollScreensPerSec * (_backH / _zoom) * (float)dt;
            _scrollTarget = _offset;
        }
        else
        {
            // 平滑滚动：向目标偏移做指数逼近（时间常数 ~90ms）。
            // 滚轮/键盘不再瞬移半屏，而是像网页一样连续滑过去；连发滚轮自然累积。
            _scrollTarget = Math.Clamp(_scrollTarget, 0, _maxOffset);
            float diff = _scrollTarget - _offset;
            if (Math.Abs(diff) > 0.25f)
            {
                float k = 1f - MathF.Exp(-(float)dt / 0.09f);
                Offset = _offset + diff * k;
            }
            else if (diff != 0f) Offset = _scrollTarget;
        }
        bool zoomSwitched = false;
        if (ZoomTest && ++_zoomToggleCounter % 60 == 0)
        {
            float target = _zoom < 1.01f ? 1.5f : 1f;
            _zoom = Math.Clamp(target, 0.5f, 3f);
            _hx0 = Hx0For(_zoom);
            zoomSwitched = true;
        }

        // 周期杂务：**必须在"是否需要重绘"判断之前做**——否则页漫静止、或条漫停住不动时，
        // 空闲跳绘会让整帧逻辑直接返回，5s 状态日志与 30s 进度落盘就永远不会发生
        // （实测：页漫模式下一条状态日志都没有）。这里只做内存操作，不碰 GPU。
        Housekeeping();

        // 合成停摆 → CPU 空闲（否则渲染循环 122fps 常驻占满 UI 线程，饿死 Background 级定时器）
        int verNow;
        lock (_store.Gate) verNow = _store.Version;
        bool needDraw = zoomSwitched
            || Math.Abs(_offset - _lastDrawnOffset) > 0.01f
            || _zoom != _lastDrawnZoom
            || _hx0 != _lastDrawnHx0
            || _backW != _lastDrawnBackW
            || verNow != _lastDrawnVer
            || _gpuUploads != _lastDrawnUploads
            || _pageCursor != _lastDrawnCursor
            || _readMode != _lastDrawnMode
            || _panelMode != _lastDrawnPanelMode
            || _panelCursor != _lastDrawnPanelCursor
            || _pagePanX != _lastDrawnPagePanX || _pagePanY != _lastDrawnPagePanY
            || _panelPanX != _lastDrawnPanelPanX || _panelPanY != _lastDrawnPanelPanY
            || _longPanelActive != _lastDrawnLongPanel
            || Math.Abs(_longPanelScroll - _lastDrawnLongScroll) > 0.01f
            || Math.Abs(_longPanelMaxScroll - _lastDrawnLongMax) > 0.01f
            || _store.GpuDispose.Count > 0
            || ProbeMagenta;   // 诊断模式每帧都画（观察合成是否随绘制恢复）
        // 翻页后的"补画"：到点强制重绘一次，覆盖可能被抓到的半张帧
        if (_settleRemaining > 0 && _clock.Elapsed.TotalMilliseconds >= _settleAt)
        {
            _settleRemaining--;
            _settleAt = _clock.Elapsed.TotalMilliseconds + 90;
            needDraw = true;
            _settleDraws++;
        }
        if (!needDraw)
        {
            return;   // 无变化：不画、不标脏。合成随之停摆（CPU 空闲）；输入事件会 InvalidateVisual 唤醒
        }


        _lastDrawnCursor = _pageCursor; _lastDrawnMode = _readMode;

        if (_panelMode) { DrawPanelMode(verNow, dt); return; }
        if (_readMode != 0)
        {
            DrawPageMode(verNow, dt);
            return;
        }

        BeginSurfaceDraw();
        if (ProbeMagenta)
        {
            // 诊断 A/B：纯色填充，完全不碰 DrawBitmap
            _ctx!.Clear(new Color4(1f, 0f, 1f, 1f));
            FinishFrame(verNow, true, dt, zoomSwitched);
            return;
        }
        _ctx!.Clear(new Color4(0.05f, 0.05f, 0.07f, 1f));
        _ctx.Transform = System.Numerics.Matrix3x2.Identity;   // 全部按屏幕像素直接绘制

        // 水平屏幕范围（整数像素，含缩放/居中平移）
        int px0 = (int)MathF.Floor((0f - _hx0) * _zoom);
        int px1 = (int)MathF.Ceiling((_backW - _hx0) * _zoom);

        float visH = _visH;
        float y0 = _offset, y1 = _offset + visH;
        float nearTop = y0 - 3f * visH, nearBottom = y1 + 3f * visH;   // 上传窗口 ±3屏
        float farTop = y0 - 5f * visH, farBottom = y1 + 5f * visH;      // 逐出窗口 ±5屏（迟滞）

        long gpuStrips = 0;
        bool anyDrawn = false;
        for (int i = 0; i < _store.Count; i++)
        {
            var p = _store.Peek(i);
            if (p is null) continue;

            // 远端页：整页逐出 GPU 条带
            if (p.WorldY + p.WorldH < farTop || p.WorldY > farBottom)
            {
                lock (_store.Gate)
                {
                    foreach (var s in p.Strips) { s.Gpu?.Dispose(); s.Gpu = null; }
                }
                continue;
            }

            bool decoded;
            lock (_store.Gate) decoded = p.Decoded;
            if (!decoded) continue;
            if (p.WorldY > nearBottom) continue;

            float k = p.W > 0 ? _backW / (float)p.W : 1f;
            List<StripModel> strips;
            lock (_store.Gate) strips = p.Strips;
            foreach (var s in strips)
            {
                float top = p.WorldY + s.Y0 * k, bottom = p.WorldY + (s.Y0 + s.H) * k;
                if (bottom < farTop || top > farBottom)
                {
                    lock (_store.Gate) { s.Gpu?.Dispose(); s.Gpu = null; }
                    continue;
                }
                if (bottom < nearTop || top > nearBottom)
                {
                    lock (_store.Gate) { if (s.Gpu is not null) gpuStrips++; }
                    continue;   // ±3~5屏之间：保留已上传的，但不再上传新的
                }
                lock (_store.Gate)
                {
                    if (s.Gpu is null && s.Raw is not null)
                    {
                        s.Gpu = UploadStrip(s);
                        if (s.Gpu is not null) { s.Raw = null; _gpuUploads++; }
                    }
                    if (s.Gpu is not null) gpuStrips++;
                }
                if (top < y1 && bottom > y0 && s.Gpu is not null)
                {
                    // 屏幕空间整数像素对齐：相邻条带共享同一世界边界 → 取整结果一致 → 无拼缝
                    // （floor/ceil 各外扩 ≤1px，重叠不可见；之前的浮点栅格化会漏 1px 背景出来）
                    float sTop = (top - _offset) * _zoom, sBot = (bottom - _offset) * _zoom;
                    int py0 = (int)MathF.Floor(sTop), py1 = (int)MathF.Ceiling(sBot);
                    if (py1 > py0)
                    {
                        _ctx.DrawBitmap(s.Gpu, new Vortice.RawRectF(px0, py0, px1, py1), 1f,
                            BitmapInterpolationMode.Linear, null);
                        anyDrawn = true;
                        _frameDrawCalls++;
                    }
                }
            }
            // 近窗口内存在"缺失条带"（Gpu 与 Raw 均无）→ 该页需要重新解码
            if (p.WorldY <= nearBottom && p.WorldY + p.WorldH >= nearTop)
            {
                float k2 = p.W > 0 ? _backW / (float)p.W : 1f;
                bool hasGap = false;
                lock (_store.Gate)
                {
                    foreach (var s in p.Strips)
                    {
                        if (s.Gpu is not null || s.Raw is not null) continue;
                        float top2 = p.WorldY + s.Y0 * k2, bottom2 = p.WorldY + (s.Y0 + s.H) * k2;
                        if (top2 <= nearBottom && bottom2 >= nearTop) { hasGap = true; break; }
                    }
                }
                if (hasGap) { lock (_store.Gate) { p.Decoded = false; _store.Version++; } }
            }
        }
        _stripsOnGpu = gpuStrips;
        FinishFrame(verNow, anyDrawn, dt, zoomSwitched);
    }

    /// <summary>页漫模式渲染（单页 / 双页、左右开）。复用同一套条带位图，只是布局从"连续长卷"
    /// 换成"按窗口等比铺一张/两张页"，因此不需要新的解码/上传路径。</summary>
    /// <summary>页漫窗口维护：±2 页之外释放像素（GPU 条带 + 内存原图）。
    /// 页漫路径早期没做这件事——8K 大图快速翻页时内存一路涨到 1.6GB。</summary>
    private void EvictOutsidePages(int from, int to)
    {
        int n = _store.Count;
        for (int i = 0; i < n; i++)
        {
            if (i >= from && i <= to) continue;
            var p = _store.Peek(i);
            if (p is null) continue;
            lock (_store.Gate)
            {
                bool any = false;
                foreach (var s in p.Strips)
                {
                    if (s.Gpu is not null) { _store.GpuDispose.Enqueue(s.Gpu); s.Gpu = null; any = true; }
                    if (s.Raw is not null) { s.Raw = null; any = true; }
                }
                if (any) { /* Decoded 保持 true：布局高度不变，缺数据由下面的缺口检测兜底 */ }
            }
        }
    }

    /// <summary>目标页是否有解码失败的（损坏图）——只有这种情况才允许画空帧，避免永远卡在上一页。</summary>
    private bool AnyTargetPageFailed()
    {
        int n = _store.Count;
        int cnt = _readMode == 2 ? 2 : 1;
        for (int k = 0; k < cnt; k++)
        {
            int pi = _pageCursor + k;
            if (pi >= n) break;
            var p = _store.Peek(pi);
            if (p is { Failed: true }) return true;
        }
        return false;
    }

    /// <summary>在 center±radius 内找最近的可画页（快速翻页时用来"先显示点真东西"）。</summary>
    private int FindDrawableNear(int center, int radius)
    {
        int n = _store.Count;
        for (int d = 0; d <= radius; d++)
        {
            int a = center - d, b = center + d;
            if (a >= 0 && a < n && PageDrawable(a)) return a;
            if (d != 0 && b >= 0 && b < n && PageDrawable(b)) return b;
        }
        return -1;
    }

    /// <summary>该页当前能否直接画（已解码、尺寸有效、条带都有数据）。</summary>
    private bool PageDrawable(int idx)
    {
        var p = _store.Peek(idx);
        if (p is null || !p.Decoded || p.H <= 0) return false;
        lock (_store.Gate)
        {
            foreach (var s in p.Strips) if (s.Gpu is null && s.Raw is null) return false;
        }
        return true;
    }

    /// <summary>跨页格要所有来源页都可画，才能整格拼出来。</summary>
    private bool PanelDrawable(PanelSlice slice)
    {
        foreach (var seg in slice.Segments)
            if (!PageDrawable(seg.PageIndex)) return false;
        return true;
    }

    /// <summary>页"已解码"但条带既没 GPU 也没内存原图 = 数据被逐出过 → 需要重解。</summary>
    private bool PageHasGap(PageModel p)
    {
        if (!p.Decoded) return false;
        lock (_store.Gate)
        {
            foreach (var s in p.Strips)
                if (s.Gpu is null && s.Raw is null) return true;
        }
        return false;
    }

    /// <summary>分格渲染：只画当前格，源图按纵向裁剪区间取子矩形；跨页格把各段按顺序拼接。
    /// 整格缩放到窗口内（高不超过 85% 屏高、宽不超过屏宽），且最多放大到源像素的
    /// <see cref="PanelMaxUpscale"/> 倍，避免小格强行铺满后发虚。
    /// 未就绪时沿用最近的可画格，实在没有就保留上一帧，绝不清成黑屏。</summary>
    private void DrawPanelMode(int verNow, double dt)
    {
        int nPanels = _panels.Count;
        if (nPanels == 0) return;
        _panelCursor = Math.Clamp(_panelCursor, 0, nPanels - 1);
        var target = _panels[_panelCursor];
        foreach (var seg in target.Segments)
        {
            var targetPg = _store.Peek(seg.PageIndex);
            if (targetPg is not null && PageHasGap(targetPg))
            {
                lock (_store.Gate) { targetPg.Decoded = false; _store.Version++; }
                _gapRedecode++;
                Log.W($"分格缺口：页{seg.PageIndex + 1} 需要重解");
            }
        }

        int drawCursor = _panelCursor;
        bool placeholder = false;
        if (!PanelDrawable(target))
        {
            int near = -1;
            for (int d = 1; d <= 4 && near < 0; d++)
            {
                int a = _panelCursor - d, b = _panelCursor + d;
                if (a >= 0 && PanelDrawable(_panels[a])) near = a;
                else if (b < nPanels && PanelDrawable(_panels[b])) near = b;
            }
            if (near < 0 && _lastGoodPanel >= 0 && _lastGoodPanel < nPanels
                && PanelDrawable(_panels[_lastGoodPanel])) near = _lastGoodPanel;
            if (near < 0) { _panelSkip++; return; }
            drawCursor = near;
            placeholder = true;
        }

        var slice = _panels[drawCursor];

        // 先量出整格的原始尺寸：宽取各段最大宽度，高为各段裁剪高度之和。
        float totalH = 0f, maxW = 0f;
        foreach (var seg in slice.Segments)
        {
            var pg = _store.Peek(seg.PageIndex);
            if (pg is null || !pg.Decoded || pg.H <= 0) return;
            totalH += Math.Max(1f, (Math.Clamp(seg.Y1, 0f, 1f) - Math.Clamp(seg.Y0, 0f, 1f)) * pg.H);
            if (pg.W > maxW) maxW = pg.W;
        }
        if (totalH <= 0f || maxW <= 0f) return;

        // 普通格保持原公式：整格按 85% 屏高 contain，最多放大到源像素的 1.5 倍。
        // 只有当前目标格被判定为超长格时，才按受限的放大比例显示、由 _longPanelScroll 决定纵向视口。
        // 占位帧（邻近格）永远走普通算法，避免目标尚未就绪时闪现另一个长格的滚动位置。
        var layout = LongPanelLayout.Measure(maxW, totalH, _backW, _backH);
        bool longView = !placeholder && _longPanelActive && _panelCursor == drawCursor && layout.IsLong;
        float scale = longView ? layout.Scale : layout.RegularScale;
        if (scale <= 0f || float.IsNaN(scale)) return;
        float dw = maxW * scale, dh = totalH * scale;
        float cx = (_backW - dw) / 2f;
        float cy = longView
            ? -Math.Clamp(_longPanelScroll, 0f, layout.MaxScroll)
            : (_backH - dh) / 2f;

        BeginSurfaceDraw();
        _ctx!.Clear(new Color4(0.05f, 0.05f, 0.07f, 1f));
        _ctx.Transform = System.Numerics.Matrix3x2.Identity;

        bool anyDrawn = false;
        int stripCount = 0, missingStrips = 0;
        float destY = cy;
        foreach (var seg in slice.Segments)
        {
            var p = _store.Peek(seg.PageIndex);
            if (p is null || !p.Decoded || p.H <= 0) continue;
            float cropY0 = Math.Clamp(seg.Y0, 0f, 1f) * p.H;
            float cropY1 = Math.Clamp(seg.Y1, 0f, 1f) * p.H;
            float segH = Math.Max(1f, cropY1 - cropY0);
            float segW = p.W * scale;
            float x0 = cx + (maxW - p.W) * scale / 2f;
            List<StripModel> strips;
            lock (_store.Gate) strips = p.Strips;
            stripCount += strips.Count;
            foreach (var s in strips)
            {
                float sy0 = s.Y0, sy1 = s.Y0 + s.H;
                float iy0 = Math.Max(sy0, cropY0), iy1 = Math.Min(sy1, cropY1);
                if (iy1 <= iy0) continue;
                float dy0 = destY + (iy0 - cropY0) * scale;
                float dy1 = destY + (iy1 - cropY0) * scale;
                // 超长格整张图有几千甚至上万像素高，但视口只采样当前这一屏；
                // 完全在视口外的条带不传 GPU、不提交绘制（不影响普通格，它们的条带都在屏内）。
                if (dy1 <= 0f || dy0 >= _backH) continue;
                lock (_store.Gate)
                {
                    if (s.Gpu is null && s.Raw is not null) { s.Gpu = UploadStrip(s); if (s.Gpu is not null) { s.Raw = null; _gpuUploads++; } }
                }
                if (s.Gpu is null) { missingStrips++; continue; }
                var dest = new Vortice.RawRectF(x0, dy0, x0 + segW, dy1);
                var src = new Vortice.RawRectF(0, iy0 - sy0, s.W, iy1 - sy0);
                _ctx.DrawBitmap(s.Gpu, dest, 1f, BitmapInterpolationMode.Linear, src);
                anyDrawn = true;
                _frameDrawCalls++;
            }
            destY += segH * scale;
        }
        if (!placeholder && anyDrawn) _lastGoodPanel = drawCursor;
        FinishFrame(verNow, anyDrawn, dt);
        if (!anyDrawn)
        {
            _emptyDraws++;
            if (_emptyDraws <= 5 || _emptyDraws % 50 == 0)
                Log.W($"[分格空帧#{_emptyDraws}] 格{drawCursor + 1}/{nPanels} " +
                      $"页{slice.PageIndex + 1}~{slice.LastPageIndex + 1} " +
                      $"页高合计={totalH:F0} 源宽={maxW:F0} 源高裁剪={totalH:F0} 条带={stripCount} 无数据条={missingStrips}");
        }
    }

    private void DrawPageMode(int verNow, double dt)
    {
        int nPages = _store.Count;
        if (nPages == 0) return;   // 还没书：什么都不画（绝不清屏，否则会把画面刷黑）

        int cnt = _readMode == 2 ? 2 : 1;

        // 缺口检测：目标页"标记已解码但条带数据已被逐出"时不能画（会画成空/黑），
        // 置回未解码让解码线程重解（与连续模式的缺口检测同一思路）
        for (int k = 0; k < cnt; k++)
        {
            int pi = Math.Clamp(_pageCursor + k, 0, nPages - 1);
            var pg = _store.Peek(pi);
            if (pg is not null && PageHasGap(pg))
            {
                lock (_store.Gate) { pg.Decoded = false; _store.Version++; }
                _gapRedecode++;
                Log.W($"页漫缺口：页{pi + 1} 需要重解（本帧保留上一页）");
            }
        }

        // 目标页就绪？没就绪就继续显示**上一张已经画好的页**（用户看到的是"停一下"，
        // 而不是黑屏/半张）——这是快速翻页体验的关键，不要清屏等解码。
        bool ready = true;
        for (int k = 0; k < cnt; k++)
        {
            int pi = _pageCursor + k;
            if (pi >= nPages) break;
            var pg = _store.Peek(pi);
            if (pg is null || !pg.Decoded || pg.H <= 0) { ready = false; break; }
        }
        int basePage = _pageCursor;
        bool placeholder = false;
        if (!ready && !AnyTargetPageFailed())
        {
            // 目标页没好：优先显示**最近的已就绪页**（±3），实在没有就停在上一张。
            // 快速翻页时解码跟不上是物理事实，但画面必须一直是"真图"，不能黑/灰。
            int near = FindDrawableNear(_pageCursor, 3);
            if (near < 0 && _lastGoodPage >= 0 && PageDrawable(_lastGoodPage)) near = _lastGoodPage;
            if (near < 0) { _skipNotReady++; return; }
            basePage = near;
            placeholder = true;
        }

        BeginSurfaceDraw();
        _ctx!.Clear(new Color4(0.05f, 0.05f, 0.07f, 1f));
        _ctx.Transform = System.Numerics.Matrix3x2.Identity;

        int n = _store.Count;
        if (n == 0) { FinishFrame(verNow, false, dt); return; }

        // 当前要显示的页（双页 = 相邻两页；右开时后一页在左）
        var slots = new List<(int Page, float Aspect)>();
        for (int k = 0; k < (placeholder ? 1 : cnt); k++)
        {
            int pi = basePage + k;
            if (pi >= n) break;
            var pg = _store.Peek(pi);
            float aspect = pg is not null && pg.Decoded && pg.H > 0 ? pg.W / (float)pg.H : 0.7f;
            slots.Add((pi, Math.Clamp(aspect, 0.2f, 4f)));
        }
        if (_readMode == 2 && _rtl && slots.Count == 2) (slots[0], slots[1]) = (slots[1], slots[0]);

        float sumA = slots.Sum(s => s.Aspect);
        float fitH = Math.Min(_backH, _backW / Math.Max(sumA, 0.01f));   // 铺满窗口的基准高度
        float H = fitH * _zoom;                                          // 用户缩放（页漫也吃缩放）
        float totalW = sumA * H;
        // 横向/竖向：能整页放下就居中；放不下则按用户平移量移动（拖拽可看上下左右）
        float maxPanX = Math.Max(0f, (totalW - _backW) / 2f);
        float maxPanY = Math.Max(0f, (H - _backH) / 2f);
        _pagePanX = Math.Clamp(_pagePanX, -maxPanX, maxPanX);
        _pagePanY = Math.Clamp(_pagePanY, -maxPanY, maxPanY);
        float cx = (_backW - totalW) / 2f + _pagePanX;
        float cy = (_backH - H) / 2f + _pagePanY;
        bool anyDrawn = false;

        foreach (var (pi, aspect) in slots)
        {
            var p = _store.Peek(pi);
            float pw = aspect * H;
            if (p is null || !p.Decoded || p.H <= 0) { cx += pw; continue; }
            float scale = H / p.H;
            List<StripModel> strips;
            lock (_store.Gate) strips = p.Strips;
            foreach (var s in strips)
            {
                float top = cy + s.Y0 * scale, bottom = cy + (s.Y0 + s.H) * scale;
                if (bottom < 0 || top > _backH) continue;
                lock (_store.Gate)
                {
                    if (s.Gpu is null && s.Raw is not null) { s.Gpu = UploadStrip(s); if (s.Gpu is not null) { s.Raw = null; _gpuUploads++; } }
                }
                if (s.Gpu is null) continue;
                int py0 = (int)MathF.Floor(top), py1 = (int)MathF.Ceiling(bottom);
                int px0 = (int)MathF.Floor(cx), px1 = (int)MathF.Ceiling(cx + pw);
                if (py1 > py0 && px1 > px0)
                {
                    _ctx.DrawBitmap(s.Gpu, new Vortice.RawRectF(px0, py0, px1, py1), 1f, BitmapInterpolationMode.Linear, null);
                    anyDrawn = true;
                    _frameDrawCalls++;
                }
            }
            cx += pw;
        }
        if (!placeholder && anyDrawn) _lastGoodPage = basePage;
        FinishFrame(verNow, anyDrawn, dt);
        if (!anyDrawn)
        {
            _emptyDraws++;
            if (_emptyDraws <= 5 || _emptyDraws % 50 == 0)
            {
                var dbg = "";
                lock (_store.Gate)
                {
                    for (int k = 0; k < slots.Count; k++)
                    {
                        var q = _store.Peek(slots[k].Page);
                        dbg += $" 页{slots[k].Page + 1}(dec={q?.Decoded} H={q?.H} 条={q?.Strips.Count} " +
                               $"无数据条={q?.Strips.Count(st => st.Gpu is null && st.Raw is null)})";
                    }
                }
                Log.W($"[空帧#{_emptyDraws}] 模式={ModeName} 缩放={_zoom:F2} H计算前槽={slots.Count}{dbg}");
            }
        }
    }

    /// <summary>每帧必做的轻量杂务（内存操作，不碰 GPU）：周期状态日志 + 进度快照。
    /// 之所以独立于"是否重绘"，是因为空闲跳绘下静止画面不会重绘，日志与进度会永远发不出来。</summary>
    private void Housekeeping()
    {
        double nowMs = _clock.Elapsed.TotalMilliseconds;

        // 5s 一条状态日志：位置/缩放/模式/帧成本，供自动跑测诊断
        if (nowMs - _lastStatusLogTs > 5000 && _provider is not null)
        {
            _lastStatusLogTs = nowMs;
            Log.W($"[状态] 偏移={_offset:F0}/{_totalH:F0} 缩放={_zoom:F2} 模式={ModeName} 页={_curPageIdx + 1}/{_store.Count} " +
                   $"帧均={_avgFrameMs:F1}ms 帧计(5s)={_statusFrames} 上帧绘制条带={_lastFrameDrawCalls} " +
                   $"GPU条带={_stripsOnGpu} 就绪跳过={_skipNotReady} 补画={_settleDraws} 缺口重解={_gapRedecode} " +
                   $"内存={Process.GetCurrentProcess().WorkingSet64 / 1048576:F0}MB" +
                   (_longPanelActive ? $" 长格滚动={_longPanelScroll:F0}/{_longPanelMaxScroll:F0}" : ""));
            _statusFrames = 0;
        }

        // 进度快照：只在位置真的变了才推（节流落盘由 LibraryDb 的后台线程负责）
        int panelSnap = _panelMode ? _panelCursor : -1;
        float longSnap = _longPanelActive ? _longPanelScroll : 0f;
        if (_bookId != 0 && (_curPageIdx != _lastProgressPage || Math.Abs(_offset - _lastProgressOffset) > 8f
                || panelSnap != _lastProgressPanel || Math.Abs(longSnap - _lastProgressLongScroll) > 8f)
            && nowMs - _lastProgressTs > 1500)
        {
            _lastProgressTs = nowMs;
            _lastProgressPage = _curPageIdx;
            _lastProgressOffset = _offset;
            _lastProgressPanel = panelSnap;
            _lastProgressLongScroll = longSnap;
            PostProgress();
        }
    }

    /// <summary>页漫当前要画的页是否都解码好了（双页要求两页都就绪）。</summary>
    private bool PagesReadyForDraw()
    {
        int n = _store.Count;
        if (n == 0) return true;
        int cnt = _readMode == 2 ? 2 : 1;
        for (int k = 0; k < cnt; k++)
        {
            int pi = _pageCursor + k;
            if (pi >= n) break;
            var p = _store.Peek(pi);
            if (p is null || !p.Decoded) return false;
        }
        return true;
    }

    /// <summary>强制等 GPU 把命令真正执行完（Map 一张 1x1 staging 会同步等待）。
    /// 条漫与页漫都需要：D3D11 写共享面与 WPF/DWM 读共享面之间没有隐式同步，
    /// 不等待会读到正在写的半张帧。</summary>
    private void WaitForGpu()
    {
        try
        {
            var ctx = _device11!.ImmediateContext;
            ctx.Flush();
            if (_syncStaging is null)
            {
                _syncStaging = _device11.CreateTexture2D(new Texture2DDescription
                {
                    Width = 1, Height = 1, MipLevels = 1, ArraySize = 1,
                    Format = DXGIFormat.B8G8R8A8_UNorm,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Staging,
                    BindFlags = BindFlags.None,
                    CPUAccessFlags = CpuAccessFlags.Read,
                    MiscFlags = ResourceOptionFlags.None,
                });
            }
            ctx.CopySubresourceRegion(_syncStaging, 0, 0, 0, 0, _tex11, 0);
            ctx.Map(_syncStaging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
            ctx.Unmap(_syncStaging, 0);
        }
        catch { /* 同步失败不影响正确性，退化为只 Flush */ }
    }

    /// <summary>开始向共享面绘制：先锁住 D3DImage，再清屏/画图。
    /// 只在 FinishFrame 里 AddDirtyRect + Unlock；渲染期间 WPF 合成器不能读同一张共享面。
    /// 这是 D3DImage 的标准用法，也是"读到半张帧/背景露出"的根治点。</summary>
    private void BeginSurfaceDraw()
    {
        _ctx!.Target = _target;
        _d3dImage.Lock();
        _surfaceLocked = true;
        _ctx.BeginDraw();
        _drawBegun = true;
    }

    private void ReleaseSurfaceLock()
    {
        if (!_surfaceLocked) return;
        _surfaceLocked = false;
        try { _d3dImage.Unlock(); }
        catch (Exception ex) { Log.W($"释放合成锁失败：{ex.Message}"); }
    }

    /// <summary>结束一帧：EndDraw → 等 GPU 写完 → 标脏 → 解锁 → 帧统计。两条渲染路径
    /// （连续 / 页漫）共用。**整段绘制都在锁内**，合成器不会在 Clear 与 DrawBitmap 之间采样。</summary>
    private void FinishFrame(int verNow, bool anyDrawn, double dt = 0, bool zoomSwitched = false)
    {
        try
        {
            if (_drawBegun) { _ctx!.EndDraw(); _drawBegun = false; }
            // 等 GPU 真正写完再解锁：跨设备共享面没有隐式同步，只 Flush 会让合成器
            // 读到还没执行完的帧（条漫滚动/页漫翻页时闪一下背景或半张图）。
            WaitForGpu();
            _d3dImage.AddDirtyRect(new Int32Rect(0, 0, _backW, _backH));
        }
        finally
        {
            _drawBegun = false;
            ReleaseSurfaceLock();
        }
        _lastDrawnOffset = _offset; _lastDrawnZoom = _zoom; _lastDrawnHx0 = _hx0;
        _lastDrawnBackW = _backW; _lastDrawnVer = verNow; _lastDrawnUploads = _gpuUploads;
        _lastDrawnCursor = _pageCursor; _lastDrawnMode = _readMode;
        _lastDrawnPanelMode = _panelMode; _lastDrawnPanelCursor = _panelCursor;
        _lastDrawnPagePanX = _pagePanX; _lastDrawnPagePanY = _pagePanY;
        _lastDrawnPanelPanX = _panelPanX; _lastDrawnPanelPanY = _panelPanY;
        _lastDrawnLongPanel = _longPanelActive;
        _lastDrawnLongScroll = _longPanelScroll;
        _lastDrawnLongMax = _longPanelMaxScroll;
        _frames++;

        double frameMs = dt * 1000;
        if (dt > 0)
        {
            _avgFrameMs = _avgFrameMs <= 0 ? frameMs : _avgFrameMs * 0.95 + frameMs * 0.05;
            if (frameMs > _maxFrameMs && frameMs < 500) _maxFrameMs = frameMs;
        }
        if (zoomSwitched) { _zoomSwitchCount++; _zoomFrameSum += frameMs; if (frameMs > _zoomMaxFrameMs) _zoomMaxFrameMs = frameMs; }

        _statusFrames++;

        _lastFrameDrawCalls = _frameDrawCalls; _frameDrawCalls = 0;

        if (anyDrawn && _firstPaintMs < 0 && _openT > 0)
            _firstPaintMs = _clock.Elapsed.TotalMilliseconds - _openT;
    }

    private ID2D1Bitmap1 UploadStrip(StripModel s)    {
        if (s.Raw is null) throw new InvalidOperationException();
        var gc = System.Runtime.InteropServices.GCHandle.Alloc(s.Raw, System.Runtime.InteropServices.GCHandleType.Pinned);
        try
        {
            return _ctx!.CreateBitmap(new SizeI(s.W, s.H), gc.AddrOfPinnedObject(), (uint)s.Stride,
                new BitmapProperties1(new DCommonPixelFormat(DXGIFormat.B8G8R8A8_UNorm, DCommonAlphaMode.Ignore)));
        }
        finally { gc.Free(); }
    }

    /// <summary>把 D3D11 共享纹理内容导出为 PNG 并统计非背景像素占比（诊断"画了没显示"类问题）。</summary>
    private void DumpTarget()
    {
        try
        {
            var desc = new Texture2DDescription
            {
                Width = (uint)_backW, Height = (uint)_backH, MipLevels = 1, ArraySize = 1,
                Format = DXGIFormat.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Staging,
                BindFlags = BindFlags.None,
                CPUAccessFlags = CpuAccessFlags.Read,
                MiscFlags = ResourceOptionFlags.None,
            };
            using var staging = _device11!.CreateTexture2D(desc);
            var ctx11 = _device11.ImmediateContext;
            ctx11.CopyResource(staging, _tex11!);   // Vortice: CopyResource(dst, src)
            var mapped = ctx11.Map((ID3D11Resource)staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
            int pitch = (int)mapped.RowPitch;
            var buf = new byte[_backW * _backH * 4];
            var srcBase = mapped.DataPointer;
            for (int y = 0; y < _backH; y++)
                System.Runtime.InteropServices.Marshal.Copy(IntPtr.Add(srcBase, y * pitch), buf, y * _backW * 4, _backW * 4);
            ctx11.Unmap((ID3D11Resource)staging, 0);

            // 统计：亮度分布 + 采样点颜色（区分"漫画内容"vs"全黑"vs"乱码"）
            long nonBg = 0, bright = 0, dark = 0, translucent = 0, alphaSum = 0;
            for (int i = 0; i < buf.Length; i += 4)
            {
                int b = buf[i], g = buf[i + 1], r = buf[i + 2], a = buf[i + 3];
                if (a < 250) translucent++;
                alphaSum += a;
                if (Math.Abs(b - 18) > 12 || Math.Abs(g - 13) > 12 || Math.Abs(r - 13) > 12) nonBg++;
                int avg = (b + g + r) / 3;
                if (avg > 200) bright++;
                else if (avg < 40) dark++;
            }
            long total = _backW * (long)_backH;
            double ratio = 100.0 * nonBg / total;
            string samples = "";
            foreach (var (fx, fy) in new[] { (0.125, 0.125), (0.5, 0.5), (0.875, 0.875), (0.5, 0.05), (0.05, 0.5) })
            {
                int ix = Math.Clamp((int)(fx * _backW), 0, _backW - 1), iy = Math.Clamp((int)(fy * _backH), 0, _backH - 1);
                int o = (iy * _backW + ix) * 4;
                samples += $"({buf[o + 2]},{buf[o + 1]},{buf[o]}) ";
            }

            var wb = new WriteableBitmap(_backW, _backH, 96, 96, PixelFormats.Bgra32, null);
            wb.WritePixels(new Int32Rect(0, 0, _backW, _backH), buf, _backW * 4, 0);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(wb));
            using (var fs = System.IO.File.Create(DumpPath!)) enc.Save(fs);

            Log.W($"[dump] {_backW}x{_backH} → {DumpPath} 非背景={ratio:F1}% 亮={100.0*bright/total:F1}% 暗={100.0*dark/total:F1}% " +
                  $"半透明={100.0*translucent/total:F1}% 平均A={(alphaSum/(double)total):F0} " +
                  $"采样RGB={samples}上帧绘制条带={_lastFrameDrawCalls} 缩放={_zoom:F2} 偏移={_offset:F0} hx0={_hx0:F0}");

            // 决定性探针：DXGI 桌面复制抓真实显示器内容（用户眼睛看到的）
            if (DumpDesktop) DumpScreen(DumpPath + ".screen.png");

            // 决定性探针2：从 D3D9 侧读取共享面（GetRenderTargetData = WPF 合成读取的同族路径）
            DumpD3D9View();
        }
        catch (Exception ex)
        {
            Log.W($"[dump] 失败：{ex.Message}");
        }
    }

    /// <summary>用 D3D9 的 GetRenderTargetData 读共享面——D2D(D3D11) 的写入对 D3D9 读取方是否可见。
    /// 若这里黑而后缓冲亮 → 跨设备共享失效（屏幕黑的直接根因）。</summary>
    private void DumpD3D9View()
    {
        try
        {
            using var sys = _device9!.CreateOffscreenPlainSurface((uint)_backW, (uint)_backH, D3D9.Format.A8R8G8B8, D3D9.Pool.SystemMemory);
            _device9.GetRenderTargetData(_surf9!, sys);
            var lr = sys.LockRect(D3D9.LockFlags.ReadOnly);
            int pitch = lr.Pitch;
            var buf = new byte[_backW * _backH * 4];
            for (int y = 0; y < _backH; y++)
                System.Runtime.InteropServices.Marshal.Copy(IntPtr.Add(lr.DataPointer, y * pitch), buf, y * _backW * 4, _backW * 4);
            sys.UnlockRect();

            long bright = 0, dark = 0, mid = 0, total = 0;
            for (int i = 0; i < buf.Length; i += 12)
            {
                int avg = (buf[i] + buf[i + 1] + buf[i + 2]) / 3;
                if (avg > 180) bright++; else if (avg < 40) dark++; else mid++;
                total++;
            }
            string samples = "";
            foreach (var (fx, fy) in new[] { (0.5, 0.5), (0.25, 0.25), (0.75, 0.75) })
            {
                int ix = (int)(fx * _backW), iy = (int)(fy * _backH);
                int o = (iy * _backW + ix) * 4;
                samples += $"({buf[o + 2]},{buf[o + 1]},{buf[o]}) ";
            }
            Log.W($"[d3d9view] D3D9侧读取共享面: 亮={100.0 * bright / Math.Max(1, total):F1}% 暗={100.0 * dark / Math.Max(1, total):F1}% " +
                  $"中间={100.0 * mid / Math.Max(1, total):F1}% 采样RGB={samples}");
        }
        catch (Exception ex)
        {
            Log.W($"[d3d9view] 失败：{ex.Message}");
        }
    }

    /// <summary>DXGI 桌面复制抓真实显示器帧——100% 等同用户所见（PrintWindow 走软件渲染对 D3DImage 失真，弃用）。</summary>
    private void DumpScreen(string path)
    {
        try
        {
            using var dxgiDevice = _device11!.QueryInterface<IDXGIDevice>();
            using var adapter = dxgiDevice.GetAdapter();
            adapter.EnumOutputs(0, out var output0);
            using var output = output0;
            using var output1 = output.QueryInterface<IDXGIOutput1>();
            using var dupl = output1.DuplicateOutput(_device11);

            System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
            for (int attempt = 0; attempt < 4; attempt++)
            {
                var frameInfo = default(Vortice.DXGI.OutduplFrameInfo);
                var r = dupl.AcquireNextFrame(400, out frameInfo, out var res);
                if (r.Failure || res is null)
                {
                    Log.W($"[screendump] 尝试{attempt}: {r}（无新帧，重试）");
                    continue;
                }
                using var desktopRes = res;
                using var tex = desktopRes.QueryInterface<ID3D11Texture2D>();
                var td = tex.Description;
                int w = (int)td.Width, h = (int)td.Height;
                using var staging = _device11.CreateTexture2D(new Texture2DDescription
                {
                    Width = td.Width, Height = td.Height, MipLevels = 1, ArraySize = 1,
                    Format = td.Format,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Staging,
                    BindFlags = BindFlags.None,
                    CPUAccessFlags = CpuAccessFlags.Read,
                    MiscFlags = ResourceOptionFlags.None,
                });
                _device11.ImmediateContext.CopyResource(staging, tex);
                var mapped = _device11.ImmediateContext.Map((ID3D11Resource)staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
                int pitch = (int)mapped.RowPitch;
                var buf = new byte[w * h * 4];
                for (int y = 0; y < h; y++)
                    System.Runtime.InteropServices.Marshal.Copy(IntPtr.Add(mapped.DataPointer, y * pitch), buf, y * w * 4, w * 4);
                _device11.ImmediateContext.Unmap((ID3D11Resource)staging, 0);
                dupl.ReleaseFrame();

                // 窗口区域统计（BGRA）+ 下半区红块检测（--redwin 诊断：纯 WPF 元素，不经 D3DImage）
                var wr = Win32.GetWindowRect(_hwnd);
                int wx0 = Math.Clamp(wr.Left, 0, w), wy0 = Math.Clamp(wr.Top, 0, h);
                int wx1 = Math.Clamp(wr.Right, 0, w), wy1 = Math.Clamp(wr.Bottom, 0, h);
                long bright = 0, dark = 0, mid = 0, total = 0;
                for (int y = wy0; y < wy1; y += 3)
                    for (int x = wx0; x < wx1; x += 3)
                    {
                        int o = (y * w + x) * 4;
                        int avg = (buf[o] + buf[o + 1] + buf[o + 2]) / 3;
                        if (avg > 180) bright++; else if (avg < 40) dark++; else mid++;
                        total++;
                    }
                long redCnt = 0, redTotal = 0;
                int hy0 = wy0 + (wy1 - wy0) / 2;
                for (int y = hy0; y < wy1; y += 3)
                    for (int x = wx0; x < wx1; x += 3)
                    {
                        int o = (y * w + x) * 4;
                        redTotal++;
                        if (buf[o + 2] > 150 && buf[o + 1] < 90 && buf[o] < 90) redCnt++;
                    }
                long sBright = 0, sDark = 0, sTotal = 0;
                for (int y = 0; y < h; y += 9)
                    for (int x = 0; x < w; x += 9)
                    {
                        int o = (y * w + x) * 4;
                        int avg = (buf[o] + buf[o + 1] + buf[o + 2]) / 3;
                        if (avg > 180) sBright++; else if (avg < 40) sDark++;
                        sTotal++;
                    }

                var wb = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgra32, null);
                wb.WritePixels(new Int32Rect(0, 0, w, h), buf, w * 4, 0);
                var enc = new PngBitmapEncoder();
                enc.Frames.Add(BitmapFrame.Create(wb));
                using (var fs = System.IO.File.Create(path)) enc.Save(fs);

                Log.W($"[screendump] 格式={td.Format} 屏{w}x{h} 窗口区({wx0},{wy0})~({wx1},{wy1}) " +
                      $"窗口内: 亮={100.0 * bright / Math.Max(1, total):F1}% 暗={100.0 * dark / Math.Max(1, total):F1}% 中间={100.0 * mid / Math.Max(1, total):F1}% | " +
                      $"下半区红块={100.0 * redCnt / Math.Max(1, redTotal):F1}% | " +
                      $"全屏: 亮={100.0 * sBright / Math.Max(1, sTotal):F1}% 暗={100.0 * sDark / Math.Max(1, sTotal):F1}% → {path}（{sw.ElapsedMilliseconds}ms）");
                return;
            }
            Log.W("[screendump] 4 次尝试均未取到桌面帧");
        }
        catch (Exception ex)
        {
            Log.W($"[screendump] 失败：{ex.Message}");
        }
    }

    /// <summary>用 PrintWindow(PW_RENDERFULLCONTENT) 抓 WPF 实际渲染的窗口内容——诊断"后缓冲画对了但屏幕黑"。</summary>
    private void DumpFrontBuffer(string path)
    {
        try
        {
            try { _device9!.TestCooperativeLevel(); Log.W("[frontdump] D3D9 协作级正常（设备未丢失）"); }
            catch (Exception ex) { Log.W($"[frontdump] D3D9 协作级异常（设备丢失！）：{ex.Message}"); }

            var wr = Win32.GetWindowRect(_hwnd);
            int w = Math.Max(1, wr.Right - wr.Left), h = Math.Max(1, wr.Bottom - wr.Top);
            IntPtr screen = Win32.GetDC(IntPtr.Zero);
            IntPtr memDC = Win32.CreateCompatibleDC(screen);
            IntPtr bmp = Win32.CreateCompatibleBitmap(screen, w, h);
            IntPtr old = Win32.SelectObject(memDC, bmp);
            bool ok = Win32.PrintWindow(_hwnd, memDC, 2 /*PW_RENDERFULLCONTENT*/);

            var bi = new Win32.BITMAPINFOHEADER
            {
                biSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<Win32.BITMAPINFOHEADER>(),
                biWidth = (uint)w, biHeight = (uint)(-h), biPlanes = 1, biBitCount = 32, biCompression = 0
            };
            var buf = new byte[w * h * 4];
            Win32.GetDIBits(memDC, bmp, 0, (uint)h, buf, ref bi, 0);
            Win32.SelectObject(memDC, old);
            Win32.DeleteObject(bmp);
            Win32.DeleteDC(memDC);
            Win32.ReleaseDC(IntPtr.Zero, screen);

            long bright = 0, dark = 0, mid = 0;
            for (int i = 0; i < buf.Length; i += 12)   // 采样每3像素
            {
                int avg = (buf[i] + buf[i + 1] + buf[i + 2]) / 3;
                if (avg > 180) bright++; else if (avg < 40) dark++; else mid++;
            }
            long total = buf.Length / 12;

            var wb = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgra32, null);
            wb.WritePixels(new Int32Rect(0, 0, w, h), buf, w * 4, 0);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(wb));
            using (var fs = System.IO.File.Create(path)) enc.Save(fs);

            Log.W($"[frontdump] PrintWindow ok={ok} 窗口{w}x{h} 亮={100.0 * bright / Math.Max(1, total):F1}% " +
                  $"暗={100.0 * dark / Math.Max(1, total):F1}% 中间={100.0 * mid / Math.Max(1, total):F1}% → {path}");
        }
        catch (Exception ex)
        {
            Log.W($"[frontdump] 失败：{ex.Message}");
        }
    }

    // ---------- 输入 ----------

    /// <summary>输入/状态变化后踢一脚：空闲跳绘模式下合成已停摆，需显式请求渲染。</summary>
    private void Wake() => _host.InvalidateVisual();
    public void WakePublic() => _host.InvalidateVisual();

    /// <summary>滚轮/键盘滚动：只更新目标偏移，帧循环里平滑逼近（自动跑测模式仍直设）。</summary>
    public void ScrollScreens(float screens)
    {
        if (_panelMode) return;
        if (AutoScrollScreensPerSec > 0) { Offset = _offset + screens * _visH; return; }
        _scrollTarget = Math.Clamp(_scrollTarget + screens * _visH, 0, _maxOffset);
        Wake();
    }

    /// <summary>按屏幕像素滚动（浏览器手感）：目标偏移 = 当前 + 屏幕距离/zoom。
    /// Chrome/Firefox 每格 ≈120px + ~100ms 平滑动画；连发滚轮自然累积。</summary>
    public void ScrollPx(float screenPx)
    {
        if (_panelMode) return;
        if (AutoScrollScreensPerSec > 0) { Offset = _offset + screenPx / _zoom; return; }
        _scrollTarget = Math.Clamp(_scrollTarget + screenPx / _zoom, 0, _maxOffset);
        Wake();
    }

    public void ZoomAt(float screenPx, float screenPy, float factor)
    {
        if (_panelMode) return;
        if (_readMode != 0) { SetZoomAbs(_zoom * factor); _pagePanX = 0; _pagePanY = 0; return; }
        float oldZ = _zoom;
        float z = Math.Clamp(oldZ * factor, ZoomMin, ZoomMax);   // 与数值输入/预设一致：5%~500%
        if (z == oldZ) return;
        float worldY = _offset + screenPy / oldZ;
        float worldX = _hx0 + screenPx / oldZ;
        _zoom = z;
        Offset = worldY - screenPy / z;
        // zoom>1：内容比视口宽，按锚点平移（限制在可平移范围内）；zoom<=1：对称居中，两侧同宽黑边
        _hx0 = z > 1f
            ? Math.Clamp(worldX - screenPx / z, 0, _backW - _backW / z)
            : -(_backW / z - _backW) / 2f;
        Wake();
    }

    public void PanPhysical(float dxPx, float dyPx)
    {
        if (_panelMode)
        {
            // 普通格仍按整格居中显示、不响应拖拽；只有纵向超长格允许上下拖，
            // 直接跟手移动滚动量（横向不移动，长格始终居中）。
            RefreshLongPanelState();
            if (_longPanelActive && Math.Abs(dyPx) >= 0.001f) ScrollLongPanelPx(-dyPx);
            return;
        }
        if (_readMode != 0)
        {
            // 页漫：放大后内容超出窗口时可上下左右拖动（缩放后的包围盒由绘制帧夹取）
            _pagePanX += dxPx;
            _pagePanY += dyPx;
            Wake();
            return;
        }
        _hx0 = _zoom > 1f ? Math.Clamp(_hx0 - dxPx / _zoom, 0, _backW - _backW / _zoom) : -(_backW / _zoom - _backW) / 2f;
        Offset = _offset - dyPx / _zoom;
        _scrollTarget = _offset;   // 拖拽是直接操作：目标与当前位置同步，停掉平滑动画
        Wake();
    }

    public void ResetZoom()
    {
        if (_panelMode) return;
        SetZoomAbs(1f); _hx0 = 0f; _pagePanX = 0; _pagePanY = 0; Wake();
    }

    public void JumpPage(int idx)
    {
        var p = _store.Peek(Math.Clamp(idx, 0, _store.Count - 1));
        if (p is not null) _scrollTarget = p.WorldY;   // 平滑飞过去
        Wake();
    }

    public void JumpEnd()
    {
        if (_panelMode) { JumpToPanel(_panels.Count - 1); return; }
        _scrollTarget = _maxOffset; Wake();
    }

    // ---------- 统计 ----------

    public void SampleFps(double seconds) { Fps = seconds > 0.1 ? _frames / seconds : 0; _frames = 0; }

    public string Hud()
    {
        double wsMb = Process.GetCurrentProcess().WorkingSet64 / 1048576.0;
        string first = _firstPaintMs >= 0 ? $"{_firstPaintMs:F0}ms" : "—";
        return $"FPS {Fps:F0} | 帧均 {_avgFrameMs:F1}ms | 页 {Math.Min(_curPageIdx + 1, _store.Count)}/{_store.Count}" +
               $" | GPU条带 {_stripsOnGpu} | 上传 {_gpuUploads}" +
               $"\n缩放 {_zoom:F2}x | 偏移 {_offset:F0}px | 模式 {ModeName}{(_readMode == 2 ? (_rtl ? "·右开" : "·左开") : "")} | {_pipeline?.Status}" +
               $"\n内存 {wsMb:F0}MB | 打开→首图 {first} | {_gpuName}";
    }

    public string ExitSummary()
    {
        double wsMb = Process.GetCurrentProcess().WorkingSet64 / 1048576.0;
        string zoom = _zoomSwitchCount > 0
            ? $" 缩放测试={_zoomSwitchCount}次 均值={(_zoomFrameSum / _zoomSwitchCount):F1}ms 峰值={_zoomMaxFrameMs:F1}ms"
            : "";
        return $"退出摘要 首图={(_firstPaintMs >= 0 ? _firstPaintMs.ToString("F0") + "ms" : "未出图")} " +
               $"帧均={_avgFrameMs:F1}ms 峰帧={_maxFrameMs:F1}ms GPU条带常驻={_stripsOnGpu} 上传次数={_gpuUploads} 内存={wsMb:F0}MB{zoom}";
    }

    public void Dispose()
    {
        SaveProgressNow();   // 退出前把本书进度（位置+缩放）落盘（下次打开恢复）
        CompositionTarget.Rendering -= OnRendering;
        _pipeline?.Dispose();
        _upscaleDisplayEnabled = false;
        _upscaleLookup = null;
        lock (_store.Gate)
            foreach (var p in _store.Pages) foreach (var s in p.Strips) s.Gpu?.Dispose();
        _provider?.Dispose();
        _target?.Dispose();
        _tex11?.Dispose();
        _tex9?.Dispose();
        _surf9?.Dispose();
        _device9?.Dispose();
        _d3d9?.Dispose();
        _ctx?.Dispose();
        _d2dDevice?.Dispose();
        _d2dFactory?.Dispose();
        _device11?.Dispose();
    }
}

/// <summary>D3D9Ex 包装：Direct3DCreate9Ex + 适配器定位 + CreateDeviceEx 的薄封装。</summary>
internal sealed class IDirect3D9ExWrapper : IDisposable
{
    private readonly D3D9.IDirect3D9Ex _d3d9;
    public IDirect3D9ExWrapper() => _d3d9 = Vortice.Direct3D9.D3D9.Direct3DCreate9Ex();
    public uint AdapterCount => _d3d9.AdapterCount;
    public D3D9.AdapterIdentifier GetAdapterIdentifier(uint adapter) => _d3d9.GetAdapterIdentifier(adapter);
    public D3D9.DisplayModeEx GetAdapterDisplayModeEx(uint adapter)
        => _d3d9.GetAdapterDisplayModeEx(adapter, out _);
    public D3D9.IDirect3DDevice9Ex CreateDeviceEx(uint adapter, D3D9.DeviceType type, IntPtr hwnd,
        D3D9.CreateFlags flags, D3D9.PresentParameters pp) => _d3d9.CreateDeviceEx(adapter, type, hwnd, flags, pp);
    public void Dispose() => _d3d9.Dispose();
}

/// <summary>Win32 P/Invoke 小工具（诊断用）。</summary>
internal static class Win32
{
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    public static (int Left, int Top, int Right, int Bottom) GetWindowRect(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return (0, 0, 0, 0);
        GetWindowRect(hwnd, out var r);
        return (r.Left, r.Top, r.Right, r.Bottom);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    public static extern IntPtr GetDC(IntPtr hwnd);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    public static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);
    [System.Runtime.InteropServices.DllImport("gdi32.dll")]
    public static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [System.Runtime.InteropServices.DllImport("gdi32.dll")]
    public static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int w, int h);
    [System.Runtime.InteropServices.DllImport("gdi32.dll")]
    public static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
    [System.Runtime.InteropServices.DllImport("gdi32.dll")]
    public static extern bool DeleteObject(IntPtr obj);
    [System.Runtime.InteropServices.DllImport("gdi32.dll")]
    public static extern bool DeleteDC(IntPtr hdc);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    public static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    public struct BITMAPINFOHEADER
    {
        public uint biSize, biWidth, biHeight, biPlanes, biBitCount, biCompression;
        public int biSizeImage;
        public uint biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant;
    }

    [System.Runtime.InteropServices.DllImport("gdi32.dll")]
    public static extern int GetDIBits(IntPtr hdc, IntPtr bmp, uint start, uint lines, byte[]? bits, ref BITMAPINFOHEADER bi, uint usage);
}
