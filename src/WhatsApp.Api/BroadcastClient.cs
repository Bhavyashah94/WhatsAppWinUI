using Google.Protobuf;
using Whatsapp;
using WhatsApp.Protocol.Abstractions;
using WhatsApp.Protocol.Binary;
using WhatsApp.Protocol.Binary.Stanzas;
using WhatsApp.Protocol.Crypto;
using WhatsApp.Protocol.HistorySync;
using WhatsApp.Protocol.Signal;

namespace WhatsApp.Api;

/// <summary>
/// Runtime client for numeric user Broadcast Lists (<c>{id}@broadcast</c>, <c>xmlns="w:b"</c>):
/// list discovery and encrypted SenderKey + bare-participant broadcast fan-out.
/// </summary>
public sealed class BroadcastClient
{
    private readonly IqClient _iqClient;
    private readonly NoiseSessionSocket _socket;
    private readonly UsyncClient _usync;
    private readonly PreKeyFetchClient _preKeyFetcher;
    private readonly MessageSender _messageSender;
    private readonly IWhatsAppBackend _backend;
    private readonly ILidPnCache _lidPnCache;
    private readonly DeviceCredentials _credentials;
    private readonly RetryCoordinator _retryCoordinator;

    public BroadcastClient(
        IqClient iqClient,
        NoiseSessionSocket socket,
        UsyncClient usync,
        PreKeyFetchClient preKeyFetcher,
        MessageSender messageSender,
        IWhatsAppBackend backend,
        ILidPnCache lidPnCache,
        DeviceCredentials credentials,
        RetryCoordinator retryCoordinator)
    {
        _iqClient = iqClient ?? throw new ArgumentNullException(nameof(iqClient));
        _socket = socket ?? throw new ArgumentNullException(nameof(socket));
        _usync = usync ?? throw new ArgumentNullException(nameof(usync));
        _preKeyFetcher = preKeyFetcher ?? throw new ArgumentNullException(nameof(preKeyFetcher));
        _messageSender = messageSender ?? throw new ArgumentNullException(nameof(messageSender));
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
        _lidPnCache = lidPnCache ?? throw new ArgumentNullException(nameof(lidPnCache));
        _credentials = credentials ?? throw new ArgumentNullException(nameof(credentials));
        _retryCoordinator = retryCoordinator ?? throw new ArgumentNullException(nameof(retryCoordinator));
    }

    public async Task<IReadOnlyList<BroadcastListInfo>> GetBroadcastListsAsync(CancellationToken ct = default)
    {
        string iqId = _iqClient.NextRequestId();
        Node iq = BroadcastIqs.BuildGetBroadcastLists(iqId);
        Node response = await _iqClient.SendIqAsync(iq, IqClient.DefaultTimeout, ct).ConfigureAwait(false);
        return BroadcastIqs.ParseGetBroadcastListsResponse(response);
    }

    public Task<SendMessageResult> SendBroadcastTextAsync(
        Jid broadcastListJid,
        string text,
        IReadOnlyList<Jid> recipients,
        string? messageId = null,
        bool awaitServerAck = false,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(text);
        return SendBroadcastMessageAsync(
            broadcastListJid,
            new Message { ExtendedTextMessage = new Message.Types.ExtendedTextMessage { Text = text } },
            recipients,
            messageId,
            awaitServerAck,
            ct);
    }

