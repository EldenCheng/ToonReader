using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.IO;

namespace ToonReader;

public sealed partial class MainWindow : Window
{
    private readonly RunOptions _opts;
    private readonly Image _host;
    private readonly TextBlock _hud;
    private readonly ReaderCanvas _canvas;
    private readonly System.Windows.Threading.DispatcherTimer _hudTimer;
    private readonly System.Windows.Threading.DispatcherTimer _resizeDebounce;
    private readonly LibraryDb? _db;
    private readonly LibraryView? _libraryView;
    private List<BookProvider.Chapter>? _sourceChapters;
    private bool _libraryVisible;
    private bool _dragging;
    private Point _dragLast;

    // 界面骨架
    private readonly DockPanel _root = new();
    private readonly Grid _stage = new();
    private Menu _menu = new();
    private Border? _bottomBar;
    private Slider? _progressSlider;
    private TextBlock? _pageLabel;
    private TextBlock? _zoomLabel;
    private Border? _zoomPopup;
    private TextBox? _zoomInput;
    private System.Windows.Threading.DispatcherTimer? _chromeTimer;
    private double _chromeHideAt = double.MaxValue;
    private bool _progressDragging;
    private bool _hudVisible = true;
    private MenuItem? _hudMenuItem;
    private bool _fullScreen;
    private IntPtr _hwnd;

    // 阶段 2：自动分格
    private string? _sourcePath;
    private string _sourceFingerprint = "";
    private long _sourceChapterId;
    private int _panelGen;
    private bool _panelRunning;
    private PanelAnalysisResult? _panelReady;
    private System.Threading.CancellationTokenSource? _panelCts;
    // 下次打开时自动进入分格（读过 PanelModeDecision=2），等布局/续读位置落定后再切
    private PanelAnalysisResult? _pendingAutoPanel;
    private string _pendingAutoFp = "";
    private long _pendingAutoChapter;
    private int _autoPanelTries;
    private Border? _panelCard;
    private TextBlock? _panelCardTitle;
    private TextBlock? _panelCardDetail;
    private Border? _longHintTop;
    private Border? _longHintBottom;
    private TextBlock? _longHintBottomText;
    private ProgressBar? _panelProgress;
    private StackPanel? _panelCardButtons;
    private Button? _panelAutoButton;
    private Button? _panelRestoreButton;
    private Button? _settingsClearPanelButton;
    private MenuItem? _closeCurrentMenuItem;
    private MenuItem? _setCoverMenuItem;
    private MenuItem? _addBookmarkMenuItem;
    private MenuItem? _manageBookmarksMenuItem;
    private Border? _emptyState;
    private Border? _toast;
    private TextBlock? _toastText;
    private System.Windows.Threading.DispatcherTimer? _toastTimer;

    // 书库当前打开的源：用于“设为封面”“添加书签”和书签精确跳页
    private long _currentLibraryBookId;
    private List<ReadingChapterInfo>? _readingChapters;

    private sealed record ReadingChapterInfo(long Id, string Label, string Title, string FilePath,
        int StartPage, int PageCount);

    private sealed record PanelChapterRange(int StartPage, int PageCount, string Label);

    private sealed class PanelProgressInfo
    {
        public int CompletedChapters;
        public int TotalChapters;
        public int CumulativePanels;
        public int PagesDone;
        public int PagesTotal;
        public int CurrentChapter;
        public int CurrentChapterPagesDone;
        public int CurrentChapterPagesTotal;
        public string CurrentChapterLabel = "";
    }

