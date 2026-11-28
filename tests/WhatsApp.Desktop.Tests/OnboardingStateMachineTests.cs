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
        Assert.IsTrue(CountryCallingCatalog.All.Count > 200);

        CountryDialEntry india = CountryCallingCatalog.ResolveByIsoOrDefault("in");
        Assert.AreEqual("IN", india.Iso);
        Assert.AreEqual(91, india.CallingCode);

        CountryDialEntry kosovo = CountryCallingCatalog.ResolveByIsoOrDefault("XK");
        Assert.AreEqual(383, kosovo.CallingCode);

        var byIso = CountryCallingCatalog.Search("BR");
        Assert.IsTrue(byIso.Any(c => c.Iso == "BR" && c.CallingCode == 55));

        var byCode = CountryCallingCatalog.Search("+971");
        Assert.IsTrue(byCode.Any(c => c.Iso == "AE" && c.CallingCode == 971));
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

    private sealed class FakeTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public void Advance(TimeSpan delta) => _now += delta;
        public override DateTimeOffset GetUtcNow() => _now;
    }
}
