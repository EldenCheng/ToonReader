using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ToonReader;

/// <summary>书级元数据（ComicInfo / epub OPF 合并后写进 Book.meta_json）。
/// 章节数与文件指纹留在 Chapter 里，这里只放展示与检索用的信息。</summary>
public sealed class LibraryMeta
{
    public string? Description { get; set; }
    public string? Series { get; set; }
    public string? Tags { get; set; }
    public string? Publisher { get; set; }
    public string? Language { get; set; }
    public int? Year { get; set; }
    public string? Source { get; set; }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = false,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public string ToJson() => JsonSerializer.Serialize(this, JsonOpts);

    public static LibraryMeta FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new LibraryMeta();
        try { return JsonSerializer.Deserialize<LibraryMeta>(json, JsonOpts) ?? new LibraryMeta(); }
        catch { return new LibraryMeta(); }
    }

    /// <summary>把另一份元数据中非空的字段合并过来（已有字段优先，不被空值覆盖）。</summary>
    public void MergeFrom(LibraryMeta? other)
    {
        if (other is null) return;
        Description = FirstNonEmpty(Description, other.Description);
        Series = FirstNonEmpty(Series, other.Series);
        Tags = FirstNonEmpty(Tags, other.Tags);
        Publisher = FirstNonEmpty(Publisher, other.Publisher);
        Language = FirstNonEmpty(Language, other.Language);
        Year ??= other.Year;
        Source = FirstNonEmpty(Source, other.Source);
    }

    private static string? FirstNonEmpty(string? a, string? b) =>
        !string.IsNullOrWhiteSpace(a) ? a : string.IsNullOrWhiteSpace(b) ? null : b.Trim();
}

/// <summary>扫描到的一章（还未入库）。它是 LibraryService 与 LibraryDb 之间的传输对象。</summary>
public sealed class ScannedChapter
{
    public string FilePath { get; set; } = "";
    public string Title { get; set; } = "";
    public string? NumberLabel { get; set; }
    public double? Number { get; set; }
    public int EntryCount { get; set; }
    public long SizeBytes { get; set; }
    public string? FileFingerprint { get; set; }
    public bool IsDirectory { get; set; }
}

/// <summary>Book 表的一行（服务层用来判断已有书、是否已手工入库等）。</summary>
public sealed class LibraryBookRow
{
    public long Id { get; init; }
    public string? RootPath { get; init; }
    public string Title { get; init; } = "";
    public string? Author { get; init; }
    public string? MetaJson { get; init; }
    public long? CoverChapterId { get; init; }
    public bool InLibrary { get; init; }
    public bool CoverIsCustom { get; init; }
    public string? CreatedAt { get; init; }
    public string? UpdatedAt { get; init; }
}

/// <summary>书库首页/详情页用的书信息（含最近进度和当前章节推导）。</summary>
public sealed class LibraryBookInfo
{
    public long Id { get; init; }
    public string? RootPath { get; init; }
    public string Title { get; init; } = "未命名";
    public string? Author { get; init; }
    public LibraryMeta Meta { get; init; } = new();
    public bool InLibrary { get; init; } = true;
    public long? CoverChapterId { get; init; }
    public ProgressSnapshot? Progress { get; init; }
    public DateTime? LastReadAt { get; init; }
    public DateTime? CreatedAt { get; init; }
    public bool CoverIsCustom { get; init; }
    public int ChapterCount { get; init; }
    public long CurrentChapterId { get; init; }
    public string CurrentChapterLabel { get; init; } = "";
    public int CurrentPage { get; init; }
    public int CurrentChapterPages { get; init; }
    public int TotalPages { get; init; }

    public bool HasProgress => Progress is not null;

    public string CoverPath => LibraryCover.PathFor(Id);

    /// <summary>0..1 的阅读进度比例，用于书库卡片上的进度条。</summary>
    public double ProgressFraction
    {
        get
        {
            if (Progress is null || TotalPages <= 0) return 0;
            return Math.Clamp((Progress.PageIndex + 1) / (double)TotalPages, 0, 1);
        }
    }

    /// <summary>首页/详情页展示的最近进度文案；外面只显示页，不显示分格。</summary>
    public string ProgressText
    {
        get
        {
            if (Progress is null) return "尚未开始";
            if (CurrentPage <= 0 || string.IsNullOrWhiteSpace(CurrentChapterLabel)) return "已读";
            string pages = CurrentChapterPages > 0 ? $"{CurrentPage}/{CurrentChapterPages} 张" : $"第{CurrentPage}张";
            return $"上次看到 {CurrentChapterLabel} · {pages}";
        }
    }

    public string BadgeText => Progress is null ? "未读" : $"读至 {CurrentChapterLabel}";
}