    public async Task<SendMessageResult> SendBroadcastMessageAsync(
        Jid broadcastListJid,
        Message message,
        IReadOnlyList<Jid> recipients,
        string? messageId = null,
        bool awaitServerAck = false,
        CancellationToken ct = default)
    {
        if (!BroadcastIqs.IsUserBroadcastJid(broadcastListJid))
        {
            throw new ArgumentException($"Expected user broadcast list JID, got '{broadcastListJid}'.", nameof(broadcastListJid));
        }
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(recipients);
        if (recipients.Count == 0)
        {
            throw new ArgumentException("Broadcast send requires at least one recipient.", nameof(recipients));
        }
        if (_credentials.Lid is not Jid ownLid)
        {
            throw new InvalidOperationException("Cannot send broadcast without local LID.");
        }

        string msgId = string.IsNullOrWhiteSpace(messageId) ? _messageSender.NextMessageId() : messageId;
        string listStr = broadcastListJid.ToNonAdString();

        Jid ownBare = ownLid.ToNonAd();
        ushort ownDevId = _credentials.Lid?.Device is > 0 ? _credentials.Lid.Value.Device : (_credentials.Pn?.Device ?? 0);
        Jid ownFull = ownBare with { Device = ownDevId };
        string ownAddr = ownFull.ToProtocolAddress();
        string ownFullStr = ownFull.ToString();

        var recipientUsers = new List<Jid>(recipients.Count);
        var recipientPnMap = new Dictionary<string, Jid>(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Jid raw in recipients)
        {
            Jid bare = raw.ToNonAd();
            Jid? resolvedPn = null;
            if (bare.IsPn())
            {
                resolvedPn = bare;
                if (_lidPnCache.TryGetLid(bare.ToString(), out string? cachedLid) && !string.IsNullOrEmpty(cachedLid) && Jid.TryParse(cachedLid, out Jid parsedLid))
                {
                    bare = parsedLid.ToNonAd();
                }
            }
            else if (bare.IsLid() && _lidPnCache.TryGetPn(bare.ToString(), out string? cachedPn) && !string.IsNullOrEmpty(cachedPn) && Jid.TryParse(cachedPn, out Jid parsedPn))
            {
                resolvedPn = parsedPn.ToNonAd();
            }

            if (string.Equals(bare.User, ownBare.User, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (seen.Add(bare.User))
            {
                recipientUsers.Add(bare);
                if (bare.IsLid() && resolvedPn is Jid pn)
                {
                    recipientPnMap[bare.ToString()] = pn;
                }
            }
        }
        if (recipientUsers.Count == 0)
        {
            throw new ArgumentException("Broadcast send requires at least one non-self recipient.", nameof(recipients));
        }

        var usyncUsers = new List<Jid>(recipientUsers.Count + 1);
        usyncUsers.AddRange(recipientUsers);
        usyncUsers.Add(ownBare);

        IReadOnlyDictionary<string, ResolvedDeviceList> deviceLists =
            await _usync.GetDeviceListsAsync(usyncUsers, UsyncContext.Message, allowCachedOnly: true, ct).ConfigureAwait(false);

        var allDevices = new List<Jid>();
        foreach (Jid user in usyncUsers)
        {
            bool isSelf = string.Equals(user.User, ownBare.User, StringComparison.OrdinalIgnoreCase);
            if (deviceLists.TryGetValue(user.ToString(), out ResolvedDeviceList? list))
            {
                foreach (uint devId in list.DeviceIds)
                {
                    if (devId == 99) continue; // Exclude hosted devices from broadcast fanout
                    Jid devJid = user with { Device = (ushort)devId };
                    if (!string.Equals(devJid.ToString(), ownFullStr, StringComparison.OrdinalIgnoreCase))
                    {
                        allDevices.Add(devJid);
                    }
                }
            }
            else if (!isSelf)
            {
                allDevices.Add(user);
            }
        }

        var phashDevices = new List<Jid>(allDevices.Count + 1);
        phashDevices.AddRange(allDevices);
        phashDevices.Add(ownFull);
        string stanzaPhash = MessageFraming.ComputeParticipantListHash(phashDevices);
        string dsmPhash = MessageFraming.ComputeParticipantListHash(recipientUsers);

        IReadOnlySet<string> distributed = await _backend.Signal.GetSenderKeyDistributedDevicesAsync(listStr, ct).ConfigureAwait(false);
        int hitCount = allDevices.Count(d => distributed.Contains(d.ToString()));
        bool rotateKey = distributed.Count > 0 && hitCount < distributed.Count;

        SenderKeyRecord senderRecord;
        if (rotateKey)
        {
            await _backend.Signal.DeleteSenderKeyAsync(listStr, ownAddr, ct).ConfigureAwait(false);
            await _backend.Signal.ClearSenderKeyDistributedAsync(listStr, null, ct).ConfigureAwait(false);
            senderRecord = new SenderKeyRecord();
        }
        else
        {
            byte[]? skBytes = await _backend.Signal.GetSenderKeyAsync(listStr, ownAddr, ct).ConfigureAwait(false);
            senderRecord = skBytes is { Length: > 0 }
                ? SignalStateCodec.DeserializeSenderKeyRecord(skBytes)
                : new SenderKeyRecord();
        }

        byte[] skdmBytes = SenderKeyCipher.CreateDistribution(senderRecord);

        var needSkdm = new List<Jid>();
        var ownCompanionExisting = new List<Jid>();
        foreach (Jid dev in allDevices)
        {
            if (rotateKey || !distributed.Contains(dev.ToString()))
            {
                needSkdm.Add(dev);
            }
            else if (string.Equals(dev.User, ownBare.User, StringComparison.OrdinalIgnoreCase))
            {
                ownCompanionExisting.Add(dev);
            }
        }

        var skdmTargets = new List<(Jid DeviceJid, string EncType, byte[] SkdmCiphertext)>(needSkdm.Count + ownCompanionExisting.Count);
        var newlyDistributed = new List<string>(needSkdm.Count);
        bool anyPkmsg = false;

        if (needSkdm.Count > 0 || ownCompanionExisting.Count > 0)
        {
            var ensureTargets = new List<Jid>(needSkdm.Count + ownCompanionExisting.Count);
            ensureTargets.AddRange(needSkdm);
            ensureTargets.AddRange(ownCompanionExisting);

            SessionEnsureResult ensured = await _preKeyFetcher.EnsureSessionsAsync(ensureTargets, reason: null, ct).ConfigureAwait(false);
            var rejected = ensured.RejectedDevices
                .Where(r => r.Code == 406)
                .Select(r => r.DeviceJid.ToProtocolAddress())
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            byte[] paddedSkdm = MessageFraming.EncodeAndPadSkdmWrapper(listStr, skdmBytes);
            byte[]? paddedCompanionSkdm = null;

            foreach (Jid targetDev in needSkdm)
            {
                if (rejected.Contains(targetDev.ToProtocolAddress()) || !ensured.Sessions.TryGetValue(targetDev, out SignalSession? session))
                {
                    continue;
                }

                byte[] payloadToEncrypt;
                if (string.Equals(targetDev.User, ownBare.User, StringComparison.OrdinalIgnoreCase))
                {
                    if (paddedCompanionSkdm is null)
                    {
                        var rawSkdm = new Message
                        {
                            SenderKeyDistributionMessage = new Message.Types.SenderKeyDistributionMessage
                            {
                                GroupId = listStr,
                                AxolotlSenderKeyDistributionMessage = ByteString.CopyFrom(skdmBytes)
                            }
                        };
                        Message dsmSkdm = MessageFraming.WrapDeviceSentMessage(rawSkdm, listStr);
                        dsmSkdm.DeviceSentMessage.Phash = dsmPhash;
                        paddedCompanionSkdm = MessageFraming.EncodeAndPadMessage(dsmSkdm);
                    }
                    payloadToEncrypt = paddedCompanionSkdm;
                }
                else
                {
                    payloadToEncrypt = paddedSkdm;
                }

                SignalEncryptedPayload enc = SignalCipher.Encrypt(session, payloadToEncrypt, _credentials.IdentityKey, _credentials.RegistrationId);
                await _backend.Signal.SaveSessionAsync(targetDev.ToProtocolAddress(), session, ct).ConfigureAwait(false);
                if (enc.Type == SignalCiphertextType.PreKeyMessage) anyPkmsg = true;
                skdmTargets.Add((targetDev, enc.WireType, enc.Bytes));
                newlyDistributed.Add(targetDev.ToString());
            }

            if (ownCompanionExisting.Count > 0)
            {
                Message dsmMsg = MessageFraming.WrapDeviceSentMessage(message, listStr);
                dsmMsg.DeviceSentMessage.Phash = dsmPhash;
                byte[] paddedDsmMsg = MessageFraming.EncodeAndPadMessage(dsmMsg);

                foreach (Jid companionDev in ownCompanionExisting)
                {
                    if (rejected.Contains(companionDev.ToProtocolAddress()) || !ensured.Sessions.TryGetValue(companionDev, out SignalSession? session))
                    {
                        continue;
                    }

                    SignalEncryptedPayload enc = SignalCipher.Encrypt(session, paddedDsmMsg, _credentials.IdentityKey, _credentials.RegistrationId);
                    await _backend.Signal.SaveSessionAsync(companionDev.ToProtocolAddress(), session, ct).ConfigureAwait(false);
                    if (enc.Type == SignalCiphertextType.PreKeyMessage) anyPkmsg = true;
                    skdmTargets.Add((companionDev, enc.WireType, enc.Bytes));
                }
            }
        }

        byte[] unpaddedBytes = message.ToByteArray();
        byte[] skmsgCiphertext = SenderKeyCipher.Encrypt(senderRecord, MessageFraming.PadMessageV2(unpaddedBytes));
        await _backend.Signal.SaveSenderKeyAsync(listStr, ownAddr, SignalStateCodec.SerializeSenderKeyRecord(senderRecord), ct).ConfigureAwait(false);

        Node stanza = BroadcastIqs.BuildBroadcastMessageStanza(
            msgId,
            broadcastListJid.ToNonAd(),
            recipientUsers,
            message,
            skmsgCiphertext,
            skdmTargets,
            addressingMode: "lid",
            deviceIdentityBytes: anyPkmsg ? _credentials.AccountIdentityBytes : null,
            phash: stanzaPhash,
            peerRecipientPns: recipientPnMap);

        var allowed = usyncUsers.Select(u => u.ToString()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        await _retryCoordinator.CacheSentMessageAsync(new CachedSentMessage(
            msgId,
            broadcastListJid.ToNonAd(),
            MessageStanzas.ClassifyStanzaType(message),
            MessageStanzas.ClassifyMediaType(message),
            MessageStanzas.ShouldHideDecryptFail(message),
            unpaddedBytes,
            "lid",
            allowed), ct).ConfigureAwait(false);

        var (ackReceived, errCode, errText) = await _messageSender.SendWithOptionalAckWaitAsync(stanza, msgId, awaitServerAck, ct)
            .ConfigureAwait(false);
        if (!string.IsNullOrEmpty(errCode))
        {
            throw new InvalidOperationException($"Broadcast send failed for '{msgId}': error={errCode} ({errText ?? "unknown"})");
        }

        if (newlyDistributed.Count > 0)
        {
            await _backend.Signal.MarkSenderKeyDistributedAsync(listStr, newlyDistributed, ct).ConfigureAwait(false);
        }

        return new SendMessageResult(msgId, listStr, phashDevices.Count, stanzaPhash, ackReceived);
    }
}
