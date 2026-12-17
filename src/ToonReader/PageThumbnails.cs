using System.IO;
using System.Windows.Media.Imaging;

namespace ToonReader;

/// <summary>把某一章的某一页渲染成 JPEG（用于书库封面、书签缩略图）。
/// 只在后台线程调用；通过 IPageProvider 打开单章，不改变阅读器当前状态。</summary>
public static class PageThumbnails
{
    public static bool SavePage(string chapterPath, int pageIndex, string outputPath,
        int decodeWidth, int quality, out string? error)
    {
        error = null;
        string tmp = outputPath + ".tmp";
        try
        {
            if (string.IsNullOrWhiteSpace(chapterPath)) throw new ArgumentException("章节路径为空");
            using var provider = PageSourceFactory.OpenSingle(chapterPath);
            if (pageIndex < 0 || pageIndex >= provider.Pages.Count)
                throw new ArgumentOutOfRangeException(nameof(pageIndex), $"页 {pageIndex + 1} 超出章节页数 {provider.Pages.Count}");
            using var stream = provider.OpenPage(pageIndex);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            bmp.DecodePixelWidth = Math.Max(64, decodeWidth);
            bmp.StreamSource = stream;
            bmp.EndInit();
            bmp.Freeze();

            string? dir = Path.GetDirectoryName(Path.GetFullPath(outputPath));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var encoder = new JpegBitmapEncoder { QualityLevel = Math.Clamp(quality, 30, 100) };
            encoder.Frames.Add(BitmapFrame.Create(bmp));
            using (var fs = File.Create(tmp)) encoder.Save(fs);
            File.Move(tmp, outputPath, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            return false;
        }
    }
}
