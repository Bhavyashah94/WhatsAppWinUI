import os, json, re, collections

ROOT = r"C:\Users\bhavy\Projects\WhatsAppWinUI"
MODS = r"C:\Users\bhavy\waweb_src\modules"

with open(os.path.join(ROOT, "tools", "src_inventory.json"), encoding="utf-8") as h:
    files = json.load(h)

# canon modules: basename -> list of files
canon = collections.defaultdict(list)
for fn in os.listdir(MODS):
    if not fn.endswith(".js"):
        continue
    base = fn.split("__")[0]
    canon[base].append(fn)

bases = sorted(canon)
print(f"canon modules: {len(canon)} unique basenames\n")

# lowercase token sets for fuzzy matching
def toks(s):
    s = re.sub(r"([a-z0-9])([A-Z])", r"\1 \2", s)
    return [t.lower() for t in re.split(r"[^A-Za-z0-9]+", s) if len(t) > 1]

canon_tok = {b: set(toks(b)) for b in bases}

# Our file -> keywords we expect canon to contain
MANUAL = {
    # crypto / protocol core
    "SignalCipher.cs": ["Signal"],
    "SignalSession.cs": ["Signal"],
    "SignalMessages.cs": ["Signal"],
    "SignalStateCodec.cs": ["Signal"],
    "SenderKeyCipher.cs": ["SenderKey"],
    "SenderKeyMessages.cs": ["SenderKey"],
    "PreKeyManager.cs": ["PreKey"],
    "PreKeyIq.cs": ["PreKey"],
    "XEdDSA.cs": ["XEdDSA", "Curve25519"],
    "Curve25519.cs": ["Curve25519"],
    "NoiseState.cs": ["Noise"],
    "NoiseCipher.cs": ["Noise"],
    "NoiseFrameCodec.cs": ["Noise"],
    "NoiseCertVerifier.cs": ["Noise"],
    "IkHandshake.cs": ["Noise"],
    "XxHandshake.cs": ["Noise"],
    "XxFallbackHandshake.cs": ["Noise"],
    "HandshakeMessages.cs": ["Handshake"],
    "LtHash.cs": ["LtHash"],
    "AppStateHasher.cs": ["AppState", "LtHash"],
    "AppStateProcessor.cs": ["AppState"],
    "AppStatePatchParser.cs": ["AppState"],
    "AppStateMutationCodec.cs": ["AppState"],
    "AppStateSchemas.cs": ["AppState"],
    "AppStateKeys.cs": ["AppState"],
    "AppStateConstants.cs": ["AppState"],
    "MediaCipher.cs": ["Media"],
    "MediaRetryCrypto.cs": ["MediaRetry"],
    "ReportingToken.cs": ["ReportingToken"],
    "SafetyNumber.cs": ["SafetyNumber"],
    "ContactHash.cs": ["ContactHash"],
    "HistorySyncCrypto.cs": ["HistorySync"],
    "HistorySyncDecoder.cs": ["HistorySync"],
    "HistorySyncInflater.cs": ["HistorySync"],
    "AddonEncryption.cs": ["Addon"],
    "BotMessageCrypto.cs": ["Bot"],
    "PairingCrypto.cs": ["Pairing", "Link"],
    "PairCodeCrypto.cs": ["PairCode", "Pairing"],
    "GroupHistoryCodec.cs": ["GroupHistory"],
    "RelayData.cs": ["Relay"],
    "StunRelayCodec.cs": ["Stun", "Relay"],
    # binary
    "BinaryEncoder.cs": ["Binary", "Wap"],
    "BinaryDecoder.cs": ["Binary", "Wap"],
    "BinaryPacker.cs": ["Binary", "Wap"],
    "BinaryUtil.cs": ["Binary"],
    "TokenDictionary.cs": ["Token"],
    "MessageFraming.cs": ["Frame"],
    "Framing.cs": ["Frame"],
    # stanzas / iq
    "MessageStanzas.cs": ["Msg"],
    "MessagingStanzas.cs": ["Ack", "Receipt"],
    "NewsletterStanzas.cs": ["Newsletter"],
    "GroupManagementIq.cs": ["Group"],
    "GroupCallStanzas.cs": ["GroupCall"],
    "CallStanzas.cs": ["Call"],
    "BusinessStanzas.cs": ["Business"],
    "BotStanzas.cs": ["Bot"],
    "NotificationStanzas.cs": ["Notification"],
    "CommunityIq.cs": ["Community"],
    "StatusStanzas.cs": ["Status"],
    "PrivacyAndAccountIqs.cs": ["Privacy"],
    "ProfilePictureIq.cs": ["ProfilePic"],
    "DirectoryAndSyncIqs.cs": ["Sync"],
    "BroadcastIqs.cs": ["Broadcast"],
    "PresenceStanzas.cs": ["Presence"],
    "StreamLifecycleStanzas.cs": ["Stream"],
    "ConnectionStanzas.cs": ["Conn", "Socket"],
    "RetryAndMediaRetryStanzas.cs": ["Retry"],
    "ServerConfigAndMediaIqs.cs": ["Media", "Config"],
    "GroupSyncIq.cs": ["Group"],
    "UsyncProtocol.cs": ["Usync"],
    "MexStanzas.cs": ["Mex"],
    "InteractiveMessages.cs": ["Interactive"],
    "RichMessageBuilders.cs": ["Rich", "Msg"],
    "GalaxyFlowStanzas.cs": ["Galaxy", "Flow"],
    "PairingStanzas.cs": ["Pairing"],
    "PreKeyIq.cs": ["PreKey"],
    "StanzaBuilder.cs": ["Stanza", "Wap"],
    "Node.cs": ["Wap"],
    # api clients
    "MessageSender.cs": ["SendMsg"],
    "MessageReceiver.cs": ["HandleMsg", "Msg"],
    "SyncdCoordinator.cs": ["Syncd"],
    "ConnectionOrchestrator.cs": ["Socket", "Conn"],
    "CallClient.cs": ["Call"],
    "PairingHandler.cs": ["Pairing", "Link"],
    "NotificationRouter.cs": ["Notification"],
    "GroupClient.cs": ["Group"],
    "MediaTransferClient.cs": ["Media"],
    "NewsletterClient.cs": ["Newsletter"],
    "GroupHistoryCoordinator.cs": ["GroupHistory"],
    "CallSignalingClient.cs": ["Call"],
    "BusinessClient.cs": ["Business"],
    "OfflineBatchCoordinator.cs": ["Offline"],
    "RetryCoordinator.cs": ["Retry"],
    "StatusClient.cs": ["Status"],
    "HistorySyncCoordinator.cs": ["HistorySync"],
    "UsyncClient.cs": ["Usync"],
    "NoiseSessionSocket.cs": ["Noise"],
    "LinkPreviewFetcher.cs": ["LinkPreview"],
    "NoiseHandshakeRunner.cs": ["Noise"],
    "StanzaRouter.cs": ["Stanza", "Handle"],
    "BotClient.cs": ["Bot"],
    "ChatActionsClient.cs": ["Chat"],
    "CommunityClient.cs": ["Community"],
    "MediaReuploadCoordinator.cs": ["MediaReupload", "Reupload"],
    "IqClient.cs": ["Iq"],
    "KeepaliveWatchdog.cs": ["KeepAlive", "Ping"],
    "BroadcastClient.cs": ["Broadcast"],
    "PreKeyFetchClient.cs": ["PreKey"],
    "ProfileClient.cs": ["Profile"],
    "AccountSafetyClient.cs": ["Account", "Safety"],
    "LabelsClient.cs": ["Label"],
    "ConnectionHealth.cs": ["KeepAlive", "Health"],
    "WhatsAppApiClient.cs": ["Socket"],
    "ContactClient.cs": ["Contact"],
    "FlowClient.cs": ["Flow"],
    "ProfilePictureClient.cs": ["ProfilePic"],
    "BlockingClient.cs": ["Block"],
    "PreKeyUploader.cs": ["PreKey"],
    "CommentClient.cs": ["Comment"],
    "PresenceClient.cs": ["Presence"],
    "PdoHistoryClient.cs": ["Pdo", "History"],
    "QuickRepliesClient.cs": ["QuickRepl"],
    "AppStateSettingsClient.cs": ["AppState"],
    "MexClient.cs": ["Mex"],
    "PrivacyClient.cs": ["Privacy"],
    # calling
    "GroupMediaEngine.cs": ["Call", "GroupCall"],
    "SrtpCipher.cs": ["Srtp"],
    "CallEngine.cs": ["Call"],
    "StunRelayCodec.cs": ["Stun", "Relay"],
    "RtpRtcpCodec.cs": ["Rtcp", "Rtp"],
    "SframeCipher.cs": ["Sframe"],
    "CallCrypto.cs": ["Call"],
    "MediaPipelines.cs": ["Call", "Media"],
    # transport
    "WebSocketTransport.cs": ["Socket"],
    "WhatsAppHttpClient.cs": ["Http"],
    "WhatsAppEndpointBuilder.cs": ["Endpoint", "Conn"],
    # storage
    "SqliteHistoryStore.cs": ["Msg"],
    "SqliteSignalStore.cs": ["Signal"],
    "SqliteProtocolStore.cs": ["Signal"],
    "SqliteAppSyncStore.cs": ["AppState"],
    "SqliteDeviceStore.cs": ["Device"],
    "SqliteRunner.cs": ["Database", "Idb"],
    "SqliteMsgSecretStore.cs": ["MsgSecret"],
    "SqliteMigrations.cs": ["Database", "Idb"],
    "SqliteBackend.cs": ["Database", "Idb"],
    "SqliteOptions.cs": ["Database"],
    # models
    "IWhatsAppBackend.cs": ["Database", "Idb"],
    "WhatsAppEvents.cs": ["Socket", "Event"],
    "Jid.cs": ["Wid"],
    "JidExtensions.cs": ["Wid"],
    "DeviceCredentials.cs": ["Device"],
    "Constants.cs": ["Constants"],
    "LidPnCache.cs": ["Lid", "Pn"],
    "DisplayNameResolver.cs": ["Name", "Contact"],
    "ContactRegistry.cs": ["Contact"],
    "ClientPayloadFactory.cs": ["ClientPayload"],
    "ITransport.cs": ["Socket"],
    "HistorySyncModels.cs": ["HistorySync"],
}

