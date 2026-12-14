using System.IO;
using System.IO.Compression;
using System.Xml.Linq;
using SharpCompress.Archives;
using SharpCompress.Common;
using SharpCompress.Readers;

namespace ToonReader;

/// <summary>页面来源抽象（阶段 1：文件夹 / zip·cbz / rar·cbr / 7z·cb7 / tar·cbt / epub）。
/// 红线：只读、随机 entry 访问、绝不解压到磁盘。</summary>
public interface IPageProvider : IDisposable
{
    string SourcePath { get; }
    IReadOnlyList<string> Pages { get; }
    /// <summary>打开某页的图片流（可寻址内存流，调用方负责释放）。仅在后台解码线程调用。</summary>
    Stream OpenPage(int index);
    /// <summary>元数据（ebook 的 dc:title 等；没有则为 null）。</summary>
    string? Title => null;
}

public static class ImageFile
{
    private static readonly HashSet<string> Exts = new(StringComparer.OrdinalIgnoreCase)
        { ".jpg", ".jpeg", ".jfif", ".png", ".gif", ".bmp", ".webp" };

    public static bool IsImageName(string name) =>
        Exts.Contains(Path.GetExtension(name));
}

/// <summary>按扩展名分发到具体 provider（阶段 1 唯一入口）。</summary>
public static class PageSourceFactory
{
    private static readonly HashSet<string> ZipLike = new(StringComparer.OrdinalIgnoreCase) { ".zip", ".cbz" };
    private static readonly HashSet<string> SharpCompressLike = new(StringComparer.OrdinalIgnoreCase)
        { ".rar", ".cbr", ".7z", ".cb7", ".tar", ".cbt" };

    /// <summary>打开"一本书"：目录下若有多章（多个含图文件夹/压缩包）则合订成连续长卷。</summary>
    public static IPageProvider Open(string path)
    {
        if (Directory.Exists(path))
        {
            // 目录本身直接含图片 = 单卷（阶段 0 行为）；否则当作多章合订
            if (HasImagesDirectly(path)) return new FolderPageProvider(path);
            return new BookProvider(path);
        }
        return OpenSingle(path);
    }

    /// <summary>打开"一章"（一个文件夹 / 一个压缩包），不做多章发现。</summary>
    public static IPageProvider OpenSingle(string path)
    {
        if (Directory.Exists(path)) return new FolderPageProvider(path);
        if (!File.Exists(path)) throw new FileNotFoundException("路径不存在", path);
        var ext = Path.GetExtension(path);
        if (ext.Equals(".epub", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".kepub.epub", StringComparison.OrdinalIgnoreCase))
            return new EpubPageProvider(path);
        if (ZipLike.Contains(ext)) return new ZipPageProvider(path);
        if (SharpCompressLike.Contains(ext)) return new ArchivePageProvider(path);
        // 未知后缀：先试 zip（很多漫画资源后缀写错），失败再试 SharpCompress
        try { return new ZipPageProvider(path); }
        catch { return new ArchivePageProvider(path); }
    }

    private static bool HasImagesDirectly(string dir)
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(dir))
                if (ImageFile.IsImageName(f)) return true;
        }
        catch { }
        return false;
    }
}

/// <summary>zip/cbz：ZipArchive 只读随机访问（零解压落盘）。</summary>
public sealed class ZipPageProvider : IPageProvider
{
    private readonly ZipArchive _archive;
    private readonly List<ZipArchiveEntry> _entries;

    public string SourcePath { get; }
    public IReadOnlyList<string> Pages { get; }

    public ZipPageProvider(string path)
    {
        SourcePath = path;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        _archive = ZipFile.OpenRead(path);
        _entries = _archive.PickImageEntries();
        Pages = _entries.Select(e => e.FullName).ToList();
        Log.W($"ZipProvider 打开 {Path.GetFileName(path)} entry总数={_archive.Entries.Count} 图片页数={_entries.Count} 耗时={sw.ElapsedMilliseconds}ms");
    }

    /// <summary>zip entry 的解压流不可寻址（WIC 需要 seek），拷入内存流。</summary>
    public Stream OpenPage(int index)
    {
        using var raw = _entries[index].Open();
        var ms = new MemoryStream((int)_entries[index].Length);
        raw.CopyTo(ms);
        ms.Position = 0;
        return ms;
    }

    public void Dispose() => _archive.Dispose();
}

internal static class ZipPickExtensions
{
    internal static List<ZipArchiveEntry> PickImageEntries(this ZipArchive archive)
    {
        return archive.Entries
            .Where(e => e.Length > 0 && ImageFile.IsImageName(e.FullName))
            .OrderBy(e => e.FullName, NaturalOrderComparer.Instance)
            .ToList();
    }
}

/// <summary>rar/cbr、7z/cb7、tar/cbt：SharpCompress 统一处理，entry 顺序自然排序。</summary>
public sealed class ArchivePageProvider : IPageProvider
{
    private readonly IArchive _archive;
    private readonly List<IArchiveEntry> _entries;

