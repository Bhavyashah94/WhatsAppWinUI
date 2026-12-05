using System.Collections.Concurrent;
using Google.Protobuf;
using Whatsapp;
using WhatsApp.Protocol.Abstractions;
using WhatsApp.Protocol.Binary;
using WhatsApp.Protocol.Binary.Stanzas;
using WhatsApp.Protocol.Crypto;
using WhatsApp.Protocol.HistorySync;
using WhatsApp.Protocol.Signal;

namespace WhatsApp.Api;

public sealed record SendMessageResult(
    string MessageId,
    string ChatJid,
    int TargetDeviceCount,
    string? Phash,
    bool AckReceived = false);

/// <summary>
/// Outbound 1:1 DM, companion <see cref="DeviceSentMessage"/> sync, Group <c>SenderKey</c> +
/// selective <c>SKDM</c> fan-out (<c>phashV2</c>), Privacy Reporting Token attachment,
/// and PDO <c>PLACEHOLDER_MESSAGE_RESEND</c> requester.
/// </summary>
public sealed class MessageSender
{
    public static readonly TimeSpan DefaultAckTimeout = TimeSpan.FromSeconds(30);

    private readonly NoiseSessionSocket _socket;
    private readonly UsyncClient _usync;
    private readonly PreKeyFetchClient _preKeyFetcher;
    private readonly IWhatsAppBackend _backend;
    private readonly ILidPnCache _lidPnCache;
    private readonly DeviceCredentials _credentials;
    private readonly RetryCoordinator _retryCoordinator;
    private readonly TimeProvider _timeProvider;
    private readonly IHttpClient? _httpClient;
    private readonly MediaTransferClient? _mediaTransfer;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<(string? ErrorCode, string? ErrorText)>> _ackWaiters = new(StringComparer.Ordinal);
    private long _msgSeq;

    public MessageSender(
        NoiseSessionSocket socket,
        UsyncClient usync,
        PreKeyFetchClient preKeyFetcher,
        IWhatsAppBackend backend,
        ILidPnCache lidPnCache,
        DeviceCredentials credentials,
        RetryCoordinator retryCoordinator,
        TimeProvider? timeProvider = null,
        IHttpClient? httpClient = null,
        MediaTransferClient? mediaTransfer = null)
    {
        _socket = socket ?? throw new ArgumentNullException(nameof(socket));
        _usync = usync ?? throw new ArgumentNullException(nameof(usync));
        _preKeyFetcher = preKeyFetcher ?? throw new ArgumentNullException(nameof(preKeyFetcher));
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
        _lidPnCache = lidPnCache ?? throw new ArgumentNullException(nameof(lidPnCache));
        _credentials = credentials ?? throw new ArgumentNullException(nameof(credentials));
        _retryCoordinator = retryCoordinator ?? throw new ArgumentNullException(nameof(retryCoordinator));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _httpClient = httpClient;
        _mediaTransfer = mediaTransfer;
    }

    public string NextMessageId()
    {
        long n = Interlocked.Increment(ref _msgSeq);
        long ts = _timeProvider.GetUtcNow().ToUnixTimeSeconds();
        return $"3EB0{ts:X8}{n:X6}";
    }

    public Task<SendMessageResult> SendTextAsync(
        Jid toJid,
        string text,
        IReadOnlyList<Jid>? groupParticipants = null,
        string? messageId = null,
        bool includeReportingToken = true,
        IReadOnlyList<Jid>? mentionedJids = null,
        bool mentionAll = false,
        bool awaitServerAck = false,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(text);
        Message msg = (mentionedJids is { Count: > 0 } || mentionAll)
            ? RichMessageBuilders.BuildMentionText(text, mentionedJids?.Select(j => j.ToNonAdString()).ToArray(), mentionAll)
            : new Message { Conversation = text };
        if (toJid.IsNewsletter())
        {
            return SendNewsletterMessageAsync(toJid, msg, messageId, awaitServerAck: awaitServerAck, ct: ct);
        }
        if (toJid.IsGroup())
        {
            if (groupParticipants is null)
            {
                throw new ArgumentException("Group participant JIDs are required when sending to a @g.us chat.", nameof(groupParticipants));
            }
            return SendGroupMessageAsync(toJid, msg, groupParticipants, messageId, includeReportingToken: includeReportingToken, awaitServerAck: awaitServerAck, ct: ct);
        }

        return SendDmAsync(toJid, msg, messageId, includeReportingToken: includeReportingToken, awaitServerAck: awaitServerAck, ct: ct);
    }

    public async Task<SendMessageResult> SendNewsletterMessageAsync(
        Jid channelJid,
        Message message,
        string? messageId = null,
        string? stanzaTypeOverride = null,
        IReadOnlyList<Node>? extraNodes = null,
        bool awaitServerAck = false,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (!channelJid.IsNewsletter())
        {
            throw new ArgumentException($"Expected a @newsletter JID, got '{channelJid}'.", nameof(channelJid));
        }

        string msgId = string.IsNullOrWhiteSpace(messageId) ? NextMessageId() : messageId;
        Jid channelBare = channelJid.ToNonAd();
        Node stanza = MessageStanzas.BuildNewsletterPlaintextStanza(
            msgId,
            channelBare,
            message,
            stanzaTypeOverride,
            extraNodes);

        var (ackReceived, errCode, errText) = await SendWithOptionalAckWaitAsync(stanza, msgId, awaitServerAck, ct).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(errCode))
        {
            throw new InvalidOperationException($"Newsletter publish failed for '{msgId}': error={errCode} ({errText ?? "unknown"})");
        }

