using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ToonReader;

/// <summary>一页已通过模型、已落盘的原图衍生数据。源漫画始终不被修改。</summary>
public sealed class UpscaleCachedPage
{
    public int PageIndex { get; set; }
    public string FileName { get; set; } = "";
    public int Width { get; set; }
    public int Height { get; set; }
    public bool IsGray { get; set; }
    public long Bytes { get; set; }
    public double ProcessSeconds { get; set; }
    public string Provider { get; set; } = "";
    public long CompletedUtcTicks { get; set; }
}

public sealed class UpscaleCacheEntry
{
    public int SchemaVersion { get; set; } = UpscaleModelInfo.CacheSchema;
    public string Key { get; set; } = "";
    public string ModelId { get; set; } = UpscaleModelInfo.Id;
    public int Scale { get; set; } = UpscaleModelInfo.Scale;
    public string SourcePath { get; set; } = "";
    public string SourceFingerprint { get; set; } = "";
    public long LastAccessUtcTicks { get; set; }
    public List<UpscaleCachedPage> Pages { get; set; } = new();
}

public sealed record UpscaleCacheStats(int Entries, int Pages, long Bytes, long LimitBytes, string Root);

/// <summary>只从源文件元数据生成指纹；不把源文件内容复制进缓存，也不修改其时间戳。</summary>
public static class UpscaleSourceFingerprint
{
    public static string Of(string path)
    {
        string full = Path.GetFullPath(path);
        if (File.Exists(full))
        {
            var f = new FileInfo(full);
            return $"F:{f.Length}:{f.LastWriteTimeUtc.Ticks}";
        }
        if (!Directory.Exists(full)) throw new FileNotFoundException("超分源文件或目录不存在", full);
        var files = Directory.EnumerateFiles(full, "*", SearchOption.AllDirectories)
            .Select(f => new FileInfo(f))
            .Select(f => (Rel: Path.GetRelativePath(full, f.FullName), f.Length, Ticks: f.LastWriteTimeUtc.Ticks))
            .OrderBy(f => f.Rel, StringComparer.Ordinal).ToList();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> nl = stackalloc byte[] { 0x0a };
        foreach (var f in files)
        {
            hash.AppendData(Encoding.UTF8.GetBytes(f.Rel));
            hash.AppendData(new byte[] { 0 });
            hash.AppendData(BitConverter.GetBytes(f.Length));
            hash.AppendData(BitConverter.GetBytes(f.Ticks));
            hash.AppendData(nl);
        }
        return "D:" + files.Count + ":" + Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }
}

/// <summary>
/// 独立于漫画和数据库的本地衍生缓存：data/upscale-cache/&lt;key&gt;/manifest.json + pages/NNNNNN.jpg。
/// 逐页提交，重启可恢复；模型/参数/源指纹不符的条目不复用。并发提交由单后台任务执行，读写有锁。
/// </summary>
public sealed class UpscaleCacheStore
{
    public const long DefaultLimitBytes = 2L * 1024 * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly object _gate = new();
    private readonly Dictionary<string, UpscaleCacheEntry> _entries = new(StringComparer.Ordinal);
    private bool _loaded;
    public string Root { get; }
    public long LimitBytes { get; }
    private string ManifestPath(string key) => Path.Combine(Root, key, "manifest.json");
    private string EntryDir(string key) => Path.Combine(Root, key);
    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    public UpscaleCacheStore(string? root = null, long limitBytes = DefaultLimitBytes)
    {
        Root = Path.GetFullPath(root ?? Path.Combine(AppPaths.DataDir, "upscale-cache"));
        if (limitBytes < 1024 * 1024) throw new ArgumentOutOfRangeException(nameof(limitBytes));
        LimitBytes = limitBytes;
    }

    public static string ScopeKey(string sourcePath, string fingerprint) =>
        Hash($"upscale-scope-v1|{UpscaleModelInfo.Id}|{Path.GetFullPath(sourcePath)}|{fingerprint}");

    private string EntryKey(string sourcePath, string fingerprint) =>
        Hash($"upscale-entry-v1|{UpscaleModelInfo.Id}|{UpscaleModelInfo.CacheSchema}|{UpscaleModelInfo.Scale}|{Path.GetFullPath(sourcePath)}|{fingerprint}");

