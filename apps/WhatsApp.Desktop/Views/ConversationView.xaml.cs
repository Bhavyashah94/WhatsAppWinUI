using System.Collections.ObjectModel;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using WhatsApp.Desktop.Services;
using WhatsApp.Protocol.Abstractions;
using WhatsApp.Protocol.Binary.Stanzas;
using WhatsApp.Protocol.HistorySync;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;
using Windows.UI;
using Windows.UI.Core;
using Windows.UI.Text;

namespace WhatsApp.Desktop.Views;

public abstract class TimelineRowBase
{
    public abstract string Key { get; }
    public abstract bool ContentEquals(TimelineRowBase other);
}

public sealed class TimelineDateRow(DateOnly date, string label) : TimelineRowBase
{
    public DateOnly Date { get; } = date;
    public string Label { get; } = label;
    public override string Key => $"D:{Date:yyyy-MM-dd}";
    public override bool ContentEquals(TimelineRowBase other) =>
        other is TimelineDateRow d && string.Equals(Label, d.Label, StringComparison.Ordinal);
}

public sealed class TimelineUnreadRow(uint count, string label) : TimelineRowBase
{
    public uint Count { get; } = count;
    public string Label { get; } = label;
    public override string Key => "U:unread";
    public override bool ContentEquals(TimelineRowBase other) =>
        other is TimelineUnreadRow u && Count == u.Count && string.Equals(Label, u.Label, StringComparison.Ordinal);
}

public sealed class TimelineSystemRow(string messageId, string text) : TimelineRowBase
{
    public string MessageId { get; } = messageId;
    public string Text { get; } = text;
    public override string Key => $"S:{MessageId}";
    public override bool ContentEquals(TimelineRowBase other) =>
        other is TimelineSystemRow s && string.Equals(Text, s.Text, StringComparison.Ordinal);
}

public sealed class TimelineReactionChip(string emoji, int count)
{
    public string Label { get; } = count > 1 ? $"{emoji} {count}" : emoji;
}

public sealed class TimelineBubbleRow : TimelineRowBase
{
    private static readonly SolidColorBrush DarkOutgoingBubbleBrush = new(Color.FromArgb(0xFF, 0x00, 0x5C, 0x4B));
    private static readonly SolidColorBrush LightOutgoingBubbleBrush = new(Color.FromArgb(0xFF, 0xD9, 0xFD, 0xD3));
    private static readonly SolidColorBrush DarkIncomingBubbleBrush = new(Color.FromArgb(0xFF, 0x20, 0x2C, 0x33));
    private static readonly SolidColorBrush LightIncomingBubbleBrush = new(Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush DarkPrimaryTextBrush = new(Color.FromArgb(0xFF, 0xE9, 0xED, 0xEF));
    private static readonly SolidColorBrush LightPrimaryTextBrush = new(Color.FromArgb(0xFF, 0x11, 0x1B, 0x21));
    private static readonly SolidColorBrush DarkSecondaryTextBrush = new(Color.FromArgb(0xFF, 0x86, 0x96, 0xA0));
    private static readonly SolidColorBrush LightSecondaryTextBrush = new(Color.FromArgb(0xFF, 0x66, 0x77, 0x81));

    public TimelineBubbleRow(MessageBubblePresentation presentation, bool isDarkTheme)
    {
        Presentation = presentation;
        IsDarkTheme = isDarkTheme;
        bool isGroupedContinuation = presentation.Position is MessageBubblePosition.Mid or MessageBubblePosition.End;
        OuterMargin = new Thickness(0, isGroupedContinuation ? 2 : 8, 0, 0);

        BubbleCornerRadius = presentation.ShowTail
            ? (presentation.FromMe ? new CornerRadius(10, 2, 10, 10) : new CornerRadius(2, 10, 10, 10))
            : new CornerRadius(10);

        BubbleBrush = presentation.FromMe
            ? (isDarkTheme ? DarkOutgoingBubbleBrush : LightOutgoingBubbleBrush)
            : (isDarkTheme ? DarkIncomingBubbleBrush : LightIncomingBubbleBrush);

        AuthorBrush = ChatListRowItem.GetContentPaletteBrush(presentation.AuthorColorIndex, isDarkTheme);
        AuthorVisibility = presentation.ShowAuthor && !string.IsNullOrEmpty(presentation.AuthorName)
            ? Visibility.Visible
            : Visibility.Collapsed;

        QuotedVisibility = !string.IsNullOrEmpty(presentation.QuotedMessageId)
            ? Visibility.Visible
            : Visibility.Collapsed;
        QuotedSenderVisibility = !string.IsNullOrEmpty(presentation.QuotedSenderName)
            ? Visibility.Visible
            : Visibility.Collapsed;

        BodyFontStyle = presentation.IsRevoked ? FontStyle.Italic : FontStyle.Normal;
        BodyBrush = presentation.IsRevoked
            ? (isDarkTheme ? DarkSecondaryTextBrush : LightSecondaryTextBrush)
            : (isDarkTheme ? DarkPrimaryTextBrush : LightPrimaryTextBrush);

        Reactions = presentation.Reactions.Select(r => new TimelineReactionChip(r.Emoji, r.Count)).ToList();
        ReactionsVisibility = Reactions.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        StarVisibility = presentation.IsStarred ? Visibility.Visible : Visibility.Collapsed;
        EditedVisibility = presentation.IsEdited ? Visibility.Visible : Visibility.Collapsed;

        PendingVisibility = presentation.FromMe && !presentation.IsRevoked && presentation.Source.Status == MessageStatus.Pending
            ? Visibility.Visible
            : Visibility.Collapsed;
        SingleTickVisibility = presentation.TickState == OutboundTickState.SingleGrey
            ? Visibility.Visible
            : Visibility.Collapsed;
        DoubleTickVisibility = presentation.TickState is OutboundTickState.DoubleGrey or OutboundTickState.DoubleBlue
            ? Visibility.Visible
            : Visibility.Collapsed;
        TickBrush = ChatListRowItem.GetTickPaletteBrush(presentation.TickState, isDarkTheme);
    }

    public MessageBubblePresentation Presentation { get; }
    public bool IsDarkTheme { get; }
    public override string Key => $"M:{Presentation.MessageId}";

    public override bool ContentEquals(TimelineRowBase other)
    {
        if (other is not TimelineBubbleRow b || IsDarkTheme != b.IsDarkTheme)
        {
            return false;
        }

        MessageBubblePresentation a = Presentation;
        MessageBubblePresentation o = b.Presentation;
        if (!string.Equals(a.DisplayText, o.DisplayText, StringComparison.Ordinal)
            || a.IsRevoked != o.IsRevoked
            || a.IsStarred != o.IsStarred
            || a.IsEdited != o.IsEdited
            || a.TickState != o.TickState
            || a.Source.Status != o.Source.Status
            || a.Position != o.Position
            || a.ShowTail != o.ShowTail
            || a.ShowAuthor != o.ShowAuthor
            || !string.Equals(a.AuthorName, o.AuthorName, StringComparison.Ordinal)
            || !string.Equals(a.QuotedSenderName, o.QuotedSenderName, StringComparison.Ordinal)
            || !string.Equals(a.QuotedPreviewText, o.QuotedPreviewText, StringComparison.Ordinal)
            || !string.Equals(a.TimestampText, o.TimestampText, StringComparison.Ordinal)
            || a.Reactions.Count != o.Reactions.Count)
        {
            return false;
        }

        for (int i = 0; i < a.Reactions.Count; i++)
        {
            if (a.Reactions[i] != o.Reactions[i])
            {
                return false;
            }
        }

        return true;
    }
    public Thickness OuterMargin { get; }
    public CornerRadius BubbleCornerRadius { get; }
    public SolidColorBrush BubbleBrush { get; }
    public string AuthorName => Presentation.AuthorName ?? string.Empty;
    public SolidColorBrush AuthorBrush { get; }
    public Visibility AuthorVisibility { get; }
    public Visibility QuotedVisibility { get; }
    public string QuotedSenderName => Presentation.QuotedSenderName ?? string.Empty;
    public Visibility QuotedSenderVisibility { get; }
    public string QuotedPreviewText => Presentation.QuotedPreviewText ?? string.Empty;
    public string BodyText => Presentation.DisplayText;
    public FontStyle BodyFontStyle { get; }
    public SolidColorBrush BodyBrush { get; }
    public IReadOnlyList<TimelineReactionChip> Reactions { get; }
    public Visibility ReactionsVisibility { get; }
    public Visibility StarVisibility { get; }
    public Visibility EditedVisibility { get; }
    public string TimestampText => Presentation.TimestampText;
    public Visibility PendingVisibility { get; }
    public Visibility SingleTickVisibility { get; }
    public Visibility DoubleTickVisibility { get; }
    public SolidColorBrush TickBrush { get; }
}

public sealed class ConversationTimelineTemplateSelector : DataTemplateSelector
{
    public DataTemplate? DateTemplate { get; set; }
    public DataTemplate? UnreadTemplate { get; set; }
    public DataTemplate? SystemTemplate { get; set; }
    public DataTemplate? IncomingTemplate { get; set; }
    public DataTemplate? OutgoingTemplate { get; set; }

