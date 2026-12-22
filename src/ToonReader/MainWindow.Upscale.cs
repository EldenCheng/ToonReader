using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.IO;

namespace ToonReader;

public sealed partial class MainWindow
{
    // AI 超分 UI 只负责开关、展示快照与任务生命周期；推理/缓存/范围都在 UpscaleJob。
    private readonly UpscaleCacheStore _upscaleCache;
    private Border? _upscaleCard;
    private TextBlock? _upscaleCardTitle;
    private TextBlock? _upscaleCardDetail;
    private ProgressBar? _upscaleProgress;
    private StackPanel? _upscaleCardButtons;
    private Button? _upscaleButton;
    private Button? _settingsClearUpscaleButton;
    private MenuItem? _upscaleMenuItem;
    private MenuItem? _showUpscaleProgressMenuItem;
    private MenuItem? _clearUpscaleCacheMenuItem;
    private UpscaleJob? _upscaleJob;
    private System.Threading.CancellationTokenSource? _upscaleCts;
    private Task? _upscaleWorker;
    private int _upscaleGen;
    private int _upscaleLastReadySeen;
    private int _upscaleAllowedPrefix;
    private bool _upscaleEnabled, _upscaleRunning, _upscaleClearing, _upscaleClosing, _upscaleAllowClose;
    private string? _upscaleScopeKey;
    private string _upscaleCardButtonsKey = "";
    private UpscaleJobPhase _upscaleLastPhase = UpscaleJobPhase.Preparing;