    private void EnsureLoadedUnsafe()
    {
        if (_loaded) return;
        try { Directory.CreateDirectory(Root); } catch (Exception ex) { throw new IOException("无法创建 AI 超分缓存目录：" + Root, ex); }
        foreach (string dir in Directory.EnumerateDirectories(Root))
        {
            string name = Path.GetFileName(dir);
            if (name == "state") continue;
            if (name.Length != 64 || !name.All(Uri.IsHexDigit)) continue;
            bool keep = false;
            try
            {
                string file = Path.Combine(dir, "manifest.json");
                if (File.Exists(file))
                {
                    var e = JsonSerializer.Deserialize<UpscaleCacheEntry>(File.ReadAllText(file, Encoding.UTF8), Json);
                    if (e is not null && e.Key == name && e.ModelId == UpscaleModelInfo.Id && e.Scale == UpscaleModelInfo.Scale &&
                        e.SchemaVersion == UpscaleModelInfo.CacheSchema && !string.IsNullOrEmpty(e.SourcePath) &&
                        !string.IsNullOrEmpty(e.SourceFingerprint) && EntryKey(e.SourcePath, e.SourceFingerprint) == name)
                    {
                        var valid = new List<UpscaleCachedPage>();
                        foreach (var page in e.Pages)
                        {
                            if (page.PageIndex < 0 || string.IsNullOrEmpty(page.FileName) ||
                                Path.GetFileName(page.FileName) != page.FileName || page.Width <= 0 || page.Height <= 0 || page.Bytes <= 0) continue;
                            string p = Path.Combine(dir, "pages", page.FileName);
                            try
                            {
                                var fi = new FileInfo(p);
                                if (fi.Exists && fi.Length == page.Bytes) valid.Add(page);
                            }
                            catch { }
                        }
                        e.Pages = valid;
                        _entries[name] = e;
                        keep = true;
                    }
                }
            }
            catch (Exception ex) { Log.W("AI超分缓存条目无法读取，将忽略：" + ex.Message); }
            if (!keep)
            {
                try { Directory.Delete(dir, recursive: true); } catch { }
            }
        }
        _loaded = true;
    }

    public UpscaleCacheEntry GetOrOpenEntry(string sourcePath, string fingerprint)
    {
        sourcePath = Path.GetFullPath(sourcePath);
        lock (_gate)
        {
            EnsureLoadedUnsafe();
            string key = EntryKey(sourcePath, fingerprint);
            if (_entries.TryGetValue(key, out var found)) return found;
            var e = new UpscaleCacheEntry { Key = key, SourcePath = sourcePath, SourceFingerprint = fingerprint };
            _entries[key] = e;
            return e;
        }
    }

    public List<UpscaleCachedPage> SnapshotPages(UpscaleCacheEntry entry)
    {
        lock (_gate) return entry.Pages.ToList();
    }

    /// <summary>仅当文件存在且长度和提交记录一致才返回可用路径，防止截断/被清理的缓存进入解码。</summary>
    public bool TryGetPagePath(UpscaleCacheEntry entry, int pageIndex, out string path)
    {
        lock (_gate)
        {
            path = "";
            var page = entry.Pages.FirstOrDefault(p => p.PageIndex == pageIndex);
            if (page is null) return false;
            string candidate = Path.Combine(EntryDir(entry.Key), "pages", page.FileName);
            try
            {
                var fi = new FileInfo(candidate);
                if (!fi.Exists || fi.Length != page.Bytes) return false;
                path = candidate;
                return true;
            }
            catch { return false; }
        }
    }

