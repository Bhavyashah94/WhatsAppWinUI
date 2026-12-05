using System.ComponentModel;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using WhatsApp.Desktop.Services;
using Windows.Graphics;
using Windows.UI;

namespace WhatsApp.Desktop;

public sealed partial class MainWindow : Window
{
    private const int DefaultWindowWidth = 1040;
    private const int DefaultWindowHeight = 700;
    private const int MinWindowWidth = 480;
    private const int MinWindowHeight = 520;

    private readonly OnboardingSessionController _session;
    private bool _shuttingDown;
    private bool _allowClose;

    public MainWindow(OnboardingSessionController session)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        InitializeComponent();

        ConfigureWindowChrome();

        _session.AttachDispatcher(DispatcherQueue);
        _session.PropertyChanged += OnSessionPropertyChanged;

        WelcomeScreen.Bind(_session);
        LinkScreen.Bind(_session);
        ConnectingScreen.Bind(_session);
        MainShellScreen.Bind(_session);

        ApplySnapshot(_session.Snapshot);

        Activated += OnWindowActivatedOnce;
        AppWindow.Closing += OnAppWindowClosing;
        Closed += OnWindowClosed;
    }

    private void ConfigureWindowChrome()
    {
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBarDragArea);

        AppWindow.Resize(new SizeInt32(DefaultWindowWidth, DefaultWindowHeight));

        if (AppWindow.Presenter is OverlappedPresenter overlapped)
        {
            overlapped.PreferredMinimumWidth = MinWindowWidth;
            overlapped.PreferredMinimumHeight = MinWindowHeight;
        }

        string iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
        if (File.Exists(iconPath))
        {
            AppWindow.SetIcon(iconPath);
        }

        UpdateCaptionButtonColors();
    }

    private void RootGrid_ActualThemeChanged(FrameworkElement sender, object args)
    {
        UpdateCaptionButtonColors();
    }

    private void UpdateCaptionButtonColors()
    {
        if (!AppWindowTitleBar.IsCustomizationSupported())
        {
            return;
        }

        AppWindowTitleBar bar = AppWindow.TitleBar;
        bar.ButtonBackgroundColor = Colors.Transparent;
        bar.ButtonInactiveBackgroundColor = Colors.Transparent;

        if (TryGetThemeColor("TextFillColorPrimaryBrush", out Color primary))
        {
            bar.ButtonForegroundColor = primary;
            bar.ButtonHoverForegroundColor = primary;
        }
        if (TryGetThemeColor("TextFillColorSecondaryBrush", out Color secondary))
        {
            bar.ButtonInactiveForegroundColor = secondary;
        }
        if (TryGetThemeColor("SubtleFillColorSecondaryBrush", out Color hoverBg))
        {
            bar.ButtonHoverBackgroundColor = hoverBg;
        }
        if (TryGetThemeColor("SubtleFillColorTertiaryBrush", out Color pressedBg))
        {
            bar.ButtonPressedBackgroundColor = pressedBg;
        }
    }

    private bool TryGetThemeColor(string resourceKey, out Color color)
    {
        if (RootGrid.Resources.TryGetValue(resourceKey, out object? localRes) && localRes is SolidColorBrush lb)
        {
            color = lb.Color;
            return true;
        }
        if (Application.Current.Resources.TryGetValue(resourceKey, out object? appRes) && appRes is SolidColorBrush ab)
        {
            color = ab.Color;
            return true;
        }
        color = default;
        return false;
    }

    private async void OnWindowActivatedOnce(object sender, WindowActivatedEventArgs args)
    {
        Activated -= OnWindowActivatedOnce;
        try
        {
            await _session.InitializeAsync().ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            AppDiagnostics.WriteLine(AppDiagnostics.FormatExceptionMessage("window-init", ex));
        }
    }

    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_allowClose)
        {
            return;
        }

        // Hide the window right away so close feels instant while flushing any in-flight logout/SQLite work.
        args.Cancel = true;
        sender.Hide();
        if (_shuttingDown)
        {
            return;
        }
        _ = FinishShutdownAndCloseAsync();
    }

    private async Task FinishShutdownAndCloseAsync()
    {
        if (!_shuttingDown)
        {
            _shuttingDown = true;
            _session.PropertyChanged -= OnSessionPropertyChanged;
            try
            {
                await _session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(4)).ConfigureAwait(true);
            }
            catch
            {
                // Bounded shutdown wait elapsed; allow process exit cleanly.
            }
        }

        _allowClose = true;
        Close();
    }

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        Activated -= OnWindowActivatedOnce;
        AppWindow.Closing -= OnAppWindowClosing;
        Closed -= OnWindowClosed;

        if (_shuttingDown)
        {
            return;
        }
        _shuttingDown = true;
        _session.PropertyChanged -= OnSessionPropertyChanged;
        _ = _session.DisposeAsync();
    }

    private void OnSessionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(OnboardingSessionController.Snapshot))
        {
            ApplySnapshot(_session.Snapshot);
        }
    }

    private void ApplySnapshot(OnboardingSnapshot snapshot)
    {
        switch (snapshot.State)
        {
            case OnboardingState.Welcome:
                WelcomeScreen.Visibility = Visibility.Visible;
                LinkScreen.Visibility = Visibility.Collapsed;
                ConnectingScreen.Visibility = Visibility.Collapsed;
                MainShellScreen.Visibility = Visibility.Collapsed;
                WelcomeScreen.ApplySnapshot(snapshot);
                MainShellScreen.ApplySnapshot(snapshot);
                break;

            case OnboardingState.LinkQrConnecting:
            case OnboardingState.LinkQrReady:
            case OnboardingState.LinkQrExpired:
            case OnboardingState.LinkPhoneInput:
            case OnboardingState.LinkPhoneCodeReady:
                WelcomeScreen.Visibility = Visibility.Collapsed;
                LinkScreen.Visibility = Visibility.Visible;
                ConnectingScreen.Visibility = Visibility.Collapsed;
                MainShellScreen.Visibility = Visibility.Collapsed;
                LinkScreen.ApplySnapshot(snapshot);
                break;

            case OnboardingState.ReadyForChats:
                WelcomeScreen.Visibility = Visibility.Collapsed;
                LinkScreen.Visibility = Visibility.Collapsed;
                ConnectingScreen.Visibility = Visibility.Collapsed;
                MainShellScreen.Visibility = Visibility.Visible;
                MainShellScreen.ApplySnapshot(snapshot);
                break;

            default:
                WelcomeScreen.Visibility = Visibility.Collapsed;
                LinkScreen.Visibility = Visibility.Collapsed;
                ConnectingScreen.Visibility = Visibility.Visible;
                MainShellScreen.Visibility = Visibility.Collapsed;
                ConnectingScreen.ApplySnapshot(snapshot);
                break;
        }
    }
}
