using System.Security.Cryptography;
using Google.Protobuf;
using Whatsapp;
using WhatsApp.Protocol.Binary;
using WhatsApp.Protocol.Crypto;

namespace WhatsApp.Protocol.Binary.Stanzas;

/// <summary>
/// Rich WhatsApp <see cref="Message"/> builders matching live <c>web.whatsapp.com</c>
/// (<c>WAWebSpoilerFutureproofProtoUtils</c>, <c>WAWebCastToPinInChatMsg</c>, <c>WAWebAddonEncryption</c>,
/// <c>WAWebUpdateDraftMessageChatJob</c>) and <c>wacore/src/{proto_helpers,reaction,poll,event,message_edit}.rs</c>.
/// </summary>
public static class RichMessageBuilders
{
    public const string EditAttrMessageEdit = "1";
    public const string EditAttrPinInChat = "2";
    public const string EditAttrSenderRevoke = "7";
    public const string EditAttrAdminRevoke = "8";

    public const long MaxMessageEditWindowSeconds = 20 * 60; // 1200s verified protocol edit limit

    public static Message BuildMentionText(
        string text,
        IReadOnlyList<string>? mentionedJids = null,
        bool mentionAll = false)
    {
        ArgumentException.ThrowIfNullOrEmpty(text);

        var ctx = new ContextInfo();
        PopulateContextMentions(ctx, mentionedJids, mentionAll);

        return new Message
        {
            ExtendedTextMessage = new Message.Types.ExtendedTextMessage
            {
                Text = text,
                ContextInfo = ctx
            }
        };
    }

    public static Message BuildLinkPreviewText(
        string text,
        string matchedText,
        string? canonicalUrl = null,
        string? title = null,
        string? description = null,
        byte[]? jpegThumbnail = null,
        ContextInfo? contextInfo = null,
        IReadOnlyList<string>? mentionedJids = null,
        bool mentionAll = false,
        Message.Types.ExtendedTextMessage.Types.PreviewType? previewType = null,
        string? thumbnailDirectPath = null,
        byte[]? thumbnailSha256 = null,
        byte[]? thumbnailEncSha256 = null,
        byte[]? mediaKey = null,
        long? mediaKeyTimestamp = null,
        uint? thumbnailWidth = null,
        uint? thumbnailHeight = null,
        bool? doNotPlayInline = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(text);
        ArgumentException.ThrowIfNullOrWhiteSpace(matchedText);

        Message.Types.ExtendedTextMessage.Types.PreviewType resolvedPreviewType = previewType ?? (jpegThumbnail is { Length: > 0 }
            ? Message.Types.ExtendedTextMessage.Types.PreviewType.Image
            : Message.Types.ExtendedTextMessage.Types.PreviewType.None);

        var ext = new Message.Types.ExtendedTextMessage
        {
            Text = text,
            MatchedText = string.IsNullOrWhiteSpace(canonicalUrl) ? matchedText : canonicalUrl,
            PreviewType = resolvedPreviewType
        };
        if (!string.IsNullOrWhiteSpace(title)) ext.Title = title;
        if (!string.IsNullOrWhiteSpace(description)) ext.Description = description;
        if (jpegThumbnail is { Length: > 0 }) ext.JpegThumbnail = ByteString.CopyFrom(jpegThumbnail);
        if (!string.IsNullOrWhiteSpace(thumbnailDirectPath)) ext.ThumbnailDirectPath = thumbnailDirectPath;
        if (thumbnailSha256 is { Length: > 0 }) ext.ThumbnailSha256 = ByteString.CopyFrom(thumbnailSha256);
        if (thumbnailEncSha256 is { Length: > 0 }) ext.ThumbnailEncSha256 = ByteString.CopyFrom(thumbnailEncSha256);
        if (mediaKey is { Length: > 0 }) ext.MediaKey = ByteString.CopyFrom(mediaKey);
        if (mediaKeyTimestamp is long mkt && mkt > 0) ext.MediaKeyTimestamp = mkt;
        if (thumbnailWidth is uint tw && tw > 0) ext.ThumbnailWidth = tw;
        if (thumbnailHeight is uint th && th > 0) ext.ThumbnailHeight = th;
        if (doNotPlayInline is bool dnpi) ext.DoNotPlayInline = dnpi;

        ContextInfo? ctx = contextInfo?.Clone();
        if (mentionedJids is { Count: > 0 } || mentionAll)
        {
            ctx ??= new ContextInfo();
            PopulateContextMentions(ctx, mentionedJids, mentionAll);
        }
        if (ctx is not null)
        {
            ext.ContextInfo = ctx;
        }

        return new Message { ExtendedTextMessage = ext };
    }

    private static void PopulateContextMentions(ContextInfo ctx, IReadOnlyList<string>? mentionedJids, bool mentionAll)
    {
        if (mentionedJids is { Count: > 0 })
        {
            foreach (string jid in mentionedJids)
            {
                if (!string.IsNullOrWhiteSpace(jid))
                {
                    ctx.MentionedJid.Add(jid);
                }
            }
        }
        if (mentionAll)
        {
            ctx.NonJidMentions = 1;
        }
    }

    public static Message BuildReplyText(
        string text,
        MessageKey quotedKey,
        Message quotedMessage,
        string? quotedParticipantJid = null,
        bool isCrossChatQuote = false,
        IReadOnlyList<string>? mentionedJids = null,
        bool mentionAll = false)
    {
        ArgumentException.ThrowIfNullOrEmpty(text);
        ArgumentNullException.ThrowIfNull(quotedKey);
        ArgumentNullException.ThrowIfNull(quotedMessage);

        var ctx = new ContextInfo
        {
            StanzaId = quotedKey.Id,
            QuotedMessage = quotedMessage.Clone()
        };
        if (isCrossChatQuote && !string.IsNullOrEmpty(quotedKey.RemoteJid))
        {
            ctx.RemoteJid = quotedKey.RemoteJid;
        }
        if (!string.IsNullOrEmpty(quotedParticipantJid))
        {
            ctx.Participant = quotedParticipantJid;
        }
        else if (quotedKey.HasParticipant && !string.IsNullOrEmpty(quotedKey.Participant))
        {
            ctx.Participant = quotedKey.Participant;
        }
        if (mentionedJids is { Count: > 0 })
        {
            foreach (string jid in mentionedJids)
            {
                if (!string.IsNullOrWhiteSpace(jid))
                {
                    ctx.MentionedJid.Add(jid);
                }
            }
        }
        if (mentionAll)
        {
            ctx.NonJidMentions = 1;
        }

        return new Message
        {
            ExtendedTextMessage = new Message.Types.ExtendedTextMessage
            {
                Text = text,
                ContextInfo = ctx
            }
        };
    }

    public static Message BuildReaction(MessageKey targetKey, string emojiText, long senderTimestampMs)
    {
        ArgumentNullException.ThrowIfNull(targetKey);
        return new Message
        {
            ReactionMessage = new Message.Types.ReactionMessage
            {
                Key = targetKey.Clone(),
                Text = emojiText ?? string.Empty,
                SenderTimestampMs = senderTimestampMs
            }
        };
    }

    public static Message BuildEncReaction(
        MessageKey targetKey,
        string emojiText,
        long senderTimestampMs,
        ReadOnlySpan<byte> parentSecret32,
        string parentSenderJid,
        string reactorJid)
    {
        ArgumentNullException.ThrowIfNull(targetKey);
        (byte[] encPayload, byte[] iv) = AddonEncryption.EncryptReaction(
            emojiText,
            senderTimestampMs,
            parentSecret32,
            targetKey.Id,
            parentSenderJid,
            reactorJid);

        return new Message
        {
            EncReactionMessage = new Message.Types.EncReactionMessage
            {
                TargetMessageKey = targetKey.Clone(),
                EncPayload = ByteString.CopyFrom(encPayload),
                EncIv = ByteString.CopyFrom(iv)
            }
        };
    }