    /// <summary>把已经编码完成的 JPEG 原子写入。manifest 最后更新；失败时调用方可回退原图并保留旧缓存。</summary>
    public string CommitPage(UpscaleCacheEntry entry, int pageIndex, int width, int height, bool isGray,
        byte[] jpeg, double seconds, string provider)
    {
        if (pageIndex < 0 || width <= 0 || height <= 0 || jpeg is null || jpeg.Length == 0) throw new ArgumentException("非法缓存页");
        lock (_gate)
        {
            string dir = EntryDir(entry.Key), pagesDir = Path.Combine(dir, "pages");
            Directory.CreateDirectory(pagesDir);
            string name = $"{pageIndex + 1:D6}.jpg";
            string target = Path.Combine(pagesDir, name), temp = target + ".part-" + Guid.NewGuid().ToString("N");
            string? backup = null;
            bool hadTarget = File.Exists(target);
            bool cleanupBackup = true;
            try
            {
                File.WriteAllBytes(temp, jpeg);
                if (hadTarget)
                {
                    // 替换已有页也保留旧文件，直到描述它的 manifest 已成功落盘。
                    backup = target + ".bak-" + Guid.NewGuid().ToString("N");
                    File.Move(target, backup);
                }
                try { File.Move(temp, target); }
                catch
                {
                    try
                    {
                        if (backup is not null && !File.Exists(target) && File.Exists(backup)) File.Move(backup, target);
                    }
                    catch { cleanupBackup = false; }
                    throw;
                }
                var oldPages = entry.Pages.ToList();
                long oldAccess = entry.LastAccessUtcTicks;
                var existing = entry.Pages.FindIndex(p => p.PageIndex == pageIndex);
                var record = new UpscaleCachedPage
                {
                    PageIndex = pageIndex, FileName = name, Width = width, Height = height, IsGray = isGray,
                    Bytes = jpeg.LongLength, ProcessSeconds = seconds, Provider = provider,
                    CompletedUtcTicks = DateTime.UtcNow.Ticks,
                };
                if (existing >= 0) entry.Pages[existing] = record; else entry.Pages.Add(record);
                entry.LastAccessUtcTicks = DateTime.UtcNow.Ticks;
                try { SaveUnsafe(entry); }
                catch
                {
                    // manifest 更新失败时，已完成的旧页仍是完整一致的最后提交版本；新文件/记录不能冒充已提交。
                    entry.Pages.Clear();
                    entry.Pages.AddRange(oldPages);
                    entry.LastAccessUtcTicks = oldAccess;
                    bool restored = false;
                    try
                    {
                        if (File.Exists(target)) File.Delete(target);
                        if (backup is not null && File.Exists(backup)) File.Move(backup, target);
                        restored = true;
                    }
                    catch { cleanupBackup = false; }
                    if (!restored) entry.Pages.RemoveAll(p => p.PageIndex == pageIndex);
                    throw;
                }
                return target;
            }
            catch
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { }
                throw;
            }
            finally
            {
                try { if (cleanupBackup && backup is not null && File.Exists(backup)) File.Delete(backup); } catch { }
            }
        }
    }

    private void SaveUnsafe(UpscaleCacheEntry entry)
    {
        string dir = EntryDir(entry.Key);
        Directory.CreateDirectory(dir);
        string target = Path.Combine(dir, "manifest.json"), temp = target + ".part-" + Guid.NewGuid().ToString("N");
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(entry, Json);
        try
        {
            File.WriteAllBytes(temp, json);
            File.Move(temp, target, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
        }
    }

    /// <summary>按整条目的最后使用时间做 LRU；本轮活动条目在运行中受保护，结束后再做严格上限回收。</summary>
    public void EnforceLimit(IEnumerable<string>? protectedKeys = null)
    {
        lock (_gate)
        {
            EnsureLoadedUnsafe();
            var keep = protectedKeys is null ? new HashSet<string>() : new HashSet<string>(protectedKeys, StringComparer.Ordinal);
            long total = _entries.Values.Sum(e => e.Pages.Sum(p => p.Bytes));
            if (total <= LimitBytes) return;
            foreach (var e in _entries.Values.Where(e => !keep.Contains(e.Key)).OrderBy(e => e.LastAccessUtcTicks).ToList())
            {
                if (total <= LimitBytes) break;
                long bytes = e.Pages.Sum(p => p.Bytes);
                try
                {
                    Directory.Delete(EntryDir(e.Key), recursive: true);
                    _entries.Remove(e.Key);
                    total -= bytes;
                }
                catch { /* 文件正被读取/锁定：留到下一次回收，不破坏本次可用性。 */ }
            }
        }
    }

    private string StatePath(string scopeKey) => Path.Combine(Root, "state", scopeKey + ".on");
    public bool IsScopeEnabled(string scopeKey)
    {
        lock (_gate)
        {
            try { return scopeKey.Length == 64 && File.Exists(StatePath(scopeKey)); } catch { return false; }
        }
    }

    public void SetScopeEnabled(string scopeKey, bool enabled)
    {
        if (scopeKey.Length != 64 || !scopeKey.All(Uri.IsHexDigit)) throw new ArgumentException("非法范围键", nameof(scopeKey));
        lock (_gate)
        {
            string path = StatePath(scopeKey);
            try
            {
                if (enabled)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    File.WriteAllText(path, "enabled", Encoding.UTF8);
                }
                else if (File.Exists(path)) File.Delete(path);
            }
            catch (Exception ex) { Log.W("AI超分范围开关保存失败：" + ex.Message); }
        }
    }

    public UpscaleCacheStats GetStats()
    {
        lock (_gate)
        {
            EnsureLoadedUnsafe();
            var used = _entries.Values.Where(e => e.Pages.Count > 0).ToList();
            return new UpscaleCacheStats(used.Count, used.Sum(e => e.Pages.Count), used.Sum(e => e.Pages.Sum(p => p.Bytes)), LimitBytes, Root);
        }
    }

    public void ClearAll()
    {
        lock (_gate)
        {
            if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
            _entries.Clear();
            _loaded = true;
            Directory.CreateDirectory(Root);
        }
    }
}

/// <summary>独立于漫画工具的缓存目录定位；默认位于 ToonReader 数据目录内，原件旁永不写缓存。</summary>
public static class UpscaleCacheLocation
{
    public static UpscaleCacheStore CreateDefault() => new(Path.Combine(AppPaths.DataDir, "upscale-cache"));
}
