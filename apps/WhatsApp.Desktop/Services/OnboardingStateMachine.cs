using WhatsApp.Protocol.Abstractions;

namespace WhatsApp.Desktop.Services;

public enum OnboardingState
{
    CheckingStorage,
    Welcome,
    LinkQrConnecting,
    LinkQrReady,
    LinkQrExpired,
    LinkPhoneInput,
    LinkPhoneCodeReady,
    PairingFinishing,
    Connecting,
    Syncing,
    ReadyForChats,
    NetworkError,
    LoggedOutOrReset
}

public sealed record OnboardingSnapshot(
    OnboardingState State,
    bool IsPaired,
    string? QrData,
    string? PairCode,
    string? PairPhoneDisplay,
    string? ActiveLinkCodeHint,
    string StatusText,
    string? ErrorDetail,
    int OfflineExpectedCount,
    int SyncedChatCount,
    string? DetectedCountryIso = null,
    DateTimeOffset? QrExpiresAtUtc = null,
    DateTimeOffset? PairCodeExpiresAtUtc = null,
    bool IsPairCodeExpired = false,
    bool IsPairCodeConfirming = false);

/// <summary>
/// Pure deterministic state transitions for the First-Run / Onboarding UI.
/// Keeps UI transition rules completely independent of WinUI controls or DispatcherQueue.
/// </summary>
public sealed class OnboardingStateMachine
{
    private readonly TimeProvider _timeProvider;

