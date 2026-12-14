using System.IO;

namespace ToonReader;

/// <summary>数据目录（settings.json / library.db）解析。
/// 便携版默认 = exe 同目录；带启动器时由启动器用环境变量 TOONREADER_DATA_DIR 指向启动器所在目录，
/// 这样程序本体收进 app\ 子目录后，数据仍然落在用户看得见的根目录（和 ToonReader.exe 放一起）。</summary>
internal static class AppPaths
{
    private static readonly string Dir = Resolve();

    /// <summary>数据目录（已存在；创建失败时退回 exe 同目录）。</summary>
    public static string DataDir => Dir;

    private static string Resolve()
    {
        var env = Environment.GetEnvironmentVariable("TOONREADER_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(env))
        {
            try
            {
                var full = Path.GetFullPath(env.Trim());
                Directory.CreateDirectory(full);
                return full;
            }
            catch
            {
                // 环境变量不可用 → 退回 exe 同目录
            }
        }
        return AppContext.BaseDirectory;
    }
}
