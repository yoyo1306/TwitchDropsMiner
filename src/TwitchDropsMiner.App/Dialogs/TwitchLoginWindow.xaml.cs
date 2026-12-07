using System.Diagnostics;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.Web.WebView2.Core;
using TwitchDropsMiner.Core;
using TwitchDropsMiner.Core.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.UI;
using WinRT.Interop;

namespace TwitchDropsMiner.App.Dialogs;

public sealed partial class TwitchLoginWindow : Window
{
    private readonly TwitchMinerEngine _engine;
    private readonly ElementTheme _theme;
    private CancellationTokenSource? _deviceCts;
    private DeviceCodeResponse? _currentDeviceCode;
    private bool _tokenCaptured;
    private bool _webViewInitialized;
    private bool _isClosed;

    public event Action<string, string?>? AccessTokenAcquired;

    public TwitchLoginWindow(TwitchMinerEngine engine, ElementTheme theme)
    {
        _engine = engine;
        _theme = theme;
        InitializeComponent();

        LoginRoot.RequestedTheme = theme;
        ConfigureWindow();
        ApplyBrushes();

        LoginRoot.Loaded += LoginRoot_Loaded;
        LoginRoot.ActualThemeChanged += (_, _) => ApplyBrushes();
        Closed += TwitchLoginWindow_Closed;
    }

    private void ConfigureWindow()
    {
        if (AppWindowTitleBar.IsCustomizationSupported())
        {
            AppWindow.TitleBar.ExtendsContentIntoTitleBar = true;
            AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Standard;
            AppWindow.TitleBar.ButtonBackgroundColor = Colors.Transparent;
            AppWindow.TitleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        }

        string icoPath = Path.Combine(AppPaths.IconsDir, "pickaxe.ico");
        if (File.Exists(icoPath))
        {
            AppWindow.SetIcon(icoPath);
        }

        IntPtr hwnd = WindowNative.GetWindowHandle(this);
        DisplayArea displayArea = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
        uint dpi = Helpers.Win32WindowHelper.GetDpiForWindow(hwnd);
        double scale = dpi > 0 ? dpi / 96.0 : 1.0;

        int w = (int)Math.Round(540 * scale);
        int h = (int)Math.Round(700 * scale);
        int x = displayArea.WorkArea.X + (displayArea.WorkArea.Width - w) / 2;
        int y = displayArea.WorkArea.Y + (displayArea.WorkArea.Height - h) / 2;
        AppWindow.MoveAndResize(new RectInt32(x, y, w, h));
    }

    private void ApplyBrushes()
    {
        bool dark = _theme == ElementTheme.Dark
            || (_theme == ElementTheme.Default && LoginRoot.ActualTheme == ElementTheme.Dark);

        var cardBg = new SolidColorBrush(dark ? Color.FromArgb(204, 43, 43, 43) : Color.FromArgb(224, 255, 255, 255));
        var subtleBg = new SolidColorBrush(dark ? Color.FromArgb(140, 36, 36, 36) : Color.FromArgb(180, 245, 247, 250));
        var border = new SolidColorBrush(dark ? Color.FromArgb(32, 255, 255, 255) : Color.FromArgb(26, 0, 0, 0));
        var muted = new SolidColorBrush(dark ? Color.FromArgb(255, 178, 178, 178) : Color.FromArgb(255, 92, 92, 92));

        WebViewInfoBanner.Background = subtleBg;
        WebViewInfoBanner.BorderBrush = border;
        WebViewContainer.BorderBrush = border;
        DeviceCodeCard.Background = cardBg;
        DeviceCodeCard.BorderBrush = border;
        CodeDisplayBox.Background = subtleBg;
        CodeDisplayBox.BorderBrush = border;
        DeviceCodeHintText.Foreground = muted;
        DeviceStatusText.Foreground = muted;

        if (AppWindowTitleBar.IsCustomizationSupported())
        {
            AppWindow.TitleBar.ButtonForegroundColor = dark ? Colors.White : Colors.Black;
            AppWindow.TitleBar.ButtonInactiveForegroundColor = dark
                ? Color.FromArgb(255, 160, 160, 160)
                : Color.FromArgb(255, 110, 110, 110);
        }

        UpdateModeButtonStyles(isWebView: WebViewPanel.Visibility == Visibility.Visible);
    }

