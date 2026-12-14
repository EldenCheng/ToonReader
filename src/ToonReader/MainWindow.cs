using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.IO;

namespace ToonReader;

public sealed class MainWindow : Window
{
    private readonly RunOptions _opts;
    private readonly Image _host;
    private readonly TextBlock _hud;
    private readonly ReaderCanvas _canvas;
    private readonly System.Windows.Threading.DispatcherTimer _hudTimer;
    private readonly System.Windows.Threading.DispatcherTimer _resizeDebounce;
    private readonly LibraryDb? _db;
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

        DockPanel.SetDock(_menu, Dock.Top);
        _root.Children.Add(_menu);
        _root.Children.Add(_stage);
        Content = _root;

        _canvas = new ReaderCanvas(_host);
        _db = LibraryDb.Open();
        _canvas.AutoScrollScreensPerSec = opts.AutoScrollScreensPerSec;
        _canvas.ZoomTest = opts.ZoomTest;
        _canvas.DumpAtSec = opts.DumpAtSec;
        _canvas.DumpPath = opts.DumpPath;
        _canvas.ProbeMagenta = opts.ProbeMagenta;

        SourceInitialized += (s, e) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            _canvas.InitDevices(_hwnd);
        };
        Loaded += (s, e) =>
        {
            ApplyResize();
            if (opts.StartMode >= 0) _canvas.SetReadMode(opts.StartMode);   // 诊断：启动即切模式
            if (opts.Path is not null) OpenPath(opts.Path);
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
            if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
                OpenPath(files[0]);
        };
        Closing += (s, e) => { Log.W(_canvas.ExitSummary()); _canvas.Dispose(); _db?.Dispose(); };

        // Loaded 优先级（高于渲染）：渲染循环满载时 Background 级会饿死（首轮回归实测踩中）；
        // Tick 里顺带 InvalidateVisual，兜底唤醒后台解码完成后的重绘（空闲跳绘模式下合成停摆）
        _hudTimer = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Loaded)
        { Interval = TimeSpan.FromMilliseconds(400) };
        _hudTimer.Tick += (s, e) =>
        {
            _canvas.SampleFps(0.4);
            if (_hudVisible) _hud.Text = _canvas.Hud();
            UpdateProgressUi();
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
            Log.W($"autoclose 看门狗关窗（{opts.AutoCloseSec}s）");
            Close();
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
        file.Items.Add(Mi("打开文件…", "Ctrl+O", OpenDialog));
        file.Items.Add(Mi("打开文件夹／整部漫画…", "Ctrl+D", OpenFolderDialog));
        file.Items.Add(new Separator());
        file.Items.Add(Mi("退出", "Alt+F4", Close));

        var view = new MenuItem { Header = "视图(_V)" };
        view.Items.Add(Mi("条漫连续", "Ctrl+1", () => { _canvas.SetReadMode(0); SyncModeChecks(); }));
        view.Items.Add(Mi("单页", "Ctrl+2", () => { _canvas.SetReadMode(1); SyncModeChecks(); }));
        view.Items.Add(Mi("双页", "Ctrl+3", () => { _canvas.SetReadMode(2); SyncModeChecks(); }));
        view.Items.Add(new Separator());
        view.Items.Add(Mi("双页右开切换", "Ctrl+T", () => { _canvas.SetReadMode(_canvas.ReadMode, !_canvas.Rtl); SyncModeChecks(); }));
        view.Items.Add(new Separator());
        view.Items.Add(Mi("回到开头", "Home", () => _canvas.JumpToFraction(0)));
        view.Items.Add(Mi("跳到结尾", "End", () => _canvas.JumpToFraction(1)));
        view.Items.Add(new Separator());
        _hudMenuItem = new MenuItem { Header = "显示调试信息", InputGestureText = "F3", IsCheckable = true, IsChecked = _hudVisible };
        _hudMenuItem.Click += (s, e) => SetHudVisible(_hudMenuItem.IsChecked);
        view.Items.Add(_hudMenuItem);
        view.Items.Add(Mi("全屏切换", "F11", ToggleFullScreen));

        var zoom = new MenuItem { Header = "缩放(_Z)" };
        zoom.Items.Add(Mi("适合宽度（100%）", "Ctrl+0", () => { _canvas.ZoomFitWidth(); UpdateZoomUi(); }));
        zoom.Items.Add(Mi("适合高度", "Ctrl+9", () => { _canvas.ZoomFitHeight(); UpdateZoomUi(); }));
        zoom.Items.Add(Mi("适合页面", "Ctrl+8", () => { _canvas.ZoomFitPage(); UpdateZoomUi(); }));
        zoom.Items.Add(new Separator());
        zoom.Items.Add(Mi("放大", "Ctrl+=", () => { _canvas.SetZoomAbs(_canvas.Zoom * 1.1f); UpdateZoomUi(); }));
        zoom.Items.Add(Mi("缩小", "Ctrl+-", () => { _canvas.SetZoomAbs(_canvas.Zoom / 1.1f); UpdateZoomUi(); }));
        zoom.Items.Add(Mi("复位", "Esc", () => { _canvas.ResetZoom(); UpdateZoomUi(); }));

        var settings = new MenuItem { Header = "设置(_S)" };
        settings.Items.Add(Mi("阅读设置…", "F2", ToggleSettings));

        var help = new MenuItem { Header = "帮助(_H)" };
        help.Items.Add(Mi("使用说明", "F1", ShowHelp));
        help.Items.Add(new Separator());
        help.Items.Add(Mi("关于", null!, ShowAbout));

        _menu.Items.Add(file);
        _menu.Items.Add(view);
        _menu.Items.Add(zoom);
        _menu.Items.Add(settings);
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
            MinWidth = 96,
            TextAlignment = TextAlignment.Right,
        };

        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(_zoomLabel, 0); row.Children.Add(_zoomLabel);
        Grid.SetColumn(_progressSlider, 1); row.Children.Add(_progressSlider);
        Grid.SetColumn(_pageLabel, 2); row.Children.Add(_pageLabel);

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

        panel.Children.Add(new TextBlock { Text = $"（{ReaderCanvas.ZoomMin*100:F0} ~ {ReaderCanvas.ZoomMax*100:F0} 之间，100 = 适合宽度）", FontSize = 11, Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0xA0, 0xAC)), Margin = new Thickness(0, 4, 0, 8) });

        void AddPreset(string label, Action act)
        {
            var b = new Button { Content = label, HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 3, 0, 0), Padding = new Thickness(6, 4, 6, 4), FontSize = 13 };
            b.Click += (s, e) => { act(); UpdateZoomUi(); };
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
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 20, 64),
            Visibility = Visibility.Collapsed,
            Child = panel,
        };
        _stage.Children.Add(_zoomPopup);
        ApplyDarkChrome(panel);
    }

    private void ApplyZoomInput()
    {
        if (_zoomInput is null) return;
        var s = _zoomInput.Text.Trim().TrimEnd('%');
        if (double.TryParse(s, out var pct) && pct >= ReaderCanvas.ZoomMin * 100 && pct <= ReaderCanvas.ZoomMax * 100)
        {
            _canvas.SetZoomAbs((float)(pct / 100.0));
            UpdateZoomUi();
        }
        else
        {
            _zoomInput.Text = $"{_canvas.Zoom * 100:F0}";
        }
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

    private void UpdateProgressUi()
    {
        var (frac, label) = _canvas.Progress;
        if (_progressSlider is not null && !_progressDragging)
        {
            _progressSlider.Value = frac;
            _progressSlider.ToolTip = label;
        }
        if (_pageLabel is not null) _pageLabel.Text = label;
        UpdateZoomUi();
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
        MessageBox.Show(this, "条漫阅读器 · 阶段 1\n\n本地漫画阅读器（只读，不解压落盘）\n渲染：D3D11 + Direct2D，D3D9Ex 共享面 → D3DImage\n格式：cbz/zip/epub/rar/cbr/7z/cb7/tar/cbt/文件夹\n\n按 F1 查看使用说明。",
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
        if (_bottomBar?.IsMouseOver == true || _zoomPopup?.IsMouseOver == true) return;   // 浮条上滚轮不翻页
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
        if (e.OriginalSource is DependencyObject d && IsChrome(d)) return;   // 点在菜单/浮条上不算拖拽
        _dragging = true; _dragLast = e.GetPosition(this);
        CaptureMouse();
    }

    private bool IsChrome(DependencyObject d)
    {
        for (var cur = d; cur is not null; cur = VisualTreeHelper.GetParent(cur))
        {
            if (ReferenceEquals(cur, _bottomBar) || ReferenceEquals(cur, _zoomPopup) || ReferenceEquals(cur, _menu) || ReferenceEquals(cur, _settingsPanel)) return true;
        }
        return false;
    }

    private void OnDragMove(object sender, MouseEventArgs e)
    {
        if (_bottomBar is not null && !_dragging)
        {
            var (inside, _, cy) = CursorInClient();
            if (inside && cy >= ActualHeight - 120) ShowChrome();
        }
        if (!_dragging) return;
        var p = e.GetPosition(this);
        _canvas.PanPhysical((float)((p.X - _dragLast.X) * Dpi), (float)((p.Y - _dragLast.Y) * Dpi));
        _dragLast = p;
    }

    private void OnDragEnd(object sender, MouseButtonEventArgs e)
    {
        _dragging = false;
        ReleaseMouseCapture();
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        bool ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        switch (e.Key)
        {
            case Key.Escape: _canvas.ResetZoom(); UpdateZoomUi(); break;
            case Key.Space: PageOrScroll(0.92f); break;
            case Key.Up: PageOrScroll(-0.25f); break;
            case Key.Down: PageOrScroll(0.25f); break;
            case Key.Left when _canvas.ReadMode != 0: _canvas.StepPage(_canvas.Rtl ? 1 : -1); UpdateProgressUi(); break;
            case Key.Right when _canvas.ReadMode != 0: _canvas.StepPage(_canvas.Rtl ? -1 : 1); UpdateProgressUi(); break;
            case Key.Home: _canvas.JumpToFraction(0); UpdateProgressUi(); break;
            case Key.End: _canvas.JumpToFraction(1); UpdateProgressUi(); break;
            case Key.PageDown: PageOrScroll(1f); break;
            case Key.PageUp: PageOrScroll(-1f); break;
            case Key.O when ctrl: OpenDialog(); break;
            case Key.D when ctrl: OpenFolderDialog(); break;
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
        if (_canvas.ReadMode != 0)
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
        try
        {
            // UI 线程零 IO：打开源/读进度/建档全在后台线程，完成后回 UI 线程装到画布
            Task.Run(() =>
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var provider = PageSourceFactory.Open(path);
                sw.Stop();
                long openMs = sw.ElapsedMilliseconds;
                long bookId = 0, chapterId = 0;
                ProgressSnapshot? prog = null;
                string? title = provider.Title;
                try
                {
                    if (_db is not null)
                    {
                        var info = new FileInfo(path);
                        string fp = Directory.Exists(path)
                            ? "dir"
                            : $"{info.Length}:{info.LastWriteTimeUtc.Ticks}";
                        (bookId, chapterId, title) = _db.EnsureBook(path, provider.Title,
                            provider.Pages.Count, Directory.Exists(path) ? 0 : info.Length, fp);
                        prog = _db.LoadProgress(bookId);
                    }
                }
                catch (Exception ex) { Log.W($"建档/读进度失败（不影响阅读）：{ex.Message}"); }

                int suggested = ModeGuesser.Guess(provider);

                Dispatcher.BeginInvoke(new Action(() =>
                {
                    try
                    {
                        BookPrefs.SetLastOpenDir(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path)));
                        var shown = title is { Length: > 0 } t ? t : Path.GetFileName(path);
                        Title = $"{shown} — ToonReader";
                        _canvas.SetProvider(provider, _db, bookId, chapterId, prog);
                        _canvas.ApplySuggestedMode(suggested);
                        if (_opts.Zoom > 0) { _canvas.SetZoomAbs(_opts.Zoom); Log.W($"诊断：强制缩放 {_opts.Zoom:F2}x"); }
                        UpdateProgressUi();
                        Log.W($"源就绪 {path} 页数={provider.Pages.Count} 打开耗时={openMs}ms" +
                              (prog is null ? "" : $" 上次位置 页{prog.PageIndex + 1} 偏移{prog.CanvasOffsetPx:F0}px 缩放{prog.ZoomScale:F2}x"));
                    }
                    catch (Exception ex) { Log.W($"装到画布失败 {path}: {ex.Message}"); }
                }));
            });
        }
        catch (Exception ex)
        {
            Log.W($"打开失败 {path}: {ex.Message}");
            _hud.Text = $"打开失败：{ex.Message}";
            _hud.Visibility = Visibility.Visible;
        }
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
        var lines = new List<string>
        {
            "阅读设置（F2 关闭）",
            "",
            $"[1] 滚轮速度        {BookPrefs.WheelPx} px/格   （循环 120→240→480→60）",
            $"[2] 阅读模式        {_canvas.ModeName}   （循环 条漫→单页→双页）",
            $"[3] 双页方向        {(_canvas.Rtl ? "右开（日漫）" : "左开")}   （切换）",
            $"[4] 解码宽度        {_canvas.DecodeHintNow} px   （随窗口自动）",
            "",
            "F1 使用说明 · F3 调试信息 · F11 全屏",
            "Ctrl+O 开文件 · Ctrl+D 开文件夹/整部漫画",
            "滚轮滚动 · Shift+滚轮精调 · Ctrl+滚轮缩放 · 空格翻屏",
            "",
            $"库文件：{_db?.DbPath}",
        };
        for (int i = 0; i < _settingsRows.Count && i < lines.Count; i++) _settingsRows[i].Text = lines[i];
    }

    private void BuildSettingsPanel()
    {
        var stack = new StackPanel();
        for (int i = 0; i < 12; i++)
        {
            var tb = new TextBlock { FontSize = 14, Margin = new Thickness(0, 2, 0, 2), Foreground = Brushes.White };
            _settingsRows.Add(tb);
            stack.Children.Add(tb);
        }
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
        _stage.Children.Add(_settingsPanel);
    }
}





