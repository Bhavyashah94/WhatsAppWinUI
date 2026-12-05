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
        HeadlineText.Text = string.IsNullOrWhiteSpace(snapshot.StatusText) ? "Connecting..." : snapshot.StatusText;

        bool isErrorOrLoggedOut = snapshot.State is OnboardingState.NetworkError or OnboardingState.LoggedOutOrReset;
        bool isReady = snapshot.State == OnboardingState.ReadyForChats;
        bool isActiveLoading = !isErrorOrLoggedOut && !isReady;

        SyncProgressBar.Visibility = isActiveLoading ? Visibility.Visible : Visibility.Collapsed;
        if (isActiveLoading)
        {
            SyncProgressBar.IsIndeterminate = !snapshot.IsSyncProgressDeterminate;
            if (snapshot.IsSyncProgressDeterminate)
            {
                SyncProgressBar.Value = Math.Clamp(snapshot.SyncProgress, 0, 100);
            }
        }

        if (isErrorOrLoggedOut)
        {
            DetailText.Text = snapshot.ErrorDetail ?? string.Empty;
            DetailText.Visibility = string.IsNullOrEmpty(snapshot.ErrorDetail) ? Visibility.Collapsed : Visibility.Visible;
            DownloadingNoticeText.Visibility = Visibility.Collapsed;
            ActionButton.Content = snapshot.State == OnboardingState.LoggedOutOrReset ? "Log in again" : "Try again";
            ActionButton.Visibility = Visibility.Visible;
            SignOutButton.Visibility = snapshot.State == OnboardingState.NetworkError && snapshot.IsPaired
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
        else if (isActiveLoading)
        {
            bool showCounts = !string.IsNullOrWhiteSpace(snapshot.SyncDetailText);
            DetailText.Text = snapshot.SyncDetailText ?? string.Empty;
            DetailText.Visibility = showCounts ? Visibility.Visible : Visibility.Collapsed;

            bool showDownloadNotice = snapshot.State == OnboardingState.Syncing
                && (snapshot.IsInitialPostPairSync || snapshot.OfflineExpectedCount > 0);
            DownloadingNoticeText.Visibility = showDownloadNotice ? Visibility.Visible : Visibility.Collapsed;

            ActionButton.Visibility = Visibility.Collapsed;
            // Match WAWebLoadingScreen: expose Log out once past CheckingStorage so stalled syncs can unlink.
            SignOutButton.Visibility = snapshot.State == OnboardingState.CheckingStorage
                ? Visibility.Collapsed
                : Visibility.Visible;
        }
        else
        {
            DetailText.Visibility = Visibility.Collapsed;
            DownloadingNoticeText.Visibility = Visibility.Collapsed;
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

        ActionButton.IsEnabled = false;
        try
        {
            if (_state == OnboardingState.LoggedOutOrReset)
            {
                await _session.SignOutAndResetAsync().ConfigureAwait(true);
            }
            else
            {
                await _session.RetryAsync().ConfigureAwait(true);
            }
        }
        finally
        {
            ActionButton.IsEnabled = true;
        }
    }

    private async void SignOutButton_Click(object sender, RoutedEventArgs e)
    {
        if (_session is null)
        {
            return;
        }

        SignOutButton.IsEnabled = false;
        try
        {
            await _session.SignOutAndResetAsync().ConfigureAwait(true);
        }
        finally
        {
            SignOutButton.IsEnabled = true;
        }
    }
}
