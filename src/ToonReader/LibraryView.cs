using System.IO;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

namespace ToonReader;

/// <summary>书库界面（纯代码构建，不使用 XAML）：默认首页 = 最近阅读大卡片 + 全部书籍封面网格，
/// 点击书进入详情页（章节列表，点击章首跳读）。添加/刷新/打开都由后台线程做 IO，UI 不卡。</summary>
public sealed class LibraryView : Border
{
    private static SolidColorBrush Brush(byte r, byte g, byte b)
    {
        var br = new SolidColorBrush(Color.FromRgb(r, g, b));
        br.Freeze();
        return br;
    }

    private static SolidColorBrush BrushA(byte a, byte r, byte g, byte b)
    {
        var br = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        br.Freeze();
        return br;
    }

    private static readonly SolidColorBrush PageBg = Brush(0x0F, 0x11, 0x16);
    private static readonly SolidColorBrush HeaderBg = Brush(0x16, 0x19, 0x21);
    private static readonly SolidColorBrush PanelBg = Brush(0x1A, 0x1F, 0x2A);
    private static readonly SolidColorBrush PanelHover = Brush(0x21, 0x27, 0x34);
    private static readonly SolidColorBrush CardBg = Brush(0x18, 0x1D, 0x27);
    private static readonly SolidColorBrush StrokeBrush = Brush(0x2A, 0x32, 0x42);
    private static readonly SolidColorBrush TextBrush = Brush(0xE8, 0xEC, 0xF3);
    private static readonly SolidColorBrush MutedBrush = Brush(0x99, 0xA4, 0xB5);
    private static readonly SolidColorBrush AccentBrush = Brush(0x3F, 0x88, 0xF5);
    private static readonly SolidColorBrush AccentHoverBrush = Brush(0x5B, 0x9D, 0xFF);
    private static readonly SolidColorBrush AccentPressedBrush = Brush(0x2E, 0x6F, 0xD8);
    private static readonly SolidColorBrush AccentSoftBrush = Brush(0x93, 0xC5, 0xFF);
    private static readonly Style PrimaryButtonStyle = MakeButtonStyle(
        AccentBrush.Color, AccentHoverBrush.Color, AccentPressedBrush.Color, AccentBrush.Color, Colors.White);
    private static readonly Style SecondaryButtonStyle = MakeButtonStyle(
        PanelBg.Color, PanelHover.Color, Brush(0x2A, 0x32, 0x42).Color, StrokeBrush.Color, TextBrush.Color);
    private static readonly Style DangerButtonStyle = MakeButtonStyle(
        Brush(0x5A, 0x23, 0x2C).Color, Brush(0x77, 0x2D, 0x39).Color, Brush(0x45, 0x1A, 0x22).Color,
        Brush(0x8C, 0x3A, 0x45).Color, Brush(0xFF, 0xD3, 0xD7).Color);
    private static readonly SolidColorBrush OverlayBrush = BrushA(0xE6, 0x08, 0x0A, 0x0E);

    private static readonly string ArchiveFilter =
        "全部漫画格式|*.cbz;*.zip;*.epub;*.rar;*.cbr;*.7z;*.cb7;*.tar;*.cbt|" +
        "zip/cbz|*.cbz;*.zip|epub|*.epub|rar/cbr|*.rar;*.cbr|7z/cb7|*.7z;*.cb7|tar/cbt|*.tar;*.cbt|全部文件|*.*";

    private enum ViewMode { Home, Detail }

    private readonly LibraryDb? _db;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Dictionary<string, BitmapSource> _coverCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly DispatcherTimer _noticeTimer;

    private readonly Grid _homeHost = new();
    private FrameworkElement _homeView = null!;
    private FrameworkElement _detailView = null!;
    private FrameworkElement _headerContent = null!;
    private Border _noticeBar = null!;
    private TextBlock _noticeText = null!;
    private Border _busyPanel = null!;
    private TextBlock _busyText = null!;
    private TextBlock _headerSub = null!;
    private TextBox _searchBox = null!;
    private FrameworkElement _searchHost = null!;
    private Button _refreshBtn = null!;
    private Button _addFolderBtn = null!;
    private Button _addArchiveBtn = null!;

    private StackPanel _recentHost = null!;
    private TextBlock _sectionTitle = null!;
    private FrameworkElement _sectionBar = null!;
    private StackPanel _sortHost = null!;
    private WrapPanel _bookGrid = null!;
    private Border _emptyPanel = null!;
    private TextBlock _emptyText = null!;
    private StackPanel _emptyAddPanel = null!;
    private Button _emptyClearButton = null!;

    private Grid _detailHeaderHost = null!;
    private TextBlock _detailChapterTitle = null!;
    private WrapPanel _detailChapterGrid = null!;
    private Grid _detailChaptersHost = null!;
    private Grid _detailBookmarksHost = null!;
    private Button _chapterTabButton = null!;
    private Button _bookmarkTabButton = null!;
    private TextBox _bookmarkSearchBox = null!;
    private StackPanel _bookmarkSortHost = null!;
    private StackPanel _bookmarkListHost = null!;
    private TextBlock _bookmarkEmptyText = null!;

    private ViewMode _mode = ViewMode.Home;
    private List<LibraryBookInfo> _allBooks = new();
    private LibraryBookInfo? _detailBook;
    private List<LibraryChapterInfo> _detailChapters = new();
    private List<LibraryBookmarkInfo> _detailBookmarks = new();
    private long _detailBookId;
    private bool _detailTabBookmarks;
    private string _sortMode = "recent";
    private string _bookmarkSortMode = "new";
    private int _homeSeq;
    private int _detailSeq;
    private int _refreshSeq;
    private bool _refreshRunning;
    private bool _busyBlocking;
    private bool _closed;

    /// <summary>用户请求打开一本书：chapterId 为空 = 按上次进度续读；否则跳到该章章首。</summary>
    public event Action<long, long?>? OpenBookRequested;
    public event Action<LibraryBookmarkInfo>? OpenBookmarkRequested;
    /// <summary>删除前触发：主窗口应先关闭当前阅读源，避免关闭前回写进度复活记录。</summary>
    public event Action<long>? BookDeleting;
    public event Action<long>? BookDeleted;

    public LibraryView(LibraryDb? db)
    {
        _db = db;
        try
        {
            string? saved = db?.GetSetting("library.sort");
            if (saved is "recent" or "added" or "title" or "author") _sortMode = saved;
        }
        catch { }
        Background = PageBg;
        Focusable = true;
        Visibility = Visibility.Collapsed;

        _noticeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
        _noticeTimer.Tick += (s, e) =>
        {
            _noticeTimer.Stop();
            _noticeBar.Visibility = Visibility.Collapsed;
        };

        var root = new Grid();
        root.SetValue(System.Windows.Documents.TextElement.ForegroundProperty, TextBrush);
        root.SetValue(System.Windows.Documents.TextElement.FontFamilyProperty, new FontFamily("Microsoft YaHei UI, Segoe UI"));
        root.SetValue(System.Windows.Documents.TextElement.FontSizeProperty, 13.0);
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(62) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var header = BuildHeader();
        Grid.SetRow(header, 0);
        root.Children.Add(header);

        _noticeBar = BuildNoticeBar();
        Grid.SetRow(_noticeBar, 1);
        root.Children.Add(_noticeBar);

        _homeView = BuildHomeView();
        Grid.SetRow(_homeView, 2);
        root.Children.Add(_homeView);

        _detailView = BuildDetailView();
        Grid.SetRow(_detailView, 2);
        root.Children.Add(_detailView);

        _busyPanel = BuildBusyPanel();
        Grid.SetRowSpan(_busyPanel, 3);
        root.Children.Add(_busyPanel);

        Child = root;
        PreviewKeyDown += OnPreviewKeyDown;
    }

    /// <summary>由主窗口调用：进入书库首页并重新读库（同时后台校验章节目录）。</summary>
    public void ShowHome()
    {
        if (_closed) return;
        _mode = ViewMode.Home;
        _detailSeq++;
        _detailBookId = 0;
        if (_busyBlocking) SetBusy(false);
        _homeView.Visibility = Visibility.Visible;
        _detailView.Visibility = Visibility.Collapsed;
        _searchHost.Visibility = Visibility.Visible;
        if (!_refreshRunning) _headerSub.Text = "读取书库…";
        BeginHomeLoad(startBackgroundRefresh: true);
    }

    public void ShowDetail(long bookId) => ShowDetailCore(bookId, false);

    public void ShowBookmarks(long bookId) => ShowDetailCore(bookId, true);

