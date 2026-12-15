using System.IO;
using System.IO.Compression;
using System.Net;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using SharpCompress.Archives;
using SharpCompress.Readers;

namespace ToonReader;

/// <summary>从 ComicInfo.xml / epub OPF 读到的原始元数据（Title 只用于给"无目录书"起书名）。</summary>
internal sealed class ScannedMetadata
{
    public string? Title { get; set; }
    public string? Series { get; set; }
    public string? Author { get; set; }
    public string? Description { get; set; }
    public string? Tags { get; set; }
    public string? Publisher { get; set; }
    public string? Language { get; set; }
    public string? Source { get; set; }
    public int? Year { get; set; }

    public void MergeFrom(ScannedMetadata? other)
    {
        if (other is null) return;
        Title = First(Title, other.Title);
        Series = First(Series, other.Series);
        Author = First(Author, other.Author);
        Description = First(Description, other.Description);
        Tags = First(Tags, other.Tags);
        Publisher = First(Publisher, other.Publisher);
        Language = First(Language, other.Language);
        Source = First(Source, other.Source);
        Year ??= other.Year;
    }

    public LibraryMeta ToLibraryMeta() => new()
    {
        Description = Description,
        Series = Series,
        Tags = Tags,
        Publisher = Publisher,
        Language = Language,
        Year = Year,
        Source = Source,
    };

    private static string? First(string? a, string? b) => !string.IsNullOrWhiteSpace(a) ? a : b;
}

/// <summary>元数据读取器：兼容文件夹 ComicInfo.xml、ZIP/EPUB/ComicInfo、RAR/7z 里的 ComicInfo、EPUB 的 OPF。
/// 所有读取都容错，读不到就返回 null；不抛异常打断建档。</summary>
internal static class LibraryMetadataReader
{
    private static readonly Regex HtmlTag = new("<[^>]+>", RegexOptions.Compiled);
    private static readonly Regex SpaceRun = new(@"\s+", RegexOptions.Compiled);

    public static ScannedMetadata? ReadRootComicInfo(string folderPath)
    {
        try
        {
            string path = Path.Combine(folderPath, "ComicInfo.xml");
            if (!File.Exists(path)) return null;
            using var fs = File.OpenRead(path);
            return ParseComicInfo(LoadXml(fs) ?? throw new InvalidDataException("ComicInfo.xml 为空"));
        }
        catch (Exception ex)
        {
            Log.W($"读取漫画元数据失败 {folderPath}: {ex.Message}");
            return null;
        }
    }

    public static ScannedMetadata ReadFromChapters(IReadOnlyList<string> chapterPaths, int maxChapters = 6)
    {
        var merged = new ScannedMetadata();
        int tried = 0;
        foreach (var path in chapterPaths)
        {
            if (tried++ >= maxChapters) break;
            var one = ReadChapter(path);
            if (one is null) continue;
            merged.MergeFrom(one);
            if (!string.IsNullOrWhiteSpace(merged.Author) &&
                !string.IsNullOrWhiteSpace(merged.Description) &&
                !string.IsNullOrWhiteSpace(merged.Series ?? merged.Title))
                break;
        }
        return merged;
    }

    private static ScannedMetadata? ReadChapter(string path)
    {
        try
        {
            if (Directory.Exists(path)) return ReadRootComicInfo(path);
            string ext = Path.GetExtension(path);
            if (ext.Equals(".epub", StringComparison.OrdinalIgnoreCase))
                return ReadEpubOpf(path);
            if (ext.Equals(".cbz", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".zip", StringComparison.OrdinalIgnoreCase))
                return ReadZipComicInfo(path);
            return ReadGenericArchiveComicInfo(path);
        }
        catch (Exception ex)
        {
            Log.W($"读取章节元数据失败 {path}: {ex.Message}");
            return null;
        }
    }