    private void BuildUpscaleCard()
    {
        _upscaleCardTitle = new TextBlock
        {
            Text = "AI 超分",
            Foreground = Brushes.WhiteSmoke,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 8),
        };
        _upscaleProgress = new ProgressBar
        {
            Height = 6,
            Minimum = 0,
            Maximum = 1,
            Margin = new Thickness(0, 0, 0, 8),
            Foreground = new SolidColorBrush(Color.FromRgb(0x67, 0xC7, 0x95)),
            Background = new SolidColorBrush(Color.FromRgb(0x2B, 0x31, 0x3D)),
            Visibility = Visibility.Collapsed,
        };
        _upscaleCardDetail = new TextBlock
        {
            Foreground = new SolidColorBrush(Color.FromRgb(0xD2, 0xD7, 0xDF)),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 19,
            MaxWidth = 350,
        };
        _upscaleCardButtons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 10, 0, 0),
        };
        var stack = new StackPanel { Width = 350 };
        stack.Children.Add(_upscaleCardTitle);
        stack.Children.Add(_upscaleProgress);
        stack.Children.Add(_upscaleCardDetail);
        stack.Children.Add(_upscaleCardButtons);
        _upscaleCard = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xF7, 0x14, 0x16, 0x1C)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x2F, 0x75, 0x5C)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 18, 72),
            Visibility = Visibility.Collapsed,
            Child = stack,
        };
        Panel.SetZIndex(_upscaleCard, 5);
        _stage.Children.Add(_upscaleCard);
        ApplyDarkChrome(stack);
    }

    private static string UpscaleElapsed(TimeSpan time)
    {
        if (time < TimeSpan.Zero) time = TimeSpan.Zero;
        return time.TotalHours >= 1
            ? $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}"
            : $"{time.Minutes:00}:{time.Seconds:00}";
    }

    private void EnsureUpscaleCardButtons(string key)
    {
        if (_upscaleCardButtons is null || key == _upscaleCardButtonsKey) return;
        _upscaleCardButtonsKey = key;
        _upscaleCardButtons.Children.Clear();
        void Add(string text, Action action) => _upscaleCardButtons.Children.Add(PanelCardButton(text, action));
        switch (key)
        {
            case "idle":
                Add("开始 AI 超分", ToggleUpscaleByUser);
                Add("关闭", HideUpscaleCard);
                break;
            case "running":
                Add("停止并恢复原图", DisableUpscaleByUser);
                break;
            case "completed":
                Add("关闭 AI 超分", DisableUpscaleByUser);
                Add("收起", HideUpscaleCard);
                break;
            case "failed":
            case "cancelled":
                Add("重试（续传）", RetryUpscale);
                Add("关闭 AI 超分", DisableUpscaleByUser);
                Add("收起", HideUpscaleCard);
                break;
        }
    }

    private void HideUpscaleCard()
    {
        if (_upscaleCard is not null) _upscaleCard.Visibility = Visibility.Collapsed;
    }

    private void ShowUpscaleCard()
    {
        if (!_canvas.IsOpen || string.IsNullOrWhiteSpace(_sourcePath) || _libraryVisible) return;
        if (_upscaleJob is not null && _upscaleEnabled)
        {
            RenderUpscaleProgress(_upscaleJob.Latest);
        }
        else
        {
            if (_upscaleCardTitle is null || _upscaleCardDetail is null || _upscaleProgress is null) return;
            _upscaleCard!.Visibility = Visibility.Visible;
            _upscaleCardTitle.Text = "AI 超分 · 未开启";
            _upscaleProgress.Visibility = Visibility.Collapsed;
            _upscaleCardDetail.Text =
                "范围由当前打开的内容决定：单个压缩文件只处理该文件；整本书按真实章节逐章处理。\n" +
                "点击“开始 AI 超分”后，在阅读器内按需推理。已完成页自动换装，尚未处理或失败的页始终可读原图。\n" +
                "推理较慢，优先使用 DirectML；异常时自动改用 CPU。可随时停止、换书或关闭应用。\n" +
                "增强 JPEG 只写入应用数据目录的有界 LRU 缓存，不修改原件，不在原件旁保存副本。";
            EnsureUpscaleCardButtons("idle");
        }
        ShowChrome();
    }

    private void RefreshUpscaleMenus()
    {
        bool open = _canvas is not null && _canvas.IsOpen && !string.IsNullOrWhiteSpace(_sourcePath);
        bool allowed = open && !_libraryVisible;
        if (_upscaleButton is not null)
        {
            _upscaleButton.IsEnabled = allowed && !_upscaleClearing;
            _upscaleButton.Content = !_upscaleEnabled ? "AI 超分"
                : _upscaleRunning ? "AI 超分中…"
                : _upscaleLastPhase == UpscaleJobPhase.Failed ? "AI 部分完成" : "AI 已开启";
            _upscaleButton.ToolTip = !_upscaleEnabled
                ? "在当前阅读器内按需 AI 2× 超分；只处理当前打开范围（整本书逐章），可随时停止"
                : _upscaleRunning ? "点击停止本次任务并恢复显示原图；已完成页的本地缓存仍保留"
                : "AI 显示已开启；点击关闭当前增强显示并恢复原图（保留缓存）";
        }
        if (_upscaleMenuItem is not null)
        {
            _upscaleMenuItem.IsEnabled = allowed && !_upscaleClearing;
            _upscaleMenuItem.Header = _upscaleEnabled
                ? (_upscaleRunning ? "停止当前 AI 超分（已完成页保留）" : "关闭当前 AI 超分并恢复原图")
                : "开启当前 AI 超分（单文件或整本逐章）";
        }
        if (_showUpscaleProgressMenuItem is not null) _showUpscaleProgressMenuItem.IsEnabled = allowed;
        if (_clearUpscaleCacheMenuItem is not null) _clearUpscaleCacheMenuItem.IsEnabled = !_upscaleClearing;
        if (_settingsClearUpscaleButton is not null) _settingsClearUpscaleButton.IsEnabled = !_upscaleClearing;
    }

    private void ToggleUpscaleByUser()
    {
        if (_libraryVisible || !_canvas.IsOpen || string.IsNullOrWhiteSpace(_sourcePath)) return;
        if (_upscaleClearing) { ShowToast("正在清除 AI 缓存，请稍候…"); return; }
        if (_upscaleEnabled) DisableUpscaleByUser();
        else BeginUpscaleJob(true);
    }

    private void RetryUpscale()
    {
        if (!_canvas.IsOpen || string.IsNullOrWhiteSpace(_sourcePath)) return;
        if (_upscaleRunning || _upscaleClearing) return;
        BeginUpscaleJob(true);
    }

    /// <summary>打开内容、进书库、关书时调用：取消并脱离旧任务，不写“不再自动开启”标记。</summary>
    private void DetachUpscaleForSourceChange()
    {
        _upscaleGen++;
        var cts = _upscaleCts;
        _upscaleCts = null;
        try { cts?.Cancel(); cts?.Dispose(); } catch { }
        _upscaleEnabled = false;
        _upscaleRunning = false;
        _upscaleJob = null;
        _upscaleScopeKey = null;
        _upscaleLastReadySeen = 0;
        _upscaleLastPhase = UpscaleJobPhase.Preparing;
        _upscaleCardButtonsKey = "";
        try
        {
            _canvas.SetUpscaleResolver(null);
            _canvas.SetUpscaleDisplay(false);
            _canvas.SetUpscaleNavigationLimit(-1);
        }
        catch (Exception ex) { Log.W("脱离 AI 显示失败：" + ex.Message); }
        _upscaleAllowedPrefix = _canvas.IsOpen ? _canvas.PageCount : 0;
        HideUpscaleCard();
        RefreshUpscaleMenus();
        UpdateProgressUi();
    }

    /// <summary>新内容已装到画布后调用：仅当该“模型+源路径+源指纹”被用户开启过才自动恢复。</summary>
    private void OnSourceOpenedForUpscale()
    {
        _upscaleGen++;
        _upscaleEnabled = false;
        _upscaleRunning = false;
        _upscaleJob = null;
        _upscaleLastReadySeen = 0;
        _upscaleLastPhase = UpscaleJobPhase.Preparing;
        _upscaleCardButtonsKey = "";
        _upscaleAllowedPrefix = _canvas.PageCount;
        if (_upscaleCts is not null) { try { _upscaleCts.Cancel(); _upscaleCts.Dispose(); } catch { } _upscaleCts = null; }
        HideUpscaleCard();
        _upscaleScopeKey = null;
        bool resume = false;
        try
        {
            if (!string.IsNullOrWhiteSpace(_sourcePath))
            {
                _upscaleScopeKey = UpscaleCacheStore.ScopeKey(Path.GetFullPath(_sourcePath), _sourceFingerprint);
                resume = _upscaleCache.IsScopeEnabled(_upscaleScopeKey);
            }
        }
        catch (Exception ex) { Log.W("读取 AI 开关标记失败：" + ex.Message); }
        if (resume && !_upscaleClearing) BeginUpscaleJob(false);
        else { RefreshUpscaleMenus(); UpdateProgressUi(); }
    }

    private void BeginUpscaleJob(bool persistMarker)
    {
        if (_upscaleClearing || _upscaleRunning || _canvas is not { IsOpen: true } || string.IsNullOrWhiteSpace(_sourcePath)) return;
        string sourcePath = _sourcePath!;
        try { _upscaleScopeKey ??= UpscaleCacheStore.ScopeKey(Path.GetFullPath(sourcePath), _sourceFingerprint); }
        catch (Exception ex) { Log.W("计算 AI 缓存范围失败：" + ex.Message); ShowToast("无法确定 AI 缓存范围：" + ex.Message, true); return; }
        if (persistMarker)
        {
            try { _upscaleCache.SetScopeEnabled(_upscaleScopeKey, true); }
            catch (Exception ex) { Log.W("保存 AI 自动开启标记失败（本次仍会运行）：" + ex.Message); }
        }
        int gen = ++_upscaleGen;
        _upscaleEnabled = true;
        _upscaleRunning = true;
        _upscaleLastReadySeen = 0;
        _upscaleLastPhase = UpscaleJobPhase.Preparing;
        _upscaleAllowedPrefix = 0;
        _upscaleCardButtonsKey = "";
        var job = new UpscaleJob(sourcePath, _sourceChapters?.ToArray(), _canvas.PageCount, _upscaleCache);
        _upscaleJob = job;
        var previous = _upscaleWorker;
        var cts = new System.Threading.CancellationTokenSource();
        _upscaleCts = cts;
        var token = cts.Token;
        _canvas.SetUpscaleResolver(page => job.GetReadyPath(page));
        _canvas.SetUpscaleDisplay(true);
        _canvas.SetUpscaleNavigationLimit(-2);
        if (_upscaleCard is not null)
        {
            _upscaleCard.Visibility = Visibility.Visible;
            RenderUpscaleProgress(job.Latest);
        }
        RefreshUpscaleMenus();
        UpdateProgressUi();
        ShowChrome();

        _upscaleWorker = Task.Run(async () =>
        {
            try
            {
                // 全局仅允许一个推理任务持有显存：旧任务取消后仍会完成当前分块/释放会话，新任务等它退出再开始。
                if (previous is not null)
                {
                    try { await previous.ConfigureAwait(false); } catch { }
                }
                if (token.IsCancellationRequested) return;
                job.Run(token, p =>
                {
                    try { Dispatcher.BeginInvoke(new Action(() => OnUpscaleProgress(gen, job, p))); }
                    catch { }
                });
            }
            catch (Exception ex) { Log.W("AI 超分后台包装异常：" + ex.Message); }
        });
    }

    private void OnUpscaleProgress(int gen, UpscaleJob job, UpscaleProgress p)
    {
        if (gen != _upscaleGen || !ReferenceEquals(job, _upscaleJob) || !_upscaleEnabled) return;
        _upscaleLastPhase = p.Phase;
        int total = Math.Max(0, p.PagesTotal);
        if (p.PagesReady != _upscaleLastReadySeen)
        {
            bool pruned = p.PagesReady < _upscaleLastReadySeen;
            _upscaleLastReadySeen = p.PagesReady;
            // 增加时只唤醒新提交的页；结束后 LRU 回收可能删掉旧页，此时让所有页重新解析一次，
            // 仍存在的走增强，被回收的由解析器回退原图。不会触发重复推理。
            _canvas.NotifyUpscalePagesReady(pruned ? Enumerable.Range(0, Math.Max(0, p.PagesTotal)) : job.GetReadyPageIndices());
        }
        bool terminal = p.Phase is UpscaleJobPhase.Completed or UpscaleJobPhase.Failed or UpscaleJobPhase.Cancelled;
        if (p.Phase == UpscaleJobPhase.Cancelled)
        {
            _upscaleEnabled = false;
            _upscaleAllowedPrefix = _canvas.PageCount;
            _canvas.SetUpscaleDisplay(false);
            _canvas.SetUpscaleResolver(null);
            _canvas.SetUpscaleNavigationLimit(-1);
        }
        else
        {
            _upscaleAllowedPrefix = p.AllowedPrefixPages;
            int limit = ReaderCanvas.UpscaleNavigationLimitForPrefix(total, _upscaleAllowedPrefix);
            _canvas.SetUpscaleNavigationLimit(limit);
        }
        if (terminal)
        {
            _upscaleRunning = false;
            var c = _upscaleCts;
            _upscaleCts = null;
            try { c?.Dispose(); } catch { }
        }
        RenderUpscaleProgress(p, job, job.Elapsed, job.CurrentPageElapsed);
        RefreshUpscaleMenus();
        UpdateProgressUi();
        if (terminal && _settingsOpen) RefreshSettingsRows();
    }

    private void UpdateUpscaleClock()
    {
        if (!_upscaleRunning || _upscaleJob is null || _upscaleCard?.Visibility != Visibility.Visible) return;
        RenderUpscaleProgress(_upscaleJob.Latest, _upscaleJob, _upscaleJob.Elapsed, _upscaleJob.CurrentPageElapsed);
    }

    private void RenderUpscaleProgress(UpscaleProgress p, UpscaleJob? job = null, TimeSpan? liveElapsed = null, TimeSpan? livePageElapsed = null)
    {
        if (_upscaleCard is null || _upscaleCardTitle is null || _upscaleCardDetail is null || _upscaleProgress is null) return;
        _upscaleCard.Visibility = Visibility.Visible;
        int total = Math.Max(0, p.PagesTotal);
        TimeSpan elapsed = liveElapsed ?? p.Elapsed;
        string elapsedText = UpscaleElapsed(elapsed);
        string scope = p.IsBook ? $"整本逐章（{p.ChapterCount} 章）" : "当前单个文件／单章";
        string device = p.ProviderName;
        if (p.FallbackOccurred) device = p.ProviderName == "CPU" ? "CPU（DirectML 异常后自动回退）" : p.ProviderName;

        var lines = new List<string>();
        bool runningPhase = p.Phase is UpscaleJobPhase.Preparing or UpscaleJobPhase.LoadingModel or UpscaleJobPhase.Running;
        _upscaleProgress.Visibility = Visibility.Visible;
        _upscaleProgress.Maximum = Math.Max(1, total);
        if (p.Phase == UpscaleJobPhase.Running || p.Phase == UpscaleJobPhase.Completed || p.Phase == UpscaleJobPhase.Failed)
        {
            double value = p.PagesReady;
            if (p.Phase == UpscaleJobPhase.Running && p.TileTotal > 0 && p.TileDone < p.TileTotal)
                value += Math.Clamp(p.TileDone / (double)p.TileTotal, 0, 0.995);
            _upscaleProgress.IsIndeterminate = p.Phase == UpscaleJobPhase.Failed && total == 0;
            _upscaleProgress.Value = Math.Clamp(value, 0, Math.Max(1, total));
        }
        else if (p.PagesReady > 0)
        {
            _upscaleProgress.IsIndeterminate = false;
            _upscaleProgress.Value = Math.Clamp(p.PagesReady, 0, Math.Max(1, total));
        }
        else
        {
            _upscaleProgress.IsIndeterminate = true;
            _upscaleProgress.Value = 0;
        }

        switch (p.Phase)
        {
            case UpscaleJobPhase.Preparing:
                _upscaleCardTitle!.Text = $"AI 超分 · 准备中 · 已用 {elapsedText}";
                lines.Add($"范围：{scope} · 设备：{device}");
                if (p.PagesFromCache > 0) lines.Add($"本地缓存命中 {p.PagesFromCache}/{total} 页；已命中页会在原图与增强页之间自动换装。");
                lines.Add(p.Message);
                lines.Add("只读处理当前打开的内容；未处理页保持原图。首次开启若需等待上一任务释放推理设备，会显示在此阶段。");
                EnsureUpscaleCardButtons("running");
                break;
            case UpscaleJobPhase.LoadingModel:
                _upscaleCardTitle!.Text = $"AI 超分 · 加载模型/热身 · 已用 {elapsedText}";
                lines.Add($"范围：{scope} · 设备：{device}");
                if (p.PagesFromCache > 0) lines.Add($"本地缓存命中 {p.PagesFromCache}/{total} 页；已完成页可立即阅读。");
                lines.Add(p.Message);
                lines.Add("首次载入模型可能需数秒。推理使用 DirectML，初始化/运行异常会自动改用 CPU；期间仍可阅读原图或停止任务。");
                EnsureUpscaleCardButtons("running");
                break;
            case UpscaleJobPhase.Running:
                _upscaleCardTitle!.Text = $"AI 超分中 · 已用 {elapsedText} · {p.PagesReady}/{total} 页";
                lines.Add($"范围：{scope} · 设备：{device}");
                if (p.CurrentChapterOrdinal > 0)
                {
                    string label = string.IsNullOrWhiteSpace(p.CurrentChapterLabel) ? "" : $"：{p.CurrentChapterLabel}";
                    lines.Add($"正在第 {p.CurrentChapterOrdinal}/{Math.Max(1, p.ChapterCount)} 章{label}");
                    lines.Add($"本章 {p.CurrentChapterPagesDone}/{p.CurrentChapterPagesTotal} 页 · 当前为全书第 {Math.Max(0, p.CurrentPageIndex) + 1}/{total} 页");
                }
                else lines.Add("正在准备章节范围…");
                string pageClock = livePageElapsed.HasValue ? livePageElapsed.Value.TotalSeconds.ToString("F1") : p.CurrentPageElapsed.TotalSeconds.ToString("F1");
                string tile = p.TileTotal > 0 ? $" · 分块 {p.TileDone}/{p.TileTotal}" : " · 等待读取当前页";
                lines.Add($"本页已用 {pageClock} 秒{tile}");
                lines.Add($"本次新处理 {p.PagesNew} 页 · 复用缓存 {p.PagesFromCache} 页");
                if (p.AveragePageSeconds is double avg && p.EstimatedRemaining is TimeSpan eta)
                    lines.Add($"最近每页约 {avg:F1} 秒 · 预计剩余 ≈ {UpscaleElapsed(eta)}（随设备与页大小变化）");
                else if (p.FallbackOccurred)
                    lines.Add("CPU 回退后正在重试当前页，完成本页后按 CPU 实测速度重新估算剩余时间。");
                else lines.Add("首次热身中，完成第一页后估算剩余时间。");
                if (p.FallbackOccurred) lines.Add(p.Message);
                lines.Add("可直接阅读：已提交页自动换装；处理中、尚未处理或失败的页保持原图。");
                EnsureUpscaleCardButtons("running");
                break;
            case UpscaleJobPhase.Completed:
                _upscaleCardTitle!.Text = $"AI 超分完成 · {p.PagesReady}/{total} 页 · 用时 {elapsedText}";
                lines.Add($"范围：{scope} · 设备：{device}");
                lines.Add($"本次新处理 {p.PagesNew} 页 · 复用缓存 {p.PagesFromCache} 页");
                lines.Add(p.Message);
                if (p.AllowedPrefixPages < total)
                    lines.Add($"缓存上限保护后，连续可跳范围为前 {p.AllowedPrefixPages} 页；被回收或缺失的页自动回退原图。");
                else lines.Add("当前范围内全部页已处理，进度条可跳到任意页。");
                if (p.FallbackOccurred) lines.Add("DirectML 未能使用，本次由 CPU 回退完成。");
                lines.Add("增强 JPEG 已保存在应用数据目录（默认上限 2GB，LRU）；不修改原件，不在原件旁生成第二套漫画。");
                EnsureUpscaleCardButtons("completed");
                break;
            case UpscaleJobPhase.Failed:
                _upscaleCardTitle!.Text = $"AI 超分中断 · 已保留 {p.PagesReady}/{total} 页 · 已用 {elapsedText}";
                lines.Add($"范围：{scope} · 设备：{device}");
                lines.Add($"本次新处理 {p.PagesNew} 页 · 复用缓存 {p.PagesFromCache} 页");
                lines.Add(p.Message);
                lines.Add($"可跳已处理前缀 {p.AllowedPrefixPages} 页；缺失页、失败页及尚未处理页继续显示原图。");
                lines.Add("点击“重试（续传）”只补缺失页，已完成页和原图不会被删除。");
                EnsureUpscaleCardButtons("failed");
                break;
            case UpscaleJobPhase.Cancelled:
                _upscaleCardTitle!.Text = $"AI 超分已取消 · 已完成 {p.PagesReady}/{total} 页 · 已用 {elapsedText}";
                lines.Add(p.Message);
                lines.Add("当前显示已回退原图；已经提交的页保留在本地缓存，重新开启可复用。");
                EnsureUpscaleCardButtons("cancelled");
                break;
        }
        _upscaleCardDetail!.Text = string.Join("\n", lines);
        if (job is not null && p.Phase == UpscaleJobPhase.Running) _upscaleLastPhase = UpscaleJobPhase.Running;
    }

    private void DisableUpscaleByUser()
    {
        if (!_canvas.IsOpen) return;
        bool had = _upscaleEnabled || _upscaleJob is not null;
        string? scope = _upscaleScopeKey;
        _upscaleGen++;
        var cts = _upscaleCts;
        _upscaleCts = null;
        try { cts?.Cancel(); cts?.Dispose(); } catch { }
        _upscaleEnabled = false;
        _upscaleRunning = false;
        _upscaleJob = null;
        _upscaleLastPhase = UpscaleJobPhase.Preparing;
        _upscaleLastReadySeen = 0;
        _upscaleAllowedPrefix = _canvas.PageCount;
        try
        {
            _canvas.SetUpscaleResolver(null);
            _canvas.SetUpscaleDisplay(false);
            _canvas.SetUpscaleNavigationLimit(-1);
            if (scope is not null) _upscaleCache.SetScopeEnabled(scope, false);
        }
        catch (Exception ex) { Log.W("关闭 AI 超分失败：" + ex.Message); }
        HideUpscaleCard();
        RefreshUpscaleMenus();
        UpdateProgressUi();
        if (had) ShowToast("已停止 AI 超分并恢复原图；已完成页保留在本地缓存");
        if (_settingsOpen) RefreshSettingsRows();
    }

    private async void ClearUpscaleCache()
    {
        if (_upscaleClearing) return;
        _upscaleClearing = true;
        string? oldScope = _upscaleScopeKey;
        DetachUpscaleForSourceChange();
        Task worker = _upscaleWorker ?? Task.CompletedTask;
        RefreshUpscaleMenus();
        ShowToast("正在停止 AI 任务并清除增强缓存…");
        long freed = 0;
        string error = "";
        try
        {
            await Task.Run(async () =>
            {
                try { await worker.ConfigureAwait(false); } catch { }
                var stats = _upscaleCache.GetStats();
                freed = stats.Bytes;
                _upscaleCache.ClearAll();
                // 清空后当前内容仍保持关闭；显式写一次关闭标记，避免其他已开范围被意外重新启动。
                if (oldScope is not null) _upscaleCache.SetScopeEnabled(oldScope, false);
            });
        }
        catch (Exception ex) { error = ex.Message; Log.W("清除 AI 缓存失败：" + ex); }
        _upscaleClearing = false;
        RefreshUpscaleMenus();
        UpdateProgressUi();
        if (_settingsOpen) RefreshSettingsRows();
        if (error.Length > 0) ShowToast("清除 AI 缓存失败：" + error, true);
        else ShowToast($"已清除 AI 增强缓存（{FormatBytes(freed)}）；原件与其他阅读数据未改动");
    }

    /// <summary>关闭窗口时先取消并等当前分块/会话释放完，避免旧 worker 在缓存清除/退出后继续写盘。</summary>
    private bool PrepareUpscaleClose(System.ComponentModel.CancelEventArgs e)
    {
        if (_upscaleAllowClose) return true;
        var worker = _upscaleWorker;
        if (worker is null || worker.IsCompleted)
        {
            DetachUpscaleForSourceChange();
            return true;
        }
        if (_upscaleClosing)
        {
            e.Cancel = true;
            return false;
        }
        DetachUpscaleForSourceChange();
        _upscaleClosing = true;
        e.Cancel = true;
        IsEnabled = false;
        Title = "正在停止 AI 推理并退出…";
        _ = Task.Run(async () =>
        {
            try { await worker.ConfigureAwait(false); } catch { }
            try
            {
                _ = Dispatcher.BeginInvoke(new Action(() =>
                {
                    _upscaleAllowClose = true;
                    Close();
                }));
            }
            catch { }
        });
        return false;
    }

    private string UpscaleSettingsStatus()
    {
        if (!_upscaleEnabled || _upscaleJob is null)
            return _canvas.IsOpen ? "当前内容未开启" : "未打开内容";
        return _upscaleRunning ? $"{_upscaleJob.Latest.ProviderName} 处理中，已用 {UpscaleElapsed(_upscaleJob.Elapsed)}"
            : _upscaleLastPhase == UpscaleJobPhase.Failed ? "任务中断，已完成页保留；可续传"
            : _upscaleLastPhase == UpscaleJobPhase.Completed ? "当前内容已开启（全部可复用页就绪）"
            : "当前内容已开启";
    }
}
