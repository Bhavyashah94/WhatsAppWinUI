using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using WhatsApp.Desktop.Services;

namespace WhatsApp.Desktop;

public partial class App : Application
{
    private const string SingleInstanceKey = "WhatsApp.Desktop.Main";
    private static readonly TimeSpan RedirectTimeout = TimeSpan.FromSeconds(3);

    private MainWindow? _window;
    private AppInstance? _primaryInstance;
    private bool _bootLogged;

    public OnboardingSessionController Session { get; } = new();

    public App()
    {
        UnhandledException += OnAppUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        InitializeComponent();
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        if (!await EnsureSingleInstanceAsync().ConfigureAwait(true))
        {
            Exit();
            Environment.Exit(0);
            return;
        }

        if (_window is null)
        {
            _window = new MainWindow(Session);
            _window.Closed += OnMainWindowClosed;
        }

        _window.Activate();

        if (!_bootLogged)
        {
            _bootLogged = true;
            AppDiagnostics.WriteLine(AppDiagnostics.FormatBootstrapMessage());
        }
    }

    private async Task<bool> EnsureSingleInstanceAsync()
    {
        if (_primaryInstance is not null)
        {
            return true;
        }

        try
        {
            AppInstance mainInstance = AppInstance.FindOrRegisterForKey(SingleInstanceKey);
            if (!mainInstance.IsCurrent)
            {
                AppActivationArguments activatedArgs = AppInstance.GetCurrent().GetActivatedEventArgs();
                await mainInstance.RedirectActivationToAsync(activatedArgs)
                    .AsTask()
                    .WaitAsync(RedirectTimeout)
                    .ConfigureAwait(true);
                return false;
            }

            _primaryInstance = mainInstance;
            _primaryInstance.Activated += OnAppInstanceActivated;
        }
        catch (Exception ex)
        {
            // Fall back to launching if AppLifecycle registration is unavailable in the host environment.
            AppDiagnostics.WriteLine(AppDiagnostics.FormatExceptionMessage("single-instance", ex));
        }

        return true;
    }

    private void OnAppInstanceActivated(object? sender, AppActivationArguments e)
    {
        MainWindow? window = _window;
        window?.DispatcherQueue.TryEnqueue(() =>
        {
            _window?.Activate();
        });
    }

    private void OnMainWindowClosed(object sender, WindowEventArgs args)
    {
        if (_primaryInstance is not null)
        {
            _primaryInstance.Activated -= OnAppInstanceActivated;
        }

        _window = null;
    }

    private static void OnAppUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        AppDiagnostics.WriteLine(AppDiagnostics.FormatExceptionMessage("xaml", e.Exception, e.Message));
    }

    private static void OnDomainUnhandledException(object sender, System.UnhandledExceptionEventArgs e)
    {
        AppDiagnostics.WriteLine(
            AppDiagnostics.FormatExceptionMessage("domain", e.ExceptionObject as Exception, isTerminating: e.IsTerminating));
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        AppDiagnostics.WriteLine(AppDiagnostics.FormatExceptionMessage("task", e.Exception));
        e.SetObserved();
    }
}