print("=== manual canon hints for files ===")
for f in files:
    bn = os.path.basename(f["path"])
    f["hints"] = MANUAL.get(bn, [])

# resolve hints -> canon module lists
def match_modules(hint):
    h = hint.lower()
    return [b for b in bases if h in b.lower()]

for f in files:
    mods = []
    for h in f["hints"]:
        mods.extend(match_modules(h))
    f["canon_modules"] = sorted(set(mods))

nohint = [f for f in files if not f["hints"]]
print(f"\nfiles with NO hint: {len(nohint)}")
for f in nohint:
    print(f"    {os.path.basename(f['path'])}")

nomod = [f for f in files if f["hints"] and not f["canon_modules"]]
print(f"\nfiles with hint but no canon module found: {len(nomod)}")
for f in nomod:
    print(f"    {os.path.basename(f['path'])}  hints={f['hints']}")

print("\n=== canon module counts per file (top) ===")
for f in sorted(files, key=lambda x: -len(x["canon_modules"]))[:25]:
    print(f"  {len(f['canon_modules']):>5}  {os.path.basename(f['path'])}")

with open(os.path.join(ROOT, "tools", "canon_map.json"), "w", encoding="utf-8") as h:
    json.dump(files, h, indent=1)
print("\nwrote tools/canon_map.json")