    public string SourcePath { get; }
    public IReadOnlyList<string> Pages { get; }

    public ArchivePageProvider(string path)
    {
        SourcePath = path;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        _archive = ArchiveFactory.OpenArchive(path, SharpCompress.Readers.ReaderOptions.ForFilePath);
        var all = _archive.Entries.ToList();      // 只枚举一次（7z/rar 的 Entries 枚举代价不低）
        _entries = all
            .Where(e => !e.IsDirectory && e.Key is not null && ImageFile.IsImageName(e.Key))
            .OrderBy(e => e.Key!, NaturalOrderComparer.Instance)
            .ToList();
        Pages = _entries.Select(e => e.Key!).ToList();
        if (_entries.Count == 0)
        {
            _archive.Dispose();
            throw new InvalidDataException($"压缩包内没有图片（{Path.GetFileName(path)}）");
        }
        Log.W($"ArchiveProvider 打开 {Path.GetFileName(path)} 类型={_archive.Type} entry总数={all.Count} 图片页数={_entries.Count} 耗时={sw.ElapsedMilliseconds}ms");
    }

    /// <summary>压缩流不可寻址 → 拷入内存流（与 zip 同策略；单页几十 KB~几 MB）。</summary>
    public Stream OpenPage(int index)
    {
        using var raw = _entries[index].OpenEntryStream();
        var ms = new MemoryStream();
        raw.CopyTo(ms);
        ms.Position = 0;
        return ms;
    }

    public void Dispose() => _archive.Dispose();
}

/// <summary>epub（含 kepub）：本来就是 zip，走 OPF 清单得出**有序图片清单**，之后与 cbz 同路径。
/// 不渲染 html，只从 spine 的 xhtml 里提取 &lt;img src&gt;。</summary>
public sealed class EpubPageProvider : IPageProvider
{
    private readonly ZipArchive _archive;
    private readonly List<ZipArchiveEntry> _entries;

    public string SourcePath { get; }
    public IReadOnlyList<string> Pages { get; }
    public string? Title { get; }

    public EpubPageProvider(string path)
    {
        SourcePath = path;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        _archive = ZipFile.OpenRead(path);
        var byName = _archive.Entries.ToDictionary(e => e.FullName, StringComparer.OrdinalIgnoreCase);

        // 1. container.xml → OPF 路径
        string? opfPath = null;
        if (byName.TryGetValue("META-INF/container.xml", out var container))
        {
            var doc = XDocument.Load(container.Open());
            opfPath = doc.Descendants()
                .FirstOrDefault(e => e.Name.LocalName == "rootfile")?
                .Attribute("full-path")?.Value;
        }
        if (opfPath is null || !byName.ContainsKey(opfPath))
        {
            Log.W($"EpubProvider {Path.GetFileName(path)} 未找到 OPF（container.xml 缺失/异常）→ 回退图片自然排序");
            _entries = _archive.PickImageEntries();
            Pages = _entries.Select(e => e.FullName).ToList();
            return;
        }

        var opfDir = Path.GetDirectoryName(opfPath)?.Replace('\\', '/') ?? "";
        var opf = XDocument.Load(byName[opfPath].Open());

        // 2. dc:title
        Title = opf.Descendants().FirstOrDefault(e => e.Name.LocalName == "title")?.Value?.Trim();

        // 3. manifest: id → href（href 相对 OPF 目录）
        var manifest = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in opf.Descendants().Where(e => e.Name.LocalName == "item"))
        {
            var id = item.Attribute("id")?.Value;
            var href = item.Attribute("href")?.Value;
            if (id is null || href is null) continue;
            manifest[id] = NormalizeZipPath(opfDir, href);
        }

        // 4. spine: 阅读顺序；每项 xhtml → 提取 <img src>
        var ordered = new List<ZipArchiveEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int spineCount = 0, noImgCount = 0;
        foreach (var itemref in opf.Descendants().Where(e => e.Name.LocalName == "itemref"))
        {
            var idref = itemref.Attribute("idref")?.Value;
            if (idref is null || !manifest.TryGetValue(idref, out var href)) continue;
            spineCount++;
            if (!byName.TryGetValue(href, out var xhtml)) continue;
            var dir = Path.GetDirectoryName(href)?.Replace('\\', '/') ?? "";
            var imgs = ExtractImgSources(xhtml);
            if (imgs.Count == 0) { noImgCount++; continue; }
            foreach (var img in imgs)
            {
                var imgPath = NormalizeZipPath(dir, img);
                if (byName.TryGetValue(imgPath, out var imgEntry) && ImageFile.IsImageName(imgPath) && seen.Add(imgPath))
                    ordered.Add(imgEntry);
            }
        }

        if (ordered.Count > 0)
        {
            _entries = ordered;
            Pages = ordered.Select(e => e.FullName).ToList();
            Log.W($"EpubProvider 打开 {Path.GetFileName(path)} 书名=“{Title}” spine={spineCount} 无图页={noImgCount} 图片页数={_entries.Count} 耗时={sw.ElapsedMilliseconds}ms");
            return;
        }