    public static Message BuildLegacyMessageEdit(
        MessageKey originalKey,
        Message newEditedContent,
        long timestampMs)
    {
        ArgumentNullException.ThrowIfNull(originalKey);
        ArgumentNullException.ThrowIfNull(newEditedContent);
        return new Message
        {
            ProtocolMessage = new Message.Types.ProtocolMessage
            {
                Key = originalKey.Clone(),
                Type = Message.Types.ProtocolMessage.Types.Type.MessageEdit,
                EditedMessage = newEditedContent.Clone(),
                TimestampMs = timestampMs
            }
        };
    }

    public static Message BuildSecretMessageEdit(
        MessageKey originalKey,
        Message newEditedContent,
        long timestampMs,
        ReadOnlySpan<byte> originalSecret32,
        string originalSenderJid,
        string editorJid)
    {
        ArgumentNullException.ThrowIfNull(originalKey);
        ArgumentNullException.ThrowIfNull(newEditedContent);

        Message innerEdit = BuildLegacyMessageEdit(originalKey, newEditedContent, timestampMs);
        (byte[] encPayload, byte[] iv) = AddonEncryption.EncryptSecretMessage(
            innerEdit,
            originalSecret32,
            originalKey.Id,
            originalSenderJid,
            editorJid,
            AddonModificationType.MessageEdit);

        return new Message
        {
            SecretEncryptedMessage = new Message.Types.SecretEncryptedMessage
            {
                TargetMessageKey = originalKey.Clone(),
                EncPayload = ByteString.CopyFrom(encPayload),
                EncIv = ByteString.CopyFrom(iv),
                SecretEncType = Message.Types.SecretEncryptedMessage.Types.SecretEncType.MessageEdit
            }
        };
    }

    public static (Message Proto, string EditAttribute) BuildRevoke(MessageKey targetKey, bool isAdminRevoke = false)
    {
        ArgumentNullException.ThrowIfNull(targetKey);
        var proto = new Message
        {
            ProtocolMessage = new Message.Types.ProtocolMessage
            {
                Key = targetKey.Clone(),
                Type = Message.Types.ProtocolMessage.Types.Type.Revoke
            }
        };
        return (proto, isAdminRevoke ? EditAttrAdminRevoke : EditAttrSenderRevoke);
    }

    public static Message BuildPinInChat(
        MessageKey targetKey,
        bool pin,
        long senderTimestampMs,
        uint durationSeconds = 604_800)
    {
        ArgumentNullException.ThrowIfNull(targetKey);
        var msg = new Message
        {
            PinInChatMessage = new Message.Types.PinInChatMessage
            {
                Key = targetKey.Clone(),
                Type = pin
                    ? Message.Types.PinInChatMessage.Types.Type.PinForAll
                    : Message.Types.PinInChatMessage.Types.Type.UnpinForAll,
                SenderTimestampMs = senderTimestampMs
            }
        };
        if (pin && durationSeconds > 0)
        {
            msg.MessageContextInfo = new MessageContextInfo
            {
                MessageAddOnDurationInSecs = durationSeconds,
                MessageAddOnExpiryType = MessageContextInfo.Types.MessageAddonExpiryType.Static
            };
        }
        return msg;
    }

    public static Message BuildKeepInChat(MessageKey targetKey, bool keep, long timestampMs)
    {
        ArgumentNullException.ThrowIfNull(targetKey);
        return new Message
        {
            KeepInChatMessage = new Message.Types.KeepInChatMessage
            {
                Key = targetKey.Clone(),
                KeepType = keep ? KeepType.KeepForAll : KeepType.UndoKeepForAll,
                TimestampMs = timestampMs
            }
        };
    }

    public static Message BuildPollCreation(
        string question,
        IReadOnlyList<string> options,
        uint selectableOptionsCount = 1,
        int version = 3,
        string? quizCorrectOption = null,
        bool allowAddOption = false,
        long? endTimeSeconds = null,
        byte[]? messageSecret32 = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(question);
        ArgumentNullException.ThrowIfNull(options);
        if (options.Count < 2)
        {
            throw new ArgumentException("A poll requires at least 2 options.", nameof(options));
        }

        byte[] secret = messageSecret32 is { Length: 32 } ? messageSecret32 : RandomNumberGenerator.GetBytes(32);
        var poll = new Message.Types.PollCreationMessage
        {
            EncKey = ByteString.CopyFrom(secret),
            Name = question,
            SelectableOptionsCount = selectableOptionsCount,
            PollContentType = Message.Types.PollContentType.Text,
            PollType = !string.IsNullOrEmpty(quizCorrectOption) ? Message.Types.PollType.Quiz : Message.Types.PollType.Poll,
            AllowAddOption = allowAddOption
        };

        foreach (string opt in options)
        {
            poll.Options.Add(new Message.Types.PollCreationMessage.Types.Option { OptionName = opt });
        }

        if (!string.IsNullOrEmpty(quizCorrectOption))
        {
            poll.CorrectAnswer = new Message.Types.PollCreationMessage.Types.Option { OptionName = quizCorrectOption };
        }
        if (endTimeSeconds is long endTs && endTs > 0)
        {
            poll.EndTime = endTs;
        }

        var msg = new Message
        {
            MessageContextInfo = new MessageContextInfo
            {
                MessageSecret = ByteString.CopyFrom(secret)
            }
        };

        switch (version)
        {
            case 1: msg.PollCreationMessage = poll; break;
            case 2: msg.PollCreationMessageV2 = poll; break;
            case 3: msg.PollCreationMessageV3 = poll; break;
            case 5: msg.PollCreationMessageV5 = poll; break;
            case 6: msg.PollCreationMessageV6 = poll; break;
            default: msg.PollCreationMessageV3 = poll; break;
        }
        return msg;
    }

    public static Message BuildPollVote(
        MessageKey pollKey,
        IReadOnlyList<string> selectedOptionNames,
        ReadOnlySpan<byte> pollSecret32,
        string pollCreatorJid,
        string voterJid,
        long senderTimestampMs)
    {
        ArgumentNullException.ThrowIfNull(pollKey);
        ArgumentNullException.ThrowIfNull(selectedOptionNames);

        byte[][] hashes = selectedOptionNames.Select(AddonEncryption.HashPollOption).ToArray();
        (byte[] encPayload, byte[] iv) = AddonEncryption.EncryptPollVote(
            hashes,
            pollSecret32,
            pollKey.Id,
            pollCreatorJid,
            voterJid);

        return new Message
        {
            PollUpdateMessage = new Message.Types.PollUpdateMessage
            {
                PollCreationMessageKey = pollKey.Clone(),
                Vote = new Message.Types.PollEncValue
                {
                    EncPayload = ByteString.CopyFrom(encPayload),
                    EncIv = ByteString.CopyFrom(iv)
                },
                SenderTimestampMs = senderTimestampMs
            }
        };
    }

    public static Message BuildPollAddOption(
        MessageKey pollKey,
        string newOptionName,
        ReadOnlySpan<byte> pollSecret32,
        string pollCreatorJid,
        string adderJid)
    {
        ArgumentNullException.ThrowIfNull(pollKey);
        ArgumentException.ThrowIfNullOrEmpty(newOptionName);

        var inner = new Message
        {
            PollAddOptionMessage = new Message.Types.PollAddOptionMessage
            {
                PollCreationMessageKey = pollKey.Clone(),
                AddOption = new Message.Types.PollCreationMessage.Types.Option { OptionName = newOptionName }
            }
        };

        (byte[] encPayload, byte[] iv) = AddonEncryption.EncryptSecretMessage(
            inner,
            pollSecret32,
            pollKey.Id,
            pollCreatorJid,
            adderJid,
            AddonModificationType.PollAddOption);

        return new Message
        {
            SecretEncryptedMessage = new Message.Types.SecretEncryptedMessage
            {
                TargetMessageKey = pollKey.Clone(),
                EncPayload = ByteString.CopyFrom(encPayload),
                EncIv = ByteString.CopyFrom(iv),
                SecretEncType = Message.Types.SecretEncryptedMessage.Types.SecretEncType.PollAddOption
            }
        };
    }

