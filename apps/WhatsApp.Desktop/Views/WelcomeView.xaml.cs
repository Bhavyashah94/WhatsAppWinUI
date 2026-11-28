using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WhatsApp.Desktop.Services;

namespace WhatsApp.Desktop.Views;

public sealed partial class WelcomeView : UserControl
{
    private OnboardingSessionController? _session;

    public WelcomeView()
    {
        InitializeComponent();
    }

    public void Bind(OnboardingSessionController session)
    {
        _session = session;
    }

    public void ApplySnapshot(OnboardingSnapshot snapshot)
    {
        GetStartedButton.IsEnabled = snapshot.State == OnboardingState.Welcome;
    }

    private async void GetStartedButton_Click(object sender, RoutedEventArgs e)
    {
        if (_session is null)
        {
            return;
        }
        GetStartedButton.IsEnabled = false;
        await _session.BeginLinkingAsync().ConfigureAwait(true);
    }
}
