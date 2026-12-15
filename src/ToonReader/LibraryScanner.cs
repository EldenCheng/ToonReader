using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Media.Imaging;

namespace ToonReader;

/// <summary>书库扫描：递归收集"章"（含图片的文件夹 / 压缩包 / epub）、章号解析、文件指纹与封面。
/// 只读源目录，不改文件；耗时工作全在后台线程调用。</summary>
public static class LibraryScanner
{
    private static readonly HashSet<string> ArchiveExts = new(StringComparer.OrdinalIgnoreCase)
        { ".cbz", ".zip", ".epub", ".rar", ".cbr", ".7z", ".cb7", ".tar", ".cbt" };

    private sealed record Discovered(string Path, bool IsDirectory, string RelativePath);

    public static bool IsArchiveFile(string path) => ArchiveExts.Contains(Path.GetExtension(path));

    /// <summary>Tachiyomi 等下载器留下的临时目录/文件（*_tmp、*.tmp）。扫描时默认跳过。</summary>
    public static bool IsTmpName(string name) =>
        name.Contains("_tmp", StringComparison.OrdinalIgnoreCase) ||
        Path.GetFileNameWithoutExtension(name).EndsWith("_tmp", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase);

    public static string InLibraryFolderTitle(string folderPath)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folderPath));
        var name = Path.GetFileName(full);
        return string.IsNullOrWhiteSpace(name) ? full : name;
    }

    public static string BaseName(string path, bool isDirectory) =>
        isDirectory
            ? Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)))
            : Path.GetFileNameWithoutExtension(path);

    /// <summary>扫描一个手工添加的文件夹。known 用来增量跳过指纹未变的章（省掉重新打开压缩包/数图）。</summary>
    public static List<ScannedChapter> ScanFolder(
        string root,
        IReadOnlyDictionary<string, ScannedChapter>? known = null,
        CancellationToken ct = default,
        int maxDegree = 4)
    {
        string rootFull = Path.GetFullPath(root);
        if (!Directory.Exists(rootFull)) throw new DirectoryNotFoundException(rootFull);
        var found = new List<Discovered>();
        WalkFolder(rootFull, "", found, ct);
        if (found.Count == 0)
            throw new InvalidDataException("这个文件夹里没有找到可读取的漫画章节（图片文件夹或压缩包/epub）");

        var parsed = found.Select(f =>
        {
            var name = BaseName(f.Path, f.IsDirectory);
            var p = NameParser.Parse(name);
            return (Found: f, Name: name, Parsed: p);
        }).ToList();
        parsed.Sort(CompareParsed);
        return BuildChapters(parsed.Select(x => x.Found).ToList(), known, ct, maxDegree);
    }

    /// <summary>有目录书：手工多选的压缩包/epub，拼成同一本书的章。</summary>
    public static List<ScannedChapter> ScanArchiveFiles(
        IReadOnlyList<string> files,
        IReadOnlyDictionary<string, ScannedChapter>? known = null,
        CancellationToken ct = default,
        int maxDegree = 4)
    {
        var unique = files
            .Where(f => !string.IsNullOrWhiteSpace(f))
            .Select(f => Path.GetFullPath(f))
            .Where(File.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (unique.Count == 0) throw new FileNotFoundException("选中的压缩包都不存在");
        foreach (var f in unique)
        {
            if (!IsArchiveFile(f))
                throw new InvalidDataException($"不是支持的书包格式：{Path.GetFileName(f)}");
        }

        var found = unique.Select(f => new Discovered(f, false, Path.GetFileName(f))).ToList();
        var parsed = found.Select(f =>
        {
            var name = BaseName(f.Path, false);
            return (Found: f, Name: name, Parsed: NameParser.Parse(name));
        }).ToList();
        parsed.Sort(CompareParsed);
        return BuildChapters(parsed.Select(x => x.Found).ToList(), known, ct, maxDegree);
    }

    private static int CompareParsed((Discovered Found, string Name, NameParser.ParsedChapterName Parsed) a,
        (Discovered Found, string Name, NameParser.ParsedChapterName Parsed) b)
    {
        int byKind = (a.Parsed.Number.HasValue ? 0 : 1).CompareTo(b.Parsed.Number.HasValue ? 0 : 1);
        if (byKind != 0) return byKind;
        if (a.Parsed.Number is { } an && b.Parsed.Number is { } bn)
        {
            int byNumber = an.CompareTo(bn);
            if (byNumber != 0) return byNumber;
        }
        return NaturalOrderComparer.Instance.Compare(a.Found.RelativePath, b.Found.RelativePath);
    }

    private static void WalkFolder(string root, string rel, List<Discovered> found, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string dir = rel.Length == 0 ? root : Path.Combine(root, rel);
        string[] files;
        string[] dirs;
        try
        {
            files = Directory.GetFiles(dir);
            dirs = Directory.GetDirectories(dir);
        }
        catch (Exception ex)
        {
            Log.W($"书库扫描跳过无法读取的目录 {dir}: {ex.Message}");
            return;
        }

        // 直接含图片的目录 = 一章，不再下钻；这与阅读器原有的目录发现规则一致，
        // 避免把一章里的散图子目录误拆成多章。
        if (files.Any(ImageFile.IsImageName))
        {
            found.Add(new Discovered(dir, true, rel));
            return;
        }
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            string name = Path.GetFileName(file);
            if (IsTmpName(name) || !IsArchiveFile(file)) continue;
            string fileRel = rel.Length == 0 ? name : rel.Replace('\\', '/') + "/" + name;
            found.Add(new Discovered(file, false, fileRel));
        }
        foreach (var dirPath in dirs)
        {
            ct.ThrowIfCancellationRequested();
            string name = Path.GetFileName(dirPath);
            if (IsTmpName(name)) continue;
            WalkFolder(root, rel.Length == 0 ? name : rel + "/" + name, found, ct);
        }
    }

    private static List<ScannedChapter> BuildChapters(
        List<Discovered> discovered,
        IReadOnlyDictionary<string, ScannedChapter>? known,
        CancellationToken ct,
        int maxDegree)
    {
        var results = new ScannedChapter?[discovered.Count];
        var knownByPath = known ?? new Dictionary<string, ScannedChapter>(StringComparer.OrdinalIgnoreCase);
        var options = new ParallelOptions
        {
            CancellationToken = ct,
            MaxDegreeOfParallelism = Math.Max(1, Math.Min(4, maxDegree)),
        };
        Parallel.For(0, discovered.Count, options, i =>
        {
            var d = discovered[i];
            string fp;
            try { fp = Fingerprint(d.Path); }
            catch (Exception ex)
            {
                Log.W($"书库扫描跳过无法指纹的章 {d.Path}: {ex.Message}");
                return;
            }

            string name = BaseName(d.Path, d.IsDirectory);
            var parsed = NameParser.Parse(name);
            if (knownByPath.TryGetValue(d.Path, out var k) &&
                !string.IsNullOrEmpty(k.FileFingerprint) &&
                string.Equals(k.FileFingerprint, fp, StringComparison.Ordinal))
            {
                results[i] = new ScannedChapter
                {
                    FilePath = d.Path,
                    Title = string.IsNullOrWhiteSpace(k.Title) ? name : k.Title,
                    NumberLabel = parsed.NumberLabel,
                    Number = parsed.Number,
                    EntryCount = k.EntryCount,
                    SizeBytes = k.SizeBytes,
                    FileFingerprint = fp,
                    IsDirectory = d.IsDirectory,
                };
                return;
            }

            try
            {
                using var provider = PageSourceFactory.OpenSingle(d.Path);
                int pages = provider.Pages.Count;
                if (pages <= 0) throw new InvalidDataException("没有图片页");
                results[i] = new ScannedChapter
                {
                    FilePath = d.Path,
                    Title = name,
                    NumberLabel = parsed.NumberLabel,
                    Number = parsed.Number,
                    EntryCount = pages,
                    SizeBytes = SizeOf(d.Path, d.IsDirectory),
                    FileFingerprint = fp,
                    IsDirectory = d.IsDirectory,
                };
            }
            catch (Exception ex)
            {
                // 损坏/空的压缩包或没有图的文件夹不建立章节；用户在日志里能看到跳过原因。
                Log.W($"书库扫描跳过无法读取的章 {d.Path}: {ex.Message}");
            }
        });
        ct.ThrowIfCancellationRequested();
        var list = results.Where(x => x is not null).Select(x => x!).ToList();
        if (list.Count == 0) throw new InvalidDataException("书库里没有可读取的章节（章节打开后都没有图片）");
        return list;
    }

    /// <summary>单文件=长度+修改时间；文件夹=全部文件的文件数/总大小/最新修改时间。</summary>
    public static string Fingerprint(string path)
    {
        if (File.Exists(path))
        {
            var fi = new FileInfo(path);
            return $"{fi.Length}:{fi.LastWriteTimeUtc.Ticks}";
        }
        if (Directory.Exists(path))
        {
            long bytes = 0, maxTicks = 0;
            int count = 0;
            foreach (var f in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                count++;
                var fi = new FileInfo(f);
                bytes += fi.Length;
                if (fi.LastWriteTimeUtc.Ticks > maxTicks) maxTicks = fi.LastWriteTimeUtc.Ticks;
            }
            return $"dir:{count}:{bytes}:{maxTicks}";
        }
        return "missing";
    }

    /// <summary>整本书（章列表）的源指纹，用于分格缓存失效判断。章节顺序也参与哈希。</summary>
    public static string LibraryFingerprint(IReadOnlyList<string> chapterPaths)
    {
        var sb = new StringBuilder();
        foreach (var p in chapterPaths)
        {
            sb.Append(Path.GetFullPath(p)).Append('\n');
            sb.Append(Fingerprint(p)).Append('\n');
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()))).ToLowerInvariant();
    }

    /// <summary>扫描结果已经带了每章指纹，拼整书指纹时不再重新枚举文件夹。</summary>
    public static string LibraryFingerprint(IReadOnlyList<ScannedChapter> chapters)
    {
        var sb = new StringBuilder();
        foreach (var ch in chapters)
        {
            sb.Append(Path.GetFullPath(ch.FilePath)).Append('\n');
            sb.Append(ch.FileFingerprint ?? Fingerprint(ch.FilePath)).Append('\n');
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()))).ToLowerInvariant();
    }

    /// <summary>书库已入库章节（含每章指纹）：书库阅读器打开时用它作为分格缓存指纹，
    /// 与首次建档/增量扫描时写入的完全一致。</summary>
    public static string LibraryFingerprint(IReadOnlyList<LibraryChapterInfo> chapters)
    {
        var sb = new StringBuilder();
        foreach (var ch in chapters)
        {
            sb.Append(Path.GetFullPath(ch.FilePath)).Append('\n');
            sb.Append(ch.FileFingerprint ?? Fingerprint(ch.FilePath)).Append('\n');
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()))).ToLowerInvariant();
    }

    private static long SizeOf(string path, bool isDirectory)
    {
        try
        {
            if (!isDirectory) return new FileInfo(path).Length;
            long bytes = 0;
            foreach (var f in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                bytes += f.Length;
            return bytes;
        }
        catch { return 0; }
    }

    /// <summary>章节管理器里第一张图生成封面（JPEG，宽度 360，比例不变）。输出失败只记日志。</summary>
    public static bool GenerateCover(string chapterPath, string outputPath)
    {
        try
        {
            using var provider = PageSourceFactory.OpenSingle(chapterPath);
            if (provider.Pages.Count == 0) return false;
            using var stream = provider.OpenPage(0);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            bmp.DecodePixelWidth = 360;
            bmp.StreamSource = stream;
            bmp.EndInit();
            bmp.Freeze();

            string? dir = Path.GetDirectoryName(Path.GetFullPath(outputPath));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string tmp = outputPath + ".tmp";
            var encoder = new JpegBitmapEncoder { QualityLevel = 88 };
            encoder.Frames.Add(BitmapFrame.Create(bmp));
            using (var fs = File.Create(tmp)) encoder.Save(fs);
            File.Move(tmp, outputPath, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            Log.W($"封面生成失败 {chapterPath}: {ex.Message}");
            try { if (File.Exists(outputPath + ".tmp")) File.Delete(outputPath + ".tmp"); } catch { }
            return false;
        }
    }
}