    protected override DataTemplate? SelectTemplateCore(object item, DependencyObject container) => item switch
    {
        TimelineDateRow => DateTemplate,
        TimelineUnreadRow => UnreadTemplate,
        TimelineSystemRow => SystemTemplate,
        TimelineBubbleRow b => b.Presentation.FromMe ? OutgoingTemplate : IncomingTemplate,
        _ => base.SelectTemplateCore(item, container)
    };
}

public sealed partial class ConversationView : UserControl
{
    private const int InitialMessageLoadLimit = 80;
    private const int MessagePageIncrement = 80;
    private const int OutboundIdleDelayMs = 2500;
    private const int OutboundComposingResendMs = 10000;

    private readonly ObservableCollection<TimelineRowBase> _timelineRows = new();
    private readonly Dictionary<string, string> _resolvedNames = new(StringComparer.Ordinal);
    private readonly HashSet<string> _activeChatAliases = new(StringComparer.Ordinal);
    private OnboardingSessionController? _session;
    private ChatRowPresentation? _activeChat;
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _reloadCts;
    private CancellationTokenSource? _chatSearchCts;
    private CancellationTokenSource? _jumpCts;
    private ScrollViewer? _listScrollViewer;
    private int _loadedLimit = InitialMessageLoadLimit;
    private bool _hasMoreOlderMessages;
    private bool _isLoadingOlder;
    private bool _isInitialScrollPending;
    private int _scrollGeneration;
    private int _scrolledUpUnreadCount;
    private IReadOnlyList<MessageRecord> _searchMatches = [];
    private int _searchMatchIndex = -1;
    private DispatcherTimer? _typingExpiryTimer;
    private DispatcherTimer? _outboundIdleTimer;
    private DispatcherTimer? _outboundResendTimer;
    private bool _isSending;
    private int _sendGeneration;
    private bool _isOutboundComposing;
    private bool _suppressComposerEvents;
    private MessageBubblePresentation? _replyTarget;
    private string? _savedInitialDraft;
    private uint _initialUnreadCount;
    private string? _chatActivity;
    private string? _typingParticipantName;
    private bool? _isOnline;
    private long? _lastSeenSeconds;
    private IReadOnlyList<string>? _groupParticipantNames;

    public event EventHandler<string>? HeaderSubtitleChanged;

    public ConversationView()
    {
        InitializeComponent();
        MessagesListView.ItemsSource = _timelineRows;
        Unloaded += (_, _) => ClearChat();
        ActualThemeChanged += (_, _) =>
        {
            if (_session is not null && _activeChat is not null)
            {
                _ = ReloadMessagesAsync(_session, _activeChat, scrollToTarget: false, _loadCts?.Token ?? CancellationToken.None);
            }
        };
    }