    private void UpdateModeButtonStyles(bool isWebView)
    {
        bool dark = _theme == ElementTheme.Dark
            || (_theme == ElementTheme.Default && LoginRoot.ActualTheme == ElementTheme.Dark);

        var selectedBg = new SolidColorBrush(dark ? Color.FromArgb(75, 145, 70, 255) : Color.FromArgb(32, 119, 44, 232));
        var selectedBorder = new SolidColorBrush(dark ? Color.FromArgb(200, 169, 112, 255) : Color.FromArgb(180, 119, 44, 232));
        var normalBg = new SolidColorBrush(dark ? Color.FromArgb(140, 44, 44, 44) : Color.FromArgb(210, 255, 255, 255));
        var normalBorder = new SolidColorBrush(dark ? Color.FromArgb(32, 255, 255, 255) : Color.FromArgb(26, 0, 0, 0));

        WebViewModeButton.Background = isWebView ? selectedBg : normalBg;
        WebViewModeButton.BorderBrush = isWebView ? selectedBorder : normalBorder;
        DeviceCodeModeButton.Background = isWebView ? normalBg : selectedBg;
        DeviceCodeModeButton.BorderBrush = isWebView ? normalBorder : selectedBorder;
    }

    private async void LoginRoot_Loaded(object sender, RoutedEventArgs e)
    {
        await InitializeWebViewAsync();
    }

    private async Task InitializeWebViewAsync()
    {
        if (_webViewInitialized || _isClosed) return;
        try
        {
            Directory.CreateDirectory(AppPaths.WebView2UserDataDir);
            CoreWebView2Environment env = await CoreWebView2Environment.CreateWithOptionsAsync(
                browserExecutableFolder: null,
                userDataFolder: AppPaths.WebView2UserDataDir,
                options: null);
            if (_isClosed) return;
            await LoginWebView.EnsureCoreWebView2Async(env);
            if (_isClosed) return;
            _webViewInitialized = true;

            CoreWebView2 core = LoginWebView.CoreWebView2;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.NavigationStarting += Core_NavigationStarting;
            core.SourceChanged += Core_SourceChanged;
            core.HistoryChanged += Core_HistoryChanged;
            core.NavigationCompleted += (_, _) =>
            {
                if (_isClosed) return;
                WebViewLoadingOverlay.Visibility = Visibility.Collapsed;
                TryInspectCurrentUrl(core.Source);
            };

            core.Navigate(_engine.Api.BuildWebViewLoginUrl());
        }
        catch (Exception ex)
        {
            if (_isClosed) return;
            WebViewLoadingOverlay.Visibility = Visibility.Collapsed;
            WebViewStatusText.Text = $"WebView2 indisponible ({ex.Message}). Bascule vers le mode Code d'activation...";
            SwitchToDeviceCodeMode();
        }
    }

    private void Core_NavigationStarting(CoreWebView2 sender, CoreWebView2NavigationStartingEventArgs args)
    {
        TryInspectCurrentUrl(args.Uri);
    }

    private void Core_SourceChanged(CoreWebView2 sender, CoreWebView2SourceChangedEventArgs args)
    {
        TryInspectCurrentUrl(sender.Source);
    }

    private void Core_HistoryChanged(CoreWebView2 sender, object args)
    {
        TryInspectCurrentUrl(sender.Source);
    }