        // 5. 退化：spine 里没有图（文字型 epub 或结构异常）→ 直接按自然序取全部图片
        _entries = _archive.PickImageEntries();
        Pages = _entries.Select(e => e.FullName).ToList();
        if (noImgCount > 0 && spineCount > 0 && _entries.Count == 0)
            throw new InvalidDataException("此 epub 不是漫画格式（页面内没有图片）");
        Log.W($"EpubProvider {Path.GetFileName(path)} spine 无图（spine={spineCount}）→ 回退图片自然排序 页数={_entries.Count}");
    }

    /// <summary>从 xhtml 里提取 &lt;img src&gt;（漫画 epub 是固定模板，正则足够可靠）。</summary>
    private static List<string> ExtractImgSources(ZipArchiveEntry entry)
    {
        using var sr = new StreamReader(entry.Open(), System.Text.Encoding.UTF8);
        var html = sr.ReadToEnd();
        var list = new List<string>();
        foreach (System.Text.RegularExpressions.Match m in
                 System.Text.RegularExpressions.Regex.Matches(html, "<img[^>]+src\\s*=\\s*[\"']([^\"']+)[\"']",
                     System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            list.Add(m.Groups[1].Value);
        // 也兼容 SVG 包图（Kobo kepub 常见）
        foreach (System.Text.RegularExpressions.Match m in
                 System.Text.RegularExpressions.Regex.Matches(html, "<image[^>]+(?:xlink:)?href\\s*=\\s*[\"']([^\"']+)[\"']",
                     System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            list.Add(m.Groups[1].Value);
        return list;
    }

    /// <summary>把相对路径拼成 zip 内绝对路径并消解 ../ ./。</summary>
    private static string NormalizeZipPath(string baseDir, string rel)
    {
        rel = Uri.UnescapeDataString(rel.Split('#')[0]);
        if (rel.StartsWith('/')) return rel.TrimStart('/');
        var parts = new List<string>();
        if (!string.IsNullOrEmpty(baseDir)) parts.AddRange(baseDir.Split('/'));
        foreach (var seg in rel.Replace('\\', '/').Split('/'))
        {
            if (seg.Length == 0 || seg == ".") continue;
            if (seg == "..") { if (parts.Count > 0) parts.RemoveAt(parts.Count - 1); continue; }
            parts.Add(seg);
        }
        return string.Join('/', parts);
    }

    public Stream OpenPage(int index)
    {
        using var raw = _entries[index].Open();
        var ms = new MemoryStream((int)_entries[index].Length);
        raw.CopyTo(ms);
        ms.Position = 0;
        return ms;
    }

    public void Dispose() => _archive.Dispose();
}

/// <summary>文件夹来源（如8K 大图样本：一卷一个文件夹）。</summary>
public sealed class FolderPageProvider : IPageProvider
{
    private readonly string[] _files;

    public string SourcePath { get; }
    public IReadOnlyList<string> Pages { get; }

    public FolderPageProvider(string dir)
    {
        SourcePath = dir;
        _files = Directory.EnumerateFiles(dir, "*.*", SearchOption.AllDirectories)
            .Where(f => ImageFile.IsImageName(f))
            .OrderBy(f => f, NaturalOrderComparer.Instance)
            .ToArray();
        Pages = _files.Select(f => Path.GetFileName(f)).ToList();
        Log.W($"FolderProvider 打开 {dir} 图片页数={_files.Length}");
    }

    public Stream OpenPage(int index)
    {
        var bytes = File.ReadAllBytes(_files[index]);
        return new MemoryStream(bytes);
    }

    public void Dispose() { }
}

/// <summary>自然排序（数字按数值比较：第2话 &lt; 第10话）。</summary>
public sealed class NaturalOrderComparer : IComparer<string>
{
    public static readonly NaturalOrderComparer Instance = new();

    public int Compare(string? x, string? y)
    {
        if (ReferenceEquals(x, y)) return 0;
        if (x is null) return -1;
        if (y is null) return 1;
        int i = 0, j = 0;
        while (i < x.Length && j < y.Length)
        {
            char cx = x[i], cy = y[j];
            if (char.IsDigit(cx) && char.IsDigit(cy))
            {
                int si = i, sj = j;
                while (i < x.Length && char.IsDigit(x[i])) i++;
                while (j < y.Length && char.IsDigit(y[j])) j++;
                string nx = x[si..i], ny = y[sj..j];
                if (nx.Length != ny.Length)
                    return nx.Length - ny.Length == 0 ? 0 : (nx.Length < ny.Length ? -1 : 1);
                int c = string.CompareOrdinal(nx, ny);
                if (c != 0) return c;
            }
            else
            {
                int c = char.ToLowerInvariant(cx).CompareTo(char.ToLowerInvariant(cy));
                if (c != 0) return c;
                i++; j++;
            }
        }
        return (x.Length - i).CompareTo(y.Length - j);
    }
}