    public async Task OpenChatAsync(OnboardingSessionController? session, ChatRowPresentation? chat, string? draftText = null)
    {
        if (chat is null || session is null)
        {
            ClearChat();
            return;
        }

        bool isSameChat = _activeChat is not null && string.Equals(_activeChat.ChatJid, chat.ChatJid, StringComparison.Ordinal);
        if (!isSameChat && _session is not null && _activeChat is not null)
        {
            SavePendingDraftAndClearPresence(_session, _activeChat.ChatJid);
        }

        BindSession(session);
        _activeChat = chat;

        if (!isSameChat)
        {
            _initialUnreadCount = chat.UnreadCount;
            _loadedLimit = InitialMessageLoadLimit;
            _hasMoreOlderMessages = false;
            _isLoadingOlder = false;
            _isInitialScrollPending = true;
            _scrollGeneration++;
            _scrolledUpUnreadCount = 0;
            UpdateScrollToBottomFab();
            CloseChatSearch();
            _chatActivity = null;
            _typingParticipantName = null;
            _typingExpiryTimer?.Stop();
            _isOnline = null;
            _lastSeenSeconds = null;
            _groupParticipantNames = null;
            _activeChatAliases.Clear();
            _activeChatAliases.Add(chat.ChatJid);
            _timelineRows.Clear();
            EmptyConversationPanel.Visibility = Visibility.Collapsed;
            LoadingRing.IsActive = true;
            LoadingRing.Visibility = Visibility.Visible;
            SetReplyTarget(null);
            SendErrorBar.IsOpen = false;
            _isSending = false;
            _sendGeneration++;
            _savedInitialDraft = string.IsNullOrWhiteSpace(draftText) ? null : draftText;
            SetComposerTextSilently(_savedInitialDraft ?? string.Empty);
        }

        _loadCts?.Cancel();
        _loadCts?.Dispose();
        var cts = new CancellationTokenSource();
        _loadCts = cts;
        CancellationToken ct = cts.Token;

        try
        {
            if (!isSameChat)
            {
                IReadOnlySet<string> aliases = await session.GetChatJidAliasesAsync(chat.ChatJid, ct).ConfigureAwait(true);
                ct.ThrowIfCancellationRequested();
                foreach (string alias in aliases)
                {
                    _activeChatAliases.Add(alias);
                }
                _ = session.SubscribeChatPresenceAsync(chat.ChatJid, ct);
                if (chat.IsGroup)
                {
                    _ = LoadGroupParticipantsAsync(session, chat.ChatJid, ct);
                }
            }

            await ReloadMessagesAsync(session, chat, scrollToTarget: !isSameChat, ct).ConfigureAwait(true);

            if (!ct.IsCancellationRequested && chat.UnreadCount > 0)
            {
                await session.MarkChatOpenedAndReadAsync(chat.ChatJid, chat.UnreadCount, ct).ConfigureAwait(true);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (!ct.IsCancellationRequested)
            {
                LoadingRing.IsActive = false;
                LoadingRing.Visibility = Visibility.Collapsed;
            }
        }
    }

    public void ClearChat()
    {
        if (_session is not null && _activeChat is not null)
        {
            SavePendingDraftAndClearPresence(_session, _activeChat.ChatJid);
        }

        _reloadCts?.Cancel();
        _reloadCts?.Dispose();
        _reloadCts = null;
        _chatSearchCts?.Cancel();
        _chatSearchCts?.Dispose();
        _chatSearchCts = null;
        _jumpCts?.Cancel();
        _jumpCts?.Dispose();
        _jumpCts = null;
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = null;
        _typingExpiryTimer?.Stop();
        StopOutboundPresenceTimers();
        _isOutboundComposing = false;
        _loadedLimit = InitialMessageLoadLimit;
        _hasMoreOlderMessages = false;
        _isLoadingOlder = false;
        _isInitialScrollPending = false;
        _scrollGeneration++;
        _scrolledUpUnreadCount = 0;
        UpdateScrollToBottomFab();
        CloseChatSearch();
        _activeChat = null;
        _activeChatAliases.Clear();
        _initialUnreadCount = 0;
        _chatActivity = null;
        _typingParticipantName = null;
        _isOnline = null;
        _lastSeenSeconds = null;
        _groupParticipantNames = null;
        _savedInitialDraft = null;
        SetReplyTarget(null);
        SetComposerTextSilently(string.Empty);
        SendErrorBar.IsOpen = false;
        _isSending = false;
        _sendGeneration++;
        _timelineRows.Clear();
        LoadingRing.IsActive = false;
        LoadingRing.Visibility = Visibility.Collapsed;
        EmptyConversationPanel.Visibility = Visibility.Collapsed;
        UnbindSession();
    }

    private void BindSession(OnboardingSessionController session)
    {
        if (ReferenceEquals(_session, session))
        {
            return;
        }

        UnbindSession();
        _session = session;
        _session.MessageReceived += OnSessionMessageReceived;
        _session.ReceiptUpdated += OnSessionReceiptUpdated;
        _session.MessageAddOnUpdated += OnSessionMessageAddOnUpdated;
        _session.ChatStateUpdated += OnSessionChatStateUpdated;
        _session.PresenceUpdated += OnSessionPresenceUpdated;
    }

    private void UnbindSession()
    {
        if (_session is null)
        {
            return;
        }

        _session.MessageReceived -= OnSessionMessageReceived;
        _session.ReceiptUpdated -= OnSessionReceiptUpdated;
        _session.MessageAddOnUpdated -= OnSessionMessageAddOnUpdated;
        _session.ChatStateUpdated -= OnSessionChatStateUpdated;
        _session.PresenceUpdated -= OnSessionPresenceUpdated;
        _session = null;
    }

    private async Task ReloadMessagesAsync(
        OnboardingSessionController session,
        ChatRowPresentation chat,
        bool scrollToTarget,
        CancellationToken outerCt)
    {
        _reloadCts?.Cancel();
        _reloadCts?.Dispose();
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
        _reloadCts = linkedCts;
        CancellationToken ct = linkedCts.Token;

        try
        {
            IReadOnlyList<MessageRecord> newestFirst = await session.GetChatMessagesAsync(
                chat.ChatJid,
                beforeTimestamp: null,
                limit: _loadedLimit,
                ct: ct).ConfigureAwait(true);

            if (ct.IsCancellationRequested)
            {
                return;
            }

            _hasMoreOlderMessages = newestFirst.Count >= _loadedLimit;
            await ResolveMessageParticipantNamesAsync(session, newestFirst, ct).ConfigureAwait(true);
            if (ct.IsCancellationRequested)
            {
                return;
            }

            IReadOnlySet<string> ownAliases = session.GetOwnJidAliases();
            IReadOnlyList<ConversationTimelineEntry> entries = ConversationCoordinator.BuildTimelineEntries(
                newestFirst,
                chat.IsGroup,
                _initialUnreadCount,
                DateTimeOffset.Now,
                jid => jid is not null && _resolvedNames.TryGetValue(jid, out string? name) ? name : null,
                ownAliases: ownAliases);

            bool isDarkTheme = ActualTheme != ElementTheme.Light;
            var desired = new List<TimelineRowBase>(entries.Count);
            TimelineRowBase? unreadRow = null;
            foreach (ConversationTimelineEntry entry in entries)
            {
                TimelineRowBase row = entry switch
                {
                    DateDividerEntry d => new TimelineDateRow(d.Date, d.Label),
                    UnreadDividerEntry u => unreadRow = new TimelineUnreadRow(u.UnreadCount, u.Label),
                    SystemMessageEntry s => new TimelineSystemRow(s.MessageId, s.Text),
                    MessageBubbleEntry b => new TimelineBubbleRow(b.Presentation, isDarkTheme),
                    _ => throw new InvalidOperationException("Unsupported timeline entry.")
                };
                desired.Add(row);
            }

            ConversationCoordinator.ReconcileTimelineRows(
                _timelineRows,
                desired,
                static r => r.Key,
                static (a, b) => a.ContentEquals(b));

            EnsureListScrollViewerAttached();
            EmptyConversationPanel.Visibility = _timelineRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            EmitHeaderSubtitle();
            AppDiagnostics.WriteLine(
                $"[ui:scroll] reload chat={chat.ChatJid} rows={_timelineRows.Count} scrollToTarget={scrollToTarget} hasMore={_hasMoreOlderMessages} sv={_listScrollViewer is not null} offset={_listScrollViewer?.VerticalOffset ?? -1:F0} max={_listScrollViewer?.ScrollableHeight ?? -1:F0}");

            if (scrollToTarget && _timelineRows.Count > 0)
            {
                TimelineRowBase target = unreadRow ?? _timelineRows[^1];
                bool isBottomTarget = unreadRow is null;
                _isInitialScrollPending = true;
                int gen = ++_scrollGeneration;
                _ = ScrollToTargetAfterLayoutAsync(target, isBottomTarget, chat.ChatJid, gen);
            }
            else if (!scrollToTarget)
            {
                UpdateScrollToBottomFab();
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (ReferenceEquals(_reloadCts, linkedCts))
            {
                _reloadCts = null;
            }
        }
    }

    private async Task ResolveMessageParticipantNamesAsync(
        OnboardingSessionController session,
        IReadOnlyList<MessageRecord> messages,
        CancellationToken ct)
    {
        var unknownJids = new HashSet<string>(StringComparer.Ordinal);
        foreach (MessageRecord msg in messages)
        {
            if (!msg.FromMe && !string.IsNullOrWhiteSpace(msg.SenderJid) && !_resolvedNames.ContainsKey(msg.SenderJid))
            {
                unknownJids.Add(msg.SenderJid);
            }
            if (!string.IsNullOrWhiteSpace(msg.QuotedSenderJid) && !_resolvedNames.ContainsKey(msg.QuotedSenderJid))
            {
                unknownJids.Add(msg.QuotedSenderJid);
            }
        }

        foreach (string jid in unknownJids)
        {
            ct.ThrowIfCancellationRequested();
            ContactRecord? contact = await session.GetContactAsync(jid, ct).ConfigureAwait(true);
            string? resolved = !string.IsNullOrWhiteSpace(contact?.Name)
                ? contact.Name
                : (!string.IsNullOrWhiteSpace(contact?.Pushname) ? contact.Pushname : null);
            if (!string.IsNullOrWhiteSpace(resolved))
            {
                _resolvedNames[jid] = resolved;
            }
        }
    }

    private async Task LoadGroupParticipantsAsync(OnboardingSessionController session, string groupJid, CancellationToken ct)
    {
        try
        {
            GroupMetadata? metadata = await session.GetGroupMetadataAsync(groupJid, refreshFromServer: false, ct: ct).ConfigureAwait(true);
            if (ct.IsCancellationRequested || metadata is null)
            {
                return;
            }

            var names = new List<string>(metadata.Participants.Count);
            foreach (GroupParticipantInfo participant in metadata.Participants.Take(8))
            {
                ct.ThrowIfCancellationRequested();
                string bare = participant.Jid.ToNonAdString();
                if (!_resolvedNames.TryGetValue(bare, out string? name))
                {
                    ContactRecord? contact = await session.GetContactAsync(bare, ct).ConfigureAwait(true);
                    name = !string.IsNullOrWhiteSpace(contact?.Name)
                        ? contact.Name
                        : (!string.IsNullOrWhiteSpace(contact?.Pushname)
                            ? contact.Pushname
                            : ChatListCoordinator.FormatDisplayName(bare, null));
                    _resolvedNames[bare] = name;
                }
                names.Add(name);
            }

            if (!ct.IsCancellationRequested && string.Equals(_activeChat?.ChatJid, groupJid, StringComparison.Ordinal))
            {
                _groupParticipantNames = names;
                EmitHeaderSubtitle();
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private bool MatchesActiveChat(string? jid) =>
        !string.IsNullOrEmpty(jid) && _activeChatAliases.Contains(jid);

    private void OnSessionMessageReceived(object? sender, MessageReceivedEvent evt)
    {
        if (_session is null || _activeChat is null || !MatchesActiveChat(evt.Message.RemoteJid))
        {
            return;
        }

        _initialUnreadCount = 0;
        bool nearBottom = IsNearBottom();
        bool shouldScroll = nearBottom || evt.Message.FromMe;
        if (!shouldScroll)
        {
            _scrolledUpUnreadCount++;
            UpdateScrollToBottomFab();
        }

        CancellationToken ct = _loadCts?.Token ?? CancellationToken.None;
        _ = ReloadMessagesAsync(_session, _activeChat, scrollToTarget: shouldScroll, ct);
        if (!evt.Message.FromMe && nearBottom)
        {
            _ = _session.MarkChatOpenedAndReadAsync(_activeChat.ChatJid, 1, ct);
        }
    }

    private void OnSessionReceiptUpdated(object? sender, ReceiptReceivedEvent evt)
    {
        if (_session is null || _activeChat is null || !MatchesActiveChat(evt.ChatJid))
        {
            return;
        }

        CancellationToken ct = _loadCts?.Token ?? CancellationToken.None;
        _ = ReloadMessagesAsync(_session, _activeChat, scrollToTarget: false, ct);
    }

    private void OnSessionMessageAddOnUpdated(object? sender, MessageAddOnEvent evt)
    {
        if (_session is null || _activeChat is null || !MatchesActiveChat(evt.ChatJid))
        {
            return;
        }

        CancellationToken ct = _loadCts?.Token ?? CancellationToken.None;
        _ = ReloadMessagesAsync(_session, _activeChat, scrollToTarget: false, ct);
    }

    private void OnSessionChatStateUpdated(object? sender, ChatStateEvent evt)
    {
        if (_activeChat is null || !MatchesActiveChat(evt.ChatJid))
        {
            return;
        }

        bool isCleared = string.Equals(evt.Activity, "idle", StringComparison.Ordinal)
            || string.Equals(evt.Activity, "paused", StringComparison.Ordinal);
        if (isCleared)
        {
            _chatActivity = null;
            _typingParticipantName = null;
            _typingExpiryTimer?.Stop();
            EmitHeaderSubtitle();
            return;
        }

        _chatActivity = evt.Activity;
        _typingParticipantName = !string.IsNullOrWhiteSpace(evt.ParticipantJid)
            ? (_resolvedNames.TryGetValue(evt.ParticipantJid, out string? n)
                ? n
                : ChatListCoordinator.FormatDisplayName(evt.ParticipantJid, null))
            : null;
        EmitHeaderSubtitle();
        EnsureTypingExpiryTimer();
    }

    private void EnsureTypingExpiryTimer()
    {
        if (_typingExpiryTimer is null)
        {
            _typingExpiryTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
            _typingExpiryTimer.Tick += (_, _) =>
            {
                _typingExpiryTimer?.Stop();
                _chatActivity = null;
                _typingParticipantName = null;
                EmitHeaderSubtitle();
            };
        }

        _typingExpiryTimer.Stop();
        _typingExpiryTimer.Start();
    }

    private void OnSessionPresenceUpdated(object? sender, PresenceUpdateEvent evt)
    {
        if (_activeChat is null || _activeChat.IsGroup || !MatchesActiveChat(evt.UserJid))
        {
            return;
        }

        _isOnline = evt.Available;
        _lastSeenSeconds = evt.LastSeenSeconds;
        EmitHeaderSubtitle();
    }

    private void EmitHeaderSubtitle()
    {
        if (_activeChat is null)
        {
            return;
        }

        string subtitle = ConversationCoordinator.FormatHeaderSubtitle(
            _activeChat.IsGroup,
            _chatActivity,
            _typingParticipantName,
            _isOnline,
            _lastSeenSeconds,
            _groupParticipantNames,
            DateTimeOffset.Now);
        HeaderSubtitleChanged?.Invoke(this, subtitle);
    }

    private void SetComposerTextSilently(string text)
    {
        _suppressComposerEvents = true;
        try
        {
            ComposerTextBox.Text = text;
            SendButton.IsEnabled = !_isSending && !string.IsNullOrWhiteSpace(text);
        }
        finally
        {
            _suppressComposerEvents = false;
        }
    }

    private void SetReplyTarget(MessageBubblePresentation? target)
    {
        _replyTarget = target;
        if (target is null)
        {
            ReplyBanner.Visibility = Visibility.Collapsed;
            ReplySenderText.Text = string.Empty;
            ReplyPreviewText.Text = string.Empty;
            return;
        }

        ReplySenderText.Text = target.FromMe
            ? "You"
            : (target.AuthorName ?? (_activeChat?.DisplayName ?? "Message"));
        ReplyPreviewText.Text = target.DisplayText;
        ReplyBanner.Visibility = Visibility.Visible;
        _ = ComposerTextBox.Focus(FocusState.Programmatic);
    }

    private void CancelReplyButton_Click(object sender, RoutedEventArgs e)
    {
        SetReplyTarget(null);
    }

    private static readonly string[] QuickReactionEmojis = ["👍", "❤️", "😂", "😮", "😢", "🙏"];

    private void Bubble_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (sender is not FrameworkElement element || element.DataContext is not TimelineBubbleRow row || _session is null || _activeChat is null)
        {
            return;
        }

        MessageBubblePresentation p = row.Presentation;
        OnboardingSessionController session = _session;
        ChatRowPresentation chat = _activeChat;
        var menu = new MenuFlyout();

        if (!p.IsRevoked)
        {
            var replyItem = new MenuFlyoutItem
            {
                Text = "Reply",
                Icon = new FontIcon { Glyph = "\uE97A" }
            };
            replyItem.Click += (_, _) => SetReplyTarget(p);
            menu.Items.Add(replyItem);

            var reactSub = new MenuFlyoutSubItem
            {
                Text = "React",
                Icon = new FontIcon { Glyph = "\uE76E" }
            };
            foreach (string emoji in QuickReactionEmojis)
            {
                bool alreadyMine = p.Reactions.Any(r => r.IncludesMe && string.Equals(r.Emoji, emoji, StringComparison.Ordinal));
                var rxItem = new MenuFlyoutItem
                {
                    Text = alreadyMine ? $"{emoji}  (Remove)" : emoji
                };
                string nextEmoji = alreadyMine ? string.Empty : emoji;
                rxItem.Click += (_, _) => _ = ExecuteBubbleActionAsync(session, chat, () => session.SendReactionAsync(chat.ChatJid, p.Source, nextEmoji));
                reactSub.Items.Add(rxItem);
            }
            menu.Items.Add(reactSub);

            if (!string.IsNullOrWhiteSpace(p.Source.Text))
            {
                var copyItem = new MenuFlyoutItem
                {
                    Text = "Copy",
                    Icon = new FontIcon { Glyph = "\uE8C8" }
                };
                string textToCopy = p.Source.Text;
                copyItem.Click += (_, _) =>
                {
                    var pkg = new DataPackage();
                    pkg.SetText(textToCopy);
                    Clipboard.SetContent(pkg);
                };
                menu.Items.Add(copyItem);
            }

            var starItem = new MenuFlyoutItem
            {
                Text = p.IsStarred ? "Unstar" : "Star",
                Icon = new FontIcon { Glyph = p.IsStarred ? "\uE734" : "\uE735" }
            };
            starItem.Click += (_, _) => _ = ExecuteBubbleActionAsync(session, chat, () => session.SetMessageStarredAsync(chat.ChatJid, p.Source, !p.IsStarred));
            menu.Items.Add(starItem);

            long nowSec = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            bool notPending = p.Source.Status != MessageStatus.Pending;
            if (p.FromMe && notPending && p.Type == MessageType.Text && nowSec - unchecked((long)p.Timestamp) <= 900)
            {
                var editItem = new MenuFlyoutItem
                {
                    Text = "Edit",
                    Icon = new FontIcon { Glyph = "\uE70F" }
                };
                editItem.Click += (_, _) => _ = PromptAndEditMessageAsync(session, chat, p);
                menu.Items.Add(editItem);
            }

            menu.Items.Add(new MenuFlyoutSeparator());
        }

        var deleteForMeItem = new MenuFlyoutItem
        {
            Text = "Delete for me",
            Icon = new FontIcon { Glyph = "\uE74D" }
        };
        deleteForMeItem.Click += (_, _) => _ = ExecuteBubbleActionAsync(session, chat, () => session.DeleteMessageForMeAsync(chat.ChatJid, p.Source));
        menu.Items.Add(deleteForMeItem);

        long ageSec = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - unchecked((long)p.Timestamp);
        if (p.FromMe && !p.IsRevoked && p.Source.Status != MessageStatus.Pending && ageSec <= 216_000)
        {
            var deleteForEveryoneItem = new MenuFlyoutItem
            {
                Text = "Delete for everyone",
                Icon = new FontIcon { Glyph = "\uE74D" }
            };
            deleteForEveryoneItem.Click += (_, _) => _ = PromptAndRevokeMessageAsync(session, chat, p);
            menu.Items.Add(deleteForEveryoneItem);
        }

        menu.ShowAt(element, e.GetPosition(element));
        e.Handled = true;
    }

    private async Task ExecuteBubbleActionAsync(
        OnboardingSessionController session,
        ChatRowPresentation chat,
        Func<Task<(bool Success, string? ErrorMessage)>> action)
    {
        (bool success, string? error) = await action().ConfigureAwait(true);
        bool stillSameChat = string.Equals(_activeChat?.ChatJid, chat.ChatJid, StringComparison.Ordinal);
        if (!success)
        {
            if (stillSameChat)
            {
                SendErrorBar.Message = error ?? "Action failed.";
                SendErrorBar.IsOpen = true;
            }
            return;
        }

        if (stillSameChat)
        {
            await ReloadMessagesAsync(session, chat, scrollToTarget: false, _loadCts?.Token ?? CancellationToken.None).ConfigureAwait(true);
        }
    }

    private async Task PromptAndEditMessageAsync(
        OnboardingSessionController session,
        ChatRowPresentation chat,
        MessageBubblePresentation target)
    {
        if (XamlRoot is null)
        {
            return;
        }

        var editBox = new TextBox
        {
            Text = target.Source.Text ?? target.DisplayText,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MaxHeight = 160
        };
        editBox.SelectionStart = editBox.Text.Length;

        var dialog = new ContentDialog
        {
            Title = "Edit message",
            Content = editBox,
            PrimaryButtonText = "Save",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };

        ContentDialogResult result = await dialog.ShowAsync();
        if (result != ContentDialogResult.Primary)
        {
            return;
        }

        string updated = (editBox.Text ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(updated) || string.Equals(updated, target.Source.Text, StringComparison.Ordinal))
        {
            return;
        }

        await ExecuteBubbleActionAsync(session, chat, () => session.EditTextMessageAsync(chat.ChatJid, target.Source, updated)).ConfigureAwait(true);
    }

    private async Task PromptAndRevokeMessageAsync(
        OnboardingSessionController session,
        ChatRowPresentation chat,
        MessageBubblePresentation target)
    {
        if (XamlRoot is null)
        {
            return;
        }

        var dialog = new ContentDialog
        {
            Title = "Delete for everyone?",
            Content = "This message will be deleted for all participants in this chat.",
            PrimaryButtonText = "Delete for everyone",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        await ExecuteBubbleActionAsync(session, chat, () => session.RevokeMessageAsync(chat.ChatJid, target.Source)).ConfigureAwait(true);
    }

    private void ComposerTextBox_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter)
        {
            return;
        }

        bool shiftDown = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down);
        bool ctrlDown = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);
        bool altDown = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu).HasFlag(CoreVirtualKeyStates.Down);
        if (!shiftDown && !ctrlDown && !altDown)
        {
            e.Handled = true;
            _ = SendCurrentMessageAsync();
        }
    }

