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
    bool IsPairCodeConfirming = false,
    double SyncProgress = 0,
    bool IsSyncProgressDeterminate = false,
    bool IsInitialPostPairSync = false,
    int SyncedMessageCount = 0,
    string? SyncDetailText = null,
    string? AccountName = null,
    bool IsBackgroundSyncing = false,
    double BackgroundSyncProgress = 0,
    string? BackgroundSyncStatusText = null,
    bool IsBackgroundSyncPaused = false);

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
    private int _offlineProcessedCount;
    private uint? _latestHistoryProgress;
    private int _knownTotalChunks;
    private bool _offlineCompletedSeen;
    private bool _initialBootstrapArrived;
    private bool _recentHistoryPending;

    public OnboardingSnapshot SetStorageLoaded(bool isRegistered)
    {
        _inPhoneMode = false;
        _offlineProcessedCount = 0;
        _latestHistoryProgress = null;
        _knownTotalChunks = 0;
        _offlineCompletedSeen = false;
        _initialBootstrapArrived = false;
        _recentHistoryPending = false;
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
                ErrorDetail = null,
                SyncProgress = 0,
                IsSyncProgressDeterminate = false,
                IsInitialPostPairSync = false,
                SyncDetailText = null,
                IsBackgroundSyncing = false,
                BackgroundSyncProgress = 0,
                BackgroundSyncStatusText = null,
                IsBackgroundSyncPaused = false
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
                ErrorDetail = null,
                SyncProgress = 0,
                IsSyncProgressDeterminate = false,
                IsInitialPostPairSync = false,
                SyncedMessageCount = 0,
                SyncDetailText = null,
                AccountName = null,
                IsBackgroundSyncing = false,
                BackgroundSyncProgress = 0,
                BackgroundSyncStatusText = null,
                IsBackgroundSyncPaused = false
            };
        return Current;
    }

    public OnboardingSnapshot RestorePersistedSyncState(
        HistorySyncProgressState? state,
        int pendingCount,
        int existingChatCount)
    {
        if (!Current.IsPaired)
        {
            return Current;
        }

        if (state is not null)
        {
            _knownTotalChunks = state.TotalChunks;
            if (state.LatestProgress > 0)
            {
                _latestHistoryProgress = (uint)Math.Clamp(state.LatestProgress, 0, 100);
            }
        }

        bool initialDone = state?.InitialCompleted ?? existingChatCount > 0;
        _initialBootstrapArrived = initialDone;

        if (!initialDone && existingChatCount == 0)
        {
            Current = Current with
            {
                IsInitialPostPairSync = true,
                StatusText = "Waiting for initial sync...",
                SyncDetailText = "Keep WhatsApp open on your phone"
            };
            return Current;
        }

        bool recentPending = (state is not null && !state.RecentCompleted) || pendingCount > 0;
        _recentHistoryPending = recentPending;
        long nowMs = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        bool isPaused = recentPending && state?.PausedUntilUtcMs is long pausedUntil && pausedUntil > nowMs;
        int pct = recentPending ? Math.Clamp(state?.LatestProgress ?? 0, 0, 99) : 0;

        Current = Current with
        {
            State = OnboardingState.ReadyForChats,
            SyncProgress = 100,
            IsSyncProgressDeterminate = true,
            IsInitialPostPairSync = false,
            StatusText = "All caught up",
            ErrorDetail = null,
            IsBackgroundSyncing = recentPending,
            IsBackgroundSyncPaused = isPaused,
            BackgroundSyncProgress = pct,
            BackgroundSyncStatusText = recentPending
                ? (isPaused
                    ? "Syncing paused · Open WhatsApp on your phone to continue"
                    : (pct > 0 ? $"Syncing older messages · {pct}%" : "Syncing older messages..."))
                : null
        };

        return Current;
    }

    public OnboardingSnapshot SetBootstrapWaitingHint(string statusText, string? detailText = null)
    {
        if (Current.IsPaired && Current.State is OnboardingState.Syncing or OnboardingState.Connecting or OnboardingState.PairingFinishing)
        {
            Current = Current with
            {
                StatusText = statusText,
                SyncDetailText = detailText ?? Current.SyncDetailText
            };
        }
        return Current;
    }

    public OnboardingSnapshot FailInitialSync(string headline, string detail)
    {
        if (Current.IsPaired && Current.State is OnboardingState.Syncing or OnboardingState.Connecting or OnboardingState.PairingFinishing)
        {
            Current = Current with
            {
                State = OnboardingState.NetworkError,
                StatusText = headline,
                ErrorDetail = detail,
                SyncDetailText = null
            };
        }
        return Current;
    }

    public OnboardingSnapshot SetBackgroundSyncPaused(bool paused)
    {
        if (!Current.IsBackgroundSyncing)
        {
            return Current;
        }

        if (paused)
        {
            Current = Current with
            {
                IsBackgroundSyncPaused = true,
                BackgroundSyncStatusText = "Syncing paused · Open WhatsApp on your phone to continue"
            };
        }
        else if (Current.IsBackgroundSyncPaused)
        {
            int pct = (int)Math.Round(Current.BackgroundSyncProgress);
            Current = Current with
            {
                IsBackgroundSyncPaused = false,
                BackgroundSyncStatusText = pct > 0 ? $"Syncing older messages · {pct}%" : "Syncing older messages..."
            };
        }
        return Current;
    }

    public OnboardingSnapshot ClearPausedBannerAfterExpiry()
    {
        if (Current.IsBackgroundSyncPaused)
        {
            _recentHistoryPending = false;
            Current = Current with
            {
                IsBackgroundSyncing = false,
                IsBackgroundSyncPaused = false,
                BackgroundSyncStatusText = null
            };
        }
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
                PairCode = null,
                PairCodeExpiresAtUtc = null,
                IsPairCodeExpired = false,
                IsPairCodeConfirming = false,
                ActiveLinkCodeHint = null,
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

    public OnboardingSnapshot SetSyncedCounts(int chatCount, int messageCount = 0)
    {
        string? detail = chatCount > 0 || messageCount > 0
            ? (messageCount > 0 ? $"{chatCount} chats · {messageCount} messages" : $"{chatCount} chats synced")
            : null;
        Current = Current with
        {
            SyncedChatCount = chatCount,
            SyncedMessageCount = messageCount,
            SyncDetailText = detail
        };
        return Current;
    }

    public OnboardingSnapshot SetSyncedChatCount(int count) => SetSyncedCounts(count, Current.SyncedMessageCount);

    public OnboardingSnapshot SetAccountName(string? accountName)
    {
        if (!string.IsNullOrWhiteSpace(accountName))
        {
            Current = Current with { AccountName = accountName.Trim() };
        }
        return Current;
    }

    public OnboardingSnapshot CompleteInitialSyncFallback()
    {
        if (Current.IsPaired && Current.State is OnboardingState.Syncing or OnboardingState.Connecting or OnboardingState.PairingFinishing)
        {
            Current = Current with
            {
                State = OnboardingState.ReadyForChats,
                SyncProgress = 100,
                IsSyncProgressDeterminate = true,
                IsInitialPostPairSync = false,
                StatusText = "All caught up",
                ErrorDetail = null
            };
        }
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
                    ErrorDetail = _inPhoneMode ? Current.ErrorDetail : null,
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
                        PairPhoneDisplay = string.IsNullOrWhiteSpace(Current.PairPhoneDisplay)
                            ? pc.PhoneNumber
                            : Current.PairPhoneDisplay,
                        PairCodeExpiresAtUtc = _timeProvider.GetUtcNow() + pc.Timeout,
                        IsPairCodeExpired = false,
                        IsPairCodeConfirming = false,
                        ActiveLinkCodeHint = null,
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
                _offlineProcessedCount = 0;
                _latestHistoryProgress = null;
                _knownTotalChunks = 0;
                _offlineCompletedSeen = false;
                _initialBootstrapArrived = false;
                _recentHistoryPending = false;
                Current = Current with
                {
                    State = OnboardingState.PairingFinishing,
                    IsPaired = true,
                    IsInitialPostPairSync = true,
                    QrData = null,
                    QrExpiresAtUtc = null,
                    PairCode = null,
                    PairCodeExpiresAtUtc = null,
                    IsPairCodeExpired = false,
                    IsPairCodeConfirming = false,
                    ActiveLinkCodeHint = null,
                    ErrorDetail = null,
                    OfflineExpectedCount = 0,
                    SyncProgress = 5,
                    IsSyncProgressDeterminate = true,
                    SyncDetailText = null,
                    StatusText = "Linked! Finishing setup...",
                    IsBackgroundSyncing = false,
                    BackgroundSyncProgress = 0,
                    BackgroundSyncStatusText = null,
                    IsBackgroundSyncPaused = false
                };
                break;

            case PairErrorEvent pe:
                Current = Current with
                {
                    IsPaired = false,
                    ErrorDetail = string.IsNullOrWhiteSpace(pe.ErrorText)
                        ? $"Linking failed (code {pe.ErrorCode})."
                        : pe.ErrorText,
                    State = _inPhoneMode ? OnboardingState.LinkPhoneInput : OnboardingState.LinkQrExpired,
                    StatusText = _inPhoneMode
                        ? "Enter your phone number to get an 8-character code."
                        : "Linking failed",
                    QrData = _inPhoneMode ? Current.QrData : null,
                    QrExpiresAtUtc = _inPhoneMode ? Current.QrExpiresAtUtc : null,
                    PairCode = _inPhoneMode ? null : Current.PairCode,
                    PairCodeExpiresAtUtc = null,
                    IsPairCodeExpired = false,
                    IsPairCodeConfirming = false,
                    ActiveLinkCodeHint = null
                };
                break;

            case ConnectedEvent:
                _inPhoneMode = false;
                if (Current.State == OnboardingState.ReadyForChats)
                {
                    Current = Current with
                    {
                        IsPaired = true,
                        QrData = null,
                        QrExpiresAtUtc = null,
                        PairCode = null,
                        PairCodeExpiresAtUtc = null,
                        IsPairCodeExpired = false,
                        IsPairCodeConfirming = false,
                        ActiveLinkCodeHint = null,
                        StatusText = "All caught up",
                        SyncDetailText = null,
                        ErrorDetail = null
                    };
                }
                else
                {
                    Current = Current with
                    {
                        IsPaired = true,
                        State = OnboardingState.Syncing,
                        QrData = null,
                        QrExpiresAtUtc = null,
                        PairCode = null,
                        PairCodeExpiresAtUtc = null,
                        IsPairCodeExpired = false,
                        IsPairCodeConfirming = false,
                        ActiveLinkCodeHint = null,
                        StatusText = Current.IsInitialPostPairSync ? "Loading your chats..." : "Connecting...",
                        SyncProgress = Current.IsInitialPostPairSync ? Math.Max(Current.SyncProgress, 10) : Current.SyncProgress,
                        IsSyncProgressDeterminate = Current.IsInitialPostPairSync || Current.IsSyncProgressDeterminate,
                        SyncDetailText = null,
                        ErrorDetail = null
                    };
                }
                break;

            case OfflineSyncPreviewEvent pre:
                if (Current.IsPaired)
                {
                    _offlineProcessedCount = 0;
                    bool hasDownload = pre.ExpectedCount > 0 || pre.Messages > 0;
                    if (Current.State == OnboardingState.ReadyForChats)
                    {
                        if (hasDownload && !_recentHistoryPending)
                        {
                            string bgText = pre.Messages > 0
                                ? $"Syncing {pre.Messages} message(s)..."
                                : $"Syncing {pre.ExpectedCount} updates...";
                            Current = Current with
                            {
                                OfflineExpectedCount = pre.ExpectedCount,
                                IsBackgroundSyncing = true,
                                IsBackgroundSyncPaused = false,
                                BackgroundSyncProgress = Current.BackgroundSyncProgress > 0 ? Current.BackgroundSyncProgress : 5,
                                BackgroundSyncStatusText = bgText,
                                SyncDetailText = null
                            };
                        }
                        else
                        {
                            Current = Current with
                            {
                                OfflineExpectedCount = pre.ExpectedCount,
                                SyncDetailText = null
                            };
                        }
                    }
                    else
                    {
                        string detail = pre.Messages > 0
                            ? (Current.IsInitialPostPairSync
                                ? $"Loading your chats ({pre.Messages} messages)..."
                                : $"Syncing {pre.Messages} message(s)...")
                            : pre.ExpectedCount > 0
                                ? $"Syncing {pre.ExpectedCount} updates..."
                                : (Current.IsInitialPostPairSync ? "Organising messages..." : "Finalizing sync...");
                        double pct = hasDownload
                            ? Math.Max(Current.SyncProgress, Current.IsInitialPostPairSync ? 15 : 5)
                            : Math.Max(Current.SyncProgress, 90);
                        Current = Current with
                        {
                            State = OnboardingState.Syncing,
                            OfflineExpectedCount = pre.ExpectedCount,
                            StatusText = detail,
                            SyncProgress = pct,
                            IsSyncProgressDeterminate = true
                        };
                    }
                }
                break;

            case MessageReceivedEvent:
                if (Current.IsPaired && Current.OfflineExpectedCount > 0)
                {
                    if (Current.State == OnboardingState.ReadyForChats)
                    {
                        _offlineProcessedCount++;
                        int newMsgCount = Current.SyncedMessageCount + 1;
                        if (!_recentHistoryPending && Current.IsBackgroundSyncing)
                        {
                            double ratio = Math.Clamp((double)_offlineProcessedCount / Current.OfflineExpectedCount, 0.0, 1.0);
                            double bgPct = Math.Clamp(Math.Round(10 + ratio * 85), Current.BackgroundSyncProgress, 95);
                            Current = Current with
                            {
                                SyncedMessageCount = newMsgCount,
                                BackgroundSyncProgress = bgPct,
                                BackgroundSyncStatusText = $"Syncing messages · {(int)Math.Round(bgPct)}%"
                            };
                        }
                        else
                        {
                            Current = Current with { SyncedMessageCount = newMsgCount };
                        }
                    }
                    else if (Current.State == OnboardingState.Syncing)
                    {
                        _offlineProcessedCount++;
                        double ratio = Math.Clamp((double)_offlineProcessedCount / Current.OfflineExpectedCount, 0.0, 1.0);
                        double pct = Math.Clamp(Math.Round(10 + ratio * 80), Current.SyncProgress, 92);
                        int intPct = (int)Math.Round(pct);
                        string label = Current.IsInitialPostPairSync
                            ? $"Loading your chats [{intPct}%]"
                            : $"Downloading messages: {intPct}%";
                        Current = Current with
                        {
                            SyncedMessageCount = Current.SyncedMessageCount + 1,
                            SyncProgress = pct,
                            IsSyncProgressDeterminate = true,
                            StatusText = label
                        };
                    }
                }
                break;

            case HistorySyncNotificationReceivedEvent notif:
                if (Current.IsPaired)
                {
                    if (notif.Progress is uint np && np > 0)
                    {
                        _latestHistoryProgress = Math.Max(_latestHistoryProgress ?? 0, Math.Min(np, 100u));
                    }

                    if (notif.SyncType == global::Whatsapp.HistorySync.Types.HistorySyncType.InitialBootstrap
                        && Current.State is OnboardingState.Connecting or OnboardingState.Syncing or OnboardingState.PairingFinishing)
                    {
                        string detail = notif.IsInline
                            ? "Applying your recent chats..."
                            : (notif.FileLength >= 1024 * 1024
                                ? $"Downloading your chats ({notif.FileLength / (1024.0 * 1024.0):0.0} MB)..."
                                : "Downloading your chats...");
                        double pct = _latestHistoryProgress is uint hp
                            ? Math.Clamp(15 + hp * 0.8, Current.SyncProgress, 95)
                            : Math.Max(Current.SyncProgress, 20);
                        Current = Current with
                        {
                            State = OnboardingState.Syncing,
                            SyncProgress = pct,
                            IsSyncProgressDeterminate = true,
                            StatusText = Current.IsInitialPostPairSync && _latestHistoryProgress is uint pInt && pInt > 0
                                ? $"Loading your chats [{(int)Math.Round(pct)}%]"
                                : "Loading your chats...",
                            SyncDetailText = detail
                        };
                    }
                    else if (notif.SyncType is global::Whatsapp.HistorySync.Types.HistorySyncType.Recent
                             or global::Whatsapp.HistorySync.Types.HistorySyncType.Full)
                    {
                        double bgPct = Math.Clamp(
                            Math.Max(Current.BackgroundSyncProgress, _latestHistoryProgress ?? 0),
                            0,
                            100);
                        bool done = bgPct >= 100;
                        _recentHistoryPending = !done;
                        if (Current.State is OnboardingState.ReadyForChats
                            or OnboardingState.Connecting
                            or OnboardingState.Syncing
                            or OnboardingState.PairingFinishing)
                        {
                            int pct = (int)Math.Round(bgPct);
                            Current = Current with
                            {
                                IsBackgroundSyncing = !done,
                                IsBackgroundSyncPaused = false,
                                BackgroundSyncProgress = bgPct,
                                BackgroundSyncStatusText = done
                                    ? null
                                    : (pct > 0 ? $"Syncing older messages · {pct}%" : "Syncing older messages...")
                            };
                        }
                    }
                }
                break;

            case HistorySyncReceivedEvent hs:
                if (Current.IsPaired)
                {
                    bool isCriticalBootstrap = hs.Batch.SyncType
                        == global::Whatsapp.HistorySync.Types.HistorySyncType.InitialBootstrap;
                    bool isBulkChatChunk = hs.Batch.SyncType
                        is global::Whatsapp.HistorySync.Types.HistorySyncType.Recent
                        or global::Whatsapp.HistorySync.Types.HistorySyncType.Full;
                    if (isCriticalBootstrap || (isBulkChatChunk && hs.Batch.Conversations.Count > 0))
                    {
                        _initialBootstrapArrived = true;
                    }

                    if (isBulkChatChunk && hs.Batch.ChunkOrder is uint co && co > 0 && hs.Batch.Progress is uint prog && prog > 0)
                    {
                        _knownTotalChunks = prog >= 100
                            ? (int)co
                            : Math.Max(_knownTotalChunks, (int)Math.Ceiling(co / (prog / 100.0)));
                    }

                    uint? effectiveProgress = hs.Batch.Progress;
                    if (effectiveProgress is null && isBulkChatChunk && hs.Batch.ChunkOrder is uint order && _knownTotalChunks > 0)
                    {
                        effectiveProgress = (uint)Math.Clamp((int)Math.Floor((double)order / _knownTotalChunks * 100.0), 0, 100);
                    }

                    if (effectiveProgress is uint p)
                    {
                        _latestHistoryProgress = Math.Max(_latestHistoryProgress ?? 0, Math.Min(p, 100u));
                    }

                    int addedMsgs = hs.Batch.Conversations.Sum(c => c.Messages.Count);
                    int newMsgCount = Math.Max(Current.SyncedMessageCount, Current.SyncedMessageCount + addedMsgs);

                    if (Current.State == OnboardingState.ReadyForChats)
                    {
                        if (isBulkChatChunk && _latestHistoryProgress is uint hp)
                        {
                            double bgPct = Math.Clamp(Math.Max(Current.BackgroundSyncProgress, hp), 0, 100);
                            bool done = bgPct >= 100;
                            _recentHistoryPending = !done;
                            Current = Current with
                            {
                                SyncedMessageCount = newMsgCount,
                                IsBackgroundSyncing = !done,
                                IsBackgroundSyncPaused = false,
                                BackgroundSyncProgress = bgPct,
                                BackgroundSyncStatusText = done
                                    ? null
                                    : $"Syncing older messages · {(int)Math.Round(bgPct)}%"
                            };
                        }
                        else if (addedMsgs > 0)
                        {
                            Current = Current with { SyncedMessageCount = newMsgCount };
                        }
                    }
                    else if (Current.State is OnboardingState.Connecting or OnboardingState.Syncing or OnboardingState.PairingFinishing)
                    {
                        if (Current.IsInitialPostPairSync && _offlineCompletedSeen && _initialBootstrapArrived)
                        {
                            double bgPct = isBulkChatChunk && _latestHistoryProgress is uint hp ? hp : 0;
                            bool done = isBulkChatChunk && bgPct >= 100;
                            _recentHistoryPending = !done;
                            Current = Current with
                            {
                                State = OnboardingState.ReadyForChats,
                                SyncedMessageCount = newMsgCount,
                                SyncProgress = 100,
                                IsSyncProgressDeterminate = true,
                                IsInitialPostPairSync = false,
                                StatusText = "All caught up",
                                ErrorDetail = null,
                                IsBackgroundSyncing = !done,
                                IsBackgroundSyncPaused = false,
                                BackgroundSyncProgress = bgPct,
                                BackgroundSyncStatusText = done
                                    ? null
                                    : (bgPct > 0 ? $"Syncing older messages · {(int)Math.Round(bgPct)}%" : "Syncing older messages...")
                            };
                        }
                        else
                        {
                            double pct = _latestHistoryProgress is uint hp
                                ? Math.Clamp(10 + hp * 0.85, Current.SyncProgress, 95)
                                : Math.Min(Current.SyncProgress + 12, 90);
                            int intPct = (int)Math.Round(pct);
                            string label = Current.IsInitialPostPairSync
                                ? $"Loading your chats [{intPct}%]"
                                : $"Downloading messages: {intPct}%";
                            Current = Current with
                            {
                                State = OnboardingState.Syncing,
                                SyncedMessageCount = newMsgCount,
                                SyncProgress = pct,
                                IsSyncProgressDeterminate = true,
                                StatusText = label
                            };
                        }
                    }
                }
                break;

            case AppStateUpdatedEvent:
                if (Current.IsPaired && Current.State == OnboardingState.Syncing)
                {
                    double pct = Math.Clamp(Current.SyncProgress + 15, 25, 88);
                    Current = Current with
                    {
                        SyncProgress = pct,
                        IsSyncProgressDeterminate = true,
                        StatusText = Current.IsInitialPostPairSync
                            ? $"Loading your chats [{(int)Math.Round(pct)}%]"
                            : "Organising messages...",
                        SyncDetailText = Current.IsInitialPostPairSync && string.IsNullOrWhiteSpace(Current.SyncDetailText)
                            ? "Syncing contacts & settings..."
                            : Current.SyncDetailText
                    };
                }
                break;

            case OfflineSyncCompletedEvent off:
                if (Current.IsPaired)
                {
                    _offlineCompletedSeen = true;
                    bool shouldHoldForInitialBootstrap = Current.IsInitialPostPairSync
                        && !_initialBootstrapArrived
                        && off.ProcessedCount == 0
                        && Current.SyncedChatCount == 0
                        && Current.SyncedMessageCount == 0;

                    if (shouldHoldForInitialBootstrap)
                    {
                        Current = Current with
                        {
                            State = OnboardingState.Syncing,
                            SyncProgress = Math.Max(Current.SyncProgress, 12),
                            IsSyncProgressDeterminate = true,
                            StatusText = "Loading your chats..."
                        };
                    }
                    else
                    {
                        bool preserveRestoredBg = Current.IsBackgroundSyncing && _recentHistoryPending;
                        bool keepBgSync = preserveRestoredBg
                            || (Current.IsInitialPostPairSync && (_latestHistoryProgress ?? 0) < 100 && _initialBootstrapArrived);
                        if (keepBgSync)
                        {
                            _recentHistoryPending = true;
                        }
                        double bgProgress = preserveRestoredBg
                            ? Current.BackgroundSyncProgress
                            : (keepBgSync ? (_latestHistoryProgress ?? 5) : 100);
                        string? bgStatus = preserveRestoredBg
                            ? Current.BackgroundSyncStatusText
                            : (keepBgSync ? $"Syncing older messages · {(int)bgProgress}%" : null);
                        string? nextDetail = !string.IsNullOrWhiteSpace(Current.SyncDetailText)
                            && (Current.SyncDetailText.Contains("reconnect", StringComparison.OrdinalIgnoreCase)
                                || Current.SyncDetailText.Contains("offline", StringComparison.OrdinalIgnoreCase)
                                || Current.SyncDetailText.Contains("Waiting for internet", StringComparison.OrdinalIgnoreCase))
                            ? null
                            : Current.SyncDetailText;
                        Current = Current with
                        {
                            State = OnboardingState.ReadyForChats,
                            OfflineExpectedCount = 0,
                            SyncProgress = 100,
                            IsSyncProgressDeterminate = true,
                            IsInitialPostPairSync = false,
                            StatusText = "All caught up",
                            SyncDetailText = nextDetail,
                            ErrorDetail = null,
                            IsBackgroundSyncing = keepBgSync,
                            IsBackgroundSyncPaused = preserveRestoredBg && Current.IsBackgroundSyncPaused,
                            BackgroundSyncProgress = bgProgress,
                            BackgroundSyncStatusText = bgStatus
                        };
                    }
                }
                break;

            case ConnectFailureEvent cf:
                if (Current.State == OnboardingState.ReadyForChats && Current.IsPaired)
                {
                    Current = Current with
                    {
                        SyncDetailText = "Offline — waiting for internet...",
                        ErrorDetail = null
                    };
                }
                else
                {
                    Current = Current with
                    {
                        State = OnboardingState.NetworkError,
                        StatusText = "Couldn't connect to WhatsApp",
                        ErrorDetail = cf.Message ?? $"Connection refused (code {cf.ReasonCode})."
                    };
                }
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

            case DisconnectedEvent de when de.WillReconnect && Current.State is OnboardingState.PairingFinishing or OnboardingState.Connecting or OnboardingState.Syncing:
                Current = Current with
                {
                    StatusText = "Connection interrupted — reconnecting...",
                    SyncDetailText = "Waiting for internet..."
                };
                break;

            case DisconnectedEvent de when de.WillReconnect && Current.State == OnboardingState.NetworkError && Current.IsPaired:
                Current = Current with
                {
                    State = OnboardingState.Connecting,
                    StatusText = "Connection interrupted — reconnecting...",
                    SyncDetailText = Current.ErrorDetail ?? "Waiting for internet...",
                    ErrorDetail = null
                };
                break;

            case DisconnectedEvent de when de.WillReconnect && Current.State == OnboardingState.ReadyForChats:
                Current = Current with
                {
                    SyncDetailText = "Connection interrupted — reconnecting..."
                };
                break;

            case DisconnectedEvent de when !de.WillReconnect && Current.State == OnboardingState.ReadyForChats && Current.IsPaired:
                Current = Current with
                {
                    SyncDetailText = "Offline — waiting for internet..."
                };
                break;

            case DisconnectedEvent de when !de.WillReconnect && Current.State is not OnboardingState.Welcome and not OnboardingState.LoggedOutOrReset and not OnboardingState.NetworkError:
                Current = Current with
                {
                    State = OnboardingState.NetworkError,
                    StatusText = "Connection lost",
                    ErrorDetail = string.IsNullOrWhiteSpace(de.Reason)
                        ? "Check your internet connection and try again."
                        : de.Reason
                };
                break;

            case StreamReplacedEvent:
                Current = Current with
                {
                    State = OnboardingState.NetworkError,
                    StatusText = "WhatsApp is open elsewhere",
                    ErrorDetail = "Another session replaced this connection. Click Try again to reconnect here.",
                    SyncDetailText = null
                };
                break;

            case TemporaryBanEvent tb:
                Current = Current with
                {
                    State = OnboardingState.NetworkError,
                    StatusText = "Temporarily banned",
                    ErrorDetail = !string.IsNullOrWhiteSpace(tb.Message)
                        ? tb.Message
                        : tb.Expire is TimeSpan exp
                            ? $"Your account is temporarily banned. Try again in {Math.Max(1, (int)Math.Ceiling(exp.TotalMinutes))} minute(s)."
                            : "Your account is temporarily banned.",
                    SyncDetailText = null
                };
                break;

            case ClientOutdatedEvent ce:
                Current = Current with
                {
                    State = OnboardingState.NetworkError,
                    StatusText = "Update required",
                    ErrorDetail = !string.IsNullOrWhiteSpace(ce.Message)
                        ? ce.Message
                        : "This version of WhatsApp is outdated. Please update to continue.",
                    SyncDetailText = null
                };
                break;

            case LoggedOutEvent le:
                _inPhoneMode = false;
                _offlineProcessedCount = 0;
                _latestHistoryProgress = null;
                _knownTotalChunks = 0;
                _offlineCompletedSeen = false;
                _initialBootstrapArrived = false;
                _recentHistoryPending = false;
                Current = Current with
                {
                    State = OnboardingState.LoggedOutOrReset,
                    IsPaired = false,
                    QrData = null,
                    QrExpiresAtUtc = null,
                    PairCode = null,
                    PairCodeExpiresAtUtc = null,
                    IsPairCodeExpired = false,
                    IsPairCodeConfirming = false,
                    ActiveLinkCodeHint = null,
                    OfflineExpectedCount = 0,
                    SyncProgress = 0,
                    IsSyncProgressDeterminate = false,
                    IsInitialPostPairSync = false,
                    SyncDetailText = null,
                    IsBackgroundSyncing = false,
                    BackgroundSyncProgress = 0,
                    BackgroundSyncStatusText = null,
                    IsBackgroundSyncPaused = false,
                    StatusText = le.Header ?? "You were logged out from your phone",
                    ErrorDetail = le.Subtext ?? "Link this computer again to continue using WhatsApp."
                };
                break;
        }
        return Current;
    }
}