    private void ShowDetailCore(long bookId, bool bookmarks)
    {
        if (_closed) return;
        _mode = ViewMode.Detail;
        _detailBookId = bookId;
        _detailTabBookmarks = bookmarks;
        _detailBook = null;
        _detailChapters = new List<LibraryChapterInfo>();
        _detailBookmarks = new List<LibraryBookmarkInfo>();
        _homeSeq++;
        if (_busyBlocking) SetBusy(false);
        _homeView.Visibility = Visibility.Collapsed;
        _detailView.Visibility = Visibility.Visible;
        _searchHost.Visibility = Visibility.Collapsed;
        if (!_refreshRunning)
            _headerSub.Text = _allBooks.Count > 0 ? $"{_allBooks.Count} 本" : "读取书库…";
        _detailHeaderHost.Children.Clear();
        _detailHeaderHost.ColumnDefinitions.Clear();
        _detailHeaderHost.Children.Add(new TextBlock
        {
            Text = "正在读取书库…",
            Foreground = MutedBrush,
            FontSize = 14,
            Margin = new Thickness(0, 16, 0, 16),
        });
        _chapterTabButton.Content = "章节";
        _bookmarkTabButton.Content = "书签";
        _detailChapterTitle.Text = "正在读取章节…";
        _detailChapterGrid.Children.Clear();
        if (_bookmarkSearchBox.Text.Length > 0) _bookmarkSearchBox.Text = "";
        _bookmarkListHost.Children.Clear();
        _bookmarkEmptyText.Text = "正在读取书签…";
        _bookmarkEmptyText.Visibility = Visibility.Visible;
        ApplyDetailTab();
        LoadDetail(bookId, showLoading: false);
    }

    /// <summary>显示/隐藏"正在操作"的半透明遮罩；打开书由主窗口调用，添加书由本界面调用。</summary>
    public void SetBusy(bool busy, string message = "")
    {
        if (_closed) return;
        _busyBlocking = busy;
        _busyText.Text = message;
        _busyPanel.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        _headerContent.IsEnabled = !busy;
        _homeView.IsEnabled = !busy;
        _detailView.IsEnabled = !busy;
        if (busy)
        {
            Keyboard.ClearFocus();
            Focus();
        }
    }

    public void ShowError(string message)
    {
        if (_closed) return;
        ShowNotice(message, true);
    }

    public void ShowInfo(string message)
    {
        if (_closed) return;
        ShowNotice(message, false);
    }

    public void Dispose()
    {
        if (_closed) return;
        _closed = true;
        _noticeTimer.Stop();
        _lifetime.Cancel();
        _coverCache.Clear();
        _lifetime.Dispose();
    }

    // ================= 顶部栏 / 提示 / 忙碌遮罩 =================

