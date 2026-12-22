using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Threading;
using ToonReader;

namespace ToonReader.Checks;

internal static partial class CheckProgram
{
    private const BindingFlags UiFlags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    private static object? UiRaw(object target, string name)
    {
        for (var t = target.GetType(); t is not null; t = t.BaseType)
        {
            var f = t.GetField(name, UiFlags);
            if (f is not null) return f.GetValue(target);
        }
        throw new MissingFieldException(target.GetType().Name, name);
    }

    private static T UiField<T>(object target, string name) => (T)UiRaw(target, name)!;
    private static void UiSet(object target, string name, object? value)
    {
        for (var t = target.GetType(); t is not null; t = t.BaseType)
        {
            var f = t.GetField(name, UiFlags);
            if (f is not null) { f.SetValue(target, value); return; }
        }
        throw new MissingFieldException(target.GetType().Name, name);
    }
    private static object? UiCall(object target, string name, params object?[] args)
    {
        var methods = target.GetType().GetMethods(UiFlags).Where(m => m.Name == name && m.GetParameters().Length == args.Length).ToArray();
        if (methods.Length == 0) throw new MissingMethodException(target.GetType().Name, name);
        try { return methods[0].Invoke(target, args); }
        catch (TargetInvocationException ex) { throw ex.InnerException ?? ex; }
    }

    private static ReaderCanvas UiCanvas(MainWindow w) => UiField<ReaderCanvas>(w, "_canvas");
    private static Slider UiSlider(MainWindow w) => UiField<Slider>(w, "_progressSlider");
    private static Task? UiWorker(MainWindow w) => UiField<Task?>(w, "_upscaleWorker");
    private static UpscaleJob? UiJob(MainWindow w) => UiField<UpscaleJob?>(w, "_upscaleJob");
    private static bool UiEnabled(MainWindow w) => UiField<bool>(w, "_upscaleEnabled");
    private static bool UiRunning(MainWindow w) => UiField<bool>(w, "_upscaleRunning");
    private static int UiPrefix(MainWindow w) => UiField<int>(w, "_upscaleAllowedPrefix");
    private static Border UiCard(MainWindow w) => UiField<Border>(w, "_upscaleCard");
    private static TextBlock UiDetail(MainWindow w) => UiField<TextBlock>(w, "_upscaleCardDetail");
    private static TextBlock UiTitle(MainWindow w) => UiField<TextBlock>(w, "_upscaleCardTitle");
    private static Button? UiButton(MainWindow w, string text) =>
        UiField<StackPanel>(w, "_upscaleCardButtons").Children.OfType<Button>().FirstOrDefault(b => Equals(b.Content, text));
    private static bool UiPageState(MainWindow w, int page, out int width, out int height, out bool enhanced, out bool current)
    {
        var store = UiField<PageStore>(UiCanvas(w), "_store");
        lock (store.Gate)
        {
            var p = store.Pages[page];
            width = p.W; height = p.H; enhanced = p.IsEnhanced;
            current = p.Decoded && !p.Failed && p.DecodeRevision == p.DecodedRevision;
            return current;
        }
    }

