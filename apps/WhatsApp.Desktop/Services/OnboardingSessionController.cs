using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using Microsoft.UI.Dispatching;
using WhatsApp.Api;
using WhatsApp.Protocol.Abstractions;
using WhatsApp.Protocol.Crypto;
using WhatsApp.Storage.Sqlite;
using WhatsApp.Transport;

namespace WhatsApp.Desktop.Services;

/// <summary>
/// Owns the standalone GUI <see cref="SqliteBackend"/>, <see cref="ConnectionOrchestrator"/>,
/// and <see cref="DispatcherQueue"/> event delivery for the onboarding flow.
/// </summary>
public sealed class OnboardingSessionController : INotifyPropertyChanged, IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly OnboardingStateMachine _machine = new();
    private DispatcherQueue? _dispatcher;
    private SqliteBackend? _backend;
    private WhatsAppHttpClient? _httpClient;
    private ConnectionOrchestrator? _orchestrator;
    private CancellationTokenSource? _pumpCts;
    private Task? _pumpTask;
    private CancellationTokenSource? _phoneRequestCts;
    private long _phoneRequestVersion;
    private string? _lastSubmittedPhoneDigits;
    private int _disposed;
    private OnboardingSnapshot _snapshot;

    public event PropertyChangedEventHandler? PropertyChanged;

    public OnboardingSnapshot Snapshot
    {
        get => _snapshot;
        private set
        {
            if (!Equals(_snapshot, value))
            {
                _snapshot = value;
                OnPropertyChanged();
            }
        }
    }

    public OnboardingSessionController()
    {
        _snapshot = _machine.Current;
    }

    public void AttachDispatcher(DispatcherQueue dispatcher)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        bool isRegistered;
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            EnsureDirectory();
            _backend = new SqliteBackend(DesktopStoragePaths.DatabasePath, deviceId: 1);
            await _backend.InitializeAsync(ct).ConfigureAwait(false);

            DeviceCredentials creds = await _backend.Device.LoadOrCreateAsync(ct).ConfigureAwait(false);
            if (!creds.IsRegistered && string.IsNullOrWhiteSpace(creds.PushName))
            {
                creds.PushName = "WhatsApp Desktop";
                await _backend.Device.SaveAsync(creds, ct).ConfigureAwait(false);
            }

            isRegistered = creds.IsRegistered;
            var chats = await _backend.History.GetChatsAsync(limit: 50, ct: ct).ConfigureAwait(false);
            _machine.SetSyncedChatCount(chats.Count);
            PublishSnapshot(_machine.SetStorageLoaded(isRegistered));

            if (isRegistered)
            {
                await StartOrchestratorLockedAsync(ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            PublishSnapshot(_machine.ApplyEvent(new ConnectFailureEvent(-1, ex.Message)));
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task BeginLinkingAsync(CancellationToken ct = default)
    {
        CancelPendingPhoneRequest();
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            PublishSnapshot(_machine.BeginQrLinking());
            await StopOrchestratorLockedAsync().ConfigureAwait(false);
            await StartOrchestratorLockedAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            PublishSnapshot(_machine.ApplyEvent(new ConnectFailureEvent(-1, ex.Message)));
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task BackToWelcomeAsync(CancellationToken ct = default)
    {
        CancelPendingPhoneRequest();
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_orchestrator?.ActivePairing is { } pairing)
            {
                await pairing.CancelPairCodeFlowAsync(ct).ConfigureAwait(false);
            }
            await StopOrchestratorLockedAsync().ConfigureAwait(false);
            PublishSnapshot(_machine.ReturnToWelcome());
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task NavigateBackFromLinkAsync(CancellationToken ct = default)
    {
        if (_machine.Current.State == OnboardingState.LinkPhoneCodeReady)
        {
            await ChangePhoneNumberAsync(ct).ConfigureAwait(false);
            return;
        }
        await BackToWelcomeAsync(ct).ConfigureAwait(false);
    }

    public async Task ChangePhoneNumberAsync(CancellationToken ct = default)
    {
        CancelPendingPhoneRequest();
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_orchestrator?.ActivePairing is { } pairing)
            {
                await pairing.CancelPairCodeFlowAsync(ct).ConfigureAwait(false);
            }
            PublishSnapshot(_machine.SwitchToPhoneInput());
            await StopOrchestratorLockedAsync().ConfigureAwait(false);
            await StartOrchestratorLockedAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SwitchToPhoneModeAsync(CancellationToken ct = default)
    {
        CancelPendingPhoneRequest();
        PublishSnapshot(_machine.SwitchToPhoneInput());
        if (_orchestrator?.ActivePairing is { } pairing)
        {
            await pairing.CancelQrRotationAsync(ct).ConfigureAwait(false);
        }
        _ = EnsureGeoIpInBackgroundAsync();
    }

    public void ClearPhoneError()
    {
        PublishSnapshot(_machine.ClearInlinePhoneError());
    }

    public void MarkPairCodeExpired()
    {
        PublishSnapshot(_machine.MarkPairCodeExpired());
    }

    private async Task EnsureGeoIpInBackgroundAsync()
    {
        if (_machine.Current.DetectedCountryIso is not null)
        {
            return;
        }
        try
        {
            PairingHandler pairing = await WaitForActivePairingAsync(TimeSpan.FromSeconds(12), CancellationToken.None).ConfigureAwait(false);
            string? iso = await pairing.GetLinkCountryIsoAsync().ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(iso))
            {
                PublishSnapshot(_machine.SetDetectedCountryIso(iso));
            }
        }
        catch
        {
            // Country detection falls back to Windows RegionInfo cleanly on UI side.
        }
    }

    public async Task SwitchToQrModeAsync(CancellationToken ct = default)
    {
        CancelPendingPhoneRequest();
        if (_orchestrator?.ActivePairing is { } pairing)
        {
            await pairing.CancelPairCodeFlowAsync(ct).ConfigureAwait(false);
        }
        OnboardingSnapshot next = _machine.SwitchToQrMode();
        PublishSnapshot(next);
        if (next.State == OnboardingState.LinkQrConnecting || _orchestrator is null || !_orchestrator.IsRunning)
        {
            await ReloadQrAsync(ct).ConfigureAwait(false);
        }
    }

    public async Task ReloadQrAsync(CancellationToken ct = default)
    {
        await BeginLinkingAsync(ct).ConfigureAwait(false);
    }

    public async Task RequestPhonePairCodeAsync(string countryCodeDigits, string phoneLocalDigits, string? countryName = null, CancellationToken ct = default)
    {
        string ccDigits = new(countryCodeDigits.Where(char.IsAsciiDigit).ToArray());
        if (!int.TryParse(ccDigits, out int selectedCallingCode))
        {
            PublishSnapshot(_machine.SetInlinePhoneError("Select a country code."));
            return;
        }

        string? resolvedName = countryName
            ?? CountryCallingCatalog.All.FirstOrDefault(c => c.CallingCode == selectedCallingCode)?.Name;
        if (!PhoneNumberValidator.NormalizeAndValidate(selectedCallingCode, resolvedName, phoneLocalDigits, out string rawDigits, out string validationError))
        {
            PublishSnapshot(_machine.SetInlinePhoneError(validationError));
            return;
        }

        _lastSubmittedPhoneDigits = rawDigits;
        await ExecutePairCodeRequestAsync(rawDigits, showPushNotification: true, OnboardingState.LinkPhoneInput, ct).ConfigureAwait(false);
    }

    public async Task RegeneratePairCodeAsync(CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(_lastSubmittedPhoneDigits))
        {
            await ChangePhoneNumberAsync(ct).ConfigureAwait(false);
            return;
        }

        await ExecutePairCodeRequestAsync(_lastSubmittedPhoneDigits, showPushNotification: false, OnboardingState.LinkPhoneCodeReady, ct).ConfigureAwait(false);
    }

    private async Task ExecutePairCodeRequestAsync(string rawDigits, bool showPushNotification, OnboardingState expectedOriginState, CancellationToken ct)
    {
        (long myVersion, CancellationTokenSource requestCts) = StartPhoneRequest();
        using CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, requestCts.Token);

        try
        {
            PairingHandler pairing = await WaitForActivePairingAsync(TimeSpan.FromSeconds(12), linkedCts.Token).ConfigureAwait(false);
            await pairing.CancelPairCodeFlowAsync(linkedCts.Token).ConfigureAwait(false);
            await pairing.CancelQrRotationAsync(linkedCts.Token).ConfigureAwait(false);

            string code = await pairing.RequestPairCodeAsync(new PairCodeOptions
            {
                PhoneNumber = rawDigits,
                ShowPushNotification = showPushNotification
            }, linkedCts.Token).ConfigureAwait(false);

            if (IsStalePhoneRequest(myVersion, expectedOriginState))
            {
                await pairing.CancelPairCodeFlowAsync(CancellationToken.None).ConfigureAwait(false);
                return;
            }

            PublishSnapshot(_machine.SetPairCodeReady(code, $"+{rawDigits}", PairCodeCrypto.DefaultCodeValidity));
        }
        catch (OperationCanceledException) when (requestCts.IsCancellationRequested || IsStalePhoneRequest(myVersion, expectedOriginState))
        {
            // Navigation moved away (e.g., Back or Switch to QR) — drop cleanly without switching screens.
        }
        catch (Exception ex)
        {
            if (IsStalePhoneRequest(myVersion, expectedOriginState))
            {
                return;
            }

            PublishSnapshot(_machine.SetInlinePhoneError(FormatPairCodeRequestError(ex)));
        }
    }

    private (long Version, CancellationTokenSource Cts) StartPhoneRequest()
    {
        long nextVersion = Interlocked.Increment(ref _phoneRequestVersion);
        var nextCts = new CancellationTokenSource();
        CancellationTokenSource? prev = Interlocked.Exchange(ref _phoneRequestCts, nextCts);
        if (prev is not null)
        {
            try { prev.Cancel(); } catch { }
            prev.Dispose();
        }
        return (nextVersion, nextCts);
    }

    private void CancelPendingPhoneRequest()
    {
        Interlocked.Increment(ref _phoneRequestVersion);
        CancellationTokenSource? prev = Interlocked.Exchange(ref _phoneRequestCts, null);
        if (prev is not null)
        {
            try { prev.Cancel(); } catch { }
            prev.Dispose();
        }
    }

    private bool IsStalePhoneRequest(long version, OnboardingState expectedOriginState) =>
        Volatile.Read(ref _phoneRequestVersion) != version
        || _machine.Current.State != expectedOriginState;

    internal static string FormatPairCodeRequestError(Exception ex) => ex switch
    {
        IqException iq => PairCodeCrypto.ClassifyRejection(iq.ErrorCode, iq.ErrorText) switch
        {
            PairCodeRejectionCode.RateOverlimit => "Too many attempts. Please wait a bit and try again, or link with QR code.",
            PairCodeRejectionCode.FeatureNotAvailable => "Phone number linking isn't available for this account yet. Link with QR code instead.",
            PairCodeRejectionCode.BadRequest => "WhatsApp couldn't link this number. Check your country code and number, or use QR code.",
            PairCodeRejectionCode.Forbidden => "This phone number cannot be linked right now. Try linking with QR code instead.",
            PairCodeRejectionCode.InternalServerError => "WhatsApp servers couldn't generate a code right now. Please try again.",
            _ => "Couldn't generate a pairing code right now. Try again or link with QR code."
        },
        TimeoutException => "Connection is taking too long. Check your internet and try again.",
        _ => ex.Message
    };

    public async Task RetryAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            PublishSnapshot(_machine.BeginRetry());
            await StopOrchestratorLockedAsync().ConfigureAwait(false);
            await StartOrchestratorLockedAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            PublishSnapshot(_machine.ApplyEvent(new ConnectFailureEvent(-1, ex.Message)));
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SignOutAndResetAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await StopOrchestratorLockedAsync().ConfigureAwait(false);
            if (_backend is not null)
            {
                await _backend.Device.ClearPairingAsync(ct).ConfigureAwait(false);
            }
            _machine.SetSyncedChatCount(0);
            PublishSnapshot(_machine.SetStorageLoaded(isRegistered: false));
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<PairingHandler> WaitForActivePairingAsync(TimeSpan timeout, CancellationToken ct)
    {
        if (_orchestrator is null || !_orchestrator.IsRunning)
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_orchestrator is null || !_orchestrator.IsRunning)
                {
                    await StopOrchestratorLockedAsync().ConfigureAwait(false);
                    await StartOrchestratorLockedAsync(ct).ConfigureAwait(false);
                }
            }
            finally
            {
                _gate.Release();
            }
        }

        DateTimeOffset deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (_orchestrator?.ActivePairing is { } active)
            {
                return active;
            }
            await Task.Delay(100, ct).ConfigureAwait(false);
        }
        throw new TimeoutException("Still connecting to WhatsApp. Try again in a moment.");
    }

    private async Task StartOrchestratorLockedAsync(CancellationToken ct)
    {
        if (_backend is null)
        {
            throw new InvalidOperationException("Storage backend is not initialized.");
        }

        _httpClient ??= new WhatsAppHttpClient();
        _orchestrator = new ConnectionOrchestrator(
            _backend,
            new WebSocketTransportFactory(),
            new ConnectionOrchestratorOptions
            {
                Endpoints = [ConnectionOrchestratorOptions.DefaultChatWebSocketUri],
                HttpClient = _httpClient,
                PairingOptions = new PairingOptions
                {
                    QrDisplaySafetyBuffer = PairingOptions.DefaultQrDisplaySafetyBuffer
                },
                AutoSendActiveIq = true,
                AutoUploadPreKeys = true,
                AutoSyncAppState = true,
                ReconnectOnQrExhausted = false
            });

        _pumpCts = new CancellationTokenSource();
        _pumpTask = Task.Run(() => PumpEventsAsync(_orchestrator, _pumpCts.Token));
        await _orchestrator.StartAsync(ct).ConfigureAwait(false);
    }

    private async Task StopOrchestratorLockedAsync()
    {
        if (_pumpCts is not null)
        {
            await _pumpCts.CancelAsync().ConfigureAwait(false);
        }
        if (_orchestrator is not null)
        {
            await _orchestrator.DisposeAsync().ConfigureAwait(false);
            _orchestrator = null;
        }
        if (_pumpTask is not null)
        {
            try { await _pumpTask.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            _pumpTask = null;
        }
        _pumpCts?.Dispose();
        _pumpCts = null;
    }

    private async Task PumpEventsAsync(ConnectionOrchestrator orchestrator, CancellationToken ct)
    {
        try
        {
            await foreach (WhatsAppEvent evt in orchestrator.Events.ReadAllAsync(ct).ConfigureAwait(false))
            {
                if (evt is LoggedOutEvent && _backend is not null)
                {
                    try { await _backend.Device.ClearPairingAsync(ct).ConfigureAwait(false); }
                    catch { /* keep LoggedOut UI state even if clear fails */ }
                }

                if (evt is OfflineSyncCompletedEvent or HistorySyncReceivedEvent && _backend is not null)
                {
                    try
                    {
                        var chats = await _backend.History.GetChatsAsync(limit: 50, ct: ct).ConfigureAwait(false);
                        _machine.SetSyncedChatCount(chats.Count);
                    }
                    catch
                    {
                    }
                }

                if (evt is QrCodeEvent
                    && _machine.Current.State is OnboardingState.LinkPhoneInput or OnboardingState.LinkPhoneCodeReady
                    && orchestrator.ActivePairing is { } activePairing)
                {
                    await activePairing.CancelQrRotationAsync(ct).ConfigureAwait(false);
                }

                PublishSnapshot(_machine.ApplyEvent(evt));
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static void EnsureDirectory()
    {
        Directory.CreateDirectory(DesktopStoragePaths.AppDataDirectory);
    }

    private void PublishSnapshot(OnboardingSnapshot next)
    {
        if (_dispatcher is null || _dispatcher.HasThreadAccess)
        {
            Snapshot = next;
        }
        else
        {
            _dispatcher.TryEnqueue(() => Snapshot = next);
        }
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        CancelPendingPhoneRequest();
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopOrchestratorLockedAsync().ConfigureAwait(false);
            if (_backend is not null)
            {
                await _backend.DisposeAsync().ConfigureAwait(false);
                _backend = null;
            }
            _httpClient?.Dispose();
            _httpClient = null;
        }
        finally
        {
            _gate.Release();
            _gate.Dispose();
        }
    }
}
