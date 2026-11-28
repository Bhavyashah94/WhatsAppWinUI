using Microsoft.UI.Xaml;
using WhatsApp.Desktop.Services;

namespace WhatsApp.Desktop;

public partial class App : Application
{
    private MainWindow? _window;

    public OnboardingSessionController Session { get; } = new();

    public App()
    {
        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _window = new MainWindow(Session);
        _window.Activate();
    }
}