    private static async Task<bool> UiWait(Func<bool> condition, int timeoutMs, string name)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            try { if (condition()) return true; } catch { }
            await Task.Delay(35);
        }
        bool ok = false;
        try { ok = condition(); } catch { }
        if (!ok) Check(false, name + $" (timed out after {timeoutMs}ms)");
        return ok;
    }

    private static async Task<bool> UiClick(MainWindow w, Button? button, string where)
    {
        bool enabled = button is not null && button.IsEnabled;
        Check(enabled, $"{where}: button exists and is enabled");
        if (!enabled) return false;
        var peer = new ButtonAutomationPeer(button!);
        var invoke = (IInvokeProvider)peer.GetPattern(PatternInterface.Invoke);
        invoke.Invoke();
        await Task.Delay(100);
        return true;
    }

    private static bool UiClickMenu(MainWindow w, MenuItem? item, string where)
    {
        bool enabled = item is not null && item.IsEnabled;
        Check(enabled, $"{where}: menu item enabled");
        if (!enabled) return false;
        item!.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, item));
        return true;
    }

    private static void UiSnapshot(MainWindow w, string dir, string name)
    {
        string path = Path.Combine(dir, name);
        UiCall(w, "SaveUiPng", path);
        Check(File.Exists(path) && new FileInfo(path).Length > 500, $"WPF visual snapshot {name} written");
    }

    private static void UiRequestD3DDump(MainWindow w, string path)
    {
        var canvas = UiCanvas(w);
        canvas.DumpPath = path;
        canvas.DumpDesktop = false; // read only this app's diagnostic back buffer
        var clock = UiField<Stopwatch>(canvas, "_clock");
        UiSet(canvas, "_dumped", false); // a live run may take more than one diagnostic frame
        canvas.DumpAtSec = clock.Elapsed.TotalSeconds + 0.05;
    }

    private static string UiBook(string dir, string name, bool freshShape = false)
    {
        string book = Path.Combine(dir, name);
        Directory.CreateDirectory(book);
        for (int ch = 1; ch <= 2; ch++)
        {
            string cd = Path.Combine(book, $"第{ch}话");
            Directory.CreateDirectory(cd);
            for (int page = 1; page <= 2; page++)
            {
                byte[] png = (ch + page) % 2 == 0
                    ? PngColor(ch == 1 ? 420 : 900, ch == 1 ? 300 : 420)
                    : PngGray(ch == 1 ? 420 : 900, ch == 1 ? 300 : 420);
                File.WriteAllBytes(Path.Combine(cd, $"{page:000}.png"), png);
            }
        }
        return book;
    }

    private static string UiZip(string path, int count)
    {
        using var fs = File.Create(path);
        using var z = new ZipArchive(fs, ZipArchiveMode.Create);
        for (int i = 1; i <= count; i++)
        {
            using var s = z.CreateEntry($"{i:000}.png", CompressionLevel.Fastest).Open();
            s.Write(i % 2 == 0 ? PngColor(420, 300) : PngGray(420, 300));
        }
        return path;
    }

    /// <summary>真实 MainWindow + WPF 调度器 + D3DImage 解码管线；不直接调用 UpscaleJob。</summary>
    private static void RunUiSuite(string work, bool requireDml)
    {
        string ui = Path.Combine(work, "ui-work");
        if (Directory.Exists(ui)) Directory.Delete(ui, recursive: true);
        Directory.CreateDirectory(ui);
        string data = Path.Combine(ui, "data");
        Directory.CreateDirectory(data);
        Environment.SetEnvironmentVariable("TOONREADER_DATA_DIR", data);
        int beforeFailures = _failed;
        string log = Path.Combine(ui, "ui.log");
        Log.Init(log);
        string book = UiBook(ui, "synthetic-multichapter");
        string zipDir = Path.Combine(ui, "zip-source");
        Directory.CreateDirectory(zipDir);
        string zip = UiZip(Path.Combine(zipDir, "fresh.zip"), 4);
        var sourceBefore = SnapshotSource(book);
        var zipInfo = new FileInfo(zip);
        var zipOneBefore = new Dictionary<string, (long Length, long Mtime, string Hash)>
        {
            [zipInfo.Name] = (zipInfo.Length, zipInfo.LastWriteTimeUtc.Ticks, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(zip))))
        };

        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var options = RunOptions.Parse(new[] { book, "--windowed", "--width=1320", "--height=840", "--log=" + log });
        var window = new MainWindow(options)
        {
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -24000, Top = -24000, ShowActivated = false,
        };
        bool suiteCompleted = false;
        window.Loaded += async (_, _) =>
        {
            try
            {
                await UiScript(window, ui, data, book, zip, sourceBefore, zipOneBefore, requireDml);
                suiteCompleted = true;
            }
            catch (Exception ex)
            {
                Check(false, "UI automation script threw: " + ex);
                Log.W("UI测试异常 " + ex);
            }
            finally
            {
                try
                {
                    if (window.IsVisible)
                    {
                        if (UiRunning(window)) await Task.Delay(100);
                        var worker = UiWorker(window);
                        window.Close();
                        if (window.IsVisible)
                        {
                            // A canceled close waits for the current tile. In a failed script let it finish.
                            await UiWait(() => !window.IsVisible, 30000, "cleanup closes the window");
                            if (window.IsVisible) window.Hide();
                        }
                        if (worker is not null) { try { await worker; } catch { } }
                    }
                    app.Shutdown();
                }
                catch (Exception ex) { Log.W("UI测试清理异常 " + ex); }
            }
        };
        app.Run(window);
        Check(suiteCompleted, "UI automation script reached its intentional final close");
        string logText = "";
        if (File.Exists(log))
            using (var fs = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var sr = new StreamReader(fs))
                logText = sr.ReadToEnd();
        Check(!logText.Contains("AI 超分后台包装异常"), "no background wrapper exception escaped the UI job");
        Check(!logText.Contains("UI测试异常"), "no exception escaped the UI automation script");
        if (File.Exists(log)) Console.WriteLine("UI log: " + log);
        Console.WriteLine("UI checks passed/failed: " + (_failed - beforeFailures));
    }

    private static async Task UiScript(MainWindow w, string ui, string data, string book, string zip,
        Dictionary<string, (long Length, long Mtime, string Hash)> sourceBefore,
        Dictionary<string, (long Length, long Mtime, string Hash)> zipBefore, bool requireDml)
    {
        var canvas = UiCanvas(w);
        var slider = UiSlider(w);
        Check(await UiWait(() => canvas.IsOpen && UiJob(w) is null && UiField<string?>(w, "_sourcePath") is not null &&
            UiPageState(w, 0, out int ow, out int oh, out bool oe, out bool oc) && oc && !oe, 15000,
            "real window opens the synthetic multi-chapter book"), "reader opened synthetic book");
        Check(!UiEnabled(w), "AI display defaults off for a never-enabled book");
        var button = UiField<Button>(w, "_upscaleButton");
        Eq(button.Content as string, "AI 超分", "bottom button idle label");
        Check(button.IsEnabled, "bottom AI button enabled for open content");
        Check(slider.IsEnabled && slider.Maximum == 1, "slider unrestricted before AI is enabled");
        var menu = UiField<MenuItem>(w, "_upscaleMenuItem");
        Check(menu.IsEnabled && (menu.Header as string ?? "").Contains("开启当前 AI 超分"), "AI menu item available in idle state");
        Check(UiPageState(w, 0, out int origW, out int origH, out bool origEnh, out bool origCur) && origCur && !origEnh && origW == 420 && origH == 300,
            "original first page is displayed by real decode pipeline before AI");
        UiSnapshot(w, ui, "01-idle.png");
        Check(UiClickMenu(w, UiField<MenuItem>(w, "_showUpscaleProgressMenuItem"), "show AI card menu"), "show card menu fired");
        await Task.Delay(100);
        Check(UiCard(w).Visibility == Visibility.Visible && UiTitle(w).Text.Contains("未开启"), "manual card separates idle guidance from running task");
        Check(UiDetail(w).Text.Contains("单个压缩文件") && UiDetail(w).Text.Contains("整本书按真实章节") && UiDetail(w).Text.Contains("有界 LRU"),
            "idle guidance explains scope, on-demand behavior and bounded cache");
        Check(UiButton(w, "开始 AI 超分") is { IsEnabled: true }, "idle card exposes start action");
        UiSnapshot(w, ui, "02-idle-card.png");
        if (UiButton(w, "关闭") is { } closeCard) await UiClick(w, closeCard, "close idle card");
        Check(UiCard(w).Visibility == Visibility.Collapsed && !UiEnabled(w), "closing guidance does not start or enable inference");

        // Start from the real bottom button. While the worker warms up no page is advertised as navigable.
        await UiClick(w, button, "bottom AI button starts manual task");
        Check(UiEnabled(w) && UiRunning(w) && UiJob(w) is not null, "manual click creates an enabled running job");
        Check(canvas.IsUpscaleDisplayEnabled && canvas.ProgressMaxFraction == 0 && !slider.IsEnabled, "before first commit slider is disabled and navigation is blocked");
        Check(UiCard(w).Visibility == Visibility.Visible && (UiTitle(w).Text.Contains("准备中") || UiTitle(w).Text.Contains("加载模型")),
            "starting card first shows preparing/loading before inference");
        Check(UiDetail(w).Text.Contains("整本逐章（2 章）"), "book UI states that it processes two real chapters");
        Check(UiButton(w, "停止并恢复原图") is { IsEnabled: true }, "running card offers stop and restore original");
        UiSnapshot(w, ui, "03-loading.png");
        Check(await UiWait(() => UiJob(w)?.Latest.Phase == UpscaleJobPhase.Running && UiJob(w)!.Latest.CurrentChapterOrdinal == 2 &&
            UiJob(w)!.Latest.PagesReady == 2 && UiJob(w)!.Latest.PagesNew == 2, 30000,
            "catch chapter 1 ready while chapter 2 is still processing"), "mid-run chapter boundary was observable");
        var job = UiJob(w)!;
        var mid = job.Latest;
        Check(UiEnabled(w) && UiRunning(w) && UiPrefix(w) == 2, "mid-run ready prefix is first chapter only");
        Check(UiTitle(w).Text.Contains("AI 超分中") && UiTitle(w).Text.Contains("2/4 页") && UiTitle(w).Text.Contains("已用 "),
            "live card exposes elapsed time and overall page progress");
        Check(UiDetail(w).Text.Contains("正在第 2/2 章"), "chapter ordinal/title is visible in progress card");
        Check(UiDetail(w).Text.Contains("本章 0/2 页") || UiDetail(w).Text.Contains("本章 1/2 页"), "within-chapter page progress is visible");
        Check(UiDetail(w).Text.Contains("分块 ") && UiDetail(w).Text.Contains("本页已用 "), "tile and current-page elapsed progress are visible");
        Check(UiDetail(w).Text.Contains("本次新处理") && UiDetail(w).Text.Contains("预计剩余") == (mid.EstimatedRemaining != null),
            "new/reused page counters and ETA agree with measured job snapshot");
        Check(UiDetail(w).Text.Contains("DirectML") || mid.FallbackOccurred, "running card names the actual inference provider or reports fallback");
        if (requireDml) Check(!mid.FallbackOccurred && mid.ProviderName == "DirectML", "interactive book uses native DirectML path");
        Check(await UiWait(() => UiPageState(w, 0, out int readyW, out int readyH, out bool readyEnh, out bool readyCur) && readyCur && readyEnh && readyW > origW, 5000,
            "first committed page decode reaches enhanced state"), "first committed page was hot-swapped to enhanced pixels while task still runs");
        double limitedMax = canvas.ProgressMaxFraction;
        Check(Math.Abs(limitedMax - 1.0 / 3.0) < 0.0001 && Math.Abs(slider.Maximum - limitedMax) < 0.0001 && slider.IsEnabled && UiPrefix(w) == 2,
            "progress slider maximum maps only the two-page processed prefix of four");
        Check((slider.ToolTip as string ?? "").Contains("已处理前缀 2/4"), "slider tooltip explains the processed-prefix restriction");
        string midDump = Path.Combine(ui, "04-midrun-d3d.png");
        UiRequestD3DDump(w, midDump);
        UiSnapshot(w, ui, "04-midrun.png");
        Check(await UiWait(() => UiJob(w)?.Latest.Phase == UpscaleJobPhase.Running && UiJob(w)!.Latest.PagesReady < 4 && File.Exists(midDump), 15000,
            "mid-run D3D back buffer and visual chrome snapshots captured before completion"), "mid-run snapshots exist");

        // Drive the same ValueChanged path as a mouse drag taking the thumb far beyond the allowed prefix.
        UiSet(w, "_progressDragging", true);
        slider.Value = 0.999;
        Check(slider.Value <= limitedMax + 0.00001, "WPF slider itself clamps a far drag to processed maximum");
        Check(await UiWait(() => canvas.CurrentPageIdx == 1, 3000, "slider jump updates current page on next frame"),
            "slider drag lands at last processed page, never an unprocessed chapter");
        Check(canvas.CurrentPageIdx < 2, "slider drag did not cross into unprocessed chapter");
        canvas.JumpToFraction(1.0); // belt-and-braces: even a stale/out-of-range value is clamped by the canvas.
        Check(await UiWait(() => canvas.CurrentPageIdx == 1, 3000, "canvas clamp is reflected after a frame"),
            "canvas clamps stale fraction after processing-prefix limit");
        UiSet(w, "_progressDragging", false);
        Check(await UiWait(() => UiPageState(w, 1, out _, out _, out bool e, out bool c) && c && e, 10000,
            "second processed page hot-swaps after slider jump to it"), "chapter 1 last page becomes enhanced on navigation");
        Check(canvas.Progress.Label.Contains("AI增强"), "reader progress label marks an enhanced page");
        UiSnapshot(w, ui, "05-midrun-second-page.png");

        Check(await UiWait(() => UiJob(w)?.Latest.Phase == UpscaleJobPhase.Completed && !UiRunning(w), 60000,
            "interactive whole-book task completes"), "whole-book UI task reached Completed");
        var done = UiJob(w)!;
        Check(UiEnabled(w) && UiPrefix(w) == 4 && done.Latest.PagesReady == 4 && done.Latest.PagesNew == 4 && done.Latest.ChapterCount == 2,
            "completion keeps AI enabled with all four pages from two chapters");
        if (requireDml) Check(!done.IsFallback && done.Latest.ProviderName == "DirectML", "completed UI job reports DirectML");
        Check(UiTitle(w).Text.Contains("AI 超分完成") && UiTitle(w).Text.Contains("4/4 页") && UiTitle(w).Text.Contains("用时 "),
            "completion card shows overall ready count and elapsed time");
        Check(UiDetail(w).Text.Contains("本次新处理 4 页") && UiDetail(w).Text.Contains("当前范围内全部页已处理") && UiDetail(w).Text.Contains("2GB"),
            "completion card reports new pages, lifted navigation limit and bounded cache");
        Check((button.Content as string) == "AI 已开启" && slider.IsEnabled && Math.Abs(slider.Maximum - 1) < 0.0001,
            "after completion AI button and full-range progress slider reflect enabled state");
        Check(UiButton(w, "关闭 AI 超分") is { IsEnabled: true } && UiButton(w, "收起") is { IsEnabled: true }, "completed card offers close and collapse");
        var cache = UiField<UpscaleCacheStore>(w, "_upscaleCache");
        string scopeKey = UiField<string>(w, "_upscaleScopeKey")!;
        var st = cache.GetStats();
        Check(st.Pages == 4 && st.Entries == 2 && st.Bytes > 1000 && st.LimitBytes == 2L * 1024 * 1024 * 1024, "real UI job wrote four pages to default-limited two-entry app cache");
        Check(cache.IsScopeEnabled(scopeKey), "manual start persists per-book auto-enable marker");
        Check(st.Root.StartsWith(data, StringComparison.OrdinalIgnoreCase) && !st.Root.StartsWith(book, StringComparison.OrdinalIgnoreCase), "UI cache lives in isolated app data, not next to source");
        Check(SameSnapshot(sourceBefore, SnapshotSource(book)), "whole-book UI processing did not change original page bytes, sizes or mtimes");
        UiSnapshot(w, ui, "06-completed.png");

        // Full range is now usable. Move to last page so disabling can be observed restoring original there.
        UiSet(w, "_progressDragging", true);
        slider.Value = 1.0;
        UiSet(w, "_progressDragging", false);
        Check(await UiWait(() => canvas.CurrentPageIdx == 3, 3000, "full-range slider jump updates page cursor"),
            "slider can reach the final page after the whole book is ready");
        Check(await UiWait(() => UiPageState(w, 3, out int fw, out int fh, out bool fe, out bool fc) && fc && fe && fw > 900, 15000,
            "last chapter page decodes as enhanced on demand"), "final page enhanced after processed-prefix lifts");

        await UiClick(w, button, "bottom button turns AI display off");
        Check(!UiEnabled(w) && !UiRunning(w) && UiJob(w) is null && !canvas.IsUpscaleDisplayEnabled && canvas.ProgressMaxFraction == 1,
            "user close immediately detaches UI job and restores unrestricted original navigation");
        Check(!cache.IsScopeEnabled(scopeKey), "explicit close clears auto-enable marker");
        Check(!UiRunning(w) && slider.Maximum == 1 && slider.IsEnabled && UiCard(w).Visibility == Visibility.Collapsed,
            "after AI off UI hides card, re-enables full slider and shows idle button");
        Eq(button.Content as string, "AI 超分", "bottom button returns to idle after disable");
        Check(await UiWait(() => UiPageState(w, 3, out int ow3, out int oh3, out bool ee, out bool cc) && cc && !ee && ow3 == 900 && oh3 == 420, 15000,
            "live canvas replaces enhanced page with original after AI off"), "visible page returns to original pixels after disable");
        Check(cache.GetStats().Pages == 4 && st.Bytes == cache.GetStats().Bytes, "disabling AI keeps reusable pages intact without corrupting cache");
        UiSnapshot(w, ui, "07-disabled-original.png");

        // Start again with cache only; an immediate all-hit path must not load the model.
        await UiClick(w, button, "restart with all pages cached");
        Check(await UiWait(() => UiJob(w) is { } j && j != done && j.Latest.Phase == UpscaleJobPhase.Completed && !UiRunning(w), 10000,
            "all-cached re-enable completes immediately"), "cached restart completed in UI");
        var cached = UiJob(w)!;
        Check(cached.Latest.PagesNew == 0 && cached.Latest.PagesFromCache == 4 && UiEnabled(w), "UI reports zero inference and four reused pages");
        Check(UiDetail(w).Text.Contains("本次新处理 0 页") && UiDetail(w).Text.Contains("复用缓存 4 页"), "completion card visibly distinguishes cache reuse");
        Check(cache.IsScopeEnabled(scopeKey), "re-enable restores marker");
        Check(await UiWait(() => UiPageState(w, 3, out _, out _, out bool ce, out bool ccur) && ccur && ce, 10000,
            "cached enhanced page hot-swaps again after restart"), "cached enhanced page visible again");

        // Reopening the same source must automatically resume because the per-book marker persisted.
        var oldCompleted = cached;
        w.OpenPath(book);
        Check(await UiWait(() => UiJob(w) is { } auto && auto != oldCompleted && auto.Latest.Phase == UpscaleJobPhase.Completed && !UiRunning(w), 15000,
            "opening previously-enabled book auto-resumes from disk cache"), "same book auto-resumed");
        var autoJob = UiJob(w)!;
        Check(UiEnabled(w) && autoJob.Latest.PagesFromCache == 4 && autoJob.Latest.PagesNew == 0, "auto-resume reuses all four cached pages and needs no inference");
        canvas.JumpToPage(0);
        Check(await UiWait(() => UiPageState(w, 0, out int aw, out int ah, out bool ae, out bool ac) && ac && ae && aw > 420, 15000,
            "auto-resumed first page is enhanced"), "auto-resume displays enhanced pixels");
        Check(cache.IsScopeEnabled(scopeKey), "auto-resume keeps marker set");
        UiSnapshot(w, ui, "08-auto-resume.png");

        // A different content scope starts idle, then manual start on a single ZIP warms up while clear is requested.
        w.OpenPath(zip);
        Check(await UiWait(() => UiJob(w) is null && !UiEnabled(w) && canvas.IsOpen && UiField<string>(w, "_sourcePath") == zip &&
            UiField<List<BookProvider.Chapter>?>(w, "_sourceChapters") is null && UiField<string?>(w, "_upscaleScopeKey") is string freshKey && !cache.IsScopeEnabled(freshKey), 15000,
            "opening a fresh ZIP detaches previous book and starts idle"), "fresh ZIP scope is idle");
        var zipButton = UiField<Button>(w, "_upscaleButton");
        await UiClick(w, zipButton, "start single ZIP task from its bottom button");
        Check(await UiWait(() => UiJob(w) is { } zj && zj.Latest.Phase == UpscaleJobPhase.Running && zj.Latest.PagesNew == 1, 30000,
            "single ZIP has one committed page and continues running"), "single ZIP mid-run reached");
        var zipJob = UiJob(w)!;
        Check(UiDetail(w).Text.Contains("当前单个文件／单章") && !UiDetail(w).Text.Contains("整本逐章"), "single ZIP UI explicitly says only current file is processed");
        Check(zipJob.Latest.IsBook == false && zipJob.Latest.ChapterCount == 1 && zipJob.Latest.PagesTotal == 4, "ZIP task's planned scope is exactly this four-page archive");
        Check(await UiWait(() => UiPageState(w, 0, out _, out _, out bool ze, out bool zc) && zc && ze, 15000,
            "first ZIP page displays enhanced"), "ZIP first page enhanced while running");
        string zipScope = UiField<string>(w, "_upscaleScopeKey")!;
        Check(cache.IsScopeEnabled(zipScope), "manual ZIP task persisted its own source-scoped marker");
        bool clearMenuClicked = UiClickMenu(w, UiField<MenuItem>(w, "_clearUpscaleCacheMenuItem"), "clear AI cache from settings menu while running");
        Check(clearMenuClicked && UiField<bool>(w, "_upscaleClearing"), "clear enters clearing state and synchronously detaches current AI display");
        Check(!UiEnabled(w) && UiJob(w) is null && !canvas.IsUpscaleDisplayEnabled && UiCard(w).Visibility == Visibility.Collapsed,
            "clear immediately cancels and restores original reading view");
        Check(await UiWait(() => !UiField<bool>(w, "_upscaleClearing") && cache.GetStats().Pages == 0, 30000,
            "clear waits for worker and removes cache entries"), "clear finished without racing the worker");
        var zipWorker = UiWorker(w);
        Check(zipWorker is null || zipWorker.IsCompleted, "worker completed before clear returned");
        Check(zipJob.Latest.Phase is UpscaleJobPhase.Cancelled or UpscaleJobPhase.Completed, "old ZIP worker reached terminal state before cache removal");
        Check(cache.GetStats().Bytes == 0 && Directory.Exists(cache.Root) && Directory.EnumerateFiles(cache.Root, "*", SearchOption.AllDirectories).Count() == 0,
            "cache directory is empty after UI clear");
        Check(!cache.IsScopeEnabled(zipScope) && !cache.IsScopeEnabled(scopeKey), "clear removes scope markers so cancelled content cannot auto-rewrite cache");
        Check(UiZipUnchanged(zip, zipBefore) && Directory.GetFiles(Path.GetDirectoryName(zip)!, "*.png").Length == 0,
            "clear and ZIP processing never changed the archive or created adjacent extracted images");
        Check(File.Exists(Path.Combine(data, "library.db")) && File.Exists(Path.Combine(data, "settings.json")),
            "clear leaves library and reading settings intact");
        Check(await UiWait(() => UiJob(w) is null && !UiEnabled(w) && !UiRunning(w), 3000, "after clear UI stays closed"), "cleared AI stays off");
        UiSnapshot(w, ui, "09-cleared.png");

        // Reopen after clear, manually start, and close the whole window during a tile/page.
        w.OpenPath(zip);
        Check(await UiWait(() => canvas.IsOpen && !UiEnabled(w) && UiJob(w) is null && UiField<string>(w, "_sourcePath") == zip, 10000,
            "reopen cleared ZIP remains disabled"), "cleared ZIP reopens disabled");
        await UiClick(w, UiField<Button>(w, "_upscaleButton"), "start again for close-while-running test");
        Check(await UiWait(() => UiJob(w) is { } cj && cj.Latest.Phase == UpscaleJobPhase.Running && cj.Latest.PagesNew >= 1 && UiRunning(w), 30000,
            "close test reaches a committed page while still running"), "close-while-running task reached mid-run");
        var closeJob = UiJob(w)!;
        var closeWorker = UiWorker(w)!;
        Check(await UiWait(() => UiPageState(w, 0, out _, out _, out bool cle, out bool clc) && clc && cle, 10000,
            "page is enhanced before close is requested"), "close test has enhanced pixels before closing");
        w.Close();
        Check(UiField<bool>(w, "_upscaleClosing"), "first close is intercepted while worker is alive");
        Check(w.IsVisible && !w.IsEnabled && w.Title.Contains("正在停止"), "window stays visible with explicit stopping title and disabled input while waiting");
        Check(!UiEnabled(w) && UiJob(w) is null && !canvas.IsUpscaleDisplayEnabled && cache.GetStats().Pages >= 1,
            "close detaches display immediately, leaving committed cache pages intact");
        Check(await UiWait(() => closeWorker.IsCompleted, 30000, "close awaits cancellation of current tile/page"), "worker drained before window allowed to close");
        Check(await UiWait(() => !w.IsVisible, 15000, "window completes the pending close after worker returns"), "close actually completed after cancellation");
        Check(closeJob.Latest.Phase == UpscaleJobPhase.Cancelled || closeJob.Latest.Phase == UpscaleJobPhase.Completed, "job reached terminal state during application close");
        var afterCloseCache = cache.GetStats();
        Check(afterCloseCache.Pages >= 1 && afterCloseCache.Pages == closeJob.Latest.PagesReady, "only committed pages survive close and progress count matches persisted cache");
        Check(UiZipUnchanged(zip, zipBefore), "close/cancel leaves original ZIP bytes and mtime untouched");
    }

    private static bool UiZipUnchanged(string zip, Dictionary<string, (long Length, long Mtime, string Hash)> before)
    {
        var fi = new FileInfo(zip);
        var now = new Dictionary<string, (long Length, long Mtime, string Hash)>
        {
            [fi.Name] = (fi.Length, fi.LastWriteTimeUtc.Ticks, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(zip))))
        };
        return SameSnapshot(before, now);
    }
}
