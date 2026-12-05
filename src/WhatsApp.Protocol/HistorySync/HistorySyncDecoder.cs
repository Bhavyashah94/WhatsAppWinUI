using System.Text.Encodings.Web;
using System.Text.Json;
using WhatsApp.Protocol.Binary.Stanzas;
using PbHistorySync = global::Whatsapp.HistorySync;
using PbHistorySyncType = global::Whatsapp.HistorySync.Types.HistorySyncType;

namespace WhatsApp.Protocol.HistorySync;

/// <summary>
/// High-throughput decoder for WhatsApp History Sync payloads backed by protoc-generated schemas.
/// </summary>
public static class HistorySyncDecoder
{
    private static readonly JsonSerializerOptions ReactionJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    public static HistorySyncBatch DecodeEncryptedChunk(
        ReadOnlySpan<byte> encChunk,
        ReadOnlySpan<byte> mediaKey,
        uint? chunkOrder = null,
        uint? progress = null,
        ReadOnlySpan<byte> expectedEncSha256 = default)
    {
        byte[] decryptedZlib = HistorySyncCrypto.DecryptHistoryChunk(encChunk, mediaKey, expectedEncSha256);
        byte[] decompressedProto = HistorySyncInflater.Decompress(decryptedZlib);
        return Decode(decompressedProto, chunkOrder, progress);
    }

    public static HistorySyncBatch Decode(
        ReadOnlySpan<byte> decompressedProto,
        uint? chunkOrder = null,
        uint? progress = null)
    {
        if (decompressedProto.IsEmpty)
        {
            return new HistorySyncBatch(
                PbHistorySyncType.InitialBootstrap,
                chunkOrder,
                progress,
                [],
                [],
                [],
                []);
        }

        var sync = PbHistorySync.Parser.ParseFrom(decompressedProto);

        var lidMappings = new List<LidPnMappingRecord>(sync.PhoneNumberToLidMappings.Count);
        var seenLidMappings = new HashSet<string>(StringComparer.Ordinal);
        foreach (var m in sync.PhoneNumberToLidMappings)
        {
            if (!string.IsNullOrEmpty(m.PnJid) && !string.IsNullOrEmpty(m.LidJid) && seenLidMappings.Add(m.LidJid))
            {
                lidMappings.Add(new LidPnMappingRecord(m.PnJid, m.LidJid));
            }
        }

        var pushnames = new List<PushnameRecord>(sync.Pushnames.Count);
        var seenPushnames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var pn in sync.Pushnames)
        {
            if (!string.IsNullOrEmpty(pn.Id))
            {
                pushnames.Add(new PushnameRecord(pn.Id, pn.Pushname_));
                seenPushnames.Add(pn.Id);
            }
        }

        var inlineContacts = new List<InlineContactRecord>(sync.InlineContacts.Count);
        foreach (var c in sync.InlineContacts)
        {
            if (!string.IsNullOrEmpty(c.PnJid) || !string.IsNullOrEmpty(c.LidJid))
            {
                inlineContacts.Add(new InlineContactRecord(
                    c.HasPnJid ? c.PnJid : null,
                    c.HasLidJid ? c.LidJid : null,
                    c.HasFullName ? c.FullName : null,
                    c.HasFirstName ? c.FirstName : null,
                    c.HasUsername ? c.Username : null));

                if (!string.IsNullOrWhiteSpace(c.PnJid)
                    && !string.IsNullOrWhiteSpace(c.LidJid)
                    && seenLidMappings.Add(c.LidJid))
                {
                    lidMappings.Add(new LidPnMappingRecord(c.PnJid, c.LidJid));
                }
            }
        }