/// <summary>阅读器里添加的一枚书签。章节名称在添加时快照保存，刷新章节标题后仍然可读。</summary>
public sealed class LibraryBookmarkInfo
{
    public long Id { get; init; }
    public long BookId { get; init; }
    public long ChapterId { get; init; }
    public string ChapterLabel { get; init; } = "";
    public string ChapterTitle { get; init; } = "";
    public int PageInChapter { get; init; }
    public int GlobalPageIndex { get; init; }
    public int ChapterPageCount { get; init; }
    public string? Note { get; init; }
    public string? ThumbFile { get; init; }
    public DateTime CreatedAt { get; init; }
    public DateTime UpdatedAt { get; init; }

    public string ThumbPath => BookmarkAssets.PathFor(ThumbFile);

    public string ChapterText => !string.IsNullOrWhiteSpace(ChapterLabel)
        ? ChapterLabel
        : !string.IsNullOrWhiteSpace(ChapterTitle) ? ChapterTitle : "当前章节";

    public string PageText => ChapterPageCount > 0
        ? $"第 {PageInChapter + 1}/{ChapterPageCount} 张"
        : $"第 {PageInChapter + 1} 张";

    public string DisplayTitle
    {
        get
        {
            string label = ChapterText;
            if (!string.IsNullOrWhiteSpace(ChapterTitle) &&
                !string.Equals(ChapterTitle, label, StringComparison.Ordinal) &&
                !ChapterTitle.Contains(label, StringComparison.Ordinal))
                return $"{label}  {ChapterTitle}";
            return label;
        }
    }
}

/// <summary>章节列表的一行。EntryCount 来自扫描时的真实页数，用于推导进度和章节起点。</summary>
public sealed class LibraryChapterInfo
{
    public long Id { get; init; }
    public long BookId { get; init; }
    public double? Number { get; init; }
    public string? NumberLabel { get; init; }
    public string Title { get; init; } = "";
    public string FilePath { get; init; } = "";
    public int EntryCount { get; init; }
    public long SizeBytes { get; init; }
    public string? FileFingerprint { get; init; }
    public string? SortKey { get; init; }
    public bool IsSource { get; init; }

    /// <summary>章节列表的短标签（解析不到"第X话"时用书名/标题）。</summary>
    public string Label => !string.IsNullOrWhiteSpace(NumberLabel) ? NumberLabel! :
        !string.IsNullOrWhiteSpace(Title) ? Title : Path.GetFileNameWithoutExtension(FilePath);

    public string DisplayTitle
    {
        get
        {
            string label = Label;
            if (!string.IsNullOrWhiteSpace(NumberLabel) &&
                !string.IsNullOrWhiteSpace(Title) &&
                !string.Equals(Title, label, StringComparison.Ordinal) &&
                !Title.Contains(label, StringComparison.Ordinal))
                return $"{label}  {Title}";
            return !string.IsNullOrWhiteSpace(Title) ? Title : label;
        }
    }
}

/// <summary>手工添加/刷新一本书的结果（UI 仅用来显示一句提示）。</summary>
public sealed class LibraryAddResult
{
    public long BookId { get; init; }
    public string Title { get; init; } = "";
    public int ChapterCount { get; init; }
    public bool AlreadyExisted { get; init; }
    public int SkippedFiles { get; init; }
}

/// <summary>增量刷新一本书的结果：用于决定 UI 是否要提示"新增了 N 章"。</summary>
public sealed class LibraryRefreshResult
{
    public long BookId { get; init; }
    public bool HasRoot { get; init; }
    public int BeforeChapterCount { get; init; }
    public int AfterChapterCount { get; init; }
    public int Added { get; init; }
    public int Removed { get; init; }
    public int Updated { get; init; }
    public bool Reordered { get; init; }
    public bool Changed => Added + Removed + Updated > 0 || Reordered;
}

/// <summary>从书库删除一本书后的结果（源漫画文件绝不动，只删库记录与派生资源）。</summary>
public sealed class LibraryDeleteResult
{
    public bool Deleted { get; init; }
    public List<string> ThumbFiles { get; init; } = new();
}

/// <summary>自动分格缓存的占用统计（页面只存间隙 JSON，不存图片）。</summary>
public sealed class PanelCacheStats
{
    public int Pages { get; init; }
    public int Chapters { get; init; }
    public int Decisions { get; init; }
    public long JsonBytes { get; init; }
}

public static class LibraryCover
{
    public static string Directory => Path.Combine(AppPaths.DataDir, "covers");
    public static string PathFor(long bookId) => Path.Combine(Directory, $"{bookId}.jpg");
}

/// <summary>书签缩略图文件（数据库只存文件名，便于搬移数据目录）。</summary>
public static class BookmarkAssets
{
    public static string Directory => Path.Combine(AppPaths.DataDir, "bookmarks");
    public static string PathFor(string? fileName) =>
        string.IsNullOrWhiteSpace(fileName) ? "" : Path.Combine(Directory, fileName);
    public static string NewFileName(string extension = ".jpg") =>
        $"{Guid.NewGuid():N}{extension}";
}
