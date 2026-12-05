using Microsoft.VisualStudio.TestTools.UnitTesting;
using WhatsApp.Desktop.Services;
using WhatsApp.Protocol.Abstractions;

namespace WhatsApp.Desktop.Tests;

[TestClass]
public sealed class OnboardingStateMachineTests
{
    [TestMethod]
    public void DesktopStoragePaths_DoesNotShareCliProfileDirectory()
    {
        string dbPath = DesktopStoragePaths.DatabasePath;
        Assert.IsTrue(dbPath.EndsWith(Path.Combine("WhatsAppDesktop", "wa.db"), StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(dbPath.Contains("profiles", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(dbPath.Contains("cli-verify", StringComparison.OrdinalIgnoreCase));
    }

    [TestMethod]
    public void UnpairedStartup_TransitionsWelcome_Qr_Phone_PairSuccess_Sync_Ready()
    {
        var sm = new OnboardingStateMachine();
        Assert.AreEqual(OnboardingState.CheckingStorage, sm.Current.State);

        Assert.AreEqual(OnboardingState.Welcome, sm.SetStorageLoaded(isRegistered: false).State);
        Assert.AreEqual(OnboardingState.LinkQrConnecting, sm.BeginQrLinking().State);

        var qrReady = sm.ApplyEvent(new QrCodeEvent("qr-payload-1", TimeSpan.FromSeconds(60)));
        Assert.AreEqual(OnboardingState.LinkQrReady, qrReady.State);
        Assert.AreEqual("qr-payload-1", qrReady.QrData);

        // Switching to phone mode clears QR state and ignores late QR rotations until back in QR mode
        var phoneState = sm.SwitchToPhoneInput();
        Assert.AreEqual(OnboardingState.LinkPhoneInput, phoneState.State);
        Assert.IsNull(phoneState.QrData);
        var lateQr = sm.ApplyEvent(new QrCodeEvent("qr-payload-2", TimeSpan.FromSeconds(20)));
        Assert.AreEqual(OnboardingState.LinkPhoneInput, lateQr.State);
        Assert.AreEqual("qr-payload-2", lateQr.QrData);

        // Returning to QR mode starts fresh QR generation
        var backToQr = sm.SwitchToQrMode();
        Assert.AreEqual(OnboardingState.LinkQrConnecting, backToQr.State);
        Assert.IsNull(backToQr.QrData);

        // QR exhaustion shows reloadable expired state
        sm.ApplyEvent(new QrCodeEvent("qr-payload-3", TimeSpan.FromSeconds(55)));
        Assert.AreEqual(OnboardingState.LinkQrExpired, sm.ApplyEvent(new PairQrExhaustedEvent()).State);

        // Phone pair code flow -> inline error clear -> PairSuccess -> Connected -> OfflineSync -> ReadyForChats
        Assert.AreEqual(OnboardingState.LinkPhoneInput, sm.SwitchToPhoneInput().State);
        Assert.AreEqual("Bad number", sm.SetInlinePhoneError("Bad number").ErrorDetail);
        Assert.IsNull(sm.ClearInlinePhoneError().ErrorDetail);
        var codeReady = sm.SetPairCodeReady("ABCD1234", "+919876543210");
        Assert.AreEqual(OnboardingState.LinkPhoneCodeReady, codeReady.State);

        sm.ApplyEvent(new PairCodeRefreshRequestedEvent());
        Assert.IsFalse(string.IsNullOrEmpty(sm.Current.ActiveLinkCodeHint));

        Assert.AreEqual(OnboardingState.PairingFinishing, sm.ApplyEvent(new PairSuccessEvent("919876543210@s.whatsapp.net", null)).State);
        Assert.IsTrue(sm.Current.IsPaired);

        Assert.AreEqual(OnboardingState.Syncing, sm.ApplyEvent(new ConnectedEvent("919876543210@s.whatsapp.net", null)).State);
        var syncing = sm.ApplyEvent(new OfflineSyncPreviewEvent(ExpectedCount: 15, Messages: 12));
        Assert.AreEqual(OnboardingState.Syncing, syncing.State);
        StringAssert.Contains(syncing.StatusText, "12");

        sm.SetSyncedChatCount(24);
        var ready = sm.ApplyEvent(new OfflineSyncCompletedEvent(ProcessedCount: 15));
        Assert.AreEqual(OnboardingState.ReadyForChats, ready.State);
        Assert.AreEqual(24, ready.SyncedChatCount);
        Assert.AreEqual(100, ready.SyncProgress);
    }

    [TestMethod]
    public void PostPairInitialSync_TracksDeterminateProgressFromOfflineAndHistorySync()
    {
        var sm = new OnboardingStateMachine();
        sm.SetStorageLoaded(false);
        sm.BeginQrLinking();
        sm.SetAccountName("Alex");

        var linked = sm.ApplyEvent(new PairSuccessEvent("15550100001@s.whatsapp.net", "100000000000001@lid"));
        Assert.IsTrue(linked.IsInitialPostPairSync);
        Assert.IsTrue(linked.IsSyncProgressDeterminate);
        Assert.AreEqual(5, linked.SyncProgress);

        var conn = sm.ApplyEvent(new ConnectedEvent("15550100001@s.whatsapp.net", "100000000000001@lid"));
        Assert.AreEqual(OnboardingState.Syncing, conn.State);
        Assert.IsTrue(conn.SyncProgress >= 10);

        var pre = sm.ApplyEvent(new OfflineSyncPreviewEvent(ExpectedCount: 10, Messages: 8));
        Assert.IsTrue(pre.SyncProgress >= 15);
        StringAssert.Contains(pre.StatusText, "8");

        var msgEvt = sm.ApplyEvent(new MessageReceivedEvent(
            new WhatsApp.Protocol.HistorySync.MessageRecord(
                "m1", "123@lid", "123@lid", FromMe: false, Timestamp: 1700000000, WhatsApp.Protocol.HistorySync.MessageType.Text, Text: "Hi")));
        Assert.IsTrue(msgEvt.SyncProgress > pre.SyncProgress);
        Assert.AreEqual(1, msgEvt.SyncedMessageCount);

        var hs = sm.ApplyEvent(new HistorySyncReceivedEvent(
            new WhatsApp.Protocol.HistorySync.HistorySyncBatch(
                global::Whatsapp.HistorySync.Types.HistorySyncType.InitialBootstrap,
                ChunkOrder: 1,
                Progress: 80,
                LidMappings: [],
                Pushnames: [],
                InlineContacts: [],
                Conversations: [])));
        Assert.IsTrue(hs.SyncProgress >= 75);
        StringAssert.Contains(hs.StatusText, "Loading your chats");

        sm.SetSyncedCounts(18, 240);
        var done = sm.ApplyEvent(new OfflineSyncCompletedEvent(ProcessedCount: 10));
        Assert.AreEqual(OnboardingState.ReadyForChats, done.State);
        Assert.AreEqual(100, done.SyncProgress);
        Assert.AreEqual("Alex", done.AccountName);
        Assert.AreEqual(240, done.SyncedMessageCount);
        StringAssert.Contains(done.SyncDetailText, "18 chats");
    }

    [TestMethod]
    public void NetworkErrorAndLoggedOut_HaveCleanRecoveryTransitions()
    {
        var sm = new OnboardingStateMachine();
        Assert.AreEqual(OnboardingState.Connecting, sm.SetStorageLoaded(isRegistered: true).State);

        var err = sm.ApplyEvent(new DisconnectedEvent("Socket timed out", WillReconnect: false));
        Assert.AreEqual(OnboardingState.NetworkError, err.State);
        Assert.AreEqual(OnboardingState.Connecting, sm.BeginRetry().State);

        var loggedOut = sm.ApplyEvent(new LoggedOutEvent(OnConnect: true, ReasonCode: 401, Header: "Logged out"));
        Assert.AreEqual(OnboardingState.LoggedOutOrReset, loggedOut.State);
        Assert.IsFalse(loggedOut.IsPaired);

        Assert.AreEqual(OnboardingState.Welcome, sm.SetStorageLoaded(isRegistered: false).State);
    }

    [TestMethod]
    public void CountryCallingCatalog_LoadsAllCountries_ResolvesIsoAndFiltersSearch()
    {
        Assert.AreEqual(243, CountryCallingCatalog.All.Count);

        CountryDialEntry india = CountryCallingCatalog.ResolveByIsoOrDefault("in");
        Assert.AreEqual("IN", india.Iso);
        Assert.AreEqual(91, india.CallingCode);

        CountryDialEntry saudiArabia = CountryCallingCatalog.ResolveByIsoOrDefault("sa");
        Assert.AreEqual("SA", saudiArabia.Iso);
        Assert.AreEqual(966, saudiArabia.CallingCode);

        CountryDialEntry kosovo = CountryCallingCatalog.ResolveByIsoOrDefault("XK");
        Assert.AreEqual(383, kosovo.CallingCode);

        var byIso = CountryCallingCatalog.Search("BR");
        Assert.IsTrue(byIso.Any(c => c.Iso == "BR" && c.CallingCode == 55));

        var byCode = CountryCallingCatalog.Search("+971");
        Assert.IsTrue(byCode.Any(c => c.Iso == "AE" && c.CallingCode == 971));

        var bySaudiCode = CountryCallingCatalog.Search("+966");
        Assert.IsTrue(bySaudiCode.Any(c => c.Iso == "SA" && c.CallingCode == 966));
    }

    [TestMethod]
    public void PhoneNumberValidator_MatchesWhatsAppWebPerCountryRules()
    {
        // Compile every calling code present in embedded WaCountriesV2.json
        int compiledCount = 0;
        foreach (string cc in PhoneNumberValidator.CallingCodes)
        {
            _ = PhoneNumberValidator.IsPhoneNumberValid(cc, "12345");
            compiledCount++;
        }
        Assert.IsTrue(compiledCount >= 200);

        // India (+91): 46165 and 123456 are invalid, 10-digit mobile is valid
        Assert.IsFalse(PhoneNumberValidator.NormalizeAndValidate(91, "46165", out _));
        Assert.IsFalse(PhoneNumberValidator.NormalizeAndValidate(91, "123456", out _));
        Assert.IsTrue(PhoneNumberValidator.NormalizeAndValidate(91, "9876543210", out string inE164));
        Assert.AreEqual("919876543210", inE164);
        Assert.IsTrue(PhoneNumberValidator.NormalizeAndValidate(91, "919876543210", out string inPasted));
        Assert.AreEqual("919876543210", inPasted);

        // Real 4, 5, and 6 digit territories supported by WhatsApp Web (WACountriesV2)
        Assert.IsTrue(PhoneNumberValidator.NormalizeAndValidate(690, "7234", out string tkE164)); // Tokelau 4 digits
        Assert.AreEqual("6907234", tkE164);
        Assert.IsTrue(PhoneNumberValidator.NormalizeAndValidate(500, "51234", out string fkE164)); // Falkland Islands 5 digits
        Assert.AreEqual("50051234", fkE164);
        Assert.IsTrue(PhoneNumberValidator.NormalizeAndValidate(299, "223456", out string glE164)); // Greenland 6 digits
        Assert.AreEqual("299223456", glE164);
        Assert.IsTrue(PhoneNumberValidator.NormalizeAndValidate(299, "299223456", out string glPasted)); // Greenland pasted with CC
        Assert.AreEqual("299223456", glPasted);

        // Brazil (+55): valid 11-digit national number starting with area code 55 must NOT strip CC 55
        Assert.IsTrue(PhoneNumberValidator.NormalizeAndValidate(55, "55991234567", out string brLocal));
        Assert.AreEqual("5555991234567", brLocal);
        Assert.IsTrue(PhoneNumberValidator.NormalizeAndValidate(55, "5511991234567", out string brPasted));
        Assert.AreEqual("5511991234567", brPasted);

        // Explicit +international override resolves the embedded CC cleanly
        Assert.IsTrue(PhoneNumberValidator.NormalizeAndValidate(91, "+299 223456", out string overrideE164));
        Assert.AreEqual("299223456", overrideE164);

        // Helpful contextual error messages
        Assert.IsFalse(PhoneNumberValidator.NormalizeAndValidate(91, "India", "", out _, out string emptyErr));
        StringAssert.Contains(emptyErr, "Enter your phone number");

        Assert.IsFalse(PhoneNumberValidator.NormalizeAndValidate(91, "India", "46165", out _, out string shortErr));
        StringAssert.Contains(shortErr, "too short");
        StringAssert.Contains(shortErr, "India (+91)");

        Assert.IsFalse(PhoneNumberValidator.NormalizeAndValidate(91, "India", "0000000000", out _, out string invalidPrefixErr));
        StringAssert.Contains(invalidPrefixErr, "India (+91)");

        // Per-country input digit caps (without country code vs explicit +prefix)
        Assert.AreEqual(13, PhoneNumberValidator.GetMaxNationalLength(91));
        Assert.AreEqual(14, PhoneNumberValidator.GetMaxInputLength(91));
        Assert.AreEqual(11, PhoneNumberValidator.GetMaxInputLength(1));
        Assert.AreEqual(7, PhoneNumberValidator.GetMaxInputLength(299));
        Assert.AreEqual(14, PhoneNumberValidator.GetMaxDraftDigits(91, "9876543210"));
        Assert.AreEqual(16, PhoneNumberValidator.GetMaxDraftDigits(91, "+91 9876543210"));
    }

    [TestMethod]
    public void SwitchToQrMode_AlwaysForcesFreshQrReloadAfterPhoneMode()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 28, 7, 0, 0, TimeSpan.Zero));
        var sm = new OnboardingStateMachine(clock);
        sm.SetStorageLoaded(false);
        sm.BeginQrLinking();

        var ready = sm.ApplyEvent(new QrCodeEvent("qr-fresh", TimeSpan.FromSeconds(55)));
        Assert.AreEqual(clock.GetUtcNow() + TimeSpan.FromSeconds(55), ready.QrExpiresAtUtc);

        var phone = sm.SwitchToPhoneInput();
        Assert.IsNull(phone.QrData);
        Assert.IsNull(phone.QrExpiresAtUtc);

        clock.Advance(TimeSpan.FromSeconds(5));
        var backToQr = sm.SwitchToQrMode();
        Assert.AreEqual(OnboardingState.LinkQrConnecting, backToQr.State);
        Assert.IsNull(backToQr.QrData);
        Assert.IsNull(backToQr.QrExpiresAtUtc);
    }

    [TestMethod]
    public void PairCodeLifecycle_Confirming_Expiry_And_QrReconnectBanner()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 28, 7, 30, 0, TimeSpan.Zero));
        var sm = new OnboardingStateMachine(clock);
        sm.SetStorageLoaded(false);
        sm.BeginQrLinking();

        // Qr ready then transient disconnect clears stale QR countdown cleanly
        sm.ApplyEvent(new QrCodeEvent("qr-1", TimeSpan.FromSeconds(55)));
        var reconnecting = sm.ApplyEvent(new DisconnectedEvent("Socket closed", WillReconnect: true));
        Assert.AreEqual(OnboardingState.LinkQrConnecting, reconnecting.State);
        Assert.IsNull(reconnecting.QrData);
        Assert.IsNull(reconnecting.QrExpiresAtUtc);
        Assert.IsFalse(string.IsNullOrEmpty(reconnecting.ErrorDetail));

        // Fresh QR clears offline warning banner
        var recovered = sm.ApplyEvent(new QrCodeEvent("qr-2", TimeSpan.FromSeconds(55)));
        Assert.AreEqual(OnboardingState.LinkQrReady, recovered.State);
        Assert.IsNull(recovered.ErrorDetail);

        // Phone code ready -> confirming -> expired
        sm.SwitchToPhoneInput();
        var codeState = sm.SetPairCodeReady("ABCD1234", "+919876543210", TimeSpan.FromSeconds(180));
        Assert.AreEqual(clock.GetUtcNow() + TimeSpan.FromSeconds(180), codeState.PairCodeExpiresAtUtc);
        Assert.IsFalse(codeState.IsPairCodeExpired);
        Assert.IsFalse(codeState.IsPairCodeConfirming);

        var confirming = sm.ApplyEvent(new PairCodeConfirmingEvent());
        Assert.IsTrue(confirming.IsPairCodeConfirming);

        var expired = sm.MarkPairCodeExpired();
        Assert.IsTrue(expired.IsPairCodeExpired);
        Assert.IsFalse(expired.IsPairCodeConfirming);
    }

    [TestMethod]
    public void TransientDisconnect_DuringPostPairSyncAndReadyShell_PreservesProgressAndResumesCleanly()
    {
        var sm = new OnboardingStateMachine();
        sm.SetStorageLoaded(false);
        sm.BeginQrLinking();

        sm.ApplyEvent(new PairSuccessEvent("15550100001@s.whatsapp.net", "100000000000001@lid"));
        var pairDrop = sm.ApplyEvent(new DisconnectedEvent("Socket closed", WillReconnect: true));
        Assert.AreEqual(OnboardingState.PairingFinishing, pairDrop.State);
        Assert.AreEqual(5, pairDrop.SyncProgress);
        StringAssert.Contains(pairDrop.StatusText, "reconnecting");
        StringAssert.Contains(pairDrop.SyncDetailText, "Waiting");

        var reconnected = sm.ApplyEvent(new ConnectedEvent("15550100001@s.whatsapp.net", "100000000000001@lid"));
        Assert.AreEqual(OnboardingState.Syncing, reconnected.State);
        Assert.IsNull(reconnected.SyncDetailText);

        sm.ApplyEvent(new OfflineSyncPreviewEvent(ExpectedCount: 10, Messages: 8));
        var hs = sm.ApplyEvent(new HistorySyncReceivedEvent(
            new WhatsApp.Protocol.HistorySync.HistorySyncBatch(
                global::Whatsapp.HistorySync.Types.HistorySyncType.InitialBootstrap,
                ChunkOrder: 1,
                Progress: 50,
                LidMappings: [],
                Pushnames: [],
                InlineContacts: [],
                Conversations: [])));
        double progressBeforeDrop = hs.SyncProgress;
        Assert.IsTrue(progressBeforeDrop >= 50);

        var syncDrop = sm.ApplyEvent(new DisconnectedEvent("Network changed", WillReconnect: true));
        Assert.AreEqual(OnboardingState.Syncing, syncDrop.State);
        Assert.AreEqual(progressBeforeDrop, syncDrop.SyncProgress);
        StringAssert.Contains(syncDrop.StatusText, "reconnecting");

        // Transient ConnectFailure followed immediately by DisconnectedEvent(WillReconnect: true) must recover too.
        sm.ApplyEvent(new ConnectFailureEvent(503, "Service unavailable"));
        var transientRecovered = sm.ApplyEvent(new DisconnectedEvent("Retry", WillReconnect: true));
        Assert.AreEqual(OnboardingState.Connecting, transientRecovered.State);
        Assert.AreEqual(progressBeforeDrop, transientRecovered.SyncProgress);
        Assert.IsNull(transientRecovered.ErrorDetail);

        var resumed = sm.ApplyEvent(new ConnectedEvent("15550100001@s.whatsapp.net", "100000000000001@lid"));
        Assert.AreEqual(OnboardingState.Syncing, resumed.State);
        Assert.AreEqual(progressBeforeDrop, resumed.SyncProgress);

        var ready = sm.ApplyEvent(new OfflineSyncCompletedEvent(ProcessedCount: 10));
        Assert.AreEqual(OnboardingState.ReadyForChats, ready.State);

        var shellDrop = sm.ApplyEvent(new DisconnectedEvent("Idle drop", WillReconnect: true));
        Assert.AreEqual(OnboardingState.ReadyForChats, shellDrop.State);
        StringAssert.Contains(shellDrop.SyncDetailText, "reconnecting");

        var shellRestored = sm.ApplyEvent(new ConnectedEvent("15550100001@s.whatsapp.net", "100000000000001@lid"));
        Assert.AreEqual(OnboardingState.ReadyForChats, shellRestored.State);
        Assert.IsNull(shellRestored.SyncDetailText);
    }

    [TestMethod]
    public void LivePostPairOrder_EmptyOfflineDoneHoldsUntilBootstrap_ThenTracksRecentSyncInBackground()
    {
        var sm = new OnboardingStateMachine();
        sm.SetStorageLoaded(false);
        sm.BeginQrLinking();

        sm.ApplyEvent(new PairSuccessEvent("15550100001@s.whatsapp.net", "100000000000001@lid"));
        sm.ApplyEvent(new ConnectedEvent("15550100001@s.whatsapp.net", "100000000000001@lid"));

        // On real WhatsApp Web/Mobile links, empty <offline/> arrives <1s BEFORE AppState & HistorySync.
        var emptyOffline = sm.ApplyEvent(new OfflineSyncCompletedEvent(ProcessedCount: 0));
        Assert.AreEqual(OnboardingState.Syncing, emptyOffline.State);
        StringAssert.Contains(emptyOffline.StatusText, "Loading your chats");

        // PushName / InitialStatusV3 with 0 convs keep Screen #2 open while AppState warms up.
        var appState = sm.ApplyEvent(new AppStateUpdatedEvent("critical_block", 14, 4));
        Assert.AreEqual(OnboardingState.Syncing, appState.State);

        var pushName = sm.ApplyEvent(new HistorySyncReceivedEvent(
            new WhatsApp.Protocol.HistorySync.HistorySyncBatch(
                global::Whatsapp.HistorySync.Types.HistorySyncType.PushName,
                ChunkOrder: 1,
                Progress: null,
                LidMappings: [],
                Pushnames: [new WhatsApp.Protocol.HistorySync.PushnameRecord("123@lid", "Alice")],
                InlineContacts: [],
                Conversations: [])));
        Assert.AreEqual(OnboardingState.Syncing, pushName.State);

        // InitialBootstrap (or first bulk chat chunk) immediately opens MainShellView while Recent chunks run in background.
        sm.SetSyncedCounts(56, 400);
        var bootstrap = sm.ApplyEvent(new HistorySyncReceivedEvent(
            new WhatsApp.Protocol.HistorySync.HistorySyncBatch(
                global::Whatsapp.HistorySync.Types.HistorySyncType.InitialBootstrap,
                ChunkOrder: 0,
                Progress: 5,
                LidMappings: [],
                Pushnames: [],
                InlineContacts: [],
                Conversations:
                [
                    new WhatsApp.Protocol.HistorySync.ConversationRecord(
                        "123@s.whatsapp.net", "Alice", 0, 1700000000, false, [])
                ])));
        Assert.AreEqual(OnboardingState.ReadyForChats, bootstrap.State);
        Assert.IsTrue(bootstrap.IsBackgroundSyncing);
        Assert.AreEqual(0, bootstrap.BackgroundSyncProgress);
        StringAssert.Contains(bootstrap.BackgroundSyncStatusText, "Syncing older messages");

        var recentStart = sm.ApplyEvent(new HistorySyncReceivedEvent(
            new WhatsApp.Protocol.HistorySync.HistorySyncBatch(
                global::Whatsapp.HistorySync.Types.HistorySyncType.Recent,
                ChunkOrder: 1,
                Progress: 5,
                LidMappings: [],
                Pushnames: [],
                InlineContacts: [],
                Conversations: [])));
        Assert.AreEqual(5, recentStart.BackgroundSyncProgress);
        StringAssert.Contains(recentStart.BackgroundSyncStatusText, "5%");

        var recentMid = sm.ApplyEvent(new HistorySyncReceivedEvent(
            new WhatsApp.Protocol.HistorySync.HistorySyncBatch(
                global::Whatsapp.HistorySync.Types.HistorySyncType.Recent,
                ChunkOrder: 8,
                Progress: 41,
                LidMappings: [],
                Pushnames: [],
                InlineContacts: [],
                Conversations: [])));
        Assert.AreEqual(OnboardingState.ReadyForChats, recentMid.State);
        Assert.IsTrue(recentMid.IsBackgroundSyncing);
        Assert.AreEqual(41, recentMid.BackgroundSyncProgress);
        StringAssert.Contains(recentMid.BackgroundSyncStatusText, "41%");

        // Null-progress NonBlockingData or lower Progress values must never push BackgroundSyncProgress backwards.
        var nonBlocking = sm.ApplyEvent(new HistorySyncReceivedEvent(
            new WhatsApp.Protocol.HistorySync.HistorySyncBatch(
                global::Whatsapp.HistorySync.Types.HistorySyncType.NonBlockingData,
                ChunkOrder: null,
                Progress: null,
                LidMappings: [],
                Pushnames: [],
                InlineContacts: [],
                Conversations: [])));
        Assert.AreEqual(41, nonBlocking.BackgroundSyncProgress);

        var outOfOrderLower = sm.ApplyEvent(new HistorySyncReceivedEvent(
            new WhatsApp.Protocol.HistorySync.HistorySyncBatch(
                global::Whatsapp.HistorySync.Types.HistorySyncType.Recent,
                ChunkOrder: 2,
                Progress: 5,
                LidMappings: [],
                Pushnames: [],
                InlineContacts: [],
                Conversations: [])));
        Assert.AreEqual(41, outOfOrderLower.BackgroundSyncProgress);

        var recentDone = sm.ApplyEvent(new HistorySyncReceivedEvent(
            new WhatsApp.Protocol.HistorySync.HistorySyncBatch(
                global::Whatsapp.HistorySync.Types.HistorySyncType.Recent,
                ChunkOrder: 20,
                Progress: 100,
                LidMappings: [],
                Pushnames: [],
                InlineContacts: [],
                Conversations: [])));
        Assert.AreEqual(OnboardingState.ReadyForChats, recentDone.State);
        Assert.IsFalse(recentDone.IsBackgroundSyncing);
        Assert.AreEqual(100, recentDone.BackgroundSyncProgress);
        Assert.IsNull(recentDone.BackgroundSyncStatusText);
    }

    [TestMethod]
    public void RestorePersistedSyncState_RestoresProgressAndPausedBannerAcrossRestarts()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 28, 8, 0, 0, TimeSpan.Zero));
        var sm = new OnboardingStateMachine(clock);
        sm.SetStorageLoaded(isRegistered: true);

        long pausedUntilMs = clock.GetUtcNow().AddMinutes(15).ToUnixTimeMilliseconds();
        var restored = sm.RestorePersistedSyncState(
            new HistorySyncProgressState(
                InitialCompleted: true,
                RecentCompleted: false,
                LastChunkOrder: 8,
                TotalChunks: 20,
                LatestProgress: 40,
                PausedUntilUtcMs: pausedUntilMs),
            pendingCount: 2,
            existingChatCount: 50);

        Assert.AreEqual(OnboardingState.ReadyForChats, restored.State);
        Assert.IsTrue(restored.IsBackgroundSyncing);
        Assert.IsTrue(restored.IsBackgroundSyncPaused);
        Assert.AreEqual(40, restored.BackgroundSyncProgress);
        StringAssert.Contains(restored.BackgroundSyncStatusText, "Syncing paused");

        // Socket connect + offline catch-up keep ReadyForChats and preserve the paused banner state.
        var afterConnect = sm.ApplyEvent(new ConnectedEvent("15550100001@s.whatsapp.net", null));
        Assert.AreEqual(OnboardingState.ReadyForChats, afterConnect.State);
        var ready = sm.ApplyEvent(new OfflineSyncCompletedEvent(ProcessedCount: 0));
        Assert.AreEqual(OnboardingState.ReadyForChats, ready.State);
        Assert.IsTrue(ready.IsBackgroundSyncing);
        Assert.IsTrue(ready.IsBackgroundSyncPaused);
        Assert.AreEqual(40, ready.BackgroundSyncProgress);

        // Incoming Recent notification clears paused state and advances % to 45%.
        var resumedNotif = sm.ApplyEvent(new HistorySyncNotificationReceivedEvent(
            global::Whatsapp.HistorySync.Types.HistorySyncType.Recent,
            ChunkOrder: 9,
            Progress: 45,
            FileLength: 50_000,
            IsInline: false));
        Assert.IsTrue(resumedNotif.IsBackgroundSyncing);
        Assert.IsFalse(resumedNotif.IsBackgroundSyncPaused);
        Assert.AreEqual(45, resumedNotif.BackgroundSyncProgress);
        StringAssert.Contains(resumedNotif.BackgroundSyncStatusText, "45%");

        // Applying a chunk with Progress=null computes % from TotalChunks.
        var computedChunk = sm.ApplyEvent(new HistorySyncReceivedEvent(
            new WhatsApp.Protocol.HistorySync.HistorySyncBatch(
                global::Whatsapp.HistorySync.Types.HistorySyncType.Recent,
                ChunkOrder: 10,
                Progress: null,
                LidMappings: [],
                Pushnames: [],
                InlineContacts: [],
                Conversations: [])));
        Assert.AreEqual(50, computedChunk.BackgroundSyncProgress);
        StringAssert.Contains(computedChunk.BackgroundSyncStatusText, "50%");

        // Pausing then expiring hides the banner cleanly.
        var paused = sm.SetBackgroundSyncPaused(true);
        Assert.IsTrue(paused.IsBackgroundSyncPaused);
        var cleared = sm.ClearPausedBannerAfterExpiry();
        Assert.IsFalse(cleared.IsBackgroundSyncing);
        Assert.IsFalse(cleared.IsBackgroundSyncPaused);
    }

    [TestMethod]
    public void AdaptiveBootstrapEvents_ShowDownloadProgressAndFailRecoveryCleanly()
    {
        var sm = new OnboardingStateMachine();
        sm.SetStorageLoaded(isRegistered: false);
        sm.BeginQrLinking();
        sm.ApplyEvent(new PairSuccessEvent("15550100001@s.whatsapp.net", null));
        sm.ApplyEvent(new ConnectedEvent("15550100001@s.whatsapp.net", null));

        var waiting = sm.SetBootstrapWaitingHint("Waiting for your phone...", "Keep WhatsApp open on your phone");
        Assert.AreEqual(OnboardingState.Syncing, waiting.State);
        Assert.AreEqual("Waiting for your phone...", waiting.StatusText);

        var notif = sm.ApplyEvent(new HistorySyncNotificationReceivedEvent(
            global::Whatsapp.HistorySync.Types.HistorySyncType.InitialBootstrap,
            ChunkOrder: 0,
            Progress: 0,
            FileLength: 4_194_304,
            IsInline: false));
        Assert.AreEqual(OnboardingState.Syncing, notif.State);
        StringAssert.Contains(notif.SyncDetailText, "4.0 MB");

        var failed = sm.FailInitialSync("Your phone didn't finish sending chats", "Tap Try again.");
        Assert.AreEqual(OnboardingState.NetworkError, failed.State);
        Assert.AreEqual("Your phone didn't finish sending chats", failed.StatusText);
        Assert.AreEqual("Tap Try again.", failed.ErrorDetail);
    }

    [TestMethod]
    public void OfflineStartup_HydratedAccountEntersReadyForChatsImmediatelyAndSurvivesOfflineDisconnect()
    {
        var sm = new OnboardingStateMachine();
        sm.SetStorageLoaded(isRegistered: true);
        var restored = sm.RestorePersistedSyncState(
            new HistorySyncProgressState(
                InitialCompleted: true,
                RecentCompleted: true,
                LastChunkOrder: 5,
                TotalChunks: 5,
                LatestProgress: 100),
            pendingCount: 0,
            existingChatCount: 12);

        Assert.AreEqual(OnboardingState.ReadyForChats, restored.State);
        Assert.IsFalse(restored.IsBackgroundSyncing);

        // Offline connect failure keeps the cached chat shell open.
        var offline = sm.ApplyEvent(new ConnectFailureEvent(-1, "No internet"));
        Assert.AreEqual(OnboardingState.ReadyForChats, offline.State);
        StringAssert.Contains(offline.SyncDetailText, "Offline");

        // Reconnect + non-blocking offline catch-up runs in the background banner and clears when done.
        var connected = sm.ApplyEvent(new ConnectedEvent("15550100001@s.whatsapp.net", null));
        Assert.AreEqual(OnboardingState.ReadyForChats, connected.State);
        Assert.IsNull(connected.SyncDetailText);

        var preview = sm.ApplyEvent(new OfflineSyncPreviewEvent(ExpectedCount: 4, Messages: 4));
        Assert.AreEqual(OnboardingState.ReadyForChats, preview.State);
        Assert.IsTrue(preview.IsBackgroundSyncing);

        var done = sm.ApplyEvent(new OfflineSyncCompletedEvent(ProcessedCount: 4));
        Assert.AreEqual(OnboardingState.ReadyForChats, done.State);
        Assert.IsFalse(done.IsBackgroundSyncing);
    }

    [TestMethod]
    public void FailInitialSync_TransitionsToNetworkError_AndBeginRetryPreservesPostPairSync()
    {
        var sm = new OnboardingStateMachine();
        sm.SetStorageLoaded(isRegistered: true);
        sm.RestorePersistedSyncState(
            new HistorySyncProgressState(InitialCompleted: false, RecentCompleted: false, LastChunkOrder: 0, TotalChunks: 0, LatestProgress: 0),
            pendingCount: 0,
            existingChatCount: 0);

        Assert.IsTrue(sm.Current.IsPaired);
        Assert.IsTrue(sm.Current.IsInitialPostPairSync);
        Assert.AreEqual(OnboardingState.Connecting, sm.Current.State);

        var failed = sm.FailInitialSync("Your phone didn't finish sending chats", "Open WhatsApp on your phone and tap Try again, or Log out to link again.");
        Assert.AreEqual(OnboardingState.NetworkError, failed.State);
        Assert.IsTrue(failed.IsPaired);
        Assert.IsTrue(failed.IsInitialPostPairSync);

        var retrying = sm.BeginRetry();
        Assert.AreEqual(OnboardingState.Connecting, retrying.State);
        Assert.IsTrue(retrying.IsPaired);
        Assert.IsTrue(retrying.IsInitialPostPairSync);
    }

    [TestMethod]
    public void PhoneMode_PreservesInlineErrorAcrossLateQr_AndClearsHintOnNewPairCode()
    {
        var sm = new OnboardingStateMachine();
        sm.SetStorageLoaded(isRegistered: false);
        sm.SwitchToPhoneInput();
        sm.SetInlinePhoneError("Invalid number");

        var afterLateQr = sm.ApplyEvent(new QrCodeEvent("late-qr", TimeSpan.FromSeconds(30)));
        Assert.AreEqual(OnboardingState.LinkPhoneInput, afterLateQr.State);
        Assert.AreEqual("Invalid number", afterLateQr.ErrorDetail);

        var codeReady = sm.ApplyEvent(new PairCodeEvent("1234-5678", "+15550100001", TimeSpan.FromSeconds(180)));
        Assert.AreEqual(OnboardingState.LinkPhoneCodeReady, codeReady.State);
        Assert.AreEqual("+15550100001", codeReady.PairPhoneDisplay);

        sm.ApplyEvent(new PairCodeRefreshRequestedEvent());
        Assert.IsNotNull(sm.Current.ActiveLinkCodeHint);

        var refreshedCode = sm.ApplyEvent(new PairCodeEvent("8765-4321", "+15550100001", TimeSpan.FromSeconds(180)));
        Assert.IsNull(refreshedCode.ActiveLinkCodeHint);
        Assert.IsFalse(refreshedCode.IsPairCodeExpired);
    }

    [TestMethod]
    public void PairErrorEvent_ClearsStaleQrOrPhoneHint()
    {
        var sm = new OnboardingStateMachine();
        sm.SetStorageLoaded(isRegistered: false);
        sm.BeginQrLinking();
        sm.ApplyEvent(new QrCodeEvent("qr-1", TimeSpan.FromSeconds(60)));

        var qrErr = sm.ApplyEvent(new PairErrorEvent(null, null, 500, "Server error"));
        Assert.AreEqual(OnboardingState.LinkQrExpired, qrErr.State);
        Assert.IsNull(qrErr.QrData);
        Assert.IsNull(qrErr.QrExpiresAtUtc);
        Assert.AreEqual("Linking failed", qrErr.StatusText);

        sm.SwitchToPhoneInput();
        sm.SetPairCodeReady("ABCD1234", "+15550100001");
        sm.ApplyEvent(new PairCodeRefreshRequestedEvent());

        var phoneErr = sm.ApplyEvent(new PairErrorEvent(null, null, 429, "Rate limited"));
        Assert.AreEqual(OnboardingState.LinkPhoneInput, phoneErr.State);
        Assert.IsNull(phoneErr.PairCode);
        Assert.IsNull(phoneErr.ActiveLinkCodeHint);
        Assert.AreEqual("Rate limited", phoneErr.ErrorDetail);
    }

    [TestMethod]
    public void TerminalStreamAndBanEvents_AreNotClobberedByTrailingDisconnect_AndLoggedOutResetsSyncState()
    {
        var sm = new OnboardingStateMachine();
        sm.SetStorageLoaded(isRegistered: true);
        sm.RestorePersistedSyncState(
            new HistorySyncProgressState(InitialCompleted: true, RecentCompleted: false, LastChunkOrder: 1, TotalChunks: 4, LatestProgress: 25),
            pendingCount: 3,
            existingChatCount: 5);
        Assert.AreEqual(OnboardingState.ReadyForChats, sm.Current.State);
        Assert.IsTrue(sm.Current.IsBackgroundSyncing);

        var replaced = sm.ApplyEvent(new StreamReplacedEvent());
        Assert.AreEqual(OnboardingState.NetworkError, replaced.State);
        Assert.AreEqual("WhatsApp is open elsewhere", replaced.StatusText);

        var afterTrailingDisconnect = sm.ApplyEvent(new DisconnectedEvent("StreamReplaced", WillReconnect: false));
        Assert.AreEqual(OnboardingState.NetworkError, afterTrailingDisconnect.State);
        Assert.AreEqual("WhatsApp is open elsewhere", afterTrailingDisconnect.StatusText);

        var tempBan = sm.ApplyEvent(new TemporaryBanEvent(403, TimeSpan.FromMinutes(15), null, null));
        Assert.AreEqual(OnboardingState.NetworkError, tempBan.State);
        Assert.AreEqual("Temporarily banned", tempBan.StatusText);
        StringAssert.Contains(tempBan.ErrorDetail, "15 minute(s)");

        var outdated = sm.ApplyEvent(new ClientOutdatedEvent(null));
        Assert.AreEqual(OnboardingState.NetworkError, outdated.State);
        Assert.AreEqual("Update required", outdated.StatusText);

        var loggedOut = sm.ApplyEvent(new LoggedOutEvent(OnConnect: false, ReasonCode: 401));
        Assert.AreEqual(OnboardingState.LoggedOutOrReset, loggedOut.State);
        Assert.IsFalse(loggedOut.IsPaired);
        Assert.IsFalse(loggedOut.IsBackgroundSyncing);
        Assert.IsFalse(loggedOut.IsInitialPostPairSync);
        Assert.AreEqual(0, loggedOut.SyncProgress);
        Assert.IsNull(loggedOut.SyncDetailText);
    }

    private sealed class FakeTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public void Advance(TimeSpan delta) => _now += delta;
        public override DateTimeOffset GetUtcNow() => _now;
    }
}
