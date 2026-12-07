using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using TwitchDropsMiner.App.Dialogs;
using TwitchDropsMiner.App.Helpers;
using TwitchDropsMiner.App.ViewModels;
using TwitchDropsMiner.Core;
using TwitchDropsMiner.Core.Localization;
using TwitchDropsMiner.Core.Models;
using TwitchDropsMiner.Core.Services;
using TwitchDropsMiner.Core.Storage;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.System;
using Windows.UI;
using WinRT.Interop;
using Path = System.IO.Path;

namespace TwitchDropsMiner.App;

public sealed partial class MainWindow : Window
{
    private enum ActiveTab { Dashboard, Inventory, Priorities }

    private sealed class WsTileUi
    {
        public required Border Card { get; init; }
        public required Ellipse Dot { get; init; }
        public required TextBlock StatusText { get; init; }
        public required TextBlock TopicsText { get; init; }
    }

    private readonly CliOptions _cli;
    private readonly AppSettings _settings;
    private readonly Translator _translator;
    private const double LogLineHeight = 20.0;

    private readonly TwitchMinerEngine _engine;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _countdownTimer;
    private readonly List<string> _logLines = [];
    private readonly WsTileUi[] _wsTiles = new WsTileUi[Constants.MaxWebSockets];
    private readonly Dictionary<int, WebSocketSlotState> _wsStates = [];

    private IntPtr _hwnd;
    private Win32WindowHelper? _win32Helper;
    private TrayIconManager? _tray;
    private TwitchLoginWindow? _loginWindow;

    private ActiveTab _activeTab = ActiveTab.Dashboard;
    private bool _suppressUiEvents;
    private bool _forceExit;
    private bool _isShuttingDown;
    private bool _isInTray;

    private readonly ObservableCollection<ChannelRowVm> _channelRows = [];
    private readonly ObservableCollection<CampaignCardVm> _inventoryItems = [];
    private readonly ObservableCollection<AvailableGameVm> _availableGameItems = [];
    private readonly Dictionary<string, DropCardVm> _dropVmsById = new(StringComparer.Ordinal);
    private readonly Dictionary<string, BitmapImage> _decodedImageCache = new(StringComparer.Ordinal);
    private int _inventoryRenderGeneration;

    private TimedDrop? _displayedDrop;
    private int _countdownSeconds;
    private long? _selectedChannelId;
    private long? _watchingChannelId;
    private IReadOnlyList<ChannelInfo> _channelsSnapshot = [];
    private readonly object _pendingChannelsLock = new();
    private IReadOnlyList<ChannelInfo>? _pendingChannelsSnapshot;
    private long? _pendingWatchingChannelId;
    private bool _channelsRenderQueued;
    private IReadOnlyList<DropsCampaign> _inventorySnapshot = [];
    private List<string> _discoveredGames = [];

    public MainWindow(CliOptions cli)
    {
        _cli = cli;
        InitializeComponent();

        _settings = SettingsStore.Load();
        _translator = new Translator();
        _translator.SetLanguage(_settings.Language);

        _engine = new TwitchMinerEngine(_settings, _cli, _translator);

        _hwnd = WindowNative.GetWindowHandle(this);
        ConfigureWindowAndTitleBar();
        InitializeWin32AndTray();
        BuildWebSocketTiles();
        ApplySavedTheme(_settings.Theme);

        _countdownTimer = DispatcherQueue.CreateTimer();
        _countdownTimer.Interval = TimeSpan.FromSeconds(1);
        _countdownTimer.Tick += CountdownTimer_Tick;

        WireEngineEvents();

        RootGrid.Loaded += RootGrid_Loaded;
        RootGrid.ActualThemeChanged += (_, _) => ApplyThemeBrushes();
        TitleBarGrid.SizeChanged += (_, _) => UpdateTitleBarRegions();
        TitleBarNavPanel.SizeChanged += (_, _) => UpdateTitleBarRegions();
        TitleBarControlsPanel.SizeChanged += (_, _) => UpdateTitleBarRegions();
        AppWindow.Changed += AppWindow_Changed;
        AppWindow.Closing += AppWindow_Closing;
        Closed += MainWindow_Closed;
    }

    private void ConfigureWindowAndTitleBar()
    {
        VersionPillText.Text = $"v{Constants.AppVersion}";

        if (AppWindowTitleBar.IsCustomizationSupported())
        {
            AppWindow.TitleBar.ExtendsContentIntoTitleBar = true;
            AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
            AppWindow.TitleBar.ButtonBackgroundColor = Colors.Transparent;
            AppWindow.TitleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        }
        else
        {
            ExtendsContentIntoTitleBar = true;
        }

        string icoPath = Path.Combine(AppPaths.IconsDir, "pickaxe.ico");
        if (File.Exists(icoPath))
        {
            AppWindow.SetIcon(icoPath);
        }

        string pngPath = Path.Combine(AppPaths.IconsDir, "pickaxe.png");
        if (File.Exists(pngPath))
        {
            TitleBarIcon.Source = new BitmapImage(new Uri(pngPath));
        }

        DisplayArea displayArea = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
        uint dpi = Win32WindowHelper.GetDpiForWindow(_hwnd);
        double scale = dpi > 0 ? dpi / 96.0 : 1.0;

        int targetW = (int)Math.Round(1220 * scale);
        int targetH = (int)Math.Round(780 * scale);
        int maxW = Math.Max(920, displayArea.WorkArea.Width - 48);
        int maxH = Math.Max(640, displayArea.WorkArea.Height - 48);
        int w = Math.Min(targetW, maxW);
        int h = Math.Min(targetH, maxH);

        int x = displayArea.WorkArea.X + (displayArea.WorkArea.Width - w) / 2;
        int y = displayArea.WorkArea.Y + (displayArea.WorkArea.Height - h) / 2;
        AppWindow.MoveAndResize(new RectInt32(x, y, w, h));

        if (_cli.StartInTray)
        {
            AppWindow.IsShownInSwitchers = false;
        }
    }

    private void InitializeWin32AndTray()
    {
        _win32Helper = new Win32WindowHelper(_hwnd, minDipWidth: 960, minDipHeight: 640);
        _tray = new TrayIconManager(_hwnd)
        {
            ShowLabel = _translator.Get("gui", "tray", "show"),
            ReloadLabel = _translator.Get("gui", "settings", "reload"),
            QuitLabel = _translator.Get("gui", "tray", "quit"),
        };

        _win32Helper.TrayMessageReceived += (_, _, lParam) =>
        {
            DispatcherQueue.TryEnqueue(() => _tray?.HandleTrayCallback(lParam));
        };
        _win32Helper.WindowsShutdownRequested += () =>
        {
            DispatcherQueue.TryEnqueue(() => _ = ForceExitAsync());
        };
        _win32Helper.ShouldInterceptMinimize = () => _settings.MinimizeToTray;
        _win32Helper.MinimizeRequested += () =>
        {
            DispatcherQueue.TryEnqueue(MinimizeToTray);
        };

        _tray.RestoreRequested += () => DispatcherQueue.TryEnqueue(RestoreFromTray);
        _tray.ReloadRequested += () => DispatcherQueue.TryEnqueue(() => _engine.RequestReload());
        _tray.QuitRequested += () => DispatcherQueue.TryEnqueue(() => _ = ForceExitAsync());
    }

