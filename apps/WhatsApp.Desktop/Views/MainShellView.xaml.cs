using System.Collections.ObjectModel;
using System.ComponentModel;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using WhatsApp.Desktop.Services;
using WhatsApp.Protocol.Abstractions;
using WhatsApp.Protocol.HistorySync;
using Windows.UI;
using Windows.UI.Text;

namespace WhatsApp.Desktop.Views;

public sealed class ChatListRowItem : INotifyPropertyChanged
{
    // Exact 10 WDS surface + content pairs matching useWAWebDefaultProfileColors order:
    // 0:pink, 1:skyBlue, 2:yellow, 3:purple, 4:teal, 5:orange, 6:cobalt, 7:brown, 8:red, 9:green.
    private static readonly SolidColorBrush[] DarkSurfacePalette =
    [
        new(Color.FromArgb(0xFF, 0x36, 0x19, 0x2A)),
        new(Color.FromArgb(0xFF, 0x09, 0x2C, 0x3D)),
        new(Color.FromArgb(0xFF, 0x36, 0x2C, 0x1F)),
        new(Color.FromArgb(0xFF, 0x24, 0x24, 0x47)),
        new(Color.FromArgb(0xFF, 0x09, 0x2D, 0x2F)),
        new(Color.FromArgb(0xFF, 0x35, 0x22, 0x1E)),
        new(Color.FromArgb(0xFF, 0x09, 0x26, 0x42)),
        new(Color.FromArgb(0xFF, 0x35, 0x27, 0x1E)),
        new(Color.FromArgb(0xFF, 0x32, 0x16, 0x22)),
        new(Color.FromArgb(0xFF, 0x10, 0x35, 0x29)),
    ];

    private static readonly SolidColorBrush[] DarkContentPalette =
    [
        new(Color.FromArgb(0xFF, 0xFF, 0x72, 0xA1)),
        new(Color.FromArgb(0xFF, 0x53, 0xBD, 0xEB)),
        new(Color.FromArgb(0xFF, 0xFF, 0xD2, 0x79)),
        new(Color.FromArgb(0xFF, 0xA7, 0x91, 0xFF)),
        new(Color.FromArgb(0xFF, 0x42, 0xC7, 0xB8)),
        new(Color.FromArgb(0xFF, 0xFC, 0x97, 0x75)),
        new(Color.FromArgb(0xFF, 0x53, 0xA6, 0xFD)),
        new(Color.FromArgb(0xFF, 0xDB, 0xA6, 0x85)),
        new(Color.FromArgb(0xFF, 0xFB, 0x50, 0x61)),
        new(Color.FromArgb(0xFF, 0x25, 0xD3, 0x66)),
    ];

    private static readonly SolidColorBrush[] LightSurfacePalette =
    [
        new(Color.FromArgb(0xFF, 0xFF, 0xDA, 0xE7)),
        new(Color.FromArgb(0xFF, 0xCA, 0xEC, 0xFA)),
        new(Color.FromArgb(0xFF, 0xFF, 0xF0, 0xD4)),
        new(Color.FromArgb(0xFF, 0xE8, 0xE0, 0xFF)),
        new(Color.FromArgb(0xFF, 0xCB, 0xF2, 0xEE)),
        new(Color.FromArgb(0xFF, 0xFE, 0xE2, 0xD8)),
        new(Color.FromArgb(0xFF, 0xD2, 0xE8, 0xFE)),
        new(Color.FromArgb(0xFF, 0xF4, 0xDE, 0xD1)),
        new(Color.FromArgb(0xFF, 0xFB, 0xD8, 0xDC)),
        new(Color.FromArgb(0xFF, 0xD9, 0xFD, 0xD3)),
    ];

    private static readonly SolidColorBrush[] LightContentPalette =
    [
        new(Color.FromArgb(0xFF, 0xD4, 0x2A, 0x66)),
        new(Color.FromArgb(0xFF, 0x02, 0x7E, 0xB5)),
        new(Color.FromArgb(0xFF, 0x9D, 0x6C, 0x2C)),
        new(Color.FromArgb(0xFF, 0x5E, 0x47, 0xDE)),
        new(Color.FromArgb(0xFF, 0x02, 0x83, 0x77)),
        new(Color.FromArgb(0xFF, 0xC4, 0x53, 0x2D)),
        new(Color.FromArgb(0xFF, 0x00, 0x63, 0xCB)),
        new(Color.FromArgb(0xFF, 0x85, 0x55, 0x38)),
        new(Color.FromArgb(0xFF, 0xB8, 0x05, 0x31)),
        new(Color.FromArgb(0xFF, 0x1B, 0x87, 0x55)),
    ];

    private static readonly SolidColorBrush DarkOutlineBrush = new(Color.FromArgb(0x1A, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush LightOutlineBrush = new(Color.FromArgb(0x1A, 0x00, 0x00, 0x00));
    private static readonly SolidColorBrush DarkGreyTickBrush = new(Color.FromArgb(0xFF, 0x86, 0x96, 0xA0));
    private static readonly SolidColorBrush LightGreyTickBrush = new(Color.FromArgb(0xFF, 0x66, 0x77, 0x81));
    private static readonly SolidColorBrush DarkReadTickBrush = new(Color.FromArgb(0xFF, 0x53, 0xBD, 0xEB));
    private static readonly SolidColorBrush LightReadTickBrush = new(Color.FromArgb(0xFF, 0x02, 0x7E, 0xB5));

    internal static SolidColorBrush GetContentPaletteBrush(int colorIndex, bool isDarkTheme)
    {
        SolidColorBrush[] palette = isDarkTheme ? DarkContentPalette : LightContentPalette;
        return palette[Math.Abs(colorIndex) % palette.Length];
    }

    internal static SolidColorBrush GetTickPaletteBrush(OutboundTickState state, bool isDarkTheme) =>
        state == OutboundTickState.DoubleBlue
            ? (isDarkTheme ? DarkReadTickBrush : LightReadTickBrush)
            : (isDarkTheme ? DarkGreyTickBrush : LightGreyTickBrush);

    private string? _loadedProfilePicPath;
    private ImageSource? _profileImageSource;
    private string? _typingStatus;

    private static readonly SolidColorBrush TransparentBrush = new(Color.FromArgb(0x00, 0x00, 0x00, 0x00));

    private SolidColorBrush _fallbackAvatarBrush;
    private readonly bool _isGroup;
    private bool _hasInitials;

    public event PropertyChangedEventHandler? PropertyChanged;

    public ChatListRowItem(ChatRowPresentation presentation, string? cachedProfilePicPath = null, bool isDarkTheme = true)
    {
        _isGroup = presentation.IsGroup;
        _fallbackAvatarBrush = DarkSurfacePalette[0];
        AvatarForegroundBrush = DarkContentPalette[0];
        AvatarOutlineBrush = DarkOutlineBrush;
        MediaGlyph = string.Empty;
        SenderPrefix = string.Empty;
        DraftPrefix = string.Empty;
        ParentGroupName = string.Empty;
        TickBrush = DarkGreyTickBrush;
        Presentation = presentation;

        ApplyPresentation(presentation, isDarkTheme, notifyChanged: false);

        if (!string.IsNullOrEmpty(cachedProfilePicPath))
        {
            SetProfilePicturePath(cachedProfilePicPath);
        }
    }

    public void UpdatePresentation(ChatRowPresentation presentation, bool isDarkTheme)
    {
        ApplyPresentation(presentation, isDarkTheme, notifyChanged: true);
    }

    private void ApplyPresentation(ChatRowPresentation presentation, bool isDarkTheme, bool notifyChanged)
    {
        Presentation = presentation;
        int paletteIdx = Math.Abs(presentation.AvatarColorIndex) % DarkSurfacePalette.Length;
        _fallbackAvatarBrush = isDarkTheme ? DarkSurfacePalette[paletteIdx] : LightSurfacePalette[paletteIdx];
        AvatarForegroundBrush = isDarkTheme ? DarkContentPalette[paletteIdx] : LightContentPalette[paletteIdx];
        AvatarOutlineBrush = isDarkTheme ? DarkOutlineBrush : LightOutlineBrush;

        _hasInitials = !_isGroup && !string.IsNullOrEmpty(presentation.Initials);

        bool hasUnread = presentation.UnreadCount > 0;
        NameFontWeight = hasUnread ? FontWeights.SemiBold : FontWeights.Normal;

        bool accentTimestamp = hasUnread && !presentation.IsMuted;
        UnreadAccentTimestampVisibility = accentTimestamp ? Visibility.Visible : Visibility.Collapsed;
        NormalTimestampVisibility = accentTimestamp ? Visibility.Collapsed : Visibility.Visible;

        SingleTickVisibility = presentation.TickState == OutboundTickState.SingleGrey ? Visibility.Visible : Visibility.Collapsed;
        DoubleTickVisibility = presentation.TickState is OutboundTickState.DoubleGrey or OutboundTickState.DoubleBlue
            ? Visibility.Visible
            : Visibility.Collapsed;
        TickBrush = presentation.TickState == OutboundTickState.DoubleBlue
            ? (isDarkTheme ? DarkReadTickBrush : LightReadTickBrush)
            : (isDarkTheme ? DarkGreyTickBrush : LightGreyTickBrush);

        MediaGlyph = presentation.MediaKind switch
        {
            PreviewMediaKind.Photo => "\uE91B",
            PreviewMediaKind.Video => "\uE714",
            PreviewMediaKind.Audio => "\uE8D6",
            PreviewMediaKind.VoiceNote => "\uE720",
            PreviewMediaKind.Document => "\uE8A5",
            PreviewMediaKind.Sticker => "\uF4AA",
            PreviewMediaKind.Revoked => "\uF140",
            PreviewMediaKind.VoiceCall => "\uE717",
            PreviewMediaKind.VideoCall => "\uE714",
            _ => string.Empty
        };
        MediaIconVisibility = presentation.MediaKind != PreviewMediaKind.None ? Visibility.Visible : Visibility.Collapsed;
        PreviewFontStyle = presentation.MediaKind == PreviewMediaKind.Revoked ? FontStyle.Italic : FontStyle.Normal;

        SenderPrefix = presentation.SenderPrefix ?? string.Empty;
        SenderPrefixVisibility = !string.IsNullOrEmpty(presentation.SenderPrefix) ? Visibility.Visible : Visibility.Collapsed;

        DraftVisibility = !string.IsNullOrEmpty(presentation.DraftPrefix) ? Visibility.Visible : Visibility.Collapsed;
        DraftPrefix = presentation.DraftPrefix ?? string.Empty;

        MuteVisibility = presentation.IsMuted ? Visibility.Visible : Visibility.Collapsed;
        PinVisibility = presentation.Pinned ? Visibility.Visible : Visibility.Collapsed;

        UnmutedUnreadVisibility = hasUnread && !presentation.IsMuted ? Visibility.Visible : Visibility.Collapsed;
        MutedUnreadVisibility = hasUnread && presentation.IsMuted ? Visibility.Visible : Visibility.Collapsed;
        UnreadMentionVisibility = presentation.IsGroup && hasUnread && presentation.UnreadMentionCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        UnreadBadgeValue = checked((int)Math.Min(presentation.UnreadCount, 999u));

        ParentGroupName = presentation.ParentGroupName ?? string.Empty;
        ParentCommunityVisibility = !string.IsNullOrWhiteSpace(presentation.ParentGroupName)
            ? Visibility.Visible
            : Visibility.Collapsed;
        SubgroupBadgeVisibility = !string.IsNullOrWhiteSpace(presentation.ParentGroupJid) && !presentation.IsParentGroup
            ? Visibility.Visible
            : Visibility.Collapsed;

        if (notifyChanged)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
        }
    }

    public ChatRowPresentation Presentation { get; private set; }
    public string ChatJid => Presentation.ChatJid;
    public SolidColorBrush AvatarBrush => _profileImageSource is not null ? TransparentBrush : _fallbackAvatarBrush;
    public SolidColorBrush AvatarForegroundBrush { get; private set; }
    public SolidColorBrush AvatarOutlineBrush { get; private set; }
    public string Initials => Presentation.Initials;
    public Visibility InitialsVisibility => _profileImageSource is null && _hasInitials ? Visibility.Visible : Visibility.Collapsed;
    public Visibility PersonIconVisibility => _profileImageSource is null && !_isGroup && !_hasInitials ? Visibility.Visible : Visibility.Collapsed;
    public Visibility GroupIconVisibility => _profileImageSource is null && _isGroup ? Visibility.Visible : Visibility.Collapsed;
    public string DisplayName => Presentation.DisplayName;
    public FontWeight NameFontWeight { get; private set; }
    public string TimestampText => Presentation.TimestampText;
    public Visibility UnreadAccentTimestampVisibility { get; private set; }
    public Visibility NormalTimestampVisibility { get; private set; }
    public Visibility SingleTickVisibility { get; private set; }
    public Visibility DoubleTickVisibility { get; private set; }
    public SolidColorBrush TickBrush { get; private set; }
    public string MediaGlyph { get; private set; }
    public Visibility MediaIconVisibility { get; private set; }
    public FontStyle PreviewFontStyle { get; private set; }
    public string SenderPrefix { get; private set; }
    public Visibility SenderPrefixVisibility { get; private set; }
    public string DraftPrefix { get; private set; }
    public Visibility DraftVisibility { get; private set; }
    public string PreviewText => Presentation.PreviewText;
    public Visibility MuteVisibility { get; private set; }
    public Visibility PinVisibility { get; private set; }
    public Visibility UnmutedUnreadVisibility { get; private set; }
    public Visibility MutedUnreadVisibility { get; private set; }
    public Visibility UnreadMentionVisibility { get; private set; }
    public int UnreadBadgeValue { get; private set; }
    public string ParentGroupName { get; private set; }
    public Visibility ParentCommunityVisibility { get; private set; }
    public Visibility SubgroupBadgeVisibility { get; private set; }
    public ImageSource? ProfileImageSource => _profileImageSource;
    public Visibility ProfileImageVisibility => _profileImageSource is not null ? Visibility.Visible : Visibility.Collapsed;
    public string TypingText => _typingStatus ?? string.Empty;
    public Visibility TypingVisibility => !string.IsNullOrEmpty(_typingStatus) ? Visibility.Visible : Visibility.Collapsed;
    public Visibility NormalPreviewVisibility => string.IsNullOrEmpty(_typingStatus) ? Visibility.Visible : Visibility.Collapsed;

    public void SetTypingStatus(string? typingStatus)
    {
        if (string.Equals(_typingStatus, typingStatus, StringComparison.Ordinal))
        {
            return;
        }

        _typingStatus = typingStatus;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TypingText)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TypingVisibility)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(NormalPreviewVisibility)));
    }

    public void SetProfilePicturePath(string? filePath, bool forceReload = false)
    {
        if (string.IsNullOrEmpty(filePath))
        {
            if (_loadedProfilePicPath is null && _profileImageSource is null)
            {
                return;
            }

            _loadedProfilePicPath = null;
            _profileImageSource = null;
        }
        else
        {
            if (!forceReload && string.Equals(_loadedProfilePicPath, filePath, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _loadedProfilePicPath = filePath;
            _profileImageSource = new BitmapImage(new Uri(filePath))
            {
                DecodePixelWidth = 104,
                CreateOptions = forceReload ? BitmapCreateOptions.IgnoreImageCache : BitmapCreateOptions.None
            };
        }

        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ProfileImageSource)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ProfileImageVisibility)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AvatarBrush)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(InitialsVisibility)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PersonIconVisibility)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(GroupIconVisibility)));
    }
}

