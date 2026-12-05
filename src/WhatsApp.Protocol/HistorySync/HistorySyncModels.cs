using PbHistorySyncType = global::Whatsapp.HistorySync.Types.HistorySyncType;

namespace WhatsApp.Protocol.HistorySync;

public enum MessageType
{
    Text,
    Image,
    Sticker,
    Video,
    Audio,
    Document,
    Protocol,
    Unknown
}

public enum MessageStatus
{
    Unknown = -1,
    Error = 0,
    Pending = 1,
    ServerAck = 2,
    DeliveryAck = 3,
    Read = 4,
    Played = 5
}

public sealed record LidPnMappingRecord(string PnJid, string LidJid);

public sealed record PushnameRecord(string Id, string Pushname);

public sealed record InlineContactRecord(
    string? PnJid,
    string? LidJid,
    string? FullName,
    string? FirstName,
    string? Username
);

public sealed record ContactRecord(
    string Jid,
    string? Name,
    string? Pushname,
    string? PhoneNumber,
    bool IsAddressBookContact = false,
    string? FirstName = null
);

public sealed record MessageRecord(
    string Id,
    string RemoteJid,
    string? SenderJid,
    bool FromMe,
    ulong Timestamp,
    MessageType Type,
    string? Text,
    string? MimeType = null,
    string? DirectPath = null,
    byte[]? MediaKey = null,
    byte[]? FileHash = null,
    byte[]? FileEncHash = null,
    string? QuotedMessageId = null,
    string? QuotedSenderJid = null,
    string? QuotedText = null,
    long? EditedTimestamp = null,
    bool IsRevoked = false,
    ulong? FileLength = null,
    string? ReactionsJson = null,
    string? InteractiveJson = null,
    bool IsStarred = false,
    MessageStatus Status = MessageStatus.Unknown
);

public sealed record ChatSummary(
    string ChatJid,
    string? Name,
    uint UnreadCount,
    ulong LastMsgTimestamp,
    bool Archived,
    bool Pinned = false,
    long? MuteEndTimestamp = null,
    string? DraftText = null,
    long? DraftTimestampMs = null,
    string? LastMessageText = null,
    MessageType LastMessageType = MessageType.Unknown,
    bool IsFavorite = false,
    bool LastMessageFromMe = false,
    bool LastMessageIsRevoked = false,
    string? FirstName = null,
    bool HasAddressBookName = false,
    string? ColorJid = null,
    bool IsSelfChat = false,
    MessageStatus LastMessageStatus = MessageStatus.Unknown,
    string? LastMessageSenderName = null,
    string? LastReactionEmoji = null,
    string? LastReactionSenderName = null,
    bool LastReactionFromMe = false,
    MessageType LastReactionTargetType = MessageType.Unknown,
    string? LastReactionTargetText = null,
    long PinnedTimestamp = 0,
    uint UnreadMentionCount = 0,
    string? ParentGroupJid = null,
    string? ParentGroupName = null,
    bool IsParentGroup = false
);

public sealed record LabelRecord(
    string LabelId,
    string Name,
    int Color = 0,
    int? PredefinedId = null,
    int? OrderIndex = null,
    bool Deleted = false,
    bool IsActive = true,
    int? Type = null
);

public sealed record HistorySyncChatReaction(
    string MessageId,
    string SenderJid,
    bool FromMe,
    string Emoji,
    long TimestampSeconds
);

public sealed record ConversationRecord(
    string Id,
    string? Name,
    uint UnreadCount,
    ulong LastMsgTimestamp,
    bool Archived,
    IReadOnlyList<MessageRecord> Messages,
    bool Pinned = false,
    long? MuteEndTimestamp = null,
    string? GroupDescription = null,
    string? GroupOwner = null,
    ulong GroupCreation = 0,
    HistorySyncChatReaction? LastReaction = null,
    uint PinnedTimestamp = 0,
    string? ParentGroupJid = null,
    bool IsParentGroup = false,
    uint UnreadMentionCount = 0
);

public sealed record HistorySyncBatch(
    PbHistorySyncType SyncType,
    uint? ChunkOrder,
    uint? Progress,
    IReadOnlyList<LidPnMappingRecord> LidMappings,
    IReadOnlyList<PushnameRecord> Pushnames,
    IReadOnlyList<InlineContactRecord> InlineContacts,
    IReadOnlyList<ConversationRecord> Conversations,
    IReadOnlyList<global::Whatsapp.CallLogRecord>? CallLogRecords = null
);
