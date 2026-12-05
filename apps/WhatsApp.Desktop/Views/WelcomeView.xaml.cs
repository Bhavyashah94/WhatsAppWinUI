using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WhatsApp.Desktop.Services;

namespace WhatsApp.Desktop.Views;

public sealed partial class WelcomeView : UserControl
{
    private OnboardingSessionController? _session;
    private bool _isStarting;
    private bool _isUnloaded;

    public WelcomeView()
    {
        InitializeComponent();
        Loaded += WelcomeView_Loaded;
        Unloaded += WelcomeView_Unloaded;
    }

    private void WelcomeView_Loaded(object sender, RoutedEventArgs e)
    {
        _isUnloaded = false;
    }

    private void WelcomeView_Unloaded(object sender, RoutedEventArgs e)
    {
        _isUnloaded = true;
    }

    public void Bind(OnboardingSessionController session)
    {
        ArgumentNullException.ThrowIfNull(session);
        _session = session;
    }

    public void ApplySnapshot(OnboardingSnapshot snapshot)
    {
        GetStartedButton.IsEnabled = !_isStarting && snapshot.State == OnboardingState.Welcome;
    }

    private async void GetStartedButton_Click(object sender, RoutedEventArgs e)
    {
        if (_session is null || _isStarting || _isUnloaded)
        {
            return;
        }

        _isStarting = true;
        GetStartedButton.IsEnabled = false;
        try
        {
            await _session.BeginLinkingAsync().ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            AppDiagnostics.WriteLine(AppDiagnostics.FormatExceptionMessage("WelcomeView.GetStartedButton_Click", ex));
        }
        finally
        {
            _isStarting = false;
            if (!_isUnloaded)
            {
                GetStartedButton.IsEnabled = _session?.Snapshot.State == OnboardingState.Welcome;
            }
        }
    }
}