    private void ComposerTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        string text = ComposerTextBox.Text ?? string.Empty;
        SendButton.IsEnabled = !_isSending && !string.IsNullOrWhiteSpace(text);

        if (_suppressComposerEvents || _session is null || _activeChat is null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            StopOutboundPresenceIfComposing(_session, _activeChat.ChatJid);
            return;
        }

        NotifyOutboundTyping(_session, _activeChat.ChatJid);
    }

    private void SendButton_Click(object sender, RoutedEventArgs e)
    {
        _ = SendCurrentMessageAsync();
    }

    private async Task SendCurrentMessageAsync()
    {
        if (_isSending || _session is null || _activeChat is null)
        {
            return;
        }

        string text = (ComposerTextBox.Text ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        OnboardingSessionController session = _session;
        ChatRowPresentation chat = _activeChat;
        MessageBubblePresentation? replyTarget = _replyTarget;
        MessageRecord? quoted = replyTarget?.Source;

        _isSending = true;
        int mySendGen = ++_sendGeneration;
        SendErrorBar.IsOpen = false;
        SetComposerTextSilently(string.Empty);
        SetReplyTarget(null);
        StopOutboundPresenceIfComposing(session, chat.ChatJid);

        try
        {
            (bool success, string? _, string? error) = await session.SendTextMessageAsync(chat.ChatJid, text, quoted).ConfigureAwait(true);
            bool stillSameChat = string.Equals(_activeChat?.ChatJid, chat.ChatJid, StringComparison.Ordinal);
            if (!success)
            {
                if (stillSameChat)
                {
                    SendErrorBar.Message = error ?? "Failed to send message.";
                    SendErrorBar.IsOpen = true;
                    if (string.IsNullOrEmpty(ComposerTextBox.Text))
                    {
                        SetComposerTextSilently(text);
                        if (replyTarget is not null)
                        {
                            SetReplyTarget(replyTarget);
                        }
                    }
                }
                return;
            }

            if (stillSameChat)
            {
                _savedInitialDraft = null;
                await ReloadMessagesAsync(session, chat, scrollToTarget: true, _loadCts?.Token ?? CancellationToken.None).ConfigureAwait(true);
            }
        }
        finally
        {
            if (_sendGeneration == mySendGen)
            {
                _isSending = false;
                SendButton.IsEnabled = !string.IsNullOrWhiteSpace(ComposerTextBox.Text);
            }
        }
    }

    private void NotifyOutboundTyping(OnboardingSessionController session, string chatJid)
    {
        if (!_isOutboundComposing)
        {
            _isOutboundComposing = true;
            _ = session.SendChatStateAsync(chatJid, ChatActivity.Typing);
            EnsureOutboundResendTimer();
        }

        EnsureOutboundIdleTimer();
    }

    private void StopOutboundPresenceIfComposing(OnboardingSessionController session, string chatJid)
    {
        StopOutboundPresenceTimers();
        if (_isOutboundComposing)
        {
            _isOutboundComposing = false;
            _ = session.SendChatStateAsync(chatJid, ChatActivity.Idle);
        }
    }

    private void SavePendingDraftAndClearPresence(OnboardingSessionController session, string chatJid)
    {
        StopOutboundPresenceIfComposing(session, chatJid);
        string currentText = ComposerTextBox.Text ?? string.Empty;
        string? normalized = string.IsNullOrWhiteSpace(currentText) ? null : currentText;
        if (!string.Equals(normalized, _savedInitialDraft, StringComparison.Ordinal))
        {
            _ = session.SaveDraftAsync(chatJid, normalized);
        }
    }

    private void EnsureOutboundIdleTimer()
    {
        if (_outboundIdleTimer is null)
        {
            _outboundIdleTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(OutboundIdleDelayMs) };
            _outboundIdleTimer.Tick += (_, _) =>
            {
                _outboundIdleTimer?.Stop();
                if (_session is not null && _activeChat is not null)
                {
                    StopOutboundPresenceIfComposing(_session, _activeChat.ChatJid);
                }
            };
        }

        _outboundIdleTimer.Stop();
        _outboundIdleTimer.Start();
    }

