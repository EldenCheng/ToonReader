using System.IO;
using System.Windows;

namespace ToonReader;

/// <summary>阶段 0 技术验证原型：最小 D2D 画布。
/// 用法：ToonReader [路径] [--autoclose=秒] [--autoscroll[=屏/秒]] [--log=文件] [--width=px] [--height=px]</summary>
public static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        var opts = RunOptions.Parse(args);
        Log.Init(opts.LogPath);
        Log.W($"启动 参数=[{string.Join(" ", args)}]");
        try
        {
            var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
            var win = new MainWindow(opts);
            app.Run(win);
            Log.W("正常退出");
            return 0;
        }
        catch (Exception ex)
        {
            Log.W($"FATAL {ex}");
            return 1;
        }
    }
}

public sealed class RunOptions
{
    public string? Path { get; private set; }
    public int AutoCloseSec { get; private set; }
    public float AutoScrollScreensPerSec { get; private set; }
    public bool ZoomTest { get; private set; }
    public double DumpAtSec { get; private set; } = -1;
    public string? DumpPath { get; private set; }
    public bool Windowed { get; private set; }
    public bool RedWin { get; private set; }
    /// <summary>诊断 A/B：D2D 只做纯色 Clear，跳过 DrawBitmap（区分桥接坏 vs 绘制坏）。</summary>
    public bool ProbeMagenta { get; private set; }
    /// <summary>诊断：启动即显示左上角调试信息（默认关闭，避免遮挡画面）。</summary>
    public bool Hud { get; private set; }
    /// <summary>诊断：打开后立即设成该缩放（&gt;0 生效），用于自动化验证缩放记忆。</summary>
    public float Zoom { get; private set; } = -1;
    /// <summary>诊断：窗口置顶（自动跑测时防止抓到其它窗口）。</summary>
    public bool TopMost { get; private set; }
    /// <summary>诊断：把 WPF 界面自身渲染成 PNG（含菜单/浮条，不含 D3DImage 画面）。</summary>
    public double UiSnapshotSec { get; private set; } = -1;
    public string? UiSnapshotPath { get; private set; }
    /// <summary>快照前先把界面切到某个状态：chrome / zoom / settings / help / none。</summary>
    public string UiState { get; private set; } = "chrome";
    public int ResizeWidth { get; private set; } = -1;
    public int ResizeHeight { get; private set; } = -1;
    public double ResizeAtSec { get; private set; } = -1;
    public string LogPath { get; private set; } = "phase0.log";
    public double Width { get; private set; } = 1600;
    public double Height { get; private set; } = 920;
    /// <summary>启动即切换阅读模式（诊断用：0=条漫 1=单页 2=双页）。</summary>
    public int StartMode { get; private set; } = -1;
    /// <summary>启动即翻到指定页（0 基，诊断用）。</summary>
    public int StartPage { get; private set; } = -1;
    /// <summary>诊断：启动即打开书库里的一本书（0 = 不打开）。</summary>
    public long OpenBookId { get; private set; }
    /// <summary>诊断：与 OpenBookId 联用，打开后跳到该真实章节的章首（0 = 按上次进度）。</summary>
    public long OpenChapterId { get; private set; }
    /// <summary>诊断：无路径启动时直接进入指定书的详情页（0 = 书库首页）。</summary>
    public long StartDetailBookId { get; private set; }

