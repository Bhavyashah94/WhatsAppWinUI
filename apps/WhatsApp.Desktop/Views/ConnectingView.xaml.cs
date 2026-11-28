using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WhatsApp.Desktop.Services;

namespace WhatsApp.Desktop.Views;

public sealed partial class ConnectingView : UserControl
{
    private OnboardingSessionController? _session;
    private OnboardingState _state;

    public ConnectingView()
    {
        InitializeComponent();
    }

    public void Bind(OnboardingSessionController session)
    {
        _session = session;
    }

    public void ApplySnapshot(OnboardingSnapshot snapshot)
    {
        _state = snapshot.State;
        HeadlineText.Text = snapshot.StatusText;

        bool isErrorOrLoggedOut = snapshot.State is OnboardingState.NetworkError or OnboardingState.LoggedOutOrReset;
        bool isReady = snapshot.State == OnboardingState.ReadyForChats;

        SyncProgressBar.Visibility = isErrorOrLoggedOut || isReady ? Visibility.Collapsed : Visibility.Visible;
        SyncProgressBar.IsIndeterminate = !(isErrorOrLoggedOut || isReady);

        if (isReady)
        {
            DetailText.Text = snapshot.SyncedChatCount > 0
                ? $"{snapshot.SyncedChatCount} chats synced. Chats screen is next."
                : "Connected. Chats screen is next.";
            DetailText.Visibility = Visibility.Visible;
            ActionButton.Visibility = Visibility.Collapsed;
            SignOutButton.Visibility = Visibility.Visible;
        }
        else if (isErrorOrLoggedOut)
        {
            DetailText.Text = snapshot.ErrorDetail ?? string.Empty;
            DetailText.Visibility = string.IsNullOrEmpty(snapshot.ErrorDetail) ? Visibility.Collapsed : Visibility.Visible;
            ActionButton.Content = snapshot.State == OnboardingState.LoggedOutOrReset ? "Log in again" : "Try again";
            ActionButton.Visibility = Visibility.Visible;
            SignOutButton.Visibility = Visibility.Collapsed;
        }
        else
        {
            DetailText.Visibility = Visibility.Collapsed;
            ActionButton.Visibility = Visibility.Collapsed;
            SignOutButton.Visibility = Visibility.Collapsed;
        }
    }

    private async void ActionButton_Click(object sender, RoutedEventArgs e)
    {
        if (_session is null)
        {
            return;
        }

        if (_state == OnboardingState.LoggedOutOrReset)
        {
            await _session.SignOutAndResetAsync().ConfigureAwait(true);
        }
        else
        {
            await _session.RetryAsync().ConfigureAwait(true);
        }
    }

    private async void SignOutButton_Click(object sender, RoutedEventArgs e)
    {
        if (_session is not null)
        {
            await _session.SignOutAndResetAsync().ConfigureAwait(true);
        }
    }
}