    public static Message BuildEvent(
        string name,
        string? description,
        long startTimeSeconds,
        long? endTimeSeconds = null,
        string? locationName = null,
        string? joinLink = null,
        bool isScheduleCall = false,
        bool extraGuestsAllowed = true,
        bool isCanceled = false,
        byte[]? messageSecret32 = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        byte[] secret = messageSecret32 is { Length: 32 } ? messageSecret32 : RandomNumberGenerator.GetBytes(32);

        var evt = new Message.Types.EventMessage
        {
            Name = name,
            StartTime = startTimeSeconds,
            ExtraGuestsAllowed = extraGuestsAllowed,
            IsScheduleCall = isScheduleCall,
            IsCanceled = isCanceled
        };
        if (!string.IsNullOrEmpty(description)) evt.Description = description;
        if (endTimeSeconds is long et && et > 0) evt.EndTime = et;
        if (!string.IsNullOrEmpty(joinLink)) evt.JoinLink = joinLink;
        if (!string.IsNullOrEmpty(locationName))
        {
            evt.Location = new Message.Types.LocationMessage { Name = locationName };
        }

        return new Message
        {
            EventMessage = evt,
            MessageContextInfo = new MessageContextInfo
            {
                MessageSecret = ByteString.CopyFrom(secret)
            }
        };
    }

    public static Message BuildEventResponse(
        MessageKey eventKey,
        Message.Types.EventResponseMessage.Types.EventResponseType responseType,
        long timestampMs,
        ReadOnlySpan<byte> eventSecret32,
        string eventCreatorJid,
        string responderJid,
        int extraGuestCount = 0)
    {
        ArgumentNullException.ThrowIfNull(eventKey);
        var respProto = new Message.Types.EventResponseMessage
        {
            Response = responseType,
            TimestampMs = timestampMs,
            ExtraGuestCount = extraGuestCount
        };

        (byte[] encPayload, byte[] iv) = AddonEncryption.EncryptEventResponse(
            respProto,
            eventSecret32,
            eventKey.Id,
            eventCreatorJid,
            responderJid);

        return new Message
        {
            EncEventResponseMessage = new Message.Types.EncEventResponseMessage
            {
                EventCreationMessageKey = eventKey.Clone(),
                EncPayload = ByteString.CopyFrom(encPayload),
                EncIv = ByteString.CopyFrom(iv)
            }
        };
    }

    /// <summary>
    /// Builds an encrypted <c>SecretEncryptedMessage</c> (<c>SecretEncType.EventEdit</c>) matching live
    /// <c>WAWebEventsGenerateEventEditMessageProto</c> &amp; <c>WAWebEventEditDecryptedMsgDataConversion</c>.
    /// Used both to edit calendar events and to cancel/update modern <c>IsScheduleCall</c> events.
    /// </summary>
    public static Message BuildEventEdit(
        MessageKey eventKey,
        Message.Types.EventMessage editedEvent,
        long timestampMs,
        ReadOnlySpan<byte> eventSecret32,
        string eventCreatorJid,
        string editorJid)
    {
        ArgumentNullException.ThrowIfNull(eventKey);
        ArgumentNullException.ThrowIfNull(editedEvent);

        Message innerEdit = BuildLegacyMessageEdit(
            eventKey,
            new Message { EventMessage = editedEvent.Clone() },
            timestampMs);

        (byte[] encPayload, byte[] iv) = AddonEncryption.EncryptSecretMessage(
            innerEdit,
            eventSecret32,
            eventKey.Id,
            eventCreatorJid,
            editorJid,
            AddonModificationType.EventEdit);

        return new Message
        {
            SecretEncryptedMessage = new Message.Types.SecretEncryptedMessage
            {
                TargetMessageKey = eventKey.Clone(),
                EncPayload = ByteString.CopyFrom(encPayload),
                EncIv = ByteString.CopyFrom(iv),
                SecretEncType = Message.Types.SecretEncryptedMessage.Types.SecretEncType.EventEdit
            }
        };
    }

    public static Message BuildLocation(double latitude, double longitude, string? name = null, string? address = null, string? url = null, ContextInfo? contextInfo = null)
    {
        var loc = new Message.Types.LocationMessage
        {
            DegreesLatitude = latitude,
            DegreesLongitude = longitude
        };
        if (!string.IsNullOrEmpty(name)) loc.Name = name;
        if (!string.IsNullOrEmpty(address)) loc.Address = address;
        if (!string.IsNullOrEmpty(url)) loc.Url = url;
        if (contextInfo is not null) loc.ContextInfo = contextInfo.Clone();
        return new Message { LocationMessage = loc };
    }

    public static Message BuildLiveLocation(double latitude, double longitude, string? caption = null, uint? accuracyMeters = null, long sequenceNumber = 1)
    {
        var live = new Message.Types.LiveLocationMessage
        {
            DegreesLatitude = latitude,
            DegreesLongitude = longitude,
            SequenceNumber = sequenceNumber
        };
        if (!string.IsNullOrEmpty(caption)) live.Caption = caption;
        if (accuracyMeters is uint acc) live.AccuracyInMeters = acc;
        return new Message { LiveLocationMessage = live };
    }

    public static string BuildVCard(string displayName, string phoneDigits, string? organization = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(displayName);
        ArgumentException.ThrowIfNullOrEmpty(phoneDigits);
        string digits = new(phoneDigits.Where(char.IsDigit).ToArray());
        string formattedTel = digits.Length > 0 ? $"+{digits}" : phoneDigits;
        string escapedName = EscapeVCardValue(displayName);
        var lines = new List<string>
        {
            "BEGIN:VCARD",
            "VERSION:3.0",
            $"FN:{escapedName}"
        };
        if (!string.IsNullOrWhiteSpace(organization))
        {
            lines.Add($"ORG:{EscapeVCardValue(organization)}");
        }
        lines.Add($"TEL;type=CELL;type=VOICE;waid={digits}:{formattedTel}");
        lines.Add("END:VCARD");
        return string.Join("\n", lines);
    }