    private void BuildWebSocketTiles()
    {
        WebSocketSlotsGrid.Children.Clear();
        for (int i = 0; i < Constants.MaxWebSockets; i++)
        {
            var dot = new Ellipse { Width = 7, Height = 7, VerticalAlignment = VerticalAlignment.Center };
            var title = new TextBlock
            {
                Text = $"WS #{i + 1}",
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var topics = new TextBlock
            {
                Text = "0/50",
                FontSize = 11,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Typography.SetNumeralAlignment(topics, FontNumeralAlignment.Tabular);

            var topRow = new Grid();
            var left = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
            left.Children.Add(dot);
            left.Children.Add(title);
            topRow.Children.Add(left);
            topRow.Children.Add(topics);

            var statusText = new TextBlock
            {
                Text = "Inactif",
                FontSize = 10,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };

            var stack = new StackPanel { Spacing = 2 };
            stack.Children.Add(topRow);
            stack.Children.Add(statusText);

            var card = new Border
            {
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(8, 5, 8, 5),
                Child = stack,
            };

            Grid.SetRow(card, i / 4);
            Grid.SetColumn(card, i % 4);
            WebSocketSlotsGrid.Children.Add(card);

            _wsTiles[i] = new WsTileUi
            {
                Card = card,
                Dot = dot,
                StatusText = statusText,
                TopicsText = topics,
            };
            _wsStates[i] = new WebSocketSlotState(i, "disconnected", 0, Constants.WsTopicsLimit, false);
        }
    }

    private void WireEngineEvents()
    {
        _engine.StatusChanged += text => DispatcherQueue.TryEnqueue(() => UpdateStatusText(text));
        _engine.TrayIconChanged += state => DispatcherQueue.TryEnqueue(() => UpdateTrayAndBadgeState(state));
        _engine.AuthChanged += (session, status) => DispatcherQueue.TryEnqueue(() => UpdateAuthUi(session, status));
        _engine.LoginRequired += () => DispatcherQueue.TryEnqueue(OnEngineLoginRequired);
        _engine.DropDisplayChanged += snap => DispatcherQueue.TryEnqueue(() => UpdateDropDisplay(snap));
        _engine.InventoryUpdated += camps => DispatcherQueue.TryEnqueue(() =>
        {
            _inventorySnapshot = camps;
            RenderInventory();
            RenderAvailableGames();
        });
        _engine.DropProgressUpdated += drop => DispatcherQueue.TryEnqueue(() =>
        {
            if (_dropVmsById.TryGetValue(drop.Id, out DropCardVm? vm))
            {
                vm.ApplyThemeAndProgress(IsDarkActive);
            }
        });
        _engine.ChannelsUpdated += (channels, watchingId) =>
        {
            bool shouldEnqueue = false;
            lock (_pendingChannelsLock)
            {
                _pendingChannelsSnapshot = channels;
                _pendingWatchingChannelId = watchingId;
                if (!_channelsRenderQueued)
                {
                    _channelsRenderQueued = true;
                    shouldEnqueue = true;
                }
            }

            if (shouldEnqueue)
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    IReadOnlyList<ChannelInfo> latest;
                    long? latestWatching;
                    lock (_pendingChannelsLock)
                    {
                        latest = _pendingChannelsSnapshot ?? [];
                        latestWatching = _pendingWatchingChannelId;
                        _channelsRenderQueued = false;
                    }
                    _channelsSnapshot = latest;
                    _watchingChannelId = latestWatching;
                    RenderChannels();
                });
            }
        };
        _engine.WebSocketSlotChanged += slot => DispatcherQueue.TryEnqueue(() => UpdateWebSocketSlot(slot));
        _engine.LogAdded += entry => DispatcherQueue.TryEnqueue(() => AppendLogEntry(entry));
        _engine.DropClaimed += notif => DispatcherQueue.TryEnqueue(() => OnDropClaimed(notif));
        _engine.DiscoveredGamesUpdated += games => DispatcherQueue.TryEnqueue(() =>
        {
            _discoveredGames = [.. games];
            RenderAvailableGames();
        });
        _engine.DumpFinished += () => DispatcherQueue.TryEnqueue(() => _ = ForceExitAsync());
    }

    private void RootGrid_Loaded(object sender, RoutedEventArgs e)
    {
        if (RootGrid.XamlRoot is not null)
        {
            RootGrid.XamlRoot.Changed += (_, _) => UpdateTitleBarRegions();
        }

        ChannelsListView.ItemsSource = _channelRows;
        InventoryListView.ItemsSource = _inventoryItems;
        AvailableGamesListView.ItemsSource = _availableGameItems;

        LoadSettingsIntoUi();
        ApplyThemeBrushes();
        UpdateTitleBarRegions();
        SwitchTab(ActiveTab.Dashboard);

        if (_cli.StartInTray)
        {
            MinimizeToTray();
        }

        if (_cli.PreviewStress)
        {
            LoadStressTestPreviewData();
        }
        else
        {
            _engine.Start();
        }
    }

    private void LoadSettingsIntoUi()
    {
        _suppressUiEvents = true;
        try
        {
            SelectComboByTag(ThemeComboBox, _settings.Theme);
            SelectComboByTag(PriorityModeComboBox, ((int)_settings.PriorityMode).ToString(CultureInfo.InvariantCulture));
            SelectComboByTag(ConnectionQualityComboBox, _settings.ConnectionQuality.ToString(CultureInfo.InvariantCulture));

            LanguageComboBox.Items.Clear();
            foreach (string lang in _translator.AvailableLanguages)
            {
                LanguageComboBox.Items.Add(lang);
            }
            LanguageComboBox.SelectedItem = _translator.CurrentLanguage;

            AutostartToggle.IsOn = AutostartManager.IsEnabled();
            AutostartTrayToggle.IsOn = _settings.AutostartTray;
            MinimizeToTrayToggle.IsOn = _settings.MinimizeToTray;
            CloseToTrayToggle.IsOn = _settings.CloseToTray;
            TrayNotificationsToggle.IsOn = _settings.TrayNotifications;
            BadgesEmotesToggle.IsOn = _settings.EnableBadgesEmotes;
            AvailableDropsCheckToggle.IsOn = _settings.AvailableDropsCheck;

            ProxyTextBox.Text = _settings.Proxy;
            UpdateProxyStatusText();

            FilterNotLinkedToggle.IsChecked = _settings.PriorityMode == PriorityMode.PriorityOnly;

            string storageLabel = AppPaths.IsPortable
                ? "Stockage portable"
                : "Stockage utilisateur (LocalAppData)";
            StorageModeTitle.Text = storageLabel;
            StoragePathText.Text = AppPaths.DataDir;
            ToolTipService.SetToolTip(StoragePathText, AppPaths.DataDir);

            RefreshPriorityAndExcludeLists();
        }
        finally
        {
            _suppressUiEvents = false;
        }
    }

    private void UpdateTitleBarRegions()
    {
        if (!AppWindowTitleBar.IsCustomizationSupported() || RootGrid.XamlRoot is null) return;

        double scale = RootGrid.XamlRoot.RasterizationScale;
        if (scale <= 0) scale = 1.0;

        double rightInsetDip = AppWindow.TitleBar.RightInset / scale;
        if (rightInsetDip < 136) rightInsetDip = 140;
        double targetRightMargin = Math.Ceiling(rightInsetDip) + 8;
        if (Math.Abs(TitleBarControlsPanel.Margin.Right - targetRightMargin) > 0.5)
        {
            TitleBarControlsPanel.Margin = new Thickness(12, 0, targetRightMargin, 0);
        }

        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (RootGrid.XamlRoot is null) return;
            double s = RootGrid.XamlRoot.RasterizationScale;
            if (s <= 0) s = 1.0;

            try
            {
                InputNonClientPointerSource nonClient = InputNonClientPointerSource.GetForWindowId(AppWindow.Id);

                var dragRects = new List<RectInt32>();
                AddElementRect(TitleBarDragLeft, s, dragRects);
                AddElementRect(TitleBarDragRight, s, dragRects);
                if (dragRects.Count > 0)
                {
                    RectInt32[] dragArr = [.. dragRects];
                    AppWindow.TitleBar.SetDragRectangles(dragArr);
                    nonClient.SetRegionRects(NonClientRegionKind.Caption, dragArr);
                }

                var passthroughRects = new List<RectInt32>();
                AddElementRect(TitleBarNavPanel, s, passthroughRects);
                AddElementRect(TitleBarControlsPanel, s, passthroughRects);
                if (passthroughRects.Count > 0)
                {
                    nonClient.SetRegionRects(NonClientRegionKind.Passthrough, [.. passthroughRects]);
                }
            }
            catch
            {
                // Layout not finalized yet; subsequent SizeChanged will refresh regions.
            }
        });
    }

    private static void AddElementRect(FrameworkElement element, double scale, List<RectInt32> rects)
    {
        if (element.ActualWidth <= 0 || element.ActualHeight <= 0 || element.Visibility != Visibility.Visible)
        {
            return;
        }
        try
        {
            GeneralTransform transform = element.TransformToVisual(null);
            Windows.Foundation.Rect bounds = transform.TransformBounds(
                new Windows.Foundation.Rect(0, 0, element.ActualWidth, element.ActualHeight));
            if (bounds.Width > 0 && bounds.Height > 0)
            {
                rects.Add(new RectInt32(
                    (int)Math.Floor(bounds.X * scale),
                    (int)Math.Floor(bounds.Y * scale),
                    (int)Math.Ceiling(bounds.Width * scale),
                    (int)Math.Ceiling(bounds.Height * scale)));
            }
        }
        catch { }
    }

    // ==================== THEME & BRUSHES ====================

    private bool IsDarkActive =>
        RootGrid.RequestedTheme == ElementTheme.Dark
        || (RootGrid.RequestedTheme == ElementTheme.Default && RootGrid.ActualTheme == ElementTheme.Dark);

    private void ApplySavedTheme(string theme)
    {
        RootGrid.RequestedTheme = theme switch
        {
            "Light" => ElementTheme.Light,
            "Dark" => ElementTheme.Dark,
            _ => ElementTheme.Default,
        };
        ApplyThemeBrushes();
    }

    private void ApplyThemeBrushes()
    {
        bool dark = IsDarkActive;

        var cardBg = new SolidColorBrush(dark ? Color.FromArgb(196, 42, 42, 42) : Color.FromArgb(228, 255, 255, 255));
        var subCardBg = new SolidColorBrush(dark ? Color.FromArgb(150, 32, 32, 32) : Color.FromArgb(195, 245, 247, 250));
        var drawerBg = new SolidColorBrush(dark ? Color.FromArgb(255, 32, 32, 32) : Color.FromArgb(255, 246, 247, 249));
        var cardBorder = new SolidColorBrush(dark ? Color.FromArgb(30, 255, 255, 255) : Color.FromArgb(24, 0, 0, 0));
        var dividerBrush = new SolidColorBrush(dark ? Color.FromArgb(24, 255, 255, 255) : Color.FromArgb(20, 0, 0, 0));
        var mutedText = new SolidColorBrush(dark ? Color.FromArgb(255, 178, 178, 178) : Color.FromArgb(255, 94, 94, 94));
        var pillBg = new SolidColorBrush(dark ? Color.FromArgb(32, 255, 255, 255) : Color.FromArgb(16, 0, 0, 0));
        var warnBg = new SolidColorBrush(dark ? Color.FromArgb(46, 245, 158, 11) : Color.FromArgb(28, 217, 119, 6));
        var warnBorder = new SolidColorBrush(dark ? Color.FromArgb(110, 245, 158, 11) : Color.FromArgb(95, 217, 119, 6));
        var warnFg = new SolidColorBrush(dark ? Color.FromArgb(255, 252, 211, 77) : Color.FromArgb(255, 146, 64, 14));

        // Title bar & nav
        VersionPill.Background = pillBg;
        VersionPillText.Foreground = mutedText;
        TitleBarNavPanel.Background = subCardBg;
        TitleBarNavPanel.BorderBrush = cardBorder;
        OptionsHeaderButton.Background = cardBg;
        OptionsHeaderButton.BorderBrush = cardBorder;
        ThemeToggleIcon.Glyph = dark ? "\uE706" : "\uE708";

        if (AppWindowTitleBar.IsCustomizationSupported())
        {
            AppWindow.TitleBar.ButtonForegroundColor = dark ? Colors.White : Colors.Black;
            AppWindow.TitleBar.ButtonInactiveForegroundColor = dark
                ? Color.FromArgb(255, 160, 160, 160)
                : Color.FromArgb(255, 110, 110, 110);
            AppWindow.TitleBar.ButtonHoverBackgroundColor = dark
                ? Color.FromArgb(28, 255, 255, 255)
                : Color.FromArgb(20, 0, 0, 0);
            AppWindow.TitleBar.ButtonHoverForegroundColor = dark ? Colors.White : Colors.Black;
        }

        // Main cards
        foreach (Border card in new[]
        {
            HeroStatusCard, ProgressCard, WebSocketsCard, ChannelsCard, ConsoleCard,
            InventoryFilterCard, PriorityModeCard, AvailableGamesCard, PriorityListCard, ExcludeListCard,
            OptAppearanceCard, OptWindowsCard, OptNetworkCard, OptAdvancedCard, OptAccountHelpCard,
        })
        {
            card.Background = cardBg;
            card.BorderBrush = cardBorder;
        }

        AccountBadge.Background = subCardBg;
        AccountBadge.BorderBrush = cardBorder;
        ChannelsHeaderBar.Background = subCardBg;
        ChannelsCountPill.Background = pillBg;
        AvailableGamesBoxBorder.Background = subCardBg;
        AvailableGamesBoxBorder.BorderBrush = cardBorder;
        PriorityListBoxBorder.Background = subCardBg;
        PriorityListBoxBorder.BorderBrush = cardBorder;
        ExcludeListBoxBorder.Background = subCardBg;
        ExcludeListBoxBorder.BorderBrush = cardBorder;

        OptionsDrawerSurface.Background = drawerBg;
        OptionsDrawerSurface.BorderBrush = cardBorder;

        OptWarningBanner.Background = warnBg;
        OptWarningBanner.BorderBrush = warnBorder;
        OptWarningIcon.Foreground = warnFg;
        OptWarningText.Foreground = warnFg;

        foreach (Border div in new[]
        {
            ProgressDivider, OptDiv1, OptDiv2, OptDiv3, OptDivMinTray, OptDiv4, OptDiv5,
            OptDiv6, OptDiv7, OptDiv8, OptDiv10,
        })
        {
            div.Background = dividerBrush;
        }

        foreach (TextBlock tb in new[]
        {
            AccountIdLabel, CampaignCountBadge,
            ProgressGameLabel, ProgressCampaignLabel, ProgressDropLabel,
            CampaignProgressCaption, DropProgressCaption, CampaignRemainingText, DropRemainingText,
            WebSocketsSummaryText, ChannelsEmptySubtitle, ConsoleLineCountText,
            InventoryCountText, InventoryEmptySubtitle, PriorityModeHintText,
            AvailableGamesSubtitle, AvailableGamesCountText, AvailableGamesEmptyText,
            PriorityListSubtitle, ExcludeListSubtitle, PriorityCountText, ExcludeCountText,
            OptThemeDesc, OptLangDesc, OptAutostartDesc, OptStartTrayDesc, OptMinTrayDesc, OptCloseTrayDesc,
            OptTrayNotifDesc, ProxyStatusText, OptQualityDesc, StoragePathText,
            OptBadgesDesc, OptAvailCheckDesc, OptAccountSummary, OptCreditsText,
        })
        {
            tb.Foreground = mutedText;
        }

        ChannelsEmptyIcon.Foreground = mutedText;
        InventoryEmptyIcon.Foreground = mutedText;

        UpdateNavButtonStyles();
        UpdateTrayAndBadgeState(_engine.CurrentTrayState);
        for (int i = 0; i < Constants.MaxWebSockets; i++)
        {
            if (_wsStates.TryGetValue(i, out WebSocketSlotState? st))
            {
                RenderWebSocketTile(st);
            }
        }
        RenderChannels();
        foreach (CampaignCardVm vm in _inventoryItems)
        {
            vm.ApplyTheme(dark);
        }
        RenderAvailableGames();
    }

    private void UpdateNavButtonStyles()
    {
        bool dark = IsDarkActive;
        var activeBg = new SolidColorBrush(dark ? Color.FromArgb(80, 145, 70, 255) : Color.FromArgb(36, 119, 44, 232));
        var activeFg = new SolidColorBrush(dark ? Color.FromArgb(255, 224, 198, 255) : Color.FromArgb(255, 92, 22, 197));
        var inactiveBg = new SolidColorBrush(Colors.Transparent);
        var inactiveFg = new SolidColorBrush(dark ? Color.FromArgb(255, 210, 210, 210) : Color.FromArgb(255, 58, 58, 58));

        ApplyNavPill(NavDashboardButton, NavDashboardText, _activeTab == ActiveTab.Dashboard, activeBg, activeFg, inactiveBg, inactiveFg);
        ApplyNavPill(NavInventoryButton, NavInventoryText, _activeTab == ActiveTab.Inventory, activeBg, activeFg, inactiveBg, inactiveFg);
        ApplyNavPill(NavPrioritiesButton, NavPrioritiesText, _activeTab == ActiveTab.Priorities, activeBg, activeFg, inactiveBg, inactiveFg);
    }

    private static void ApplyNavPill(
        Button btn,
        TextBlock label,
        bool selected,
        Brush activeBg,
        Brush activeFg,
        Brush inactiveBg,
        Brush inactiveFg)
    {
        btn.Background = selected ? activeBg : inactiveBg;
        btn.Foreground = selected ? activeFg : inactiveFg;
        label.FontWeight = selected ? FontWeights.SemiBold : FontWeights.Medium;
    }

    // ==================== NAVIGATION ====================

    private void SwitchTab(ActiveTab tab)
    {
        _activeTab = tab;
        DashboardPage.Visibility = tab == ActiveTab.Dashboard ? Visibility.Visible : Visibility.Collapsed;
        InventoryPage.Visibility = tab == ActiveTab.Inventory ? Visibility.Visible : Visibility.Collapsed;
        PrioritiesPage.Visibility = tab == ActiveTab.Priorities ? Visibility.Visible : Visibility.Collapsed;

        UpdateNavButtonStyles();
        if (tab == ActiveTab.Inventory)
        {
            RenderInventory();
        }
        else if (tab == ActiveTab.Priorities)
        {
            RenderAvailableGames();
        }
    }

    private void NavDashboardButton_Click(object sender, RoutedEventArgs e) => SwitchTab(ActiveTab.Dashboard);
    private void NavInventoryButton_Click(object sender, RoutedEventArgs e) => SwitchTab(ActiveTab.Inventory);
    private void NavPrioritiesButton_Click(object sender, RoutedEventArgs e) => SwitchTab(ActiveTab.Priorities);

    // ==================== STATUS, AUTH, PROGRESS, WS ====================

    private void UpdateStatusText(string text)
    {
        HeroStatusHeadline.Text = text;
    }

    private void UpdateTrayAndBadgeState(TrayIconState state)
    {
        _tray?.SetState(state);
        bool dark = IsDarkActive;

        (Color dotColor, Color bgColor, Color fgColor, string label) = state switch
        {
            TrayIconState.Active => (
                Color.FromArgb(255, 34, 197, 94),
                dark ? Color.FromArgb(46, 34, 197, 94) : Color.FromArgb(30, 22, 163, 74),
                dark ? Color.FromArgb(255, 134, 239, 172) : Color.FromArgb(255, 21, 128, 61),
                "Minage actif"),
            TrayIconState.Maintenance => (
                Color.FromArgb(255, 145, 70, 255),
                dark ? Color.FromArgb(48, 145, 70, 255) : Color.FromArgb(28, 119, 44, 232),
                dark ? Color.FromArgb(255, 216, 180, 254) : Color.FromArgb(255, 107, 33, 168),
                "Synchronisation"),
            TrayIconState.Error => (
                Color.FromArgb(255, 239, 68, 68),
                dark ? Color.FromArgb(48, 239, 68, 68) : Color.FromArgb(28, 220, 38, 38),
                dark ? Color.FromArgb(255, 252, 165, 165) : Color.FromArgb(255, 185, 28, 28),
                "Erreur"),
            _ => (
                Color.FromArgb(255, 156, 163, 175),
                dark ? Color.FromArgb(42, 156, 163, 175) : Color.FromArgb(26, 107, 114, 128),
                dark ? Color.FromArgb(255, 209, 213, 219) : Color.FromArgb(255, 75, 85, 99),
                "Inactif"),
        };

        StatusStateDot.Fill = new SolidColorBrush(dotColor);
        StatusStatePill.Background = new SolidColorBrush(bgColor);
        StatusStatePillText.Foreground = new SolidColorBrush(fgColor);
        StatusStatePillText.Text = label;
    }

    private void UpdateAuthUi(AuthSession session, string statusLabel)
    {
        AccountStatusLabel.Text = statusLabel;
        if (session.IsAuthenticated)
        {
            string who = !string.IsNullOrWhiteSpace(session.UserLogin)
                ? $"{session.UserLogin} · #{session.UserId}"
                : $"ID {session.UserId}";
            AccountIdLabel.Text = who;
            OptAccountSummary.Text = who;
            PrimaryConnectIcon.Glyph = "\uE72C";
            PrimaryConnectText.Text = "Recharger";
            LogoutButton.IsEnabled = true;
        }
        else
        {
            AccountIdLabel.Text = "Non connecté";
            OptAccountSummary.Text = "Non connecté";
            PrimaryConnectIcon.Glyph = "\uE8D7";
            PrimaryConnectText.Text = "Se connecter";
            LogoutButton.IsEnabled = false;
        }
    }

    private void OnEngineLoginRequired()
    {
        // Keep the main window clean on startup; user clicks "Se connecter" when ready.
        UpdateAuthUi(_engine.Api.Session, _translator.Get("gui", "login", "required"));
    }

    private void OpenLoginWindow()
    {
        if (_loginWindow is not null)
        {
            _loginWindow.Activate();
            return;
        }

        _loginWindow = new TwitchLoginWindow(_engine, RootGrid.RequestedTheme);
        _loginWindow.AccessTokenAcquired += (token, clientId) =>
        {
            DispatcherQueue.TryEnqueue(async () =>
            {
                (bool ok, string msg) = await _engine.SubmitAccessTokenAsync(token, clientId);
                if (!ok && !string.IsNullOrWhiteSpace(msg))
                {
                    AppendLogEntry(new LogEntry(DateTime.Now, "WARN", msg));
                }
            });
        };
        _loginWindow.Closed += (_, _) => _loginWindow = null;
        _loginWindow.Activate();
    }

    private void UpdateDropDisplay(DropDisplaySnapshot snap)
    {
        _displayedDrop = snap.Drop;
        _countdownTimer.Stop();
        _tray?.UpdateTooltip(snap.Drop);

        if (snap.Drop is null)
        {
            ProgressGameValue.Text = "—";
            ProgressCampaignValue.Text = "—";
            ProgressDropValue.Text = "Aucun drop en cours";
            CampaignCountBadge.Text = "0/0 drops";
            CampaignProgressBar.Value = 0;
            DropProgressBar.Value = 0;
            CampaignPercentText.Text = "0,0 %";
            DropPercentText.Text = "0,0 %";
            _countdownSeconds = 0;
            UpdateRemainingLabels();
            return;
        }

        TimedDrop drop = snap.Drop;
        DropsCampaign camp = drop.Campaign;

        ProgressGameValue.Text = camp.Game.Name;
        ToolTipService.SetToolTip(ProgressGameValue, camp.Game.Name);
        ProgressCampaignValue.Text = camp.Name;
        ToolTipService.SetToolTip(ProgressCampaignValue, camp.Name);
        ProgressDropValue.Text = drop.RewardsText();
        ToolTipService.SetToolTip(ProgressDropValue, drop.RewardsText());

        CampaignCountBadge.Text = $"{camp.ClaimedDrops}/{camp.TotalDrops} drops";
        CampaignProgressBar.Value = Math.Clamp(camp.Progress * 100.0, 0, 100);
        DropProgressBar.Value = Math.Clamp(drop.Progress * 100.0, 0, 100);
        CampaignPercentText.Text = $"{camp.Progress * 100.0:0.0} %";
        DropPercentText.Text = $"{drop.Progress * 100.0:0.0} %";

        if (snap.StartCountdown)
        {
            _countdownSeconds = 60;
            UpdateRemainingLabels();
            if (drop.RemainingMinutes > 0)
            {
                _countdownTimer.Start();
            }
        }
        else if (snap.SubtractOneMinute)
        {
            _countdownSeconds = 0;
            UpdateRemainingLabels();
        }
        else
        {
            _countdownSeconds = 60;
            UpdateRemainingLabels();
        }
    }

    private void CountdownTimer_Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        if (_countdownSeconds > 0)
        {
            _countdownSeconds--;
            UpdateRemainingLabels();
        }
        else
        {
            _countdownTimer.Stop();
        }
    }

    private void UpdateRemainingLabels()
    {
        int dropMins = _displayedDrop?.RemainingMinutes ?? 0;
        int campMins = _displayedDrop?.Campaign.RemainingMinutes ?? 0;
        int sec = _countdownSeconds % 60;

        DropRemainingText.Text = FormatRemaining(dropMins, sec);
        CampaignRemainingText.Text = FormatRemaining(campMins, sec);
    }

    private string FormatRemaining(int totalMinutes, int sec)
    {
        int mins = totalMinutes;
        if (_countdownSeconds < 60 && mins > 0) mins--;
        int h = mins / 60;
        int m = mins % 60;
        return $"{h}:{m:00}:{sec:00} restant";
    }

    private void UpdateWebSocketSlot(WebSocketSlotState slot)
    {
        if (slot.Index < 0 || slot.Index >= Constants.MaxWebSockets) return;
        _wsStates[slot.Index] = slot;
        RenderWebSocketTile(slot);

        int activeCount = _wsStates.Values.Count(s => s.IsActive && s.StatusKey == "connected");
        int totalTopics = _wsStates.Values.Sum(s => s.TopicCount);
        WebSocketsSummaryText.Text = $"{activeCount}/{Constants.MaxWebSockets} actifs · {totalTopics}/{Constants.MaxWebSockets * Constants.WsTopicsLimit} topics";
    }

    private void RenderWebSocketTile(WebSocketSlotState slot)
    {
        bool dark = IsDarkActive;
        WsTileUi tile = _wsTiles[slot.Index];

        tile.Card.Background = new SolidColorBrush(dark
            ? Color.FromArgb(145, 32, 32, 32)
            : Color.FromArgb(195, 246, 247, 250));
        tile.Card.BorderBrush = new SolidColorBrush(dark
            ? Color.FromArgb(24, 255, 255, 255)
            : Color.FromArgb(20, 0, 0, 0));

        Color dotColor = slot.StatusKey switch
        {
            "connected" => Color.FromArgb(255, 34, 197, 94),
            "connecting" or "reconnecting" or "initializing" => Color.FromArgb(255, 245, 158, 11),
            _ => dark ? Color.FromArgb(140, 140, 140, 140) : Color.FromArgb(140, 150, 150, 150),
        };
        tile.Dot.Fill = new SolidColorBrush(dotColor);

        string localizedStatus = slot.IsActive
            ? _translator.Get("gui", "websocket", slot.StatusKey)
            : "En veille";
        tile.StatusText.Text = localizedStatus;
        tile.StatusText.Foreground = new SolidColorBrush(dark
            ? Color.FromArgb(255, 174, 174, 174)
            : Color.FromArgb(255, 96, 96, 96));
        tile.TopicsText.Text = $"{slot.TopicCount}/{slot.MaxTopics}";
    }

    // ==================== CHANNELS LIST (VIRTUALIZED) ====================

    private void RenderChannels()
    {
        bool dark = IsDarkActive;
        ChannelsCountText.Text = $"{_channelsSnapshot.Count} / {Constants.MaxChannels}";
        ChannelsEmptyState.Visibility = _channelsSnapshot.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        if (_selectedChannelId.HasValue && !_channelsSnapshot.Any(c => c.Id == _selectedChannelId.Value))
        {
            _selectedChannelId = null;
        }
        SwitchChannelButton.IsEnabled = _selectedChannelId.HasValue;

        if (_channelsSnapshot.Count == 0)
        {
            if (_channelRows.Count > 0) _channelRows.Clear();
            return;
        }

        var desiredIds = new HashSet<long>(_channelsSnapshot.Count);
        foreach (ChannelInfo ch in _channelsSnapshot)
        {
            desiredIds.Add(ch.Id);
        }

        for (int i = _channelRows.Count - 1; i >= 0; i--)
        {
            if (!desiredIds.Contains(_channelRows[i].ChannelId))
            {
                _channelRows.RemoveAt(i);
            }
        }

        for (int i = 0; i < _channelsSnapshot.Count; i++)
        {
            ChannelInfo ch = _channelsSnapshot[i];
            bool isWatched = _watchingChannelId.HasValue && ch.Id == _watchingChannelId.Value;
            bool isSelected = _selectedChannelId.HasValue && ch.Id == _selectedChannelId.Value;

            if (i < _channelRows.Count && _channelRows[i].ChannelId == ch.Id)
            {
                _channelRows[i].Update(ch, isWatched, isSelected, dark);
                continue;
            }

            int existingIdx = -1;
            for (int j = i + 1; j < _channelRows.Count; j++)
            {
                if (_channelRows[j].ChannelId == ch.Id)
                {
                    existingIdx = j;
                    break;
                }
            }

            if (existingIdx >= 0)
            {
                _channelRows[existingIdx].Update(ch, isWatched, isSelected, dark);
                _channelRows.Move(existingIdx, i);
            }
            else
            {
                _channelRows.Insert(i, new ChannelRowVm(ch, isWatched, isSelected, dark));
            }
        }
    }

    private void ChannelsListView_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is ChannelRowVm row)
        {
            _selectedChannelId = row.ChannelId;
            RenderChannels();
        }
    }

    // ==================== INVENTORY VIEW (VIRTUALIZED + LAZY IMAGES) ====================

    private void RenderInventory()
    {
        bool dark = IsDarkActive;
        int gen = ++_inventoryRenderGeneration;

        bool showNotLinked = FilterNotLinkedToggle.IsChecked == true;
        bool showUpcoming = FilterUpcomingToggle.IsChecked == true;
        bool showExpired = FilterExpiredToggle.IsChecked == true;
        bool showExcluded = FilterExcludedToggle.IsChecked == true;
        bool showFinished = FilterFinishedToggle.IsChecked == true;
        bool priorityOnly = _settings.PriorityMode == PriorityMode.PriorityOnly;
        string search = InventorySearchBox.Text?.Trim() ?? string.Empty;

        var filtered = _inventorySnapshot.Where(c =>
        {
            if (c.RequiredMinutes <= 0) return false;
            if (!showNotLinked && !c.Eligible) return false;
            if (!(c.Active || (showUpcoming && c.Upcoming) || (showExpired && c.Expired))) return false;
            if (!showExcluded)
            {
                bool inExclude = _settings.Exclude.Contains(c.Game.Name);
                bool inPriority = _settings.Priority.Contains(c.Game.Name, StringComparer.OrdinalIgnoreCase);
                if (inExclude || (priorityOnly && !inPriority)) return false;
            }
            if (!showFinished && c.Finished) return false;
            if (!string.IsNullOrEmpty(search)
                && !c.Name.Contains(search, StringComparison.OrdinalIgnoreCase)
                && !c.Game.Name.Contains(search, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            return true;
        }).ToList();

        InventoryCountText.Text = filtered.Count <= 1
            ? $"{filtered.Count} campagne"
            : $"{filtered.Count} campagnes";
        InventoryEmptyState.Visibility = filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        _inventoryItems.Clear();
        _dropVmsById.Clear();

        foreach (DropsCampaign campaign in filtered)
        {
            var vm = new CampaignCardVm(campaign, dark);
            foreach (DropCardVm dvm in vm.AllDrops)
            {
                _dropVmsById[dvm.DropId] = dvm;
            }
            _inventoryItems.Add(vm);
        }

        // Keep generation reference clean for lazy loader
        _ = gen;
    }

    private void InventoryListView_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue || args.Phase != 0) return;
        if (args.Item is CampaignCardVm vm && !vm.ImagesLoadStarted)
        {
            vm.ImagesLoadStarted = true;
            int generation = _inventoryRenderGeneration;
            _ = LoadCampaignImagesAsync(vm, generation);
        }
    }

    private async Task LoadCampaignImagesAsync(CampaignCardVm vm, int generation)
    {
        if (generation != _inventoryRenderGeneration) return;

        if (!string.IsNullOrWhiteSpace(vm.ImageUrl))
        {
            BitmapImage? boxBmp = await GetDecodedCachedBitmapAsync(vm.ImageUrl, decodePixelWidth: 120);
            if (boxBmp is not null && generation == _inventoryRenderGeneration)
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (generation == _inventoryRenderGeneration)
                    {
                        vm.BoxArtImage = boxBmp;
                    }
                });
            }
        }

        foreach (DropCardVm drop in vm.AllDrops)
        {
            if (generation != _inventoryRenderGeneration) return;
            foreach (BenefitIconVm benefit in drop.Benefits)
            {
                if (generation != _inventoryRenderGeneration) return;
                if (benefit.ImageLoadStarted || string.IsNullOrWhiteSpace(benefit.ImageUrl)) continue;
                benefit.ImageLoadStarted = true;

                BitmapImage? iconBmp = await GetDecodedCachedBitmapAsync(benefit.ImageUrl, decodePixelWidth: 64);
                if (iconBmp is not null && generation == _inventoryRenderGeneration)
                {
                    BenefitIconVm targetBenefit = benefit;
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (generation == _inventoryRenderGeneration)
                        {
                            targetBenefit.Image = iconBmp;
                        }
                    });
                }
            }
        }
    }

    private async Task<BitmapImage?> GetDecodedCachedBitmapAsync(string url, int decodePixelWidth)
    {
        string cacheKey = $"{decodePixelWidth}:{url}";
        if (_decodedImageCache.TryGetValue(cacheKey, out BitmapImage? cached))
        {
            return cached;
        }

        string? localPath = await _engine.ImageCache.GetOrDownloadAsync(url, _engine.Api.Http);
        if (string.IsNullOrEmpty(localPath) || !File.Exists(localPath)) return null;

        var tcs = new TaskCompletionSource<BitmapImage?>();
        bool enqueued = DispatcherQueue.TryEnqueue(() =>
        {
            try
            {
                if (_decodedImageCache.TryGetValue(cacheKey, out BitmapImage? existing))
                {
                    tcs.TrySetResult(existing);
                    return;
                }

                var bmp = new BitmapImage
                {
                    DecodePixelWidth = decodePixelWidth,
                    DecodePixelType = DecodePixelType.Logical,
                    UriSource = new Uri(localPath),
                };

                // Bound in-memory decoded bitmap cache to avoid unbounded RAM growth
                if (_decodedImageCache.Count >= 220)
                {
                    _decodedImageCache.Clear();
                }
                _decodedImageCache[cacheKey] = bmp;
                tcs.TrySetResult(bmp);
            }
            catch
            {
                tcs.TrySetResult(null);
            }
        });

        if (!enqueued) return null;
        return await tcs.Task;
    }

    private void CampaignLinkButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string url)
        {
            OpenUrl(url);
        }
    }

    // ==================== AVAILABLE GAMES + PRIORITIES & EXCLUDE ====================

    private void RenderAvailableGames()
    {
        bool dark = IsDarkActive;
        string search = AvailableGamesSearchBox.Text?.Trim() ?? string.Empty;
        bool linkedOnly = AvailableGamesLinkedOnlyToggle.IsChecked == true;

        var byGame = new Dictionary<string, (int Count, bool HasActive, bool IsLinked)>(StringComparer.OrdinalIgnoreCase);
        foreach (DropsCampaign c in _inventorySnapshot)
        {
            string name = c.Game.Name;
            if (string.IsNullOrWhiteSpace(name)) continue;

            if (byGame.TryGetValue(name, out var existing))
            {
                byGame[name] = (existing.Count + 1, existing.HasActive || c.Active, existing.IsLinked || c.Eligible);
            }
            else
            {
                byGame[name] = (1, c.Active, c.Eligible);
            }
        }

        foreach (string g in _discoveredGames)
        {
            if (!string.IsNullOrWhiteSpace(g) && !byGame.ContainsKey(g))
            {
                byGame[g] = (0, false, false);
            }
        }

        var rows = byGame
            .Where(kv => (!linkedOnly || kv.Value.IsLinked)
                         && (string.IsNullOrEmpty(search) || kv.Key.Contains(search, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(kv => kv.Value.IsLinked)
            .ThenByDescending(kv => kv.Value.HasActive)
            .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kv =>
            {
                int prioIdx = _settings.Priority.FindIndex(p => p.Equals(kv.Key, StringComparison.OrdinalIgnoreCase));
                bool isExcl = _settings.Exclude.Contains(kv.Key);
                return new AvailableGameVm(
                    kv.Key,
                    kv.Value.Count,
                    kv.Value.HasActive,
                    kv.Value.IsLinked,
                    prioIdx >= 0 ? prioIdx + 1 : 0,
                    isExcl,
                    dark);
            })
            .ToList();

        _availableGameItems.Clear();
        foreach (AvailableGameVm vm in rows)
        {
            _availableGameItems.Add(vm);
        }

        AvailableGamesCountText.Text = rows.Count <= 1 ? $"{rows.Count} jeu" : $"{rows.Count} jeux";
        AvailableGamesEmptyState.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        AvailableGamesEmptyText.Text = byGame.Count == 0
            ? "Connectez-vous à Twitch pour charger la liste des jeux disponibles."
            : "Aucun jeu ne correspond à ce filtre.";
    }

    private void AvailableGamesSearchBox_TextChanged(object sender, TextChangedEventArgs e) => RenderAvailableGames();
    private void AvailableGamesLinkedOnlyToggle_Click(object sender, RoutedEventArgs e) => RenderAvailableGames();

    private void QuickAddPriorityButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string gameName)
        {
            _settings.Exclude.Remove(gameName);
            AddPriorityGame(gameName);
        }
    }

    private void QuickAddExcludeButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string gameName)
        {
            _settings.Priority.RemoveAll(p => p.Equals(gameName, StringComparison.OrdinalIgnoreCase));
            AddExcludedGame(gameName);
        }
    }

    private void RefreshPriorityAndExcludeLists(int selectPriorityIndex = -1, int selectExcludeIndex = -1)
    {
        PriorityListView.Items.Clear();
        for (int i = 0; i < _settings.Priority.Count; i++)
        {
            PriorityListView.Items.Add($"#{i + 1}   {_settings.Priority[i]}");
        }
        if (selectPriorityIndex >= 0 && selectPriorityIndex < PriorityListView.Items.Count)
        {
            PriorityListView.SelectedIndex = selectPriorityIndex;
        }
        PriorityCountText.Text = _settings.Priority.Count <= 1
            ? $"{_settings.Priority.Count} jeu"
            : $"{_settings.Priority.Count} jeux";
        UpdatePriorityButtonsState();

        var sortedExcludes = _settings.Exclude.OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToList();
        ExcludeListView.Items.Clear();
        foreach (string item in sortedExcludes)
        {
            ExcludeListView.Items.Add(item);
        }
        if (selectExcludeIndex >= 0 && selectExcludeIndex < ExcludeListView.Items.Count)
        {
            ExcludeListView.SelectedIndex = selectExcludeIndex;
        }
        ExcludeCountText.Text = sortedExcludes.Count <= 1
            ? $"{sortedExcludes.Count} jeu"
            : $"{sortedExcludes.Count} jeux";
        ExcludeDeleteButton.IsEnabled = ExcludeListView.SelectedIndex >= 0;

        RenderAvailableGames();
    }

    private void UpdatePriorityButtonsState()
    {
        int idx = PriorityListView.SelectedIndex;
        int count = _settings.Priority.Count;
        bool has = idx >= 0 && idx < count;
        PriorityTopButton.IsEnabled = has && idx > 0;
        PriorityUpButton.IsEnabled = has && idx > 0;
        PriorityDownButton.IsEnabled = has && idx < count - 1;
        PriorityBottomButton.IsEnabled = has && idx < count - 1;
        PriorityDeleteButton.IsEnabled = has;
    }

    private void PriorityModeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents) return;
        if (PriorityModeComboBox.SelectedItem is ComboBoxItem item && int.TryParse(item.Tag?.ToString(), out int raw))
        {
            _settings.PriorityMode = (PriorityMode)raw;
            SettingsStore.Save(_settings);
        }
    }

    private void PriorityGameInput_GotFocus(object sender, RoutedEventArgs e)
    {
        if (sender is AutoSuggestBox box)
        {
            UpdatePrioritySuggestions(box);
            box.IsSuggestionListOpen = true;
        }
    }

    private void PriorityGameInput_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;
        UpdatePrioritySuggestions(sender);
    }

    private void UpdatePrioritySuggestions(AutoSuggestBox box)
    {
        string q = box.Text.Trim();
        box.ItemsSource = _discoveredGames
            .Where(g => !_settings.Priority.Contains(g, StringComparer.OrdinalIgnoreCase)
                        && (string.IsNullOrEmpty(q) || g.Contains(q, StringComparison.OrdinalIgnoreCase)))
            .Take(20)
            .ToList();
    }

    private void PriorityGameInput_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        AddPriorityGame(args.ChosenSuggestion as string ?? sender.Text);
    }

    private void PriorityAddButton_Click(object sender, RoutedEventArgs e)
    {
        AddPriorityGame(PriorityGameInput.Text);
    }

    private void AddPriorityGame(string raw)
    {
        string name = raw.Trim();
        if (string.IsNullOrEmpty(name)) return;
        PriorityGameInput.Text = string.Empty;

        int existing = _settings.Priority.FindIndex(g => g.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (existing >= 0)
        {
            PriorityListView.SelectedIndex = existing;
            return;
        }

        _settings.Exclude.Remove(name);
        _settings.Priority.Add(name);
        SettingsStore.Save(_settings);
        RefreshPriorityAndExcludeLists(selectPriorityIndex: _settings.Priority.Count - 1);
    }

    private void PriorityListView_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdatePriorityButtonsState();
    private void PriorityTopButton_Click(object sender, RoutedEventArgs e) => MovePrioritySelected(int.MaxValue);
    private void PriorityUpButton_Click(object sender, RoutedEventArgs e) => MovePrioritySelected(1);
    private void PriorityDownButton_Click(object sender, RoutedEventArgs e) => MovePrioritySelected(-1);
    private void PriorityBottomButton_Click(object sender, RoutedEventArgs e) => MovePrioritySelected(int.MinValue);

    private void MovePrioritySelected(int deltaUp)
    {
        int idx = PriorityListView.SelectedIndex;
        if (idx < 0 || idx >= _settings.Priority.Count) return;

        int target = deltaUp switch
        {
            int.MaxValue => 0,
            int.MinValue => _settings.Priority.Count - 1,
            _ => Math.Clamp(idx - deltaUp, 0, _settings.Priority.Count - 1),
        };
        if (target == idx) return;

        string item = _settings.Priority[idx];
        _settings.Priority.RemoveAt(idx);
        _settings.Priority.Insert(target, item);
        SettingsStore.Save(_settings);
        RefreshPriorityAndExcludeLists(selectPriorityIndex: target);
    }

    private void PriorityDeleteButton_Click(object sender, RoutedEventArgs e)
    {
        int idx = PriorityListView.SelectedIndex;
        if (idx < 0 || idx >= _settings.Priority.Count) return;
        _settings.Priority.RemoveAt(idx);
        SettingsStore.Save(_settings);
        RefreshPriorityAndExcludeLists(selectPriorityIndex: Math.Min(idx, _settings.Priority.Count - 1));
    }

    private void ExcludeGameInput_GotFocus(object sender, RoutedEventArgs e)
    {
        if (sender is AutoSuggestBox box)
        {
            UpdateExcludeSuggestions(box);
            box.IsSuggestionListOpen = true;
        }
    }

    private void ExcludeGameInput_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;
        UpdateExcludeSuggestions(sender);
    }

    private void UpdateExcludeSuggestions(AutoSuggestBox box)
    {
        string q = box.Text.Trim();
        box.ItemsSource = _discoveredGames
            .Where(g => !_settings.Exclude.Contains(g)
                        && (string.IsNullOrEmpty(q) || g.Contains(q, StringComparison.OrdinalIgnoreCase)))
            .Take(20)
            .ToList();
    }

    private void ExcludeGameInput_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        AddExcludedGame(args.ChosenSuggestion as string ?? sender.Text);
    }

    private void ExcludeAddButton_Click(object sender, RoutedEventArgs e)
    {
        AddExcludedGame(ExcludeGameInput.Text);
    }

    private void AddExcludedGame(string raw)
    {
        string name = raw.Trim();
        if (string.IsNullOrEmpty(name)) return;
        ExcludeGameInput.Text = string.Empty;

        _settings.Priority.RemoveAll(p => p.Equals(name, StringComparison.OrdinalIgnoreCase));
        _settings.Exclude.Add(name);
        SettingsStore.Save(_settings);
        var sorted = _settings.Exclude.OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToList();
        int idx = sorted.FindIndex(s => s.Equals(name, StringComparison.OrdinalIgnoreCase));
        RefreshPriorityAndExcludeLists(selectExcludeIndex: idx);
    }

    private void ExcludeListView_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        ExcludeDeleteButton.IsEnabled = ExcludeListView.SelectedIndex >= 0;
    }

    private void ExcludeDeleteButton_Click(object sender, RoutedEventArgs e)
    {
        if (ExcludeListView.SelectedItem is not string selected) return;
        _settings.Exclude.Remove(selected);
        SettingsStore.Save(_settings);
        RefreshPriorityAndExcludeLists();
    }

    // ==================== LOGS & NOTIFICATIONS ====================

    private void AppendLogEntry(LogEntry entry)
    {
        bool wasAtBottom = ConsoleScrollViewer.ScrollableHeight <= 1.0
            || ConsoleScrollViewer.VerticalOffset >= ConsoleScrollViewer.ScrollableHeight - LogLineHeight;

        _logLines.Add(entry.FormattedLine);
        if (_logLines.Count > 250)
        {
            _logLines.RemoveAt(0);
        }

        var sb = new StringBuilder();
        for (int i = 0; i < _logLines.Count; i++)
        {
            if (i > 0) sb.AppendLine();
            sb.Append(_logLines[i]);
        }
        ConsoleOutputText.Text = sb.ToString();
        ConsoleLineCountText.Text = _logLines.Count <= 1
            ? $"{_logLines.Count} entrée"
            : $"{_logLines.Count} entrées";

        if (wasAtBottom)
        {
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                double maxOffset = ConsoleScrollViewer.ScrollableHeight;
                double snapped = Math.Round(maxOffset / LogLineHeight) * LogLineHeight;
                ConsoleScrollViewer.ChangeView(null, Math.Clamp(snapped, 0, maxOffset), null, disableAnimation: true);
            });
        }
    }

    private void ConsoleScrollViewer_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        double maxOffset = ConsoleScrollViewer.ScrollableHeight;
        if (maxOffset <= 0) return;

        int delta = e.GetCurrentPoint(ConsoleScrollViewer).Properties.MouseWheelDelta;
        if (delta == 0) return;

        int linesStep = Math.Max(1, Math.Abs(delta) / 120);
        double direction = delta > 0 ? -1.0 : 1.0;
        double currentSnapped = Math.Round(ConsoleScrollViewer.VerticalOffset / LogLineHeight) * LogLineHeight;
        double target = Math.Clamp(currentSnapped + direction * linesStep * LogLineHeight, 0.0, maxOffset);

        ConsoleScrollViewer.ChangeView(null, target, null, disableAnimation: true);
        e.Handled = true;
    }

    private void ConsoleScrollViewer_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (e.IsIntermediate) return;

        double maxOffset = ConsoleScrollViewer.ScrollableHeight;
        if (maxOffset <= 0) return;

        double current = ConsoleScrollViewer.VerticalOffset;
        double snapped = Math.Clamp(Math.Round(current / LogLineHeight) * LogLineHeight, 0.0, maxOffset);
        if (Math.Abs(snapped - current) > 0.5)
        {
            ConsoleScrollViewer.ChangeView(null, snapped, null, disableAnimation: true);
        }
    }

    private void CopyLogsButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var pkg = new DataPackage();
            pkg.SetText(ConsoleOutputText.Text);
            Clipboard.SetContent(pkg);
        }
        catch { }
    }

    private void ClearLogsButton_Click(object sender, RoutedEventArgs e)
    {
        _logLines.Clear();
        ConsoleOutputText.Text = string.Empty;
        ConsoleLineCountText.Text = "0 entrée";
    }

    private void OnDropClaimed(DropClaimedNotification notif)
    {
        if (!_settings.TrayNotifications) return;
        string body = $"{notif.GameName}\n{notif.RewardsText} ({notif.ClaimedCount}/{notif.TotalCount})";
        _tray?.ShowBalloonNotification(_translator.Get("gui", "tray", "notification_title"), body, keepIconVisible: _isInTray);
    }

    // ==================== HEADER & OPTIONS DRAWER ====================

    private void PrimaryConnectButton_Click(object sender, RoutedEventArgs e)
    {
        if (_engine.Api.Session.IsAuthenticated)
        {
            _engine.RequestReload();
        }
        else
        {
            OpenLoginWindow();
        }
    }

    private void ReloadButton_Click(object sender, RoutedEventArgs e) => _engine.RequestReload();

    private void SwitchChannelButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedChannelId.HasValue)
        {
            _engine.SwitchToChannel(_selectedChannelId.Value);
        }
    }

    private void ThemeToggleButton_Click(object sender, RoutedEventArgs e)
    {
        string next = IsDarkActive ? "Light" : "Dark";
        _settings.Theme = next;
        _settings.DarkMode = next == "Dark";
        SettingsStore.Save(_settings);

        _suppressUiEvents = true;
        try { SelectComboByTag(ThemeComboBox, next); }
        finally { _suppressUiEvents = false; }

        ApplySavedTheme(next);
    }

    private void OptionsHeaderButton_Click(object sender, RoutedEventArgs e)
    {
        OptionsOverlay.Visibility = OptionsOverlay.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void CloseOptionsButton_Click(object sender, RoutedEventArgs e) => OptionsOverlay.Visibility = Visibility.Collapsed;
    private void OptionsScrim_PointerReleased(object sender, PointerRoutedEventArgs e) => OptionsOverlay.Visibility = Visibility.Collapsed;

    private void ThemeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents) return;
        if (ThemeComboBox.SelectedItem is ComboBoxItem item && item.Tag is string theme)
        {
            _settings.Theme = theme;
            _settings.DarkMode = theme == "Dark";
            SettingsStore.Save(_settings);
            ApplySavedTheme(theme);
        }
    }

    private void LanguageComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents) return;
        if (LanguageComboBox.SelectedItem is string lang)
        {
            _settings.Language = lang;
            _translator.SetLanguage(lang);
            if (_tray is not null)
            {
                _tray.ShowLabel = _translator.Get("gui", "tray", "show");
                _tray.ReloadLabel = _translator.Get("gui", "settings", "reload");
                _tray.QuitLabel = _translator.Get("gui", "tray", "quit");
            }
            SettingsStore.Save(_settings);
            AppendLogEntry(new LogEntry(DateTime.Now, "INFO", $"Langue sélectionnée : {lang}."));
        }
    }

    private void AutostartToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        AutostartManager.SetEnabled(AutostartToggle.IsOn, _settings.AutostartTray);
    }

    private void AutostartTrayToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _settings.AutostartTray = AutostartTrayToggle.IsOn;
        SettingsStore.Save(_settings);
        if (AutostartToggle.IsOn)
        {
            AutostartManager.SetEnabled(true, _settings.AutostartTray);
        }
    }

    private void MinimizeToTrayToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _settings.MinimizeToTray = MinimizeToTrayToggle.IsOn;
        SettingsStore.Save(_settings);
    }

    private void CloseToTrayToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _settings.CloseToTray = CloseToTrayToggle.IsOn;
        SettingsStore.Save(_settings);
    }

    private void TrayNotificationsToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _settings.TrayNotifications = TrayNotificationsToggle.IsOn;
        SettingsStore.Save(_settings);
    }

    private void ProxyTextBox_LostFocus(object sender, RoutedEventArgs e) => SaveProxySetting();
    private void ApplyProxyButton_Click(object sender, RoutedEventArgs e) => SaveProxySetting();

    private void SaveProxySetting()
    {
        string raw = ProxyTextBox.Text.Trim();
        if (string.IsNullOrEmpty(raw))
        {
            _settings.Proxy = string.Empty;
        }
        else if (Uri.TryCreate(raw, UriKind.Absolute, out Uri? uri) && !string.IsNullOrWhiteSpace(uri.Host) && uri.Port > 0)
        {
            _settings.Proxy = raw;
        }
        else
        {
            ProxyTextBox.Text = string.Empty;
            _settings.Proxy = string.Empty;
        }

        SettingsStore.Save(_settings);
        UpdateProxyStatusText();
    }

    private void UpdateProxyStatusText()
    {
        ProxyStatusText.Text = string.IsNullOrWhiteSpace(_settings.Proxy)
            ? "Aucun proxy configuré"
            : $"Proxy enregistré : {_settings.Proxy}";
    }

    private void ConnectionQualityComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents) return;
        if (ConnectionQualityComboBox.SelectedItem is ComboBoxItem item && int.TryParse(item.Tag?.ToString(), out int q))
        {
            _settings.ConnectionQuality = Math.Clamp(q, 1, 6);
            SettingsStore.Save(_settings);
            _engine.Api.ReconfigureHttp(_settings);
        }
    }

    private void OpenDataFolderButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", AppPaths.DataDir) { UseShellExecute = true });
        }
        catch { }
    }

    private void BadgesEmotesToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _settings.EnableBadgesEmotes = BadgesEmotesToggle.IsOn;
        SettingsStore.Save(_settings);
    }

    private void AvailableDropsCheckToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _settings.AvailableDropsCheck = AvailableDropsCheckToggle.IsOn;
        SettingsStore.Save(_settings);
    }

    private async void LogoutButton_Click(object sender, RoutedEventArgs e)
    {
        LogoutButton.IsEnabled = false;
        await _engine.LogoutAsync();
        OptionsOverlay.Visibility = Visibility.Collapsed;
    }

    private void OpenTwitchInventoryLink_Click(object sender, RoutedEventArgs e) => OpenUrl("https://www.twitch.tv/drops/inventory");
    private void OpenTwitchCampaignsLink_Click(object sender, RoutedEventArgs e) => OpenUrl("https://www.twitch.tv/drops/campaigns");

    private void InventoryFilter_Changed(object sender, RoutedEventArgs e) => RenderInventory();
    private void InventorySearchBox_TextChanged(object sender, TextChangedEventArgs e) => RenderInventory();
    private void InventoryRefreshButton_Click(object sender, RoutedEventArgs e) => _engine.RequestReload();

    private void RootGrid_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape)
        {
            if (OptionsOverlay.Visibility == Visibility.Visible)
            {
                OptionsOverlay.Visibility = Visibility.Collapsed;
                e.Handled = true;
            }
            else if (_selectedChannelId.HasValue)
            {
                _selectedChannelId = null;
                RenderChannels();
                e.Handled = true;
            }
        }
        else if (e.Key == VirtualKey.F5)
        {
            _engine.RequestReload();
            e.Handled = true;
        }
    }

    // ==================== TRAY & LIFECYCLE ====================

    private void MinimizeToTray()
    {
        _isInTray = true;
        _tray?.EnsureShown();
        AppWindow.IsShownInSwitchers = false;
        AppWindow.Hide();
        Win32WindowHelper.HideWindow(_hwnd);
    }

    private void RestoreFromTray()
    {
        _isInTray = false;
        _tray?.Hide();
        AppWindow.IsShownInSwitchers = true;
        AppWindow.Show();
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
        {
            presenter.Restore();
        }
        Win32WindowHelper.ShowAndFocus(_hwnd);
        Activate();
    }

    private void AppWindow_Changed(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (!_isInTray
            && _settings.MinimizeToTray
            && args.DidPresenterChange
            && sender.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized })
        {
            MinimizeToTray();
        }
    }

    public void BringToForegroundFromBackground()
    {
        DispatcherQueue.TryEnqueue(RestoreFromTray);
    }

    private void AppWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (!_forceExit)
        {
            args.Cancel = true;
            if (_settings.CloseToTray)
            {
                MinimizeToTray();
            }
            else
            {
                _ = ForceExitAsync();
            }
        }
    }

    private async Task ForceExitAsync()
    {
        if (_isShuttingDown) return;
        _isShuttingDown = true;
        _forceExit = true;
        _countdownTimer.Stop();
        _loginWindow?.Close();
        await _engine.StopAsync();
        _tray?.Dispose();
        _win32Helper?.Dispose();
        Close();
    }

    private void MainWindow_Closed(object sender, WindowEventArgs args)
    {
        _countdownTimer.Stop();
        _loginWindow?.Close();
        if (!_isShuttingDown)
        {
            _isShuttingDown = true;
            try { _engine.StopAsync().GetAwaiter().GetResult(); } catch { }
        }
        _engine.Dispose();
        _tray?.Dispose();
        _win32Helper?.Dispose();
    }

    private static void SelectComboByTag(ComboBox combo, string tag)
    {
        foreach (object item in combo.Items)
        {
            if (item is ComboBoxItem cbi && string.Equals(cbi.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedItem = cbi;
                return;
            }
        }
    }

    private static void OpenUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return;
        }
        try { Process.Start(new ProcessStartInfo(uri.ToString()) { UseShellExecute = true }); }
        catch { }
    }

    private void LoadStressTestPreviewData()
    {
        string[] sampleGames =
        [
            "Dofus", "DOFUS Touch", "VALORANT", "League of Legends", "Rust",
            "World of Warcraft", "Escape from Tarkov", "Rocket League", "Apex Legends",
            "Counter-Strike 2", "Path of Exile 2", "Diablo IV", "Warframe", "Sea of Thieves",
            "Overwatch 2", "Destiny 2", "Rainbow Six Siege", "Dead by Daylight",
            "Palworld", "Helldivers 2", "Minecraft", "Fortnite", "Genshin Impact",
            "Marvel Rivals", "Lost Ark", "New World", "Black Desert", "Hearthstone",
            "Wakfu", "Waven", "Subnautica", "Terraria", "Stardew Valley", "Baldur's Gate 3",
            "Elden Ring", "Monster Hunter Wilds", "Cyberpunk 2077", "Call of Duty",
            "EA Sports FC 26", "Dota 2"
        ];

        DateTimeOffset now = DateTimeOffset.UtcNow;
        var campaigns = new List<DropsCampaign>();
        var channels = new List<ChannelInfo>();

        for (int i = 0; i < 150; i++)
        {
            string gameName = sampleGames[i % sampleGames.Length] + (i >= sampleGames.Length ? $" #{(i / sampleGames.Length) + 1}" : string.Empty);
            bool linked = i % 3 != 0;
            bool upcoming = i % 7 == 0;
            bool expired = i % 11 == 0;
            DateTimeOffset start = upcoming ? now.AddDays(2) : expired ? now.AddDays(-10) : now.AddDays(-2);
            DateTimeOffset end = upcoming ? now.AddDays(9) : expired ? now.AddDays(-1) : now.AddDays(5);

            var dropsArr = new JsonArray();
            int dropCount = 2 + (i % 5); // 2 to 6 drops per campaign
            for (int d = 0; d < dropCount; d++)
            {
                bool claimed = !upcoming && d == 0 && i % 2 == 0;
                int req = (d + 1) * 30;
                int cur = claimed ? req : (d == 1 && i == 0 ? 35 : 0);
                dropsArr.Add(new JsonObject
                {
                    ["id"] = $"stress-drop-{i}-{d}",
                    ["name"] = $"Récompense #{d + 1}",
                    ["startAt"] = start.ToString("O"),
                    ["endAt"] = end.ToString("O"),
                    ["requiredMinutesWatched"] = req,
                    ["self"] = new JsonObject
                    {
                        ["dropInstanceID"] = $"inst-{i}-{d}",
                        ["isClaimed"] = claimed,
                        ["currentMinutesWatched"] = cur,
                    },
                    ["benefitEdges"] = new JsonArray(new JsonObject
                    {
                        ["benefit"] = new JsonObject
                        {
                            ["id"] = $"ben-{i}-{d}",
                            ["name"] = $"Coffre {gameName} #{d + 1}",
                            ["distributionType"] = "DIRECT_ENTITLEMENT",
                            ["imageAssetURL"] = string.Empty,
                        }
                    }),
                    ["preconditionDrops"] = new JsonArray(),
                });
            }

            var campObj = new JsonObject
            {
                ["id"] = $"stress-camp-{i}",
                ["name"] = $"Campagne Drops Saison {(i % 5) + 1}",
                ["status"] = expired ? "EXPIRED" : upcoming ? "UPCOMING" : "ACTIVE",
                ["startAt"] = start.ToString("O"),
                ["endAt"] = end.ToString("O"),
                ["accountLinkURL"] = "https://www.twitch.tv/drops/campaigns",
                ["self"] = new JsonObject { ["isAccountConnected"] = linked },
                ["game"] = new JsonObject
                {
                    ["id"] = (10000 + i).ToString(),
                    ["displayName"] = gameName,
                    ["boxArtURL"] = string.Empty,
                },
                ["allow"] = new JsonObject { ["isEnabled"] = false, ["channels"] = new JsonArray() },
                ["timeBasedDrops"] = dropsArr,
            };
            campaigns.Add(new DropsCampaign(campObj, new Dictionary<string, DateTimeOffset>(), () => _settings.EnableBadgesEmotes));
        }

        for (int c = 0; c < 60; c++)
        {
            var ch = new ChannelInfo(50000 + c, $"streamer_{c + 1}", c == 0 ? "AnkamaLive" : $"Streamer_{c + 1}", aclBased: c % 4 == 0)
            {
                Stream = new StreamInfo(90000 + c, campaigns[c].Game, 4200 - c * 40, "Drops activés !", dropsEnabled: true),
            };
            channels.Add(ch);
        }

        _inventorySnapshot = campaigns;
        _discoveredGames = campaigns.Select(c => c.Game.Name).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n => n).ToList();
        _channelsSnapshot = channels;
        _watchingChannelId = channels[0].Id;

        UpdateTrayAndBadgeState(TrayIconState.Active);
        UpdateStatusText("En train de regarder : AnkamaLive");
        UpdateDropDisplay(new DropDisplaySnapshot(campaigns[0].Drops.Skip(1).First(), StartCountdown: false, SubtractOneMinute: false));
        RenderChannels();
        RenderInventory();
        RenderAvailableGames();
        AppendLogEntry(new LogEntry(DateTime.Now, "INFO", "Mode stress-test chargé : 150 campagnes, 60 chaînes."));
    }
}