    private FrameworkElement BuildHeader()
    {
        _headerSub = new TextBlock
        {
            Foreground = MutedBrush,
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 0, 2),
            Text = "读取书库…",
        };
        var title = new TextBlock
        {
            Text = "书库",
            Foreground = TextBrush,
            FontSize = 24,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        left.Children.Add(title);
        left.Children.Add(_headerSub);

        _searchBox = new TextBox
        {
            Width = 220,
            Height = 30,
            Background = PanelBg,
            Foreground = TextBrush,
            CaretBrush = TextBrush,
            BorderBrush = StrokeBrush,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 5, 8, 5),
            FontSize = 13,
            VerticalContentAlignment = VerticalAlignment.Center,
            ToolTip = "按书名、作者、标签筛选（实时）",
        };
        _searchBox.TextChanged += (s, e) => { if (_mode == ViewMode.Home) RenderHome(); };
        var searchLabel = new TextBlock
        {
            Text = "搜索",
            Foreground = MutedBrush,
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
        };
        var searchHost = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(14, 0, 12, 0),
        };
        searchHost.Children.Add(searchLabel);
        searchHost.Children.Add(_searchBox);
        _searchHost = searchHost;

        _refreshBtn = CreateButton("刷新书库", false, (s, e) => OnRefreshClicked());
        _refreshBtn.ToolTip = "重新校验所有目录书的章节与封面";
        _addFolderBtn = CreateButton("添加文件夹", true, (s, e) => AddFolderFromDialog());
        _addFolderBtn.ToolTip = "把一部漫画的文件夹加入书库（会记住整本书的进度）";
        _addFolderBtn.Margin = new Thickness(10, 0, 0, 0);
        _addArchiveBtn = CreateButton("添加压缩包", false, (s, e) => AddArchiveFromDialog());
        _addArchiveBtn.ToolTip = "添加单本压缩包，或一次多选几卷归为一本书";
        _addArchiveBtn.Margin = new Thickness(8, 0, 0, 0);

        var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        right.Children.Add(_searchHost);
        right.Children.Add(_refreshBtn);
        right.Children.Add(_addFolderBtn);
        right.Children.Add(_addArchiveBtn);

        var grid = new Grid { Margin = new Thickness(28, 0, 28, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(left);
        Grid.SetColumn(right, 1);
        grid.Children.Add(right);
        _headerContent = grid;

        return new Border
        {
            Background = HeaderBg,
            BorderBrush = StrokeBrush,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = grid,
        };
    }

    private Border BuildNoticeBar()
    {
        _noticeText = new TextBlock
        {
            Foreground = TextBrush,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 13,
        };
        var close = new Button
        {
            Content = "×",
            Style = SecondaryButtonStyle,
            Width = 26,
            Height = 24,
            Padding = new Thickness(0),
            FontSize = 14,
            Margin = new Thickness(12, 0, 0, 0),
            ToolTip = "关闭提示",
        };
        close.Click += (s, e) =>
        {
            _noticeTimer.Stop();
            _noticeBar.Visibility = Visibility.Collapsed;
        };
        var dock = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(close, Dock.Right);
        dock.Children.Add(close);
        dock.Children.Add(_noticeText);
        return new Border
        {
            Background = PanelBg,
            BorderBrush = StrokeBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(14, 8, 10, 8),
            Margin = new Thickness(28, 10, 28, 0),
            Visibility = Visibility.Collapsed,
            Child = dock,
        };
    }

    private Border BuildBusyPanel()
    {
        _busyText = new TextBlock
        {
            Text = "",
            Foreground = TextBrush,
            FontSize = 16,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center,
        };
        var bar = new ProgressBar
        {
            IsIndeterminate = true,
            Width = 260,
            Height = 4,
            Margin = new Thickness(0, 16, 0, 0),
            Foreground = AccentBrush,
            Background = PanelHover,
            BorderThickness = new Thickness(0),
        };
        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        stack.Children.Add(_busyText);
        stack.Children.Add(bar);
        return new Border
        {
            Background = BrushA(0xC0, 0x08, 0x0A, 0x0E),
            Visibility = Visibility.Collapsed,
            Child = stack,
        };
    }

    private void ShowNotice(string message, bool error)
    {
        _noticeText.Text = message;
        _noticeText.Foreground = error ? Brush(0xFF, 0xC9, 0xC9) : TextBrush;
        _noticeBar.Background = error ? Brush(0x3A, 0x1B, 0x20) : Brush(0x17, 0x28, 0x3D);
        _noticeBar.BorderBrush = error ? Brush(0x8C, 0x3A, 0x45) : Brush(0x2E, 0x55, 0x8A);
        _noticeBar.Visibility = Visibility.Visible;
        _noticeTimer.Stop();
        _noticeTimer.Interval = TimeSpan.FromSeconds(error ? 12 : 7);
        _noticeTimer.Start();
    }

    // ================= 首页 =================

    private FrameworkElement BuildHomeView()
    {
        var stack = new StackPanel { Margin = new Thickness(28, 18, 28, 28) };
        _recentHost = new StackPanel { Visibility = Visibility.Collapsed };
        _sectionTitle = new TextBlock
        {
            Foreground = TextBrush,
            FontSize = 17,
            FontWeight = FontWeights.SemiBold,
            Visibility = Visibility.Collapsed,
        };
        _sortHost = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var sectionBar = new Grid
        {
            Margin = new Thickness(2, 0, 2, 12),
            Visibility = Visibility.Collapsed,
        };
        sectionBar.ColumnDefinitions.Add(new ColumnDefinition());
        sectionBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        sectionBar.Children.Add(_sectionTitle);
        Grid.SetColumn(_sortHost, 1);
        sectionBar.Children.Add(_sortHost);
        _sectionBar = sectionBar;
        _bookGrid = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            Visibility = Visibility.Collapsed,
        };

        _emptyText = new TextBlock
        {
            Foreground = MutedBrush,
            FontSize = 15,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            MaxWidth = 580,
            LineHeight = 24,
        };
        _emptyAddPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 20, 0, 0),
        };
        var addFolder = CreateButton("添加文件夹", true, (s, e) => AddFolderFromDialog());
        addFolder.Margin = new Thickness(0, 0, 10, 0);
        _emptyAddPanel.Children.Add(addFolder);
        _emptyAddPanel.Children.Add(CreateButton("添加压缩包", false, (s, e) => AddArchiveFromDialog()));
        _emptyClearButton = CreateButton("清除搜索", false, (s, e) => { _searchBox.Text = ""; });
        _emptyClearButton.Visibility = Visibility.Collapsed;
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        actions.Children.Add(_emptyAddPanel);
        actions.Children.Add(_emptyClearButton);

        var emptyStack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
        emptyStack.Children.Add(_emptyText);
        emptyStack.Children.Add(actions);
        _emptyPanel = new Border
        {
            Background = PanelBg,
            BorderBrush = StrokeBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(36, 42, 36, 42),
            Margin = new Thickness(0, 26, 0, 0),
            Visibility = Visibility.Collapsed,
            Child = emptyStack,
        };

        stack.Children.Add(_recentHost);
        stack.Children.Add(_sectionBar);
        stack.Children.Add(_bookGrid);
        stack.Children.Add(_emptyPanel);
        return new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = stack,
            Focusable = false,
        };
    }

    private void BeginHomeLoad(bool startBackgroundRefresh)
    {
        if (_db is null)
        {
            _allBooks = new List<LibraryBookInfo>();
            RenderHome();
            ShowNotice("书库数据库不可用。", true);
            return;
        }
        var db = _db;
        int seq = ++_homeSeq;
        if (!_refreshRunning) _headerSub.Text = "读取书库…";
        Task.Run(() =>
        {
            try
            {
                var books = db.ListLibraryBooks();
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_closed || seq != _homeSeq || _mode != ViewMode.Home) return;
                    _allBooks = books;
                    RenderHome();
                    if (startBackgroundRefresh) StartBackgroundRefresh(books, manual: false);
                }));
            }
            catch (Exception ex)
            {
                Log.W($"书库列表读取失败：{ex}");
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_closed || seq != _homeSeq || _mode != ViewMode.Home) return;
                    ShowNotice($"读取书库失败：{ex.Message}", true);
                }));
            }
        });
    }

    private void RenderHome()
    {
        string query = _searchBox.Text.Trim();
        var filtered = string.IsNullOrEmpty(query)
            ? _allBooks
            : _allBooks.Where(b => Matches(b, query)).ToList();
        filtered = SortBooks(filtered, _sortMode);
        _recentHost.Children.Clear();
        LibraryBookInfo? recent = string.IsNullOrEmpty(query)
            ? _allBooks.Where(b => b.HasProgress)
                .OrderByDescending(b => b.LastReadAt ?? DateTime.MinValue)
                .FirstOrDefault()
            : null;
        if (recent is not null)
        {
            _recentHost.Children.Add(BuildRecentCard(recent));
            _recentHost.Visibility = Visibility.Visible;
        }
        else
        {
            _recentHost.Visibility = Visibility.Collapsed;
        }

        _bookGrid.Children.Clear();
        BuildSortBar();
        foreach (var book in filtered) _bookGrid.Children.Add(BuildBookCard(book));
        bool hasAny = _allBooks.Count > 0;
        bool noResults = hasAny && filtered.Count == 0;

        if (filtered.Count > 0)
        {
            _sectionTitle.Text = string.IsNullOrEmpty(query)
                ? $"全部书籍 · {_allBooks.Count} 本"
                : $"搜索结果 · {filtered.Count} 本";
            _sectionTitle.Visibility = Visibility.Visible;
            _sectionBar.Visibility = Visibility.Visible;
            _bookGrid.Visibility = Visibility.Visible;
            _emptyPanel.Visibility = Visibility.Collapsed;
        }
        else
        {
            _sectionTitle.Visibility = Visibility.Collapsed;
            _sectionBar.Visibility = Visibility.Collapsed;
            _bookGrid.Visibility = Visibility.Collapsed;
            _emptyText.Text = !hasAny
                ? "书库还是空的。\n先添加一部漫画的文件夹，或把几卷压缩包一起加进来；之后打开软件会直接从这里继续上次的位置。"
                : $"没有找到匹配“{query}”的书。";
            _emptyAddPanel.Visibility = Visibility.Visible;
            _emptyClearButton.Visibility = noResults ? Visibility.Visible : Visibility.Collapsed;
            _emptyPanel.Visibility = Visibility.Visible;
        }
        if (!_refreshRunning) _headerSub.Text = $"{_allBooks.Count} 本";
    }

    private void BuildSortBar()
    {
        _sortHost.Children.Clear();
        _sortHost.Children.Add(new TextBlock
        {
            Text = "排序",
            Foreground = MutedBrush,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
        });
        foreach (var (key, label) in new[]
                 {
                     ("recent", "最近阅读"), ("added", "最近添加"), ("title", "书名"), ("author", "作者"),
                 })
        {
            var chip = CreateButton(label, _sortMode == key, (_, _) => SetSortMode(key));
            chip.FontSize = 12;
            chip.Padding = new Thickness(10, 4, 10, 4);
            chip.Margin = new Thickness(0, 0, 6, 0);
            chip.ToolTip = key switch
            {
                "recent" => "已读过的书优先，并按最近阅读时间倒序",
                "added" => "按加入书库的时间倒序",
                "title" => "按书名排序",
                "author" => "按作者排序（未填作者排最后）",
                _ => label,
            };
            _sortHost.Children.Add(chip);
        }
    }

    private void SetSortMode(string mode)
    {
        if (_sortMode == mode) return;
        _sortMode = mode;
        var db = _db;
        Task.Run(() =>
        {
            try { db?.SetSetting("library.sort", mode); }
            catch (Exception ex) { Log.W($"保存书库排序失败：{ex.Message}"); }
        });
        RenderHome();
    }

    private static List<LibraryBookInfo> SortBooks(List<LibraryBookInfo> books, string mode)
    {
        IEnumerable<LibraryBookInfo> sorted = mode switch
        {
            "added" => books
                .OrderByDescending(b => b.CreatedAt ?? DateTime.MinValue)
                .ThenBy(b => b.Title, StringComparer.CurrentCultureIgnoreCase),
            "title" => books
                .OrderBy(b => b.Title, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(b => b.Author ?? "", StringComparer.CurrentCultureIgnoreCase),
            "author" => books
                .OrderBy(b => string.IsNullOrWhiteSpace(b.Author) ? 1 : 0)
                .ThenBy(b => b.Author ?? "", StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(b => b.Title, StringComparer.CurrentCultureIgnoreCase),
            _ => books
                .OrderBy(b => b.HasProgress ? 0 : 1)
                .ThenByDescending(b => b.LastReadAt ?? DateTime.MinValue)
                .ThenByDescending(b => b.CreatedAt ?? DateTime.MinValue)
                .ThenBy(b => b.Title, StringComparer.CurrentCultureIgnoreCase),
        };
        return sorted.ToList();
    }

    private static bool Matches(LibraryBookInfo book, string query)
    {
        if (book.Title.Contains(query, StringComparison.OrdinalIgnoreCase)) return true;
        if (!string.IsNullOrWhiteSpace(book.Author) &&
            book.Author!.Contains(query, StringComparison.OrdinalIgnoreCase)) return true;
        if (!string.IsNullOrWhiteSpace(book.Meta.Series) &&
            book.Meta.Series!.Contains(query, StringComparison.OrdinalIgnoreCase)) return true;
        if (!string.IsNullOrWhiteSpace(book.Meta.Tags) &&
            book.Meta.Tags!.Contains(query, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private FrameworkElement BuildRecentCard(LibraryBookInfo book)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        var cover = CreateCover(book, 166, 222);
        Grid.SetColumn(cover, 0);
        grid.Children.Add(cover);

        var stack = new StackPanel { Margin = new Thickness(24, 4, 0, 0) };
        stack.Children.Add(new TextBlock
        {
            Text = "最近阅读",
            Foreground = AccentSoftBrush,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
        });
        stack.Children.Add(new TextBlock
        {
            Text = book.Title,
            Foreground = TextBrush,
            FontSize = 27,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxHeight = 78,
            Margin = new Thickness(0, 6, 0, 0),
        });
        if (!string.IsNullOrWhiteSpace(book.Author))
        {
            stack.Children.Add(new TextBlock
            {
                Text = book.Author,
                Foreground = MutedBrush,
                FontSize = 14,
                Margin = new Thickness(0, 4, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
        }
        stack.Children.Add(new TextBlock
        {
            Text = book.ProgressText,
            Foreground = TextBrush,
            FontSize = 14,
            Margin = new Thickness(0, 14, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        stack.Children.Add(new ProgressBar
        {
            Value = Math.Clamp(book.ProgressFraction * 100, 0, 100),
            Maximum = 100,
            Height = 5,
            Foreground = AccentBrush,
            Background = Brush(0x12, 0x16, 0x1E),
            BorderThickness = new Thickness(0),
            Margin = new Thickness(0, 8, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
            Width = 260,
        });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 18, 0, 0) };
        var continueBtn = CreateButton("继续阅读", true, (s, e) => RequestOpen(book.Id, null));
        continueBtn.Margin = new Thickness(0, 0, 10, 0);
        buttons.Children.Add(continueBtn);
        buttons.Children.Add(CreateButton("查看详情", false, (s, e) => ShowDetail(book.Id)));
        var folderBtn = CreateButton("打开文件夹", false, (s, e) => OpenBookFolder(book.Id));
        folderBtn.Margin = new Thickness(10, 0, 0, 0);
        buttons.Children.Add(folderBtn);
        stack.Children.Add(buttons);

        Grid.SetColumn(stack, 1);
        grid.Children.Add(stack);
        return new Border
        {
            Background = new LinearGradientBrush(
                Color.FromRgb(0x18, 0x1D, 0x27), Color.FromRgb(0x14, 0x21, 0x32), 0),
            BorderBrush = StrokeBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(18),
            Margin = new Thickness(0, 0, 0, 22),
            Child = grid,
            ContextMenu = BuildBookContextMenu(book),
        };
    }

    private FrameworkElement BuildBookCard(LibraryBookInfo book)
    {
        var stack = new StackPanel { Width = 184 };
        var cover = CreateCover(book, 184, 246);
        var coverGrid = new Grid { ClipToBounds = true };
        coverGrid.Children.Add(cover);
        string badge;
        if (!book.HasProgress) badge = "未读";
        else if (book.ProgressFraction >= 0.999) badge = "已读完";
        else badge = $"{Math.Round(book.ProgressFraction * 100):F0}%";
        coverGrid.Children.Add(new Border
        {
            Background = book.HasProgress
                ? BrushA(0xF2, 0x23, 0x5B, 0xA8)
                : BrushA(0xD8, 0x0F, 0x11, 0x16),
            BorderBrush = book.HasProgress ? Brush(0x7D, 0xBB, 0xFF) : StrokeBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(7, 3, 7, 3),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(8),
            Child = new TextBlock
            {
                Text = badge,
                Foreground = book.HasProgress ? Brushes.White : MutedBrush,
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
            },
        });
        if (book.HasProgress)
        {
            coverGrid.Children.Add(new ProgressBar
            {
                Value = Math.Clamp(book.ProgressFraction * 100, 0, 100),
                Maximum = 100,
                Height = 4,
                Minimum = 0,
                Foreground = AccentBrush,
                Background = BrushA(0xB8, 0x08, 0x0A, 0x0E),
                BorderThickness = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Bottom,
                IsHitTestVisible = false,
            });
        }

        var overlay = new Grid
        {
            Background = OverlayBrush,
            Opacity = 0,
            IsHitTestVisible = false,
        };
        var overlayStack = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var continueBtn = CreateButton("继续阅读", true, (_, _) => RequestOpen(book.Id, null));
        continueBtn.IsEnabled = book.ChapterCount > 0;
        continueBtn.Margin = new Thickness(0, 0, 0, 8);
        continueBtn.MinWidth = 126;
        var detailBtn = CreateButton("查看详情", false, (_, _) => ShowDetail(book.Id));
        detailBtn.MinWidth = 126;
        overlayStack.Children.Add(continueBtn);
        overlayStack.Children.Add(detailBtn);
        overlay.Children.Add(overlayStack);
        coverGrid.Children.Add(overlay);
        stack.Children.Add(coverGrid);
        stack.Children.Add(new TextBlock
        {
            Text = book.Title,
            Foreground = TextBrush,
            FontSize = 14.5,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            ToolTip = book.Title,
            Height = 22,
            Margin = new Thickness(0, 10, 0, 0),
        });
        stack.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(book.Author) ? " " : book.Author,
            Foreground = MutedBrush,
            FontSize = 12,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Height = 18,
            Margin = new Thickness(0, 1, 0, 0),
        });
        stack.Children.Add(new TextBlock
        {
            Text = book.ProgressText,
            Foreground = book.HasProgress ? AccentSoftBrush : MutedBrush,
            FontSize = 12,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Height = 18,
        });

        var card = new Border
        {
            Width = 200,
            Background = CardBg,
            BorderBrush = StrokeBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(7),
            Margin = new Thickness(0, 0, 18, 20),
            Cursor = Cursors.Hand,
            ToolTip = book.Title,
            Child = stack,
        };
        card.MouseEnter += (_, _) =>
        {
            card.Background = PanelHover;
            card.BorderBrush = Brush(0x4B, 0x7C, 0xBC);
            overlay.Opacity = 1;
            overlay.IsHitTestVisible = true;
        };
        card.MouseLeave += (_, _) =>
        {
            card.Background = CardBg;
            card.BorderBrush = StrokeBrush;
            overlay.Opacity = 0;
            overlay.IsHitTestVisible = false;
        };
        card.MouseLeftButtonUp += (s, e) =>
        {
            e.Handled = true;
            if (!_busyBlocking && !IsInsideButton(e.OriginalSource)) ShowDetail(book.Id);
        };
        card.ContextMenu = BuildBookContextMenu(book);
        return card;
    }

    private static bool IsInsideButton(object? source)
    {
        var current = source as DependencyObject;
        while (current is not null)
        {
            if (current is Button) return true;
            current = VisualTreeHelper.GetParent(current);
        }
        return false;
    }

    private ContextMenu BuildBookContextMenu(LibraryBookInfo book)
    {
        var menu = new ContextMenu
        {
            Background = PanelBg,
            Foreground = TextBrush,
            BorderBrush = StrokeBrush,
        };
        MenuItem Item(string text, Action action)
        {
            var item = new MenuItem { Header = text, Foreground = TextBrush, Background = PanelBg };
            item.Click += (_, _) =>
            {
                try { action(); }
                catch (Exception ex) { ShowNotice($"操作失败：{ex.Message}", true); }
            };
            return item;
        }
        menu.Items.Add(Item("查看详情", () => ShowDetail(book.Id)));
        menu.Items.Add(Item("继续阅读", () => RequestOpen(book.Id, null)));
        menu.Items.Add(Item("打开所在文件夹", () => OpenBookFolder(book.Id)));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("从书库删除…", () => DeleteBookWithConfirm(book)));
        return menu;
    }

    private FrameworkElement CreateCover(LibraryBookInfo book, double width, double height)
    {
        var host = new Border
        {
            Width = width,
            Height = height,
            Background = PanelHover,
            CornerRadius = new CornerRadius(6),
            ClipToBounds = true,
        };
        BitmapSource? bmp = LoadCoverBitmap(book.CoverPath);
        if (bmp is null)
        {
            string title = string.IsNullOrWhiteSpace(book.Title) ? "未" : book.Title.Trim();
            host.Child = new TextBlock
            {
                Text = title[..1],
                Foreground = MutedBrush,
                FontSize = Math.Min(width, height) * 0.26,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
        }
        else
        {
            host.Child = new Image
            {
                Source = bmp,
                Stretch = Stretch.UniformToFill,
                SnapsToDevicePixels = true,
            };
        }
        return host;
    }

    private BitmapSource? LoadCoverBitmap(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var fi = new FileInfo(path);
            string key = $"{path}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}";
            if (_coverCache.TryGetValue(key, out var cached)) return cached;
            if (_coverCache.Count > 200) _coverCache.Clear();
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            bmp.DecodePixelWidth = 360;
            bmp.UriSource = new Uri(path, UriKind.Absolute);
            bmp.EndInit();
            bmp.Freeze();
            _coverCache[key] = bmp;
            return bmp;
        }
        catch { return null; }
    }

    // ================= 详情页 =================

    private FrameworkElement BuildDetailView()
    {
        var root = new Grid
        {
            Margin = new Thickness(28, 14, 28, 22),
            Visibility = Visibility.Collapsed,
        };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var back = CreateButton("← 返回书库", false, (s, e) => ShowHome());
        back.HorizontalAlignment = HorizontalAlignment.Left;
        back.Margin = new Thickness(0, 0, 0, 12);
        Grid.SetRow(back, 0);
        root.Children.Add(back);

        _detailHeaderHost = new Grid { Margin = new Thickness(0, 0, 0, 18) };
        Grid.SetRow(_detailHeaderHost, 1);
        root.Children.Add(_detailHeaderHost);

        var tabArea = new Grid();
        tabArea.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        tabArea.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        _chapterTabButton = CreateButton("章节", true, (_, _) => SelectDetailTab(false));
        _chapterTabButton.MinWidth = 92;
        _chapterTabButton.Padding = new Thickness(14, 6, 14, 6);
        _chapterTabButton.Margin = new Thickness(0, 0, 8, 0);
        _bookmarkTabButton = CreateButton("书签", false, (_, _) => SelectDetailTab(true));
        _bookmarkTabButton.MinWidth = 92;
        _bookmarkTabButton.Padding = new Thickness(14, 6, 14, 6);
        var tabButtons = new StackPanel { Orientation = Orientation.Horizontal };
        tabButtons.Children.Add(_chapterTabButton);
        tabButtons.Children.Add(_bookmarkTabButton);
        var tabHint = new TextBlock
        {
            Text = "Esc 返回书库",
            Foreground = MutedBrush,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 0, 2, 0),
        };
        var tabBar = new Grid();
        tabBar.ColumnDefinitions.Add(new ColumnDefinition());
        tabBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        tabBar.Children.Add(tabButtons);
        Grid.SetColumn(tabHint, 1);
        tabBar.Children.Add(tabHint);
        var tabBarBorder = new Border
        {
            Child = tabBar,
            BorderBrush = StrokeBrush,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(0, 0, 0, 9),
            Margin = new Thickness(0, 0, 0, 12),
        };
        Grid.SetRow(tabBarBorder, 0);
        tabArea.Children.Add(tabBarBorder);

        var tabContent = new Grid();
        Grid.SetRow(tabContent, 1);
        tabArea.Children.Add(tabContent);

        _detailChaptersHost = new Grid();
        _detailChaptersHost.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _detailChaptersHost.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        _detailChapterTitle = new TextBlock
        {
            Text = "章节",
            Foreground = MutedBrush,
            FontSize = 13,
            Margin = new Thickness(2, 0, 0, 10),
        };
        Grid.SetRow(_detailChapterTitle, 0);
        _detailChaptersHost.Children.Add(_detailChapterTitle);
        _detailChapterGrid = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 0, -10, 0),
        };
        var chapterScroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Focusable = false,
            Content = _detailChapterGrid,
        };
        Grid.SetRow(chapterScroll, 1);
        _detailChaptersHost.Children.Add(chapterScroll);
        tabContent.Children.Add(_detailChaptersHost);

        _detailBookmarksHost = new Grid { Visibility = Visibility.Collapsed };
        _detailBookmarksHost.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _detailBookmarksHost.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var tools = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        tools.ColumnDefinitions.Add(new ColumnDefinition());
        tools.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var searchPanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        searchPanel.Children.Add(new TextBlock
        {
            Text = "搜索书签",
            Foreground = MutedBrush,
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(2, 0, 8, 0),
        });
        _bookmarkSearchBox = new TextBox
        {
            Width = 290,
            Height = 30,
            Background = PanelBg,
            Foreground = TextBrush,
            CaretBrush = TextBrush,
            BorderBrush = StrokeBrush,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 4, 8, 4),
            FontSize = 13,
            VerticalContentAlignment = VerticalAlignment.Center,
            ToolTip = "按备注、章节名或页码筛选（实时）",
        };
        _bookmarkSearchBox.TextChanged += (_, _) => RenderBookmarks();
        searchPanel.Children.Add(_bookmarkSearchBox);
        tools.Children.Add(searchPanel);
        _bookmarkSortHost = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        Grid.SetColumn(_bookmarkSortHost, 1);
        tools.Children.Add(_bookmarkSortHost);
        Grid.SetRow(tools, 0);
        _detailBookmarksHost.Children.Add(tools);

        _bookmarkListHost = new StackPanel { Margin = new Thickness(0, 0, 8, 0) };
        var bookmarkScroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Focusable = false,
            Content = _bookmarkListHost,
        };
        Grid.SetRow(bookmarkScroll, 1);
        _detailBookmarksHost.Children.Add(bookmarkScroll);
        _bookmarkEmptyText = new TextBlock
        {
            Foreground = MutedBrush,
            FontSize = 14,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 520,
            Margin = new Thickness(0, 24, 0, 0),
        };
        Grid.SetRow(_bookmarkEmptyText, 1);
        _detailBookmarksHost.Children.Add(_bookmarkEmptyText);
        tabContent.Children.Add(_detailBookmarksHost);

        Grid.SetRow(tabArea, 2);
        root.Children.Add(tabArea);
        return root;
    }

    private void RenderDetail()
    {
        var book = _detailBook;
        if (book is null) return;
        _detailHeaderHost.Children.Clear();
        _detailHeaderHost.ColumnDefinitions.Clear();
        var headerGrid = new Grid();
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition());
        var cover = CreateCover(book, 178, 248);
        Grid.SetColumn(cover, 0);
        headerGrid.Children.Add(cover);

        var stack = new StackPanel { Margin = new Thickness(24, 0, 0, 0) };
        stack.Children.Add(new TextBlock
        {
            Text = book.Title,
            Foreground = TextBrush,
            FontSize = 28,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            MaxHeight = 80,
            TextTrimming = TextTrimming.CharacterEllipsis,
            ToolTip = book.Title,
        });
        if (!string.IsNullOrWhiteSpace(book.Author))
        {
            stack.Children.Add(new TextBlock
            {
                Text = book.Author,
                Foreground = MutedBrush,
                FontSize = 14,
                Margin = new Thickness(0, 6, 0, 0),
            });
        }

        var metaParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(book.Meta.Series)) metaParts.Add($"系列：{book.Meta.Series}");
        if (!string.IsNullOrWhiteSpace(book.Meta.Publisher)) metaParts.Add(book.Meta.Publisher!);
        if (book.Meta.Year is > 0) metaParts.Add(book.Meta.Year.Value.ToString());
        if (!string.IsNullOrWhiteSpace(book.Meta.Language)) metaParts.Add(book.Meta.Language!);
        if (!string.IsNullOrWhiteSpace(book.Meta.Tags)) metaParts.Add($"标签：{book.Meta.Tags}");
        if (metaParts.Count > 0)
        {
            string metaText = string.Join(" · ", metaParts);
            stack.Children.Add(new TextBlock
            {
                Text = metaText,
                Foreground = MutedBrush,
                FontSize = 12,
                TextTrimming = TextTrimming.CharacterEllipsis,
                ToolTip = metaText,
                Margin = new Thickness(0, 8, 0, 0),
            });
        }
        if (!string.IsNullOrWhiteSpace(book.Meta.Description))
        {
            stack.Children.Add(new TextBlock
            {
                Text = book.Meta.Description,
                Foreground = MutedBrush,
                FontSize = 13,
                TextWrapping = TextWrapping.Wrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxHeight = 88,
                ToolTip = book.Meta.Description,
                Margin = new Thickness(0, 10, 0, 0),
            });
        }
        stack.Children.Add(new TextBlock
        {
            Text = $"{book.ProgressText} · 共 {_detailChapters.Count} 章 · {book.TotalPages} 页",
            Foreground = book.HasProgress ? AccentSoftBrush : MutedBrush,
            FontSize = 14,
            Margin = new Thickness(0, 12, 0, 0),
        });
        stack.Children.Add(new ProgressBar
        {
            Value = Math.Clamp(book.ProgressFraction * 100, 0, 100),
            Maximum = 100,
            Height = 5,
            Width = 320,
            HorizontalAlignment = HorizontalAlignment.Left,
            Foreground = AccentBrush,
            Background = PanelBg,
            BorderThickness = new Thickness(0),
            Margin = new Thickness(0, 8, 0, 0),
        });
        var buttons = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 16, 0, 0) };
        bool hasChapters = _detailChapters.Count > 0;
        var continueBtn = CreateButton(book.HasProgress ? "继续阅读" : "开始阅读", true, (s, e) => RequestOpen(book.Id, null));
        continueBtn.IsEnabled = hasChapters;
        continueBtn.Margin = new Thickness(0, 0, 10, 0);
        buttons.Children.Add(continueBtn);
        var firstBtn = CreateButton("从第一章开始", false, (s, e) =>
        {
            var first = _detailChapters.FirstOrDefault();
            if (first is not null) RequestOpen(book.Id, first.Id);
        });
        firstBtn.IsEnabled = hasChapters;
        firstBtn.Margin = new Thickness(0, 0, 10, 0);
        if (_detailChapters.Count > 1) buttons.Children.Add(firstBtn);
        var folderBtn = CreateButton("打开所在文件夹", false, (s, e) => OpenBookFolder(book.Id));
        folderBtn.Margin = new Thickness(0, 0, 10, 0);
        buttons.Children.Add(folderBtn);
        var deleteBtn = new Button
        {
            Content = "从书库删除…",
            Style = DangerButtonStyle,
            VerticalAlignment = VerticalAlignment.Center,
        };
        deleteBtn.Click += (_, _) => DeleteBookWithConfirm(book);
        buttons.Children.Add(deleteBtn);
        stack.Children.Add(buttons);

        Grid.SetColumn(stack, 1);
        headerGrid.Children.Add(stack);
        _detailHeaderHost.Children.Add(new Border
        {
            Background = CardBg,
            BorderBrush = StrokeBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(18),
            Child = headerGrid,
        });

        _detailChapterTitle.Text = hasChapters
            ? $"共 {_detailChapters.Count} 章 · 点击章节开始阅读"
            : "没有可读的章节";
        RenderChapters();
        RenderBookmarks();
        UpdateDetailCounts();
        ApplyDetailTab();
    }

    private void RenderChapters()
    {
        _detailChapterGrid.Children.Clear();
        var book = _detailBook;
        if (book is null) return;
        foreach (var chapter in _detailChapters)
        {
            bool current = book.HasProgress && book.CurrentChapterId == chapter.Id;
            string text = $"{(current ? "▶ " : "")}{chapter.DisplayTitle} ({chapter.EntryCount}页)";
            var button = CreateButton(text, current, (_, _) => RequestOpen(book.Id, chapter.Id));
            button.Width = 270;
            button.Height = 44;
            button.Padding = new Thickness(14, 7, 14, 7);
            button.Margin = new Thickness(0, 0, 10, 10);
            button.HorizontalAlignment = HorizontalAlignment.Left;
            button.Content = new TextBlock
            {
                Text = text,
                Width = 236,
                TextAlignment = TextAlignment.Left,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            };
            button.ToolTip = text;
            _detailChapterGrid.Children.Add(button);
        }
    }

    private void RenderBookmarks()
    {
        BuildBookmarkSortBar();
        _bookmarkListHost.Children.Clear();
        if (_detailBook is null)
        {
            _bookmarkEmptyText.Text = "正在读取书签…";
            _bookmarkEmptyText.Visibility = Visibility.Visible;
            return;
        }
        string query = _bookmarkSearchBox.Text.Trim();
        IEnumerable<LibraryBookmarkInfo> filtered = string.IsNullOrEmpty(query)
            ? _detailBookmarks
            : _detailBookmarks.Where(b => MatchesBookmark(b, query));
        filtered = _bookmarkSortMode switch
        {
            "old" => filtered.OrderBy(b => b.CreatedAt).ThenBy(b => b.Id),
            "order" => filtered.OrderBy(b => b.GlobalPageIndex).ThenBy(b => b.CreatedAt).ThenBy(b => b.Id),
            _ => filtered.OrderByDescending(b => b.CreatedAt).ThenByDescending(b => b.Id),
        };
        var list = filtered.ToList();
        if (list.Count == 0)
        {
            _bookmarkEmptyText.Text = _detailBookmarks.Count == 0
                ? "还没有书签。\n阅读时按 Ctrl+B 可以为当前页添加书签与备注。"
                : $"没有找到匹配“{query}”的书签。";
            _bookmarkEmptyText.Visibility = Visibility.Visible;
            return;
        }
        _bookmarkEmptyText.Visibility = Visibility.Collapsed;
        foreach (var bookmark in list) _bookmarkListHost.Children.Add(BuildBookmarkCard(bookmark));
    }

    private void BuildBookmarkSortBar()
    {
        _bookmarkSortHost.Children.Clear();
        _bookmarkSortHost.Children.Add(new TextBlock
        {
            Text = "排序",
            Foreground = MutedBrush,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
        });
        foreach (var (key, label) in new[]
                 {
                     ("new", "最新"), ("old", "最早"), ("order", "阅读顺序"),
                 })
        {
            var chip = CreateButton(label, _bookmarkSortMode == key, (_, _) => SetBookmarkSortMode(key));
            chip.FontSize = 12;
            chip.Padding = new Thickness(10, 4, 10, 4);
            chip.Margin = new Thickness(0, 0, 6, 0);
            _bookmarkSortHost.Children.Add(chip);
        }
    }

    private void SetBookmarkSortMode(string mode)
    {
        if (_bookmarkSortMode == mode) return;
        _bookmarkSortMode = mode;
        RenderBookmarks();
    }

    private static bool MatchesBookmark(LibraryBookmarkInfo bookmark, string query)
    {
        if (!string.IsNullOrWhiteSpace(bookmark.Note) &&
            bookmark.Note.Contains(query, StringComparison.OrdinalIgnoreCase)) return true;
        if (bookmark.DisplayTitle.Contains(query, StringComparison.OrdinalIgnoreCase)) return true;
        if (bookmark.ChapterText.Contains(query, StringComparison.OrdinalIgnoreCase)) return true;
        if (bookmark.PageText.Contains(query, StringComparison.OrdinalIgnoreCase)) return true;
        if ((bookmark.PageInChapter + 1).ToString().Contains(query, StringComparison.Ordinal)) return true;
        return false;
    }

    private FrameworkElement BuildBookmarkCard(LibraryBookmarkInfo bookmark)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        var thumbHost = new Border
        {
            Width = 94,
            Height = 132,
            Background = PanelHover,
            CornerRadius = new CornerRadius(6),
            ClipToBounds = true,
            VerticalAlignment = VerticalAlignment.Top,
        };
        BitmapSource? bitmap = LoadCoverBitmap(bookmark.ThumbPath);
        if (bitmap is null)
        {
            thumbHost.Child = new TextBlock
            {
                Text = "无缩略图",
                Foreground = MutedBrush,
                FontSize = 11,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
        }
        else
        {
            thumbHost.Child = new Image
            {
                Source = bitmap,
                Stretch = Stretch.UniformToFill,
                SnapsToDevicePixels = true,
            };
        }
        Grid.SetColumn(thumbHost, 0);
        grid.Children.Add(thumbHost);

        var info = new StackPanel { Margin = new Thickness(16, 2, 0, 0) };
        info.Children.Add(new TextBlock
        {
            Text = bookmark.DisplayTitle,
            Foreground = TextBrush,
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            ToolTip = bookmark.DisplayTitle,
        });
        info.Children.Add(new TextBlock
        {
            Text = bookmark.PageText + $" · 全局第 {bookmark.GlobalPageIndex + 1} 页",
            Foreground = AccentSoftBrush,
            FontSize = 13,
            Margin = new Thickness(0, 4, 0, 0),
        });
        if (!string.IsNullOrWhiteSpace(bookmark.Note))
        {
            info.Children.Add(new Border
            {
                Background = PanelBg,
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(10, 7, 10, 7),
                Margin = new Thickness(0, 8, 0, 0),
                Child = new TextBlock
                {
                    Text = bookmark.Note,
                    Foreground = TextBrush,
                    FontSize = 13,
                    TextWrapping = TextWrapping.Wrap,
                    MaxHeight = 96,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    ToolTip = bookmark.Note,
                },
            });
        }
        info.Children.Add(new TextBlock
        {
            Text = $"添加于 {bookmark.CreatedAt.ToLocalTime():yyyy-MM-dd HH:mm}",
            Foreground = MutedBrush,
            FontSize = 11,
            Margin = new Thickness(0, 8, 0, 0),
        });
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
        var jump = CreateButton("跳转到这一页", true, (_, _) => OpenBookmark(bookmark));
        jump.Padding = new Thickness(12, 5, 12, 5);
        jump.Margin = new Thickness(0, 0, 8, 0);
        actions.Children.Add(jump);
        var edit = CreateButton("编辑备注", false, (_, _) => EditBookmarkNote(bookmark));
        edit.Padding = new Thickness(12, 5, 12, 5);
        edit.Margin = new Thickness(0, 0, 8, 0);
        actions.Children.Add(edit);
        var delete = new Button
        {
            Content = "删除",
            Style = DangerButtonStyle,
            Padding = new Thickness(12, 5, 12, 5),
        };
        delete.Click += (_, _) => DeleteBookmarkWithConfirm(bookmark);
        actions.Children.Add(delete);
        info.Children.Add(actions);
        Grid.SetColumn(info, 1);
        grid.Children.Add(info);

        return new Border
        {
            Background = CardBg,
            BorderBrush = StrokeBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14),
            Margin = new Thickness(0, 0, 0, 10),
            Child = grid,
        };
    }

    private void SelectDetailTab(bool bookmarks)
    {
        _detailTabBookmarks = bookmarks;
        ApplyDetailTab();
    }

    private void ApplyDetailTab()
    {
        if (_detailChaptersHost is null || _detailBookmarksHost is null) return;
        _detailChaptersHost.Visibility = _detailTabBookmarks ? Visibility.Collapsed : Visibility.Visible;
        _detailBookmarksHost.Visibility = _detailTabBookmarks ? Visibility.Visible : Visibility.Collapsed;
        _chapterTabButton.Style = _detailTabBookmarks ? SecondaryButtonStyle : PrimaryButtonStyle;
        _bookmarkTabButton.Style = _detailTabBookmarks ? PrimaryButtonStyle : SecondaryButtonStyle;
    }

    private void UpdateDetailCounts()
    {
        if (_chapterTabButton is null || _bookmarkTabButton is null) return;
        _chapterTabButton.Content = $"章节 ({_detailChapters.Count})";
        _bookmarkTabButton.Content = $"书签 ({_detailBookmarks.Count})";
    }

    private void OpenBookmark(LibraryBookmarkInfo bookmark)
    {
        if (_busyBlocking) return;
        OpenBookmarkRequested?.Invoke(bookmark);
    }

    private void EditBookmarkNote(LibraryBookmarkInfo bookmark)
    {
        if (_busyBlocking) return;
        string? note = TextPromptDialog.Show(Window.GetWindow(this), "编辑书签备注",
            $"修改 {bookmark.DisplayTitle} · {bookmark.PageText} 的备注。", bookmark.Note ?? "", true, "保存备注");
        if (note is null) return;
        var db = _db;
        if (db is null) { ShowNotice("书库数据库不可用。", true); return; }
        long bookmarkId = bookmark.Id;
        string? newNote = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        Task.Run(() =>
        {
            bool ok;
            string? error = null;
            try { ok = db.UpdateBookmarkNote(bookmarkId, newNote); }
            catch (Exception ex) { ok = false; error = ex.Message; }
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_closed) return;
                if (!ok)
                {
                    ShowNotice($"保存书签备注失败：{error ?? "书签可能已被删除"}", true);
                    return;
                }
                int index = _detailBookmarks.FindIndex(b => b.Id == bookmarkId);
                if (index >= 0)
                    _detailBookmarks[index] = CopyBookmarkWithNote(_detailBookmarks[index], newNote);
                RenderBookmarks();
                ShowNotice("已保存书签备注。", false);
            }));
        });
    }

    private static LibraryBookmarkInfo CopyBookmarkWithNote(LibraryBookmarkInfo source, string? note) => new()
    {
        Id = source.Id,
        BookId = source.BookId,
        ChapterId = source.ChapterId,
        ChapterLabel = source.ChapterLabel,
        ChapterTitle = source.ChapterTitle,
        PageInChapter = source.PageInChapter,
        GlobalPageIndex = source.GlobalPageIndex,
        ChapterPageCount = source.ChapterPageCount,
        Note = note,
        ThumbFile = source.ThumbFile,
        CreatedAt = source.CreatedAt,
        UpdatedAt = source.UpdatedAt,
    };

    private void DeleteBookmarkWithConfirm(LibraryBookmarkInfo bookmark)
    {
        if (_busyBlocking) return;
        var owner = Window.GetWindow(this);
        var answer = MessageBox.Show(owner,
            $"删除这个书签？\n\n{bookmark.DisplayTitle} · {bookmark.PageText}\n备注：{(string.IsNullOrWhiteSpace(bookmark.Note) ? "（无）" : bookmark.Note)}",
            "删除书签", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;
        var db = _db;
        if (db is null) { ShowNotice("书库数据库不可用。", true); return; }
        long bookmarkId = bookmark.Id;
        string thumbFile = bookmark.ThumbFile ?? "";
        Task.Run(() =>
        {
            string? error = null;
            try
            {
                db.DeleteBookmark(bookmarkId);
                if (!string.IsNullOrWhiteSpace(thumbFile))
                {
                    try { File.Delete(BookmarkAssets.PathFor(thumbFile)); } catch { }
                }
            }
            catch (Exception ex) { error = ex.Message; }
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_closed) return;
                if (error is not null)
                {
                    ShowNotice($"删除书签失败：{error}", true);
                    return;
                }
                _detailBookmarks.RemoveAll(b => b.Id == bookmarkId);
                RenderBookmarks();
                UpdateDetailCounts();
                ShowNotice("已删除书签。", false);
            }));
        });
    }

    private void LoadDetail(long bookId, bool showLoading)
    {
        var db = _db;
        int seq = ++_detailSeq;
        if (db is null)
        {
            ShowNotice("书库数据库不可用。", true);
            return;
        }
        if (showLoading)
        {
            _detailChapterTitle.Text = "正在读取章节…";
            _detailChapterGrid.Children.Clear();
            _bookmarkListHost.Children.Clear();
            _bookmarkEmptyText.Text = "正在读取书签…";
            _bookmarkEmptyText.Visibility = Visibility.Visible;
        }
        Task.Run(() =>
        {
            LibraryBookInfo? book = null;
            var chapters = new List<LibraryChapterInfo>();
            var bookmarks = new List<LibraryBookmarkInfo>();
            string? error = null;
            string? bookmarkError = null;
            int total = 0;
            try
            {
                total = db.ListLibraryBooks().Count;
                book = db.GetLibraryBook(bookId);
                if (book is not null)
                {
                    chapters = db.GetLibraryChapters(bookId);
                    try { bookmarks = db.GetBookmarks(bookId); }
                    catch (Exception ex) { bookmarkError = ex.Message; }
                }
            }
            catch (Exception ex) { error = ex.Message; }
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_closed || seq != _detailSeq || _mode != ViewMode.Detail || _detailBookId != bookId) return;
                if (error is not null)
                {
                    ShowNotice($"读取书详情失败：{error}", true);
                    return;
                }
                if (book is null)
                {
                    ShowNotice("这本书已不在书库中。", true);
                    return;
                }
                _detailBook = book;
                _detailChapters = chapters;
                _detailBookmarks = bookmarks;
                if (!_refreshRunning) _headerSub.Text = $"{total} 本";
                RenderDetail();
                if (bookmarkError is not null) ShowNotice($"读取书签失败：{bookmarkError}", true);
            }));
        });
    }

    // ================= 后台操作 =================

    private void OpenBookFolder(long bookId)
    {
        if (_busyBlocking) return;
        var db = _db;
        string? knownRoot = _allBooks.FirstOrDefault(b => b.Id == bookId)?.RootPath
                            ?? (_detailBookId == bookId ? _detailBook?.RootPath : null);
        Task.Run(() =>
        {
            string? folder = null;
            if (!string.IsNullOrWhiteSpace(knownRoot) && Directory.Exists(knownRoot)) folder = knownRoot;
            if (folder is null && db is not null)
            {
                try
                {
                    foreach (var chapter in db.GetLibraryChapters(bookId))
                    {
                        if (Directory.Exists(chapter.FilePath)) { folder = chapter.FilePath; break; }
                        string? dir = Path.GetDirectoryName(chapter.FilePath);
                        if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir)) { folder = dir; break; }
                    }
                }
                catch { }
            }
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_closed) return;
                if (folder is null)
                {
                    ShowNotice("找不到原始文件夹，源文件可能已被移动或删除。", true);
                    return;
                }
                try
                {
                    Process.Start(new ProcessStartInfo("explorer.exe")
                    {
                        UseShellExecute = true,
                        ArgumentList = { folder },
                    });
                    ShowNotice("已打开原始文件夹。", false);
                }
                catch (Exception ex) { ShowNotice($"打开文件夹失败：{ex.Message}", true); }
            }));
        });
    }

    private void DeleteBookWithConfirm(LibraryBookInfo book)
    {
        if (_busyBlocking) return;
        if (_refreshRunning)
        {
            ShowNotice("后台正在校验章节目录，请完成后再删除。", false);
            return;
        }
        var owner = Window.GetWindow(this);
        var answer = MessageBox.Show(owner,
            $"从书库删除《{book.Title}》？\n\n只会删除书库记录、封面、书签和自动分格缓存，不会删除硬盘上的原始漫画文件。",
            "从书库删除", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes) return;
        var db = _db;
        if (db is null) { ShowNotice("书库数据库不可用。", true); return; }
        long bookId = book.Id;
        string title = book.Title;
        SetBusy(true, "正在从书库删除…");
        BookDeleting?.Invoke(bookId);
        Task.Run(() =>
        {
            bool ok;
            string? error = null;
            try
            {
                var result = LibraryService.DeleteFromLibrary(db, bookId);
                ok = result.Deleted;
                if (!ok) error = "这本书已不在书库中。";
            }
            catch (Exception ex) { ok = false; error = ex.Message; }
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_closed) return;
                SetBusy(false);
                if (!ok)
                {
                    ShowNotice($"删除失败：{error}", true);
                    return;
                }
                _coverCache.Clear();
                _allBooks.RemoveAll(b => b.Id == bookId);
                if (_mode == ViewMode.Detail && _detailBookId == bookId)
                {
                    ShowHome();
                    RenderHome();
                }
                else RenderHome();
                BookDeleted?.Invoke(bookId);
                ShowNotice($"已从书库删除《{title}》。原始漫画文件未被改动。", false);
            }));
        });
    }

    private void StartBackgroundRefresh(List<LibraryBookInfo> books, bool manual)
    {
        if (_refreshRunning || _db is null) return;
        var targets = books.Where(b => !string.IsNullOrWhiteSpace(b.RootPath)).ToList();
        if (targets.Count == 0)
        {
            if (manual) ShowNotice("没有可校验的目录书（多压缩包拼成的书没有单一目录）。", false);
            return;
        }
        var db = _db;
        _refreshRunning = true;
        _refreshBtn.IsEnabled = false;
        int seq = ++_refreshSeq;
        if (!_busyBlocking) _headerSub.Text = $"正在校验章节目录 0/{targets.Count}…";
        var token = _lifetime.Token;
        Task.Run(() =>
        {
            var changed = new HashSet<long>();
            int done = 0, failed = 0;
            string? firstError = null;
            foreach (var target in targets)
            {
                if (token.IsCancellationRequested) break;
                try
                {
                    var result = LibraryService.RefreshBook(db, target.Id, token);
                    if (result.Changed) changed.Add(target.Id);
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex)
                {
                    failed++;
                    firstError ??= ex.Message;
                    Log.W($"书库刷新《{target.Title}》失败：{ex.Message}");
                }
                done++;
                int d = done, total = targets.Count;
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_closed || seq != _refreshSeq || _busyBlocking || !_refreshRunning) return;
                    _headerSub.Text = $"正在校验章节目录 {d}/{total}…";
                }));
            }
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_closed) return;
                _refreshRunning = false;
                _refreshBtn.IsEnabled = true;
                if (seq != _refreshSeq) return;
                if (_mode == ViewMode.Detail)
                {
                    _headerSub.Text = $"{_allBooks.Count} 本";
                    if (changed.Contains(_detailBookId)) LoadDetail(_detailBookId, showLoading: false);
                }
                else if (changed.Count > 0)
                {
                    BeginHomeLoad(startBackgroundRefresh: false);
                }
                else
                {
                    _headerSub.Text = $"{_allBooks.Count} 本";
                    if (failed > 0) ShowNotice($"有 {failed} 本书校验失败：{firstError}", true);
                }
                if (_mode == ViewMode.Detail && failed > 0)
                    ShowNotice($"有 {failed} 本书校验失败：{firstError}", true);
            }));
        });
    }

    private void OnRefreshClicked()
    {
        if (_refreshRunning || _busyBlocking) return;
        if (_allBooks.Count == 0)
        {
            ShowNotice("书库里还没有书，请先添加。", false);
            return;
        }
        StartBackgroundRefresh(_allBooks, manual: true);
    }

    private void AddFolderFromDialog()
    {
        var db = _db;
        if (db is null || _busyBlocking) return;
        var dlg = new OpenFolderDialog
        {
            Title = "添加漫画文件夹到书库",
            InitialDirectory = BookPrefs.GetLastOpenDir() ?? "",
        };
        var owner = Window.GetWindow(this);
        bool? ok = owner is null ? dlg.ShowDialog() : dlg.ShowDialog(owner);
        if (ok != true) return;
        string path = dlg.FolderName;
        string? remember = null;
        try { remember = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path))); } catch { }
        RunAdd(() => LibraryService.AddFolder(db, path, _lifetime.Token),
            "正在扫描文件夹、读取元数据并生成封面…", remember);
    }

    private void AddArchiveFromDialog()
    {
        var db = _db;
        if (db is null || _busyBlocking) return;
        var dlg = new OpenFileDialog
        {
            Title = "添加压缩包到书库（可多选）",
            Filter = ArchiveFilter,
            Multiselect = true,
            InitialDirectory = BookPrefs.GetLastOpenDir() ?? "",
        };
        var owner = Window.GetWindow(this);
        bool? ok = owner is null ? dlg.ShowDialog() : dlg.ShowDialog(owner);
        if (ok != true || dlg.FileNames.Length == 0) return;
        var files = dlg.FileNames.ToList();
        string? remember = Path.GetDirectoryName(files[0]);
        RunAdd(() => LibraryService.AddArchives(db, files, _lifetime.Token),
            "正在读取压缩包、元数据并生成封面…", remember);
    }

    private void RunAdd(Func<LibraryAddResult> work, string busyText, string? rememberDir)
    {
        if (_busyBlocking) return;
        SetBusy(true, busyText);
        Task.Run(() =>
        {
            try
            {
                var result = work();
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_closed) return;
                    SetBusy(false);
                    if (!string.IsNullOrEmpty(rememberDir)) BookPrefs.SetLastOpenDir(rememberDir);
                    ShowNotice(result.AlreadyExisted
                        ? $"《{result.Title}》已在书库中，已更新为 {result.ChapterCount} 章。"
                        : $"已添加《{result.Title}》，共 {result.ChapterCount} 章。", false);
                    ShowDetail(result.BookId);
                }));
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Log.W($"书库添加失败：{ex}");
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_closed) return;
                    SetBusy(false);
                    ShowNotice($"添加失败：{ex.Message}", true);
                }));
            }
        });
    }

    private void RequestOpen(long bookId, long? chapterId)
    {
        if (_busyBlocking) return;
        OpenBookRequested?.Invoke(bookId, chapterId);
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_busyBlocking) return;
        if (e.Key == Key.Escape)
        {
            if (_mode == ViewMode.Detail)
            {
                ShowHome();
                e.Handled = true;
            }
            else if (_searchBox.Text.Length > 0)
            {
                _searchBox.Text = "";
                e.Handled = true;
            }
        }
    }

    // ================= 样式构造 =================

    private static Style MakeButtonStyle(Color bg, Color hover, Color pressed, Color border, Color foreground)
    {
        var style = new Style(typeof(Button));
        style.Setters.Add(new Setter(Control.BackgroundProperty, new SolidColorBrush(bg)));
        style.Setters.Add(new Setter(Control.ForegroundProperty, new SolidColorBrush(foreground)));
        style.Setters.Add(new Setter(Control.BorderBrushProperty, new SolidColorBrush(border)));
        style.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(1)));
        style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(14, 7, 14, 7)));
        style.Setters.Add(new Setter(Control.FontSizeProperty, 13.0));
        style.Setters.Add(new Setter(Control.FontWeightProperty, FontWeights.Medium));
        style.Setters.Add(new Setter(FrameworkElement.CursorProperty, Cursors.Hand));
        style.Setters.Add(new Setter(UIElement.FocusableProperty, true));
        style.Setters.Add(new Setter(Control.FocusVisualStyleProperty, null));

        var tpl = new ControlTemplate(typeof(Button));
        var bd = new FrameworkElementFactory(typeof(Border));
        bd.Name = "bd";
        bd.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
        bd.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(Control.BorderBrushProperty));
        bd.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(Control.BorderThicknessProperty));
        bd.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));
        bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
        bd.SetValue(UIElement.SnapsToDevicePixelsProperty, true);
        var cp = new FrameworkElementFactory(typeof(ContentPresenter));
        cp.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        cp.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        cp.SetValue(ContentPresenter.RecognizesAccessKeyProperty, false);
        bd.AppendChild(cp);
        tpl.VisualTree = bd;

        var hoverTrigger = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hoverTrigger.Setters.Add(new Setter(Border.BackgroundProperty, new SolidColorBrush(hover), "bd"));
        tpl.Triggers.Add(hoverTrigger);
        var pressedTrigger = new Trigger { Property = Button.IsPressedProperty, Value = true };
        pressedTrigger.Setters.Add(new Setter(Border.BackgroundProperty, new SolidColorBrush(pressed), "bd"));
        tpl.Triggers.Add(pressedTrigger);
        var disabledTrigger = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
        disabledTrigger.Setters.Add(new Setter(UIElement.OpacityProperty, 0.45));
        tpl.Triggers.Add(disabledTrigger);
        style.Setters.Add(new Setter(Control.TemplateProperty, tpl));
        return style;
    }

    private static Button CreateButton(string text, bool primary, RoutedEventHandler? click)
    {
        var b = new Button
        {
            Content = text,
            Style = primary ? PrimaryButtonStyle : SecondaryButtonStyle,
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (click is not null) b.Click += click;
        return b;
    }
}