public sealed class StarredMessageRowItem
{
    public StarredMessageRowItem(string chatJid, string chatTitle, string timestampText, string previewText)
    {
        ChatJid = chatJid;
        ChatTitle = chatTitle;
        TimestampText = timestampText;
        PreviewText = previewText;
    }

    public string ChatJid { get; }
    public string ChatTitle { get; }
    public string TimestampText { get; }
    public string PreviewText { get; }
}

public sealed class ContactPickerItem
{
    public ContactPickerItem(ContactRecord contact)
    {
        Contact = contact;
        DisplayName = ChatListCoordinator.FormatDisplayName(
            contact.Jid,
            !string.IsNullOrWhiteSpace(contact.Name) ? contact.Name : contact.Pushname);
        string rawSubtitle = !string.IsNullOrWhiteSpace(contact.PhoneNumber)
            ? contact.PhoneNumber!
            : contact.Jid;
        Subtitle = string.Equals(rawSubtitle, DisplayName, StringComparison.Ordinal)
            ? string.Empty
            : rawSubtitle;
    }

    public ContactRecord Contact { get; }
    public string DisplayName { get; }
    public string Subtitle { get; }
    public Visibility SubtitleVisibility => string.IsNullOrEmpty(Subtitle) ? Visibility.Collapsed : Visibility.Visible;

    public override string ToString() => DisplayName;
}

public sealed partial class MainShellView : UserControl
{
    private const int SearchDebounceMs = 180;
    private const double DefaultSidebarWidth = 380;
    private const double MinSidebarWidth = 265;
    private const double MinStageWidth = 600;
    private const double NarrowBreakpointPx = 700;
    private double _preferredSidebarWidth = LoadPreferredSidebarWidth();