    private static ScannedMetadata? ReadZipComicInfo(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        var entry = zip.Entries
            .Where(e => e.FullName.EndsWith("ComicInfo.xml", StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => e.FullName.Count(c => c == '/' || c == '\\'))
            .ThenBy(e => e.FullName, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
        if (entry is null) return null;
        using var stream = entry.Open();
        var doc = LoadXml(stream);
        return doc is null ? null : ParseComicInfo(doc);
    }

    private static ScannedMetadata? ReadGenericArchiveComicInfo(string path)
    {
        using var archive = ArchiveFactory.OpenArchive(path, SharpCompress.Readers.ReaderOptions.ForFilePath);
        var candidates = archive.Entries
            .Where(e => !e.IsDirectory && e.Key is not null &&
                        e.Key.EndsWith("ComicInfo.xml", StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => e.Key!.Count(c => c == '/' || c == '\\'))
            .ThenBy(e => e.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (candidates.Count == 0) return null;
        using var raw = candidates[0].OpenEntryStream();
        var ms = new MemoryStream();
        raw.CopyTo(ms);
        ms.Position = 0;
        var doc = LoadXml(ms);
        return doc is null ? null : ParseComicInfo(doc);
    }

    private static ScannedMetadata? ReadEpubOpf(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        var byName = zip.Entries.ToDictionary(e => e.FullName, StringComparer.OrdinalIgnoreCase);
        string? opfPath = null;
        if (byName.TryGetValue("META-INF/container.xml", out var container))
        {
            using var cs = container.Open();
            var cdoc = LoadXml(cs);
            opfPath = cdoc?.Descendants().FirstOrDefault(e => e.Name.LocalName == "rootfile")?
                .Attribute("full-path")?.Value;
        }
        if (opfPath is null || !byName.ContainsKey(opfPath))
        {
            var entry = zip.Entries
                .Where(e => e.FullName.EndsWith(".opf", StringComparison.OrdinalIgnoreCase))
                .OrderBy(e => e.FullName.Length)
                .FirstOrDefault();
            opfPath = entry?.FullName;
        }
        if (opfPath is null || !byName.TryGetValue(opfPath, out var opfEntry)) return null;
        using var os = opfEntry.Open();
        var doc = LoadXml(os);
        return doc is null ? null : ParseOpf(doc);
    }

    private static XDocument? LoadXml(Stream stream)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
        };
        using var reader = XmlReader.Create(stream, settings);
        return XDocument.Load(reader, LoadOptions.None);
    }

    private static ScannedMetadata? ParseComicInfo(XDocument doc)
    {
        string? author = FirstValue(doc, "Writer", "Author", "Penciller");
        return new ScannedMetadata
        {
            Title = FirstValue(doc, "Title"),
            Series = FirstValue(doc, "Series"),
            Author = author,
            Description = CleanDescription(FirstValue(doc, "Summary", "Description")),
            Tags = JoinValues(doc, "Genre", "Tags", "Category"),
            Publisher = FirstValue(doc, "Publisher"),
            Language = FirstValue(doc, "LanguageISO", "Language"),
            Year = ParseYear(FirstValue(doc, "Year", "Date")),
            Source = "ComicInfo",
        };
    }

    private static ScannedMetadata? ParseOpf(XDocument doc)
    {
        var metadata = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "metadata") ?? doc.Root;
        if (metadata is null) return null;
        string? title = metadata.Descendants()
            .FirstOrDefault(e => e.Name.LocalName == "title")?.Value;
        string? series = metadata.Descendants()
            .FirstOrDefault(e =>
                (e.Name.LocalName == "series") ||
                (e.Name.LocalName == "meta" &&
                 (e.Attribute("property")?.Value?.Contains("belongs-to-collection", StringComparison.OrdinalIgnoreCase) == true ||
                  e.Attribute("name")?.Value?.Contains("series", StringComparison.OrdinalIgnoreCase) == true)))
            ?.Value;
        return new ScannedMetadata
        {
            Title = Cleanish(title),
            Series = Cleanish(series),
            Author = JoinElements(metadata, "creator"),
            Description = CleanDescription(FirstElementValue(metadata, "description")),
            Tags = JoinElements(metadata, "subject"),
            Publisher = FirstElementValue(metadata, "publisher"),
            Language = FirstElementValue(metadata, "language"),
            Year = ParseYear(FirstElementValue(metadata, "date")),
            Source = "OPF",
        };
    }

    private static string? FirstValue(XDocument doc, params string[] names)
    {
        foreach (var name in names)
        {
            var value = FirstElementValue(doc.Root, name);
            if (!string.IsNullOrWhiteSpace(value)) return value;
        }
        return null;
    }

    private static string? FirstElementValue(XElement? root, string localName)
    {
        if (root is null) return null;
        foreach (var e in root.Descendants().Where(e =>
                     string.Equals(e.Name.LocalName, localName, StringComparison.OrdinalIgnoreCase)))
        {
            string? value = Cleanish(e.Value);
            if (!string.IsNullOrWhiteSpace(value)) return value;
        }
        return null;
    }

    private static string? JoinValues(XDocument doc, params string[] names)
    {
        var values = new List<string>();
        foreach (var name in names)
        {
            foreach (var e in doc.Root?.Descendants().Where(e =>
                         string.Equals(e.Name.LocalName, name, StringComparison.OrdinalIgnoreCase)) ?? Enumerable.Empty<XElement>())
            {
                string? value = Cleanish(e.Value);
                if (!string.IsNullOrWhiteSpace(value) &&
                    !values.Contains(value, StringComparer.OrdinalIgnoreCase))
                    values.Add(value);
            }
        }
        return values.Count == 0 ? null : string.Join(", ", values);
    }

    private static string? JoinElements(XElement root, string localName)
    {
        var values = new List<string>();
        foreach (var e in root.Descendants().Where(e =>
                     string.Equals(e.Name.LocalName, localName, StringComparison.OrdinalIgnoreCase)))
        {
            string? value = Cleanish(e.Value);
            if (!string.IsNullOrWhiteSpace(value) &&
                !values.Contains(value, StringComparer.OrdinalIgnoreCase))
                values.Add(value);
        }
        return values.Count == 0 ? null : string.Join(", ", values);
    }

    private static string? Cleanish(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        string value = SpaceRun.Replace(text, " ").Trim();
        return value.Length == 0 ? null : value;
    }

    private static string? CleanDescription(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        string value = Regex.Replace(text, @"<\s*br\s*/?\s*>", "\n", RegexOptions.IgnoreCase);
        value = Regex.Replace(value, @"<\s*/\s*(p|div|li)\s*>", "\n", RegexOptions.IgnoreCase);
        value = HtmlTag.Replace(value, " ");
        value = WebUtility.HtmlDecode(value);
        value = SpaceRun.Replace(value, " ").Trim();
        if (value.Length > 8000) value = value[..8000];
        return value.Length == 0 ? null : value;
    }

    private static int? ParseYear(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var m = Regex.Match(text, @"\b(1[89][0-9]{2}|20[0-9]{2}|21[0-9]{2})\b");
        return m.Success && int.TryParse(m.Value, out int y) ? y : null;
    }
}