    private static string EscapeVCardValue(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
             .Replace(";", "\\;", StringComparison.Ordinal)
             .Replace(",", "\\,", StringComparison.Ordinal);

    public static Message BuildContact(string displayName, string vcard, ContextInfo? contextInfo = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(displayName);
        ArgumentException.ThrowIfNullOrEmpty(vcard);
        var cm = new Message.Types.ContactMessage
        {
            DisplayName = displayName,
            Vcard = vcard
        };
        if (contextInfo is not null) cm.ContextInfo = contextInfo.Clone();
        return new Message { ContactMessage = cm };
    }

    public static Message BuildSharePhoneNumberProtocolMessage() =>
        new()
        {
            ProtocolMessage = new Message.Types.ProtocolMessage
            {
                Type = Message.Types.ProtocolMessage.Types.Type.SharePhoneNumber
            }
        };

    public static Message BuildAlbum(uint expectedImageCount, uint expectedVideoCount) =>
        new()
        {
            AlbumMessage = new Message.Types.AlbumMessage
            {
                ExpectedImageCount = expectedImageCount,
                ExpectedVideoCount = expectedVideoCount
            }
        };

    public static Message WrapEphemeral(Message inner, uint expirationSeconds)
    {
        ArgumentNullException.ThrowIfNull(inner);
        Message clone = inner.Clone();
        if (expirationSeconds > 0 && clone.MessageContextInfo is null)
        {
            clone.MessageContextInfo = new MessageContextInfo();
        }
        return new Message
        {
            EphemeralMessage = new Message.Types.FutureProofMessage { Message = clone }
        };
    }

    public static Message WrapViewOnce(Message inner, bool v2 = true)
    {
        ArgumentNullException.ThrowIfNull(inner);
        MessageContextInfo? outerContextInfo = inner.MessageContextInfo?.Clone();
        Message target = inner.Clone();
        target.MessageContextInfo = null;

        var wrapped = new Message.Types.FutureProofMessage { Message = target };
        Message result = target.AudioMessage is { Ptt: true }
            ? new Message { ViewOnceMessageV2Extension = wrapped }
            : v2
                ? new Message { ViewOnceMessageV2 = wrapped }
                : new Message { ViewOnceMessage = wrapped };
        if (outerContextInfo is not null)
        {
            result.MessageContextInfo = outerContextInfo;
        }
        return result;
    }

    /// <summary>
    /// Wraps <paramref name="inner"/> inside <c>spoilerMessage</c> matching live WA Web
    /// <c>WAWebSpoilerFutureproofProtoUtils.createSpoilerFutureproofMessage</c>,
    /// <c>WAWebGenerateChatMessageProto</c>, and <c>WAWebE2EProtoGenerator</c>
    /// (promoting bare <c>Conversation</c> to <c>ExtendedTextMessage</c> with <c>ContextInfo.IsSpoiler = true</c>).
    /// </summary>
    public static Message WrapSpoiler(Message inner)
    {
        ArgumentNullException.ThrowIfNull(inner);
        MessageContextInfo? outerContextInfo = inner.MessageContextInfo?.Clone();
        Message target = inner.DocumentWithCaptionMessage?.Message is { } dwc ? dwc.Clone() : inner.Clone();
        target.MessageContextInfo = null;

        if (target.HasConversation && target.ExtendedTextMessage is null)
        {
            target.ExtendedTextMessage = new Message.Types.ExtendedTextMessage
            {
                Text = target.Conversation,
                ContextInfo = new ContextInfo { IsSpoiler = true }
            };
            target.ClearConversation();
        }
        else
        {
            ApplySpoilerContextFlag(target);
        }

        var wrapped = new Message
        {
            SpoilerMessage = new Message.Types.FutureProofMessage { Message = target }
        };
        if (outerContextInfo is not null)
        {
            wrapped.MessageContextInfo = outerContextInfo;
        }
        return wrapped;
    }

    private static void ApplySpoilerContextFlag(Message target)
    {
        if (target.ExtendedTextMessage is { } ext)
        {
            ext.ContextInfo ??= new ContextInfo();
            ext.ContextInfo.IsSpoiler = true;
        }
        else if (target.ImageMessage is { } img)
        {
            img.ContextInfo ??= new ContextInfo();
            img.ContextInfo.IsSpoiler = true;
        }
        else if (target.VideoMessage is { } vid)
        {
            vid.ContextInfo ??= new ContextInfo();
            vid.ContextInfo.IsSpoiler = true;
        }
        else if (target.PtvMessage is { } ptv)
        {
            ptv.ContextInfo ??= new ContextInfo();
            ptv.ContextInfo.IsSpoiler = true;
        }
        else if (target.DocumentMessage is { } doc)
        {
            doc.ContextInfo ??= new ContextInfo();
            doc.ContextInfo.IsSpoiler = true;
        }
        else if (target.AudioMessage is { } aud)
        {
            aud.ContextInfo ??= new ContextInfo();
            aud.ContextInfo.IsSpoiler = true;
        }
        else if (target.StickerMessage is { } stk)
        {
            stk.ContextInfo ??= new ContextInfo();
            stk.ContextInfo.IsSpoiler = true;
        }
    }

    /// <summary>
    /// Builds a plaintext newsletter poll (no <c>MessageContextInfo.MessageSecret</c> or <c>EncKey</c>),
    /// matching <c>wacore</c> / WA Web channel poll creation semantics.
    /// </summary>
    public static Message BuildNewsletterPollCreation(
        string question,
        IReadOnlyList<string> options,
        uint selectableOptionsCount = 1,
        string? quizCorrectOption = null,
        long? endTimeSeconds = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(question);
        ArgumentNullException.ThrowIfNull(options);
        if (options.Count < 2 || options.Count > 12)
        {
            throw new ArgumentException("A newsletter poll requires between 2 and 12 options.", nameof(options));
        }

        var poll = new Message.Types.PollCreationMessage
        {
            Name = question,
            SelectableOptionsCount = selectableOptionsCount,
            PollContentType = Message.Types.PollContentType.Text,
            PollType = !string.IsNullOrEmpty(quizCorrectOption) ? Message.Types.PollType.Quiz : Message.Types.PollType.Poll
        };

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string opt in options)
        {
            if (string.IsNullOrWhiteSpace(opt) || !seen.Add(opt))
            {
                throw new ArgumentException("Newsletter poll options must be non-empty and distinct.", nameof(options));
            }
            poll.Options.Add(new Message.Types.PollCreationMessage.Types.Option { OptionName = opt });
        }

        if (!string.IsNullOrEmpty(quizCorrectOption))
        {
            if (!seen.Contains(quizCorrectOption))
            {
                throw new ArgumentException("Quiz correct option must match one of the poll options.", nameof(quizCorrectOption));
            }
            poll.CorrectAnswer = new Message.Types.PollCreationMessage.Types.Option { OptionName = quizCorrectOption };
        }

        if (endTimeSeconds is long endTs && endTs > 0)
        {
            poll.EndTime = endTs;
        }

        return new Message { PollCreationMessageV3 = poll };
    }

    public static Message BuildNewsletterAdminInvite(
        Jid newsletterJid,
        string newsletterName,
        string? caption = null,
        long? inviteExpirationSeconds = null,
        byte[]? jpegThumbnail = null)
    {
        if (!newsletterJid.IsNewsletter())
        {
            throw new ArgumentException($"Expected @newsletter JID, got '{newsletterJid}'.", nameof(newsletterJid));
        }
        ArgumentException.ThrowIfNullOrWhiteSpace(newsletterName);

        var msg = new Message.Types.NewsletterAdminInviteMessage
        {
            NewsletterJid = newsletterJid.ToNonAdString(),
            NewsletterName = newsletterName
        };
        if (!string.IsNullOrEmpty(caption)) msg.Caption = caption;
        if (inviteExpirationSeconds is long exp) msg.InviteExpiration = exp;
        if (jpegThumbnail is { Length: > 0 }) msg.JpegThumbnail = ByteString.CopyFrom(jpegThumbnail);
        return new Message { NewsletterAdminInviteMessage = msg };
    }

    public static Message BuildNewsletterFollowerInvite(
        Jid newsletterJid,
        string newsletterName,
        string? caption = null,
        byte[]? jpegThumbnail = null)
    {
        if (!newsletterJid.IsNewsletter())
        {
            throw new ArgumentException($"Expected @newsletter JID, got '{newsletterJid}'.", nameof(newsletterJid));
        }
        ArgumentException.ThrowIfNullOrWhiteSpace(newsletterName);

        var msg = new Message.Types.NewsletterFollowerInviteMessage
        {
            NewsletterJid = newsletterJid.ToNonAdString(),
            NewsletterName = newsletterName
        };
        if (!string.IsNullOrEmpty(caption)) msg.Caption = caption;
        if (jpegThumbnail is { Length: > 0 }) msg.JpegThumbnail = ByteString.CopyFrom(jpegThumbnail);
        return new Message { NewsletterFollowerInviteMessageV2 = msg };
    }

    public static Message WrapNewsletterScheduled(Message inner)
    {
        ArgumentNullException.ThrowIfNull(inner);
        return new Message
        {
            NewsletterScheduledMessage = new Message.Types.FutureProofMessage { Message = inner.Clone() }
        };
    }

