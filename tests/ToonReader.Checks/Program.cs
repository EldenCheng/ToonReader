using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ToonReader;

namespace ToonReader.Checks;

internal static partial class CheckProgram
{
    private static int _passed, _failed;
    private static string _work = "";
    private static bool _requireDml;

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            _work = Path.GetFullPath(argValue(args, "--work") ?? Path.Combine("runs", "upscalecheck"));
            _requireDml = args.Contains("--require-dml");
            string? liveSample = argValue(args, "--live-readonly");
            var root = Path.GetFullPath(Path.Combine(Environment.CurrentDirectory, "runs", "upscalecheck"));
            if (!_work.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("test work dir must be under runs/upscalecheck");
            string work = Path.Combine(_work, "check-work");
            if (Directory.Exists(work)) Directory.Delete(work, recursive: true);
            Directory.CreateDirectory(work);
            if (liveSample is not null)
            {
                Section("real user-supplied sample: read-only, interactive WPF -> DML -> disk cache -> reopen");
                RunLiveSample(work, liveSample, _requireDml);
                Console.WriteLine($"RESULT passed={_passed} failed={_failed}");
                return _failed == 0 ? 0 : 1;
            }
            Console.WriteLine($"ToonReader automated checks; work={work}; requireDml={_requireDml}");
            Section("model, codec and persistent bounded cache");
            TestModelAndCodec(Path.Combine(work, "codec"));
            TestCache(Path.Combine(work, "cache"));
            TestNavigationLimit();
            Section("decode pipeline: enhanced swap, corrupt fallback, disable");
            TestDecodePipeline(Path.Combine(work, "decode"));
            TestDecodeFailureRetainsNewRevision(Path.Combine(work, "decode-revision"));
            Section("adaptive backend fallback (constructor failure)");
            TestAdaptiveInitFallback();
            Section("book job: DirectML, time, tile/page progress, early availability");
            TestBookJob(Path.Combine(work, "book"));
            Section("direct ZIP scope and cancellation/resume");
            TestZipCancel(Path.Combine(work, "zip"));
            Section("per-chapter fingerprint invalidation / decoder failure preservation");
            TestCorruptPageResume(Path.Combine(work, "broken"));
            Section("runtime DirectML fallback, transient CPU error preserves page and resumes");
            TestRuntimeFallback(Path.Combine(work, "fallback"));
            if (args.Contains("--ui"))
            {
                Section("real MainWindow WPF/D3D end-to-end user flow");
                RunUiSuite(work, _requireDml);
            }
            Console.WriteLine($"RESULT passed={_passed} failed={_failed}");
            return _failed == 0 ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.WriteLine("FATAL " + ex);
            return 1;
        }
    }

    private static string? argValue(string[] args, string key)
    {
        int at = Array.IndexOf(args, key);
        return at >= 0 && at + 1 < args.Length ? args[at + 1] : null;
    }
    private static void Section(string s) => Console.WriteLine("== " + s);
    private static void Check(bool ok, string name)
    {
        if (ok) { _passed++; return; }
        _failed++;
        Console.WriteLine("FAIL " + name);
    }
    private static void Eq<T>(T actual, T expected, string name) => Check(EqualityComparer<T>.Default.Equals(actual, expected), $"{name} actual={actual} expected={expected}");

    private static byte[] PngGray(int w, int h)
    {
        var px = new byte[w * h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                px[y * w + x] = (byte)((x * 7 + y * 11 + ((x * 13) ^ (y * 5))) & 255);
        var source = BitmapSource.Create(w, h, 96, 96, PixelFormats.Gray8, null, px, w);
        source.Freeze();
        return Encode(source, new PngBitmapEncoder());
    }

    private static byte[] PngColor(int w, int h)
    {
        int stride = w * 3;
        var px = new byte[stride * h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int at = y * stride + x * 3;
                px[at] = (byte)((x * 5 + y * 3) & 255);
                px[at + 1] = (byte)((x * 2 + y * 7 + 37) & 255);
                px[at + 2] = (byte)((x * 13 ^ y * 9) & 255);
            }
        var source = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgr24, null, px, stride);
        source.Freeze();
        return Encode(source, new PngBitmapEncoder());
    }

    private static byte[] Encode(BitmapSource source, BitmapEncoder encoder)
    {
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return ms.ToArray();
    }

    private static byte[] Png2xColor(byte[] original)
    {
        var decoded = UpscaleImageCodec.Decode(new MemoryStream(original));
        Check(!decoded.IsGray && decoded.Channels == 3, "color fixture stays RGB after WIC decode");
        int w = decoded.Width * 2, h = decoded.Height * 2, stride = w * 3;
        var px = new byte[stride * h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int s = ((y / 2) * decoded.Width + x / 2) * 3;
                int d = y * stride + x * 3;
                px[d] = decoded.Data[s]; px[d + 1] = decoded.Data[s + 1]; px[d + 2] = decoded.Data[s + 2];
            }
        return Encode(BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgr24, null, px, stride), new PngBitmapEncoder());
    }

    private static void TestModelAndCodec(string dir)
    {
        Directory.CreateDirectory(dir);
        byte[] model = UpscaleModelInfo.LoadVerifiedModel();
        Eq(model.Length, 16_734_898, "embedded model length");
        Eq(Convert.ToHexString(SHA256.HashData(model)).ToLowerInvariant(), UpscaleModelInfo.ModelSha256, "embedded model hash");
        byte[] gray = PngGray(80, 60), color = PngColor(80, 60);
        var g = UpscaleImageCodec.Decode(new MemoryStream(gray));
        Check(g.IsGray && g.Channels == 1 && g.Width == 80 && g.Height == 60, "Gray8 PNG decodes as one-channel gray");
        byte[] gj = UpscaleImageCodec.EncodeJpeg(g.Data, g.Width, g.Height, true);
        var gr = UpscaleImageCodec.Decode(new MemoryStream(gj));
        Check(gr.IsGray && gr.Width == 80 && gr.Height == 60 && gj.Length > 100, "gray result encodes to valid JPEG bytes");
        var c = UpscaleImageCodec.Decode(new MemoryStream(color));
        Check(!c.IsGray && c.Channels == 3 && c.Width == 80 && c.Height == 60, "RGB PNG decodes as three-channel RGB");
        byte[] cj = UpscaleImageCodec.EncodeJpeg(c.Data, c.Width, c.Height, false);
        var cr = UpscaleImageCodec.Decode(new MemoryStream(cj));
        Check(!cr.IsGray && cr.Channels == 3 && cj.Length > 100, "color result encodes to valid JPEG bytes");
        File.WriteAllBytes(Path.Combine(dir, "color.png"), color);
        File.WriteAllBytes(Path.Combine(dir, "color.jpg"), cj);
    }

    private static void TestCache(string dir)
    {
        Directory.CreateDirectory(dir);
        string source = Path.Combine(dir, "source.bin");
        File.WriteAllBytes(source, new byte[] { 1, 2, 3, 4 });
        string fp = UpscaleSourceFingerprint.Of(source);
        string fp2 = UpscaleSourceFingerprint.Of(source);
        Eq(fp, fp2, "fingerprint stable without source changes");
        File.SetLastWriteTimeUtc(source, DateTime.UtcNow.AddMinutes(3));
        Check(fp != UpscaleSourceFingerprint.Of(source), "fingerprint changes with source mtime");
        string root = Path.Combine(dir, "appdata", "upscale-cache");
        var store = new UpscaleCacheStore(root, 8L * 1024 * 1024);
        string scope = UpscaleCacheStore.ScopeKey(source, fp);
        Eq(scope.Length, 64, "scope key is opaque SHA256");
        Check(!store.IsScopeEnabled(scope), "scope defaults off");
        store.SetScopeEnabled(scope, true);
        Check(new UpscaleCacheStore(root).IsScopeEnabled(scope), "scope enabled marker persists");
        store.SetScopeEnabled(scope, false);
        Check(!store.IsScopeEnabled(scope), "scope marker can be disabled");
        var entry = store.GetOrOpenEntry(source, fp);
        byte[] one = new byte[10_000];
        for (int i = 0; i < one.Length; i++) one[i] = (byte)(i ^ 0x5A);
        string page = store.CommitPage(entry, 0, 420, 300, false, one, 1.25, "DirectML");
        Check(File.Exists(page) && page.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase), "page committed below app cache root, not source dir");
        Check(!Directory.EnumerateFiles(dir, "*.jpg", SearchOption.TopDirectoryOnly).Any(), "no adjacent JPEG beside source");
        Eq(store.GetStats().Pages, 1, "stats page count after commit");
        var reopened = new UpscaleCacheStore(root, 8L * 1024 * 1024);
        Check(reopened.TryGetPagePath(reopened.GetOrOpenEntry(source, fp), 0, out string p2) && p2 == page, "page path is reusable after store reopen");
        byte[] original = File.ReadAllBytes(page);
        File.AppendAllText(page, "x");
        Check(!reopened.TryGetPagePath(reopened.GetOrOpenEntry(source, fp), 0, out _), "length-mismatched cache page rejected");
        File.WriteAllBytes(page, original);
        Check(reopened.TryGetPagePath(reopened.GetOrOpenEntry(source, fp), 0, out _), "restored cache page accepted again");
        Eq(reopened.SnapshotPages(reopened.GetOrOpenEntry(source, fp))[0].ProcessSeconds, 1.25, "cache keeps measured processing time");

        // A page is not committed until both its JPEG and manifest are durable. Simulate a manifest
        // write/share failure while the previous manifest and page are still on disk.
        string failRoot = Path.Combine(dir, "manifest-failure");
        var rollback = new UpscaleCacheStore(failRoot, 8L * 1024 * 1024);
        var rd = rollback.GetOrOpenEntry(source, fp);
        string stablePage = rollback.CommitPage(rd, 0, 420, 300, false, one, 1.25, "DirectML");
        string manifest = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(stablePage)!)!, "manifest.json");
        byte[] replacement = Enumerable.Repeat((byte)0x33, 20_000).ToArray();
        bool failed;
        using (var hold = new FileStream(manifest, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            failed = false;
            try { rollback.CommitPage(rd, 0, 420, 300, false, replacement, 2.0, "CPU"); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { failed = true; }
            Check(failed, "manifest share failure makes page replacement fail rather than report a commit");
            Check(rollback.TryGetPagePath(rd, 0, out string stillStable) && stillStable == stablePage &&
                File.ReadAllBytes(stablePage).AsSpan().SequenceEqual(one) && rollback.SnapshotPages(rd).Count == 1 &&
                rollback.SnapshotPages(rd)[0].Bytes == one.Length, "failed manifest update rolls back both old bytes and in-memory record");
            failed = false;
            try { rollback.CommitPage(rd, 1, 420, 300, false, replacement, 2.0, "CPU"); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { failed = true; }
            Check(failed && !rollback.TryGetPagePath(rd, 1, out _) && rollback.SnapshotPages(rd).Count == 1 &&
                !File.Exists(Path.Combine(Path.GetDirectoryName(stablePage)!, "000002.jpg")), "uncommitted new page is removed when manifest cannot be saved");
        }
        var afterFailure = new UpscaleCacheStore(failRoot, 8L * 1024 * 1024);
        Check(afterFailure.GetStats().Pages == 1 && afterFailure.TryGetPagePath(afterFailure.GetOrOpenEntry(source, fp), 0, out _),
            "reopened cache still has the previous durable page after failed commit");
        var rd2 = rollback.GetOrOpenEntry(source, fp);
        Check(rollback.CommitPage(rd2, 1, 420, 300, false, replacement, 2.0, "CPU") == Path.Combine(Path.GetDirectoryName(stablePage)!, "000002.jpg"),
            "new page commits normally once manifest storage is writable again");
        var afterRetry = new UpscaleCacheStore(failRoot, 8L * 1024 * 1024);
        Check(afterRetry.GetStats().Pages == 2 && afterRetry.TryGetPagePath(afterRetry.GetOrOpenEntry(source, fp), 0, out _) &&
            afterRetry.TryGetPagePath(afterRetry.GetOrOpenEntry(source, fp), 1, out _), "both old and retried pages persist after reopen");

        string lruRoot = Path.Combine(dir, "lru");
        const long lruLimit = 1024 * 1024;
        var lru = new UpscaleCacheStore(lruRoot, lruLimit);
        var a = lru.GetOrOpenEntry(Path.Combine(dir, "a.bin"), "fa");
        lru.CommitPage(a, 0, 16, 16, false, Enumerable.Repeat((byte)1, 600_000).ToArray(), 0.1, "CPU");
        Thread.Sleep(30);
        var b = lru.GetOrOpenEntry(Path.Combine(dir, "b.bin"), "fb");
        lru.CommitPage(b, 0, 16, 16, false, Enumerable.Repeat((byte)2, 500_000).ToArray(), 0.1, "CPU");
        lru.EnforceLimit(new[] { b.Key });
        Check(lru.TryGetPagePath(b, 0, out _) && !lru.TryGetPagePath(a, 0, out _), "LRU protects active entry and evicts old entry");
        Eq(lru.GetStats().Bytes, 500_000L, "bounded cache bytes after protected reclaim");
        Thread.Sleep(30);
        var a2 = lru.GetOrOpenEntry(Path.Combine(dir, "a.bin"), "fa");
        lru.CommitPage(a2, 0, 16, 16, false, Enumerable.Repeat((byte)3, 600_000).ToArray(), 0.1, "CPU");
        Check(lru.GetStats().Bytes == 1_100_000, "protected entries may temporarily exceed limit while task active");
        lru.EnforceLimit(); // a2 is now most recently used; b is oldest
        Check(lru.GetStats().Bytes <= lruLimit && lru.TryGetPagePath(a2, 0, out _) && !lru.TryGetPagePath(b, 0, out _), "strict final reclaim honors LRU and byte limit");
        Check(lru.TryGetPagePath(a2, 0, out string a2Path) && File.Exists(a2Path), "retained LRU entry path exists before clear");
        lru.ClearAll();
        Eq(lru.GetStats().Pages, 0, "ClearAll removes derived pages");
        Check(Directory.Exists(lruRoot) && !File.Exists(a2Path) && Directory.EnumerateFiles(lruRoot, "*", SearchOption.AllDirectories).Count() == 0,
            "ClearAll keeps an empty cache root and removes derived files");
    }

    private static void TestNavigationLimit()
    {
        Eq(ReaderCanvas.UpscaleNavigationLimitForPrefix(8, 0), -2, "no processed pages blocks slider jump");
        Eq(ReaderCanvas.UpscaleNavigationLimitForPrefix(8, 1), 0, "one processed page only allows page 0");
        Eq(ReaderCanvas.UpscaleNavigationLimitForPrefix(8, 3), 2, "processed prefix three pages allows max index 2");
        Eq(ReaderCanvas.UpscaleNavigationLimitForPrefix(8, 8), -1, "full processed content lifts restriction");
        Eq(ReaderCanvas.UpscaleNavigationLimitForPrefix(8, 20), -1, "stale oversized prefix cannot allow beyond full content");
    }

    private sealed class MemoryProvider : IPageProvider
    {
        private readonly byte[] _png;
        public MemoryProvider(byte[] png, string source) { _png = png; SourcePath = source; Pages = new[] { "page" }; Title = "synthetic"; }
        public string SourcePath { get; }
        public IReadOnlyList<string> Pages { get; }
        public string? Title { get; }
        public Stream OpenPage(int index) => new MemoryStream(_png, writable: false);
        public void Dispose() { }
    }

    private sealed class FailOnceBlockingProvider : IPageProvider
    {
        private readonly byte[] _png;
        private readonly ManualResetEventSlim _entered = new(false), _release = new(false);
        private int _calls;
        public FailOnceBlockingProvider(byte[] png, string source) { _png = png; SourcePath = source; Pages = new[] { "page" }; Title = "synthetic"; }
        public string SourcePath { get; }
        public IReadOnlyList<string> Pages { get; }
        public string? Title { get; }
        public int Calls => Volatile.Read(ref _calls);
        public bool WaitUntilEntered(int ms) => _entered.Wait(ms);
        public void Release() => _release.Set();
        public Stream OpenPage(int index)
        {
            if (Interlocked.Increment(ref _calls) == 1)
            {
                _entered.Set();
                _release.Wait(5000);
                throw new IOException("simulated transient WIC failure");
            }
            return new MemoryStream(_png, writable: false);
        }
        public void Dispose() { _entered.Dispose(); _release.Dispose(); }
    }

    private static void TestDecodeFailureRetainsNewRevision(string dir)
    {
        Directory.CreateDirectory(dir);
        byte[] original = PngColor(80, 60);
        var provider = new FailOnceBlockingProvider(original, Path.Combine(dir, "blocked.cbz"));
        var store = new PageStore();
        store.BuildFrom(new[] { provider.Pages[0] });
        using var pipeline = new DecodePipeline(provider, store, () => new DecodePipeline.ViewInfo(0, 0, 10000), 0, _ => null);
        pipeline.Start();
        Check(provider.WaitUntilEntered(5000), "first decode attempt reached failing provider");
        lock (store.Gate) store.Pages[0].DecodeRevision++; // user re-enabled/readied page while failed attempt was in flight
        provider.Release();
        bool retried = WaitUntil(() =>
        {
            lock (store.Gate)
            {
                var p = store.Pages[0];
                return p.Decoded && !p.Failed && p.DecodeRevision == p.DecodedRevision && p.W == 80 && !p.IsEnhanced;
            }
        }, 10000);
        Check(retried && provider.Calls >= 2, "new revision arriving during decode exception is retried, not lost");
    }

    private static void TestDecodePipeline(string dir)
    {
        Directory.CreateDirectory(dir);
        byte[] original = PngColor(80, 60);
        File.WriteAllBytes(Path.Combine(dir, "original.png"), original);
        File.WriteAllBytes(Path.Combine(dir, "enhanced.png"), Png2xColor(original));
        string enhanced = Path.Combine(dir, "enhanced.png");
        string corrupt = Path.Combine(dir, "corrupt.jpg");
        File.WriteAllBytes(corrupt, new byte[] { 0xff, 0xd8, 1, 2, 3, 4, 0xff, 0xd9 });
        string? selected = corrupt;
        var provider = new MemoryProvider(original, Path.Combine(dir, "not-an-archive.cbz"));
        var store = new PageStore();
        store.BuildFrom(new[] { provider.Pages[0] });
        using var pipeline = new DecodePipeline(provider, store, () => new DecodePipeline.ViewInfo(0, 0, 10000), 0, _ => selected);
        pipeline.Start();
        bool Corners(out int w, out int h, out bool enh)
        {
            lock (store.Gate)
            {
                var p = store.Pages[0];
                w = p.W; h = p.H; enh = p.IsEnhanced;
                return p.Decoded && p.DecodeRevision == p.DecodedRevision;
            }
        }
        Check(WaitUntil(() => Corners(out int w, out int h, out bool e) && w == 80 && h == 60 && !e, 15000), "corrupt enhanced cache falls back to original pixels");
        selected = enhanced;
        lock (store.Gate) store.Pages[0].DecodeRevision++;
        Check(WaitUntil(() => Corners(out int w, out int h, out bool e) && w == 160 && h == 120 && e, 15000), "valid enhanced cache replaces page at 2x size");
        selected = null;
        lock (store.Gate) store.Pages[0].DecodeRevision++;
        Check(WaitUntil(() => Corners(out int w, out int h, out bool e) && w == 80 && h == 60 && !e, 15000), "turning display off restores original without stale decode overwrite");
        using var decoded = File.OpenRead(enhanced);
        var source = UpscaleImageCodec.Decode(decoded);
        Check(source.IsGray == false && source.Channels == 3, "decode fixture enhanced file is color");
    }

    private static bool WaitUntil(Func<bool> condition, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (condition()) return true;
            Thread.Sleep(30);
        }
        return condition();
    }

    private sealed class StubCpuBackend : IUpscaleBackend
    {
        public UpscalePixelsResult Upscale(SourcePixels src, Action<int, int>? tileProgress, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            tileProgress?.Invoke(1, 1);
            return new UpscalePixelsResult(src.Width * 2, src.Height * 2, src.IsGray,
                new byte[src.Width * 2 * src.Height * 2 * (src.IsGray ? 1 : 3)]);
        }
        public void Dispose() { }
    }

    private sealed class FaultBackend : IUpscaleBackend
    {
        public UpscalePixelsResult Upscale(SourcePixels src, Action<int, int>? tileProgress, CancellationToken token) =>
            throw new InvalidOperationException("simulated DirectML device loss");
        public void Dispose() { }
    }

    private sealed class FailAfterFirstCpuBackend : IUpscaleBackend
    {
        private readonly UpscaleInference _real;
        private int _calls;
        public FailAfterFirstCpuBackend(UpscaleInference real) => _real = real;
        public UpscalePixelsResult Upscale(SourcePixels src, Action<int, int>? tileProgress, CancellationToken token)
        {
            _calls++;
            if (_calls == 2) throw new InvalidOperationException("simulated transient CPU error on second page");
            return _real.Upscale(src, tileProgress, token);
        }
        public void Dispose() => _real.Dispose();
    }

    private static void TestAdaptiveInitFallback()
    {
        byte[] model = UpscaleModelInfo.LoadVerifiedModel();
        int calls = 0;
        string notice = "";
        using var adaptive = new AdaptiveUpscaler(model)
        {
            FallbackNotice = s => notice = s,
            BackendFactory = direct =>
            {
                calls++;
                if (direct) throw new InvalidOperationException("simulated DirectML initialization failure");
                return new StubCpuBackend();
            }
        };
        adaptive.Prepare(CancellationToken.None);
        Eq(calls, 2, "DML init exception triggers exactly one CPU backend creation");
        Check(adaptive.FallbackOccurred && adaptive.ProviderName == "CPU", "constructor fallback reports CPU provider and occurred flag");
        Check(notice.Contains("DirectML") && adaptive.FallbackMessage.Contains("simulated"), "fallback is observable to the task UI callback");
        var src = new SourcePixels(2, 2, 1, new byte[4]);
        var result = adaptive.Upscale(src, null, CancellationToken.None);
        Check(result.Width == 4 && result.Height == 4 && result.IsGray && calls == 2, "fallback backend continues inference without retrying DirectML");
    }

    private static string FixtureBook(string dir, int chapterCount = 2)
    {
        Directory.CreateDirectory(dir);
        for (int ch = 1; ch <= chapterCount; ch++)
        {
            string cd = Path.Combine(dir, $"第{ch}话");
            Directory.CreateDirectory(cd);
            int pages = ch == 1 ? 2 : 1;
            for (int p = 1; p <= pages; p++)
                File.WriteAllBytes(Path.Combine(cd, $"{p:000}.png"), (ch + p) % 2 == 0 ? PngGray(420, 300) : PngColor(420, 300));
        }
        return dir;
    }

    private static void TestBookJob(string dir)
    {
        FixtureBook(dir);
        var before = SnapshotSource(dir);
        string cacheRoot = Path.Combine(PathDir(dir), "book-cache");
        var store = new UpscaleCacheStore(cacheRoot, 100L * 1024 * 1024);
        UpscaleJob MakeJob() => new(dir, null, 3, store);
        var job = MakeJob();
        var progress = new List<UpscaleProgress>();
        bool early = false, tilePartial = false, positiveTimes = false, etaSeen = false, chapterOrder = true;
        int lastChapter = 0;
        var sw = Stopwatch.StartNew();
        job.Run(CancellationToken.None, p =>
        {
            progress.Add(p);
            if (p.Phase == UpscaleJobPhase.Running && p.TileTotal > 1 && p.TileDone > 0 && p.TileDone < p.TileTotal) tilePartial = true;
            if (p.Phase == UpscaleJobPhase.Running && p.PagesNew == 1 && p.PagesReady == 1 && p.PagesTotal == 3 &&
                job.GetReadyPath(0) is string ready && File.Exists(ready)) early = true;
            if (p.CurrentChapterOrdinal > 0 && p.CurrentChapterOrdinal < lastChapter) chapterOrder = false;
            if (p.CurrentChapterOrdinal > 0) lastChapter = p.CurrentChapterOrdinal;
            if (p.Phase == UpscaleJobPhase.Running && p.CurrentPageElapsed.TotalMilliseconds > 0 && p.Elapsed.TotalSeconds > 0) positiveTimes = true;
            if (p.Phase == UpscaleJobPhase.Running && p.EstimatedRemaining is not null) etaSeen = true;
        });
        sw.Stop();
        var final = progress[^1];
        Check(progress.Any(p => p.Phase == UpscaleJobPhase.Preparing) && progress.Any(p => p.Phase == UpscaleJobPhase.LoadingModel), "job reports preparing and model loading phases");
        Eq(final.Phase, UpscaleJobPhase.Completed, "multi-chapter book completes");
        Eq(final.PagesTotal, 3, "whole book total pages");
        Eq(final.ChapterCount, 2, "whole book real chapter count");
        Check(final.IsBook, "directory book is processed chapter by chapter");
        Eq(final.PagesNew, 3, "all 3 pages newly inferred");
        Eq(final.PagesFromCache, 0, "first run no cached pages");
        Eq(final.PagesReady, 3, "all 3 pages ready");
        Eq(final.AllowedPrefixPages, 3, "full ready prefix allows all pages");
        Check(early, "first committed page is readable while later pages still pending");
        Check(tilePartial && progress.Any(p => p.TileTotal > 1), "per-page tile progress reported");
        Check(positiveTimes && final.Elapsed.TotalSeconds > 1 && sw.Elapsed.TotalSeconds > 1, "elapsed time and per-page elapsed reported and measured");
        Check(etaSeen, "ETA reported after measured page while running");
        Check(chapterOrder && progress.Any(p => p.CurrentChapterOrdinal == 1) && progress.Any(p => p.CurrentChapterOrdinal == 2), "chapter 1 precedes chapter 2 without interleaving");
        if (job.IsFallback)
        {
            Check(_requireDml ? false : true, "DirectML unavailable; fallback path recorded (rerun with --require-dml to enforce GPU)");
            Eq(final.ProviderName, "CPU", "fallback completion reports CPU");
        }
        else
        {
            Eq(final.ProviderName, "DirectML", "native GPU path reports DirectML");
            Check(final.FallbackOccurred == false, "no unexpected fallback on DirectML run");
        }
        Check(Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Count() == before.Count, "no files created next to originals");
        Check(SameSnapshot(before, SnapshotSource(dir)), "originals unchanged: bytes, length and mtime");
        var st = store.GetStats();
        Eq(st.Pages, 3, "three pages persisted after job");
        Check(st.Bytes > 1000 && st.Entries == 2, "two chapter cache entries with real JPEG bytes");
        for (int i = 0; i < 3; i++) Check(job.GetReadyPath(i) is string q && File.Exists(q), $"committed page {i} path exists immediately");
        Check(cacheRoot.StartsWith(_work, StringComparison.OrdinalIgnoreCase) && !cacheRoot.StartsWith(dir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase),
            "cache stays in app data fixture, outside source tree");

        // Reopen process/store simulation: no inference, all paths hit local cache.
        var store2 = new UpscaleCacheStore(cacheRoot, 100L * 1024 * 1024);
        var job2 = new UpscaleJob(dir, null, 3, store2);
        var p2 = new List<UpscaleProgress>();
        job2.Run(CancellationToken.None, p2.Add);
        Check(p2.All(p => p.Phase != UpscaleJobPhase.LoadingModel && p.Phase != UpscaleJobPhase.Running), "all-cached reopen does not reload model or infer");
        Eq(p2[^1].Phase, UpscaleJobPhase.Completed, "reopen completes from cache");
        Eq(p2[^1].PagesNew, 0, "reopen infers no pages");
        Eq(p2[^1].PagesFromCache, 3, "reopen reuses all pages");
        Check(p2[^1].AllowedPrefixPages == 3 && p2[^1].Elapsed < TimeSpan.FromSeconds(10), "reopen prefix is ready without warmup delay");
        for (int i = 0; i < 3; i++) Check(job2.GetReadyPath(i) is string q2 && File.Exists(q2), $"cached page {i} available after reopen");

        // Only the touched chapter is invalidated; the untouched chapter remains reusable.
        File.SetLastWriteTimeUtc(Path.Combine(dir, "第1话", "001.png"), DateTime.UtcNow.AddMinutes(5));
        var job3 = new UpscaleJob(dir, null, 3, store2);
        var p3 = new List<UpscaleProgress>();
        job3.Run(CancellationToken.None, p3.Add);
        Eq(p3[^1].Phase, UpscaleJobPhase.Completed, "changed chapter recovers and completes");
        Eq(p3[^1].PagesFromCache, 1, "unchanged chapter cache reused after other chapter mtime changed");
        Eq(p3[^1].PagesNew, 2, "only touched chapter's two pages reinferred");
        Check(!job3.IsFallback || !_requireDml, "changed chapter GPU result");
    }

    private static void TestZipCancel(string dir)
    {
        Directory.CreateDirectory(dir);
        string zip = Path.Combine(dir, "single.zip");
        using (var z = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            for (int i = 1; i <= 3; i++)
            {
                using var s = z.CreateEntry($"{i:000}.png", CompressionLevel.Fastest).Open();
                byte[] png = i == 2 ? PngColor(420, 300) : PngGray(420, 300);
                s.Write(png);
            }
        }
        using (var direct = PageSourceFactory.Open(zip))
        {
            Check(direct is not BookProvider, "direct ZIP is single-file provider");
            var plan = UpscalePlan.FromProvider(direct, direct.Pages.Count);
            Check(!plan.IsBook && plan.Chapters.Count == 1 && plan.TotalPages == 3, "direct ZIP plan covers only this archive");
            Check(plan.Chapters[0].SourcePath.Equals(zip, StringComparison.OrdinalIgnoreCase), "ZIP plan source is the archive itself, not neighboring files");
        }
        var before = SnapshotSource(dir);
        string cacheRoot = Path.Combine(PathDir(dir), "zip-cache");
        var store = new UpscaleCacheStore(cacheRoot, 100L * 1024 * 1024);
        var cts = new CancellationTokenSource();
        var job = new UpscaleJob(zip, null, 3, store);
        var p = new List<UpscaleProgress>();
        job.Run(cts.Token, s =>
        {
            p.Add(s);
            if (s.Phase == UpscaleJobPhase.Running && s.PagesNew == 1) cts.Cancel();
        });
        Eq(p[^1].Phase, UpscaleJobPhase.Cancelled, "cancel during later page stops task");
        Eq(p[^1].PagesNew, 1, "only completed page kept after cancel");
        Eq(p[^1].PagesReady, 1, "exactly one ready page remains");
        Eq(p[^1].AllowedPrefixPages, 1, "navigation prefix stops at completed page");
        Check(job.GetReadyPath(0) is string first && File.Exists(first), "completed page survives cancellation");
        Check(job.GetReadyPath(1) is null && job.GetReadyPath(2) is null, "unprocessed pages fall back to original");
        Eq(store.GetStats().Pages, 1, "cache manifest retains only committed page");
        Check(SameSnapshot(before, SnapshotSource(dir)), "cancellation left ZIP bytes and mtime unchanged");

        var resume = new UpscaleJob(zip, null, 3, store);
        var r = new List<UpscaleProgress>();
        resume.Run(CancellationToken.None, r.Add);
        Eq(r[^1].Phase, UpscaleJobPhase.Completed, "resume after cancellation completes");
        Eq(r[^1].PagesFromCache, 1, "resume reuses cancelled run's completed page");
        Eq(r[^1].PagesNew, 2, "resume only processes remaining pages");
        Check(resume.GetReadyPath(0) is not null && resume.GetReadyPath(1) is not null && resume.GetReadyPath(2) is not null, "all pages ready after resume");

        var preCancelled = new CancellationTokenSource();
        preCancelled.Cancel();
        var noop = new UpscaleJob(zip, null, 3, store);
        var np = new List<UpscaleProgress>();
        noop.Run(preCancelled.Token, np.Add);
        Eq(np[^1].Phase, UpscaleJobPhase.Cancelled, "pre-cancelled task reports Cancelled without opening model");
        Eq(np[^1].PagesFromCache, 0, "pre-cancel exits before cache scan/inference");
    }

    private static void TestCorruptPageResume(string dir)
    {
        Directory.CreateDirectory(dir);
        string p1 = Path.Combine(dir, "001.png"), p2 = Path.Combine(dir, "002.png"), p3 = Path.Combine(dir, "003.png");
        byte[] good1 = PngGray(200, 140), good2 = PngGray(200, 140), good3 = PngGray(200, 140);
        File.WriteAllBytes(p1, good1); File.WriteAllBytes(p2, new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9 }); File.WriteAllBytes(p3, good3);
        string cacheRoot = Path.Combine(PathDir(dir), "broken-cache");
        var store = new UpscaleCacheStore(cacheRoot, 100L * 1024 * 1024);
        var job = new UpscaleJob(dir, null, 3, store);
        var p = new List<UpscaleProgress>();
        job.Run(CancellationToken.None, p.Add);
        Eq(p[^1].Phase, UpscaleJobPhase.Failed, "bad source page stops job with error phase");
        Eq(p[^1].PagesNew, 1, "page before decode failure stays committed");
        Eq(p[^1].PagesReady, 1, "failed page does not reduce ready count");
        Eq(p[^1].AllowedPrefixPages, 1, "slider cannot jump over failed gap");
        Check(job.GetReadyPath(0) is string ok0 && File.Exists(ok0) && job.GetReadyPath(1) is null, "completed page kept, missing page available to original reader");
        Check(p[^1].Message.Contains("处理中断"), "user-visible failure message reports interruption");
        Eq(store.GetStats().Pages, 1, "manifest retains completed page after failure");
        File.WriteAllBytes(p2, good2);
        var retry = new UpscaleJob(dir, null, 3, store);
        var rp = new List<UpscaleProgress>();
        retry.Run(CancellationToken.None, rp.Add);
        Eq(rp[^1].Phase, UpscaleJobPhase.Completed, "retry after repairing page completes");
        Eq(rp[^1].PagesFromCache, 0, "modified source chapter invalidates its old derived pages");
        Eq(rp[^1].PagesNew, 3, "repaired chapter regenerated under new fingerprint");
        Check(retry.GetReadyPath(2) is not null, "page after repaired gap becomes readable on retry");
    }

    private static void TestRuntimeFallback(string dir)
    {
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "001.png"), PngGray(160, 120));
        File.WriteAllBytes(Path.Combine(dir, "002.png"), PngGray(160, 120));
        string cacheRoot = Path.Combine(PathDir(dir), "fallback-cache");
        var store = new UpscaleCacheStore(cacheRoot, 100L * 1024 * 1024);
        var job = new UpscaleJob(dir, null, 2, store)
        {
            TestBackendFactory = direct => direct ? new FaultBackend() : new FailAfterFirstCpuBackend(new UpscaleInference(UpscaleModelInfo.LoadVerifiedModel(), false))
        };
        var p = new List<UpscaleProgress>();
        job.Run(CancellationToken.None, p.Add);
        Check(p.Any(s => s.Phase == UpscaleJobPhase.Running && s.FallbackOccurred && s.ProviderName == "CPU" && s.Message.Contains("DirectML")),
            "runtime device exception is reported to progress UI as automatic CPU fallback");
        Check(job.IsFallback && p[^1].FallbackOccurred, "job records runtime fallback");
        Eq(p[^1].Phase, UpscaleJobPhase.Failed, "later transient CPU failure stops remaining pages");
        Eq(p[^1].ProviderName, "CPU", "final provider is CPU after runtime fallback");
        Eq(p[^1].PagesNew, 1, "first CPU-fallback page remains committed on later failure");
        Check(job.GetReadyPath(0) is string file && File.Exists(file) && job.GetReadyPath(1) is null, "CPU fallback page available, failed page falls back to original");
        var st = store.GetStats();
        Check(st.Pages == 1 && st.Bytes > 100, "CPU fallback output preserved in same bounded cache after failure");
        var retry = new UpscaleJob(dir, null, 2, store);
        var rp = new List<UpscaleProgress>();
        retry.Run(CancellationToken.None, rp.Add);
        Eq(rp[^1].Phase, UpscaleJobPhase.Completed, "retry from failure completes without redoing saved page");
        Eq(rp[^1].PagesFromCache, 1, "retry reuses page committed before transient failure");
        Eq(rp[^1].PagesNew, 1, "retry infers only failed/missing page");
        Check(retry.GetReadyPath(1) is string second && File.Exists(second), "missing page becomes ready after retry");
    }

    private static string PathDir(string dir) => Directory.GetParent(dir)!.FullName;

    private static Dictionary<string, (long Length, long Mtime, string Hash)> SnapshotSource(string dir)
    {
        var result = new Dictionary<string, (long, long, string)>(StringComparer.OrdinalIgnoreCase);
        foreach (string f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
        {
            var fi = new FileInfo(f);
            result[Path.GetRelativePath(dir, f)] = (fi.Length, fi.LastWriteTimeUtc.Ticks, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f))));
        }
        return result;
    }

    private static bool SameSnapshot(Dictionary<string, (long Length, long Mtime, string Hash)> a,
        Dictionary<string, (long Length, long Mtime, string Hash)> b)
    {
        if (a.Count != b.Count) return false;
        foreach (var kv in a)
            if (!b.TryGetValue(kv.Key, out var v) || v != kv.Value) return false;
        return true;
    }
}