    private void EnsureOutboundResendTimer()
    {
        if (_outboundResendTimer is null)
        {
            _outboundResendTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(OutboundComposingResendMs) };
            _outboundResendTimer.Tick += (_, _) =>
            {
                if (_isOutboundComposing && _session is not null && _activeChat is not null)
                {
                    _ = _session.SendChatStateAsync(_activeChat.ChatJid, ChatActivity.Typing);
                }
                else
                {
                    _outboundResendTimer?.Stop();
                }
            };
        }

        _outboundResendTimer.Stop();
        _outboundResendTimer.Start();
    }

    private void StopOutboundPresenceTimers()
    {
        _outboundIdleTimer?.Stop();
        _outboundResendTimer?.Stop();
    }

    private void MessagesListView_Loaded(object sender, RoutedEventArgs e)
    {
        EnsureListScrollViewerAttached();
    }

    private void EnsureListScrollViewerAttached()
    {
        if (_listScrollViewer is not null)
        {
            return;
        }

        _listScrollViewer = FindDescendantScrollViewer(MessagesListView);
        if (_listScrollViewer is not null)
        {
            _listScrollViewer.ViewChanged += ListScrollViewer_ViewChanged;
            UpdateScrollToBottomFab();
        }
    }

    private async Task ScrollToTargetAfterLayoutAsync(TimelineRowBase target, bool isBottomTarget, string chatJid, int generation)
    {
        try
        {
            for (int pass = 0; pass < 3; pass++)
            {
                if (generation != _scrollGeneration || !string.Equals(_activeChat?.ChatJid, chatJid, StringComparison.Ordinal))
                {
                    return;
                }

                await Task.Yield();
                if (generation != _scrollGeneration || !string.Equals(_activeChat?.ChatJid, chatJid, StringComparison.Ordinal))
                {
                    return;
                }

                EnsureListScrollViewerAttached();
                MessagesListView.UpdateLayout();

                if (isBottomTarget)
                {
                    if (_timelineRows.Count > 0)
                    {
                        MessagesListView.ScrollIntoView(_timelineRows[^1], ScrollIntoViewAlignment.Default);
                    }

                    if (_listScrollViewer is not null)
                    {
                        _listScrollViewer.ChangeView(null, _listScrollViewer.ScrollableHeight, null, disableAnimation: true);
                    }
                }
                else if (pass == 0)
                {
                    MessagesListView.ScrollIntoView(target, ScrollIntoViewAlignment.Leading);
                    break;
                }

                if (_listScrollViewer is not null && IsNearBottom())
                {
                    break;
                }

                await Task.Delay(40).ConfigureAwait(true);
            }

            if (generation == _scrollGeneration)
            {
                AppDiagnostics.WriteLine(
                    $"[ui:scroll] settled chat={chatJid} bottom={isBottomTarget} sv={_listScrollViewer is not null} offset={_listScrollViewer?.VerticalOffset ?? -1:F0} max={_listScrollViewer?.ScrollableHeight ?? -1:F0} vp={_listScrollViewer?.ViewportHeight ?? -1:F0}");
                _isInitialScrollPending = false;
                UpdateScrollToBottomFab();
            }
        }
        catch (Exception ex)
        {
            AppDiagnostics.WriteLine($"[ui:scroll] error chat={chatJid} {ex.GetType().Name}: {ex.Message}");
            if (generation == _scrollGeneration)
            {
                _isInitialScrollPending = false;
            }
        }
    }

    private static ScrollViewer? FindDescendantScrollViewer(DependencyObject root)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is ScrollViewer sv)
            {
                return sv;
            }

            ScrollViewer? nested = FindDescendantScrollViewer(child);
            if (nested is not null)
            {
                return nested;
            }
        }
        return null;
    }

    private bool IsNearBottom()
    {
        if (_listScrollViewer is null)
        {
            return true;
        }

        return _listScrollViewer.ScrollableHeight - _listScrollViewer.VerticalOffset <= 120;
    }

    private void UpdateScrollToBottomFab()
    {
        bool show = !IsNearBottom() && _timelineRows.Count > 0;
        ScrollToBottomButton.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        ScrolledUnreadBadge.Value = _scrolledUpUnreadCount;
        ScrolledUnreadBadge.Visibility = show && _scrolledUpUnreadCount > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ListScrollViewer_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (IsNearBottom())
        {
            if (_scrolledUpUnreadCount > 0 && _session is not null && _activeChat is not null)
            {
                uint toMark = (uint)_scrolledUpUnreadCount;
                _scrolledUpUnreadCount = 0;
                _ = _session.MarkChatOpenedAndReadAsync(_activeChat.ChatJid, toMark, _loadCts?.Token ?? CancellationToken.None);
            }
        }
        UpdateScrollToBottomFab();

        if (!e.IsIntermediate
            && !_isInitialScrollPending
            && _listScrollViewer is not null
            && _listScrollViewer.VerticalOffset <= 60
            && _hasMoreOlderMessages
            && !_isLoadingOlder
            && _session is not null
            && _activeChat is not null)
        {
            _ = LoadOlderMessagesAsync(_session, _activeChat);
        }
    }

    private async Task LoadOlderMessagesAsync(OnboardingSessionController session, ChatRowPresentation chat)
    {
        _isLoadingOlder = true;
        try
        {
            _loadedLimit += MessagePageIncrement;
            await ReloadMessagesAsync(session, chat, scrollToTarget: false, _loadCts?.Token ?? CancellationToken.None).ConfigureAwait(true);
        }
        finally
        {
            if (string.Equals(_activeChat?.ChatJid, chat.ChatJid, StringComparison.Ordinal))
            {
                _isLoadingOlder = false;
            }
        }
    }

    private void ScrollToBottomButton_Click(object sender, RoutedEventArgs e)
    {
        if (_timelineRows.Count == 0)
        {
            return;
        }

        if (_scrolledUpUnreadCount > 0 && _session is not null && _activeChat is not null)
        {
            uint toMark = (uint)_scrolledUpUnreadCount;
            _scrolledUpUnreadCount = 0;
            _ = _session.MarkChatOpenedAndReadAsync(_activeChat.ChatJid, toMark, _loadCts?.Token ?? CancellationToken.None);
        }

        MessagesListView.ScrollIntoView(_timelineRows[^1], ScrollIntoViewAlignment.Default);
        if (_listScrollViewer is not null)
        {
            _listScrollViewer.ChangeView(null, _listScrollViewer.ScrollableHeight, null, disableAnimation: false);
        }
        UpdateScrollToBottomFab();
    }

    private void QuotedBubble_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is not FrameworkElement element || element.DataContext is not TimelineBubbleRow row)
        {
            return;
        }

        string? quotedId = row.Presentation.QuotedMessageId;
        if (string.IsNullOrEmpty(quotedId))
        {
            return;
        }

        e.Handled = true;
        _ = JumpToMessageByIdAsync(quotedId, _loadCts?.Token ?? CancellationToken.None);
    }

    public void ToggleSearchInChat()
    {
        if (SearchInChatBar.Visibility == Visibility.Visible)
        {
            CloseChatSearch();
        }
        else
        {
            SearchInChatBar.Visibility = Visibility.Visible;
            _ = ChatSearchBox.Focus(FocusState.Programmatic);
        }
    }

    private void CloseChatSearch()
    {
        _chatSearchCts?.Cancel();
        _chatSearchCts?.Dispose();
        _chatSearchCts = null;
        _jumpCts?.Cancel();
        _jumpCts?.Dispose();
        _jumpCts = null;
        _searchMatches = [];
        _searchMatchIndex = -1;
        SearchInChatBar.Visibility = Visibility.Collapsed;
        ChatSearchBox.Text = string.Empty;
        ChatSearchStatusText.Text = string.Empty;
        ChatSearchPrevButton.IsEnabled = false;
        ChatSearchNextButton.IsEnabled = false;
    }

    private void CloseChatSearchButton_Click(object sender, RoutedEventArgs e)
    {
        CloseChatSearch();
    }

    private void ChatSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _ = RunChatSearchAsync();
    }

    private void ChatSearchBox_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape)
        {
            CloseChatSearch();
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Enter)
        {
            NavigateChatSearchMatch(1);
            e.Handled = true;
        }
    }

    private void ChatSearchPrevButton_Click(object sender, RoutedEventArgs e)
    {
        NavigateChatSearchMatch(1); // Older match (matches are newest-first)
    }

    private void ChatSearchNextButton_Click(object sender, RoutedEventArgs e)
    {
        NavigateChatSearchMatch(-1); // Newer match
    }

    private async Task RunChatSearchAsync()
    {
        _chatSearchCts?.Cancel();
        _chatSearchCts?.Dispose();
        _chatSearchCts = new CancellationTokenSource();
        CancellationToken ct = _chatSearchCts.Token;

        string query = (ChatSearchBox.Text ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(query) || _session is null || _activeChat is null)
        {
            _searchMatches = [];
            _searchMatchIndex = -1;
            ChatSearchStatusText.Text = string.Empty;
            ChatSearchPrevButton.IsEnabled = false;
            ChatSearchNextButton.IsEnabled = false;
            return;
        }

        try
        {
            await Task.Delay(180, ct).ConfigureAwait(true);
            IReadOnlyList<MessageRecord> matches = await _session.SearchChatMessagesAsync(_activeChat.ChatJid, query, limit: 50, ct: ct).ConfigureAwait(true);
            if (ct.IsCancellationRequested)
            {
                return;
            }

            _searchMatches = matches;
            _searchMatchIndex = matches.Count > 0 ? 0 : -1;
            ChatSearchPrevButton.IsEnabled = matches.Count > 1;
            ChatSearchNextButton.IsEnabled = matches.Count > 1;
            if (matches.Count == 0)
            {
                ChatSearchStatusText.Text = "No matches";
                return;
            }

            await JumpToSearchMatchAsync(_searchMatchIndex, ct).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void NavigateChatSearchMatch(int delta)
    {
        if (_searchMatches.Count == 0)
        {
            return;
        }

        _searchMatchIndex = (_searchMatchIndex + delta + _searchMatches.Count) % _searchMatches.Count;
        _ = JumpToSearchMatchAsync(_searchMatchIndex, _chatSearchCts?.Token ?? CancellationToken.None);
    }

    private async Task JumpToSearchMatchAsync(int index, CancellationToken ct)
    {
        if (index < 0 || index >= _searchMatches.Count || _session is null || _activeChat is null)
        {
            return;
        }

        ChatSearchStatusText.Text = $"{index + 1} / {_searchMatches.Count}";
        await JumpToMessageByIdAsync(_searchMatches[index].Id, ct).ConfigureAwait(true);
    }

    private async Task JumpToMessageByIdAsync(string targetId, CancellationToken outerCt)
    {
        if (string.IsNullOrEmpty(targetId) || _session is null || _activeChat is null)
        {
            return;
        }

        _jumpCts?.Cancel();
        _jumpCts?.Dispose();
        _jumpCts = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
        CancellationToken ct = _jumpCts.Token;

        OnboardingSessionController session = _session;
        ChatRowPresentation chat = _activeChat;

        try
        {
            TimelineRowBase? target = FindTimelineRowById(targetId);
            for (int attempt = 0; attempt < 5 && target is null && _hasMoreOlderMessages && !ct.IsCancellationRequested; attempt++)
            {
                _loadedLimit = Math.Max(_loadedLimit + MessagePageIncrement, _loadedLimit * 2);
                await ReloadMessagesAsync(session, chat, scrollToTarget: false, ct).ConfigureAwait(true);
                if (ct.IsCancellationRequested || !string.Equals(_activeChat?.ChatJid, chat.ChatJid, StringComparison.Ordinal))
                {
                    return;
                }

                target = FindTimelineRowById(targetId);
            }

            if (!ct.IsCancellationRequested && target is not null)
            {
                MessagesListView.ScrollIntoView(target, ScrollIntoViewAlignment.Leading);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private TimelineRowBase? FindTimelineRowById(string messageId) =>
        _timelineRows.FirstOrDefault(r =>
            (r is TimelineBubbleRow b && string.Equals(b.Presentation.MessageId, messageId, StringComparison.Ordinal))
            || (r is TimelineSystemRow s && string.Equals(s.MessageId, messageId, StringComparison.Ordinal)));
}
