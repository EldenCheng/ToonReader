using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using ToonReader;

namespace ToonReader.Checks;

internal static partial class CheckProgram
{
    // This suite is opt-in and reads a path supplied at runtime. That path, its title
    // and the real screenshots stay under ignored runs/; no real sample is tracked.
    private static void RunLiveSample(string work, string sample, bool requireDml)
    {
        sample = Path.GetFullPath(sample);
        if (!File.Exists(sample)) throw new FileNotFoundException("live sample is not a file", sample);
        string live = Path.Combine(work, "live-work");
        if (Directory.Exists(live)) Directory.Delete(live, true);
        Directory.CreateDirectory(live);
        string data = Path.Combine(live, "data");
        Directory.CreateDirectory(data);
        Environment.SetEnvironmentVariable("TOONREADER_DATA_DIR", data);
        string log = Path.Combine(live, "live.log");
        Log.Init(log);

        string sourceDir = Path.GetDirectoryName(sample)!;
        string beforeDir = DirectorySignature(sourceDir);
        var beforeSource = FileFingerprint(sample);
        int beforeFailures = _failed;
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        MainWindow? first = null, second = null;
        bool scriptDone = false;
        var metrics = new List<string>();

        first = new MainWindow(RunOptions.Parse(new[] { sample, "--windowed", "--width=1320", "--height=840", "--log=" + log }))
        {
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -24000, Top = -24000, ShowActivated = false,
        };
        first.Loaded += async (_, _) =>
        {
            try
            {
                var canvas = UiCanvas(first);
                Check(await UiWait(() => canvas.IsOpen && UiField<string?>(first, "_sourcePath") == sample && !UiRunning(first) &&
                    UiPageState(first, 0, out int iw, out int ih, out bool ie, out bool ic) && ic && !ie && iw > 0, 15000,
                    "real sample opens and displays its decoded original page"), "real sample original is readable before opt-in");
                Check(!UiEnabled(first) && UiJob(first) is null, "real sample starts with AI off (manual opt-in)");
                Check(UiPageState(first, 0, out int originalW, out int originalH, out _, out _), "original page dimensions were sampled");
                await Task.Delay(150);
                UiSnapshot(first, live, "real-01-idle.png");

                await UiClick(first, UiField<Button>(first, "_upscaleButton"), "real bottom AI button");
                Check(UiEnabled(first) && UiRunning(first) && UiJob(first) is not null, "real click enables and starts the task");
                metrics.Add("phase\ttotal\tready\tnew\tcache\tchapter\ttileDone\ttileTotal\telapsed\testRemain\tprovider");
                UpscaleProgress? running = null, mid = null, terminal = null;
                var sw = Stopwatch.StartNew();
                string midDump = Path.Combine(live, "real-02-running-d3d.png");
                while (sw.ElapsedMilliseconds < 300000)
                {
                    var job = UiJob(first);
                    if (job is { } current)
                    {
                        var p = current.Latest;
                        string row = $"{p.Phase}\t{p.PagesTotal}\t{p.PagesReady}\t{p.PagesNew}\t{p.PagesFromCache}\t{p.CurrentChapterOrdinal}/{p.ChapterCount}\t{p.TileDone}\t{p.TileTotal}\t{p.Elapsed.TotalSeconds:F2}\t{(p.EstimatedRemaining is { } eta ? eta.TotalSeconds.ToString("F2") : "-")}\t{p.ProviderName}";
                        if (metrics.Count == 0 || metrics[^1] != row) metrics.Add(row);
                        if (p.Phase == UpscaleJobPhase.Running && p.ProviderName.Length > 0)
                        {
                            running ??= p;
                            if (mid is null && p.PagesReady >= 1 && p.PagesReady < p.PagesTotal && p.Elapsed > TimeSpan.Zero)
                            {
                                mid = p;
                                UiRequestD3DDump(first, midDump);
                                UiSnapshot(first, live, "real-02-running.png");
                                var waitDump = Stopwatch.StartNew();
                                while (!File.Exists(midDump) && waitDump.ElapsedMilliseconds < 3000) await Task.Delay(30);
                            }
                        }
                        if (p.Phase is UpscaleJobPhase.Completed or UpscaleJobPhase.Cancelled or UpscaleJobPhase.Failed)
                        {
                            terminal = p;
                            break;
                        }
                    }
                    await Task.Delay(180);
                }
                Check(running is not null && running.Elapsed > TimeSpan.Zero, "real task visibly entered Running with measured elapsed time");
                Check(terminal is { Phase: UpscaleJobPhase.Completed }, "real single-archive task completed all pages");
                if (terminal is not { Phase: UpscaleJobPhase.Completed }) throw new InvalidOperationException("live sample did not complete");
                int total = terminal.PagesTotal;
                Check(total > 1, "real sample contains multiple pages");
                Check(terminal.PagesReady == total && terminal.PagesNew == total && terminal.PagesFromCache == 0,
                    "real task committed every page of this archive to a fresh isolated cache");
                Check(terminal.Elapsed > TimeSpan.Zero && terminal.TileTotal > 0 && terminal.TileDone == terminal.TileTotal,
                    "real terminal snapshot carries elapsed time and the final tile count");
                if (requireDml)
                {
                    Check(!terminal.FallbackOccurred && terminal.ProviderName == "DirectML", "real inference ran on DirectML without fallback");
                }
                metrics.Add($"TERMINAL\t{terminal.Phase}\ttotal={total}\tnew={terminal.PagesNew}\tready={terminal.PagesReady}\telapsed={terminal.Elapsed.TotalSeconds:F2}s\tprovider={terminal.ProviderName}\tfallback={terminal.FallbackOccurred}");
                if (mid is not null) Check(File.Exists(midDump), "real mid-run D3D backbuffer snapshot was captured");
                var completedJob = UiJob(first)!;
                Check(UiEnabled(first) && !UiRunning(first) && UiPrefix(first) == total && UiSlider(first).Maximum == 1,
                    "real completed task keeps display enabled and unlocks only the now-complete book range");
                Check(UiTitle(first).Text.Contains("完成") && UiDetail(first).Text.Contains($"本次新处理 {total} 页"),
                    "real completion card reports completion and per-run work");
                Check(await UiWait(() => UiPageState(first, 0, out int ew, out int eh, out bool ee, out bool ec) && ec && ee && ew > originalW,
                    15000, "real first enhanced page decodes after its durable commit"), "real first committed page is rendered at 2x while AI is enabled");
                var cache = new UpscaleCacheStore();
                var stats = cache.GetStats();
                Check(stats.Pages == total && stats.Entries >= 1 && stats.Bytes > 0 && stats.Bytes <= 2L * 1024 * 1024 * 1024 && stats.LimitBytes == 2L * 1024 * 1024 * 1024,
                    "real persisted cache contains one JPEG per page and respects the default 2GB bound");
                Check(Path.GetFullPath(cache.Root).StartsWith(Path.GetFullPath(data) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase),
                    "real cache is in the isolated application data directory, not beside the source");
                string scopeKey = UiField<string>(first, "_upscaleScopeKey")!;
                Check(cache.IsScopeEnabled(scopeKey), "real manual opt-in is remembered per source");
                Check(FileFingerprint(sample) == beforeSource && DirectorySignature(sourceDir) == beforeDir,
                    "real task left original archive and source directory unchanged");

                canvas.JumpToPage(total - 1);
                Check(await UiWait(() => UiPageState(first, total - 1, out _, out _, out bool le, out bool lc) && lc && le, 15000,
                    "real final page decodes as enhanced after prefix is complete"), "real task makes its final page readable as enhanced");
                UiSnapshot(first, live, "real-03-completed.png");
                string finalDump = Path.Combine(live, "real-03-completed-d3d.png");
                UiRequestD3DDump(first, finalDump);
                var waitFinal = Stopwatch.StartNew();
                while (!File.Exists(finalDump) && waitFinal.ElapsedMilliseconds < 3000) await Task.Delay(30);
                Check(File.Exists(finalDump), "real completed D3D backbuffer snapshot was captured");

                var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                first.Closed += (_, _) => closed.TrySetResult();
                if (UiWorker(first) is { } worker) await worker;
                first.Close();
                await Task.WhenAny(closed.Task, Task.Delay(15000));
                Check(closed.Task.IsCompleted && !first.IsVisible, "real first window closed cleanly after the durable completion");
                var afterClose = cache.GetStats();
                Check(afterClose.Pages == total && afterClose.Bytes == stats.Bytes, "real page cache stays reusable after closing the window");

                second = new MainWindow(RunOptions.Parse(new[] { sample, "--windowed", "--width=1320", "--height=840", "--log=" + log }))
                {
                    WindowStartupLocation = WindowStartupLocation.Manual, Left = -24000, Top = -24000, ShowActivated = false,
                };
                second.Show();
                var canvas2 = UiCanvas(second);
                Check(await UiWait(() => canvas2.IsOpen && UiField<string?>(second, "_sourcePath") == sample &&
                    UiJob(second) is { Latest.Phase: UpscaleJobPhase.Completed } && !UiRunning(second) && UiEnabled(second), 20000,
                    "real reopened source auto-resumes into completed cache"), "real completed marker auto-resumes without a click");
                var reused = UiJob(second)!.Latest;
                Check(reused.PagesFromCache == total && reused.PagesNew == 0 && reused.PagesReady == total && reused.ProviderName != "DirectML",
                    "real reopen reused all pages and performed no inference");
                canvas2.JumpToPage(total - 1);
                int reopenedW = 0;
                Check(await UiWait(() => UiPageState(second, total - 1, out reopenedW, out _, out bool re, out bool rc) && rc && re && reopenedW > originalW, 15000,
                    "real cached last page reaches enhanced display after reopen"), "real persistent cache decodes to enhanced pixels on reopen");
                var afterReuse = cache.GetStats();
                Check(afterReuse.Pages == total && afterReuse.Bytes == stats.Bytes, "real reuse did not rewrite or grow cached JPEGs");
                UiSnapshot(second, live, "real-04-cache-reopen.png");
                metrics.Add($"REOPEN\tphase=Completed\ttotal={reused.PagesTotal}\tfromCache={reused.PagesFromCache}\tnew={reused.PagesNew}\tlastW={reopenedW}\torigW={originalW}");
                scriptDone = true;
            }
            catch (Exception ex)
            {
                Check(false, "live sample automation script threw: " + ex.GetType().Name + ": " + ex.Message);
                Log.W("live sample UI automation exception " + ex);
            }
            finally
            {
                try
                {
                    if (first is not null && first.IsVisible)
                    {
                        if (UiRunning(first)) first.Close();
                        await UiWait(() => !first.IsVisible, 30000, "cleanup closes first live window");
                        if (UiWorker(first) is { } w) { try { await w; } catch { } }
                    }
                    if (second is not null && second.IsVisible) second.Close();
                    app.Shutdown();
                }
                catch (Exception ex) { Log.W("live sample cleanup exception " + ex); }
            }
        };
        try
        {
            app.Run(first);
            Check(scriptDone, "live sample automation completed its intentional first close and real reopen");
            Check(FileFingerprint(sample) == beforeSource && DirectorySignature(sourceDir) == beforeDir,
                "real source stayed bit-for-bit identical and no adjacent file was created through reopen");
            Check(Directory.GetFiles(sourceDir, "*.jpg", SearchOption.TopDirectoryOnly).Length == 0 && Directory.GetFiles(sourceDir, "*.png", SearchOption.TopDirectoryOnly).Length == 0,
                "real source folder has no generated sidecar JPEG/PNG");
            string logText = "";
            if (File.Exists(log))
                using (var fs = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var sr = new StreamReader(fs))
                    logText = sr.ReadToEnd();
            Check(!logText.Contains("AI超分任务失败") && !logText.Contains("AI 超分后台包装异常") && !logText.Contains("live sample UI automation exception") && !logText.Contains("渲染异常"),
                "real task log contains no job/background/render/automation exception");
            if (requireDml) Check(!logText.Contains("回退 CPU"), "real DirectML run did not log a CPU fallback");
            File.WriteAllLines(Path.Combine(live, "metrics.txt"), metrics);
            foreach (var line in metrics) Console.WriteLine(line);
            Console.WriteLine("Privacy-preserving live run summary:");
            var final = new UpscaleCacheStore().GetStats();
            Console.WriteLine($"pages={final.Pages} entries={final.Entries} cacheBytes={final.Bytes} defaultLimitBytes={final.LimitBytes} sourceUnchanged={FileFingerprint(sample) == beforeSource}");
            Console.WriteLine("Live log and real screenshots remain under the ignored test work directory.");
            Console.WriteLine("Live checks passed/failed: " + (_failed - beforeFailures));
        }
        catch (Exception ex)
        {
            Console.WriteLine("FATAL live runner: " + ex.GetType().Name + ": " + ex.Message);
            _failed++;
            try { app.Shutdown(); } catch { }
        }
    }

    private static (long Length, long Mtime, string Hash) FileFingerprint(string path)
    {
        var fi = new FileInfo(path);
        return (fi.Length, fi.LastWriteTimeUtc.Ticks, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))));
    }

    private static string DirectorySignature(string dir)
    {
        var sb = new StringBuilder();
        foreach (string entry in Directory.EnumerateFileSystemEntries(dir).OrderBy(s => s, StringComparer.Ordinal))
        {
            var fi = new FileInfo(entry);
            sb.Append(fi.Name).Append('\t').Append(fi.Attributes).Append('\t').Append(fi.Exists ? fi.Length : -1)
                .Append('\t').Append(fi.LastWriteTimeUtc.Ticks).Append('\n');
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }
}