    private readonly ObservableCollection<ChatListRowItem> _rows = new();
    private readonly ObservableCollection<StarredMessageRowItem> _starredRows = new();
    private OnboardingSessionController? _session;
    private IReadOnlyList<ChatSummary> _allChats = Array.Empty<ChatSummary>();
    private IReadOnlyList<LabelRecord> _labels = Array.Empty<LabelRecord>();
    private IReadOnlyDictionary<string, IReadOnlySet<string>> _labelChatJids = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal);
    private ChatListFilter _activeFilter = ChatListFilter.All;
    private string? _activeLabelId;
    private bool _isStarredView;
    private bool _isMultiSelectMode;
    private string _searchQuery = string.Empty;
    private string _ftsMatchedQuery = string.Empty;
    private IReadOnlySet<string>? _searchMatchedChatJids;
    private string? _selectedChatJid;
    private string? _lastStageChatJid;
    private ChatListRowItem? _contextMenuTargetRow;
    private bool _suppressSelectionChanged;
    private bool _suppressFilterBarSelection;
    private bool _isResizingSidebar;
    private double _resizeStartX;
    private double _resizeStartWidth;
    private bool? _lastIsNarrow;
    private bool? _lastNarrowConversationOpen;
    private readonly Dictionary<string, (string Text, DateTimeOffset ExpiresAt)> _typingStates = new(StringComparer.Ordinal);
    private DispatcherTimer? _typingExpiryTimer;

    private CancellationTokenSource? _refreshCts;
    private CancellationTokenSource? _throttleCts;
    private CancellationTokenSource? _searchDebounceCts;
    private long _pendingBurstStartTickMs;
    private bool _isReadyForChats;
    private bool _isBackgroundSyncing;
    private int _syncedChatCount;
    private int _syncedMessageCount;

    public MainShellView()
    {
        InitializeComponent();
        ChatsListView.ItemsSource = _rows;
        StarredMessagesListView.ItemsSource = _starredRows;
        ShellNavigationView.SelectedItem = ChatsNavItem;
        UpdateFilterButtonStates();
        UpdateHeaderVisibility();
        ActualThemeChanged += (_, _) =>
        {
            if (_isReadyForChats && _allChats.Count > 0)
            {
                _rows.Clear();
                ApplyFilterAndUpdateRows();
            }
        };
        Unloaded += OnUnloaded;
    }

    public void Bind(OnboardingSessionController session)
    {
        if (ReferenceEquals(_session, session))
        {
            return;
        }

        if (_session is not null)
        {
            _session.ChatsUpdated -= OnSessionChatsUpdated;
            _session.ProfilePictureUpdated -= OnSessionProfilePictureUpdated;
            _session.ChatStateUpdated -= OnSessionChatStateUpdated;
        }

        _session = session;
        _session.ChatsUpdated += OnSessionChatsUpdated;
        _session.ProfilePictureUpdated += OnSessionProfilePictureUpdated;
        _session.ChatStateUpdated += OnSessionChatStateUpdated;
    }

    public void ApplySnapshot(OnboardingSnapshot snapshot)
    {
        ToolTipService.SetToolTip(
            SignOutNavItem,
            string.IsNullOrWhiteSpace(snapshot.AccountName)
                ? "Log out"
                : $"{snapshot.AccountName} — Log out");
        _syncedChatCount = snapshot.SyncedChatCount;
        _syncedMessageCount = snapshot.SyncedMessageCount;

        bool wasBackgroundSyncing = _isBackgroundSyncing;
        _isBackgroundSyncing = snapshot.IsBackgroundSyncing;

        bool nowReady = snapshot.State == OnboardingState.ReadyForChats;
        if (!nowReady)
        {
            _isReadyForChats = false;
            ResetSidebarState();
        }
        else if (!_isReadyForChats || (_allChats.Count == 0 && snapshot.SyncedChatCount > 0))
        {
            _isReadyForChats = true;
            RequestRefreshChats(immediate: true);
        }
        else if (wasBackgroundSyncing && !_isBackgroundSyncing)
        {
            RequestRefreshChats(immediate: true);
        }

        UpdateEmptyStateText();

        bool hasReconnectDetail = !string.IsNullOrWhiteSpace(snapshot.SyncDetailText)
            && snapshot.SyncDetailText.Contains("reconnect", StringComparison.OrdinalIgnoreCase);
        bool hasOfflineDetail = !string.IsNullOrWhiteSpace(snapshot.SyncDetailText)
            && snapshot.SyncDetailText.Contains("offline", StringComparison.OrdinalIgnoreCase);

        if (snapshot.IsBackgroundSyncing || hasReconnectDetail || hasOfflineDetail)
        {
            BackgroundSyncBanner.Visibility = Visibility.Visible;
            if (hasReconnectDetail || hasOfflineDetail)
            {
                BackgroundSyncStatusText.Text = snapshot.SyncDetailText!;
                BackgroundSyncProgressBar.Visibility = hasReconnectDetail ? Visibility.Visible : Visibility.Collapsed;
                BackgroundSyncProgressBar.IsIndeterminate = hasReconnectDetail;
            }
            else if (snapshot.IsBackgroundSyncPaused)
            {
                BackgroundSyncStatusText.Text = snapshot.BackgroundSyncStatusText
                    ?? "Syncing paused · Open WhatsApp on your phone to continue";
                BackgroundSyncProgressBar.IsIndeterminate = false;
                if (snapshot.BackgroundSyncProgress > 0)
                {
                    BackgroundSyncProgressBar.Visibility = Visibility.Visible;
                    BackgroundSyncProgressBar.Value = Math.Clamp(snapshot.BackgroundSyncProgress, 0, 100);
                }
                else
                {
                    BackgroundSyncProgressBar.Visibility = Visibility.Collapsed;
                }
            }
            else
            {
                BackgroundSyncStatusText.Text = snapshot.BackgroundSyncStatusText ?? "Syncing older messages...";
                BackgroundSyncProgressBar.Visibility = Visibility.Visible;
                BackgroundSyncProgressBar.IsIndeterminate = snapshot.BackgroundSyncProgress <= 0;
                BackgroundSyncProgressBar.Value = Math.Clamp(snapshot.BackgroundSyncProgress, 0, 100);
            }
        }
        else
        {
            BackgroundSyncBanner.Visibility = Visibility.Collapsed;
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_session is not null)
        {
            _session.ChatsUpdated -= OnSessionChatsUpdated;
            _session.ProfilePictureUpdated -= OnSessionProfilePictureUpdated;
            _session.ChatStateUpdated -= OnSessionChatStateUpdated;
            _session = null;
        }

        _typingExpiryTimer?.Stop();
        _typingStates.Clear();

        _refreshCts?.Cancel();
        _refreshCts?.Dispose();
        _refreshCts = null;

        _throttleCts?.Cancel();
        _throttleCts?.Dispose();
        _throttleCts = null;

        _searchDebounceCts?.Cancel();
        _searchDebounceCts?.Dispose();
        _searchDebounceCts = null;
    }

    private void OnSessionChatsUpdated(object? sender, EventArgs e)
    {
        _ = DispatcherQueue.TryEnqueue(() => RequestRefreshChats(immediate: false));
    }

    private void OnSessionChatStateUpdated(object? sender, ChatStateEvent evt)
    {
        if (string.IsNullOrEmpty(evt.ChatJid))
        {
            return;
        }

        if (string.Equals(evt.Activity, "idle", StringComparison.Ordinal)
            || string.Equals(evt.Activity, "paused", StringComparison.Ordinal))
        {
            _typingStates.Remove(evt.ChatJid);
            ChatListRowItem? pausedRow = _rows.FirstOrDefault(r => string.Equals(r.ChatJid, evt.ChatJid, StringComparison.Ordinal));
            pausedRow?.SetTypingStatus(null);
            return;
        }

        string verb = string.Equals(evt.Activity, "recording_audio", StringComparison.Ordinal)
            ? "recording audio..."
            : "typing...";

        string text = verb;
        if (evt.ChatJid.EndsWith("@g.us", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(evt.ParticipantJid))
        {
            ChatSummary? senderChat = _allChats.FirstOrDefault(c => string.Equals(c.ChatJid, evt.ParticipantJid, StringComparison.Ordinal));
            string senderName = senderChat is not null
                ? ChatListCoordinator.FormatDisplayName(senderChat.ChatJid, senderChat.Name)
                : ChatListCoordinator.FormatDisplayName(evt.ParticipantJid, null);
            text = $"{senderName} is {verb}";
        }

        _typingStates[evt.ChatJid] = (text, DateTimeOffset.UtcNow.AddSeconds(10));
        ChatListRowItem? row = _rows.FirstOrDefault(r => string.Equals(r.ChatJid, evt.ChatJid, StringComparison.Ordinal));
        row?.SetTypingStatus(text);

        EnsureTypingExpiryTimer();
    }

    private void EnsureTypingExpiryTimer()
    {
        if (_typingExpiryTimer is null)
        {
            _typingExpiryTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            _typingExpiryTimer.Tick += (_, _) =>
            {
                DateTimeOffset now = DateTimeOffset.UtcNow;
                List<string>? expired = null;
                foreach (KeyValuePair<string, (string Text, DateTimeOffset ExpiresAt)> kv in _typingStates)
                {
                    if (kv.Value.ExpiresAt <= now)
                    {
                        expired ??= [];
                        expired.Add(kv.Key);
                    }
                }

                if (expired is not null)
                {
                    foreach (string jid in expired)
                    {
                        _typingStates.Remove(jid);
                        ChatListRowItem? row = _rows.FirstOrDefault(r => string.Equals(r.ChatJid, jid, StringComparison.Ordinal));
                        row?.SetTypingStatus(null);
                    }
                }

                if (_typingStates.Count == 0)
                {
                    _typingExpiryTimer?.Stop();
                }
            };
        }

        if (!_typingExpiryTimer.IsEnabled)
        {
            _typingExpiryTimer.Start();
        }
    }

    private void OnSessionProfilePictureUpdated(object? sender, string chatJid)
    {
        if (_session is null)
        {
            return;
        }

        string? path = _session.TryGetCachedProfilePicturePath(chatJid);
        ChatListRowItem? row = _rows.FirstOrDefault(r => string.Equals(r.ChatJid, chatJid, StringComparison.Ordinal));
        row?.SetProfilePicturePath(path, forceReload: true);

        if (string.Equals(_selectedChatJid, chatJid, StringComparison.Ordinal) && row is not null)
        {
            SelectedChatAvatarBorder.Background = row.AvatarBrush;
            SelectedChatInitialsText.Visibility = row.InitialsVisibility;
            SelectedChatPersonIcon.Visibility = row.PersonIconVisibility;
            SelectedChatGroupIcon.Visibility = row.GroupIconVisibility;
            SelectedChatProfileBrush.ImageSource = row.ProfileImageSource;
            SelectedChatProfileEllipse.Visibility = row.ProfileImageVisibility;
        }
    }

    private void RequestRefreshChats(bool immediate)
    {
        if (_session is null || !_isReadyForChats)
        {
            return;
        }

        int delayMs = ChatListCoordinator.ComputeTrailingRefreshDelayMs(
            immediate,
            _isBackgroundSyncing,
            Environment.TickCount64,
            ref _pendingBurstStartTickMs);

        _throttleCts?.Cancel();
        _throttleCts?.Dispose();
        _throttleCts = null;

        if (delayMs <= 0)
        {
            _ = RefreshChatsAsync();
            return;
        }

        _throttleCts = new CancellationTokenSource();
        CancellationToken token = _throttleCts.Token;
        _ = ScheduleThrottledRefreshAsync(delayMs, token);
    }

    private async Task ScheduleThrottledRefreshAsync(int delayMs, CancellationToken token)
    {
        try
        {
            await Task.Delay(delayMs, token).ConfigureAwait(true);
            if (!token.IsCancellationRequested)
            {
                _pendingBurstStartTickMs = 0;
                await RefreshChatsAsync().ConfigureAwait(true);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task RefreshChatsAsync()
    {
        OnboardingSessionController? session = _session;
        if (session is null)
        {
            return;
        }

        _throttleCts?.Cancel();
        _throttleCts?.Dispose();
        _throttleCts = null;
        _pendingBurstStartTickMs = 0;

        _refreshCts?.Cancel();
        _refreshCts?.Dispose();
        var cts = new CancellationTokenSource();
        _refreshCts = cts;

        try
        {
            IReadOnlyList<ChatSummary> loaded = await session.GetSidebarChatsAsync(cts.Token).ConfigureAwait(true);
            (IReadOnlyList<LabelRecord> labels, IReadOnlyDictionary<string, IReadOnlySet<string>> labelMap) =
                await session.GetSidebarLabelFiltersAsync(cts.Token).ConfigureAwait(true);
            if (cts.IsCancellationRequested)
            {
                return;
            }

            _allChats = loaded;
            _labels = labels;
            _labelChatJids = labelMap;
            SyncDynamicLabelFilterItems();

            if (!string.IsNullOrWhiteSpace(_searchQuery))
            {
                IReadOnlySet<string> matched = await session.SearchSidebarChatJidsAsync(_searchQuery, cts.Token).ConfigureAwait(true);
                if (!cts.IsCancellationRequested)
                {
                    _ftsMatchedQuery = _searchQuery;
                    _searchMatchedChatJids = matched;
                }
            }

            ApplyFilterAndUpdateRows();
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void ApplyFilterAndUpdateRows()
    {
        ChatSidebarCounts counts = ChatListCoordinator.ComputeCounts(_allChats, _labelChatJids);
        UnreadFilterItem.Text = counts.UnreadChats > 0 ? $"Unread {counts.UnreadChats}" : "Unread";
        FavoritesFilterItem.Text = counts.UnreadFavoritesCount > 0 ? $"Favourites {counts.UnreadFavoritesCount}" : "Favourites";
        GroupsFilterItem.Text = counts.UnreadGroupsCount > 0 ? $"Groups {counts.UnreadGroupsCount}" : "Groups";
        SelectorBarItem? communitiesFilterItem = FilterSelectorBar.Items
            .FirstOrDefault(item => string.Equals(item.Tag as string, "Communities", StringComparison.Ordinal));
        if (communitiesFilterItem is not null)
        {
            communitiesFilterItem.Text = counts.UnreadCommunitiesCount > 0
                ? $"Communities {counts.UnreadCommunitiesCount}"
                : "Communities";
        }
        if (counts.UnreadByLabelId is not null)
        {
            foreach (LabelRecord label in _labels)
            {
                if (IsCommunityLabel(label))
                {
                    continue;
                }

                string expectedTag = $"Label:{label.LabelId}";
                SelectorBarItem? item = FilterSelectorBar.Items
                    .FirstOrDefault(i => string.Equals(i.Tag as string, expectedTag, StringComparison.Ordinal));
                if (item is not null)
                {
                    int unreadForLabel = counts.UnreadByLabelId.TryGetValue(label.LabelId, out int c) ? c : 0;
                    item.Text = unreadForLabel > 0 ? $"{label.Name} {unreadForLabel}" : label.Name;
                }
            }
        }
        RailUnreadBadge.Value = counts.UnreadChats;
        RailUnreadBadge.Visibility = counts.UnreadChats > 0 ? Visibility.Visible : Visibility.Collapsed;
        RailArchivedBadge.Value = counts.UnreadArchivedCount;
        RailArchivedBadge.Visibility = counts.UnreadArchivedCount > 0 ? Visibility.Visible : Visibility.Collapsed;

        IReadOnlySet<string>? ftsMatches = string.Equals(_ftsMatchedQuery, _searchQuery, StringComparison.Ordinal)
            ? _searchMatchedChatJids
            : null;

        IReadOnlySet<string>? labelMatches = _activeFilter == ChatListFilter.Label
            && !string.IsNullOrEmpty(_activeLabelId)
            && _labelChatJids.TryGetValue(_activeLabelId, out IReadOnlySet<string>? jidsForLabel)
            ? jidsForLabel
            : null;

        IReadOnlyList<ChatSummary> filtered = ChatListCoordinator.FilterAndSortChats(
            _allChats,
            _activeFilter,
            _searchQuery,
            ftsMatches,
            labelMatches);

        DateTimeOffset now = DateTimeOffset.Now;
        var nextPresentations = new List<ChatRowPresentation>(filtered.Count);
        foreach (ChatSummary chat in filtered)
        {
            nextPresentations.Add(ChatListCoordinator.ToRowPresentation(chat, now));
        }

        _suppressSelectionChanged = true;
        try
        {
            OnboardingSessionController? session = _session;
            bool isDarkTheme = ActualTheme != ElementTheme.Light;
            ChatListCoordinator.ReconcileRows(
                _rows,
                nextPresentations,
                static row => row.Presentation,
                presentation =>
                {
                    var item = new ChatListRowItem(
                        presentation,
                        session?.TryGetCachedProfilePicturePath(presentation.ChatJid),
                        isDarkTheme);
                    if (_typingStates.TryGetValue(presentation.ChatJid, out (string Text, DateTimeOffset ExpiresAt) typing)
                        && typing.ExpiresAt > DateTimeOffset.UtcNow)
                    {
                        item.SetTypingStatus(typing.Text);
                    }
                    return item;
                },
                updateRow: (row, presentation) => row.UpdatePresentation(presentation, isDarkTheme));

            if (_isMultiSelectMode)
            {
                UpdateMultiSelectState();
            }
            else if (_selectedChatJid is not null)
            {
                ChatListRowItem? selectedRow = _rows.FirstOrDefault(r => r.ChatJid == _selectedChatJid);
                if (!ReferenceEquals(ChatsListView.SelectedItem, selectedRow))
                {
                    ChatsListView.SelectedItem = selectedRow;
                    if (selectedRow is not null)
                    {
                        UpdateSelectedChatStage(selectedRow);
                    }
                }
            }
        }
        finally
        {
            _suppressSelectionChanged = false;
        }

        UpdateEmptyStateText();
    }

    private void UpdateEmptyStateText()
    {
        if (_isStarredView)
        {
            EmptyChatsState.Visibility = _starredRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (_starredRows.Count == 0)
            {
                ChatsReadyText.Text = "No starred messages";
                EmptyChatsSubtitleText.Text = "Star messages in a chat to find them quickly here.";
            }
            return;
        }

        if (_rows.Count > 0)
        {
            EmptyChatsState.Visibility = Visibility.Collapsed;
            return;
        }

        EmptyChatsState.Visibility = Visibility.Visible;

        if (!string.IsNullOrWhiteSpace(_searchQuery))
        {
            ChatsReadyText.Text = "No matching chats";
            EmptyChatsSubtitleText.Text = $"No results found for \"{_searchQuery.Trim()}\".";
            return;
        }

        if (_allChats.Count == 0)
        {
            ChatsReadyText.Text = _syncedChatCount > 0
                ? (_syncedMessageCount > 0
                    ? $"{_syncedChatCount} chats · {_syncedMessageCount} messages ready"
                    : $"{_syncedChatCount} chats ready")
                : "All caught up";
            EmptyChatsSubtitleText.Text = _syncedChatCount > 0
                ? "Loading chat list..."
                : "No conversations yet.";
            return;
        }

        ChatsReadyText.Text = _activeFilter switch
        {
            ChatListFilter.Unread => "No unread chats",
            ChatListFilter.Favorites => "No favorite chats",
            ChatListFilter.Groups => "No group chats",
            ChatListFilter.Communities => "No community chats",
            ChatListFilter.Archived => "No archived chats",
            ChatListFilter.Label => "No chats in this list",
            _ => "No active chats"
        };
        EmptyChatsSubtitleText.Text = _activeFilter == ChatListFilter.All
            ? "Check Archived in the left rail or start a new chat."
            : "Switch filters or clear search to see more chats.";
    }

    private void ResetSidebarState()
    {
        _refreshCts?.Cancel();
        _throttleCts?.Cancel();
        _pendingBurstStartTickMs = 0;
        _searchDebounceCts?.Cancel();
        _typingExpiryTimer?.Stop();
        _typingStates.Clear();

        _allChats = Array.Empty<ChatSummary>();
        _labels = Array.Empty<LabelRecord>();
        _labelChatJids = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal);
        _activeFilter = ChatListFilter.All;
        _activeLabelId = null;
        _isStarredView = false;
        _isMultiSelectMode = false;
        ConversationPane.ClearChat();
        _starredRows.Clear();
        ChatsListView.SelectionMode = ListViewSelectionMode.Single;
        SyncDynamicLabelFilterItems();
        _searchQuery = string.Empty;
        _ftsMatchedQuery = string.Empty;
        _searchMatchedChatJids = null;
        _selectedChatJid = null;

        _suppressSelectionChanged = true;
        try
        {
            _rows.Clear();
            ChatsListView.SelectedItem = null;
            if (ChatSearchBox.Text.Length > 0)
            {
                ChatSearchBox.Text = string.Empty;
            }
        }
        finally
        {
            _suppressSelectionChanged = false;
        }

        UnreadFilterItem.Text = "Unread";
        GroupsFilterItem.Text = "Groups";
        RailUnreadBadge.Value = 0;
        RailUnreadBadge.Visibility = Visibility.Collapsed;
        RailArchivedBadge.Value = 0;
        RailArchivedBadge.Visibility = Visibility.Collapsed;
        ShellNavigationView.SelectedItem = ChatsNavItem;
        UpdateHeaderVisibility();
        UpdateFilterButtonStates();
        UpdateSelectedChatStage(null);
    }

    private void UpdateHeaderVisibility()
    {
        bool isArchived = _activeFilter == ChatListFilter.Archived;
        ChatsHeaderBar.Visibility = !_isMultiSelectMode && !_isStarredView && !isArchived ? Visibility.Visible : Visibility.Collapsed;
        ArchivedHeaderBar.Visibility = !_isMultiSelectMode && !_isStarredView && isArchived ? Visibility.Visible : Visibility.Collapsed;
        StarredHeaderBar.Visibility = !_isMultiSelectMode && _isStarredView ? Visibility.Visible : Visibility.Collapsed;
        MultiSelectHeaderBar.Visibility = _isMultiSelectMode ? Visibility.Visible : Visibility.Collapsed;

        ChatSearchBox.Visibility = _isStarredView ? Visibility.Collapsed : Visibility.Visible;
        if (_isStarredView)
        {
            UnfocusedSearchClearButton.Visibility = Visibility.Collapsed;
        }
        else
        {
            UpdateUnfocusedSearchClearButton();
        }

        FilterPillsScrollViewer.Visibility = _isStarredView || _isMultiSelectMode || isArchived
            ? Visibility.Collapsed
            : Visibility.Visible;
        ChatsListView.Visibility = _isStarredView ? Visibility.Collapsed : Visibility.Visible;
        StarredMessagesListView.Visibility = _isStarredView ? Visibility.Visible : Visibility.Collapsed;
        MultiSelectActionBar.Visibility = _isMultiSelectMode ? Visibility.Visible : Visibility.Collapsed;
        if (_isMultiSelectMode)
        {
            BackgroundSyncBanner.Visibility = Visibility.Collapsed;
        }
    }

    private static bool IsCommunityLabel(LabelRecord label)
    {
        return string.Equals(label.LabelId, "4", StringComparison.Ordinal)
            || label.Type == 6
            || label.PredefinedId == 6
            || label.Name.Trim().Equals("Communities", StringComparison.OrdinalIgnoreCase);
    }

    private void SyncDynamicLabelFilterItems()
    {
        const int fixedCount = 4; // All, Unread, Favorites, Groups
        bool needsRebuild = FilterSelectorBar.Items.Count - fixedCount != _labels.Count;
        if (!needsRebuild)
        {
            for (int i = 0; i < _labels.Count; i++)
            {
                SelectorBarItem existing = FilterSelectorBar.Items[fixedCount + i];
                if (IsCommunityLabel(_labels[i]))
                {
                    if (!string.Equals(existing.Tag as string, "Communities", StringComparison.Ordinal))
                    {
                        needsRebuild = true;
                        break;
                    }
                    continue;
                }

                if (!string.Equals(existing.Tag as string, $"Label:{_labels[i].LabelId}", StringComparison.Ordinal)
                    || (!string.Equals(existing.Text, _labels[i].Name, StringComparison.Ordinal)
                        && !existing.Text.StartsWith($"{_labels[i].Name} ", StringComparison.Ordinal)))
                {
                    needsRebuild = true;
                    break;
                }
            }
        }

        if (!needsRebuild)
        {
            return;
        }

        _suppressFilterBarSelection = true;
        try
        {
            while (FilterSelectorBar.Items.Count > fixedCount)
            {
                FilterSelectorBar.Items.RemoveAt(FilterSelectorBar.Items.Count - 1);
            }

            foreach (LabelRecord label in _labels)
            {
                if (IsCommunityLabel(label))
                {
                    FilterSelectorBar.Items.Add(new SelectorBarItem
                    {
                        Tag = "Communities",
                        Text = "Communities"
                    });
                }
                else
                {
                    FilterSelectorBar.Items.Add(new SelectorBarItem
                    {
                        Tag = $"Label:{label.LabelId}",
                        Text = label.Name
                    });
                }
            }

            if (_activeFilter == ChatListFilter.Label
                && (string.IsNullOrEmpty(_activeLabelId) || !_labels.Any(l => !IsCommunityLabel(l) && string.Equals(l.LabelId, _activeLabelId, StringComparison.Ordinal))))
            {
                _activeFilter = ChatListFilter.All;
                _activeLabelId = null;
            }
            else if (_activeFilter == ChatListFilter.Communities && !_labels.Any(IsCommunityLabel))
            {
                _activeFilter = ChatListFilter.All;
                _activeLabelId = null;
            }
        }
        finally
        {
            _suppressFilterBarSelection = false;
        }

        UpdateFilterButtonStates();
    }

    private void UpdateFilterButtonStates()
    {
        _suppressFilterBarSelection = true;
        try
        {
            if (_activeFilter == ChatListFilter.Label && !string.IsNullOrEmpty(_activeLabelId))
            {
                string expectedTag = $"Label:{_activeLabelId}";
                SelectorBarItem? labelItem = FilterSelectorBar.Items
                    .FirstOrDefault(item => string.Equals(item.Tag as string, expectedTag, StringComparison.Ordinal));
                FilterSelectorBar.SelectedItem = labelItem ?? AllFilterItem;
                return;
            }

            FilterSelectorBar.SelectedItem = _activeFilter switch
            {
                ChatListFilter.Unread => UnreadFilterItem,
                ChatListFilter.Favorites => FavoritesFilterItem,
                ChatListFilter.Groups => GroupsFilterItem,
                ChatListFilter.Communities => FilterSelectorBar.Items
                    .FirstOrDefault(item => string.Equals(item.Tag as string, "Communities", StringComparison.Ordinal))
                    ?? AllFilterItem,
                _ => AllFilterItem
            };
        }
        finally
        {
            _suppressFilterBarSelection = false;
        }
    }

    private void UpdateSelectedChatStage(ChatListRowItem? row)
    {
        if (row is null)
        {
            _lastStageChatJid = null;
            ConversationPane.ClearChat();
            SelectedChatStagePanel.Visibility = Visibility.Collapsed;
            EmptyStagePanel.Visibility = Visibility.Visible;
            ApplyResponsiveLayout();
            return;
        }

        bool isDifferentStageChat = !string.Equals(_lastStageChatJid, row.ChatJid, StringComparison.Ordinal);
        _lastStageChatJid = row.ChatJid;

        EmptyStagePanel.Visibility = Visibility.Collapsed;
        SelectedChatStagePanel.Visibility = Visibility.Visible;
        ApplyResponsiveLayout();

        string? cachedPath = _session?.TryGetCachedProfilePicturePath(row.ChatJid);
        if (!string.IsNullOrEmpty(cachedPath))
        {
            row.SetProfilePicturePath(cachedPath);
        }
        else
        {
            _session?.RequestProfilePicture(row.ChatJid);
        }

        SelectedChatAvatarBorder.Background = row.AvatarBrush;
        SelectedChatAvatarOutline.Stroke = row.AvatarOutlineBrush;
        SelectedChatInitialsText.Text = row.Initials;
        SelectedChatInitialsText.Foreground = row.AvatarForegroundBrush;
        SelectedChatInitialsText.Visibility = row.InitialsVisibility;
        SelectedChatPersonIcon.Foreground = row.AvatarForegroundBrush;
        SelectedChatPersonIcon.Visibility = row.PersonIconVisibility;
        SelectedChatGroupIcon.Foreground = row.AvatarForegroundBrush;
        SelectedChatGroupIcon.Visibility = row.GroupIconVisibility;

        if (row.ProfileImageSource is { } pic)
        {
            SelectedChatProfileBrush.ImageSource = pic;
            SelectedChatProfileEllipse.Visibility = Visibility.Visible;
        }
        else
        {
            SelectedChatProfileBrush.ImageSource = null;
            SelectedChatProfileEllipse.Visibility = Visibility.Collapsed;
        }

        SelectedChatTitleText.Text = row.DisplayName;
        if (isDifferentStageChat)
        {
            SelectedChatSubtitleText.Text = row.Presentation.IsGroup ? "Group" : string.Empty;
        }
        string? draftText = _allChats.FirstOrDefault(c => string.Equals(c.ChatJid, row.ChatJid, StringComparison.Ordinal))?.DraftText;
        _ = ConversationPane.OpenChatAsync(_session, row.Presentation, draftText);
    }

    private void ConversationPane_HeaderSubtitleChanged(object? sender, string subtitle)
    {
        SelectedChatSubtitleText.Text = subtitle;
    }

    private void SearchInChatButton_Click(object sender, RoutedEventArgs e)
    {
        ConversationPane.ToggleSearchInChat();
    }

    private void FilterSelectorBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (_suppressFilterBarSelection || sender.SelectedItem is not { Tag: string tag })
        {
            return;
        }

        if (tag.StartsWith("Label:", StringComparison.Ordinal))
        {
            string nextLabelId = tag["Label:".Length..];
            if (_activeFilter == ChatListFilter.Label && string.Equals(_activeLabelId, nextLabelId, StringComparison.Ordinal))
            {
                return;
            }

            _activeFilter = ChatListFilter.Label;
            _activeLabelId = nextLabelId;
            ShellNavigationView.SelectedItem = ChatsNavItem;
            UpdateHeaderVisibility();
            ApplyFilterAndUpdateRows();
            return;
        }

        ChatListFilter next = tag switch
        {
            "Unread" => ChatListFilter.Unread,
            "Favorites" => ChatListFilter.Favorites,
            "Groups" => ChatListFilter.Groups,
            "Communities" => ChatListFilter.Communities,
            _ => ChatListFilter.All
        };

        if (_activeFilter == next && _activeLabelId is null)
        {
            return;
        }

        _activeFilter = next;
        _activeLabelId = null;
        ShellNavigationView.SelectedItem = ChatsNavItem;
        UpdateHeaderVisibility();
        ApplyFilterAndUpdateRows();
    }

    private void ArchivedEntryButton_Click(object sender, RoutedEventArgs e)
    {
        _isStarredView = false;
        if (_isMultiSelectMode)
        {
            ExitMultiSelectMode();
        }
        _activeFilter = ChatListFilter.Archived;
        _activeLabelId = null;
        ShellNavigationView.SelectedItem = ArchivedNavItem;
        UpdateHeaderVisibility();
        UpdateFilterButtonStates();
        ApplyFilterAndUpdateRows();
    }

    private void BackFromArchivedButton_Click(object sender, RoutedEventArgs e)
    {
        _activeFilter = ChatListFilter.All;
        _activeLabelId = null;
        ShellNavigationView.SelectedItem = ChatsNavItem;
        UpdateHeaderVisibility();
        UpdateFilterButtonStates();
        ApplyFilterAndUpdateRows();
    }

    private void ShellNavigationView_ItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        string? tag = args.InvokedItemContainer?.Tag as string;
        switch (tag)
        {
            case "Chats":
                _isStarredView = false;
                if (_isMultiSelectMode)
                {
                    ExitMultiSelectMode();
                }
                _activeFilter = ChatListFilter.All;
                _activeLabelId = null;
                SidebarInfoBar.IsOpen = false;
                UpdateHeaderVisibility();
                UpdateFilterButtonStates();
                ApplyFilterAndUpdateRows();
                break;
            case "Archived":
                _isStarredView = false;
                if (_isMultiSelectMode)
                {
                    ExitMultiSelectMode();
                }
                _activeFilter = ChatListFilter.Archived;
                _activeLabelId = null;
                SidebarInfoBar.IsOpen = false;
                UpdateHeaderVisibility();
                UpdateFilterButtonStates();
                ApplyFilterAndUpdateRows();
                break;
            case "Calls":
                SidebarInfoBar.Message = "Calls history view is coming soon.";
                SidebarInfoBar.IsOpen = true;
                break;
            case "Status":
                SidebarInfoBar.Message = "Status updates view is coming soon.";
                SidebarInfoBar.IsOpen = true;
                break;
            case "SignOut":
                _ = PerformSignOutAsync();
                break;
        }
    }

    private void NewChatButton_Click(object sender, RoutedEventArgs e)
    {
        _ = OpenNewChatDialogAsync();
    }

    private void NewGroupMenuItem_Click(object sender, RoutedEventArgs e)
    {
        _ = OpenNewGroupDialogAsync();
    }

    private void StarredMessagesMenuItem_Click(object sender, RoutedEventArgs e)
    {
        _ = OpenStarredMessagesViewAsync();
    }

    private void BackFromStarredButton_Click(object sender, RoutedEventArgs e)
    {
        _isStarredView = false;
        UpdateHeaderVisibility();
        UpdateEmptyStateText();
    }

    private void SelectChatsMenuItem_Click(object sender, RoutedEventArgs e)
    {
        EnterMultiSelectMode();
    }

    private void CancelMultiSelectButton_Click(object sender, RoutedEventArgs e)
    {
        ExitMultiSelectMode();
    }

    private void SelectAllChatsButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_isMultiSelectMode)
        {
            return;
        }

        _suppressSelectionChanged = true;
        try
        {
            if (ChatsListView.SelectedItems.Count == _rows.Count)
            {
                ChatsListView.SelectedItems.Clear();
            }
            else
            {
                ChatsListView.SelectedItems.Clear();
                foreach (ChatListRowItem row in _rows)
                {
                    ChatsListView.SelectedItems.Add(row);
                }
            }
        }
        finally
        {
            _suppressSelectionChanged = false;
        }

        UpdateMultiSelectState();
    }

    private void MarkAllReadMenuItem_Click(object sender, RoutedEventArgs e)
    {
        _ = MarkAllUnreadChatsReadAsync();
    }

    private void BulkArchiveButton_Click(object sender, RoutedEventArgs e)
    {
        _ = RunBulkActionAsync(async (session, rows) =>
        {
            bool archiveTarget = _activeFilter != ChatListFilter.Archived;
            string? lastError = null;
            foreach (ChatListRowItem row in rows)
            {
                (bool ok, string? err) = await session.SetChatArchivedAsync(row.ChatJid, archiveTarget).ConfigureAwait(true);
                if (!ok && !string.IsNullOrWhiteSpace(err))
                {
                    lastError = err;
                }
            }
            if (!string.IsNullOrWhiteSpace(lastError))
            {
                ShowTransientWarning(lastError);
            }
        });
    }

    private void BulkReadButton_Click(object sender, RoutedEventArgs e)
    {
        _ = RunBulkActionAsync(async (session, rows) =>
        {
            string? lastError = null;
            foreach (ChatListRowItem row in rows)
            {
                (bool ok, string? err) = await session.MarkChatAsReadAsync(row.ChatJid, read: true, row.Presentation.UnreadCount).ConfigureAwait(true);
                if (!ok && !string.IsNullOrWhiteSpace(err))
                {
                    lastError = err;
                }
            }
            if (!string.IsNullOrWhiteSpace(lastError))
            {
                ShowTransientWarning(lastError);
            }
        });
    }

    private void BulkPinButton_Click(object sender, RoutedEventArgs e)
    {
        _ = RunBulkActionAsync(async (session, rows) =>
        {
            string? lastError = null;
            foreach (ChatListRowItem row in rows)
            {
                if (!row.Presentation.Pinned && !ChatListCoordinator.CanPinChat(_allChats, row.ChatJid, out _))
                {
                    lastError = $"You can pin up to {ChatListCoordinator.MaxPinnedChats} chats.";
                    break;
                }
                (bool ok, string? err) = await session.SetChatPinnedAsync(row.ChatJid, !row.Presentation.Pinned).ConfigureAwait(true);
                if (!ok && !string.IsNullOrWhiteSpace(err))
                {
                    lastError = err;
                }
            }
            if (!string.IsNullOrWhiteSpace(lastError))
            {
                ShowTransientWarning(lastError);
            }
        });
    }

    private void BulkDeleteButton_Click(object sender, RoutedEventArgs e)
    {
        _ = ConfirmAndBulkDeleteAsync();
    }

    private void StarredMessagesListView_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not StarredMessageRowItem item)
        {
            return;
        }

        _isStarredView = false;
        UpdateHeaderVisibility();
        SelectChatByJid(item.ChatJid);
    }

    private void EnterMultiSelectMode()
    {
        _isStarredView = false;
        _isMultiSelectMode = true;
        _suppressSelectionChanged = true;
        try
        {
            ChatsListView.SelectionMode = ListViewSelectionMode.Multiple;
            ChatsListView.SelectedItems.Clear();
        }
        finally
        {
            _suppressSelectionChanged = false;
        }

        UpdateHeaderVisibility();
        UpdateMultiSelectState();
    }

    private void ExitMultiSelectMode()
    {
        _isMultiSelectMode = false;
        _suppressSelectionChanged = true;
        try
        {
            ChatsListView.SelectedItems.Clear();
            ChatsListView.SelectionMode = ListViewSelectionMode.Single;
            if (_selectedChatJid is not null)
            {
                ChatsListView.SelectedItem = _rows.FirstOrDefault(r => r.ChatJid == _selectedChatJid);
            }
        }
        finally
        {
            _suppressSelectionChanged = false;
        }

        UpdateHeaderVisibility();
    }

    private void UpdateMultiSelectState()
    {
        int count = ChatsListView.SelectedItems.Count;
        MultiSelectCountText.Text = count == 1 ? "1 selected" : $"{count} selected";
        bool any = count > 0;
        BulkArchiveButton.IsEnabled = any;
        BulkReadButton.IsEnabled = any;
        BulkPinButton.IsEnabled = any;
        BulkDeleteButton.IsEnabled = any;
        BulkArchiveButton.Content = _activeFilter == ChatListFilter.Archived ? "Unarchive" : "Archive";
    }

    private async Task RunBulkActionAsync(Func<OnboardingSessionController, List<ChatListRowItem>, Task> action)
    {
        OnboardingSessionController? session = _session;
        if (session is null || !_isMultiSelectMode)
        {
            return;
        }

        var selected = ChatsListView.SelectedItems.OfType<ChatListRowItem>().ToList();
        if (selected.Count == 0)
        {
            return;
        }

        ExitMultiSelectMode();
        await action(session, selected).ConfigureAwait(true);
        await RefreshChatsAsync().ConfigureAwait(true);
    }

    private async Task ConfirmAndBulkDeleteAsync()
    {
        if (XamlRoot is null || !_isMultiSelectMode)
        {
            return;
        }

        var selected = ChatsListView.SelectedItems.OfType<ChatListRowItem>().ToList();
        if (selected.Count == 0)
        {
            return;
        }

        var dialog = new ContentDialog
        {
            Title = selected.Count == 1 ? $"Delete \"{selected[0].DisplayName}\"?" : $"Delete {selected.Count} chats?",
            Content = "Messages will be removed from this device.",
            PrimaryButtonText = "Delete",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        await RunBulkActionAsync(async (session, rows) =>
        {
            string? lastError = null;
            foreach (ChatListRowItem row in rows)
            {
                (bool ok, string? err) = await session.DeleteChatAsync(row.ChatJid).ConfigureAwait(true);
                if (ok && string.Equals(_selectedChatJid, row.ChatJid, StringComparison.Ordinal))
                {
                    ClearSelectedChat();
                }
                else if (!ok && !string.IsNullOrWhiteSpace(err))
                {
                    lastError = err;
                }
            }
            if (!string.IsNullOrWhiteSpace(lastError))
            {
                ShowTransientWarning(lastError);
            }
        }).ConfigureAwait(true);
    }

    private async Task MarkAllUnreadChatsReadAsync()
    {
        OnboardingSessionController? session = _session;
        if (session is null)
        {
            return;
        }

        var unreadJids = _allChats
            .Where(c => !c.Archived && c.UnreadCount > 0)
            .Select(c => c.ChatJid)
            .ToList();
        if (unreadJids.Count == 0)
        {
            return;
        }

        (bool ok, _, string? error) = await session.MarkAllChatsAsReadAsync(unreadJids).ConfigureAwait(true);
        if (!ok && !string.IsNullOrWhiteSpace(error))
        {
            ShowTransientWarning(error);
        }
        await RefreshChatsAsync().ConfigureAwait(true);
    }

    private async Task OpenStarredMessagesViewAsync()
    {
        OnboardingSessionController? session = _session;
        if (session is null)
        {
            return;
        }

        if (_isMultiSelectMode)
        {
            ExitMultiSelectMode();
        }

        _isStarredView = true;
        _starredRows.Clear();
        UpdateHeaderVisibility();

        IReadOnlyList<MessageRecord> starred = await session.GetStarredMessagesAsync(100).ConfigureAwait(true);
        if (!_isStarredView)
        {
            return;
        }

        var chatNames = _allChats.ToDictionary(
            c => c.ChatJid,
            c => ChatListCoordinator.FormatDisplayName(c.ChatJid, c.Name, c.IsSelfChat),
            StringComparer.Ordinal);
        DateTimeOffset now = DateTimeOffset.Now;

        foreach (MessageRecord msg in starred)
        {
            string title = chatNames.TryGetValue(msg.RemoteJid, out string? name)
                ? name
                : ChatListCoordinator.FormatDisplayName(msg.RemoteJid, null);
            string timeText = ChatListCoordinator.FormatRelativeTimestamp(msg.Timestamp, now);
            string body = string.IsNullOrWhiteSpace(msg.Text) ? msg.Type.ToString() : msg.Text.Trim();
            _starredRows.Add(new StarredMessageRowItem(msg.RemoteJid, title, timeText, body));
        }

        UpdateEmptyStateText();
    }

    private void SelectChatByJid(string chatJid)
    {
        _isStarredView = false;
        if (_isMultiSelectMode)
        {
            ExitMultiSelectMode();
        }

        _selectedChatJid = chatJid;
        bool isArchivedChat = _allChats.Any(c => string.Equals(c.ChatJid, chatJid, StringComparison.Ordinal) && c.Archived);
        _activeFilter = isArchivedChat ? ChatListFilter.Archived : ChatListFilter.All;
        _activeLabelId = null;
        ShellNavigationView.SelectedItem = isArchivedChat ? ArchivedNavItem : ChatsNavItem;
        UpdateHeaderVisibility();
        UpdateFilterButtonStates();
        ApplyFilterAndUpdateRows();

        ChatListRowItem? row = _rows.FirstOrDefault(r => string.Equals(r.ChatJid, chatJid, StringComparison.Ordinal));
        if (row is not null)
        {
            _suppressSelectionChanged = true;
            try
            {
                ChatsListView.SelectedItem = row;
            }
            finally
            {
                _suppressSelectionChanged = false;
            }
            UpdateSelectedChatStage(row);
        }
    }

    private async Task OpenNewChatDialogAsync()
    {
        OnboardingSessionController? session = _session;
        if (session is null || XamlRoot is null)
        {
            return;
        }

        IReadOnlyList<ContactRecord> allContacts = await session.GetSidebarContactsAsync(string.Empty, 120).ConfigureAwait(true);

        var pickerItems = allContacts.Select(c => new ContactPickerItem(c)).ToList();
        var searchBox = new TextBox
        {
            PlaceholderText = "Search name or enter phone number (e.g. 9198...)"
        };
        var contactItems = new ObservableCollection<ContactPickerItem>(pickerItems);
        var contactsList = new ListView
        {
            ItemsSource = contactItems,
            ItemTemplate = (DataTemplate)Resources["ContactPickerItemTemplate"],
            Height = 280,
            SelectionMode = ListViewSelectionMode.Single
        };

        var panel = new StackPanel { Spacing = 10, MinWidth = 340 };
        panel.Children.Add(searchBox);
        panel.Children.Add(contactsList);

        var dialog = new ContentDialog
        {
            Title = "New chat",
            Content = panel,
            PrimaryButtonText = "Open chat",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };

        searchBox.TextChanged += (_, _) =>
        {
            string q = searchBox.Text.Trim();
            contactItems.Clear();
            foreach (ContactPickerItem item in pickerItems)
            {
                if (string.IsNullOrEmpty(q)
                    || item.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase)
                    || item.Subtitle.Contains(q, StringComparison.OrdinalIgnoreCase)
                    || item.Contact.Jid.Contains(q, StringComparison.OrdinalIgnoreCase))
                {
                    contactItems.Add(item);
                }
            }
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        string? targetJid = (contactsList.SelectedItem as ContactPickerItem)?.Contact.Jid;
        if (string.IsNullOrEmpty(targetJid))
        {
            string digits = new(searchBox.Text.Where(char.IsAsciiDigit).ToArray());
            if (digits.Length >= 6)
            {
                targetJid = $"{digits}@s.whatsapp.net";
            }
        }

        if (!string.IsNullOrEmpty(targetJid))
        {
            SelectChatByJid(targetJid);
        }
    }

    private async Task OpenNewGroupDialogAsync()
    {
        OnboardingSessionController? session = _session;
        if (session is null || XamlRoot is null)
        {
            return;
        }

        IReadOnlyList<ContactRecord> contacts = await session.GetSidebarContactsAsync(string.Empty, 120).ConfigureAwait(true);

        var pickerItems = contacts.Select(c => new ContactPickerItem(c)).ToList();
        var subjectBox = new TextBox { PlaceholderText = "Group subject" };
        var participantsList = new ListView
        {
            ItemsSource = pickerItems,
            ItemTemplate = (DataTemplate)Resources["ContactPickerItemTemplate"],
            Height = 240,
            SelectionMode = ListViewSelectionMode.Multiple
        };

        var panel = new StackPanel { Spacing = 10, MinWidth = 340 };
        panel.Children.Add(subjectBox);
        panel.Children.Add(new TextBlock
        {
            Text = "Select participants (optional):",
            FontSize = 12
        });
        panel.Children.Add(participantsList);

        var dialog = new ContentDialog
        {
            Title = "New group",
            Content = panel,
            PrimaryButtonText = "Create",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        string subject = subjectBox.Text.Trim();
        if (string.IsNullOrEmpty(subject))
        {
            ShowTransientWarning("Group subject is required.");
            return;
        }

        var selectedJids = participantsList.SelectedItems
            .OfType<ContactPickerItem>()
            .Select(c => c.Contact.Jid)
            .ToList();

        (bool ok, string? groupJid, string? error) = await session.CreateGroupAsync(subject, selectedJids).ConfigureAwait(true);
        if (!ok)
        {
            ShowTransientWarning(error ?? "Failed to create group.");
            return;
        }

        await RefreshChatsAsync().ConfigureAwait(true);
        if (!string.IsNullOrEmpty(groupJid))
        {
            SelectChatByJid(groupJid);
        }
    }

    private void RefreshChatsMenuItem_Click(object sender, RoutedEventArgs e)
    {
        RequestRefreshChats(immediate: true);
    }

    private void ResetSidebarWidthMenuItem_Click(object sender, RoutedEventArgs e)
    {
        _preferredSidebarWidth = DefaultSidebarWidth;
        SavePreferredSidebarWidth(null);
        double maxSidebarWidth = ComputeMaxSidebarWidth();
        SidebarColumn.MaxWidth = maxSidebarWidth;
        SidebarColumn.Width = new GridLength(Math.Clamp(DefaultSidebarWidth, MinSidebarWidth, maxSidebarWidth));
    }

    private void FocusSearchAccelerator_Invoked(Microsoft.UI.Xaml.Input.KeyboardAccelerator sender, Microsoft.UI.Xaml.Input.KeyboardAcceleratorInvokedEventArgs args)
    {
        ChatSearchBox.Focus(FocusState.Keyboard);
        args.Handled = true;
    }

    private void SignOutMenuItem_Click(object sender, RoutedEventArgs e)
    {
        _ = PerformSignOutAsync();
    }

    private void ChatSearchBox_GotFocus(object sender, RoutedEventArgs e)
    {
        _isSearchBoxFocused = true;
        UpdateUnfocusedSearchClearButton();
        SyncUnfocusedClearButtonLayoutAsync();
    }

    private void ChatSearchBox_LostFocus(object sender, RoutedEventArgs e)
    {
        _isSearchBoxFocused = false;
        UpdateUnfocusedSearchClearButton();
    }

    private void UnfocusedSearchClearButton_Click(object sender, RoutedEventArgs e)
    {
        ChatSearchBox.Text = string.Empty;
        _searchQuery = string.Empty;
        _searchDebounceCts?.Cancel();
        _ftsMatchedQuery = string.Empty;
        _searchMatchedChatJids = null;
        UpdateUnfocusedSearchClearButton();
        ApplyFilterAndUpdateRows();
    }

    private void UpdateUnfocusedSearchClearButton()
    {
        UnfocusedSearchClearButton.Visibility = !_isSearchBoxFocused && ChatSearchBox.Text.Length > 0
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void SyncUnfocusedClearButtonLayoutAsync()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_isSearchBoxFocused || ChatSearchBox.Text.Length == 0)
            {
                return;
            }

            Button? nativeDelete = FindNamedDescendant<Button>(ChatSearchBox, "DeleteButton");
            if (nativeDelete is null || nativeDelete.Visibility != Visibility.Visible || nativeDelete.ActualWidth <= 0)
            {
                return;
            }

            Windows.Foundation.Point topLeft = nativeDelete.TransformToVisual(ChatSearchBox).TransformPoint(new Windows.Foundation.Point(0, 0));
            double rightOffset = Math.Max(0, ChatSearchBox.ActualWidth - (topLeft.X + nativeDelete.ActualWidth));

            UnfocusedSearchClearButton.Width = nativeDelete.ActualWidth;
            UnfocusedSearchClearButton.Height = nativeDelete.ActualHeight;
            UnfocusedSearchClearButton.Margin = new Thickness(
                0,
                ChatSearchBox.Margin.Top + topLeft.Y,
                ChatSearchBox.Margin.Right + rightOffset,
                ChatSearchBox.Margin.Bottom);
            UnfocusedSearchClearButton.VerticalAlignment = VerticalAlignment.Top;
            if (nativeDelete.Style is Style nativeStyle)
            {
                UnfocusedSearchClearButton.Style = nativeStyle;
            }
        });
    }

    private static T? FindNamedDescendant<T>(DependencyObject root, string name) where T : FrameworkElement
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is T match && string.Equals(match.Name, name, StringComparison.Ordinal))
            {
                return match;
            }

            T? nested = FindNamedDescendant<T>(child, name);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
    }

    private bool _isSearchBoxFocused;

    private void ChatSearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        UpdateUnfocusedSearchClearButton();
        SyncUnfocusedClearButtonLayoutAsync();
        if (args.Reason == AutoSuggestionBoxTextChangeReason.ProgrammaticChange)
        {
            return;
        }

        string nextQuery = sender.Text?.Trim() ?? string.Empty;
        if (string.Equals(nextQuery, _searchQuery, StringComparison.Ordinal))
        {
            return;
        }

        _searchQuery = nextQuery;
        _searchDebounceCts?.Cancel();

        if (string.IsNullOrEmpty(_searchQuery))
        {
            _ftsMatchedQuery = string.Empty;
            _searchMatchedChatJids = null;
            ApplyFilterAndUpdateRows();
            return;
        }

        ApplyFilterAndUpdateRows();

        _searchDebounceCts?.Dispose();
        _searchDebounceCts = new CancellationTokenSource();
        _ = RunDebouncedSearchAsync(_searchQuery, _searchDebounceCts.Token);
    }

    private void ChatSearchBox_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        string nextQuery = (args.QueryText ?? sender.Text ?? string.Empty).Trim();
        _searchQuery = nextQuery;
        _searchDebounceCts?.Cancel();

        if (string.IsNullOrEmpty(nextQuery))
        {
            _ftsMatchedQuery = string.Empty;
            _searchMatchedChatJids = null;
            ApplyFilterAndUpdateRows();
            return;
        }

        _searchDebounceCts?.Dispose();
        _searchDebounceCts = new CancellationTokenSource();
        _ = ExecuteBackendSearchAsync(nextQuery, _searchDebounceCts.Token);
    }

    private async Task RunDebouncedSearchAsync(string query, CancellationToken token)
    {
        try
        {
            await Task.Delay(SearchDebounceMs, token).ConfigureAwait(true);
            await ExecuteBackendSearchAsync(query, token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task ExecuteBackendSearchAsync(string query, CancellationToken token)
    {
        if (_session is null || token.IsCancellationRequested || !string.Equals(query, _searchQuery, StringComparison.Ordinal))
        {
            return;
        }

        try
        {
            IReadOnlySet<string> matched = await _session.SearchSidebarChatJidsAsync(query, token).ConfigureAwait(true);
            if (!token.IsCancellationRequested && string.Equals(query, _searchQuery, StringComparison.Ordinal))
            {
                _ftsMatchedQuery = query;
                _searchMatchedChatJids = matched;
                ApplyFilterAndUpdateRows();
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void ChatsListView_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (_isMultiSelectMode)
        {
            return;
        }

        if (e.ClickedItem is ChatListRowItem row
            && (!string.Equals(_selectedChatJid, row.ChatJid, StringComparison.Ordinal)
                || SelectedChatStagePanel.Visibility != Visibility.Visible))
        {
            _selectedChatJid = row.ChatJid;
            UpdateSelectedChatStage(row);
        }
    }

    private void ChatsListView_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSelectionChanged)
        {
            return;
        }

        if (_isMultiSelectMode)
        {
            UpdateMultiSelectState();
            return;
        }

        if (ChatsListView.SelectedItem is ChatListRowItem row)
        {
            _selectedChatJid = row.ChatJid;
            UpdateSelectedChatStage(row);
        }
    }

    private void ClearSelectedChat()
    {
        _selectedChatJid = null;
        _suppressSelectionChanged = true;
        try
        {
            ChatsListView.SelectedItem = null;
        }
        finally
        {
            _suppressSelectionChanged = false;
        }
        UpdateSelectedChatStage(null);
    }

    private void ClearChatSelectionButton_Click(object sender, RoutedEventArgs e)
    {
        ClearSelectedChat();
    }

    private void ChatsListView_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue || _session is null || args.Item is not ChatListRowItem row)
        {
            return;
        }

        string? cached = _session.TryGetCachedProfilePicturePath(row.ChatJid);
        if (!string.IsNullOrEmpty(cached))
        {
            row.SetProfilePicturePath(cached);
        }
        else
        {
            _session.RequestProfilePicture(row.ChatJid);
        }

        if (ChatListCoordinator.NeedsDisplayNameResolution(row.ChatJid, row.DisplayName))
        {
            _session.RequestBusinessName(row.ChatJid);
        }
    }

    private void ChatsListView_RightTapped(object sender, Microsoft.UI.Xaml.Input.RightTappedRoutedEventArgs e)
    {
        _contextMenuTargetRow = _isMultiSelectMode
            ? null
            : (e.OriginalSource as FrameworkElement)?.DataContext as ChatListRowItem;
    }

    private void ChatRowContextFlyout_Opening(object sender, object e)
    {
        ChatListRowItem? row = _isMultiSelectMode
            ? null
            : (_contextMenuTargetRow ?? (ChatsListView.SelectedItem as ChatListRowItem));
        _contextMenuTargetRow = null;
        if (row is null)
        {
            ArchiveChatMenuItem.IsEnabled = false;
            PinChatMenuItem.IsEnabled = false;
            MarkReadMenuItem.IsEnabled = false;
            MuteChatSubMenu.Visibility = Visibility.Visible;
            MuteChatSubMenu.IsEnabled = false;
            UnmuteChatMenuItem.Visibility = Visibility.Collapsed;
            FavoriteChatMenuItem.IsEnabled = false;
            CloseChatMenuItem.Visibility = Visibility.Collapsed;
            BlockContactMenuItem.Visibility = Visibility.Collapsed;
            ClearChatMenuItem.IsEnabled = false;
            ExitGroupMenuItem.Visibility = Visibility.Collapsed;
            DeleteChatMenuItem.IsEnabled = false;
            ChatRowContextFlyout.Hide();
            return;
        }

        ArchiveChatMenuItem.IsEnabled = true;
        ArchiveChatMenuItem.Text = row.Presentation.Archived ? "Unarchive chat" : "Archive chat";
        ArchiveChatMenuItem.Tag = row;

        PinChatMenuItem.IsEnabled = !row.Presentation.Archived;
        PinChatMenuItem.Text = row.Presentation.Pinned ? "Unpin chat" : "Pin chat";
        PinChatMenuItem.Tag = row;

        MarkReadMenuItem.IsEnabled = true;
        MarkReadMenuItem.Text = row.Presentation.UnreadCount > 0 ? "Mark as read" : "Mark as unread";
        MarkReadMenuItem.Tag = row;

        bool isMuted = row.Presentation.IsMuted;
        MuteChatSubMenu.Visibility = isMuted ? Visibility.Collapsed : Visibility.Visible;
        MuteChatSubMenu.IsEnabled = !isMuted;
        Mute8HoursMenuItem.Tag = row;
        Mute1WeekMenuItem.Tag = row;
        MuteAlwaysMenuItem.Tag = row;

        UnmuteChatMenuItem.Visibility = isMuted ? Visibility.Visible : Visibility.Collapsed;
        UnmuteChatMenuItem.IsEnabled = isMuted;
        UnmuteChatMenuItem.Tag = row;

        FavoriteChatMenuItem.IsEnabled = true;
        FavoriteChatMenuItem.Text = row.Presentation.IsFavorite ? "Remove from favourites" : "Add to favourites";
        FavoriteChatMenuItem.Tag = row;

        bool isActive = string.Equals(_selectedChatJid, row.ChatJid, StringComparison.Ordinal);
        CloseChatMenuItem.Visibility = isActive ? Visibility.Visible : Visibility.Collapsed;
        CloseChatMenuItem.IsEnabled = isActive;
        CloseChatMenuItem.Tag = row;

        ChatSummary? source = _allChats.FirstOrDefault(c => string.Equals(c.ChatJid, row.ChatJid, StringComparison.Ordinal));
        bool canBlock = !row.Presentation.IsGroup && source?.IsSelfChat != true;
        bool isBlocked = canBlock && _session?.IsContactBlocked(row.ChatJid) == true;
        BlockContactMenuItem.Visibility = canBlock ? Visibility.Visible : Visibility.Collapsed;
        BlockContactMenuItem.IsEnabled = canBlock;
        BlockContactMenuItem.Text = isBlocked ? "Unblock" : "Block";
        BlockContactMenuItem.Tag = row;

        ClearChatMenuItem.IsEnabled = true;
        ClearChatMenuItem.Tag = row;

        ExitGroupMenuItem.Visibility = row.Presentation.IsGroup ? Visibility.Visible : Visibility.Collapsed;
        ExitGroupMenuItem.IsEnabled = row.Presentation.IsGroup;
        ExitGroupMenuItem.Tag = row;

        DeleteChatMenuItem.Visibility = row.Presentation.IsGroup ? Visibility.Collapsed : Visibility.Visible;
        DeleteChatMenuItem.IsEnabled = !row.Presentation.IsGroup;
        DeleteChatMenuItem.Tag = row;
    }

    private void ShowTransientWarning(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        SidebarInfoBar.Message = message;
        SidebarInfoBar.IsOpen = true;
    }

    private async Task<bool> RunRowActionAsync(Func<OnboardingSessionController, Task<(bool Success, string? ErrorMessage)>> action)
    {
        if (_session is null)
        {
            return false;
        }

        SidebarInfoBar.IsOpen = false;
        (bool success, string? error) = await action(_session).ConfigureAwait(true);
        if (!success && !string.IsNullOrWhiteSpace(error))
        {
            ShowTransientWarning(error);
        }

        return success;
    }

    private async void PinChatMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem { Tag: ChatListRowItem row })
        {
            await RunRowActionAsync(s => s.SetChatPinnedAsync(row.ChatJid, !row.Presentation.Pinned)).ConfigureAwait(true);
        }
    }

    private async void ArchiveChatMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem { Tag: ChatListRowItem row })
        {
            await RunRowActionAsync(s => s.SetChatArchivedAsync(row.ChatJid, !row.Presentation.Archived)).ConfigureAwait(true);
        }
    }

    private async void MarkReadMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem { Tag: ChatListRowItem row })
        {
            bool markRead = row.Presentation.UnreadCount > 0;
            await RunRowActionAsync(s => s.MarkChatAsReadAsync(row.ChatJid, markRead, row.Presentation.UnreadCount)).ConfigureAwait(true);
        }
    }

    private async void MuteDurationMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuFlyoutItem { Tag: ChatListRowItem row, Name: string itemName })
        {
            return;
        }

        TimeSpan? duration = itemName switch
        {
            nameof(Mute8HoursMenuItem) => TimeSpan.FromHours(8),
            nameof(Mute1WeekMenuItem) => TimeSpan.FromDays(7),
            _ => null
        };
        ChatSummary? source = _allChats.FirstOrDefault(c => string.Equals(c.ChatJid, row.ChatJid, StringComparison.Ordinal));
        await RunRowActionAsync(s => s.SetChatMutedAsync(row.ChatJid, muted: true, duration, source?.MuteEndTimestamp)).ConfigureAwait(true);
    }

    private async void UnmuteChatMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem { Tag: ChatListRowItem row })
        {
            ChatSummary? source = _allChats.FirstOrDefault(c => string.Equals(c.ChatJid, row.ChatJid, StringComparison.Ordinal));
            await RunRowActionAsync(s => s.SetChatMutedAsync(row.ChatJid, muted: false, previousMuteEndTimestamp: source?.MuteEndTimestamp)).ConfigureAwait(true);
        }
    }

    private async void DeleteChatMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuFlyoutItem { Tag: ChatListRowItem row } || XamlRoot is null)
        {
            return;
        }

        var confirm = new ContentDialog
        {
            Title = $"Delete \"{row.DisplayName}\"?",
            Content = "Messages in this chat will be deleted from this device and your linked devices.",
            PrimaryButtonText = "Delete chat",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };

        ContentDialogResult result = await confirm.ShowAsync();
        if (result != ContentDialogResult.Primary)
        {
            return;
        }

        bool deleted = await RunRowActionAsync(s => s.DeleteChatAsync(row.ChatJid)).ConfigureAwait(true);
        if (deleted && string.Equals(_selectedChatJid, row.ChatJid, StringComparison.Ordinal))
        {
            ClearSelectedChat();
        }
    }

    private async void FavoriteChatMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem { Tag: ChatListRowItem row })
        {
            await RunRowActionAsync(s => s.SetChatFavoriteAsync(row.ChatJid, !row.Presentation.IsFavorite)).ConfigureAwait(true);
        }
    }

    private void CloseChatMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem { Tag: ChatListRowItem row }
            && string.Equals(_selectedChatJid, row.ChatJid, StringComparison.Ordinal))
        {
            ClearSelectedChat();
        }
    }

    private async void BlockContactMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuFlyoutItem { Tag: ChatListRowItem row } || _session is null)
        {
            return;
        }

        bool currentlyBlocked = _session.IsContactBlocked(row.ChatJid);
        if (!currentlyBlocked)
        {
            if (XamlRoot is null)
            {
                return;
            }

            var confirm = new ContentDialog
            {
                Title = $"Block \"{row.DisplayName}\"?",
                Content = "Blocked contacts will no longer be able to call you or send you messages.",
                PrimaryButtonText = "Block",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = XamlRoot
            };

            if (await confirm.ShowAsync() != ContentDialogResult.Primary)
            {
                return;
            }
        }

        await RunRowActionAsync(s => s.SetContactBlockedAsync(row.ChatJid, !currentlyBlocked)).ConfigureAwait(true);
    }

    private async void ClearChatMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuFlyoutItem { Tag: ChatListRowItem row } || XamlRoot is null)
        {
            return;
        }

        var confirm = new ContentDialog
        {
            Title = $"Clear \"{row.DisplayName}\"?",
            Content = "Messages in this chat will be cleared from this device and your linked devices. Starred messages will be kept.",
            PrimaryButtonText = "Clear chat",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };

        if (await confirm.ShowAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        await RunRowActionAsync(s => s.ClearChatAsync(row.ChatJid)).ConfigureAwait(true);
        if (string.Equals(_selectedChatJid, row.ChatJid, StringComparison.Ordinal))
        {
            ChatListRowItem? updatedRow = _rows.FirstOrDefault(r => string.Equals(r.ChatJid, row.ChatJid, StringComparison.Ordinal));
            UpdateSelectedChatStage(updatedRow ?? row);
        }
    }

    private async void ExitGroupMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuFlyoutItem { Tag: ChatListRowItem row } || XamlRoot is null)
        {
            return;
        }

        var confirm = new ContentDialog
        {
            Title = $"Exit \"{row.DisplayName}\"?",
            Content = "You will leave this group and stop receiving new messages from it.",
            PrimaryButtonText = "Exit group",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };

        if (await confirm.ShowAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        await RunRowActionAsync(s => s.LeaveGroupAsync(row.ChatJid)).ConfigureAwait(true);
    }

    private async Task PerformSignOutAsync()
    {
        if (_session is null)
        {
            return;
        }

        SignOutNavItem.IsEnabled = false;
        SignOutMenuItem.IsEnabled = false;
        try
        {
            await _session.SignOutAndResetAsync().ConfigureAwait(true);
        }
        finally
        {
            SignOutNavItem.IsEnabled = true;
            SignOutMenuItem.IsEnabled = true;
        }
    }

    private static string SidebarWidthSettingsPath =>
        Path.Combine(DesktopStoragePaths.AppDataDirectory, "chatlist_custom_width.txt");

    private static double LoadPreferredSidebarWidth()
    {
        try
        {
            if (File.Exists(SidebarWidthSettingsPath)
                && double.TryParse(
                    File.ReadAllText(SidebarWidthSettingsPath).Trim(),
                    System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out double saved)
                && double.IsFinite(saved)
                && saved >= MinSidebarWidth)
            {
                return saved;
            }
        }
        catch
        {
            // Ignore settings read errors; fall back to DefaultSidebarWidth.
        }

        return DefaultSidebarWidth;
    }

    private static void SavePreferredSidebarWidth(double? width)
    {
        try
        {
            if (width is double value && double.IsFinite(value))
            {
                Directory.CreateDirectory(DesktopStoragePaths.AppDataDirectory);
                File.WriteAllText(
                    SidebarWidthSettingsPath,
                    Math.Round(value).ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            else if (File.Exists(SidebarWidthSettingsPath))
            {
                File.Delete(SidebarWidthSettingsPath);
            }
        }
        catch
        {
            // Best-effort persistence for sidebar width.
        }
    }

    private double ComputeMaxSidebarWidth()
    {
        double totalWidth = ActualWidth > 0 ? ActualWidth : ShellRootGrid.ActualWidth + 64;
        if (totalWidth <= 0)
        {
            return DefaultSidebarWidth;
        }

        return Math.Max(MinSidebarWidth, Math.Min(totalWidth / 2.0, totalWidth - MinStageWidth));
    }

    private void ApplyResponsiveLayout()
    {
        if (ActualWidth <= 0 && ShellRootGrid.ActualWidth <= 0)
        {
            return;
        }

        double totalWidth = ActualWidth > 0 ? ActualWidth : ShellRootGrid.ActualWidth + 64;

        bool isNarrow = totalWidth < NarrowBreakpointPx;
        bool showConversation = !string.IsNullOrEmpty(_selectedChatJid);

        if (isNarrow)
        {
            if (_lastIsNarrow == true && _lastNarrowConversationOpen == showConversation)
            {
                return;
            }

            _lastIsNarrow = true;
            _lastNarrowConversationOpen = showConversation;

            SidebarPane.Visibility = showConversation ? Visibility.Collapsed : Visibility.Visible;
            StagePane.Visibility = showConversation ? Visibility.Visible : Visibility.Collapsed;
            SidebarResizeGrip.Visibility = Visibility.Collapsed;
            SidebarColumn.MinWidth = 0;
            SidebarColumn.MaxWidth = double.PositiveInfinity;
            SidebarColumn.Width = showConversation ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
            StageColumn.Width = showConversation ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
            NarrowBackButton.Visibility = showConversation ? Visibility.Visible : Visibility.Collapsed;
            return;
        }

        double maxSidebarWidth = ComputeMaxSidebarWidth();
        double clampedWidth = Math.Clamp(_preferredSidebarWidth, MinSidebarWidth, maxSidebarWidth);
        if (_lastIsNarrow == false)
        {
            SidebarColumn.MaxWidth = maxSidebarWidth;
            if (!SidebarColumn.Width.IsAbsolute || Math.Abs(SidebarColumn.Width.Value - clampedWidth) > 0.5)
            {
                SidebarColumn.Width = new GridLength(clampedWidth);
            }
            return;
        }

        _lastIsNarrow = false;
        _lastNarrowConversationOpen = null;

        SidebarPane.Visibility = Visibility.Visible;
        StagePane.Visibility = Visibility.Visible;
        SidebarResizeGrip.Visibility = Visibility.Visible;
        SidebarColumn.MinWidth = MinSidebarWidth;
        SidebarColumn.MaxWidth = maxSidebarWidth;
        SidebarColumn.Width = new GridLength(clampedWidth);
        StageColumn.Width = new GridLength(1, GridUnitType.Star);
        NarrowBackButton.Visibility = Visibility.Collapsed;
    }

    private void NarrowBackButton_Click(object sender, RoutedEventArgs e)
    {
        ClearSelectedChat();
    }

    private void ShellRootGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        ApplyResponsiveLayout();
    }

    private void SidebarResizeGrip_PointerEntered(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (!_isResizingSidebar)
        {
            SidebarResizeIndicator.Opacity = 0.65;
        }
    }

    private void SidebarResizeGrip_PointerExited(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (!_isResizingSidebar)
        {
            SidebarResizeIndicator.Opacity = 0;
        }
    }

    private void SidebarResizeGrip_PointerPressed(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (!e.GetCurrentPoint(SidebarResizeGrip).Properties.IsLeftButtonPressed)
        {
            return;
        }

        _isResizingSidebar = true;
        _resizeStartX = e.GetCurrentPoint(ShellRootGrid).Position.X;
        _resizeStartWidth = SidebarColumn.ActualWidth;
        SidebarResizeGrip.CapturePointer(e.Pointer);
        SidebarResizeIndicator.Opacity = 1;
        e.Handled = true;
    }

    private void SidebarResizeGrip_PointerMoved(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (!_isResizingSidebar)
        {
            return;
        }

        double currentX = e.GetCurrentPoint(ShellRootGrid).Position.X;
        double targetWidth = Math.Clamp(_resizeStartWidth + (currentX - _resizeStartX), MinSidebarWidth, ComputeMaxSidebarWidth());
        _preferredSidebarWidth = targetWidth;
        SidebarColumn.Width = new GridLength(targetWidth);
        e.Handled = true;
    }

    private void SidebarResizeGrip_PointerReleased(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (!_isResizingSidebar)
        {
            return;
        }

        double currentX = e.GetCurrentPoint(ShellRootGrid).Position.X;
        double maxSidebarWidth = ComputeMaxSidebarWidth();
        double targetWidth = Math.Clamp(_resizeStartWidth + (currentX - _resizeStartX), MinSidebarWidth, maxSidebarWidth);
        _preferredSidebarWidth = targetWidth;
        SidebarColumn.MaxWidth = maxSidebarWidth;
        SidebarColumn.Width = new GridLength(targetWidth);
        SavePreferredSidebarWidth(targetWidth);

        _isResizingSidebar = false;
        SidebarResizeGrip.ReleasePointerCapture(e.Pointer);
        SidebarResizeIndicator.Opacity = 0.65;
        e.Handled = true;
    }

    private void SidebarResizeGrip_PointerCaptureLost(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        _isResizingSidebar = false;
        SidebarResizeIndicator.Opacity = 0;
    }

    private void SidebarResizeGrip_DoubleTapped(object sender, Microsoft.UI.Xaml.Input.DoubleTappedRoutedEventArgs e)
    {
        _preferredSidebarWidth = DefaultSidebarWidth;
        SavePreferredSidebarWidth(null);
        double maxSidebarWidth = ComputeMaxSidebarWidth();
        SidebarColumn.MaxWidth = maxSidebarWidth;
        SidebarColumn.Width = new GridLength(Math.Clamp(DefaultSidebarWidth, MinSidebarWidth, maxSidebarWidth));
        e.Handled = true;
    }
}