    public static Message BuildProductMessage(
        Jid businessOwnerJid,
        string productId,
        string title,
        string? description = null,
        long? priceAmount1000 = null,
        string? currencyCode = null,
        string? retailerId = null,
        string? url = null,
        long? salePriceAmount1000 = null,
        string? body = null,
        string? footer = null,
        Message.Types.ImageMessage? productImage = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(productId);
        ArgumentException.ThrowIfNullOrWhiteSpace(title);

        var snapshot = new Message.Types.ProductMessage.Types.ProductSnapshot
        {
            ProductId = productId,
            Title = title
        };
        if (!string.IsNullOrEmpty(description)) snapshot.Description = description;
        if (priceAmount1000 is long p) snapshot.PriceAmount1000 = p;
        if (!string.IsNullOrEmpty(currencyCode)) snapshot.CurrencyCode = currencyCode;
        if (!string.IsNullOrEmpty(retailerId)) snapshot.RetailerId = retailerId;
        if (!string.IsNullOrEmpty(url)) snapshot.Url = url;
        if (salePriceAmount1000 is long sp) snapshot.SalePriceAmount1000 = sp;
        if (productImage is not null) snapshot.ProductImage = productImage.Clone();

        var pm = new Message.Types.ProductMessage
        {
            BusinessOwnerJid = businessOwnerJid.ToNonAdString(),
            Product = snapshot
        };
        if (!string.IsNullOrEmpty(body)) pm.Body = body;
        if (!string.IsNullOrEmpty(footer)) pm.Footer = footer;
        return new Message { ProductMessage = pm };
    }

    public static Message BuildOrderMessage(
        string orderId,
        string token,
        Jid sellerJid,
        int itemCount,
        long? totalAmount1000 = null,
        string? totalCurrencyCode = null,
        string? orderTitle = null,
        string? message = null,
        Message.Types.OrderMessage.Types.OrderStatus status = Message.Types.OrderMessage.Types.OrderStatus.Inquiry,
        byte[]? thumbnail = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(orderId);
        ArgumentException.ThrowIfNullOrWhiteSpace(token);

        var order = new Message.Types.OrderMessage
        {
            OrderId = orderId,
            Token = token,
            SellerJid = sellerJid.ToNonAdString(),
            ItemCount = itemCount,
            Status = status,
            Surface = Message.Types.OrderMessage.Types.OrderSurface.Catalog,
            MessageVersion = 2
        };
        if (totalAmount1000 is long amt) order.TotalAmount1000 = amt;
        if (!string.IsNullOrEmpty(totalCurrencyCode)) order.TotalCurrencyCode = totalCurrencyCode;
        if (!string.IsNullOrEmpty(orderTitle)) order.OrderTitle = orderTitle;
        if (!string.IsNullOrEmpty(message)) order.Message = message;
        if (thumbnail is { Length: > 0 }) order.Thumbnail = ByteString.CopyFrom(thumbnail);
        return new Message { OrderMessage = order };
    }

    public static Message BuildDraftMessageSync(
        Jid chatJid,
        string? draftText,
        long editTimestampMs,
        DraftMessageSync.Types.ClearReason? clearReason = null)
    {
        bool isSet = !string.IsNullOrEmpty(draftText) && clearReason is null;
        var sync = new DraftMessageSync
        {
            ChatJid = chatJid.ToNonAdString(),
            Action = isSet ? DraftMessageSync.Types.Action.Set : DraftMessageSync.Types.Action.Clear,
            EditTimestampMs = editTimestampMs
        };

        if (isSet)
        {
            sync.Draft = new Message { Conversation = draftText! };
        }
        else if (clearReason is { } cr)
        {
            sync.ClearReason = cr;
        }

        return new Message
        {
            ProtocolMessage = new Message.Types.ProtocolMessage
            {
                Type = Message.Types.ProtocolMessage.Types.Type.DraftMessageSync,
                DraftMessageSync = sync
            }
        };
    }

    public static Message BuildEphemeralSetting(uint expirationSeconds, long settingTimestampSeconds = 0) =>
        new()
        {
            ProtocolMessage = new Message.Types.ProtocolMessage
            {
                Type = Message.Types.ProtocolMessage.Types.Type.EphemeralSetting,
                EphemeralExpiration = expirationSeconds,
                EphemeralSettingTimestamp = settingTimestampSeconds
            }
        };

    public static Message BuildMemberLabelMessage(string label, long labelTimestampSeconds)
    {
        ArgumentNullException.ThrowIfNull(label);
        return new Message
        {
            ProtocolMessage = new Message.Types.ProtocolMessage
            {
                Type = Message.Types.ProtocolMessage.Types.Type.GroupMemberLabelChange,
                MemberLabel = new MemberLabel
                {
                    Label = label,
                    LabelTimestamp = labelTimestampSeconds
                }
            }
        };
    }