    private static readonly Color AccentColor = Color.FromRgb(0x4E, 0x8F, 0xD4);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct WinPoint { public int X, Y; }
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct WinRect { public int Left, Top, Right, Bottom; }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetCursorPos(out WinPoint p);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ScreenToClient(IntPtr hWnd, ref WinPoint p);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hWnd, out WinRect r);
    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern IntPtr LoadImage(IntPtr hinst, string name, uint type, int cx, int cy, uint load);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern IntPtr GetModuleHandle(string? name);

    /// <summary>
    /// 把 exe 里嵌的 .ico（csproj 的 ApplicationIcon，资源 ID 32512）拿来当窗口图标。
    /// 让系统按 DPI 自己挑尺寸，比在代码里塞一张位图清楚；取不到就静默用默认图标。
    /// </summary>
    private void ApplyAppIcon()
    {
        try
        {
            const uint IMAGE_ICON = 1, LR_DEFAULTSIZE = 0x40, LR_SHARED = 0x8000;
            IntPtr h = LoadImage(GetModuleHandle(null), "#32512", IMAGE_ICON, 0, 0, LR_DEFAULTSIZE | LR_SHARED);
            if (h != IntPtr.Zero)
                Icon = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(
                    h, new Int32Rect(0, 0, 0, 0), System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions());
        }
        catch { /* 图标只是装饰，拿不到不影响看漫画 */ }
    }

    public MainWindow(RunOptions opts)
    {
        _opts = opts;
        _upscaleCache = UpscaleCacheLocation.CreateDefault();
        Title = "ToonReader 条漫阅读器";
        ApplyAppIcon();
        Width = opts.Width; Height = opts.Height;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        WindowState = opts.Windowed ? WindowState.Normal : WindowState.Maximized;   // 默认最大化打开
        if (opts.TopMost) Topmost = true;                                          // 诊断开关
        Background = Brushes.Black;

        _host = new Image
        {
            Stretch = Stretch.Fill,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
        };
        _stage.Children.Add(_host);

        if (opts.RedWin)
        {
            // 诊断：窗口下半放纯 WPF 红色矩形（不经 D3DImage）——验证抓屏工具有效性
            var red = new System.Windows.Shapes.Rectangle { Fill = Brushes.Red, VerticalAlignment = VerticalAlignment.Bottom };
            _stage.Children.Add(red);
            Loaded += (s, e) => red.Height = ActualHeight / 2;
        }

        _hud = new TextBlock
        {
            FontFamily = new FontFamily("Consolas, Microsoft YaHei UI"),
            FontSize = 12,
            Foreground = Brushes.White,
            Background = new SolidColorBrush(Color.FromArgb(0x9A, 0x00, 0x00, 0x00)),
            Padding = new Thickness(6, 3, 6, 3),
            Margin = new Thickness(8),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Text = "启动中…（F1 看使用说明）",
        };
        _hudVisible = opts.Hud;                       // 调试信息默认关闭（别挡着看漫画），--hud 或 F3 打开
        _hud.Visibility = _hudVisible ? Visibility.Visible : Visibility.Collapsed;
        _stage.Children.Add(_hud);

        BuildMenu();
        BuildBottomBar();
        BuildZoomPopup();
        BuildPanelCard();
        BuildUpscaleCard();
        BuildLongPanelHints();
        BuildToast();
        BuildEmptyState();

        DockPanel.SetDock(_menu, Dock.Top);
        _root.Children.Add(_menu);
        _root.Children.Add(_stage);
        Content = _root;

        _canvas = new ReaderCanvas(_host);
        _db = LibraryDb.Open();
        _libraryView = new LibraryView(_db);
        _libraryView.OpenBookRequested += (bookId, chapterId) => OpenLibraryBook(bookId, chapterId);
        _libraryView.OpenBookmarkRequested += bookmark =>
            OpenLibraryBook(bookmark.BookId, bookmark.ChapterId, bookmark.PageInChapter, bookmark.GlobalPageIndex);
        _libraryView.BookDeleting += bookId =>
        {
            if (_currentLibraryBookId == bookId) CloseCurrentManga(showToast: false);
        };
        _libraryView.BookDeleted += _ => UpdateSourceDependentMenus();
        Panel.SetZIndex(_libraryView, 10);
        _stage.Children.Add(_libraryView);
        _canvas.AutoScrollScreensPerSec = opts.AutoScrollScreensPerSec;
        _canvas.ZoomTest = opts.ZoomTest;
        _canvas.DumpAtSec = opts.DumpAtSec;
        _canvas.DumpPath = opts.DumpPath;
        _canvas.ProbeMagenta = opts.ProbeMagenta;
        UpdateSourceDependentMenus();
        if (_db is not null)
            Task.Run(() => { try { LibraryService.CleanupAssetFiles(_db); } catch { } });

        SourceInitialized += (s, e) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            _canvas.InitDevices(_hwnd);
        };
        Loaded += (s, e) =>
        {
            ApplyResize();
            if (opts.StartMode >= 0) _canvas.SetReadMode(opts.StartMode);   // 诊断：启动即切模式
            if (opts.OpenBookId > 0)
                OpenLibraryBook(opts.OpenBookId, opts.OpenChapterId > 0 ? opts.OpenChapterId : null);
            else if (opts.Path is not null) OpenPath(opts.Path);
            else
            {
                ShowLibrary();
                if (opts.StartDetailBookId > 0) _libraryView?.ShowDetail(opts.StartDetailBookId);
            }
            StartChromeTimer();
        };

        // SizeChanged 防抖：WPF 调整宽/高会连发 2~3 次（间隔 ~10ms），
        // 密集重建共享纹理在驱动层会踩分配串扰（实测第3次创建出生即坏）→ 合并为一次最终重建
        _resizeDebounce = new System.Windows.Threading.DispatcherTimer
        { Interval = TimeSpan.FromMilliseconds(150) };
        _resizeDebounce.Tick += (s, e) => { _resizeDebounce.Stop(); ApplyResize(); };
        SizeChanged += (s, e) => { _resizeDebounce.Stop(); _resizeDebounce.Start(); };

        PreviewMouseWheel += OnWheel;
        PreviewKeyDown += OnKey;
        MouseLeftButtonDown += OnDragStart;
        MouseMove += OnDragMove;
        MouseLeftButtonUp += OnDragEnd;
        AllowDrop = true;
        Drop += (s, e) =>
        {
            if (_libraryVisible) { e.Handled = true; return; }
            if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
                OpenPath(files[0]);
        };
        Closing += (s, e) =>
        {
            if (!PrepareUpscaleClose(e)) return;
            try { _panelCts?.Cancel(); } catch { }
            try { _libraryView?.Dispose(); } catch { }
            Log.W(_canvas.ExitSummary()); _canvas.Dispose(); _db?.Dispose();
        };

        // Loaded 优先级（高于渲染）：渲染循环满载时 Background 级会饿死（首轮回归实测踩中）；
        // Tick 里顺带 InvalidateVisual，兜底唤醒后台解码完成后的重绘（空闲跳绘模式下合成停摆）
        _hudTimer = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Loaded)
        { Interval = TimeSpan.FromMilliseconds(400) };
        _hudTimer.Tick += (s, e) =>
        {
            _canvas.SampleFps(0.4);
            if (_hudVisible) _hud.Text = _canvas.Hud();
            UpdateUpscaleClock();
            UpdateProgressUi();
            TryAutoEnterPanel();
            _canvas.WakePublic();
        };
        _hudTimer.Start();

        if (opts.ResizeWidth > 0 && opts.ResizeAtSec >= 0)
        {
            var rt = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(opts.ResizeAtSec) };
            rt.Tick += (s2, e2) =>
            {
                rt.Stop();
                Log.W($"[resize] 程序化调整窗口 → {opts.ResizeWidth}x{opts.ResizeHeight} DIP");
                WindowState = WindowState.Normal;
                Width = opts.ResizeWidth;
                Height = opts.ResizeHeight;
            };
            rt.Start();
        }

        _canvas.AutoCloseAfterSec = opts.AutoCloseSec;
        _canvas.RequestClose += () =>
        {
            // 看门狗在 CompositionTarget.Rendering 回调里触发；同步 Close 会立刻 Dispose 画布，
            // Frame 返回后还会继续访问已释放的 D2D/纹理（日志里出现退出阶段的"渲染异常"）。
            // 延后到下一轮 Dispatcher 关窗，确保当前帧先完整返回。
            Dispatcher.BeginInvoke(new Action(() =>
            {
                Log.W($"autoclose 看门狗关窗（{opts.AutoCloseSec}s）");
                Close();
            }));
        };

            if (opts.UiSnapshotSec >= 0 && opts.UiSnapshotPath is { Length: > 0 } snapPath)
            ScheduleUiSnapshot(snapPath, opts.UiSnapshotSec, opts.UiState);
    }

    /// <summary>诊断：到点把界面切到指定状态，再把 WPF 视觉树渲染成 PNG（不依赖屏幕抓图）。</summary>
    private void ScheduleUiSnapshot(string path, double atSec, string state)
    {
        bool done = false;
        var t = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Background)
        { Interval = TimeSpan.FromMilliseconds(200) };
        double t0 = Environment.TickCount64;
        t.Tick += (s, e) =>
        {
            if (done) { t.Stop(); return; }
            if ((Environment.TickCount64 - t0) / 1000.0 < atSec) return;
            done = true;
            t.Stop();
            try
            {
                switch (state)
                {
                    case "chrome": ShowChrome(); break;
                    case "zoom": ShowChrome(); if (_zoomPopup is not null) { _zoomPopup.Visibility = Visibility.Visible; if (_zoomInput is not null) _zoomInput.Text = $"{_canvas.Zoom * 100:F0}"; } break;
                    case "settings": if (!_settingsOpen) ToggleSettings(); break;
                    case "help":
                        {
                            var hw = BuildHelpWindow();
                            hw.Show();
                            Dispatcher.BeginInvoke(new Action(() =>
                            {
                                try
                                {
                                    if (hw.Content is FrameworkElement he) SaveVisualPng(he, path);
                                    Log.W($"[uisnapshot] → {path} 状态=help");
                                }
                                catch (Exception ex) { Log.W($"[uisnapshot] 失败：{ex.Message}"); }
                            }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                            return;
                        }
                }
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    try { SaveUiPng(path); Log.W($"[uisnapshot] → {path} 状态={state}"); }
                    catch (Exception ex) { Log.W($"[uisnapshot] 失败：{ex.Message}"); }
                }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            }
            catch (Exception ex) { Log.W($"[uisnapshot] 状态切换失败：{ex.Message}"); }
        };
        t.Start();
    }

    private void SaveUiPng(string path) => SaveVisualPng((FrameworkElement)Content, path);

    private void SaveVisualPng(FrameworkElement root, string path)
    {
        int w = (int)Math.Max(1, root.ActualWidth), h = (int)Math.Max(1, root.ActualHeight);
        var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(root);
        var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
        enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
        System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path))!);
        using var fs = System.IO.File.Create(path);
        enc.Save(fs);
    }

    // ================= 界面搭建 =================

    private MenuItem Mi(string header, string? gesture, Action action)
    {
        var mi = new MenuItem { Header = header, InputGestureText = gesture ?? "" };
        mi.Click += (s, e) => { try { action(); } catch (Exception ex) { Log.W($"菜单项失败 {header}: {ex.Message}"); } };
        return mi;
    }

    private void BuildMenu()
    {
        // 不覆盖 Menu 的配色：交给系统主题（自己设 Foreground 会让菜单项被"继承"成亮灰色，
        // 在浅色菜单条上看起来像禁用状态——用户实测反馈"字全是灰的"）
        _menu = new Menu();

        var file = new MenuItem { Header = "文件(_F)" };
        file.Items.Add(Mi("打开书库", "Ctrl+L", ShowLibrary));
        file.Items.Add(new Separator());
        file.Items.Add(Mi("打开文件…", "Ctrl+O", OpenDialog));
        file.Items.Add(Mi("打开文件夹／整部漫画…", "Ctrl+D", OpenFolderDialog));
        file.Items.Add(new Separator());
        _closeCurrentMenuItem = Mi("关闭当前漫画", "Ctrl+W", () => CloseCurrentManga());
        file.Items.Add(_closeCurrentMenuItem);
        _setCoverMenuItem = Mi("把当前页设为书库封面…", null, SetCurrentPageAsCover);
        file.Items.Add(_setCoverMenuItem);
        file.Items.Add(new Separator());
        file.Items.Add(Mi("退出", "Alt+F4", Close));

        var bookmarks = new MenuItem { Header = "书签(_B)" };
        _addBookmarkMenuItem = Mi("添加当前页书签…", "Ctrl+B", AddBookmarkAtCurrentPage);
        bookmarks.Items.Add(_addBookmarkMenuItem);
        _manageBookmarksMenuItem = Mi("在书库中查看书签", null, OpenCurrentBookBookmarks);
        bookmarks.Items.Add(_manageBookmarksMenuItem);

        var view = new MenuItem { Header = "视图(_V)" };
        view.Items.Add(Mi("条漫连续", "Ctrl+1", () => { _canvas.SetReadMode(0); SyncModeChecks(); }));
        view.Items.Add(Mi("单页", "Ctrl+2", () => { _canvas.SetReadMode(1); SyncModeChecks(); }));
        view.Items.Add(Mi("双页", "Ctrl+3", () => { _canvas.SetReadMode(2); SyncModeChecks(); }));
        view.Items.Add(new Separator());
        view.Items.Add(Mi("双页右开切换", "Ctrl+T", () => { _canvas.SetReadMode(_canvas.ReadMode, !_canvas.Rtl); SyncModeChecks(); }));
        view.Items.Add(new Separator());
        view.Items.Add(Mi("自动分格（分析当前内容）", "Ctrl+G", () => AnalyzePanels()));
        view.Items.Add(Mi("恢复原样（退出分格）", "Esc", RestoreFromPanelMode));
        view.Items.Add(new Separator());
        view.Items.Add(Mi("回到开头", "Home", () => _canvas.JumpToFraction(0)));
        view.Items.Add(Mi("跳到结尾", "End", () => _canvas.JumpToFraction(1)));
        view.Items.Add(new Separator());
        _hudMenuItem = new MenuItem { Header = "显示调试信息", InputGestureText = "F3", IsCheckable = true, IsChecked = _hudVisible };
        _hudMenuItem.Click += (s, e) => SetHudVisible(_hudMenuItem.IsChecked);
        view.Items.Add(_hudMenuItem);
        view.Items.Add(Mi("全屏切换", "F11", ToggleFullScreen));

        var zoom = new MenuItem { Header = "缩放(_Z)" };
        zoom.Items.Add(Mi("适合宽度", "Ctrl+0", () => { _canvas.ZoomFitWidth(); UpdateZoomUi(); }));
        zoom.Items.Add(Mi("适合高度", "Ctrl+9", () => { _canvas.ZoomFitHeight(); UpdateZoomUi(); }));
        zoom.Items.Add(Mi("适合页面", "Ctrl+8", () => { _canvas.ZoomFitPage(); UpdateZoomUi(); }));
        zoom.Items.Add(new Separator());
        zoom.Items.Add(Mi("放大", "Ctrl+=", () => { _canvas.SetZoomAbs(_canvas.Zoom * 1.1f); UpdateZoomUi(); }));
        zoom.Items.Add(Mi("缩小", "Ctrl+-", () => { _canvas.SetZoomAbs(_canvas.Zoom / 1.1f); UpdateZoomUi(); }));
        zoom.Items.Add(Mi("复位", "Esc", () => { _canvas.ResetZoom(); UpdateZoomUi(); }));

        var settings = new MenuItem { Header = "设置(_S)" };
        settings.Items.Add(Mi("阅读设置…", "F2", ToggleSettings));
        settings.Items.Add(Mi("清除自动分格缓存（重新分析）", null, ClearPanelCaches));
        _clearUpscaleCacheMenuItem = Mi("清除 AI 超分缓存（释放衍生 JPEG）", null, ClearUpscaleCache);
        settings.Items.Add(_clearUpscaleCacheMenuItem);

        var ai = new MenuItem { Header = "AI 超分(_A)" };
        _upscaleMenuItem = Mi("开启当前 AI 超分（单文件或整本逐章）", null, ToggleUpscaleByUser);
        ai.Items.Add(_upscaleMenuItem);
        _showUpscaleProgressMenuItem = Mi("显示 AI 超分进度与说明", null, ShowUpscaleCard);
        ai.Items.Add(_showUpscaleProgressMenuItem);

        var help = new MenuItem { Header = "帮助(_H)" };
        help.Items.Add(Mi("使用说明", "F1", ShowHelp));
        help.Items.Add(new Separator());
        help.Items.Add(Mi("关于", null!, ShowAbout));

        _menu.Items.Add(file);
        _menu.Items.Add(bookmarks);
        _menu.Items.Add(view);
        _menu.Items.Add(zoom);
        _menu.Items.Add(settings);
        _menu.Items.Add(ai);
        _menu.Items.Add(help);
    }

    /// <summary>底部浮条：进度条 + 缩放比例（平时隐藏，鼠标靠近底部才浮出）。</summary>
    private void BuildBottomBar()
    {
        _zoomLabel = new TextBlock
        {
            Text = "100%",
            Foreground = Brushes.WhiteSmoke,
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 12, 0),
            Cursor = Cursors.Hand,
            ToolTip = "点击设置缩放（可输入数字，或选 适合宽度/高度/页面）",
        };
        _zoomLabel.MouseLeftButtonUp += (s, e) => { ToggleZoomPopup(); e.Handled = true; };

        _progressSlider = new Slider
        {
            Minimum = 0, Maximum = 1, Value = 0,
            IsMoveToPointEnabled = true,
            VerticalAlignment = VerticalAlignment.Center,
            Height = 22,
            ToolTip = "拖动跳转",
        };
        _progressSlider.PreviewMouseLeftButtonDown += (s, e) => _progressDragging = true;
        _progressSlider.ValueChanged += (s, e) => { if (_progressDragging) _canvas.JumpToFraction(e.NewValue); };
        _progressSlider.LostMouseCapture += (s, e) => _progressDragging = false;
        _progressSlider.LostMouseCapture += (s, e) => { if (e.Handled) return; };
        _progressSlider.MouseLeftButtonUp += (s, e) => _progressDragging = false;

        _pageLabel = new TextBlock
        {
            Text = "",
            Foreground = new SolidColorBrush(Color.FromRgb(0xC8, 0xCC, 0xD4)),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 4, 0),
            MinWidth = 175,
            TextAlignment = TextAlignment.Right,
        };

        _panelAutoButton = new Button
        {
            Content = "自动分格",
            Style = DarkButtonStyle(),
            ToolTip = "分析当前打开内容的画面间隙，按格逐屏阅读（Ctrl+G）",
            Margin = new Thickness(10, 0, 0, 0),
            Padding = new Thickness(10, 3, 10, 3),
            IsEnabled = false,
        };
        _panelAutoButton.Click += (s, e) => AnalyzePanels();
        _panelRestoreButton = new Button
        {
            Content = "恢复原样",
            Style = DarkButtonStyle(),
            ToolTip = "退出分格并按进入前的缩放/模式/位置恢复（Esc）",
            Margin = new Thickness(10, 0, 0, 0),
            Padding = new Thickness(10, 3, 10, 3),
            Visibility = Visibility.Collapsed,
        };
        _panelRestoreButton.Click += (s, e) => RestoreFromPanelMode();

        _upscaleButton = new Button
        {
            Content = "AI 超分",
            Style = DarkButtonStyle(),
            ToolTip = "在当前阅读器内按需 AI 2× 超分；只处理当前打开范围（整本书逐章），可随时停止",
            Margin = new Thickness(10, 0, 0, 0),
            Padding = new Thickness(10, 3, 10, 3),
            IsEnabled = false,
        };
        _upscaleButton.Click += (s, e) => ToggleUpscaleByUser();

        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(_zoomLabel, 0); row.Children.Add(_zoomLabel);
        Grid.SetColumn(_progressSlider, 1); row.Children.Add(_progressSlider);
        Grid.SetColumn(_pageLabel, 2); row.Children.Add(_pageLabel);
        Grid.SetColumn(_panelAutoButton, 3); row.Children.Add(_panelAutoButton);
        Grid.SetColumn(_panelRestoreButton, 4); row.Children.Add(_panelRestoreButton);
        Grid.SetColumn(_upscaleButton, 5); row.Children.Add(_upscaleButton);

        _bottomBar = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xC0, 0x14, 0x16, 0x1C)),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 6, 10, 6),
            Margin = new Thickness(16, 0, 16, 14),
            VerticalAlignment = VerticalAlignment.Bottom,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Visibility = Visibility.Collapsed,
            Child = row,
        };
        _stage.Children.Add(_bottomBar);
    }

    /// <summary>深色小工具控件风格（浮层上的按钮/输入框用系统默认亮色会格格不入）。</summary>
    private static readonly Brush ChromeBg = new SolidColorBrush(Color.FromRgb(0x26, 0x2B, 0x35));
    private static readonly Brush ChromeFg = new SolidColorBrush(Color.FromRgb(0xE6, 0xE8, 0xEE));
    private static readonly Brush ChromeBorder = new SolidColorBrush(Color.FromRgb(0x3A, 0x40, 0x50));
    private static readonly Brush ChromeHover = new SolidColorBrush(Color.FromRgb(0x35, 0x3C, 0x4A));

    private static Style DarkButtonStyle()
    {
        var style = new Style(typeof(Button));
        style.Setters.Add(new Setter(Control.BackgroundProperty, ChromeBg));
        style.Setters.Add(new Setter(Control.ForegroundProperty, ChromeFg));
        style.Setters.Add(new Setter(Control.BorderBrushProperty, ChromeBorder));
        style.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(1)));
        style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(8, 3, 8, 3)));
        style.Setters.Add(new Setter(Control.FontSizeProperty, 13.0));

        var tpl = new ControlTemplate(typeof(Button));
        var border = new FrameworkElementFactory(typeof(Border));
        border.Name = "border";   // 触发器按名字找它
        border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
        border.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(Control.BorderBrushProperty));
        border.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(Control.BorderThicknessProperty));
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(4));
        var cp = new FrameworkElementFactory(typeof(ContentPresenter));
        cp.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        cp.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
        cp.SetValue(ContentPresenter.MarginProperty, new TemplateBindingExtension(Control.PaddingProperty));
        border.AppendChild(cp);
        tpl.VisualTree = border;
        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BackgroundProperty, ChromeHover, "border"));
        tpl.Triggers.Add(hover);
        style.Setters.Add(new Setter(Control.TemplateProperty, tpl));
        return style;
    }

    private void ApplyDarkChrome(DependencyObject root)
    {
        var btnStyle = DarkButtonStyle();
        void Walk(DependencyObject d)
        {
            if (d is Button b) b.Style = btnStyle;
            else if (d is TextBox tb)
            {
                tb.Background = ChromeBg; tb.Foreground = ChromeFg; tb.BorderBrush = ChromeBorder;
                tb.CaretBrush = Brushes.White; tb.FontSize = 13;
            }
            int n = VisualTreeHelper.GetChildrenCount(d);
            for (int i = 0; i < n; i++) Walk(VisualTreeHelper.GetChild(d, i));
        }
        Walk(root);
    }

    /// <summary>缩放设置小弹层（点底部百分比弹出）。</summary>
    private void BuildZoomPopup()
    {
        var panel = new StackPanel { Width = 230 };
        panel.Children.Add(new TextBlock
        {
            Text = "缩放比例", Foreground = Brushes.WhiteSmoke, FontSize = 13, Margin = new Thickness(0, 0, 0, 6),
        });

        var line = new Grid();
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _zoomInput = new TextBox { Text = "100", FontSize = 13, Padding = new Thickness(4, 3, 4, 3) };
        _zoomInput.KeyDown += (s, e) => { if (e.Key == Key.Enter) { ApplyZoomInput(); e.Handled = true; } };
        Grid.SetColumn(_zoomInput, 0); line.Children.Add(_zoomInput);
        var ok = new Button { Content = "确定", Padding = new Thickness(10, 3, 10, 3), Margin = new Thickness(6, 0, 0, 0) };
        ok.Click += (s, e) => ApplyZoomInput();
        Grid.SetColumn(ok, 1); line.Children.Add(ok);
        panel.Children.Add(line);

        panel.Children.Add(new TextBlock { Text = $"（{ReaderCanvas.ZoomMin*100:F0} ~ {ReaderCanvas.ZoomMax*100:F0} 之间，100 = 默认适配：条漫适宽 / 页漫适页）", FontSize = 11, Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0xA0, 0xAC)), Margin = new Thickness(0, 4, 0, 8) });

        void AddPreset(string label, Action act)
        {
            var b = new Button { Content = label, HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 3, 0, 0), Padding = new Thickness(6, 4, 6, 4), FontSize = 13 };
            b.Click += (s, e) => { act(); UpdateZoomUi(); CloseZoomPopup(); };
            panel.Children.Add(b);
        }
        AddPreset("适合宽度（撑满左右）", () => _canvas.ZoomFitWidth());
        AddPreset("适合高度（撑满上下）", () => _canvas.ZoomFitHeight());
        AddPreset("适合页面（整页可见）", () => _canvas.ZoomFitPage());
        AddPreset("100%", () => _canvas.SetZoomAbs(1f));

        _zoomPopup = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xF7, 0x14, 0x16, 0x1C)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0xFF, 0x3A, 0x6E, 0xA5)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14),
            // 弹层跟着触发点（左下角缩放百分比）出现，不再跑到屏幕另一侧
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(16, 0, 0, 64),
            Visibility = Visibility.Collapsed,
            Child = panel,
        };
        _stage.Children.Add(_zoomPopup);
        ApplyDarkChrome(panel);
    }

    // ================= 阶段 2：自动分格（分析/提示/缓存/恢复） =================

    private void BuildPanelCard()
    {
        _panelCardTitle = new TextBlock
        {
            Text = "自动分格",
            Foreground = Brushes.WhiteSmoke,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 8),
        };
        _panelProgress = new ProgressBar
        {
            Height = 6,
            Minimum = 0,
            Maximum = 1,
            Margin = new Thickness(0, 0, 0, 8),
            Foreground = new SolidColorBrush(Color.FromRgb(0x5A, 0xA9, 0xFF)),
            Background = new SolidColorBrush(Color.FromRgb(0x2B, 0x31, 0x3D)),
            Visibility = Visibility.Collapsed,
        };
        _panelCardDetail = new TextBlock
        {
            Foreground = new SolidColorBrush(Color.FromRgb(0xC8, 0xCC, 0xD4)),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 19,
        };
        _panelCardButtons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0),
        };

        var stack = new StackPanel { Width = 330 };
        stack.Children.Add(_panelCardTitle);
        stack.Children.Add(_panelProgress);
        stack.Children.Add(_panelCardDetail);
        stack.Children.Add(_panelCardButtons);

        _panelCard = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xF7, 0x14, 0x16, 0x1C)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0xFF, 0x3A, 0x6E, 0xA5)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 16, 18, 0),
            Visibility = Visibility.Collapsed,
            Child = stack,
        };
        _stage.Children.Add(_panelCard);
        ApplyDarkChrome(stack);
    }

    /// <summary>超长格专属的上下方向提示：只在当前格确实放大且纵向有剩余内容时浮出。
    /// 它们只读、不参与命中测试，不会挡住滚轮/拖拽；普通格和书库/设置层下隐藏。</summary>
    private void BuildLongPanelHints()
    {
        _longHintTop = MakeLongPanelHint(new TextBlock
        {
            Text = "↑  上方还有内容",
            Foreground = Brushes.WhiteSmoke,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
        }, VerticalAlignment.Top, new Thickness(0, 18, 0, 0));
        _longHintBottomText = new TextBlock
        {
            Text = "下方还有内容  ↓",
            Foreground = Brushes.WhiteSmoke,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
        };
        _longHintBottom = MakeLongPanelHint(_longHintBottomText, VerticalAlignment.Bottom, new Thickness(0, 0, 0, 66));
    }

    private Border MakeLongPanelHint(TextBlock text, VerticalAlignment vertical, Thickness margin)
    {
        var hint = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xE6, 0x14, 0x16, 0x1C)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0xD8, 0x4E, 0x8F, 0xD4)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(15),
            Padding = new Thickness(16, 7, 16, 7),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = vertical,
            Margin = margin,
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed,
            Child = text,
        };
        Panel.SetZIndex(hint, 2);   // 在阅读区/底栏之上，书库(10)、设置(50)、Toast(45) 之下
        _stage.Children.Add(hint);
        return hint;
    }

    private void BuildToast()
    {
        _toastText = new TextBlock
        {
            Foreground = Brushes.White,
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
        };
        _toast = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xF4, 0x17, 0x23, 0x34)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0xFF, 0x4E, 0x8F, 0xD4)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(16, 9, 16, 9),
            MaxWidth = 680,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 82),
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed,
            Child = _toastText,
        };
        Panel.SetZIndex(_toast, 45);
        _stage.Children.Add(_toast);
        _toastTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2.7) };
        _toastTimer.Tick += (s, e) =>
        {
            _toastTimer.Stop();
            if (_toast is not null) _toast.Visibility = Visibility.Collapsed;
        };
    }

    private void ShowToast(string message, bool error = false)
    {
        if (_toast is null || _toastText is null) return;
        _toastText.Text = message;
        _toast.Background = new SolidColorBrush(error
            ? Color.FromArgb(0xF4, 0x3A, 0x1C, 0x22)
            : Color.FromArgb(0xF4, 0x17, 0x23, 0x34));
        _toast.BorderBrush = new SolidColorBrush(error
            ? Color.FromRgb(0xD9, 0x63, 0x6D)
            : AccentColor);
        _toast.Visibility = Visibility.Visible;
        _toastTimer?.Stop();
        _toastTimer?.Start();
    }

    private void BuildEmptyState()
    {
        var stack = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            MaxWidth = 560,
        };
        stack.Children.Add(new Border
        {
            Width = 54,
            Height = 4,
            CornerRadius = new CornerRadius(2),
            Background = new SolidColorBrush(AccentColor),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 22),
        });
        stack.Children.Add(new TextBlock
        {
            Text = "没有打开的漫画",
            Foreground = Brushes.White,
            FontSize = 26,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
        });
        stack.Children.Add(new TextBlock
        {
            Text = "从书库继续上次进度，或直接打开文件夹/压缩包。\n关闭当前漫画后，解码内存与分格资源会被释放。",
            Foreground = new SolidColorBrush(Color.FromRgb(0x9B, 0xA6, 0xB8)),
            FontSize = 14,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            LineHeight = 22,
            Margin = new Thickness(0, 12, 0, 0),
        });
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 26, 0, 0),
        };
        var library = new Button
        {
            Content = "打开书库",
            Style = DarkButtonStyle(),
            Padding = new Thickness(18, 8, 18, 8),
            Margin = new Thickness(0, 0, 10, 0),
        };
        library.Click += (_, _) => ShowLibrary();
        var file = new Button
        {
            Content = "打开文件…",
            Style = DarkButtonStyle(),
            Padding = new Thickness(18, 8, 18, 8),
        };
        file.Click += (_, _) => OpenDialog();
        buttons.Children.Add(library);
        buttons.Children.Add(file);
        stack.Children.Add(buttons);

        _emptyState = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0x0A, 0x0C, 0x11)),
            Child = stack,
            Visibility = Visibility.Visible,
        };
        Panel.SetZIndex(_emptyState, 1);
        _stage.Children.Add(_emptyState);
    }

    private Button PanelCardButton(string text, Action act)
    {
        var b = new Button
        {
            Content = text,
            Style = DarkButtonStyle(),
            Margin = new Thickness(8, 0, 0, 0),
            Padding = new Thickness(12, 4, 12, 4),
        };
        b.Click += (s, e) => act();
        return b;
    }

    private void ShowPanelProgress(PanelProgressInfo info)
    {
        if (_panelCard is null) return;
        _panelCard.Visibility = Visibility.Visible;
        _panelCardButtons!.Children.Clear();
        _panelCardButtons.Visibility = Visibility.Visible;
        _panelCardButtons.Children.Add(PanelCardButton("取消分析", () => CancelPanelAnalysis()));
        _panelProgress!.Visibility = Visibility.Visible;
        if (info.TotalChapters <= 0)
        {
            _panelCardTitle!.Text = "自动分格 · 正在分析";
            _panelProgress.IsIndeterminate = true;
            _panelProgress.Maximum = 1;
            _panelProgress.Value = 0;
            _panelCardDetail!.Text =
                "正在读取当前打开内容的页面…\n已完成章节可立即阅读，其余在后台继续；切换文件会取消本次分析。";
            return;
        }
        _panelCardTitle!.Text = $"自动分格 · 已完成 {info.CompletedChapters}/{info.TotalChapters} 章";
        _panelProgress.IsIndeterminate = false;
        _panelProgress.Maximum = info.TotalChapters;
        double value = info.CompletedChapters;
        if (info.CurrentChapter > 0 && info.CompletedChapters < info.TotalChapters &&
            info.CurrentChapterPagesTotal > 0)
            value += Math.Clamp(info.CurrentChapterPagesDone / (double)info.CurrentChapterPagesTotal, 0, 1);
        _panelProgress.Value = Math.Clamp(value, 0, info.TotalChapters);
        string current;
        if (info.CompletedChapters >= info.TotalChapters)
            current = "全部分章分析完成。";
        else if (info.CurrentChapter > 0)
        {
            string label = string.IsNullOrWhiteSpace(info.CurrentChapterLabel)
                ? "" : $"（{info.CurrentChapterLabel}）";
            current = $"正在分析第 {info.CurrentChapter}/{info.TotalChapters} 章{label}：{info.CurrentChapterPagesDone}/{info.CurrentChapterPagesTotal} 页";
        }
        else current = "准备分析…";
        _panelCardDetail!.Text =
            $"累计 {info.CumulativePanels} 格 · 已分析 {info.PagesDone}/{info.PagesTotal} 页\n" +
            current + "\n已完成的章节可立即阅读，其余在后台继续；切换文件会取消本次分析。";
    }

    private void ShowPanelNotice(PanelAnalysisResult result)
    {
        if (_panelCard is null) return;
        var s = result.Summary;
        bool good = s.PanelCount > 0 && s.DetectionRate >= 0.6;
        _panelCard.Visibility = Visibility.Visible;
        _panelProgress!.Visibility = Visibility.Collapsed;
        _panelCardButtons!.Children.Clear();
        _panelCardButtons.Visibility = Visibility.Visible;
        if (good)
        {
            _panelCardTitle!.Text = $"检测到 {s.PanelCount} 个分格";
            _panelCardDetail!.Text =
                $"间隙检出率 {s.DetectionRate * 100:F0}%，有内容画面约 {s.Coverage * 100:F0}%。\n" +
                "启用后每格完整显示在同一屏，滚轮/翻页键逐格切换；Esc 或“恢复原样”可随时返回进入前的状态。";
            _panelCardButtons.Children.Add(PanelCardButton("启用", () => EnterPanelModeFromResult(result, true)));
            _panelCardButtons.Children.Add(PanelCardButton("忽略", () =>
            {
                SetPanelDecision(3);
                HidePanelCard();
            }));
        }
        else
        {
            _panelCardTitle!.Text = "自动分格效果可能不佳";
            _panelCardDetail!.Text =
                $"间隙检出率 {s.DetectionRate * 100:F0}%，有内容画面约 {s.Coverage * 100:F0}%。\n" +
                "画面间隙不明显，继续按连续滚动阅读即可；本次结果已记录，后续不再自动询问。";
            _panelCardButtons.Children.Add(PanelCardButton("知道了", HidePanelCard));
        }
    }

    private void ShowPanelError(string message)
    {
        if (_panelCard is null) return;
        _panelCard.Visibility = Visibility.Visible;
        _panelProgress!.Visibility = Visibility.Collapsed;
        _panelCardTitle!.Text = "自动分格失败";
        _panelCardDetail!.Text = message;
        _panelCardButtons!.Children.Clear();
        _panelCardButtons.Visibility = Visibility.Visible;
        _panelCardButtons.Children.Add(PanelCardButton("知道了", HidePanelCard));
    }

    private void HidePanelCard()
    {
        if (_panelCard is not null) _panelCard.Visibility = Visibility.Collapsed;
    }

    /// <summary>源指纹：单文件用长度+修改时间；文件夹用文件数/总大小/最新修改时间。
    /// 源变化后 PanelCache 的指纹不匹配，会自动重新分析。</summary>
    private static string SourceFingerprint(string path)
    {
        if (File.Exists(path))
        {
            var fi = new FileInfo(path);
            return $"{fi.Length}:{fi.LastWriteTimeUtc.Ticks}";
        }
        var di = new DirectoryInfo(path);
        long bytes = 0, maxTicks = 0;
        int count = 0;
        foreach (var f in di.EnumerateFiles("*", SearchOption.AllDirectories))
        {
            count++;
            bytes += f.Length;
            if (f.LastWriteTimeUtc.Ticks > maxTicks) maxTicks = f.LastWriteTimeUtc.Ticks;
        }
        return $"dir:{count}:{bytes}:{maxTicks}";
    }

    private void CancelPanelAnalysis(bool hideCard = true)
    {
        _panelGen++;
        try { _panelCts?.Cancel(); } catch { }
        _panelCts = null;
        _panelRunning = false;
        _pendingAutoPanel = null;
        if (hideCard) HidePanelCard();
        if (_panelAutoButton is not null)
            _panelAutoButton.IsEnabled = !_canvas.IsPanelMode && !string.IsNullOrEmpty(_sourcePath) && !_libraryVisible;
    }

    private void AnalyzePanels(bool restorePanelAfterRescan = false)
    {
        if (_libraryVisible) return;
        if (string.IsNullOrWhiteSpace(_sourcePath))
        {
            ShowPanelError("还没有打开漫画文件或文件夹。");
            return;
        }
        if (_panelRunning) return;
        if (_sourceChapterId == 0 || _db is null)
        {
            ShowPanelError("当前内容尚未建立阅读记录，无法保存分析结果，请重新打开后再试。");
            return;
        }

        // 缓存命中：不重复分析。决定为“已启用”时直接进入；其余情况只展示上次结论，
        // 用户已经“忽略”过的，也只有在主动点击“自动分格”时才再次询问。
        PanelCacheRecord? cache = null;
        try { cache = _db.LoadPanelCache(_sourceChapterId, _sourceFingerprint); }
        catch (Exception ex) { Log.W($"读取分格缓存失败：{ex.Message}"); }
        if (cache is not null && cache.NeedsRescan)
            Log.W("分格缓存由旧检测算法生成，忽略旧间隙并重新分析");
        if (cache is not null && !cache.NeedsRescan && cache.Pages.Count == _canvas.PageCount)
        {
            var cached = PanelAnalyzer.BuildResult(_sourceFingerprint, cache.Pages);
            if (cached.Panels.Count > 0)
            {
                _panelReady = cached;
                if (cache.Decision == 2)
                {
                    if (_canvas.PositionRestorePending) ScheduleAutoPanel(cached, _sourceFingerprint, _sourceChapterId);
                    else EnterPanelModeFromResult(cached, false);
                }
                else ShowPanelNotice(cached);
                return;
            }
        }

        CancelPanelAnalysis();
        _panelReady = null;
        string path = _sourcePath;
        string fp = _sourceFingerprint;
        long chapterId = _sourceChapterId;
        int gen = _panelGen;
        _panelRunning = true;
        if (_panelAutoButton is not null) _panelAutoButton.IsEnabled = false;
        var cts = new System.Threading.CancellationTokenSource();
        _panelCts = cts;
        var token = cts.Token;
        var explicitChapters = _sourceChapters?.ToArray();
        ShowPanelProgress(new PanelProgressInfo());

        Task.Run(() =>
        {
            try
            {
                using IPageProvider provider = explicitChapters is { Length: > 0 }
                    ? new BookProvider(explicitChapters, path)
                    : PageSourceFactory.Open(path);
                var ranges = BuildPanelRanges(provider);
                int totalChapters = ranges.Count;
                int pagesTotal = provider.Pages.Count;
                var initial = new PanelProgressInfo
                {
                    TotalChapters = totalChapters,
                    PagesTotal = pagesTotal,
                };
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (gen == _panelGen && _panelRunning) ShowPanelProgress(initial);
                }));

                var allPages = new List<PanelPageGaps>(pagesTotal);
                int completed = 0;
                int cumulativePanels = 0;
                long lastPostedTick = 0;
                for (int rangeIndex = 0; rangeIndex < totalChapters; rangeIndex++)
                {
                    token.ThrowIfCancellationRequested();
                    var range = ranges[rangeIndex];
                    var chapterPages = PanelAnalyzer.AnalyzeRange(provider, range.StartPage, range.PageCount, (done, _) =>
                    {
                        if (token.IsCancellationRequested) return;
                        long now = Environment.TickCount64;
                        if (now - lastPostedTick < 140) return;
                        lastPostedTick = now;
                        var info = new PanelProgressInfo
                        {
                            CompletedChapters = completed,
                            TotalChapters = totalChapters,
                            CumulativePanels = cumulativePanels,
                            PagesDone = allPages.Count + done,
                            PagesTotal = pagesTotal,
                            CurrentChapter = rangeIndex + 1,
                            CurrentChapterPagesDone = done,
                            CurrentChapterPagesTotal = range.PageCount,
                            CurrentChapterLabel = range.Label,
                        };
                        Dispatcher.BeginInvoke(new Action(() =>
                        {
                            if (gen == _panelGen && _panelRunning) ShowPanelProgress(info);
                        }));
                    }, token);
                    token.ThrowIfCancellationRequested();
                    allPages.AddRange(chapterPages);
                    completed++;
                    var partial = PanelAnalyzer.BuildResult(fp, new List<PanelPageGaps>(allPages));
                    cumulativePanels = partial.Panels.Count;
                    var ready = new PanelProgressInfo
                    {
                        CompletedChapters = completed,
                        TotalChapters = totalChapters,
                        CumulativePanels = cumulativePanels,
                        PagesDone = allPages.Count,
                        PagesTotal = pagesTotal,
                        CurrentChapter = rangeIndex + 1,
                        CurrentChapterPagesDone = range.PageCount,
                        CurrentChapterPagesTotal = range.PageCount,
                        CurrentChapterLabel = range.Label,
                    };
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (gen == _panelGen && fp == _sourceFingerprint && chapterId == _sourceChapterId &&
                            _panelRunning)
                            OnPanelChapterReady(gen, fp, chapterId, partial, ready);
                    }));
                }

                if (token.IsCancellationRequested) return;
                var result = PanelAnalyzer.BuildResult(fp, allPages);
                // 完成时若已有分格，界面会立刻进入分格模式；缓存同步记为“已启用”，
                // 避免用户刚好此时退出时，下次打开又要重新走一遍“待启用”流程。
                int decision = result.Panels.Count > 0 ? 2 : 1;
                try { _db!.SavePanelAnalysis(chapterId, fp, decision, result.Pages); }
                catch (Exception ex) { Log.W($"保存分格结果失败：{ex.Message}"); }
                Dispatcher.BeginInvoke(new Action(() => OnPanelAnalysisCompleted(gen, fp, chapterId, result)));
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (gen != _panelGen) return;
                    _panelRunning = false;
                    _panelCts = null;
                    if (_panelAutoButton is not null)
                        _panelAutoButton.IsEnabled = !_canvas.IsPanelMode && !string.IsNullOrEmpty(_sourcePath) && !_libraryVisible;
                    Log.W($"自动分格分析失败：{ex}");
                    ShowPanelError($"分析失败：{ex.Message}");
                }));
            }
        });
    }

    private static List<PanelChapterRange> BuildPanelRanges(IPageProvider provider)
    {
        var ranges = new List<PanelChapterRange>();
        if (provider is BookProvider book)
        {
            for (int i = 0; i < book.ChapterCount; i++)
            {
                int count = book.ChapterPageCount(i);
                if (count <= 0) continue;
                ranges.Add(new PanelChapterRange(book.ChapterPageStart(i), count, book.Chapters[i].Label));
            }
        }
        if (ranges.Count == 0 && provider.Pages.Count > 0)
            ranges.Add(new PanelChapterRange(0, provider.Pages.Count, "当前内容"));
        return ranges;
    }

    private void OnPanelChapterReady(int gen, string fp, long chapterId, PanelAnalysisResult result, PanelProgressInfo info)
    {
        if (gen != _panelGen || fp != _sourceFingerprint || chapterId != _sourceChapterId) return;
        _panelReady = result;
        ShowPanelProgress(info);
        if (result.Panels.Count == 0) return;
        var livePanels = BuildLivePanelSlices(result, _canvas.PageCount);
        if (_canvas.IsPanelMode)
        {
            _canvas.UpdatePanels(livePanels);
            UpdatePanelModeUi();
            UpdateProgressUi();
            return;
        }
        if (_canvas.PositionRestorePending)
        {
            var display = new PanelAnalysisResult
            {
                Fingerprint = result.Fingerprint,
                Pages = result.Pages,
                Panels = livePanels,
                Summary = result.Summary,
            };
            ScheduleAutoPanel(display, fp, chapterId);
            return;
        }
        EnterLivePanelMode(result, livePanels);
    }

    private static List<PanelSlice> BuildLivePanelSlices(PanelAnalysisResult result, int totalPages)
    {
        var list = new List<PanelSlice>(result.Panels.Count + Math.Max(0, totalPages - result.Pages.Count));
        list.AddRange(result.Panels);
        int analyzed = 0;
        if (result.Pages.Count > 0)
            analyzed = result.Pages.Max(p => p.PageIndex) + 1;
        for (int p = Math.Max(0, analyzed); p < totalPages; p++)
            list.Add(new PanelSlice(p, 0f, 1f));
        return list;
    }

    private void EnterLivePanelMode(PanelAnalysisResult actual, IReadOnlyList<PanelSlice> livePanels)
    {
        if (livePanels.Count == 0 || _canvas.IsPanelMode) return;
        _pendingAutoPanel = null;
        CloseZoomPopup();
        if (_settingsOpen) ToggleSettings();
        _panelReady = actual;
        _canvas.EnterPanelMode(livePanels);
        UpdatePanelModeUi();
        UpdateProgressUi();
        ShowChrome();
    }

    private void OnPanelAnalysisCompleted(int gen, string fp, long chapterId, PanelAnalysisResult result)
    {
        if (gen != _panelGen || fp != _sourceFingerprint || chapterId != _sourceChapterId) return;
        _panelRunning = false;
        _panelCts = null;
        if (_panelAutoButton is not null)
            _panelAutoButton.IsEnabled = !_canvas.IsPanelMode && !string.IsNullOrEmpty(_sourcePath) && !_libraryVisible;
        _panelReady = result;
        Log.W($"自动分格分析完成：{result.Summary.PageCount} 页，{result.Summary.PanelCount} 格，" +
              $"检出率 {result.Summary.DetectionRate:P0}，内容覆盖 {result.Summary.Coverage:P0}");
        if (result.Panels.Count > 0)
        {
            if (_canvas.IsPanelMode)
            {
                _canvas.UpdatePanels(result.Panels);
                SetPanelDecision(2);
                HidePanelCard();
            }
            else if (_canvas.PositionRestorePending)
            {
                SetPanelDecision(2);
                ScheduleAutoPanel(result, fp, chapterId);
                HidePanelCard();
            }
            else EnterPanelModeFromResult(result, true);
            UpdatePanelModeUi();
            UpdateProgressUi();
            ShowToast($"自动分格完成：{result.Summary.PanelCount} 格 / {result.Summary.PageCount} 页");
        }
        else ShowPanelNotice(result);
    }

    private void ScheduleAutoPanel(PanelAnalysisResult result, string fp, long chapterId)
    {
        _pendingAutoPanel = result;
        _pendingAutoFp = fp;
        _pendingAutoChapter = chapterId;
        _autoPanelTries = 0;
    }

    private void TryAutoEnterPanel()
    {
        if (_pendingAutoPanel is null) return;
        if (_pendingAutoFp != _sourceFingerprint || _pendingAutoChapter != _sourceChapterId)
        {
            _pendingAutoPanel = null;
            return;
        }
        if (_canvas.IsPanelMode) { _pendingAutoPanel = null; return; }
        // 等 SetProvider 的“页+页内偏移”续读真正应用（需要一次布局）后再进分格，
        // 这样能落在上次阅读的那一格，而不是页首。
        if (_canvas.PositionRestorePending && _autoPanelTries++ < 50) return;
        var result = _pendingAutoPanel;
        _pendingAutoPanel = null;
        EnterPanelModeFromResult(result, false);
    }

    private void EnterPanelModeFromResult(PanelAnalysisResult result, bool persistDecision)
    {
        if (result.Panels.Count == 0 || _canvas.IsPanelMode) return;
        _pendingAutoPanel = null;
        CloseZoomPopup();
        if (_settingsOpen) ToggleSettings();
        _panelReady = result;
        _canvas.EnterPanelMode(result.Panels);
        if (persistDecision) SetPanelDecision(2);
        if (!_panelRunning) HidePanelCard();
        UpdatePanelModeUi();
        UpdateProgressUi();
        ShowChrome();
    }

    private void RestoreFromPanelMode()
    {
        if (!_canvas.IsPanelMode) return;
        if (_panelRunning) CancelPanelAnalysis(hideCard: true);
        _canvas.RestorePanelMode();
        SetPanelDecision(3);
        HidePanelCard();
        UpdatePanelModeUi();
        UpdateProgressUi();
        ShowChrome();
    }

    private void UpdatePanelModeUi()
    {
        bool p = _canvas.IsPanelMode;
        if (_zoomLabel is not null) _zoomLabel.Visibility = p ? Visibility.Collapsed : Visibility.Visible;
        if (_panelAutoButton is not null)
        {
            _panelAutoButton.Visibility = p ? Visibility.Collapsed : Visibility.Visible;
            _panelAutoButton.IsEnabled = !p && !_panelRunning && !string.IsNullOrEmpty(_sourcePath);
        }
        if (_panelRestoreButton is not null) _panelRestoreButton.Visibility = p ? Visibility.Visible : Visibility.Collapsed;
        if (p) CloseZoomPopup();
    }

    private void SetPanelDecision(int decision)
    {
        var db = _db;
        long chapterId = _sourceChapterId;
        string fp = _sourceFingerprint;
        if (db is null || chapterId == 0 || string.IsNullOrEmpty(fp)) return;
        Task.Run(() =>
        {
            try { db.SetPanelDecision(chapterId, fp, decision); }
            catch (Exception ex) { Log.W($"保存分格决定失败：{ex.Message}"); }
        });
    }

    private void ClearPanelCaches()
    {
        // 先取消进行中的分析，否则它完成后会把刚清掉的缓存重新写回来。
        CancelPanelAnalysis();
        if (_canvas.IsPanelMode)
        {
            // 这里只退出分格界面；不写“用户忽略”决定，因为紧接着就要清空全部缓存。
            _canvas.RestorePanelMode();
            UpdatePanelModeUi();
            UpdateProgressUi();
            ShowChrome();
        }
        try { _db?.ClearPanelCache(); }
        catch (Exception ex) { Log.W($"清除分格缓存失败：{ex.Message}"); }
        _panelReady = null;
        _pendingAutoPanel = null;
        HidePanelCard();
        RefreshSettingsRows();
        Log.W("已清除自动分格缓存，下次会重新分析");
    }

    private void ApplyZoomInput()
    {
        if (_zoomInput is null) return;
        var s = _zoomInput.Text.Trim().TrimEnd('%');
        if (double.TryParse(s, out var pct) && pct >= ReaderCanvas.ZoomMin * 100 && pct <= ReaderCanvas.ZoomMax * 100)
        {
            _canvas.SetZoomAbs((float)(pct / 100.0));
            UpdateZoomUi();
            CloseZoomPopup();
        }
        else
        {
            _zoomInput.Text = $"{_canvas.Zoom * 100:F0}";
        }
    }

    private void CloseZoomPopup()
    {
        if (_zoomPopup is not null) _zoomPopup.Visibility = Visibility.Collapsed;
    }

    private void ToggleZoomPopup()
    {
        if (_zoomPopup is null) return;
        bool show = _zoomPopup.Visibility != Visibility.Visible;
        _zoomPopup.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show)
        {
            if (_zoomInput is not null) { _zoomInput.Text = $"{_canvas.Zoom * 100:F0}"; _zoomInput.SelectAll(); _zoomInput.Focus(); }
            ShowChrome();
        }
    }

    private void UpdateZoomUi()
    {
        if (_zoomLabel is not null) _zoomLabel.Text = $"{_canvas.Zoom * 100:F0}%";
        if (_zoomPopup is { Visibility: Visibility.Visible } && _zoomInput is not null && !_zoomInput.IsFocused)
            _zoomInput.Text = $"{_canvas.Zoom * 100:F0}";
    }

    private void UpdateLongPanelHintUi()
    {
        bool show = !_libraryVisible && _canvas.IsOpen && _canvas.IsPanelMode && _canvas.IsLongPanel
            && _settingsPanel?.IsVisible != true;
        if (_longHintTop is not null)
            _longHintTop.Visibility = show && _canvas.LongPanelHasMoreAbove ? Visibility.Visible : Visibility.Collapsed;
        if (_longHintBottom is not null)
            _longHintBottom.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show || _longHintBottomText is null) return;
        if (_canvas.LongPanelHasMoreBelow)
            _longHintBottomText.Text = "下方还有内容  ↓";
        else if (_canvas.PanelCursor < _canvas.PanelCount - 1)
            _longHintBottomText.Text = "本格已读完  ↓ 下一格";
        else
            _longHintBottomText.Text = "本格已读完 · 最后一格";
    }

    private void UpdateProgressUi()
    {
        var (frac, label) = _canvas.Progress;
        if (_progressSlider is not null)
        {
            double max = _upscaleEnabled ? _canvas.ProgressMaxFraction : 1;
            _progressSlider.Maximum = max;
            _progressSlider.IsEnabled = !_upscaleEnabled || _upscaleAllowedPrefix > 0;
            if (!_progressDragging)
            {
                _progressSlider.Value = Math.Min(frac, max);
                string tip = label;
                if (_upscaleEnabled && _upscaleAllowedPrefix < _canvas.PageCount)
                    tip += _upscaleAllowedPrefix > 0
                        ? $" · 已处理前缀 {_upscaleAllowedPrefix}/{_canvas.PageCount} 页，拖动只能跳到这些页"
                        : " · 尚未有已处理页，暂时不能拖动跳转";
                _progressSlider.ToolTip = tip;
            }
        }
        if (_pageLabel is not null) _pageLabel.Text = label;
        UpdateZoomUi();
        UpdateLongPanelHintUi();
    }

    private void SyncModeChecks()
    {
        UpdateProgressUi();
        if (_canvas.ReadMode != 0) ShowChrome();
    }

    /// <summary>光标是否在窗口内、以及相对客户区的位置（**不依赖 WPF 的 IsMouseOver**：
    /// 窗口未被激活时 SetCursorPos/程序化移动光标不会产生 WM_MOUSEMOVE，IsMouseOver 一直是 false）。</summary>
    private (bool Inside, double X, double Y) CursorInClient()
    {
        try
        {
            if (_hwnd == IntPtr.Zero) return (false, 0, 0);
            if (!GetCursorPos(out var pt)) return (false, 0, 0);
            if (!ScreenToClient(_hwnd, ref pt)) return (false, 0, 0);
            if (!GetClientRect(_hwnd, out var rc)) return (false, 0, 0);
            double dpi = Dpi <= 0 ? 1 : Dpi;
            double x = pt.X / dpi, y = pt.Y / dpi;      // 物理 → DIP
            bool inside = x >= 0 && y >= 0 && x <= ActualWidth && y <= ActualHeight;
            return (inside, x, y);
        }
        catch { return (false, 0, 0); }
    }

    /// <summary>底部浮条自动显隐：靠近窗口底部或鼠标在上面时浮出，离开 1.2 秒后收起。</summary>
    private void StartChromeTimer()
    {
        _chromeTimer = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Input)
        { Interval = TimeSpan.FromMilliseconds(120) };
        _chromeTimer.Tick += (s, e) =>
        {
            if (_bottomBar is null) return;
            if (_libraryVisible) return;
            var (inside, cx, cy) = CursorInClient();
            _ = inside; _ = cx;
            bool overBar = _bottomBar.IsMouseOver;
            bool popupOpen = _zoomPopup?.IsVisible ?? false;
            bool settingsOpen = _settingsPanel?.IsVisible ?? false;
            bool nearBottom = inside && cy >= ActualHeight - 120;

            if (popupOpen || settingsOpen || overBar || nearBottom) { ShowChrome(); return; }

            double now = Environment.TickCount64;
            if (now > _chromeHideAt)
            {
                    _bottomBar.Visibility = Visibility.Collapsed;
                if (_zoomPopup is not null && _zoomPopup.Visibility == Visibility.Visible && !_zoomPopup.IsMouseOver)
                    _zoomPopup.Visibility = Visibility.Collapsed;
            }
        };
        _chromeTimer.Start();
    }

    private void SetHudVisible(bool on)
    {
        _hudVisible = on;
        _hud.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        if (_hudMenuItem is not null) _hudMenuItem.IsChecked = on;
        if (on) _hud.Text = _canvas.Hud();
        Log.W($"调试信息 {(on ? "打开" : "关闭")}");
    }

    private void ShowChrome()
    {
        if (_bottomBar is null) return;
        if (_libraryVisible) return;
        _bottomBar.Visibility = Visibility.Visible;
        UpdateProgressUi();
        _chromeHideAt = Environment.TickCount64 + 1200;
    }

    // ================= 菜单动作 =================

    private void ToggleFullScreen()
    {
        _fullScreen = !_fullScreen;
        if (_fullScreen)
        {
            WindowStyle = WindowStyle.None;
            WindowState = WindowState.Maximized;
            _menu.Visibility = Visibility.Collapsed;
        }
        else
        {
            WindowStyle = WindowStyle.SingleBorderWindow;
            WindowState = WindowState.Maximized;
            _menu.Visibility = Visibility.Visible;
        }
        ShowChrome();
    }

    private void ShowAbout()
    {
        MessageBox.Show(this, "条漫阅读器 · 阶段 3\n\n本地漫画阅读器（只读，不解压落盘）\n渲染：D3D11 + Direct2D，D3D9Ex 共享面 → D3DImage\n格式：cbz/zip/epub/rar/cbr/7z/cb7/tar/cbt/文件夹\n\n按 F1 查看使用说明。",
            "关于", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    /// <summary>读内置的 Markdown 原文（编译进 exe，单一来源 = Design\使用说明.md）。</summary>
    private static string LoadHelpMarkdown()
    {
        using var s = typeof(MainWindow).Assembly.GetManifestResourceStream("Help.md")
            ?? throw new InvalidOperationException("找不到内置说明");
        using var r = new StreamReader(s);
        return r.ReadToEnd();
    }

    /// <summary>构造说明窗口：把 Markdown 渲染成排好版的 FlowDocument（不是显示 ### ** 原文）。</summary>
    private FrameworkElement BuildHelpContent(string markdown)
    {
        var viewer = new FlowDocumentScrollViewer
        {
            Document = MarkdownView.Build(markdown),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            IsToolBarVisible = false,
            IsSelectionEnabled = true,
            Padding = new Thickness(0),
            Background = Brushes.Transparent,
            Zoom = 100,
        };
        return viewer;
    }

    private Window BuildHelpWindow()
    {
        var md = LoadHelpMarkdown();
        var w = new Window
        {
            Title = "使用说明（Esc / F1 关闭）",
            Owner = this,
            Width = 980,
            Height = 820,
            MinWidth = 520,
            MinHeight = 400,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = new SolidColorBrush(Color.FromRgb(0x14, 0x16, 0x1C)),
            Content = BuildHelpContent(md),
        };
        w.PreviewKeyDown += (s, e) => { if (e.Key is Key.Escape or Key.F1) w.Close(); };
        Log.W($"[帮助] 打开使用说明（Markdown {md.Length} 字符，已渲染）");
        return w;
    }

    private void ShowHelp()
    {
        try { BuildHelpWindow().ShowDialog(); }
        catch (Exception ex)
        {
            Log.W($"打开说明失败：{ex.Message}");
            MessageBox.Show(this, $"使用说明读取失败：{ex.Message}", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    // ================= 输入 =================

    private void ApplyResize()
    {
        _canvas.Resize((int)Math.Round(ActualWidth * Dpi), (int)Math.Round(ActualHeight * Dpi));
    }

    private float Dpi
    {
        get
        {
            var src = PresentationSource.FromVisual(this);
            return (float)((src?.CompositionTarget.TransformToDevice.M11) ?? 1.0);
        }
    }

    private Point Physical(Point dip) => new(dip.X * Dpi, dip.Y * Dpi);

    private void OnWheel(object sender, MouseWheelEventArgs e)
    {
        if (_libraryVisible) return;
        if (_bottomBar?.IsMouseOver == true || _zoomPopup?.IsMouseOver == true || _panelCard?.IsMouseOver == true) return;   // 浮条/卡片上滚轮不翻页
        if (_canvas.IsPanelMode)
        {
            // 普通格仍一格一次；超长格由 canvas 决定先格内滚动、到边界才换格。
            _canvas.PanelWheel(e.Delta, BookPrefs.WheelPx * Dpi);
            UpdateProgressUi();
            e.Handled = true;
            return;
        }
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            var pos = Physical(e.GetPosition(_host));
            _canvas.ZoomAt((float)pos.X, (float)pos.Y, (float)Math.Pow(1.1, e.Delta / 120.0));
            UpdateZoomUi();
        }
        else if (_canvas.ReadMode != 0)
        {
            bool forward = e.Delta < 0;
            if (_canvas.Rtl) forward = !forward;
            _canvas.StepPage(forward ? 1 : -1);
            UpdateProgressUi();
        }
        else if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
        {
            _canvas.ScrollPx((e.Delta > 0 ? -30f : 30f) * Dpi);   // 精调：30px/格
        }
        else
        {
            int step = BookPrefs.WheelPx;                          // 浏览器手感：默认 120px/格（设置可调）
            _canvas.ScrollPx((e.Delta > 0 ? -step : step) * Dpi);
        }
        e.Handled = true;
    }

    private void OnDragStart(object sender, MouseButtonEventArgs e)
    {
        if (_libraryVisible) return;
        if (e.OriginalSource is DependencyObject d && IsChrome(d)) return;   // 点在菜单/浮条上不算拖拽
        CloseZoomPopup();   // 点阅读区空白处同样收起缩放弹层
        _dragging = true; _dragLast = e.GetPosition(this);
        CaptureMouse();
    }

    private bool IsChrome(DependencyObject d)
    {
        for (var cur = d; cur is not null; cur = VisualTreeHelper.GetParent(cur))
        {
            if (ReferenceEquals(cur, _bottomBar) || ReferenceEquals(cur, _zoomPopup) || ReferenceEquals(cur, _panelCard) || ReferenceEquals(cur, _menu) || ReferenceEquals(cur, _settingsPanel)) return true;
        }
        return false;
    }

    private void OnDragMove(object sender, MouseEventArgs e)
    {
        if (_libraryVisible) return;
        if (_bottomBar is not null && !_dragging)
        {
            var (inside, _, cy) = CursorInClient();
            if (inside && cy >= ActualHeight - 120) ShowChrome();
        }
        if (!_dragging) return;
        var p = e.GetPosition(this);
        _canvas.PanPhysical((float)((p.X - _dragLast.X) * Dpi), (float)((p.Y - _dragLast.Y) * Dpi));
        if (_canvas.IsPanelMode) UpdateProgressUi();   // 超长格上下拖时即时更新百分比/提示（普通格无变化）
        _dragLast = p;
    }

    private void OnDragEnd(object sender, MouseButtonEventArgs e)
    {
        if (_libraryVisible) return;
        _dragging = false;
        ReleaseMouseCapture();
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        // 书库可见时，键盘属于书库（搜索框、章节列表、Esc 返回）；这里只保留应用级快捷键。
        if (_libraryVisible)
        {
            bool libraryCtrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
            if (e.Key == Key.Escape && _settingsOpen) { CloseSettings(); e.Handled = true; }
            else if (e.Key == Key.F2) { ToggleSettings(); e.Handled = true; }
            else if (e.Key == Key.F11) { ToggleFullScreen(); e.Handled = true; }
            else if (e.Key == Key.F1) { ShowHelp(); e.Handled = true; }
            else if (_settingsOpen && (e.Key == Key.D1 || e.Key == Key.NumPad1)) { CycleWheelSpeed(); e.Handled = true; }
            else if (_settingsOpen && (e.Key == Key.D2 || e.Key == Key.NumPad2)) { _canvas.SetReadMode((_canvas.ReadMode + 1) % 3); RefreshSettingsRows(); e.Handled = true; }
            else if (_settingsOpen && (e.Key == Key.D3 || e.Key == Key.NumPad3)) { _canvas.SetReadMode(_canvas.ReadMode, !_canvas.Rtl); RefreshSettingsRows(); e.Handled = true; }
            else if (libraryCtrl && e.Key == Key.O) { OpenDialog(); e.Handled = true; }
            else if (libraryCtrl && e.Key == Key.D) { OpenFolderDialog(); e.Handled = true; }
            else if (libraryCtrl && e.Key == Key.L) { ShowLibrary(); e.Handled = true; }
            else if (libraryCtrl && e.Key == Key.W) { CloseCurrentManga(); e.Handled = true; }
            return;
        }
        // 缩放输入框聚焦时，把键盘交还给输入框（否则 PreviewKeyDown 全吞，回车/退格都不灵）
        if (_zoomInput?.IsKeyboardFocusWithin == true)
        {
            if (e.Key == Key.Escape) { CloseZoomPopup(); e.Handled = true; }
            return;
        }
        bool ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        switch (e.Key)
        {
            case Key.Escape:
                if (_zoomPopup?.Visibility == Visibility.Visible) { CloseZoomPopup(); break; }
                if (_panelRunning) { CancelPanelAnalysis(); break; }
                if (_panelCard?.Visibility == Visibility.Visible) { HidePanelCard(); break; }
                if (_canvas.IsPanelMode) { RestoreFromPanelMode(); break; }
                _canvas.ResetZoom(); UpdateZoomUi(); break;
            case Key.Space: PageOrScroll(0.92f); break;
            case Key.Up: PageOrScroll(-0.25f); break;
            case Key.Down: PageOrScroll(0.25f); break;
            case Key.Left when _canvas.IsPanelMode: _canvas.StepPanel(-1); UpdateProgressUi(); break;
            case Key.Right when _canvas.IsPanelMode: _canvas.StepPanel(1); UpdateProgressUi(); break;
            case Key.Left when _canvas.ReadMode != 0: _canvas.StepPage(_canvas.Rtl ? 1 : -1); UpdateProgressUi(); break;
            case Key.Right when _canvas.ReadMode != 0: _canvas.StepPage(_canvas.Rtl ? -1 : 1); UpdateProgressUi(); break;
            case Key.Home: _canvas.JumpToFraction(0); UpdateProgressUi(); break;
            case Key.End: _canvas.JumpToFraction(1); UpdateProgressUi(); break;
            case Key.PageDown: PageOrScroll(1f); break;
            case Key.PageUp: PageOrScroll(-1f); break;
            case Key.O when ctrl: OpenDialog(); break;
            case Key.D when ctrl: OpenFolderDialog(); break;
            case Key.W when ctrl: CloseCurrentManga(); break;
            case Key.B when ctrl: AddBookmarkAtCurrentPage(); break;
            case Key.L when ctrl: ShowLibrary(); break;
            case Key.G when ctrl: AnalyzePanels(); break;
            case Key.M when ctrl: _canvas.SetReadMode((_canvas.ReadMode + 1) % 3); SyncModeChecks(); break;
            case Key.T when ctrl: _canvas.SetReadMode(_canvas.ReadMode, !_canvas.Rtl); SyncModeChecks(); break;
            case Key.D1 when ctrl: _canvas.SetReadMode(0); SyncModeChecks(); break;
            case Key.D2 when ctrl: _canvas.SetReadMode(1); SyncModeChecks(); break;
            case Key.D3 when ctrl: _canvas.SetReadMode(2); SyncModeChecks(); break;
            case Key.D0 when ctrl: _canvas.ZoomFitWidth(); UpdateZoomUi(); break;
            case Key.D9 when ctrl: _canvas.ZoomFitHeight(); UpdateZoomUi(); break;
            case Key.D8 when ctrl: _canvas.ZoomFitPage(); UpdateZoomUi(); break;
            case Key.OemPlus when ctrl: _canvas.SetZoomAbs(_canvas.Zoom * 1.1f); UpdateZoomUi(); break;
            case Key.OemMinus when ctrl: _canvas.SetZoomAbs(_canvas.Zoom / 1.1f); UpdateZoomUi(); break;
            case Key.F1: ShowHelp(); break;
            case Key.F2: ToggleSettings(); break;
            case Key.F3: SetHudVisible(!_hudVisible); break;
            case Key.F11: ToggleFullScreen(); break;
            case Key.D1 or Key.NumPad1 when _settingsOpen: CycleWheelSpeed(); break;
            case Key.D2 or Key.NumPad2 when _settingsOpen: _canvas.SetReadMode((_canvas.ReadMode + 1) % 3); RefreshSettingsRows(); break;
            case Key.D3 or Key.NumPad3 when _settingsOpen: _canvas.SetReadMode(_canvas.ReadMode, !_canvas.Rtl); RefreshSettingsRows(); break;
        }
        e.Handled = true;
    }

    /// <summary>方向/翻页键：条漫=滚动，页漫=翻页。</summary>
    private void PageOrScroll(float screens)
    {
        if (_canvas.IsPanelMode)
        {
            _canvas.PanelStepOrScroll(screens);
            UpdateProgressUi();
        }
        else if (_canvas.ReadMode != 0)
        {
            _canvas.StepPage(screens > 0 ? 1 : -1);
            UpdateProgressUi();
        }
        else _canvas.ScrollScreens(screens);
    }

    private void OpenDialog()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "打开漫画文件（cbz/zip/epub/rar/cbr/7z/tar）",
            Filter = "全部漫画格式|*.cbz;*.zip;*.epub;*.rar;*.cbr;*.7z;*.cb7;*.tar;*.cbt|" +
                     "zip/cbz|*.cbz;*.zip|epub|*.epub|rar/cbr|*.rar;*.cbr|7z/cb7|*.7z;*.cb7|tar/cbt|*.tar;*.cbt|全部文件|*.*",
            InitialDirectory = BookPrefs.GetLastOpenDir() ?? ""
        };
        if (dlg.ShowDialog(this) == true) OpenPath(dlg.FileName);
    }

    private void OpenFolderDialog()
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "打开漫画文件夹（散图目录，或整部漫画的总目录）",
            InitialDirectory = BookPrefs.GetLastOpenDir() ?? ""
        };
        if (dlg.ShowDialog(this) == true) OpenPath(dlg.FolderName);
    }

    public void OpenPath(string path)
    {
        // 已经在书库里的根目录/整本压缩包：走书库多章流程，不重复建一本自动书。
        try
        {
            var existing = _db?.FindBookByRootPath(Path.GetFullPath(path));
            if (existing is { InLibrary: true })
            {
                OpenLibraryBook(existing.Id, null);
                return;
            }
        }
        catch (Exception ex) { Log.W($"书库路径预查失败（改按普通文件打开）：{ex.Message}"); }
        if (_libraryVisible) _libraryView?.SetBusy(true, "正在打开…");
        CancelPanelAnalysis();
        DetachUpscaleForSourceChange();
        if (_panelAutoButton is not null) _panelAutoButton.IsEnabled = false;
        try
        {
            // UI 线程零 IO：打开源/读进度/建档全在后台线程，完成后回 UI 线程装到画布
            Task.Run(() =>
            {
                IPageProvider? provider = null;
                try
                {
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    provider = PageSourceFactory.Open(path);
                    sw.Stop();
                    long openMs = sw.ElapsedMilliseconds;
                    long bookId = 0, chapterId = 0;
                    ProgressSnapshot? prog = null;
                    PanelAnalysisResult? cached = null;
                    int cacheDecision = 0;
                    bool panelRescan = false;
                    string? title = provider.Title;
                    string fp = SourceFingerprint(path);
                    bool isDir = Directory.Exists(path);
                    long sizeBytes = isDir ? 0 : new FileInfo(path).Length;
                    try
                    {
                        if (_db is not null)
                        {
                            (bookId, chapterId, title) = _db.EnsureBook(path, provider.Title,
                                provider.Pages.Count, sizeBytes, fp);
                            prog = _db.LoadProgress(bookId);
                            var cache = _db.LoadPanelCache(chapterId, fp);
                            if (cache is not null)
                            {
                                cacheDecision = cache.Decision;
                                if (cache.NeedsRescan) panelRescan = true;
                                else if (cache.Pages.Count == provider.Pages.Count)
                                {
                                    var built = PanelAnalyzer.BuildResult(fp, cache.Pages);
                                    if (built.Panels.Count > 0) cached = built;
                                }
                            }
                        }
                    }
                    catch (Exception ex) { Log.W($"建档/读进度/读分格缓存失败（不影响阅读）：{ex.Message}"); }

                    int suggested = ModeGuesser.Guess(provider);
                    IPageProvider opened = provider;
                    provider = null;   // 所有权交给 UI 线程的 SetProvider

                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        try
                        {
                            CancelPanelAnalysis();
                            BookPrefs.SetLastOpenDir(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path)));
                            var shown = title is { Length: > 0 } t ? t : Path.GetFileName(path);
                            Title = $"{shown} — ToonReader";
                            _sourcePath = path;
                            _sourceFingerprint = fp;
                            _sourceChapterId = chapterId;
                            _sourceChapters = null;
                            _currentLibraryBookId = 0;
                            _readingChapters = null;
                            _panelReady = cached;
                            _canvas.SetProvider(opened, _db, bookId, chapterId, prog);
                            _canvas.ApplySuggestedMode(suggested);
                            if (_opts.Zoom > 0) { _canvas.SetZoomAbs(_opts.Zoom); Log.W($"诊断：强制缩放 {_opts.Zoom:F2}x"); }
                            OnSourceOpenedForUpscale();
                            UpdatePanelModeUi();
                            UpdateProgressUi();
                            if (cached is not null && cacheDecision == 2)
                                ScheduleAutoPanel(cached, fp, chapterId);
                            else if (panelRescan && cacheDecision == 2)
                            {
                                Log.W("分格缓存检测算法已更新，自动重新分析");
                                AnalyzePanels(true);
                            }
                            Log.W($"源就绪 {path} 页数={opened.Pages.Count} 打开耗时={openMs}ms" +
                                  (prog is null ? "" : $" 上次位置 页{prog.PageIndex + 1} 偏移{prog.CanvasOffsetPx:F0}px 缩放{prog.ZoomScale:F2}x") +
                                  (cached is null ? (panelRescan ? $" 分格缓存为旧检测算法（决定={cacheDecision}）" : " 无分格缓存")
                                                  : $" 分格缓存决定={cacheDecision}"));
                            HideLibrary();
                            if (_emptyState is not null) _emptyState.Visibility = Visibility.Collapsed;
                            UpdateSourceDependentMenus();
                        }
                        catch (Exception ex)
                        {
                            Log.W($"装到画布失败 {path}: {ex.Message}");
                            opened.Dispose();
                            ReportOpenFailure($"打开失败：{ex.Message}");
                        }
                    }));
                }
                catch (Exception ex)
                {
                    provider?.Dispose();
                    Log.W($"打开失败 {path}: {ex}");
                    Dispatcher.BeginInvoke(new Action(() => ReportOpenFailure($"打开失败：{ex.Message}")));
                }
            });
        }
        catch (Exception ex)
        {
            Log.W($"打开失败 {path}: {ex}");
            ReportOpenFailure($"打开失败：{ex.Message}");
        }
    }

    /// <summary>进入书库：保存当前阅读进度、取消分格分析，把书库首页盖在阅读器上。
    /// 书库开关只影响界面可见性；阅读器当前源与位置保留，返回时用同一本书重新打开。</summary>
    private void ShowLibrary()
    {
        var library = _libraryView;
        if (library is null) return;
        try { if (!string.IsNullOrWhiteSpace(_sourcePath)) _canvas.SaveProgressNow(); }
        catch (Exception ex) { Log.W($"进入书库前保存进度失败：{ex.Message}"); }
        CancelPanelAnalysis();
        DetachUpscaleForSourceChange();
        CloseSettings();
        CloseZoomPopup();
        _dragging = false;
        if (IsMouseCaptured) ReleaseMouseCapture();
        if (_bottomBar is not null) _bottomBar.Visibility = Visibility.Collapsed;
        _hud.Visibility = Visibility.Collapsed;
        _libraryVisible = true;
        library.Visibility = Visibility.Visible;
        if (_emptyState is not null) _emptyState.Visibility = Visibility.Collapsed;
        library.ShowHome();
        Title = "书库 — ToonReader";
        UpdateSourceDependentMenus();
        library.Focus();
    }

    private void HideLibrary()
    {
        if (!_libraryVisible) return;
        _libraryVisible = false;
        CloseSettings();
        var library = _libraryView;
        if (library is not null)
        {
            library.SetBusy(false);
            library.Visibility = Visibility.Collapsed;
        }
        bool hasSource = !string.IsNullOrWhiteSpace(_sourcePath);
        if (_emptyState is not null)
            _emptyState.Visibility = hasSource ? Visibility.Collapsed : Visibility.Visible;
        _hud.Visibility = _hudVisible && hasSource ? Visibility.Visible : Visibility.Collapsed;
        if (!hasSource) Title = "ToonReader 条漫阅读器";
        UpdateSourceDependentMenus();
    }

    private void CloseSettings()
    {
        if (!_settingsOpen) return;
        _settingsOpen = false;
        if (_settingsPanel is not null) _settingsPanel.Visibility = Visibility.Collapsed;
    }

    private void ReportOpenFailure(string message)
    {
        if (_libraryVisible && _libraryView is not null)
        {
            _libraryView.SetBusy(false);
            _libraryView.ShowError(message);
        }
        else
        {
            _hud.Text = message;
            _hud.Visibility = Visibility.Visible;
        }
        if (_panelAutoButton is not null)
            _panelAutoButton.IsEnabled = !_libraryVisible && !_canvas.IsPanelMode && !string.IsNullOrEmpty(_sourcePath);
    }

    private void UpdateSourceDependentMenus()
    {
        bool open = _canvas is not null && _canvas.IsOpen && !string.IsNullOrWhiteSpace(_sourcePath);
        bool libraryBook = open && _currentLibraryBookId > 0;
        if (_closeCurrentMenuItem is not null) _closeCurrentMenuItem.IsEnabled = open;
        if (_setCoverMenuItem is not null) _setCoverMenuItem.IsEnabled = libraryBook && !_libraryVisible;
        if (_addBookmarkMenuItem is not null) _addBookmarkMenuItem.IsEnabled = libraryBook && !_libraryVisible;
        if (_manageBookmarksMenuItem is not null) _manageBookmarksMenuItem.IsEnabled = libraryBook;
        RefreshUpscaleMenus();
    }

    private ReadingChapterInfo? FindReadingChapter(int page)
    {
        var chapters = _readingChapters;
        if (chapters is null) return null;
        foreach (var c in chapters)
            if (c.PageCount > 0 && page >= c.StartPage && page < c.StartPage + c.PageCount)
                return c;
        return null;
    }

    /// <summary>关闭当前漫画：取消分析、保存进度、释放解码/分格/provider 资源并显示空状态。</summary>
    private void CloseCurrentManga(bool showToast = true)
    {
        if (_canvas is null || (!_canvas.IsOpen && string.IsNullOrWhiteSpace(_sourcePath)))
        {
            if (showToast) ShowToast("没有打开的漫画");
            return;
        }
        CancelPanelAnalysis();
        DetachUpscaleForSourceChange();
        try { _canvas.CloseProvider(); }
        catch (Exception ex) { Log.W($"关闭当前漫画时释放资源失败：{ex.Message}"); }
        _sourcePath = null;
        _sourceFingerprint = "";
        _sourceChapterId = 0;
        _sourceChapters = null;
        _currentLibraryBookId = 0;
        _readingChapters = null;
        _panelReady = null;
        _pendingAutoPanel = null;
        CloseZoomPopup();
        CloseSettings();
        if (_bottomBar is not null) _bottomBar.Visibility = Visibility.Collapsed;
        _hud.Visibility = Visibility.Collapsed;
        if (_libraryVisible)
        {
            if (_emptyState is not null) _emptyState.Visibility = Visibility.Collapsed;
            Title = "书库 — ToonReader";
        }
        else
        {
            if (_emptyState is not null) _emptyState.Visibility = Visibility.Visible;
            Title = "ToonReader 条漫阅读器";
        }
        UpdatePanelModeUi();
        UpdateProgressUi();
        UpdateSourceDependentMenus();
        if (showToast) ShowToast("已关闭当前漫画，解码与分格资源已释放");
    }

    private void SetCurrentPageAsCover()
    {
        if (_libraryVisible || _currentLibraryBookId <= 0 || _readingChapters is null || !_canvas.IsOpen)
        {
            ShowToast("请先打开书库中的漫画，再设置封面", true);
            return;
        }
        var chapter = FindReadingChapter(_canvas.CurrentPageIdx);
        if (chapter is null)
        {
            ShowToast("当前页没有对应的章节信息", true);
            return;
        }
        long bookId = _currentLibraryBookId;
        var db = _db;
        if (db is null) { ShowToast("书库数据库不可用", true); return; }
        int local = Math.Clamp(_canvas.CurrentPageIdx - chapter.StartPage, 0, Math.Max(0, chapter.PageCount - 1));
        string chapterPath = chapter.FilePath;
        string coverPath = LibraryCover.PathFor(bookId);
        ShowToast("正在生成封面…");
        Task.Run(() =>
        {
            bool ok;
            string? error;
            try { ok = PageThumbnails.SavePage(chapterPath, local, coverPath, 720, 90, out error); }
            catch (Exception ex) { ok = false; error = ex.Message; }
            if (ok)
            {
                try { db.MarkCoverCustom(bookId, true); }
                catch (Exception ex) { ok = false; error = ex.Message; }
            }
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (ok) ShowToast("已把当前页设为书库封面");
                else ShowToast($"设置封面失败：{error}", true);
            }));
        });
    }

    private void AddBookmarkAtCurrentPage()
    {
        if (_libraryVisible || _currentLibraryBookId <= 0 || _readingChapters is null || !_canvas.IsOpen)
        {
            ShowToast("书签只保存在书库漫画中，请先打开书库中的漫画", true);
            return;
        }
        int page = _canvas.CurrentPageIdx;
        var chapter = FindReadingChapter(page);
        if (chapter is null)
        {
            ShowToast("当前页没有对应的章节信息", true);
            return;
        }
        string? note = TextPromptDialog.Show(this, "添加书签",
            $"记录当前页（{chapter.Label} 第 {Math.Clamp(page - chapter.StartPage, 0, Math.Max(0, chapter.PageCount - 1)) + 1} 页）。\n备注可以留空，之后可在书库详情页的书签标签中修改。",
            "", true, "保存书签");
        if (note is null) return;
        long bookId = _currentLibraryBookId;
        var db = _db;
        if (db is null) { ShowToast("书库数据库不可用", true); return; }
        int local = Math.Clamp(page - chapter.StartPage, 0, Math.Max(0, chapter.PageCount - 1));
        int chapterCount = Math.Max(1, chapter.PageCount);
        string thumbFile = BookmarkAssets.NewFileName();
        string thumbPath = BookmarkAssets.PathFor(thumbFile);
        long chapterId = chapter.Id;
        string label = chapter.Label;
        string chapterTitle = chapter.Title;
        string chapterPath = chapter.FilePath;
        ShowToast("正在保存书签…");
        Task.Run(() =>
        {
            bool thumbOk;
            string? thumbError = null;
            try { thumbOk = PageThumbnails.SavePage(chapterPath, local, thumbPath, 240, 82, out thumbError); }
            catch (Exception ex) { thumbOk = false; thumbError = ex.Message; }
            if (!thumbOk)
            {
                try { if (File.Exists(thumbPath)) File.Delete(thumbPath); } catch { }
                thumbFile = "";
            }
            long id = 0;
            string dbError = "";
            try
            {
                id = db.AddBookmark(bookId, chapterId, label, chapterTitle, local, chapterCount, page, note,
                    thumbOk ? thumbFile : null);
            }
            catch (Exception ex) { dbError = ex.Message; }
            if (id == 0)
            {
                try { if (File.Exists(thumbPath)) File.Delete(thumbPath); } catch { }
            }
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (id == 0) ShowToast($"添加书签失败：{dbError}", true);
                else if (!thumbOk) ShowToast($"已添加书签，但缩略图生成失败：{thumbError}", true);
                else ShowToast($"已添加书签：{label} 第 {local + 1} 页");
            }));
        });
    }

    private void OpenCurrentBookBookmarks()
    {
        long bookId = _currentLibraryBookId;
        if (bookId <= 0)
        {
            ShowToast("请先打开书库中的漫画", true);
            return;
        }
        ShowLibrary();
        _libraryView?.ShowBookmarks(bookId);
    }

    /// <summary>打开书库里的一本书（可指定真实章节 id 跳章首）。后台先做一次增量刷新，
    /// 再按数据库里的章节顺序构造 BookProvider，并复用与自动打开相同的分格缓存/进度逻辑。
    /// 进度与分格缓存锚定隐藏源章 id；回写进度时按页映射回真实章节 id。</summary>
    private void OpenLibraryBook(long bookId, long? chapterId = null, int chapterLocalPage = 0,
        int fallbackGlobalPageIndex = -1)
    {
        var db = _db;
        var library = _libraryView;
        if (db is null)
        {
            ReportOpenFailure("打开失败：书库数据库不可用。");
            return;
        }
        if (_libraryVisible && library is not null) library.SetBusy(true, "正在打开…");
        CancelPanelAnalysis();
        DetachUpscaleForSourceChange();
        if (_panelAutoButton is not null) _panelAutoButton.IsEnabled = false;

        Task.Run(() =>
        {
            IPageProvider? provider = null;
            try
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                try { LibraryService.RefreshBook(db, bookId); }
                catch (Exception ex) { Log.W($"书库打开前刷新失败（继续用已有章节）：{ex.Message}"); }
                var info = db.GetLibraryBook(bookId) ?? throw new InvalidOperationException("这本书已不在书库中。");
                var chapters = db.GetLibraryChapters(bookId);
                if (chapters.Count == 0) throw new InvalidOperationException("这本书里还没有可读的章节。");

                long sourceId = db.GetSourceChapterId(bookId);
                if (sourceId == 0)
                {
                    sourceId = db.EnsureSourceChapter(bookId, info.Title, chapters.Sum(c => c.EntryCount),
                        chapters.Sum(c => c.SizeBytes), LibraryScanner.LibraryFingerprint(chapters));
                }
                string title = string.IsNullOrWhiteSpace(info.Title) ? "未命名" : info.Title;
                var specs = chapters.Select(c => new BookProvider.Chapter(c.FilePath, c.Label)).ToList();
                string sourcePath = string.IsNullOrWhiteSpace(info.RootPath) ? chapters[0].FilePath : info.RootPath!;
                var bookProvider = new BookProvider(specs, sourcePath, title);
                provider = bookProvider;

                ProgressSnapshot? progress = db.LoadProgress(bookId);
                bool jumped = false;
                if (chapterId is > 0)
                {
                    int index = chapters.FindIndex(c => c.Id == chapterId.Value);
                    if (index >= 0 && index < bookProvider.ChapterCount)
                    {
                        int count = bookProvider.ChapterPageCount(index);
                        int local = Math.Clamp(chapterLocalPage, 0, Math.Max(0, count - 1));
                        progress = new ProgressSnapshot
                        {
                            BookId = bookId,
                            ChapterId = chapterId.Value,
                            PageIndex = bookProvider.ChapterPageStart(index) + local,
                            CanvasOffsetPx = 0,
                            ZoomScale = progress?.ZoomScale ?? 1f,
                            Mode = progress?.Mode ?? 0,
                        };
                        jumped = true;
                    }
                    else Log.W($"书库跳章失败（章节已不存在）：book={bookId} chapter={chapterId}");
                }
                if (!jumped && fallbackGlobalPageIndex >= 0)
                {
                    progress = new ProgressSnapshot
                    {
                        BookId = bookId,
                        ChapterId = progress?.ChapterId ?? sourceId,
                        PageIndex = Math.Clamp(fallbackGlobalPageIndex, 0, Math.Max(0, bookProvider.Pages.Count - 1)),
                        CanvasOffsetPx = 0,
                        ZoomScale = progress?.ZoomScale ?? 1f,
                        Mode = progress?.Mode ?? 0,
                    };
                }

                string fp = LibraryScanner.LibraryFingerprint(chapters);
                PanelAnalysisResult? cached = null;
                int cacheDecision = 0;
                bool panelRescan = false;
                PanelCacheRecord? cache = null;
                try { cache = db.LoadPanelCache(sourceId, fp); }
                catch (Exception ex) { Log.W($"读取分格缓存失败：{ex.Message}"); }
                if (cache is not null)
                {
                    cacheDecision = cache.Decision;
                    if (cache.NeedsRescan) panelRescan = true;
                    else if (cache.Pages.Count == bookProvider.Pages.Count)
                    {
                        var built = PanelAnalyzer.BuildResult(fp, cache.Pages);
                        if (built.Panels.Count > 0) cached = built;
                    }
                }

                long[] chapterIds = chapters.Select(c => c.Id).ToArray();
                long sourceChapterId = sourceId;
                var readingChapters = new List<ReadingChapterInfo>(chapters.Count);
                for (int i = 0; i < chapters.Count && i < bookProvider.ChapterCount; i++)
                {
                    readingChapters.Add(new ReadingChapterInfo(chapters[i].Id, chapters[i].Label,
                        chapters[i].Title, chapters[i].FilePath, bookProvider.ChapterPageStart(i),
                        bookProvider.ChapterPageCount(i)));
                }
                Func<int, long> chapterIdForPage = page =>
                {
                    try
                    {
                        int ci = bookProvider.ChapterOf(page).ChapterIndex;
                        return (uint)ci < (uint)chapterIds.Length ? chapterIds[ci] : sourceChapterId;
                    }
                    catch { return sourceChapterId; }
                };
                int suggested = ModeGuesser.Guess(bookProvider);
                IPageProvider opened = bookProvider;
                provider = null;   // 所有权交给 UI 线程
                sw.Stop();
                long openMs = sw.ElapsedMilliseconds;
                string titleForLog = title;
                string sourceForLog = sourcePath;
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    bool attached = false;
                    try
                    {
                        CancelPanelAnalysis();
                        string forDir = string.IsNullOrWhiteSpace(info.RootPath) ? chapters[0].FilePath : info.RootPath!;
                        try { BookPrefs.SetLastOpenDir(Path.GetDirectoryName(Path.GetFullPath(forDir))); } catch { }
                        Title = $"{titleForLog} — ToonReader";
                        _sourcePath = sourceForLog;
                        _sourceFingerprint = fp;
                        _sourceChapterId = sourceId;
                        // 保留入库时的原始标签：BookProvider 会给打开失败的章追加"(跳过)"，
                        // 重分析时再拿这份列表重建，避免反复打开失败时标签越叠越长。
                        _sourceChapters = specs;
                        _currentLibraryBookId = bookId;
                        _readingChapters = readingChapters;
                        _panelReady = cached;
                        try
                        {
                            _canvas.SetProvider(opened, db, bookId, sourceId, progress, chapterIdForPage);
                            attached = true;
                            _canvas.ApplySuggestedMode(suggested);
                            if (_opts.Zoom > 0) { _canvas.SetZoomAbs(_opts.Zoom); Log.W($"诊断：强制缩放 {_opts.Zoom:F2}x"); }
                            OnSourceOpenedForUpscale();
                            UpdatePanelModeUi();
                            UpdateProgressUi();
                            if (cached is not null && cacheDecision == 2)
                                ScheduleAutoPanel(cached, fp, sourceId);
                            else if (panelRescan && cacheDecision == 2)
                            {
                                Log.W("分格缓存检测算法已更新，自动重新分析");
                                AnalyzePanels(true);
                            }
                            HideLibrary();
                            if (_emptyState is not null) _emptyState.Visibility = Visibility.Collapsed;
                            UpdateSourceDependentMenus();
                        }
                        catch (Exception ex)
                        {
                            if (!attached) opened.Dispose();
                            Log.W($"书库装到画布失败 book={bookId}: {ex}");
                            if (attached)
                            {
                                HideLibrary();
                                _hud.Text = $"打开后初始化失败：{ex.Message}";
                                _hud.Visibility = Visibility.Visible;
                            }
                            else ReportOpenFailure($"打开失败：{ex.Message}");
                            return;
                        }
                        Log.W($"书库源就绪 book={bookId} 名称={titleForLog} 章数={chapters.Count} 页数={opened.Pages.Count} " +
                              $"耗时={openMs}ms 目标章={chapterId?.ToString() ?? "-"} " +
                              (cached is null ? (panelRescan ? $"分格缓存为旧检测算法（决定={cacheDecision}）" : "无分格缓存")
                                              : $"分格缓存决定={cacheDecision}"));
                    }
                    catch (Exception ex)
                    {
                        Log.W($"书库装到画布失败 book={bookId}: {ex}");
                        if (!attached) opened.Dispose();
                        ReportOpenFailure($"打开失败：{ex.Message}");
                    }
                }));
            }
            catch (Exception ex)
            {
                provider?.Dispose();
                Log.W($"书库打开失败 book={bookId}: {ex}");
                Dispatcher.BeginInvoke(new Action(() => ReportOpenFailure($"打开失败：{ex.Message}")));
            }
        });
    }

    // ================= 设置面板（F2） =================

    private bool _settingsOpen;
    private readonly List<TextBlock> _settingsRows = new();
    private Border? _settingsPanel;

    private void ToggleSettings()
    {
        if (_settingsPanel is null) BuildSettingsPanel();
        _settingsOpen = !_settingsOpen;
        _settingsPanel!.Visibility = _settingsOpen ? Visibility.Visible : Visibility.Collapsed;
        if (_settingsOpen) { RefreshSettingsRows(); ShowChrome(); }
    }

    /// <summary>滚轮速度循环：120（浏览器手感）→240→480→60。</summary>
    private void CycleWheelSpeed()
    {
        int cur = BookPrefs.WheelPx;
        int next = cur switch { < 120 => 120, < 240 => 240, < 480 => 480, _ => 60 };
        BookPrefs.SetWheelPx(next);
        Log.W($"滚轮速度 → {next}px/格");
        RefreshSettingsRows();
    }

    private void RefreshSettingsRows()
    {
        PanelCacheStats? cacheStats = null;
        try { cacheStats = _db?.GetPanelCacheStats(); }
        catch (Exception ex) { Log.W($"读取分格缓存统计失败：{ex.Message}"); }
        UpscaleCacheStats? upscaleStats = null;
        try { upscaleStats = _upscaleCache.GetStats(); }
        catch (Exception ex) { Log.W($"读取 AI 缓存统计失败：{ex.Message}"); }
        string cacheLine = cacheStats is null
            ? "分格缓存：不可用"
            : $"分格缓存：{cacheStats.Chapters} 章 / {cacheStats.Pages} 页 / 决策 {cacheStats.Decisions} 条 / JSON {FormatBytes(cacheStats.JsonBytes)}";
        string aiCacheLine = upscaleStats is null
            ? "AI 增强缓存：不可用"
            : $"AI 增强缓存：{upscaleStats.Entries} 个源 / {upscaleStats.Pages} 页 / {FormatBytes(upscaleStats.Bytes)}（LRU 上限 {FormatBytes(upscaleStats.LimitBytes)}）";
        var lines = new List<string>
        {
            "阅读设置（F2 关闭）",
            "",
            $"[1] 滚轮速度        {BookPrefs.WheelPx} px/格   （循环 120→240→480→60）",
            $"[2] 阅读模式        {_canvas.ModeName}   （循环 条漫→单页→双页）",
            $"[3] 双页方向        {(_canvas.Rtl ? "右开（日漫）" : "左开")}   （切换）",
            $"[4] 解码宽度        {_canvas.DecodeHintNow} px   （随窗口自动）",
            $"AI 超分状态       {UpscaleSettingsStatus()}",
            "",
            "F1 使用说明 · F3 调试信息 · F11 全屏",
            "Ctrl+O 开文件 · Ctrl+D 开文件夹/整部漫画 · Ctrl+L 书库",
            "Ctrl+W 关闭当前漫画 · Ctrl+B 添加当前页书签",
            "滚轮滚动 · Shift+滚轮精调 · Ctrl+滚轮缩放 · 空格翻屏",
            "自动分格：Ctrl+G 分析/启用 · Esc 或“恢复原样”退出",
            "AI 超分：底部按钮或“AI 超分”菜单开启；进度条只跳已处理前缀",
            "",
            cacheLine,
            aiCacheLine,
            $"AI 缓存目录：{upscaleStats?.Root ?? _upscaleCache.Root}",
            $"库文件：{_db?.DbPath}",
        };
        for (int i = 0; i < _settingsRows.Count && i < lines.Count; i++) _settingsRows[i].Text = lines[i];
    }

    private void BuildSettingsPanel()
    {
        var stack = new StackPanel();
        for (int i = 0; i < 22; i++)
        {
            var tb = new TextBlock { FontSize = 14, Margin = new Thickness(0, 2, 0, 2), Foreground = Brushes.White };
            _settingsRows.Add(tb);
            stack.Children.Add(tb);
        }
        _settingsClearPanelButton = new Button
        {
            Content = "清除自动分格缓存（下次重新分析）",
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 12, 0, 0),
            Padding = new Thickness(10, 4, 10, 4),
            Style = DarkButtonStyle(),
        };
        _settingsClearPanelButton.Click += (s, e) => ClearPanelCaches();
        stack.Children.Add(_settingsClearPanelButton);
        _settingsClearUpscaleButton = new Button
        {
            Content = "清除 AI 超分缓存（停止任务并释放全部增强 JPEG）",
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 8, 0, 0),
            Padding = new Thickness(10, 4, 10, 4),
            Style = DarkButtonStyle(),
        };
        _settingsClearUpscaleButton.Click += (s, e) => ClearUpscaleCache();
        stack.Children.Add(_settingsClearUpscaleButton);
        _settingsPanel = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xF2, 0x14, 0x16, 0x1C)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0xFF, 0x3A, 0x6E, 0xA5)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(18),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
            Child = stack,
        };
        Panel.SetZIndex(_settingsPanel, 50);
        _stage.Children.Add(_settingsPanel);
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        return $"{bytes / (1024.0 * 1024.0):F1} MB";
    }
}