        var conversations = new List<ConversationRecord>(sync.Conversations.Count);
        foreach (var conv in sync.Conversations)
        {
            conversations.Add(MapConversation(conv));

            if (!string.IsNullOrWhiteSpace(conv.Id))
            {
                string? convPn = conv.HasPnJid && !string.IsNullOrWhiteSpace(conv.PnJid)
                    ? conv.PnJid
                    : (conv.Id.EndsWith("@s.whatsapp.net", StringComparison.OrdinalIgnoreCase) || conv.Id.EndsWith("@c.us", StringComparison.OrdinalIgnoreCase) ? conv.Id : null);
                string? convLid = conv.HasLidJid && !string.IsNullOrWhiteSpace(conv.LidJid)
                    ? conv.LidJid
                    : (conv.Id.EndsWith("@lid", StringComparison.OrdinalIgnoreCase) ? conv.Id : null);
                if (!string.IsNullOrEmpty(convPn) && !string.IsNullOrEmpty(convLid) && seenLidMappings.Add(convLid))
                {
                    lidMappings.Add(new LidPnMappingRecord(convPn, convLid));
                }
            }

            foreach (var syncMsg in conv.Messages)
            {
                if (syncMsg.Message is not { } wm)
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(conv.Id)
                    && (!conv.HasName || string.IsNullOrWhiteSpace(conv.Name))
                    && wm.HasVerifiedBizName
                    && !string.IsNullOrWhiteSpace(wm.VerifiedBizName)
                    && seenPushnames.Add(conv.Id))
                {
                    pushnames.Add(new PushnameRecord(conv.Id, wm.VerifiedBizName.Trim()));
                }

                bool msgFromMe = wm.Key?.FromMe ?? false;
                if (!msgFromMe && wm.HasPushName && !string.IsNullOrWhiteSpace(wm.PushName))
                {
                    string? senderOrPeer = wm.Key?.HasParticipant == true
                        ? wm.Key.Participant
                        : (wm.HasParticipant ? wm.Participant : (wm.Key?.HasRemoteJid == true ? wm.Key.RemoteJid : conv.Id));
                    if (!string.IsNullOrWhiteSpace(senderOrPeer)
                        && !senderOrPeer.EndsWith("@g.us", StringComparison.OrdinalIgnoreCase)
                        && seenPushnames.Add(senderOrPeer))
                    {
                        pushnames.Add(new PushnameRecord(senderOrPeer, wm.PushName.Trim()));
                    }
                }
            }
        }

        uint? effectiveChunkOrder = chunkOrder ?? (sync.HasChunkOrder ? sync.ChunkOrder : null);
        uint? effectiveProgress = progress ?? (sync.HasProgress ? sync.Progress : null);

        return new HistorySyncBatch(
            sync.SyncType,
            effectiveChunkOrder,
            effectiveProgress,
            lidMappings,
            pushnames,
            inlineContacts,
            conversations,
            sync.CallLogRecords.Count > 0 ? sync.CallLogRecords.Select(static c => c.Clone()).ToArray() : null);
    }

    private static ConversationRecord MapConversation(global::Whatsapp.Conversation conv)
    {
        var messages = new List<MessageRecord>(conv.Messages.Count);
        HistorySyncChatReaction? latestReaction = null;

        foreach (var syncMsg in conv.Messages)
        {
            var webMsg = syncMsg.Message;
            if (webMsg == null) continue;

            string id = webMsg.Key?.HasId == true ? webMsg.Key.Id : Guid.NewGuid().ToString("N");
            string remoteJid = webMsg.Key?.HasRemoteJid == true ? webMsg.Key.RemoteJid : conv.Id;
            string? senderJid = webMsg.Key?.HasParticipant == true
                ? webMsg.Key.Participant
                : (webMsg.HasParticipant ? webMsg.Participant : null);
            bool fromMe = webMsg.Key?.FromMe ?? false;
            ulong timestamp = webMsg.HasMessageTimestamp ? webMsg.MessageTimestamp : 0;

            (MessageRecord mapped, HistorySyncChatReaction? msgLatestReaction) =
                MapWebMessageWithReaction(id, remoteJid, senderJid, fromMe, timestamp, webMsg);
            messages.Add(mapped);

            if (msgLatestReaction is not null
                && !mapped.IsRevoked
                && (latestReaction is null || msgLatestReaction.TimestampSeconds >= latestReaction.TimestampSeconds))
            {
                latestReaction = msgLatestReaction;
            }
        }

        ulong effectiveLastMsgTs = conv.HasLastMsgTimestamp
            ? conv.LastMsgTimestamp
            : (conv.HasConversationTimestamp ? conv.ConversationTimestamp : 0ul);
        foreach (var m in messages)
        {
            if (IsPreviewEligible(m) && m.Timestamp > effectiveLastMsgTs)
            {
                effectiveLastMsgTs = m.Timestamp;
            }
        }

        string? resolvedName = NormalizeConversationName(conv.HasName ? conv.Name : null)
            ?? NormalizeConversationName(conv.HasDisplayName ? conv.DisplayName : null)
            ?? NormalizeConversationName(conv.HasUsername ? conv.Username : null);

        uint unreadCount = conv.HasUnreadCount ? conv.UnreadCount : 0u;
        if (unreadCount == 0 && conv.HasMarkedAsUnread && conv.MarkedAsUnread)
        {
            unreadCount = 1u;
        }

        uint pinnedTs = conv.HasPinned ? conv.Pinned : 0u;
        bool pinned = pinnedTs > 0;
        long? muteEndTimestamp = conv.HasMuteEndTime && conv.MuteEndTime > 0
            ? unchecked((long)conv.MuteEndTime)
            : null;
        string? groupDesc = conv.HasDescription && !string.IsNullOrWhiteSpace(conv.Description) ? conv.Description : null;
        string? groupOwner = conv.HasCreatedBy && !string.IsNullOrWhiteSpace(conv.CreatedBy) ? conv.CreatedBy : null;
        ulong groupCreation = conv.HasCreatedAt ? conv.CreatedAt : 0ul;
        string? parentGroupJid = conv.HasParentGroupId && !string.IsNullOrWhiteSpace(conv.ParentGroupId) ? conv.ParentGroupId : null;
        bool isParentGroup = conv.HasIsParentGroup && conv.IsParentGroup;
        uint unreadMentionCount = conv.HasUnreadMentionCount ? conv.UnreadMentionCount : 0u;

        return new ConversationRecord(
            conv.Id,
            resolvedName,
            unreadCount,
            effectiveLastMsgTs,
            conv.HasArchived && conv.Archived,
            messages,
            pinned,
            muteEndTimestamp,
            groupDesc,
            groupOwner,
            groupCreation,
            latestReaction,
            pinnedTs,
            parentGroupJid,
            isParentGroup,
            unreadMentionCount);
    }

    private static bool IsPreviewEligible(MessageRecord msg)
    {
        if (msg.IsRevoked)
        {
            return true;
        }
        if (msg.Type == MessageType.Protocol)
        {
            return !string.IsNullOrEmpty(msg.Text)
                && (msg.Text.StartsWith("[Voice call", StringComparison.Ordinal)
                    || msg.Text.StartsWith("[Video call", StringComparison.Ordinal));
        }
        return msg.Type != MessageType.Unknown || !string.IsNullOrEmpty(msg.Text);
    }

    private static string? NormalizeConversationName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        string trimmed = value.Trim();
        // Skip privacy-masked phone number placeholders (e.g. "+91∙∙∙∙∙∙∙∙04") so address-book
        // or pushname resolution supplies the real contact display name instead.
        return trimmed.IndexOf('\u2219') >= 0 ? null : trimmed;
    }

    private static (MessageRecord Record, HistorySyncChatReaction? LatestReaction) MapWebMessageWithReaction(
        string id,
        string remoteJid,
        string? senderJid,
        bool fromMe,
        ulong timestamp,
        global::Whatsapp.WebMessageInfo webMsg)
    {
        MessageStatus status = webMsg.HasStatus ? (MessageStatus)(int)webMsg.Status : MessageStatus.Unknown;

        if (webMsg.Message == null && webMsg.HasMessageStubType)
        {
            bool isRevokeStub = IsRevokeStubType(webMsg.MessageStubType);
            string stubName = webMsg.MessageStubType.ToString();
            string stubText = isRevokeStub
                ? "[Message deleted]"
                : (webMsg.MessageStubParameters.Count > 0
                    ? $"[{stubName}] {string.Join(", ", webMsg.MessageStubParameters)}"
                    : $"[{stubName}]");
            return (
                new MessageRecord(id, remoteJid, senderJid, fromMe, timestamp, MessageType.Protocol, stubText, IsRevoked: isRevokeStub, Status: status),
                null);
        }

        var (type, text, mimeType, directPath, mediaKey, fileHash, fileEncHash, fileLength, isRevoked) =
            ClassifyMessage(webMsg.Message);

        if (text is null && webMsg.HasMessageStubType)
        {
            isRevoked = isRevoked || IsRevokeStubType(webMsg.MessageStubType);
            type = MessageType.Protocol;
            string stubName = webMsg.MessageStubType.ToString();
            text = isRevoked
                ? "[Message deleted]"
                : (webMsg.MessageStubParameters.Count > 0
                    ? $"[{stubName}] {string.Join(", ", webMsg.MessageStubParameters)}"
                    : $"[{stubName}]");
        }

        global::Whatsapp.Message? unwrappedMsg = webMsg.Message != null
            ? MessageStanzas.UnwrapClassificationMessage(webMsg.Message)
            : null;
        global::Whatsapp.Message.Types.ProtocolMessage? editPm =
            unwrappedMsg?.ProtocolMessage is { Type: global::Whatsapp.Message.Types.ProtocolMessage.Types.Type.MessageEdit } pm
                ? pm
                : null;
        global::Whatsapp.Message? effectiveMsg = editPm?.EditedMessage ?? unwrappedMsg;

        string? quotedId = null;
        string? quotedSender = null;
        string? quotedText = null;
        if (effectiveMsg != null)
        {
            var ctx = ExtractContextInfo(effectiveMsg);
            if (ctx != null)
            {
                quotedId = ctx.HasStanzaId ? ctx.StanzaId : null;
                quotedSender = ctx.HasParticipant ? ctx.Participant : null;
                if (ctx.QuotedMessage != null)
                {
                    quotedText = ClassifyMessage(ctx.QuotedMessage).Text;
                }
            }
        }

        long? editedTimestamp = editPm != null && editPm.HasTimestampMs
            ? editPm.TimestampMs / 1000L
            : null;

        string? reactionsJson = null;
        HistorySyncChatReaction? latestReaction = null;
        var parsedReactions = new List<(string Reactor, bool ReactorFromMe, string Text, long TimestampMs)>();

        if (webMsg.MessageAddOns.Count > 0)
        {
            foreach (var addOn in webMsg.MessageAddOns)
            {
                if (addOn.MessageAddOnType != global::Whatsapp.MessageAddOn.Types.MessageAddOnType.Reaction
                    || addOn.MessageAddOn_?.ReactionMessage is not { } rxAddOn)
                {
                    continue;
                }

                bool rxFromMe = addOn.MessageAddOnKey?.FromMe == true;
                string reactor = ResolveReactor(addOn.MessageAddOnKey, remoteJid);
                long rxTsMs = rxAddOn.HasSenderTimestampMs && rxAddOn.SenderTimestampMs > 0
                    ? rxAddOn.SenderTimestampMs
                    : (addOn.HasSenderTimestampMs && addOn.SenderTimestampMs > 0
                        ? addOn.SenderTimestampMs
                        : unchecked((long)timestamp) * 1000L);
                string rxText = rxAddOn.HasText ? rxAddOn.Text : string.Empty;
                parsedReactions.Add((reactor, rxFromMe, rxText, rxTsMs));
            }
        }
        else if (webMsg.Reactions.Count > 0)
        {
            foreach (var r in webMsg.Reactions)
            {
                bool rxFromMe = r.Key?.FromMe == true;
                string reactor = ResolveReactor(r.Key, remoteJid);
                long rxTsMs = r.HasSenderTimestampMs && r.SenderTimestampMs > 0
                    ? r.SenderTimestampMs
                    : unchecked((long)timestamp) * 1000L;
                string rxText = r.HasText ? r.Text : string.Empty;
                parsedReactions.Add((reactor, rxFromMe, rxText, rxTsMs));
            }
        }

        if (parsedReactions.Count > 0)
        {
            parsedReactions.Sort(static (a, b) => a.TimestampMs.CompareTo(b.TimestampMs));
            var reactionsMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (reactor, rxFromMe, rxText, rxTsMs) in parsedReactions)
            {
                if (string.IsNullOrEmpty(rxText))
                {
                    reactionsMap.Remove(reactor);
                    if (latestReaction is not null && string.Equals(latestReaction.SenderJid, reactor, StringComparison.OrdinalIgnoreCase))
                    {
                        latestReaction = null;
                    }
                    continue;
                }

                reactionsMap[reactor] = rxText;
                long rxTsSec = rxTsMs / 1000L;
                // WAWebShouldUpdateLastAddOnPreview: only update chatlist preview for own reaction or reactions on our own messages.
                if ((rxFromMe || fromMe) && (latestReaction is null || rxTsSec >= latestReaction.TimestampSeconds))
                {
                    latestReaction = new HistorySyncChatReaction(id, reactor, rxFromMe, rxText, rxTsSec);
                }
            }

            if (reactionsMap.Count > 0)
            {
                reactionsJson = JsonSerializer.Serialize(reactionsMap, ReactionJsonOptions);
            }
        }

        bool isStarred = webMsg.HasStarred && webMsg.Starred;

        var record = new MessageRecord(
            id,
            remoteJid,
            senderJid,
            fromMe,
            timestamp,
            type,
            text,
            mimeType,
            directPath,
            mediaKey,
            fileHash,
            fileEncHash,
            quotedId,
            quotedSender,
            quotedText,
            EditedTimestamp: editedTimestamp,
            IsRevoked: isRevoked,
            FileLength: fileLength,
            ReactionsJson: reactionsJson,
            InteractiveJson: effectiveMsg is not null
                ? Binary.Stanzas.InteractiveMessageParser.Serialize(Binary.Stanzas.InteractiveMessageParser.Parse(effectiveMsg))
                : null,
            IsStarred: isStarred,
            Status: status);
        return (record, latestReaction);
    }

    private static bool IsRevokeStubType(global::Whatsapp.WebMessageInfo.Types.StubType stubType)
        => stubType is global::Whatsapp.WebMessageInfo.Types.StubType.Revoke
            or global::Whatsapp.WebMessageInfo.Types.StubType.AdminRevoke;

    private static string ResolveReactor(global::Whatsapp.MessageKey? key, string remoteJid)
    {
        if (key?.FromMe == true)
        {
            return "me";
        }
        if (key?.HasParticipant == true && !string.IsNullOrEmpty(key.Participant))
        {
            return key.Participant;
        }
        if (key?.HasRemoteJid == true && !string.IsNullOrEmpty(key.RemoteJid))
        {
            return key.RemoteJid;
        }
        return remoteJid;
    }

    private static global::Whatsapp.ContextInfo? ExtractContextInfo(global::Whatsapp.Message root)
    {
        var cur = MessageStanzas.UnwrapClassificationMessage(root);
        return cur.ExtendedTextMessage?.ContextInfo
            ?? cur.ImageMessage?.ContextInfo
            ?? cur.VideoMessage?.ContextInfo
            ?? cur.PtvMessage?.ContextInfo
            ?? cur.AudioMessage?.ContextInfo
            ?? cur.DocumentMessage?.ContextInfo
            ?? cur.StickerMessage?.ContextInfo
            ?? (cur.PollCreationMessage ?? cur.PollCreationMessageV2 ?? cur.PollCreationMessageV3 ?? cur.PollCreationMessageV5 ?? cur.PollCreationMessageV6)?.ContextInfo
            ?? cur.EventMessage?.ContextInfo
            ?? cur.LocationMessage?.ContextInfo
            ?? cur.LiveLocationMessage?.ContextInfo
            ?? cur.ContactMessage?.ContextInfo
            ?? cur.ContactsArrayMessage?.ContextInfo
            ?? cur.GroupInviteMessage?.ContextInfo
            ?? cur.ProductMessage?.ContextInfo
            ?? cur.OrderMessage?.ContextInfo
            ?? Binary.Stanzas.InteractiveMessageParser.ExtractInteractiveContextInfo(cur)
            ?? cur.NewsletterAdminInviteMessage?.ContextInfo
            ?? cur.NewsletterFollowerInviteMessageV2?.ContextInfo
            ?? cur.MusicMessage?.ContextInfo
            ?? cur.RichResponseMessage?.ContextInfo;
    }

    private static (MessageType Type, string? Text, string? MimeType, string? DirectPath, byte[]? MediaKey, byte[]? FileHash, byte[]? FileEncHash, ulong? FileLength, bool IsRevoked)
        ClassifyMessage(global::Whatsapp.Message? rawMsg)
    {
        if (rawMsg == null)
        {
            return (MessageType.Unknown, null, null, null, null, null, null, null, false);
        }

        var msg = MessageStanzas.UnwrapClassificationMessage(rawMsg);

        if (msg.StickerMessage != null)
        {
            var s = msg.StickerMessage;
            return (
                MessageType.Sticker,
                "[Sticker]",
                s.HasMimetype ? s.Mimetype : "image/webp",
                s.HasDirectPath ? s.DirectPath : null,
                s.HasMediaKey ? s.MediaKey.ToByteArray() : null,
                s.HasFileSha256 ? s.FileSha256.ToByteArray() : null,
                s.HasFileEncSha256 ? s.FileEncSha256.ToByteArray() : null,
                s.HasFileLength ? s.FileLength : null,
                false);
        }

        if (msg.ImageMessage != null)
        {
            var img = msg.ImageMessage;
            return (
                MessageType.Image,
                img.HasCaption ? img.Caption : "📷 Photo",
                img.HasMimetype ? img.Mimetype : "image/jpeg",
                img.HasDirectPath ? img.DirectPath : null,
                img.HasMediaKey ? img.MediaKey.ToByteArray() : null,
                img.HasFileSha256 ? img.FileSha256.ToByteArray() : null,
                img.HasFileEncSha256 ? img.FileEncSha256.ToByteArray() : null,
                img.HasFileLength ? img.FileLength : null,
                false);
        }

        var vid = msg.VideoMessage ?? msg.PtvMessage;
        if (vid != null)
        {
            string fallback = msg.PtvMessage != null ? "🎥 Video note" : "🎥 Video";
            return (
                MessageType.Video,
                vid.HasCaption ? vid.Caption : fallback,
                vid.HasMimetype ? vid.Mimetype : "video/mp4",
                vid.HasDirectPath ? vid.DirectPath : null,
                vid.HasMediaKey ? vid.MediaKey.ToByteArray() : null,
                vid.HasFileSha256 ? vid.FileSha256.ToByteArray() : null,
                vid.HasFileEncSha256 ? vid.FileEncSha256.ToByteArray() : null,
                vid.HasFileLength ? vid.FileLength : null,
                false);
        }

        if (msg.AudioMessage != null)
        {
            var a = msg.AudioMessage;
            return (
                MessageType.Audio,
                a.Ptt ? "🎤 Voice message" : "🔊 Audio",
                a.HasMimetype ? a.Mimetype : "audio/ogg",
                a.HasDirectPath ? a.DirectPath : null,
                a.HasMediaKey ? a.MediaKey.ToByteArray() : null,
                a.HasFileSha256 ? a.FileSha256.ToByteArray() : null,
                a.HasFileEncSha256 ? a.FileEncSha256.ToByteArray() : null,
                a.HasFileLength ? a.FileLength : null,
                false);
        }

        if (msg.DocumentMessage != null)
        {
            var d = msg.DocumentMessage;
            string? docTitle = d.HasTitle ? d.Title : (d.HasFileName ? d.FileName : null);
            return (
                MessageType.Document,
                d.HasCaption ? d.Caption : (string.IsNullOrEmpty(docTitle) ? "📄 Document" : $"📄 {docTitle}"),
                d.HasMimetype ? d.Mimetype : "application/octet-stream",
                d.HasDirectPath ? d.DirectPath : null,
                d.HasMediaKey ? d.MediaKey.ToByteArray() : null,
                d.HasFileSha256 ? d.FileSha256.ToByteArray() : null,
                d.HasFileEncSha256 ? d.FileEncSha256.ToByteArray() : null,
                d.HasFileLength ? d.FileLength : null,
                false);
        }

        if (msg.ProtocolMessage is { } pm)
        {
            if (pm.Type == global::Whatsapp.Message.Types.ProtocolMessage.Types.Type.MessageEdit && pm.EditedMessage != null)
            {
                return ClassifyMessage(pm.EditedMessage);
            }
            bool isRevoke = pm.Type == global::Whatsapp.Message.Types.ProtocolMessage.Types.Type.Revoke;
            string? pmText = pm.EditedMessage != null
                ? ClassifyMessage(pm.EditedMessage).Text
                : (isRevoke ? "[Message deleted]" : null);
            return (MessageType.Protocol, pmText, null, null, null, null, null, null, isRevoke);
        }

        if (msg.HasConversation)
        {
            return (MessageType.Text, msg.Conversation, null, null, null, null, null, null, false);
        }

        if (msg.ExtendedTextMessage?.HasText == true)
        {
            return (MessageType.Text, msg.ExtendedTextMessage.Text, null, null, null, null, null, null, false);
        }

        if ((msg.PollCreationMessage ?? msg.PollCreationMessageV2 ?? msg.PollCreationMessageV3 ?? msg.PollCreationMessageV5 ?? msg.PollCreationMessageV6) is { } poll)
        {
            return (MessageType.Text, poll.HasName ? $"[Poll] {poll.Name}" : "[Poll]", null, null, null, null, null, null, false);
        }

        if (msg.EventMessage is { } ev)
        {
            return (MessageType.Text, ev.HasName ? $"[Event] {ev.Name}" : "[Event]", null, null, null, null, null, null, false);
        }

        if (msg.LocationMessage is { } loc)
        {
            string locLabel = loc.HasName ? loc.Name : (loc.HasAddress ? loc.Address : $"{loc.DegreesLatitude:F5},{loc.DegreesLongitude:F5}");
            return (MessageType.Text, $"[Location] {locLabel}", null, null, null, null, null, null, false);
        }

        if (msg.LiveLocationMessage is { } live)
        {
            string liveLabel = live.HasCaption ? live.Caption : $"{live.DegreesLatitude:F5},{live.DegreesLongitude:F5}";
            return (MessageType.Text, $"[Live Location] {liveLabel}", null, null, null, null, null, null, false);
        }

        if (msg.ContactMessage is { } contact)
        {
            return (MessageType.Text, contact.HasDisplayName ? $"[Contact] {contact.DisplayName}" : "[Contact]", null, null, null, null, null, null, false);
        }

        if (msg.ContactsArrayMessage is { } contacts)
        {
            return (MessageType.Text, contacts.HasDisplayName ? $"[Contacts] {contacts.DisplayName}" : $"[Contacts ({contacts.Contacts.Count})]", null, null, null, null, null, null, false);
        }

        if (msg.GroupInviteMessage is { } grpInv)
        {
            return (MessageType.Text, grpInv.HasGroupName ? $"[Group Invite] {grpInv.GroupName}" : "[Group Invite]", null, null, null, null, null, null, false);
        }

        if (msg.CallLogMesssage is { } clm)
        {
            return (MessageType.Protocol, $"[{(clm.IsVideo ? "Video" : "Voice")} call: {clm.CallOutcome}]", null, null, null, null, null, null, false);
        }

        if (msg.ScheduledCallCreationMessage is { } scc)
        {
            return (MessageType.Text, scc.HasTitle ? $"[Scheduled call] {scc.Title}" : "[Scheduled call]", null, null, null, null, null, null, false);
        }

        if (msg.ReactionMessage is { } rx)
        {
            return (MessageType.Protocol, rx.HasText && rx.Text.Length > 0 ? $"[Reaction] {rx.Text}" : "[Reaction removed]", null, null, null, null, null, null, false);
        }

        if (Binary.Stanzas.InteractiveMessageParser.Parse(msg) is { } interactive)
        {
            string? intText = Binary.Stanzas.InteractiveMessageParser.ExtractSummaryText(interactive);
            if (Binary.Stanzas.InteractiveMessageParser.ExtractEmbeddedMediaHeader(msg) is { } hdrMedia)
            {
                var baseMedia = ClassifyMessage(hdrMedia);
                MessageType hdrType = !string.IsNullOrEmpty(intText) ? MessageType.Text : baseMedia.Type;
                return (hdrType, intText ?? baseMedia.Text, baseMedia.MimeType, baseMedia.DirectPath,
                    baseMedia.MediaKey, baseMedia.FileHash, baseMedia.FileEncHash, baseMedia.FileLength, false);
            }
            return (MessageType.Text, intText, null, null, null, null, null, null, false);
        }

        if (msg.ProductMessage is { } prod)
        {
            string? pText = prod.Product?.HasTitle == true ? prod.Product.Title : (prod.HasBody ? prod.Body : null);
            return (MessageType.Text, pText is not null ? $"[Product] {pText}" : "[Product]", null, null, null, null, null, null, false);
        }

        if (msg.OrderMessage is { } ord)
        {
            string? oText = ord.HasOrderTitle ? ord.OrderTitle : (ord.HasMessage ? ord.Message : (ord.HasOrderId ? ord.OrderId : null));
            return (MessageType.Text, oText is not null ? $"[Order] {oText}" : "[Order]", null, null, null, null, null, null, false);
        }

        if (msg.RichResponseMessage is { } rich)
        {
            string? richSummary = Binary.Stanzas.BotStanzas.ExtractRichResponse(rich).SummaryText;
            return (MessageType.Text, richSummary, null, null, null, null, null, null, false);
        }

        if (msg.PollUpdateMessage is not null || msg.KeepInChatMessage is not null || msg.PinInChatMessage is not null || msg.SenderKeyDistributionMessage is not null)
        {
            return (MessageType.Protocol, null, null, null, null, null, null, null, false);
        }

        return (MessageType.Unknown, null, null, null, null, null, null, null, false);
    }
}