    public OnboardingStateMachine(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public OnboardingSnapshot Current { get; private set; } = new(
        State: OnboardingState.CheckingStorage,
        IsPaired: false,
        QrData: null,
        PairCode: null,
        PairPhoneDisplay: null,
        ActiveLinkCodeHint: null,
        StatusText: "Opening...",
        ErrorDetail: null,
        OfflineExpectedCount: 0,
        SyncedChatCount: 0);

    private bool _inPhoneMode;

    public OnboardingSnapshot SetStorageLoaded(bool isRegistered)
    {
        _inPhoneMode = false;
        Current = isRegistered
            ? Current with
            {
                State = OnboardingState.Connecting,
                IsPaired = true,
                QrData = null,
                QrExpiresAtUtc = null,
                PairCode = null,
                PairCodeExpiresAtUtc = null,
                IsPairCodeExpired = false,
                IsPairCodeConfirming = false,
                StatusText = "Connecting...",
                ErrorDetail = null
            }
            : Current with
            {
                State = OnboardingState.Welcome,
                IsPaired = false,
                QrData = null,
                QrExpiresAtUtc = null,
                PairCode = null,
                PairCodeExpiresAtUtc = null,
                IsPairCodeExpired = false,
                IsPairCodeConfirming = false,
                StatusText = string.Empty,
                ErrorDetail = null
            };
        return Current;
    }

    public OnboardingSnapshot BeginQrLinking()
    {
        _inPhoneMode = false;
        Current = Current with
        {
            State = OnboardingState.LinkQrConnecting,
            IsPaired = false,
            QrData = null,
            QrExpiresAtUtc = null,
            PairCode = null,
            PairCodeExpiresAtUtc = null,
            IsPairCodeExpired = false,
            IsPairCodeConfirming = false,
            ActiveLinkCodeHint = null,
            StatusText = "Generating QR code...",
            ErrorDetail = null
        };
        return Current;
    }

    public OnboardingSnapshot ReturnToWelcome()
    {
        _inPhoneMode = false;
        Current = Current with
        {
            State = OnboardingState.Welcome,
            IsPaired = false,
            QrData = null,
            QrExpiresAtUtc = null,
            PairCode = null,
            PairCodeExpiresAtUtc = null,
            IsPairCodeExpired = false,
            IsPairCodeConfirming = false,
            ActiveLinkCodeHint = null,
            StatusText = string.Empty,
            ErrorDetail = null
        };
        return Current;
    }

    public OnboardingSnapshot SwitchToPhoneInput()
    {
        _inPhoneMode = true;
        Current = Current with
        {
            State = OnboardingState.LinkPhoneInput,
            QrData = null,
            QrExpiresAtUtc = null,
            PairCode = null,
            PairCodeExpiresAtUtc = null,
            IsPairCodeExpired = false,
            IsPairCodeConfirming = false,
            ActiveLinkCodeHint = null,
            ErrorDetail = null,
            StatusText = "Enter your phone number to get an 8-character code."
        };
        return Current;
    }

    public OnboardingSnapshot SwitchToQrMode()
    {
        _inPhoneMode = false;
        Current = Current with
        {
            State = OnboardingState.LinkQrConnecting,
            QrData = null,
            QrExpiresAtUtc = null,
            PairCode = null,
            PairCodeExpiresAtUtc = null,
            IsPairCodeExpired = false,
            IsPairCodeConfirming = false,
            ActiveLinkCodeHint = null,
            ErrorDetail = null,
            StatusText = "Generating QR code..."
        };
        return Current;
    }

    public OnboardingSnapshot SetPairCodeReady(string code, string phoneDisplay, TimeSpan? validFor = null)
    {
        _inPhoneMode = true;
        Current = Current with
        {
            State = OnboardingState.LinkPhoneCodeReady,
            PairCode = code,
            PairPhoneDisplay = phoneDisplay,
            PairCodeExpiresAtUtc = _timeProvider.GetUtcNow() + (validFor ?? TimeSpan.FromSeconds(180)),
            IsPairCodeExpired = false,
            IsPairCodeConfirming = false,
            ActiveLinkCodeHint = null,
            ErrorDetail = null,
            StatusText = "Enter this code on your phone"
        };
        return Current;
    }

    public OnboardingSnapshot MarkPairCodeExpired()
    {
        if (Current.State == OnboardingState.LinkPhoneCodeReady && !Current.IsPairCodeExpired)
        {
            Current = Current with
            {
                IsPairCodeExpired = true,
                IsPairCodeConfirming = false,
                ActiveLinkCodeHint = null,
                StatusText = "Code expired"
            };
        }
        return Current;
    }

    public OnboardingSnapshot SetInlinePhoneError(string message)
    {
        Current = Current with
        {
            State = OnboardingState.LinkPhoneInput,
            ErrorDetail = message
        };
        return Current;
    }

    public OnboardingSnapshot ClearInlinePhoneError()
    {
        if (Current.State == OnboardingState.LinkPhoneInput && Current.ErrorDetail is not null)
        {
            Current = Current with { ErrorDetail = null };
        }
        return Current;
    }

    public OnboardingSnapshot BeginRetry()
    {
        if (Current.IsPaired)
        {
            Current = Current with
            {
                State = OnboardingState.Connecting,
                StatusText = "Reconnecting...",
                ErrorDetail = null
            };
        }
        else if (_inPhoneMode)
        {
            Current = Current with
            {
                State = OnboardingState.LinkPhoneInput,
                StatusText = "Retrying connection...",
                ErrorDetail = null
            };
        }
        else
        {
            Current = Current with
            {
                State = OnboardingState.LinkQrConnecting,
                QrData = null,
                QrExpiresAtUtc = null,
                StatusText = "Reconnecting...",
                ErrorDetail = null
            };
        }
        return Current;
    }

    public OnboardingSnapshot SetSyncedChatCount(int count)
    {
        Current = Current with { SyncedChatCount = count };
        return Current;
    }

    public OnboardingSnapshot SetDetectedCountryIso(string? iso)
    {
        if (!string.IsNullOrWhiteSpace(iso))
        {
            Current = Current with { DetectedCountryIso = iso.Trim().ToUpperInvariant() };
        }
        return Current;
    }

    public OnboardingSnapshot ApplyEvent(WhatsAppEvent evt)
    {
        ArgumentNullException.ThrowIfNull(evt);
        switch (evt)
        {
            case QrCodeEvent qr:
                Current = Current with
                {
                    IsPaired = false,
                    QrData = qr.QrData,
                    QrExpiresAtUtc = _timeProvider.GetUtcNow() + qr.Timeout,
                    ErrorDetail = null,
                    State = _inPhoneMode ? Current.State : OnboardingState.LinkQrReady,
                    StatusText = _inPhoneMode ? Current.StatusText : "Ready to scan"
                };
                break;

            case PairQrExhaustedEvent:
                Current = Current with
                {
                    QrData = null,
                    QrExpiresAtUtc = null,
                    State = _inPhoneMode ? Current.State : OnboardingState.LinkQrExpired,
                    StatusText = _inPhoneMode ? Current.StatusText : "QR code expired"
                };
                break;

            case PairCodeEvent pc:
                if (_inPhoneMode)
                {
                    Current = Current with
                    {
                        State = OnboardingState.LinkPhoneCodeReady,
                        PairCode = pc.Code,
                        PairCodeExpiresAtUtc = _timeProvider.GetUtcNow() + pc.Timeout,
                        IsPairCodeExpired = false,
                        IsPairCodeConfirming = false,
                        ErrorDetail = null,
                        StatusText = "Enter this code on your phone"
                    };
                }
                break;

            case PairCodeConfirmingEvent:
                if (Current.State == OnboardingState.LinkPhoneCodeReady && !Current.IsPairCodeExpired)
                {
                    Current = Current with
                    {
                        IsPairCodeConfirming = true,
                        ActiveLinkCodeHint = null,
                        StatusText = "Confirming with your phone..."
                    };
                }
                break;

            case PairCodeRefreshRequestedEvent:
                if (Current.State == OnboardingState.LinkPhoneCodeReady)
                {
                    Current = Current with
                    {
                        IsPairCodeExpired = true,
                        IsPairCodeConfirming = false,
                        ActiveLinkCodeHint = "This code timed out — generate a new code to continue.",
                        StatusText = "Code expired"
                    };
                }
                break;

            case PairSuccessEvent:
                _inPhoneMode = false;
                Current = Current with
                {
                    State = OnboardingState.PairingFinishing,
                    IsPaired = true,
                    QrData = null,
                    QrExpiresAtUtc = null,
                    PairCode = null,
                    PairCodeExpiresAtUtc = null,
                    IsPairCodeExpired = false,
                    IsPairCodeConfirming = false,
                    ActiveLinkCodeHint = null,
                    ErrorDetail = null,
                    StatusText = "Linked! Finishing setup..."
                };
                break;

            case PairErrorEvent pe:
                Current = Current with
                {
                    ErrorDetail = string.IsNullOrWhiteSpace(pe.ErrorText)
                        ? $"Linking failed (code {pe.ErrorCode})."
                        : pe.ErrorText,
                    State = _inPhoneMode ? OnboardingState.LinkPhoneInput : OnboardingState.LinkQrExpired,
                    PairCode = _inPhoneMode ? null : Current.PairCode,
                    PairCodeExpiresAtUtc = null,
                    IsPairCodeExpired = false,
                    IsPairCodeConfirming = false
                };
                break;

            case ConnectedEvent:
                _inPhoneMode = false;
                Current = Current with
                {
                    IsPaired = true,
                    State = OnboardingState.Syncing,
                    StatusText = "Loading your chats...",
                    ErrorDetail = null
                };
                break;

            case OfflineSyncPreviewEvent pre:
                if (Current.IsPaired)
                {
                    string detail = pre.Messages > 0
                        ? $"Syncing {pre.Messages} message(s)..."
                        : pre.ExpectedCount > 0
                            ? $"Syncing {pre.ExpectedCount} updates..."
                            : "Finalizing sync...";
                    Current = Current with
                    {
                        State = OnboardingState.Syncing,
                        OfflineExpectedCount = pre.ExpectedCount,
                        StatusText = detail
                    };
                }
                break;

            case OfflineSyncCompletedEvent:
                if (Current.IsPaired)
                {
                    Current = Current with
                    {
                        State = OnboardingState.ReadyForChats,
                        StatusText = "All caught up",
                        ErrorDetail = null
                    };
                }
                break;

            case ConnectFailureEvent cf:
                Current = Current with
                {
                    State = OnboardingState.NetworkError,
                    StatusText = "Couldn't connect to WhatsApp",
                    ErrorDetail = cf.Message ?? $"Connection refused (code {cf.ReasonCode})."
                };
                break;

            case DisconnectedEvent de when de.WillReconnect && Current.State is OnboardingState.LinkQrReady or OnboardingState.LinkQrConnecting:
                Current = Current with
                {
                    State = OnboardingState.LinkQrConnecting,
                    QrData = null,
                    QrExpiresAtUtc = null,
                    StatusText = "Reconnecting...",
                    ErrorDetail = "Connection interrupted. Waiting for internet..."
                };
                break;

            case DisconnectedEvent de when de.WillReconnect && Current.State == OnboardingState.LinkPhoneCodeReady:
                Current = Current with
                {
                    ActiveLinkCodeHint = "Connection interrupted — reconnecting..."
                };
                break;

            case DisconnectedEvent de when !de.WillReconnect && Current.State is not OnboardingState.Welcome and not OnboardingState.LoggedOutOrReset:
                Current = Current with
                {
                    State = OnboardingState.NetworkError,
                    StatusText = "Connection lost",
                    ErrorDetail = string.IsNullOrWhiteSpace(de.Reason)
                        ? "Check your internet connection and try again."
                        : de.Reason
                };
                break;

            case LoggedOutEvent le:
                _inPhoneMode = false;
                Current = Current with
                {
                    State = OnboardingState.LoggedOutOrReset,
                    IsPaired = false,
                    QrData = null,
                    PairCode = null,
                    StatusText = le.Header ?? "You were logged out from your phone",
                    ErrorDetail = le.Subtext ?? "Link this computer again to continue using WhatsApp."
                };
                break;
        }
        return Current;
    }
}
