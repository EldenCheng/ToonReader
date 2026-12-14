using System.IO;
using System.Text.Json;

namespace ToonReader;

/// <summary>用户偏好（阶段 1：每书缩放 / 上次打开目录 / 全局阅读设置）。
/// 存 exe 旁 settings.json（人可读、便携）；阅读进度走 SQLite（LibraryDb）。</summary>
public static class BookPrefs
{
    private sealed class Model
    {
        public Dictionary<string, float> Zoom { get; set; } = new();
        public string? LastOpenDir { get; set; }
        // 全局阅读设置（阶段 1）
        public int WheelPx { get; set; } = 120;      // 滚轮每格像素（浏览器手感）
        public int ReadMode { get; set; }            // 0=条漫连续 1=页漫单页 2=页漫双页
        public bool Rtl { get; set; }                // 双页右开（日漫）
        public bool ModeUserSet { get; set; }        // 用户是否手动选过模式（选过就不再自动建议）
    }

    private const string FilePathName = "settings.json";
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
    private static Model _m = new();
    private static bool _loaded;

    private static string FilePath => Path.Combine(AppPaths.DataDir, FilePathName);

    private static void EnsureLoaded()
    {
        if (_loaded) return;
        _loaded = true;
        try
        {
            if (File.Exists(FilePath))
            {
                var text = File.ReadAllText(FilePath);
                // 显式区分新旧格式：旧格式是纯 路径→缩放 字典，反序列化成 Model 不报错（未知属性被忽略），
                // 会静默丢掉全部旧数据——必须看根对象是否含新字段名
                using var doc = JsonDocument.Parse(text);
                bool isNew = doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.EnumerateObject().Any(p => p.Name is "Zoom" or "LastOpenDir" or "WheelPx" or "ReadMode");
                if (isNew)
                    _m = JsonSerializer.Deserialize<Model>(text) ?? new Model();
                else
                {
                    var old = JsonSerializer.Deserialize<Dictionary<string, float>>(text);
                    _m = new Model { Zoom = old ?? new Dictionary<string, float>() };
                }
            }
        }
        catch (Exception ex) { Log.W($"settings.json 读取失败：{ex.Message}"); }
    }

    /// <summary>缩放记忆的键 = **"一本书"而不是"一个文件"**：目录就是它自己，文件取其所在目录。
    /// 这样同一部漫画的 第1话/第2话/第3话 共享同一个缩放（用户反馈：每换一章就要重调一次）。</summary>
    public static string ZoomKeyFor(string sourcePath)
    {
        try
        {
            if (Directory.Exists(sourcePath)) return Path.TrimEndingDirectorySeparator(Path.GetFullPath(sourcePath));
            var dir = Path.GetDirectoryName(Path.GetFullPath(sourcePath));
            return string.IsNullOrEmpty(dir) ? sourcePath : dir;
        }
        catch { return sourcePath; }
    }

    public static float? GetZoom(string bookKey)
    {
        EnsureLoaded();
        if (_m.Zoom.TryGetValue(bookKey, out var z) && z is > ReaderCanvas.ZoomMin * 0.9f and < ReaderCanvas.ZoomMax * 1.05f) return z;

        // 迁移：旧版是按"章节文件"存的，现在按"书目录"存 → 找同目录下的非 1.0 记录并接管。
        // 同一部漫画不同话可能存了不同值（用户各调各的），此时取第一条并留日志，不做平均。
        string? found = null;
        int conflicts = 0;
        foreach (var kv in _m.Zoom)
        {
            if (Math.Abs(kv.Value - 1f) < 0.002f) continue;
            string? dir;
            try { dir = Path.GetDirectoryName(Path.GetFullPath(kv.Key)); } catch { continue; }
            if (!string.Equals(dir, bookKey, StringComparison.OrdinalIgnoreCase)) continue;
            if (found is null) found = kv.Key;
            else if (Math.Abs(_m.Zoom[found] - kv.Value) > 0.002f) conflicts++;
        }
        if (found is not null)
        {
            _m.Zoom[bookKey] = _m.Zoom[found];
            Save();
            Log.W($"缩放记忆迁移到整本书：{Path.GetFileName(found)} → {bookKey}（{_m.Zoom[bookKey]:F2}x）" +
                  (conflicts > 0 ? $"，另有 {conflicts} 条同书不同值未采用" : ""));
            return _m.Zoom[bookKey];
        }
        return null;
    }

    public static void SetZoom(string bookKey, float zoom)
    {
        EnsureLoaded();
        if (_m.Zoom.TryGetValue(bookKey, out var old) && Math.Abs(old - zoom) < 0.001f) return;   // 值没变就不写盘
        _m.Zoom[bookKey] = zoom;
        Save();
    }

    /// <summary>上次打开的目录（文件对话框起始位置，免得每次一层层点下去）。</summary>
    public static string? GetLastOpenDir()
    {
        EnsureLoaded();
        var d = _m.LastOpenDir;
        return !string.IsNullOrEmpty(d) && Directory.Exists(d) ? d : null;
    }

    public static void SetLastOpenDir(string? dir)
    {
        if (string.IsNullOrEmpty(dir)) return;
        EnsureLoaded();
        if (_m.LastOpenDir == dir) return;
        _m.LastOpenDir = dir;
        Save();
    }

    // ---------- 全局阅读设置 ----------

    /// <summary>滚轮每格像素（设置面板可调：120=浏览器手感 / 240 / 480）。</summary>
    public static int WheelPx { get { EnsureLoaded(); return _m.WheelPx > 0 ? Math.Clamp(_m.WheelPx, 40, 800) : 120; } }
    public static int ReadMode { get { EnsureLoaded(); return Math.Clamp(_m.ReadMode, 0, 2); } }
    public static bool Rtl { get { EnsureLoaded(); return _m.Rtl; } }

    public static void SetWheelPx(int px) { EnsureLoaded(); _m.WheelPx = Math.Clamp(px, 40, 800); Save(); }
    public static void SetReadMode(int mode) { EnsureLoaded(); _m.ReadMode = Math.Clamp(mode, 0, 2); _m.ModeUserSet = true; Save(); }
    public static void SetRtl(bool rtl) { EnsureLoaded(); _m.Rtl = rtl; _m.ModeUserSet = true; Save(); }
    /// <summary>用户是否手动选过阅读模式（没选过 → 允许按抽样结果自动建议）。</summary>
    public static bool ModeUserSet { get { EnsureLoaded(); return _m.ModeUserSet; } }

    private static void Save()
    {
        try { File.WriteAllText(FilePath, JsonSerializer.Serialize(_m, JsonOpts)); }
        catch (Exception ex) { Log.W($"settings.json 写入失败：{ex.Message}"); }
    }
}