    private void TryInspectCurrentUrl(string? url)
    {
        if (_tokenCaptured || string.IsNullOrWhiteSpace(url)) return;
        string? token = TwitchApiClient.TryExtractAccessTokenFromUrl(url);
        if (string.IsNullOrEmpty(token)) return;

        _tokenCaptured = true;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isClosed) return;
            AccessTokenAcquired?.Invoke(token, _engine.Api.Client.ClientId);
            Close();
        });
    }

    private void WebViewModeButton_Click(object sender, RoutedEventArgs e)
    {
        CancelDeviceFlow();
        WebViewPanel.Visibility = Visibility.Visible;
        DeviceCodePanel.Visibility = Visibility.Collapsed;
        UpdateModeButtonStyles(isWebView: true);
        _ = InitializeWebViewAsync();
    }

    private void DeviceCodeModeButton_Click(object sender, RoutedEventArgs e)
    {
        SwitchToDeviceCodeMode();
    }

    private void SwitchToDeviceCodeMode()
    {
        WebViewPanel.Visibility = Visibility.Collapsed;
        DeviceCodePanel.Visibility = Visibility.Visible;
        UpdateModeButtonStyles(isWebView: false);
        _ = StartDeviceCodeFlowAsync();
    }

    private async Task StartDeviceCodeFlowAsync()
    {
        CancelDeviceFlow();
        _deviceCts = new CancellationTokenSource();
        CancellationToken ct = _deviceCts.Token;

        DeviceUserCodeText.Text = "--------";
        CopyCodeButton.IsEnabled = false;
        OpenActivateUrlButton.IsEnabled = false;
        DevicePollRing.IsActive = true;
        DeviceStatusText.Text = "Demande d'un code d'activation à Twitch...";

        try
        {
            DeviceCodeResponse code = await _engine.Api.RequestDeviceCodeAsync(Constants.SmartBoxClient, ct);
            _currentDeviceCode = code;

            DeviceUserCodeText.Text = code.UserCode;
            CopyCodeButton.IsEnabled = true;
            OpenActivateUrlButton.IsEnabled = true;
            DeviceStatusText.Text = "En attente de validation sur twitch.tv/activate...";

            string? token = await _engine.Api.PollDeviceTokenAsync(Constants.SmartBoxClient, code, ct);
            if (!string.IsNullOrEmpty(token) && !_tokenCaptured)
            {
                _tokenCaptured = true;
                AccessTokenAcquired?.Invoke(token, Constants.SmartBoxClient.ClientId);
                Close();
            }
            else if (!ct.IsCancellationRequested)
            {
                DevicePollRing.IsActive = false;
                DeviceStatusText.Text = "Le code a expiré. Cliquez à nouveau sur « Code d'activation » pour en générer un autre.";
            }
        }
        catch (OperationCanceledException)
        {
            // Cancelled on close or tab switch
        }
        catch (Exception ex)
        {
            DevicePollRing.IsActive = false;
            DeviceStatusText.Text = $"Erreur OAuth : {ex.Message}";
        }
    }

    private void CopyCodeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_currentDeviceCode is null) return;
        try
        {
            var pkg = new DataPackage();
            pkg.SetText(_currentDeviceCode.UserCode);
            Clipboard.SetContent(pkg);
            DeviceStatusText.Text = $"Code « {_currentDeviceCode.UserCode} » copié dans le presse-papiers.";
        }
        catch
        {
            DeviceStatusText.Text = "Impossible d'accéder au presse-papiers.";
        }
    }

    private void OpenActivateUrlButton_Click(object sender, RoutedEventArgs e)
    {
        if (_currentDeviceCode is null) return;
        try
        {
            Process.Start(new ProcessStartInfo(_currentDeviceCode.VerificationUri.ToString()) { UseShellExecute = true });
        }
        catch { }
    }

    private void CancelDeviceFlow()
    {
        if (_deviceCts is not null)
        {
            try { _deviceCts.Cancel(); } catch { }
            _deviceCts.Dispose();
            _deviceCts = null;
        }
    }

    private void TwitchLoginWindow_Closed(object sender, WindowEventArgs args)
    {
        _isClosed = true;
        CancelDeviceFlow();
    }
}