    public static RunOptions Parse(string[] args)
    {
        var o = new RunOptions();
        foreach (var raw in args)
        {
            var a = raw.Trim();
            if (a.Length == 0) continue;
            if (a.StartsWith("--"))
            {
                var body = a[2..];
                var eq = body.IndexOf('=');
                var key = eq < 0 ? body : body[..eq];
                var val = eq < 0 ? "" : body[(eq + 1)..];
                switch (key)
                {
                    case "autoclose": o.AutoCloseSec = int.TryParse(val, out var n) ? n : 0; break;
                    case "autoscroll": o.AutoScrollScreensPerSec = val.Length == 0 ? 1.0f : float.TryParse(val, out var s) ? s : 1.0f; break;
                    case "dump":
                        {
                            var sep = val.IndexOf(':');
                            if (sep > 0 && double.TryParse(val[..sep], out var at) && val.Length > sep + 1)
                            {
                                o.DumpAtSec = at;
                                o.DumpPath = val[(sep + 1)..];
                            }
                            break;
                        }
                    case "autozoom": o.ZoomTest = val.Length == 0 || val == "1" || val == "true"; break;
                    case "windowed": o.Windowed = val.Length == 0 || val == "1" || val == "true"; break;
                    case "redwin": o.RedWin = val.Length == 0 || val == "1" || val == "true"; break;
                    case "probe": o.ProbeMagenta = val == "magenta"; break;
                    case "topmost": o.TopMost = val.Length == 0 || val == "1" || val == "true"; break;
                    case "hud": o.Hud = val.Length == 0 || val == "1" || val == "true"; break;
                    case "zoom": o.Zoom = float.TryParse(val, out var zz) ? Math.Clamp(zz, ReaderCanvas.ZoomMin, ReaderCanvas.ZoomMax) : -1; break;
                    case "uistate": if (val.Length > 0) o.UiState = val; break;
                    case "openbook":
                        {
                            var sep = val.IndexOf(':');
                            if (sep > 0 && long.TryParse(val[..sep], out var bookId) && bookId > 0)
                            {
                                o.OpenBookId = bookId;
                                if (long.TryParse(val[(sep + 1)..], out var chapterId) && chapterId > 0)
                                    o.OpenChapterId = chapterId;
                            }
                            else if (long.TryParse(val, out bookId) && bookId > 0) o.OpenBookId = bookId;
                            break;
                        }
                    case "startdetail":
                        if (long.TryParse(val, out var detailId) && detailId > 0) o.StartDetailBookId = detailId;
                        break;
                    case "uisnapshot":
                        {
                            var sep = val.IndexOf(':');
                            if (sep > 0 && double.TryParse(val[..sep], out var at) && val.Length > sep + 1)
                            {
                                o.UiSnapshotSec = at;
                                o.UiSnapshotPath = val[(sep + 1)..];
                            }
                            break;
                        }
                    case "resize":
                        {
                            // 格式: W:H@秒 —— 在指定时刻程序化改变窗口大小（模拟用户手动调整/最大化）
                            var m = System.Text.RegularExpressions.Regex.Match(val, @"^(\d+):(\d+)@(\d+(?:\.\d+)?)$");
                            if (m.Success)
                            {
                                o.ResizeWidth = int.Parse(m.Groups[1].Value);
                                o.ResizeHeight = int.Parse(m.Groups[2].Value);
                                o.ResizeAtSec = double.Parse(m.Groups[3].Value);
                            }
                            break;
                        }
                    case "log": if (val.Length > 0) o.LogPath = val; break;
                    case "mode": o.StartMode = int.TryParse(val, out var md) ? Math.Clamp(md, 0, 2) : -1; break;
                    case "page": o.StartPage = int.TryParse(val, out var pg) ? Math.Max(0, pg) : 0; break;
                    case "width": o.Width = double.TryParse(val, out var w) ? w : o.Width; break;
                    case "height": o.Height = double.TryParse(val, out var h) ? h : o.Height; break;
                }
            }
            else if (System.IO.File.Exists(a) || System.IO.Directory.Exists(a))
            {
                o.Path = a;
            }
        }
        return o;
    }
}

public static class ModeGuesser
{
    /// <summary>抽样页的高宽比判断形态：条漫（h/w ≥ 2.5）建议连续模式，否则建议页漫。
    /// 设计原则（系统设计.md 5.2）：**只做建议**，用户改了就记住，不再自动动。抽样用
    /// WIC 的 DelayCreation 只读文件头，不做整页解码，成本 ~1ms/页。</summary>
    public static int Guess(IPageProvider provider, int samples = 8)
    {
        int n = provider.Pages.Count;
        if (n == 0) return 0;
        int take = Math.Min(samples, n);
        // 直接收集每页"高/宽"再取**中位数**。
        // 旧实现先平均"宽/高"再取倒数（等于调和平均）：条漫里偶发一张横幅页
        // （实测 720x107，宽/高=6.7）就会把均值从 0.24 拉到 1.05，整部条漫被判成页漫。
        // 中位数对个别短页/横幅页不敏感，抽到 8 页足够稳。
        var hws = new List<double>(take);
        for (int i = 0; i < take; i++)
        {
            int idx = take == n ? i : (int)((i + 0.5) * n / take);   // 均匀抽样，避开首尾扉页
            try
            {
                using var s = provider.OpenPage(Math.Clamp(idx, 0, n - 1));
                var fr = System.Windows.Media.Imaging.BitmapFrame.Create(s,
                    System.Windows.Media.Imaging.BitmapCreateOptions.DelayCreation,
                    System.Windows.Media.Imaging.BitmapCacheOption.None);
                if (fr.PixelWidth > 0 && fr.PixelHeight > 0)
                    hws.Add(fr.PixelHeight / (double)fr.PixelWidth);
            }
            catch { }
        }
        if (hws.Count == 0) return 0;
        hws.Sort();
        int m = hws.Count / 2;
        double hw = hws.Count % 2 == 1 ? hws[m] : (hws[m - 1] + hws[m]) / 2;
        int mode = hw >= 2.5 ? 0 : 1;
        Log.W($"模式识别 抽样={hws.Count}页 中位高宽比={hw:F2}（范围 {hws[0]:F2}~{hws[^1]:F2}）→ 建议{(mode == 0 ? "条漫连续" : "页漫")}");
        return mode;
    }
}

public static class Log
{
    private static readonly object Gate = new();
    private static StreamWriter? _w;

    public static void Init(string path)
    {
        try
        {
            var dir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(dir)) System.IO.Directory.CreateDirectory(dir);
            lock (Gate) { _w = new StreamWriter(path, append: true) { AutoFlush = true }; }
            W($"=== 会话开始 {DateTime.Now:yyyy-MM-dd HH:mm:ss} ===");
        }
        catch { /* 日志失败不阻塞应用 */ }
    }

    public static void W(string msg)
    {
        lock (Gate) { _w?.WriteLine($"{DateTime.Now:HH:mm:ss.fff} {msg}"); }
    }
}