        string ownBare = (_credentials.Lid ?? _credentials.Pn)?.ToNonAdString() ?? channelBare.ToString();
        await PersistSentMetadataAsync(msgId, channelBare.ToString(), ownBare, message, messageSecret32: null, ct).ConfigureAwait(false);
        return new SendMessageResult(msgId, channelBare.ToString(), TargetDeviceCount: 0, Phash: null, ackReceived);
    }

    public async Task<SendMessageResult> SendDmAsync(
        Jid toJid,
        Message message,
        string? messageId = null,
        bool includeReportingToken = true,
        bool allowCachedDeviceLists = true,
        string? editAttribute = null,
        string? category = null,
        IReadOnlyList<Node>? extraNodes = null,
        bool awaitServerAck = false,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        Jid toBare = ResolveDmTargetBare(toJid);
        string msgId = string.IsNullOrWhiteSpace(messageId) ? NextMessageId() : messageId;

        Jid ownBare = GetOwnUserForAddressing(toBare);
        ushort ownDeviceId = GetOwnDeviceId();
        Jid ownFull = ownBare with { Device = ownDeviceId };

        var queryUsers = new List<Jid> { toBare };
        if (!string.Equals(ownBare.ToString(), toBare.ToString(), StringComparison.OrdinalIgnoreCase))
        {
            queryUsers.Add(ownBare);
        }

        IReadOnlyDictionary<string, ResolvedDeviceList> deviceLists =
            await _usync.GetDeviceListsAsync(queryUsers, UsyncContext.Message, allowCachedDeviceLists, ct).ConfigureAwait(false);

        var targetDevices = new List<Jid>();
        var allParticipantDevices = new List<Jid>();
        bool isSelfChat = string.Equals(ownBare.ToString(), toBare.ToString(), StringComparison.OrdinalIgnoreCase);

        if (deviceLists.TryGetValue(toBare.ToString(), out ResolvedDeviceList? peerList))
        {
            foreach (uint devId in peerList.DeviceIds)
            {
                Jid dev = toBare with { Device = (ushort)devId };
                allParticipantDevices.Add(dev);
                if (!isSelfChat || devId != ownDeviceId)
                {
                    targetDevices.Add(dev);
                }
            }
        }
        else
        {
            allParticipantDevices.Add(toBare);
            if (!isSelfChat)
            {
                targetDevices.Add(toBare);
            }
        }

        if (!isSelfChat && deviceLists.TryGetValue(ownBare.ToString(), out ResolvedDeviceList? ownList))
        {
            foreach (uint devId in ownList.DeviceIds)
            {
                Jid dev = ownBare with { Device = (ushort)devId };
                allParticipantDevices.Add(dev);
                if (devId != ownDeviceId)
                {
                    targetDevices.Add(dev);
                }
            }
        }

        SessionEnsureResult ensured = await _preKeyFetcher.EnsureSessionsAsync(targetDevices, reason: null, ct).ConfigureAwait(false);
        var rejectedSet = ensured.RejectedDevices
            .Where(r => r.Code == 406)
            .Select(r => r.DeviceJid.ToProtocolAddress())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        Message msgToSend = message.Clone();
        ReportingTokenResult? reportingToken = null;
        if (includeReportingToken && category is null)
        {
            byte[]? preSecret = msgToSend.MessageContextInfo?.MessageSecret is { Length: 32 } ps ? ps.ToByteArray() : null;
            reportingToken = ReportingTokenGenerator.Generate(msgToSend, msgId, ownFull.ToString(), toBare.ToString(), existingSecret32: preSecret);
            if (reportingToken is not null)
            {
                msgToSend = ReportingTokenGenerator.AttachMessageContext(msgToSend, reportingToken.MessageSecret32, reportingToken.Version);
            }
        }

        byte[]? persistedMsgSecret32 = reportingToken?.MessageSecret32 is { Length: 32 } rtSec
            ? rtSec
            : (msgToSend.MessageContextInfo?.MessageSecret is { Length: 32 } cs ? cs.ToByteArray() : null);

        // Bot 1:1 targets need BotMessageSecret (= DeriveBaseBotKey(MessageSecret)) without raw MessageSecret,
        // whereas own companion DeviceSentMessage copies and cached retry state MUST keep raw MessageSecret
        // so Phone/Desktop/Web can decrypt subsequent bot <enc type="msmsg"> replies.
        Message dmWireMsg = msgToSend;
        if (toBare.IsBot())
        {
            dmWireMsg = msgToSend.Clone();
            dmWireMsg.MessageContextInfo ??= new MessageContextInfo();
            if (persistedMsgSecret32 is { Length: 32 } && !dmWireMsg.MessageContextInfo.HasBotMessageSecret)
            {
                dmWireMsg.MessageContextInfo.BotMessageSecret = ByteString.CopyFrom(
                    BotMessageCrypto.DeriveBaseBotKey(persistedMsgSecret32));
            }
            dmWireMsg.MessageContextInfo.ClearMessageSecret();
            if (dmWireMsg.ProtocolMessage?.Key is { } pmKey)
            {
                pmKey.ClearRemoteJid();
                pmKey.ClearParticipant();
            }
        }

        byte[] unpaddedBytes = msgToSend.ToByteArray();
        byte[] paddedDm = MessageFraming.PadMessageV2(dmWireMsg.ToByteArray());
        string? dsmPhash = allParticipantDevices.Count > 1
            ? MessageFraming.ComputeParticipantListHash(allParticipantDevices)
            : null;
        Message dsmMsg = MessageFraming.WrapDeviceSentMessage(msgToSend, toBare.ToString());
        if (!string.IsNullOrEmpty(dsmPhash))
        {
            dsmMsg.DeviceSentMessage.Phash = dsmPhash;
        }
        byte[] paddedDsm = MessageFraming.EncodeAndPadMessage(dsmMsg);

        var encryptedDevices = new List<(Jid DeviceJid, string EncType, byte[] Ciphertext)>(targetDevices.Count);
        bool anyPkmsg = false;

        foreach (Jid dev in targetDevices)
        {
            if (rejectedSet.Contains(dev.ToProtocolAddress()) || !ensured.Sessions.TryGetValue(dev, out SignalSession? session))
            {
                continue;
            }

            bool isOwnCompanion = string.Equals(dev.User, ownBare.User, StringComparison.OrdinalIgnoreCase)
                && dev.Server == ownBare.Server;
            byte[] plaintext = isOwnCompanion ? paddedDsm : paddedDm;
            SignalEncryptedPayload enc = SignalCipher.Encrypt(session, plaintext, _credentials.IdentityKey, _credentials.RegistrationId);
            await _backend.Signal.SaveSessionAsync(dev.ToProtocolAddress(), session, ct).ConfigureAwait(false);

            string encType = enc.WireType;
            if (enc.Type == SignalCiphertextType.PreKeyMessage)
            {
                anyPkmsg = true;
            }
            encryptedDevices.Add((dev, encType, enc.Bytes));
        }

        string stanzaType = MessageStanzas.ClassifyStanzaType(msgToSend);
        string? mediaType = MessageStanzas.ClassifyMediaType(msgToSend);
        string? resolvedEditAttr = ResolveEditAttribute(msgToSend, editAttribute);
        bool hideDecryptFail = MessageStanzas.ShouldHideDecryptFail(msgToSend, resolvedEditAttr);
        Jid? peerRecipientPn = isSelfChat && toBare.IsLid() ? _credentials.Pn?.ToNonAd() : null;
        IReadOnlyList<Node>? resolvedExtraNodes = AppendInferredMetaIfAbsent(msgToSend, extraNodes);
        if ((resolvedExtraNodes is null || !resolvedExtraNodes.Any(n => string.Equals(n.Tag, "biz", StringComparison.Ordinal)))
            && MessageStanzas.InferBizNode(msgToSend) is { } bizNode)
        {
            resolvedExtraNodes = resolvedExtraNodes is { Count: > 0 }
                ? [.. resolvedExtraNodes, bizNode]
                : [bizNode];
        }
        if (toBare.IsBot() && (resolvedExtraNodes is null || !resolvedExtraNodes.Any(n => string.Equals(n.Tag, "bot", StringComparison.Ordinal))))
        {
            bool isFeedback = msgToSend.ProtocolMessage?.Type == Message.Types.ProtocolMessage.Types.Type.BotFeedbackMessage;
            bool isWelcome = msgToSend.ProtocolMessage?.Type == Message.Types.ProtocolMessage.Types.Type.RequestWelcomeMessage;
            var botAttrs = new Dictionary<string, NodeValue>(StringComparer.Ordinal)
            {
                ["type"] = isFeedback ? "feedback" : (isWelcome ? "request_welcome" : "prompt"),
                ["persona_type"] = "default",
                ["agent_engagement_type"] = "direct_chat"
            };
            var botNode = new Node("bot", botAttrs);
            resolvedExtraNodes = resolvedExtraNodes is { Count: > 0 }
                ? [.. resolvedExtraNodes, botNode]
                : [botNode];
        }

        Node stanza = MessageStanzas.BuildDmStanza(
            msgId,
            toBare,
            stanzaType,
            encryptedDevices,
            mediaType,
            hideDecryptFail,
            deviceIdentityBytes: anyPkmsg ? _credentials.AccountIdentityBytes : null,
            reportingToken: reportingToken,
            editAttribute: resolvedEditAttr,
            peerRecipientPn: peerRecipientPn,
            category: category,
            extraNodes: resolvedExtraNodes);

        var allowedUsers = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { toBare.ToString(), ownBare.ToString() };
        await _retryCoordinator.CacheSentMessageAsync(new CachedSentMessage(
            msgId,
            toBare,
            stanzaType,
            mediaType,
            hideDecryptFail,
            unpaddedBytes,
            AddressingMode: null,
            allowedUsers), ct).ConfigureAwait(false);

        var (ackReceived, errCode, errText) = await SendWithOptionalAckWaitAsync(stanza, msgId, awaitServerAck, ct)
            .ConfigureAwait(false);
        if (!string.IsNullOrEmpty(errCode))
        {
            throw new InvalidOperationException($"DM send failed for '{msgId}': error={errCode} ({errText ?? "unknown"})");
        }
        await PersistSentMetadataAsync(msgId, toBare.ToString(), ownBare.ToString(), msgToSend, persistedMsgSecret32, ct)
            .ConfigureAwait(false);

        return new SendMessageResult(msgId, toBare.ToString(), encryptedDevices.Count, dsmPhash, ackReceived);
    }

    public async Task<SendMessageResult> SendGroupMessageAsync(
        Jid groupJid,
        Message message,
        IReadOnlyList<Jid> participantUsers,
        string? messageId = null,
        bool includeReportingToken = true,
        bool allowCachedDeviceLists = true,
        string? editAttribute = null,
        string? addressingMode = null,
        IReadOnlyList<Node>? extraNodes = null,
        bool awaitServerAck = false,
        IReadOnlyList<Jid>? botFanoutTargets = null,
        string? botEngagementType = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(participantUsers);

        Jid groupBare = groupJid.ToNonAd();
        string groupStr = groupBare.ToString();
        string msgId = string.IsNullOrWhiteSpace(messageId) ? NextMessageId() : messageId;

        bool preferLid = string.Equals(addressingMode, "lid", StringComparison.OrdinalIgnoreCase)
            || participantUsers.Any(p => p.IsLid());
        Jid ownBare = preferLid && _credentials.Lid is Jid lid ? lid.ToNonAd() : (_credentials.Pn?.ToNonAd() ?? _credentials.Lid!.Value.ToNonAd());
        ushort ownDeviceId = GetOwnDeviceId();
        Jid ownFull = ownBare with { Device = ownDeviceId };
        string ownSenderAddr = ownFull.ToProtocolAddress();

        var uniqueUsers = new List<Jid>();
        var seenUsers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var memberBotUsers = new List<Jid>();
        var seenBots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Jid p in participantUsers.Append(ownBare))
        {
            Jid b = p.ToNonAd();
            if (b.IsBot())
            {
                if (seenBots.Add(b.ToString()))
                {
                    memberBotUsers.Add(b);
                }
                continue;
            }
            if (seenUsers.Add(b.ToString()))
            {
                uniqueUsers.Add(b);
            }
        }

        IReadOnlyDictionary<string, ResolvedDeviceList> deviceLists =
            await _usync.GetDeviceListsAsync(uniqueUsers, UsyncContext.Message, allowCachedDeviceLists, ct).ConfigureAwait(false);

        var allDevices = new List<Jid>();
        foreach (Jid user in uniqueUsers)
        {
            if (deviceLists.TryGetValue(user.ToString(), out ResolvedDeviceList? list))
            {
                foreach (uint devId in list.DeviceIds)
                {
                    if (devId == 99) continue; // WAWebDBDeviceListFanout: exclude hosted devices from group fanout
                    allDevices.Add(user with { Device = (ushort)devId });
                }
            }
            else
            {
                allDevices.Add(user);
            }
        }

        var phashDevices = new List<Jid>(allDevices.Count + memberBotUsers.Count);
        phashDevices.AddRange(allDevices);
        foreach (Jid mb in memberBotUsers)
        {
            phashDevices.Add(mb with { Device = 0 });
        }
        string phash = MessageFraming.ComputeParticipantListHash(phashDevices);

        byte[]? skBytes = await _backend.Signal.GetSenderKeyAsync(groupStr, ownSenderAddr, ct).ConfigureAwait(false);
        SenderKeyRecord senderRecord = skBytes is { Length: > 0 }
            ? SignalStateCodec.DeserializeSenderKeyRecord(skBytes)
            : new SenderKeyRecord();

        byte[] skdmBytes = SenderKeyCipher.CreateDistribution(senderRecord);

        IReadOnlySet<string> distributedDevices = await _backend.Signal.GetSenderKeyDistributedDevicesAsync(groupStr, ct)
            .ConfigureAwait(false);

        string ownFullStr = ownFull.ToString();
        var needSkdmDevices = allDevices
            .Where(d => !string.Equals(d.ToString(), ownFullStr, StringComparison.OrdinalIgnoreCase)
                && !distributedDevices.Contains(d.ToString()))
            .ToArray();

        var skdmTargets = new List<(Jid DeviceJid, string EncType, byte[] SkdmCiphertext)>(needSkdmDevices.Length);
        var newlyDistributed = new List<string>(needSkdmDevices.Length);
        bool anyPkmsg = false;

        if (needSkdmDevices.Length > 0)
        {
            SessionEnsureResult ensured = await _preKeyFetcher.EnsureSessionsAsync(needSkdmDevices, reason: null, ct).ConfigureAwait(false);
            var rejectedSet = ensured.RejectedDevices
                .Where(r => r.Code == 406)
                .Select(r => r.DeviceJid.ToProtocolAddress())
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            byte[] paddedSkdm = MessageFraming.EncodeAndPadSkdmWrapper(groupStr, skdmBytes);

            foreach (Jid targetDev in needSkdmDevices)
            {
                if (rejectedSet.Contains(targetDev.ToProtocolAddress()) || !ensured.Sessions.TryGetValue(targetDev, out SignalSession? session))
                {
                    continue;
                }

                SignalEncryptedPayload enc = SignalCipher.Encrypt(session, paddedSkdm, _credentials.IdentityKey, _credentials.RegistrationId);
                await _backend.Signal.SaveSessionAsync(targetDev.ToProtocolAddress(), session, ct).ConfigureAwait(false);

                string encType = enc.WireType;
                if (enc.Type == SignalCiphertextType.PreKeyMessage)
                {
                    anyPkmsg = true;
                }

                skdmTargets.Add((targetDev, encType, enc.Bytes));
                newlyDistributed.Add(targetDev.ToString());
            }
        }

        Message msgToSend = message.Clone();
        ReportingTokenResult? reportingToken = null;
        if (includeReportingToken)
        {
            byte[]? preSecret = msgToSend.MessageContextInfo?.MessageSecret is { Length: 32 } ps ? ps.ToByteArray() : null;
            reportingToken = ReportingTokenGenerator.Generate(msgToSend, msgId, ownFull.ToString(), groupBare.ToString(), existingSecret32: preSecret);
            if (reportingToken is not null)
            {
                msgToSend = ReportingTokenGenerator.AttachMessageContext(msgToSend, reportingToken.MessageSecret32, reportingToken.Version);
            }
        }

        byte[] unpaddedBytes = msgToSend.ToByteArray();
        byte[] paddedGroupPayload = MessageFraming.PadMessageV2(unpaddedBytes);
        byte[] skmsgCiphertext = SenderKeyCipher.Encrypt(senderRecord, paddedGroupPayload);

        await _backend.Signal.SaveSenderKeyAsync(
            groupStr,
            ownSenderAddr,
            SignalStateCodec.SerializeSenderKeyRecord(senderRecord),
            ct).ConfigureAwait(false);

        string stanzaType = MessageStanzas.ClassifyStanzaType(msgToSend);
        string? mediaType = MessageStanzas.ClassifyMediaType(msgToSend);
        string? resolvedEditAttr = ResolveEditAttribute(msgToSend, editAttribute);
        bool hideDecryptFail = MessageStanzas.ShouldHideDecryptFail(msgToSend, resolvedEditAttr);
        IReadOnlyList<Node>? resolvedExtraNodes = AppendInferredMetaIfAbsent(msgToSend, extraNodes);

        var combinedBotTargets = new List<Jid>();
        var seenAllBots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Jid mb in memberBotUsers)
        {
            Jid bDev = mb.ToNonAd() with { Device = 0 };
            if (seenAllBots.Add(bDev.ToString())) combinedBotTargets.Add(bDev);
        }
        if (botFanoutTargets is not null)
        {
            foreach (Jid bt in botFanoutTargets)
            {
                Jid bDev = bt.ToNonAd() with { Device = 0 };
                if (seenAllBots.Add(bDev.ToString())) combinedBotTargets.Add(bDev);
            }
        }

        if (combinedBotTargets.Count > 0 && (extraNodes is null || !extraNodes.Any(n => string.Equals(n.Tag, "bot", StringComparison.Ordinal))))
        {
            byte[]? effectiveSecret32 = reportingToken?.MessageSecret32
                ?? (msgToSend.MessageContextInfo?.MessageSecret is { Length: 32 } ms ? ms.ToByteArray() : null);

            Message botProto = msgToSend.Clone();
            botProto.MessageContextInfo ??= new MessageContextInfo();
            botProto.MessageContextInfo.ClearMessageSecret();
            if (effectiveSecret32 is { Length: 32 })
            {
                botProto.MessageContextInfo.BotMessageSecret = ByteString.CopyFrom(BotMessageCrypto.DeriveBaseBotKey(effectiveSecret32));
            }
            ReplaceBotMentionWithDisplayName(botProto, combinedBotTargets[0]);
            byte[] paddedBotProto = MessageFraming.EncodeAndPadMessage(botProto);

            SessionEnsureResult botEnsured = await _preKeyFetcher.EnsureSessionsAsync(combinedBotTargets, reason: null, ct).ConfigureAwait(false);
            Jid primaryBot = combinedBotTargets[0];
            if (botEnsured.Sessions.TryGetValue(primaryBot, out SignalSession? botSession))
            {
                SignalEncryptedPayload botEnc = SignalCipher.Encrypt(botSession, paddedBotProto, _credentials.IdentityKey, _credentials.RegistrationId);
                await _backend.Signal.SaveSessionAsync(primaryBot.ToProtocolAddress(), botSession, ct).ConfigureAwait(false);
                if (botEnc.Type == SignalCiphertextType.PreKeyMessage)
                {
                    anyPkmsg = true;
                }

                string effectiveEngagement = !string.IsNullOrEmpty(botEngagementType)
                    ? botEngagementType
                    : (memberBotUsers.Count > 0 ? "member" : "invoked");
                bool isFeedback = msgToSend.ProtocolMessage?.Type == Message.Types.ProtocolMessage.Types.Type.BotFeedbackMessage;
                Node botNode = MessageStanzas.BuildBotFanoutNode(
                    primaryBot,
                    botEnc.WireType,
                    botEnc.Bytes,
                    agentEngagementType: effectiveEngagement,
                    mediaType: memberBotUsers.Count > 0 ? mediaType : null,
                    isFeedback: isFeedback);

                var withBot = new List<Node>((resolvedExtraNodes?.Count ?? 0) + 1);
                if (resolvedExtraNodes is not null) withBot.AddRange(resolvedExtraNodes);
                withBot.Add(botNode);
                resolvedExtraNodes = withBot;
            }
        }

        Node stanza = MessageStanzas.BuildGroupStanza(
            msgId,
            groupBare,
            stanzaType,
            skmsgCiphertext,
            mediaType,
            hideDecryptFail,
            phash,
            skdmTargets,
            deviceIdentityBytes: anyPkmsg ? _credentials.AccountIdentityBytes : null,
            reportingToken: reportingToken,
            editAttribute: resolvedEditAttr,
            addressingMode: addressingMode,
            extraNodes: resolvedExtraNodes);

        var allowedRecipients = new HashSet<string>(seenUsers, StringComparer.OrdinalIgnoreCase);
        foreach (Jid bt in combinedBotTargets)
        {
            allowedRecipients.Add(bt.ToNonAdString());
        }

        await _retryCoordinator.CacheSentMessageAsync(new CachedSentMessage(
            msgId,
            groupBare,
            stanzaType,
            mediaType,
            hideDecryptFail,
            unpaddedBytes,
            addressingMode,
            allowedRecipients), ct).ConfigureAwait(false);

        var (ackReceived, errCode, errText) = await SendWithOptionalAckWaitAsync(stanza, msgId, awaitServerAck, ct)
            .ConfigureAwait(false);
        if (!string.IsNullOrEmpty(errCode))
        {
            throw new InvalidOperationException($"Group send failed for '{msgId}': error={errCode} ({errText ?? "unknown"})");
        }

        if (newlyDistributed.Count > 0)
        {
            await _backend.Signal.MarkSenderKeyDistributedAsync(groupStr, newlyDistributed, ct).ConfigureAwait(false);
        }

        await PersistSentMetadataAsync(msgId, groupStr, ownBare.ToString(), msgToSend, reportingToken?.MessageSecret32, ct)
            .ConfigureAwait(false);

        return new SendMessageResult(msgId, groupStr, phashDevices.Count, phash, ackReceived);
    }

    /// <summary>
    /// Sends a quoted reply text message in a DM or group chat.
    /// </summary>
    public Task<SendMessageResult> SendReplyTextAsync(
        Jid toJid,
        string text,
        MessageKey quotedKey,
        Message quotedMessage,
        IReadOnlyList<Jid>? groupParticipants = null,
        string? messageId = null,
        IReadOnlyList<Jid>? mentionedJids = null,
        bool mentionAll = false,
        bool awaitServerAck = false,
        CancellationToken ct = default)
    {
        string[]? mentions = mentionedJids?.Select(j => j.ToNonAdString()).ToArray();
        Message reply = RichMessageBuilders.BuildReplyText(text, quotedKey, quotedMessage, mentionedJids: mentions, mentionAll: mentionAll);
        return SendRichMessageAsync(toJid, reply, groupParticipants, messageId, awaitServerAck: awaitServerAck, ct: ct);
    }

    private MessageKey BuildTargetMessageKey(Jid toJid, string messageId, bool fromMe, string? participant)
    {
        var key = new MessageKey
        {
            RemoteJid = toJid.ToNonAdString(),
            FromMe = fromMe,
            Id = messageId
        };
        if (toJid.Server == Server.Group)
        {
            string? resolvedParticipant = !string.IsNullOrWhiteSpace(participant)
                ? participant
                : (fromMe ? GetOwnUserForAddressing(toJid).ToNonAdString() : null);
            if (!string.IsNullOrWhiteSpace(resolvedParticipant))
            {
                key.Participant = resolvedParticipant;
            }
        }
        return key;
    }

    public Task<SendMessageResult> SendReplyTextAsync(
        Jid toJid,
        string text,
        string quotedMessageId,
        bool quotedFromMe,
        string? quotedParticipant = null,
        string? quotedText = null,
        IReadOnlyList<Jid>? groupParticipants = null,
        string? messageId = null,
        IReadOnlyList<Jid>? mentionedJids = null,
        bool mentionAll = false,
        bool awaitServerAck = false,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(quotedMessageId);
        MessageKey quotedKey = BuildTargetMessageKey(toJid, quotedMessageId, quotedFromMe, quotedParticipant);
        var quotedMessage = new Message
        {
            Conversation = quotedText ?? string.Empty
        };
        return SendReplyTextAsync(toJid, text, quotedKey, quotedMessage, groupParticipants, messageId, mentionedJids, mentionAll, awaitServerAck, ct);
    }

    public Task<SendMessageResult> SendReactionAsync(
        Jid toJid,
        string targetMessageId,
        bool targetFromMe,
        string emojiText,
        string? targetParticipant = null,
        IReadOnlyList<Jid>? groupParticipants = null,
        bool awaitServerAck = false,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetMessageId);
        MessageKey targetKey = BuildTargetMessageKey(toJid, targetMessageId, targetFromMe, targetParticipant);
        return SendReactionAsync(toJid, targetKey, emojiText, encrypted: false, parentOriginalSenderJid: null, groupParticipants, awaitServerAck, ct);
    }

    public Task<SendMessageResult> SendTextEditAsync(
        Jid toJid,
        string originalMessageId,
        bool originalFromMe,
        string newText,
        string? originalParticipant = null,
        IReadOnlyList<Jid>? groupParticipants = null,
        bool awaitServerAck = false,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(originalMessageId);
        ArgumentException.ThrowIfNullOrWhiteSpace(newText);
        MessageKey originalKey = BuildTargetMessageKey(toJid, originalMessageId, originalFromMe, originalParticipant);
        var newContent = new Message { Conversation = newText };
        return SendMessageEditAsync(toJid, originalKey, newContent, preferSecretEncrypted: false, originalParticipant, groupParticipants, awaitServerAck, ct);
    }

    public Task<SendMessageResult> SendRevokeAsync(
        Jid toJid,
        string targetMessageId,
        bool targetFromMe,
        string? targetParticipant = null,
        bool isAdminRevoke = false,
        IReadOnlyList<Jid>? groupParticipants = null,
        bool awaitServerAck = false,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetMessageId);
        MessageKey targetKey = BuildTargetMessageKey(toJid, targetMessageId, targetFromMe, targetParticipant);
        return SendRevokeAsync(toJid, targetKey, isAdminRevoke, groupParticipants, awaitServerAck, ct);
    }

    public Task<SendMessageResult> SendReactionAsync(
        Jid toJid,
        MessageKey targetKey,
        string emojiText,
        bool encrypted = false,
        string? parentOriginalSenderJid = null,
        IReadOnlyList<Jid>? groupParticipants = null,
        bool awaitServerAck = false,
        CancellationToken ct = default)
    {
        long nowMs = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        if (!encrypted)
        {
            Message rx = RichMessageBuilders.BuildReaction(targetKey, emojiText, nowMs);
            return SendRichMessageAsync(toJid, rx, groupParticipants, awaitServerAck: awaitServerAck, ct: ct);
        }

        return SendEncryptedReactionAsync(toJid, targetKey, emojiText, nowMs, parentOriginalSenderJid, groupParticipants, awaitServerAck, ct);
    }

    private async Task<SendMessageResult> SendEncryptedReactionAsync(
        Jid toJid,
        MessageKey targetKey,
        string emojiText,
        long nowMs,
        string? parentOriginalSenderJid,
        IReadOnlyList<Jid>? groupParticipants,
        bool awaitServerAck,
        CancellationToken ct)
    {
        (byte[] Secret, long? Timestamp)? stored = await _backend.MsgSecrets.GetMsgSecretAsync(targetKey.Id, ct).ConfigureAwait(false);
        if (stored is not { Secret.Length: 32 } entry)
        {
            throw new InvalidOperationException($"Parent message secret not found for '{targetKey.Id}'.");
        }

        string reactor = GetOwnUserForAddressing(toJid).ToNonAdString();
        string parentSender = parentOriginalSenderJid
            ?? (targetKey.HasParticipant && !string.IsNullOrEmpty(targetKey.Participant) ? targetKey.Participant : toJid.ToNonAdString());

        Message encRx = RichMessageBuilders.BuildEncReaction(targetKey, emojiText, nowMs, entry.Secret, parentSender, reactor);
        return await SendRichMessageAsync(toJid, encRx, groupParticipants, awaitServerAck: awaitServerAck, ct: ct).ConfigureAwait(false);
    }

    public async Task<SendMessageResult> SendMessageEditAsync(
        Jid toJid,
        MessageKey originalKey,
        Message newContent,
        bool preferSecretEncrypted = false,
        string? originalSenderJid = null,
        IReadOnlyList<Jid>? groupParticipants = null,
        bool awaitServerAck = false,
        CancellationToken ct = default)
    {
        long nowMs = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        Message editProto;

        if (preferSecretEncrypted
            && await _backend.MsgSecrets.GetMsgSecretAsync(originalKey.Id, ct).ConfigureAwait(false) is { Secret.Length: 32 } entry)
        {
            bool useLid = toJid.IsLid()
                || toJid.Server == Server.Bot
                || (toJid.IsGroup() && ((groupParticipants?.Any(p => p.IsLid()) == true)
                    || (!string.IsNullOrEmpty(originalSenderJid) && Jid.TryParse(originalSenderJid, out Jid os) && os.IsLid())));
            string editor = (useLid && _credentials.Lid is Jid lid
                ? lid.ToNonAd()
                : (_credentials.Pn?.ToNonAd() ?? _credentials.Lid!.Value.ToNonAd())).ToString();
            string origSender = originalSenderJid ?? editor;
            editProto = RichMessageBuilders.BuildSecretMessageEdit(originalKey, newContent, nowMs, entry.Secret, origSender, editor);
        }
        else
        {
            editProto = RichMessageBuilders.BuildLegacyMessageEdit(originalKey, newContent, nowMs);
        }

        SendMessageResult res = await SendRichMessageAsync(
            toJid,
            editProto,
            groupParticipants,
            editAttribute: RichMessageBuilders.EditAttrMessageEdit,
            awaitServerAck: awaitServerAck,
            ct: ct).ConfigureAwait(false);

        string? editedText = newContent.HasConversation
            ? newContent.Conversation
            : newContent.ExtendedTextMessage?.Text;
        await _backend.History.ApplyMessageEditAsync(res.ChatJid, originalKey.Id, editedText, nowMs / 1000, ct)
            .ConfigureAwait(false);
        return res;
    }

    public Task<SendMessageResult> SendRevokeAsync(
        Jid toJid,
        MessageKey targetKey,
        bool isAdminRevoke = false,
        IReadOnlyList<Jid>? groupParticipants = null,
        bool awaitServerAck = false,
        CancellationToken ct = default)
    {
        (Message revokeProto, string editAttr) = RichMessageBuilders.BuildRevoke(targetKey, isAdminRevoke);
        return SendRichMessageAsync(toJid, revokeProto, groupParticipants, editAttribute: editAttr, awaitServerAck: awaitServerAck, ct: ct);
    }

    public Task<SendMessageResult> SendPinInChatAsync(
        Jid toJid,
        MessageKey targetKey,
        bool pin,
        IReadOnlyList<Jid>? groupParticipants = null,
        bool awaitServerAck = false,
        uint durationSeconds = 604_800,
        CancellationToken ct = default)
    {
        long nowMs = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        Message msg = RichMessageBuilders.BuildPinInChat(targetKey, pin, nowMs, durationSeconds);
        return SendRichMessageAsync(
            toJid,
            msg,
            groupParticipants,
            editAttribute: RichMessageBuilders.EditAttrPinInChat,
            awaitServerAck: awaitServerAck,
            ct: ct);
    }

    public Task<SendMessageResult> SendKeepInChatAsync(
        Jid toJid,
        MessageKey targetKey,
        bool keep,
        IReadOnlyList<Jid>? groupParticipants = null,
        bool awaitServerAck = false,
        CancellationToken ct = default)
    {
        long nowMs = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        Message msg = RichMessageBuilders.BuildKeepInChat(targetKey, keep, nowMs);
        return SendRichMessageAsync(toJid, msg, groupParticipants, awaitServerAck: awaitServerAck, ct: ct);
    }

    public Task<SendMessageResult> SendPollAsync(
        Jid toJid,
        string question,
        IReadOnlyList<string> options,
        uint selectableCount = 1,
        int version = 3,
        string? quizCorrectOption = null,
        bool allowAddOption = false,
        IReadOnlyList<Jid>? groupParticipants = null,
        string? messageId = null,
        bool awaitServerAck = false,
        CancellationToken ct = default)
    {
        Message poll = RichMessageBuilders.BuildPollCreation(
            question, options, selectableCount, version, quizCorrectOption, allowAddOption);
        return SendRichMessageAsync(toJid, poll, groupParticipants, messageId, awaitServerAck: awaitServerAck, ct: ct);
    }

    public async Task<SendMessageResult> SendPollVoteAsync(
        Jid toJid,
        MessageKey pollKey,
        IReadOnlyList<string> selectedOptions,
        string pollCreatorJid,
        IReadOnlyList<Jid>? groupParticipants = null,
        bool awaitServerAck = false,
        CancellationToken ct = default)
    {
        (byte[] Secret, long? Timestamp)? stored = await _backend.MsgSecrets.GetMsgSecretAsync(pollKey.Id, ct).ConfigureAwait(false);
        if (stored is not { Secret.Length: 32 } entry)
        {
            throw new InvalidOperationException($"Poll encryption secret not found for '{pollKey.Id}'.");
        }

        string voter = GetOwnUserForAddressing(toJid).ToNonAdString();
        long nowMs = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        Message voteMsg = RichMessageBuilders.BuildPollVote(pollKey, selectedOptions, entry.Secret, pollCreatorJid, voter, nowMs);
        return await SendRichMessageAsync(toJid, voteMsg, groupParticipants, awaitServerAck: awaitServerAck, ct: ct).ConfigureAwait(false);
    }

    public Task<SendMessageResult> SendEventAsync(
        Jid toJid,
        string name,
        string? description,
        long startTimeSeconds,
        long? endTimeSeconds = null,
        string? locationName = null,
        string? joinLink = null,
        IReadOnlyList<Jid>? groupParticipants = null,
        bool awaitServerAck = false,
        CancellationToken ct = default)
    {
        Message evt = RichMessageBuilders.BuildEvent(name, description, startTimeSeconds, endTimeSeconds, locationName, joinLink);
        return SendRichMessageAsync(toJid, evt, groupParticipants, awaitServerAck: awaitServerAck, ct: ct);
    }

    public async Task<SendMessageResult> SendEventResponseAsync(
        Jid toJid,
        MessageKey eventKey,
        Message.Types.EventResponseMessage.Types.EventResponseType responseType,
        string eventCreatorJid,
        int extraGuests = 0,
        IReadOnlyList<Jid>? groupParticipants = null,
        bool awaitServerAck = false,
        CancellationToken ct = default)
    {
        (byte[] Secret, long? Timestamp)? stored = await _backend.MsgSecrets.GetMsgSecretAsync(eventKey.Id, ct).ConfigureAwait(false);
        if (stored is not { Secret.Length: 32 } entry)
        {
            throw new InvalidOperationException($"Event secret not found for '{eventKey.Id}'.");
        }

        string responder = GetOwnUserForAddressing(toJid).ToNonAdString();
        long nowMs = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        Message resp = RichMessageBuilders.BuildEventResponse(eventKey, responseType, nowMs, entry.Secret, eventCreatorJid, responder, extraGuests);
        return await SendRichMessageAsync(toJid, resp, groupParticipants, awaitServerAck: awaitServerAck, ct: ct).ConfigureAwait(false);
    }

    public async Task<SendMessageResult> SendEventEditAsync(
        Jid toJid,
        MessageKey eventKey,
        string name,
        long startTimeSeconds,
        string eventCreatorJid,
        bool isCanceled = false,
        bool isScheduleCall = false,
        string? description = null,
        long? endTimeSeconds = null,
        string? locationName = null,
        string? joinLink = null,
        bool extraGuestsAllowed = true,
        IReadOnlyList<Jid>? groupParticipants = null,
        bool awaitServerAck = false,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(eventKey);
        (byte[] Secret, long? Timestamp)? stored = await _backend.MsgSecrets.GetMsgSecretAsync(eventKey.Id, ct).ConfigureAwait(false);
        if (stored is not { Secret.Length: 32 } entry)
        {
            throw new InvalidOperationException($"Event secret not found for '{eventKey.Id}'.");
        }

        string editor = GetOwnUserForAddressing(toJid).ToNonAdString();
        long nowMs = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        var editedEvent = new Message.Types.EventMessage
        {
            Name = name,
            StartTime = startTimeSeconds,
            ExtraGuestsAllowed = extraGuestsAllowed,
            IsScheduleCall = isScheduleCall,
            IsCanceled = isCanceled
        };
        if (!string.IsNullOrEmpty(description)) editedEvent.Description = description;
        if (endTimeSeconds is long et && et > 0) editedEvent.EndTime = et;
        if (!string.IsNullOrEmpty(joinLink)) editedEvent.JoinLink = joinLink;
        if (!string.IsNullOrEmpty(locationName)) editedEvent.Location = new Message.Types.LocationMessage { Name = locationName };

        Message msg = RichMessageBuilders.BuildEventEdit(eventKey, editedEvent, nowMs, entry.Secret, eventCreatorJid, editor);
        return await SendRichMessageAsync(toJid, msg, groupParticipants, awaitServerAck: awaitServerAck, ct: ct).ConfigureAwait(false);
    }

    public Task<SendMessageResult> SendContactAsync(
        Jid toJid,
        string displayName,
        string vcard,
        IReadOnlyList<Jid>? groupParticipants = null,
        string? messageId = null,
        bool awaitServerAck = false,
        CancellationToken ct = default)
    {
        Message contactMsg = RichMessageBuilders.BuildContact(displayName, vcard);
        return SendRichMessageAsync(toJid, contactMsg, groupParticipants, messageId, awaitServerAck: awaitServerAck, ct: ct);
    }

    public Task<SendMessageResult> SendLocationAsync(
        Jid toJid,
        double latitude,
        double longitude,
        string? name = null,
        string? address = null,
        string? url = null,
        IReadOnlyList<Jid>? groupParticipants = null,
        string? messageId = null,
        bool awaitServerAck = false,
        CancellationToken ct = default)
    {
        Message locMsg = RichMessageBuilders.BuildLocation(latitude, longitude, name, address, url);
        return SendRichMessageAsync(toJid, locMsg, groupParticipants, messageId, awaitServerAck: awaitServerAck, ct: ct);
    }

    public Task<SendMessageResult> SendDraftSyncAsync(
        Jid chatJid,
        string? draftText,
        DraftMessageSync.Types.ClearReason? clearReason = null,
        CancellationToken ct = default)
    {
        Jid ownPeerTarget = _credentials.Lid?.ToNonAd()
            ?? _credentials.Pn?.ToNonAd()
            ?? throw new InvalidOperationException("Device credentials have neither LID nor PN assigned.");

        long nowMs = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        Message syncMsg = RichMessageBuilders.BuildDraftMessageSync(chatJid, draftText, nowMs, clearReason);
        return SendDmAsync(ownPeerTarget, syncMsg, includeReportingToken: false, category: "peer", ct: ct);
    }

    public Task<SendMessageResult> SendListResponseAsync(
        Jid toJid,
        string selectedRowId,
        string title,
        string? description = null,
        MessageKey? quotedKey = null,
        Message? quotedMessage = null,
        IReadOnlyList<Jid>? groupParticipants = null,
        string? messageId = null,
        bool awaitServerAck = false,
        CancellationToken ct = default)
    {
        ContextInfo? ctx = RichMessageBuilders.BuildQuoteContextInfo(quotedKey, quotedMessage);
        Message msg = RichMessageBuilders.BuildListResponseMessage(selectedRowId, title, description, ctx);
        return SendRichMessageAsync(toJid, msg, groupParticipants, messageId, awaitServerAck: awaitServerAck, ct: ct);
    }

    public Task<SendMessageResult> SendButtonsResponseAsync(
        Jid toJid,
        string selectedButtonId,
        string selectedDisplayText,
        MessageKey? quotedKey = null,
        Message? quotedMessage = null,
        IReadOnlyList<Jid>? groupParticipants = null,
        string? messageId = null,
        bool awaitServerAck = false,
        CancellationToken ct = default)
    {
        ContextInfo? ctx = RichMessageBuilders.BuildQuoteContextInfo(quotedKey, quotedMessage);
        Message msg = RichMessageBuilders.BuildButtonsResponseMessage(selectedButtonId, selectedDisplayText, ctx);
        return SendRichMessageAsync(toJid, msg, groupParticipants, messageId, awaitServerAck: awaitServerAck, ct: ct);
    }

    public Task<SendMessageResult> SendTemplateButtonReplyAsync(
        Jid toJid,
        string selectedId,
        string selectedDisplayText,
        uint selectedIndex = 0,
        uint? selectedCarouselCardIndex = null,
        MessageKey? quotedKey = null,
        Message? quotedMessage = null,
        IReadOnlyList<Jid>? groupParticipants = null,
        string? messageId = null,
        bool awaitServerAck = false,
        CancellationToken ct = default)
    {
        ContextInfo? ctx = RichMessageBuilders.BuildQuoteContextInfo(quotedKey, quotedMessage);
        Message msg = RichMessageBuilders.BuildTemplateButtonReplyMessage(selectedId, selectedDisplayText, selectedIndex, selectedCarouselCardIndex, ctx);
        return SendRichMessageAsync(toJid, msg, groupParticipants, messageId, awaitServerAck: awaitServerAck, ct: ct);
    }

    public Task<SendMessageResult> SendNativeFlowResponseAsync(
        Jid toJid,
        string flowName,
        string paramsJson,
        string? bodyText = null,
        int version = 1,
        Message.Types.InteractiveResponseMessage.Types.Body.Types.Format format = Message.Types.InteractiveResponseMessage.Types.Body.Types.Format.Default,
        MessageKey? quotedKey = null,
        Message? quotedMessage = null,
        IReadOnlyList<Jid>? groupParticipants = null,
        string? messageId = null,
        bool awaitServerAck = false,
        CancellationToken ct = default)
    {
        ContextInfo? ctx = RichMessageBuilders.BuildQuoteContextInfo(quotedKey, quotedMessage);
        Message msg = RichMessageBuilders.BuildInteractiveNativeFlowResponseMessage(flowName, paramsJson, bodyText, version, format, ctx);
        return SendRichMessageAsync(toJid, msg, groupParticipants, messageId, awaitServerAck: awaitServerAck, ct: ct);
    }

    public Task<SendMessageResult> SendLocationResponseAsync(
        Jid toJid,
        double latitude,
        double longitude,
        string? name = null,
        string? address = null,
        string? url = null,
        MessageKey? quotedKey = null,
        Message? quotedMessage = null,
        IReadOnlyList<Jid>? groupParticipants = null,
        string? messageId = null,
        bool awaitServerAck = false,
        CancellationToken ct = default)
    {
        ContextInfo? ctx = RichMessageBuilders.BuildQuoteContextInfo(quotedKey, quotedMessage);
        Message msg = RichMessageBuilders.BuildLocation(latitude, longitude, name, address, url, ctx);
        return SendRichMessageAsync(toJid, msg, groupParticipants, messageId, awaitServerAck: awaitServerAck, ct: ct);
    }

    public Task<SendMessageResult> SendPhoneNumberShareAsync(
        Jid toJid,
        string displayName,
        string phoneNumber,
        MessageKey? quotedKey = null,
        Message? quotedMessage = null,
        IReadOnlyList<Jid>? groupParticipants = null,
        string? messageId = null,
        bool awaitServerAck = false,
        CancellationToken ct = default)
    {
        ContextInfo? ctx = RichMessageBuilders.BuildQuoteContextInfo(quotedKey, quotedMessage);
        string vcard = RichMessageBuilders.BuildVCard(displayName, phoneNumber);
        Message msg = RichMessageBuilders.BuildContact(displayName, vcard, ctx);
        return SendRichMessageAsync(toJid, msg, groupParticipants, messageId, awaitServerAck: awaitServerAck, ct: ct);
    }

    public Task<SendMessageResult> SendOrderAsync(
        Jid toJid,
        string orderId,
        string token,
        Jid sellerJid,
        int itemCount,
        long? totalAmount1000 = null,
        string? totalCurrencyCode = null,
        string? orderTitle = null,
        string? message = null,
        Message.Types.OrderMessage.Types.OrderStatus status = Message.Types.OrderMessage.Types.OrderStatus.Inquiry,
        byte[]? thumbnail = null,
        IReadOnlyList<Jid>? groupParticipants = null,
        string? messageId = null,
        bool awaitServerAck = false,
        CancellationToken ct = default)
    {
        Message msg = RichMessageBuilders.BuildOrderMessage(
            orderId, token, sellerJid, itemCount, totalAmount1000, totalCurrencyCode, orderTitle, message, status, thumbnail);
        return SendRichMessageAsync(toJid, msg, groupParticipants, messageId, awaitServerAck: awaitServerAck, ct: ct);
    }

    public Task<SendMessageResult> SendAddressResponseAsync(
        Jid toJid,
        IReadOnlyDictionary<string, string?> addressValues,
        string? bodyText = null,
        MessageKey? quotedKey = null,
        Message? quotedMessage = null,
        IReadOnlyList<Jid>? groupParticipants = null,
        string? messageId = null,
        bool awaitServerAck = false,
        CancellationToken ct = default)
    {
        string paramsJson = GalaxyFlowStanzas.BuildAddressResponseParamsJson(addressValues);
        return SendNativeFlowResponseAsync(
            toJid,
            "address_message",
            paramsJson,
            bodyText,
            version: 1,
            format: Message.Types.InteractiveResponseMessage.Types.Body.Types.Format.Default,
            quotedKey,
            quotedMessage,
            groupParticipants,
            messageId,
            awaitServerAck,
            ct);
    }

    public Task<SendMessageResult> SendCallPermissionResponseAsync(
        Jid toJid,
        string responseStatus,
        long? expirationTimestampSeconds = null,
        string? bodyText = null,
        MessageKey? quotedKey = null,
        Message? quotedMessage = null,
        IReadOnlyList<Jid>? groupParticipants = null,
        string? messageId = null,
        bool awaitServerAck = false,
        CancellationToken ct = default)
    {
        string paramsJson = GalaxyFlowStanzas.BuildCallPermissionResponseParamsJson(responseStatus, expirationTimestampSeconds);
        return SendNativeFlowResponseAsync(
            toJid,
            "call_permission_request",
            paramsJson,
            bodyText,
            version: 1,
            format: Message.Types.InteractiveResponseMessage.Types.Body.Types.Format.Default,
            quotedKey,
            quotedMessage,
            groupParticipants,
            messageId,
            awaitServerAck,
            ct);
    }

    public async Task<SendMessageResult> SendTextWithLinkPreviewAsync(
        Jid toJid,
        string text,
        MessageKey? quotedKey = null,
        Message? quotedMessage = null,
        IReadOnlyList<Jid>? groupParticipants = null,
        string? messageId = null,
        IReadOnlyList<Jid>? mentionedJids = null,
        bool mentionAll = false,
        bool awaitServerAck = false,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(text);

        LinkPreviewData? preview = _httpClient is not null
            ? await LinkPreviewFetcher.FetchAsync(_httpClient, text, ct).ConfigureAwait(false)
            : null;

        UploadedMediaResult? hqUpload = null;
        long? hqMediaKeyTimestampMs = null;
        if (preview is { HqThumbnailBytes.Length: > 0 } && _mediaTransfer is not null)
        {
            try
            {
                hqMediaKeyTimestampMs = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
                hqUpload = await _mediaTransfer.UploadAsync(
                    preview.HqThumbnailBytes,
                    WaMediaType.LinkThumbnail,
                    checkResumeIfLarge: false,
                    ct: ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Fall back to inline low-res thumbnail if HQ MMS upload fails.
                hqUpload = null;
            }
        }

        ContextInfo? quoteCtx = RichMessageBuilders.BuildQuoteContextInfo(quotedKey, quotedMessage);
        string[]? mentions = mentionedJids?.Select(j => j.ToNonAdString()).ToArray();

        Message msg = preview is not null
            ? RichMessageBuilders.BuildLinkPreviewText(
                text,
                preview.MatchedUrl,
                canonicalUrl: null,
                preview.Title,
                preview.Description,
                preview.ThumbnailBytes,
                quoteCtx,
                mentions,
                mentionAll,
                previewType: preview.IsVideo ? Message.Types.ExtendedTextMessage.Types.PreviewType.Video : null,
                thumbnailDirectPath: hqUpload?.DirectPath,
                thumbnailSha256: hqUpload?.FileSha256,
                thumbnailEncSha256: hqUpload?.FileEncSha256,
                mediaKey: hqUpload?.MediaKey32,
                mediaKeyTimestamp: hqUpload is not null ? hqMediaKeyTimestampMs : null,
                thumbnailWidth: hqUpload is not null ? preview.HqThumbnailWidth : null,
                thumbnailHeight: hqUpload is not null ? preview.HqThumbnailHeight : null,
                doNotPlayInline: preview.IsVideo ? false : null)
            : (quotedKey is not null && quotedMessage is not null
                ? RichMessageBuilders.BuildReplyText(text, quotedKey, quotedMessage, mentionedJids: mentions, mentionAll: mentionAll)
                : (mentions is { Length: > 0 } || mentionAll
                    ? RichMessageBuilders.BuildMentionText(text, mentions, mentionAll)
                    : new Message { Conversation = text }));

        return await SendRichMessageAsync(toJid, msg, groupParticipants, messageId, awaitServerAck: awaitServerAck, ct: ct).ConfigureAwait(false);
    }

    public Task<SendMessageResult> SendSpoilerAsync(
        Jid toJid,
        Message innerMessage,
        IReadOnlyList<Jid>? groupParticipants = null,
        string? messageId = null,
        bool awaitServerAck = false,
        CancellationToken ct = default)
    {
        Message wrapped = RichMessageBuilders.WrapSpoiler(innerMessage);
        return SendRichMessageAsync(toJid, wrapped, groupParticipants, messageId, awaitServerAck: awaitServerAck, ct: ct);
    }

    public Task<SendMessageResult> SendLiveLocationAsync(
        Jid toJid,
        double latitude,
        double longitude,
        string? caption = null,
        uint? accuracyMeters = null,
        long sequenceNumber = 1,
        IReadOnlyList<Jid>? groupParticipants = null,
        string? messageId = null,
        bool awaitServerAck = false,
        CancellationToken ct = default)
    {
        Message liveMsg = RichMessageBuilders.BuildLiveLocation(latitude, longitude, caption, accuracyMeters, sequenceNumber);
        return SendRichMessageAsync(toJid, liveMsg, groupParticipants, messageId, awaitServerAck: awaitServerAck, ct: ct);
    }

    public Task<SendMessageResult> SendScheduledCallAsync(
        Jid toJid,
        long scheduledTimestampMs,
        Message.Types.ScheduledCallCreationMessage.Types.CallType callType = Message.Types.ScheduledCallCreationMessage.Types.CallType.Voice,
        string? title = null,
        IReadOnlyList<Jid>? groupParticipants = null,
        string? messageId = null,
        bool awaitServerAck = false,
        string? joinLink = null,
        CancellationToken ct = default)
    {
        Message msg = RichMessageBuilders.BuildScheduledCallEvent(scheduledTimestampMs, callType, title, joinLink);
        return SendRichMessageAsync(toJid, msg, groupParticipants, messageId, awaitServerAck: awaitServerAck, ct: ct);
    }

    public async Task<SendMessageResult> EditScheduledCallAsync(
        Jid toJid,
        MessageKey callKey,
        Message.Types.ScheduledCallEditMessage.Types.EditType editType = Message.Types.ScheduledCallEditMessage.Types.EditType.Cancel,
        IReadOnlyList<Jid>? groupParticipants = null,
        string? messageId = null,
        bool awaitServerAck = false,
        string? title = null,
        long? scheduledTimestampMs = null,
        string? joinLink = null,
        string? eventCreatorJid = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(callKey);
        (byte[] Secret, long? Timestamp)? stored = await _backend.MsgSecrets.GetMsgSecretAsync(callKey.Id, ct).ConfigureAwait(false);
        if (stored is { Secret.Length: 32 } entry)
        {
            MessageRecord? existing = await _backend.History.GetMessageByIdAsync(callKey.Id, callKey.RemoteJid, ct).ConfigureAwait(false);
            string resolvedTitle = !string.IsNullOrWhiteSpace(title)
                ? title
                : (!string.IsNullOrWhiteSpace(existing?.Text) ? existing.Text : "Scheduled call");
            long rawTs = scheduledTimestampMs ?? entry.Timestamp ?? _timeProvider.GetUtcNow().ToUnixTimeSeconds();
            long startSec = rawTs > 10_000_000_000L ? rawTs / 1000 : rawTs;
            string creator = !string.IsNullOrWhiteSpace(eventCreatorJid)
                ? eventCreatorJid
                : (!string.IsNullOrWhiteSpace(existing?.SenderJid) ? existing.SenderJid : GetOwnUserForAddressing(toJid).ToNonAdString());
            string editor = GetOwnUserForAddressing(toJid).ToNonAdString();
            long nowMs = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();

            var editedEvent = new Message.Types.EventMessage
            {
                Name = resolvedTitle,
                StartTime = startSec,
                IsScheduleCall = true,
                IsCanceled = editType == Message.Types.ScheduledCallEditMessage.Types.EditType.Cancel,
                ExtraGuestsAllowed = true
            };
            if (!string.IsNullOrEmpty(joinLink)) editedEvent.JoinLink = joinLink;

            Message msg = RichMessageBuilders.BuildEventEdit(callKey, editedEvent, nowMs, entry.Secret, creator, editor);
            return await SendRichMessageAsync(toJid, msg, groupParticipants, messageId, awaitServerAck: awaitServerAck, ct: ct).ConfigureAwait(false);
        }

        Message legacy = RichMessageBuilders.BuildScheduledCallEdit(callKey, editType);
        return await SendRichMessageAsync(toJid, legacy, groupParticipants, messageId, awaitServerAck: awaitServerAck, ct: ct).ConfigureAwait(false);
    }

    public Task<SendMessageResult> SendSharePhoneNumberNotificationAsync(
        Jid toJid,
        IReadOnlyList<Jid>? groupParticipants = null,
        string? messageId = null,
        bool awaitServerAck = false,
        CancellationToken ct = default)
    {
        Message msg = RichMessageBuilders.BuildSharePhoneNumberProtocolMessage();
        return SendRichMessageAsync(toJid, msg, groupParticipants, messageId, awaitServerAck: awaitServerAck, ct: ct);
    }

    public Task<SendMessageResult> SendFlowResponseAsync(
        Jid toJid,
        string flowToken,
        IReadOnlyDictionary<string, object?> formValues,
        string? bodyText = null,
        MessageKey? quotedKey = null,
        Message? quotedMessage = null,
        IReadOnlyList<Jid>? groupParticipants = null,
        string? messageId = null,
        bool awaitServerAck = false,
        CancellationToken ct = default)
    {
        string paramsJson = GalaxyFlowStanzas.BuildFlowResponseParamsJson(flowToken, formValues);
        return SendNativeFlowResponseAsync(
            toJid,
            "galaxy_message",
            paramsJson,
            bodyText ?? "Form submitted",
            version: 3,
            format: Message.Types.InteractiveResponseMessage.Types.Body.Types.Format.Extensions1,
            quotedKey,
            quotedMessage,
            groupParticipants,
            messageId,
            awaitServerAck,
            ct);
    }

    public Task<SendMessageResult> SendRichMessageAsync(
        Jid toJid,
        Message message,
        IReadOnlyList<Jid>? groupParticipants = null,
        string? messageId = null,
        string? editAttribute = null,
        bool awaitServerAck = false,
        CancellationToken ct = default)
    {
        if (toJid.Server == Server.Broadcast)
        {
            if (message.ReactionMessage?.Key?.Participant is { Length: > 0 } authorStr && Jid.TryParse(authorStr, out Jid authorJid))
            {
                return SendDmAsync(authorJid.ToNonAd(), message, messageId, editAttribute: editAttribute, awaitServerAck: awaitServerAck, ct: ct);
            }
            throw new ArgumentException("status@broadcast sends require StatusClient (or ReactionMessage targeting an author).", nameof(toJid));
        }

        if (toJid.IsGroup())
        {
            if (groupParticipants is null)
            {
                throw new ArgumentException("Group participant JIDs are required when sending to a @g.us chat.", nameof(groupParticipants));
            }
            return SendGroupMessageAsync(toJid, message, groupParticipants, messageId, editAttribute: editAttribute, awaitServerAck: awaitServerAck, ct: ct);
        }

        return SendDmAsync(toJid, message, messageId, editAttribute: editAttribute, awaitServerAck: awaitServerAck, ct: ct);
    }

    /// <summary>
    /// Requests the primary phone (peer device) to resend a placeholder/undecrypted message via
    /// <c>ProtocolMessageType.PeerDataOperationRequestMessage</c> (<c>PLACEHOLDER_MESSAGE_RESEND</c>).
    /// </summary>
    public async Task<SendMessageResult> RequestPlaceholderResendAsync(
        IReadOnlyList<MessageKey> missingMessageKeys,
        string? messageId = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(missingMessageKeys);
        if (missingMessageKeys.Count == 0)
        {
            throw new ArgumentException("At least one MessageKey is required for placeholder resend.", nameof(missingMessageKeys));
        }

        Jid ownPeerTarget = _credentials.Lid?.ToNonAd()
            ?? _credentials.Pn?.ToNonAd()
            ?? throw new InvalidOperationException("Device credentials have neither LID nor PN assigned.");

        Message pdo = MessageStanzas.BuildPlaceholderResendMessage(missingMessageKeys);
        return await SendDmAsync(
            ownPeerTarget,
            pdo,
            messageId: messageId,
            includeReportingToken: false,
            category: "peer",
            ct: ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Requests missing AppState (<c>syncd</c>) encryption keys from the primary phone (peer device)
    /// via <c>ProtocolMessageType.AppStateSyncKeyRequest</c>.
    /// </summary>
    public async Task<SendMessageResult> RequestAppStateSyncKeysAsync(
        IReadOnlyList<byte[]> keyIds,
        string? messageId = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(keyIds);
        if (keyIds.Count == 0)
        {
            throw new ArgumentException("At least one AppState key ID is required.", nameof(keyIds));
        }

        Jid ownPeerTarget = _credentials.Lid?.ToNonAd()
            ?? _credentials.Pn?.ToNonAd()
            ?? throw new InvalidOperationException("Device credentials have neither LID nor PN assigned.");

        var keyRequest = new Message.Types.AppStateSyncKeyRequest();
        foreach (byte[] keyId in keyIds)
        {
            if (keyId is { Length: > 0 })
            {
                keyRequest.KeyIds.Add(new Message.Types.AppStateSyncKeyId
                {
                    KeyId = ByteString.CopyFrom(keyId)
                });
            }
        }

        if (keyRequest.KeyIds.Count == 0)
        {
            throw new ArgumentException("At least one non-empty AppState key ID is required.", nameof(keyIds));
        }

        var msg = new Message
        {
            ProtocolMessage = new Message.Types.ProtocolMessage
            {
                Type = Message.Types.ProtocolMessage.Types.Type.AppStateSyncKeyRequest,
                AppStateSyncKeyRequest = keyRequest
            }
        };

        return await SendDmAsync(
            ownPeerTarget,
            msg,
            messageId: messageId,
            includeReportingToken: false,
            category: "peer",
            ct: ct).ConfigureAwait(false);
    }

    public bool TryResolveMessageAck(Node ackNode)
    {
        ArgumentNullException.ThrowIfNull(ackNode);
        if (!string.Equals(ackNode.Tag, "ack", StringComparison.Ordinal))
        {
            return false;
        }

        string? id = ackNode.GetAttr("id");
        if (string.IsNullOrEmpty(id) || !_ackWaiters.TryRemove(id, out var tcs))
        {
            return false;
        }

        return tcs.TrySetResult((ackNode.GetAttr("error"), ackNode.GetAttr("error_text") ?? ackNode.GetAttr("text")));
    }

    /// <summary>
    /// Sends a pairwise-encrypted <c>&lt;message to="{groupJid}"&gt;</c> stanza ONLY to the specified
    /// <paramref name="targetUsers"/> and own companion devices (no group <c>skmsg</c>), used for
    /// selective Group History Bundle delivery.
    /// </summary>
    public async Task<SendDirectGroupResult> SendGroupDirectAsync(
        Jid groupJid,
        IReadOnlyList<Jid> targetUsers,
        Message message,
        string? messageId = null,
        string? addressingMode = null,
        bool awaitServerAck = true,
        IReadOnlyList<Node>? extraNodes = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(targetUsers);
        ArgumentNullException.ThrowIfNull(message);

        Jid groupBare = groupJid.ToNonAd();
        string msgId = string.IsNullOrWhiteSpace(messageId) ? NextMessageId() : messageId;

        bool preferLid = string.Equals(addressingMode, "lid", StringComparison.OrdinalIgnoreCase)
            || targetUsers.Any(p => p.IsLid());
        Jid ownBare = preferLid && _credentials.Lid is Jid lid
            ? lid.ToNonAd()
            : (_credentials.Pn?.ToNonAd() ?? _credentials.Lid!.Value.ToNonAd());
        ushort ownDeviceId = GetOwnDeviceId();
        Jid ownFull = ownBare with { Device = ownDeviceId };
        string ownFullStr = ownFull.ToString();

        var uniqueUsers = new List<Jid>();
        var seenUsers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Jid u in targetUsers.Append(ownBare))
        {
            Jid bare = u.ToNonAd();
            if (seenUsers.Add(bare.ToString()))
            {
                uniqueUsers.Add(bare);
            }
        }

        IReadOnlyDictionary<string, ResolvedDeviceList> deviceLists =
            await _usync.GetDeviceListsAsync(uniqueUsers, UsyncContext.Message, true, ct).ConfigureAwait(false);

        var targetDevices = new List<Jid>();
        foreach (Jid u in uniqueUsers)
        {
            if (deviceLists.TryGetValue(u.ToString(), out ResolvedDeviceList? list))
            {
                foreach (uint devId in list.DeviceIds)
                {
                    if (devId == 99) continue; // WAWebDBDeviceListFanout: exclude hosted devices from group fanout
                    Jid d = u with { Device = (ushort)devId };
                    if (!string.Equals(d.ToString(), ownFullStr, StringComparison.OrdinalIgnoreCase))
                    {
                        targetDevices.Add(d);
                    }
                }
            }
            else if (!string.Equals(u.ToString(), ownBare.ToString(), StringComparison.OrdinalIgnoreCase))
            {
                targetDevices.Add(u);
            }
        }

        SessionEnsureResult ensured = await _preKeyFetcher.EnsureSessionsAsync(targetDevices, reason: null, ct).ConfigureAwait(false);
        var rejectedSet = ensured.RejectedDevices
            .Where(r => r.Code == 406)
            .Select(r => r.DeviceJid.ToProtocolAddress())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        byte[] unpaddedBytes = message.ToByteArray();
        byte[] paddedDm = MessageFraming.PadMessageV2(unpaddedBytes);
        Message dsmMsg = MessageFraming.WrapDeviceSentMessage(message, groupBare.ToString());
        byte[] paddedDsm = MessageFraming.EncodeAndPadMessage(dsmMsg);

        var encryptedDevices = new List<(Jid DeviceJid, string EncType, byte[] Ciphertext)>(targetDevices.Count);
        bool anyPkmsg = false;

        foreach (Jid dev in targetDevices)
        {
            if (rejectedSet.Contains(dev.ToProtocolAddress()) || !ensured.Sessions.TryGetValue(dev, out SignalSession? session))
            {
                continue;
            }

            bool isOwnCompanion = string.Equals(dev.User, ownBare.User, StringComparison.OrdinalIgnoreCase)
                && dev.Server == ownBare.Server;
            byte[] plaintext = isOwnCompanion ? paddedDsm : paddedDm;
            SignalEncryptedPayload enc = SignalCipher.Encrypt(session, plaintext, _credentials.IdentityKey, _credentials.RegistrationId);
            await _backend.Signal.SaveSessionAsync(dev.ToProtocolAddress(), session, ct).ConfigureAwait(false);

            if (enc.Type == SignalCiphertextType.PreKeyMessage)
            {
                anyPkmsg = true;
            }
            encryptedDevices.Add((dev, enc.WireType, enc.Bytes));
        }

        string stanzaType = MessageStanzas.ClassifyStanzaType(message);
        string? mediaType = MessageStanzas.ClassifyMediaType(message);
        bool hideDecryptFail = MessageStanzas.ShouldHideDecryptFail(message);
        IReadOnlyList<Node>? resolvedExtra = AppendInferredMetaIfAbsent(message, extraNodes);
        string? phash = targetDevices.Count > 0 ? MessageFraming.ComputeParticipantListHash(targetDevices) : null;

        Node stanza = MessageStanzas.BuildGroupDirectStanza(
            msgId,
            groupBare,
            stanzaType,
            encryptedDevices,
            mediaType,
            hideDecryptFail,
            phash,
            deviceIdentityBytes: anyPkmsg ? _credentials.AccountIdentityBytes : null,
            reportingToken: null,
            addressingMode: addressingMode,
            extraNodes: resolvedExtra);

        await _retryCoordinator.CacheSentMessageAsync(new CachedSentMessage(
            msgId,
            groupBare,
            stanzaType,
            mediaType,
            hideDecryptFail,
            unpaddedBytes,
            addressingMode,
            seenUsers), ct).ConfigureAwait(false);

        var (ackReceived, errCode, errText) = await SendWithOptionalAckWaitAsync(stanza, msgId, awaitServerAck, ct).ConfigureAwait(false);
        return new SendDirectGroupResult(msgId, ackReceived, encryptedDevices.Count, targetDevices.Count, errCode, errText);
    }

    public async Task<SendDirectGroupResult> SendGroupWithAckAsync(
        Jid groupJid,
        Message message,
        IReadOnlyList<Jid> participantUsers,
        string? messageId = null,
        string? addressingMode = null,
        CancellationToken ct = default)
    {
        string msgId = string.IsNullOrWhiteSpace(messageId) ? NextMessageId() : messageId;
        var ackTcs = new TaskCompletionSource<(string? ErrorCode, string? ErrorText)>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_ackWaiters.TryAdd(msgId, ackTcs))
        {
            throw new InvalidOperationException($"Duplicate pending message ACK waiter for ID '{msgId}'.");
        }

        try
        {
            SendMessageResult sent = await SendGroupMessageAsync(
                groupJid,
                message,
                participantUsers,
                messageId: msgId,
                addressingMode: addressingMode,
                ct: ct).ConfigureAwait(false);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(DefaultAckTimeout);
            try
            {
                var (errCode, errText) = await ackTcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
                return new SendDirectGroupResult(sent.MessageId, AckReceived: true, sent.TargetDeviceCount, sent.TargetDeviceCount, errCode, errText);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return new SendDirectGroupResult(sent.MessageId, AckReceived: false, sent.TargetDeviceCount, sent.TargetDeviceCount);
            }
        }
        finally
        {
            _ackWaiters.TryRemove(msgId, out _);
        }
    }

    internal async Task<(bool AckReceived, string? ErrorCode, string? ErrorText)> SendWithOptionalAckWaitAsync(
        Node stanza,
        string msgId,
        bool awaitServerAck,
        CancellationToken ct)
    {
        if (!awaitServerAck)
        {
            await _socket.SendNodeAsync(stanza, ct).ConfigureAwait(false);
            return (false, null, null);
        }

        var ackTcs = new TaskCompletionSource<(string? ErrorCode, string? ErrorText)>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_ackWaiters.TryAdd(msgId, ackTcs))
        {
            throw new InvalidOperationException($"Duplicate pending message ACK waiter for ID '{msgId}'.");
        }

        try
        {
            await _socket.SendNodeAsync(stanza, ct).ConfigureAwait(false);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(DefaultAckTimeout);
            try
            {
                var (errCode, errText) = await ackTcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
                return (true, errCode, errText);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return (false, null, null);
            }
        }
        finally
        {
            _ackWaiters.TryRemove(msgId, out _);
        }
    }

    private static string? ResolveEditAttribute(Message message, string? explicitEditAttribute)
    {
        if (!string.IsNullOrEmpty(explicitEditAttribute))
        {
            return explicitEditAttribute;
        }

        Message inner = MessageStanzas.UnwrapClassificationMessage(message);
        if (inner.ProtocolMessage is { } pm)
        {
            return pm.Type switch
            {
                Message.Types.ProtocolMessage.Types.Type.Revoke => RichMessageBuilders.EditAttrSenderRevoke,
                Message.Types.ProtocolMessage.Types.Type.MessageEdit => RichMessageBuilders.EditAttrMessageEdit,
                Message.Types.ProtocolMessage.Types.Type.MessageUnschedule => RichMessageBuilders.EditAttrSenderRevoke,
                _ => null
            };
        }

        if (inner.SecretEncryptedMessage is { } sec)
        {
            return sec.SecretEncType switch
            {
                Message.Types.SecretEncryptedMessage.Types.SecretEncType.EventEdit => RichMessageBuilders.EditAttrMessageEdit,
                Message.Types.SecretEncryptedMessage.Types.SecretEncType.MessageEdit => RichMessageBuilders.EditAttrMessageEdit,
                Message.Types.SecretEncryptedMessage.Types.SecretEncType.PollEdit => RichMessageBuilders.EditAttrMessageEdit,
                _ => null
            };
        }

        if (inner.ReactionMessage is { } rx && string.IsNullOrEmpty(rx.Text))
        {
            return RichMessageBuilders.EditAttrSenderRevoke;
        }

        if (inner.KeepInChatMessage is { Key.FromMe: true, KeepType: KeepType.UndoKeepForAll })
        {
            return RichMessageBuilders.EditAttrSenderRevoke;
        }

        if (inner.PinInChatMessage is not null)
        {
            return RichMessageBuilders.EditAttrPinInChat;
        }

        return null;
    }

    private static IReadOnlyList<Node>? AppendInferredMetaIfAbsent(Message message, IReadOnlyList<Node>? extraNodes)
    {
        Node? inferred = MessageStanzas.InferMetaNode(message);
        if (inferred is null)
        {
            return extraNodes;
        }
        if (extraNodes is null || extraNodes.Count == 0)
        {
            return [inferred];
        }
        if (extraNodes.Any(n => string.Equals(n.Tag, "meta", StringComparison.Ordinal)))
        {
            return extraNodes;
        }
        var combined = new List<Node>(extraNodes.Count + 1);
        combined.AddRange(extraNodes);
        combined.Add(inferred);
        return combined;
    }

    private async Task PersistSentMetadataAsync(
        string msgId,
        string chatBare,
        string ownBare,
        Message msgToSend,
        byte[]? messageSecret32,
        CancellationToken ct)
    {
        long ts = _timeProvider.GetUtcNow().ToUnixTimeSeconds();
        byte[]? effectiveSecret = messageSecret32 is { Length: 32 }
            ? messageSecret32
            : (msgToSend.MessageContextInfo?.MessageSecret is { Length: 32 } ctxSec ? ctxSec.ToByteArray() : null);

        if (effectiveSecret is { Length: 32 })
        {
            await _backend.MsgSecrets.PutMsgSecretsAsync([(msgId, effectiveSecret, ts)], ct).ConfigureAwait(false);
        }

        Message inner = MessageStanzas.UnwrapClassificationMessage(msgToSend);
        if (inner.ProtocolMessage is { } pm)
        {
            if (pm.Type == Message.Types.ProtocolMessage.Types.Type.Revoke && pm.Key is { Id.Length: > 0 } revKey)
            {
                await _backend.History.MarkMessageRevokedAsync(chatBare, revKey.Id, ct).ConfigureAwait(false);
                return;
            }
            if (pm.Type is Message.Types.ProtocolMessage.Types.Type.MessageEdit
                or Message.Types.ProtocolMessage.Types.Type.PeerDataOperationRequestMessage
                or Message.Types.ProtocolMessage.Types.Type.GroupMemberLabelChange
                or Message.Types.ProtocolMessage.Types.Type.DraftMessageSync
                or Message.Types.ProtocolMessage.Types.Type.AppStateSyncKeyRequest)
            {
                return;
            }
        }
        if (inner.ReactionMessage is { Key.Id.Length: > 0 } rx)
        {
            await _backend.History.UpsertMessageReactionAsync(chatBare, rx.Key.Id, ownBare, rx.Text ?? string.Empty, fromMe: true, ts, ct).ConfigureAwait(false);
            return;
        }
        if (inner.EncReactionMessage is not null
            || inner.PinInChatMessage is not null
            || inner.KeepInChatMessage is not null
            || inner.PollUpdateMessage is not null
            || inner.PollAddOptionMessage is not null
            || inner.EncEventResponseMessage is not null
            || inner.EncCommentMessage is not null
            || inner.SecretEncryptedMessage is not null)
        {
            return;
        }

        MessageRecord record = MessageReceiver.ToMessageRecord(msgId, chatBare, ownBare, fromMe: true, (ulong)ts, msgToSend);
        await _backend.History.SaveMessageAsync(record, ct).ConfigureAwait(false);
    }

    private Jid ResolveDmTargetBare(Jid recipient)
    {
        Jid bare = recipient.ToNonAd();
        if (_credentials.LidMigrated
            && bare.IsPn()
            && _lidPnCache.TryGetLid(bare.ToString(), out string? lidStr)
            && !string.IsNullOrEmpty(lidStr)
            && Jid.TryParse(lidStr, out Jid lidBare))
        {
            return lidBare.ToNonAd();
        }
        return bare;
    }

    private Jid GetOwnUserForAddressing(Jid recipientBare)
    {
        Jid resolved = ResolveDmTargetBare(recipientBare);
        if ((resolved.IsLid() || resolved.Server == Server.Bot) && _credentials.Lid is Jid lid)
        {
            return lid.ToNonAd();
        }
        return _credentials.Pn?.ToNonAd() ?? _credentials.Lid!.Value.ToNonAd();
    }

    private ushort GetOwnDeviceId() =>
        _credentials.Pn?.Device is > 0 ? _credentials.Pn.Value.Device : _credentials.Lid?.Device ?? 0;

    private static void ReplaceBotMentionWithDisplayName(Message botProto, Jid botJid)
    {
        string token = $"@{botJid.User}";
        const string replacement = "@Meta AI";
        Message target = botProto.BotInvokeMessage?.Message ?? botProto;

        if (target.ExtendedTextMessage is { HasText: true } ext && ext.Text.Contains(token, StringComparison.Ordinal))
        {
            ext.Text = ext.Text.Replace(token, replacement, StringComparison.Ordinal);
        }
        else if (target.HasConversation && target.Conversation.Contains(token, StringComparison.Ordinal))
        {
            target.Conversation = target.Conversation.Replace(token, replacement, StringComparison.Ordinal);
        }
    }
}