    public static Message BuildGroupInviteMessage(
        Jid groupJid,
        string inviteCode,
        long inviteExpirationSeconds,
        string groupName,
        string? caption = null,
        Message.Types.GroupInviteMessage.Types.GroupType groupType = Message.Types.GroupInviteMessage.Types.GroupType.Default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inviteCode);
        ArgumentException.ThrowIfNullOrWhiteSpace(groupName);
        var inv = new Message.Types.GroupInviteMessage
        {
            GroupJid = groupJid.ToNonAdString(),
            InviteCode = inviteCode,
            InviteExpiration = inviteExpirationSeconds,
            GroupName = groupName,
            GroupType = groupType
        };
        if (!string.IsNullOrEmpty(caption))
        {
            inv.Caption = caption;
        }
        return new Message { GroupInviteMessage = inv };
    }

    public static Message? TryGetPollCreationMessage(Message message) =>
        message.PollCreationMessage is not null
        || message.PollCreationMessageV2 is not null
        || message.PollCreationMessageV3 is not null
        || message.PollCreationMessageV5 is not null
        || message.PollCreationMessageV6 is not null
            ? message
            : null;

    /// <summary>
    /// Builds a direct 1:1 bot prompt (<c>Conversation</c> + <c>MessageSecret</c> + <see cref="BotMetadata"/>)
    /// matching WA Web 1:1 <c>@bot</c> chats (<c>agent_engagement_type="direct_chat"</c>).
    /// </summary>
    public static Message BuildDirectBotPromptMessage(
        string promptText,
        string? invokerJid = null,
        string? personaId = null,
        byte[]? messageSecret32 = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(promptText);
        byte[] secret = messageSecret32 is { Length: 32 } ? messageSecret32 : RandomNumberGenerator.GetBytes(32);

        var botMeta = new BotMetadata();
        if (!string.IsNullOrEmpty(invokerJid)) botMeta.InvokerJid = invokerJid;
        if (!string.IsNullOrEmpty(personaId)) botMeta.PersonaId = personaId;

        return new Message
        {
            Conversation = promptText,
            MessageContextInfo = new MessageContextInfo
            {
                MessageSecret = ByteString.CopyFrom(secret),
                BotMetadata = botMeta
            }
        };
    }

    /// <summary>
    /// Wraps a prompt or message in <c>Message.BotInvokeMessage</c> and attaches a 32-byte
    /// <c>MessageContextInfo.MessageSecret</c> plus <see cref="BotMetadata"/> so the bot's
    /// <c>&lt;enc type="msmsg"&gt;</c> reply can be decrypted.
    /// </summary>
    public static Message BuildBotInvokeMessage(
        Message innerMessage,
        string? invokerJid = null,
        string? personaId = null,
        byte[]? messageSecret32 = null,
        IReadOnlyList<string>? mentionedJids = null)
    {
        ArgumentNullException.ThrowIfNull(innerMessage);
        byte[] secret = messageSecret32 is { Length: 32 } ? messageSecret32 : RandomNumberGenerator.GetBytes(32);

        Message wrappedInner = innerMessage.Clone();
        if (mentionedJids is { Count: > 0 })
        {
            if (wrappedInner.HasConversation && wrappedInner.ExtendedTextMessage is null)
            {
                wrappedInner.ExtendedTextMessage = new Message.Types.ExtendedTextMessage
                {
                    Text = wrappedInner.Conversation
                };
                wrappedInner.ClearConversation();
            }
            if (wrappedInner.ExtendedTextMessage is { } ext)
            {
                ext.ContextInfo ??= new ContextInfo();
                foreach (string j in mentionedJids)
                {
                    ext.ContextInfo.MentionedJid.Add(j);
                }
            }
        }

        var botMeta = new BotMetadata();
        if (!string.IsNullOrEmpty(invokerJid)) botMeta.InvokerJid = invokerJid;
        if (!string.IsNullOrEmpty(personaId)) botMeta.PersonaId = personaId;

        var ctx = new MessageContextInfo
        {
            MessageSecret = ByteString.CopyFrom(secret),
            BotMetadata = botMeta
        };

        return new Message
        {
            BotInvokeMessage = new Message.Types.FutureProofMessage { Message = wrappedInner },
            MessageContextInfo = ctx
        };
    }

    /// <summary>
    /// Builds a group message targeting an AI bot that is already a member of the group
    /// (open/agent group), preserving standard <see cref="Message.Types.ExtendedTextMessage"/>
    /// rendering while attaching <c>MessageSecret</c> and <c>BotGroupMetadata</c>.
    /// </summary>
    public static Message BuildGroupBotPromptMessage(
        string promptText,
        Jid botJid,
        string? invokerJid = null,
        string? personaId = null,
        byte[]? messageSecret32 = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(promptText);
        byte[] secret = messageSecret32 is { Length: 32 } ? messageSecret32 : RandomNumberGenerator.GetBytes(32);

        var ext = new Message.Types.ExtendedTextMessage
        {
            Text = promptText,
            ContextInfo = new ContextInfo()
        };
        ext.ContextInfo.MentionedJid.Add(botJid.ToNonAdString());

        var botMeta = new BotMetadata
        {
            BotGroupMetadata = new BotGroupMetadata()
        };
        botMeta.BotGroupMetadata.ParticipantsMetadata.Add(new BotGroupParticipantMetadata
        {
            BotFbid = botJid.User
        });
        if (!string.IsNullOrEmpty(invokerJid)) botMeta.InvokerJid = invokerJid;
        if (!string.IsNullOrEmpty(personaId)) botMeta.PersonaId = personaId;

        return new Message
        {
            ExtendedTextMessage = ext,
            MessageContextInfo = new MessageContextInfo
            {
                MessageSecret = ByteString.CopyFrom(secret),
                BotMetadata = botMeta
            }
        };
    }

    public static Message BuildBotAiPsiMetadataMessage(byte[] aiPsiMetadata, string? invokerJid = null)
    {
        ArgumentNullException.ThrowIfNull(aiPsiMetadata);
        var proto = new Message.Types.ProtocolMessage
        {
            Type = Message.Types.ProtocolMessage.Types.Type.AiPsiMetadata,
            AiPsiMetadata = ByteString.CopyFrom(aiPsiMetadata)
        };
        if (!string.IsNullOrEmpty(invokerJid)) proto.InvokerJid = invokerJid;
        return new Message { ProtocolMessage = proto };
    }

    public static Message BuildBotAiQueryFanoutMessage(AIQueryFanout fanout, string? invokerJid = null)
    {
        ArgumentNullException.ThrowIfNull(fanout);
        var proto = new Message.Types.ProtocolMessage
        {
            Type = Message.Types.ProtocolMessage.Types.Type.AiQueryFanout,
            AiQueryFanout = fanout.Clone()
        };
        if (!string.IsNullOrEmpty(invokerJid)) proto.InvokerJid = invokerJid;
        return new Message { ProtocolMessage = proto };
    }

    public static Message BuildBotFeedbackMessage(
        MessageKey botResponseKey,
        BotFeedbackMessage.Types.BotFeedbackKind kind,
        string? text = null,
        ulong? kindNegativeMask = null,
        ulong? kindPositiveMask = null,
        BotFeedbackMessage.Types.ReportKind reportKind = BotFeedbackMessage.Types.ReportKind.None,
        BotFeedbackMessage.Types.SideBySideSurveyMetadata? surveyMetadata = null)
    {
        ArgumentNullException.ThrowIfNull(botResponseKey);
        var fb = new BotFeedbackMessage
        {
            MessageKey = botResponseKey.Clone(),
            Kind = kind
        };
        if (!string.IsNullOrEmpty(text)) fb.Text = text;
        if (kindNegativeMask is ulong neg) fb.KindNegative = neg;
        if (kindPositiveMask is ulong pos) fb.KindPositive = pos;
        if (reportKind != BotFeedbackMessage.Types.ReportKind.None) fb.KindReport = reportKind;
        if (surveyMetadata is not null) fb.SideBySideSurveyMetadata = surveyMetadata.Clone();

        return new Message
        {
            ProtocolMessage = new Message.Types.ProtocolMessage
            {
                Type = Message.Types.ProtocolMessage.Types.Type.BotFeedbackMessage,
                BotFeedbackMessage = fb
            }
        };
    }

    public static Message BuildBotRequestWelcomeMessage(
        Message.Types.RequestWelcomeMessageMetadata.Types.WelcomeTrigger? trigger = null,
        Message.Types.RequestWelcomeMessageMetadata.Types.LocalChatState? localChatState = null,
        string? botDeepLinkToken = null)
    {
        var proto = new Message.Types.ProtocolMessage
        {
            Type = Message.Types.ProtocolMessage.Types.Type.RequestWelcomeMessage
        };

        if (trigger is not null || localChatState is not null || botDeepLinkToken is not null)
        {
            var meta = new Message.Types.RequestWelcomeMessageMetadata();
            if (trigger is { } t) meta.WelcomeTrigger = t;
            if (localChatState is { } s) meta.LocalChatState = s;
            if (botDeepLinkToken is not null)
            {
                meta.BotAgentMetadata = new BotAgentMetadata
                {
                    DeepLinkMetadata = new BotAgentDeepLinkMetadata { Token = botDeepLinkToken }
                };
            }
            proto.RequestWelcomeMessageMetadata = meta;
        }
        return new Message { ProtocolMessage = proto };
    }

    public static Message BuildRichResponseText(
        IReadOnlyList<(AIRichResponseSubMessageType Type, string? Text, string? CodeLanguage)> segments,
        AIRichResponseMessageType messageType = AIRichResponseMessageType.AiRichResponseTypeStandard)
    {
        ArgumentNullException.ThrowIfNull(segments);
        var rich = new AIRichResponseMessage { MessageType = messageType };
        foreach (var (segType, text, lang) in segments)
        {
            var sub = new AIRichResponseSubMessage { MessageType = segType };
            if (!string.IsNullOrEmpty(text)) sub.MessageText = text;
            if (segType == AIRichResponseSubMessageType.AiRichResponseCode && !string.IsNullOrEmpty(lang))
            {
                sub.CodeMetadata = new AIRichResponseCodeMetadata { CodeLanguage = lang };
            }
            rich.Submessages.Add(sub);
        }
        return new Message { RichResponseMessage = rich };
    }

    /// <summary>
    /// Builds a modern WhatsApp scheduled call event (<c>EventMessage</c> with <c>IsScheduleCall = true</c>,
    /// Unix-second <c>StartTime</c>, <c>IsCanceled = false</c>, and 32-byte <c>MessageSecret</c>) matching live
    /// <c>WAWebOpenSharableEventCreateFlowAction</c> &amp; <c>WAWebEventsParseEventCreationMessageProto</c>.
    /// </summary>
    public static Message BuildScheduledCallEvent(
        long scheduledTimestampMs,
        Message.Types.ScheduledCallCreationMessage.Types.CallType callType = Message.Types.ScheduledCallCreationMessage.Types.CallType.Voice,
        string? title = null,
        string? joinLink = null,
        byte[]? messageSecret32 = null)
    {
        long startTimeSeconds = scheduledTimestampMs > 10_000_000_000L
            ? scheduledTimestampMs / 1000
            : scheduledTimestampMs;
        string resolvedTitle = !string.IsNullOrWhiteSpace(title)
            ? title
            : (callType == Message.Types.ScheduledCallCreationMessage.Types.CallType.Video ? "Video call" : "Voice call");

        return BuildEvent(
            name: resolvedTitle,
            description: null,
            startTimeSeconds: startTimeSeconds,
            endTimeSeconds: null,
            locationName: null,
            joinLink: joinLink,
            isScheduleCall: true,
            extraGuestsAllowed: true,
            isCanceled: false,
            messageSecret32: messageSecret32);
    }

    public static Message BuildScheduledCallCreation(
        long scheduledTimestampMs,
        Message.Types.ScheduledCallCreationMessage.Types.CallType callType,
        string? title = null)
    {
        var msg = new Message.Types.ScheduledCallCreationMessage
        {
            ScheduledTimestampMs = scheduledTimestampMs,
            CallType = callType
        };
        if (!string.IsNullOrEmpty(title)) msg.Title = title;
        return new Message { ScheduledCallCreationMessage = msg };
    }

    public static byte[] NormalizePttWaveform(ReadOnlySpan<byte> samples, int targetLength = 64)
    {
        int clampedLen = Math.Clamp(targetLength, 64, 192);
        byte[] result = new byte[clampedLen];
        if (samples.IsEmpty)
        {
            return result;
        }

        for (int i = 0; i < clampedLen; i++)
        {
            int srcIdx = (int)((long)i * samples.Length / clampedLen);
            result[i] = Math.Min(samples[srcIdx], (byte)100);
        }
        return result;
    }

    public static Message BuildImageMessage(
        string url,
        string directPath,
        string mimetype,
        byte[] fileSha256,
        byte[] fileEncSha256,
        byte[] mediaKey32,
        ulong fileLength,
        long mediaKeyTimestampSeconds,
        uint? width = null,
        uint? height = null,
        string? caption = null,
        byte[]? jpegThumbnail = null,
        string? thumbnailDirectPath = null,
        byte[]? thumbnailSha256 = null,
        byte[]? thumbnailEncSha256 = null,
        IReadOnlyList<uint>? scanLengths = null,
        byte[]? scansSidecar = null,
        bool viewOnce = false,
        ContextInfo? contextInfo = null)
    {
        var img = new Message.Types.ImageMessage
        {
            Url = url,
            DirectPath = directPath,
            Mimetype = mimetype,
            FileSha256 = ByteString.CopyFrom(fileSha256),
            FileEncSha256 = ByteString.CopyFrom(fileEncSha256),
            MediaKey = ByteString.CopyFrom(mediaKey32),
            FileLength = fileLength,
            MediaKeyTimestamp = mediaKeyTimestampSeconds
        };
        if (width is uint w && w > 0) img.Width = w;
        if (height is uint h && h > 0) img.Height = h;
        if (!string.IsNullOrEmpty(caption)) img.Caption = caption;
        if (viewOnce)
        {
            img.ViewOnce = true;
        }
        else if (jpegThumbnail is { Length: > 0 })
        {
            img.JpegThumbnail = ByteString.CopyFrom(jpegThumbnail);
        }
        if (!string.IsNullOrWhiteSpace(thumbnailDirectPath)) img.ThumbnailDirectPath = thumbnailDirectPath;
        if (thumbnailSha256 is { Length: > 0 }) img.ThumbnailSha256 = ByteString.CopyFrom(thumbnailSha256);
        if (thumbnailEncSha256 is { Length: > 0 }) img.ThumbnailEncSha256 = ByteString.CopyFrom(thumbnailEncSha256);
        if (scanLengths is { Count: > 0 })
        {
            img.ScanLengths.AddRange(scanLengths);
            img.FirstScanLength = scanLengths[0];
        }
        if (scansSidecar is { Length: > 0 }) img.ScansSidecar = ByteString.CopyFrom(scansSidecar);
        if (contextInfo is not null) img.ContextInfo = contextInfo.Clone();
        return new Message { ImageMessage = img };
    }

    public static Message BuildVideoMessage(
        string url,
        string directPath,
        string mimetype,
        byte[] fileSha256,
        byte[] fileEncSha256,
        byte[] mediaKey32,
        ulong fileLength,
        long mediaKeyTimestampSeconds,
        uint seconds,
        uint? width = null,
        uint? height = null,
        string? caption = null,
        bool gifPlayback = false,
        byte[]? streamingSidecar = null,
        byte[]? jpegThumbnail = null,
        string? thumbnailDirectPath = null,
        byte[]? thumbnailSha256 = null,
        byte[]? thumbnailEncSha256 = null,
        bool viewOnce = false,
        ContextInfo? contextInfo = null)
    {
        var vid = new Message.Types.VideoMessage
        {
            Url = url,
            DirectPath = directPath,
            Mimetype = mimetype,
            FileSha256 = ByteString.CopyFrom(fileSha256),
            FileEncSha256 = ByteString.CopyFrom(fileEncSha256),
            MediaKey = ByteString.CopyFrom(mediaKey32),
            FileLength = fileLength,
            MediaKeyTimestamp = mediaKeyTimestampSeconds,
            Seconds = seconds,
            GifPlayback = gifPlayback
        };
        if (width is uint w && w > 0) vid.Width = w;
        if (height is uint h && h > 0) vid.Height = h;
        if (!string.IsNullOrEmpty(caption)) vid.Caption = caption;
        if (streamingSidecar is { Length: > 0 }) vid.StreamingSidecar = ByteString.CopyFrom(streamingSidecar);
        if (viewOnce)
        {
            vid.ViewOnce = true;
        }
        else if (jpegThumbnail is { Length: > 0 })
        {
            vid.JpegThumbnail = ByteString.CopyFrom(jpegThumbnail);
        }
        if (!string.IsNullOrWhiteSpace(thumbnailDirectPath)) vid.ThumbnailDirectPath = thumbnailDirectPath;
        if (thumbnailSha256 is { Length: > 0 }) vid.ThumbnailSha256 = ByteString.CopyFrom(thumbnailSha256);
        if (thumbnailEncSha256 is { Length: > 0 }) vid.ThumbnailEncSha256 = ByteString.CopyFrom(thumbnailEncSha256);
        if (contextInfo is not null) vid.ContextInfo = contextInfo.Clone();
        return new Message { VideoMessage = vid };
    }

    public static Message BuildAudioMessage(
        string url,
        string directPath,
        string mimetype,
        byte[] fileSha256,
        byte[] fileEncSha256,
        byte[] mediaKey32,
        ulong fileLength,
        long mediaKeyTimestampSeconds,
        uint seconds,
        bool ptt = false,
        byte[]? streamingSidecar = null,
        byte[]? waveform = null,
        bool viewOnce = false,
        ContextInfo? contextInfo = null)
    {
        var aud = new Message.Types.AudioMessage
        {
            Url = url,
            DirectPath = directPath,
            Mimetype = mimetype,
            FileSha256 = ByteString.CopyFrom(fileSha256),
            FileEncSha256 = ByteString.CopyFrom(fileEncSha256),
            MediaKey = ByteString.CopyFrom(mediaKey32),
            FileLength = fileLength,
            MediaKeyTimestamp = mediaKeyTimestampSeconds,
            Ptt = ptt,
            Seconds = seconds
        };
        if (streamingSidecar is { Length: > 0 }) aud.StreamingSidecar = ByteString.CopyFrom(streamingSidecar);
        if (waveform is { Length: > 0 })
        {
            aud.Waveform = ByteString.CopyFrom(waveform.Length is >= 64 and <= 192
                ? waveform
                : NormalizePttWaveform(waveform));
        }
        if (viewOnce) aud.ViewOnce = true;
        if (contextInfo is not null) aud.ContextInfo = contextInfo.Clone();
        return new Message { AudioMessage = aud };
    }

    public static Message BuildDocumentMessage(
        string url,
        string directPath,
        string mimetype,
        string fileName,
        byte[] fileSha256,
        byte[] fileEncSha256,
        byte[] mediaKey32,
        ulong fileLength,
        long mediaKeyTimestampSeconds,
        string? title = null,
        string? caption = null,
        uint? pageCount = null,
        byte[]? jpegThumbnail = null,
        string? thumbnailDirectPath = null,
        byte[]? thumbnailSha256 = null,
        byte[]? thumbnailEncSha256 = null,
        uint? thumbnailWidth = null,
        uint? thumbnailHeight = null,
        ContextInfo? contextInfo = null)
    {
        var doc = new Message.Types.DocumentMessage
        {
            Url = url,
            DirectPath = directPath,
            Mimetype = mimetype,
            Title = title ?? fileName,
            FileName = fileName,
            FileSha256 = ByteString.CopyFrom(fileSha256),
            FileEncSha256 = ByteString.CopyFrom(fileEncSha256),
            MediaKey = ByteString.CopyFrom(mediaKey32),
            FileLength = fileLength,
            MediaKeyTimestamp = mediaKeyTimestampSeconds
        };
        if (!string.IsNullOrEmpty(caption)) doc.Caption = caption;
        if (pageCount is uint pc && pc > 0) doc.PageCount = pc;
        if (jpegThumbnail is { Length: > 0 }) doc.JpegThumbnail = ByteString.CopyFrom(jpegThumbnail);
        if (!string.IsNullOrWhiteSpace(thumbnailDirectPath)) doc.ThumbnailDirectPath = thumbnailDirectPath;
        if (thumbnailSha256 is { Length: > 0 }) doc.ThumbnailSha256 = ByteString.CopyFrom(thumbnailSha256);
        if (thumbnailEncSha256 is { Length: > 0 }) doc.ThumbnailEncSha256 = ByteString.CopyFrom(thumbnailEncSha256);
        if (thumbnailWidth is uint tw && tw > 0) doc.ThumbnailWidth = tw;
        if (thumbnailHeight is uint th && th > 0) doc.ThumbnailHeight = th;
        if (contextInfo is not null) doc.ContextInfo = contextInfo.Clone();
        var inner = new Message { DocumentMessage = doc };
        return !string.IsNullOrEmpty(caption)
            ? new Message { DocumentWithCaptionMessage = new Message.Types.FutureProofMessage { Message = inner } }
            : inner;
    }

    public static Message BuildScheduledCallEdit(
        MessageKey key,
        Message.Types.ScheduledCallEditMessage.Types.EditType editType = Message.Types.ScheduledCallEditMessage.Types.EditType.Cancel)
    {
        ArgumentNullException.ThrowIfNull(key);
        return new Message
        {
            ScheduledCallEditMessage = new Message.Types.ScheduledCallEditMessage
            {
                Key = key.Clone(),
                EditType = editType
            }
        };
    }

    public static ContextInfo? BuildQuoteContextInfo(
        MessageKey? quotedKey,
        Message? quotedMessage = null,
        string? quotedParticipantJid = null,
        bool isCrossChatQuote = false)
    {
        if (quotedKey is null || string.IsNullOrEmpty(quotedKey.Id))
        {
            return null;
        }

        var ctx = new ContextInfo
        {
            StanzaId = quotedKey.Id,
            QuotedMessage = quotedMessage?.Clone() ?? new Message { Conversation = string.Empty }
        };
        if (isCrossChatQuote && !string.IsNullOrEmpty(quotedKey.RemoteJid))
        {
            ctx.RemoteJid = quotedKey.RemoteJid;
        }
        if (!string.IsNullOrEmpty(quotedParticipantJid))
        {
            ctx.Participant = quotedParticipantJid;
        }
        else if (quotedKey.HasParticipant && !string.IsNullOrEmpty(quotedKey.Participant))
        {
            ctx.Participant = quotedKey.Participant;
        }
        return ctx;
    }

    public static Message BuildListResponseMessage(
        string selectedRowId,
        string title,
        string? description = null,
        ContextInfo? contextInfo = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(selectedRowId);
        ArgumentException.ThrowIfNullOrEmpty(title);

        var msg = new Message.Types.ListResponseMessage
        {
            Title = title,
            ListType = Message.Types.ListResponseMessage.Types.ListType.SingleSelect,
            SingleSelectReply = new Message.Types.ListResponseMessage.Types.SingleSelectReply
            {
                SelectedRowId = selectedRowId
            }
        };
        if (!string.IsNullOrEmpty(description))
        {
            msg.Description = description;
        }
        if (contextInfo is not null)
        {
            msg.ContextInfo = contextInfo.Clone();
        }
        return new Message { ListResponseMessage = msg };
    }

    public static Message BuildButtonsResponseMessage(
        string selectedButtonId,
        string selectedDisplayText,
        ContextInfo? contextInfo = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(selectedButtonId);
        ArgumentException.ThrowIfNullOrEmpty(selectedDisplayText);

        var msg = new Message.Types.ButtonsResponseMessage
        {
            SelectedButtonId = selectedButtonId,
            SelectedDisplayText = selectedDisplayText,
            Type = Message.Types.ButtonsResponseMessage.Types.Type.DisplayText
        };
        if (contextInfo is not null)
        {
            msg.ContextInfo = contextInfo.Clone();
        }
        return new Message { ButtonsResponseMessage = msg };
    }

    public static Message BuildTemplateButtonReplyMessage(
        string selectedId,
        string selectedDisplayText,
        uint selectedIndex = 0,
        uint? selectedCarouselCardIndex = null,
        ContextInfo? contextInfo = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(selectedId);
        ArgumentException.ThrowIfNullOrEmpty(selectedDisplayText);

        var msg = new Message.Types.TemplateButtonReplyMessage
        {
            SelectedId = selectedId,
            SelectedDisplayText = selectedDisplayText,
            SelectedIndex = selectedIndex
        };
        if (selectedCarouselCardIndex is uint cardIdx)
        {
            msg.SelectedCarouselCardIndex = cardIdx;
        }
        if (contextInfo is not null)
        {
            msg.ContextInfo = contextInfo.Clone();
        }
        return new Message { TemplateButtonReplyMessage = msg };
    }

    public static Message BuildInteractiveNativeFlowResponseMessage(
        string name,
        string paramsJson,
        string? bodyText = null,
        int version = 1,
        Message.Types.InteractiveResponseMessage.Types.Body.Types.Format format = Message.Types.InteractiveResponseMessage.Types.Body.Types.Format.Default,
        ContextInfo? contextInfo = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentException.ThrowIfNullOrEmpty(paramsJson);

        var msg = new Message.Types.InteractiveResponseMessage
        {
            NativeFlowResponseMessage = new Message.Types.InteractiveResponseMessage.Types.NativeFlowResponseMessage
            {
                Name = name,
                ParamsJson = paramsJson,
                Version = version
            }
        };
        if (!string.IsNullOrEmpty(bodyText) || format != Message.Types.InteractiveResponseMessage.Types.Body.Types.Format.Default)
        {
            var body = new Message.Types.InteractiveResponseMessage.Types.Body { Format = format };
            if (!string.IsNullOrEmpty(bodyText)) body.Text = bodyText;
            msg.Body = body;
        }
        if (contextInfo is not null)
        {
            msg.ContextInfo = contextInfo.Clone();
        }
        return new Message { InteractiveResponseMessage = msg };
    }
}
