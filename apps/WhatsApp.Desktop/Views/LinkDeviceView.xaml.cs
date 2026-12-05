using System.Globalization;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using QRCoder;
using WhatsApp.Desktop.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Streams;
using Windows.System;

namespace WhatsApp.Desktop.Views;

public sealed partial class LinkDeviceView : UserControl
{
    private const double CompactThreshold = 680.0;

    private OnboardingSessionController? _session;
    private string? _renderedQrData;
    private string? _currentCode;
    private CountryDialEntry _selectedCountry;
    private bool _countryManuallyChosen;
    private bool _hasPhoneError;
    private DateTimeOffset? _qrExpiresAtUtc;
    private DateTimeOffset? _pairCodeExpiresAtUtc;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _qrCountdownTimer;
    private bool _pairCodeExpiryNotified;
    private bool? _lastCompactMode;
    private bool _isUnloaded;
    private bool _isSubmittingPhone;
    private CancellationTokenSource? _copyResetCts;

    public LinkDeviceView()
    {
        InitializeComponent();
        _selectedCountry = new CountryDialEntry("US", 1, "United States");
        ApplySelectedCountry(_selectedCountry, manual: false);
        Loaded += LinkDeviceView_Loaded;
        Unloaded += LinkDeviceView_Unloaded;
        _ = WarmUpCountryCatalogAsync();
    }

    private void LinkDeviceView_Loaded(object sender, RoutedEventArgs e)
    {
        _isUnloaded = false;
    }

    private async Task WarmUpCountryCatalogAsync()
    {
        try
        {
            CountryDialEntry resolved = await Task.Run(() => CountryCallingCatalog.ResolveByIsoOrDefault(null)).ConfigureAwait(true);
            if (_isUnloaded)
            {
                return;
            }
            if (!_countryManuallyChosen && string.IsNullOrWhiteSpace(_session?.Snapshot.DetectedCountryIso))
            {
                ApplySelectedCountry(resolved, manual: false);
            }
        }
        catch
        {
            // Default country fallback ("US") is already applied.
        }
    }

    private void LinkDeviceView_Unloaded(object sender, RoutedEventArgs e)
    {
        _isUnloaded = true;
        StopAllCountdowns();
        CancelCopyResetTimer();
    }

    public void Bind(OnboardingSessionController session)
    {
        _session = session;
    }

    public void ApplySnapshot(OnboardingSnapshot snapshot)
    {
        if (!_countryManuallyChosen && !string.IsNullOrWhiteSpace(snapshot.DetectedCountryIso))
        {
            ApplySelectedCountry(CountryCallingCatalog.ResolveByIsoOrDefault(snapshot.DetectedCountryIso), manual: false);
        }

        bool phoneMode = snapshot.State is OnboardingState.LinkPhoneInput or OnboardingState.LinkPhoneCodeReady;
        QrModeGrid.Visibility = phoneMode ? Visibility.Collapsed : Visibility.Visible;
        PhoneModePanel.Visibility = phoneMode ? Visibility.Visible : Visibility.Collapsed;

        // Keep QR title clean on left, hide duplicate title in Phone mode (PhonePanel has its own centered header)
        CardTitleText.Visibility = phoneMode ? Visibility.Collapsed : Visibility.Visible;

        if (!phoneMode)
        {
            StopPairCodeCountdown();
            ApplyQrState(snapshot);
        }
        else
        {
            StopQrCountdown();
            ApplyPhoneState(snapshot);
        }
    }

    private void LayoutRoot_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool compact = e.NewSize.Width < CompactThreshold;
        if (_lastCompactMode == compact)
        {
            return;
        }
        _lastCompactMode = compact;
        ApplyResponsiveLayout(compact);
    }

    private void ApplyResponsiveLayout(bool compact)
    {
        if (compact)
        {
            LayoutRoot.Padding = new Thickness(14);
            LinkCard.Padding = new Thickness(18);
            LinkCard.MaxWidth = 440;
            LinkCard.MinHeight = 468;
            CardInnerGrid.RowSpacing = 14;

            QrCol0.Width = new GridLength(1, GridUnitType.Star);
            QrColGap.Width = new GridLength(0);
            QrCol1.Width = new GridLength(0);

            Grid.SetRow(QrVisualColumn, 0);
            Grid.SetColumn(QrVisualColumn, 0);
            QrVisualBox.Width = 184;
            QrVisualBox.Height = 184;
            QrVisualBox.Padding = new Thickness(12);

            Grid.SetRow(QrInstructionsPanel, 1);
            Grid.SetColumn(QrInstructionsPanel, 0);
            QrInstructionsPanel.Margin = new Thickness(0, 14, 0, 0);
            QrInstructionsPanel.Spacing = 10;
            QrStepsPanel.Spacing = 6;
        }
        else
        {
            LayoutRoot.Padding = new Thickness(24);
            LinkCard.Padding = new Thickness(32);
            LinkCard.MaxWidth = 700;
            LinkCard.MinHeight = 392;
            CardInnerGrid.RowSpacing = 24;

            QrCol0.Width = new GridLength(244);
            QrColGap.Width = new GridLength(32);
            QrCol1.Width = new GridLength(1, GridUnitType.Star);

            Grid.SetRow(QrVisualColumn, 0);
            Grid.SetColumn(QrVisualColumn, 0);
            QrVisualBox.Width = 244;
            QrVisualBox.Height = 244;
            QrVisualBox.Padding = new Thickness(16);

            Grid.SetRow(QrInstructionsPanel, 0);
            Grid.SetColumn(QrInstructionsPanel, 2);
            QrInstructionsPanel.Margin = new Thickness(0);
            QrInstructionsPanel.Spacing = 14;
            QrStepsPanel.Spacing = 8;
        }
    }

    private void ApplyQrState(OnboardingSnapshot snapshot)
    {
        if (!string.IsNullOrEmpty(snapshot.ErrorDetail))
        {
            QrInlineError.Message = snapshot.ErrorDetail;
            QrInlineError.IsOpen = true;
        }
        else
        {
            QrInlineError.IsOpen = false;
        }

        switch (snapshot.State)
        {
            case OnboardingState.LinkQrConnecting:
                _renderedQrData = null;
                StopQrCountdown();
                SetQrSurfaceWhite(false);
                QrImage.Source = null;
                QrImage.Visibility = Visibility.Collapsed;
                QrLoadingPanel.Visibility = Visibility.Visible;
                QrLoadingText.Text = snapshot.StatusText;
                QrExpiredOverlay.Visibility = Visibility.Collapsed;
                break;

            case OnboardingState.LinkQrReady when !string.IsNullOrEmpty(snapshot.QrData):
                QrLoadingPanel.Visibility = Visibility.Collapsed;
                QrExpiredOverlay.Visibility = Visibility.Collapsed;
                SetQrSurfaceWhite(true);
                StartQrCountdown(snapshot.QrExpiresAtUtc);
                if (!string.Equals(_renderedQrData, snapshot.QrData, StringComparison.Ordinal))
                {
                    _renderedQrData = snapshot.QrData;
                    _ = RenderDefaultQrAsync(snapshot.QrData);
                }
                else
                {
                    QrImage.Visibility = Visibility.Visible;
                }
                break;

            case OnboardingState.LinkQrExpired:
                StopQrCountdown();
                QrLoadingPanel.Visibility = Visibility.Collapsed;
                SetQrSurfaceWhite(true);
                QrExpiredOverlay.Visibility = Visibility.Visible;
                break;
        }
    }

    private void StartQrCountdown(DateTimeOffset? expiresAtUtc)
    {
        _qrExpiresAtUtc = expiresAtUtc;
        if (expiresAtUtc is null)
        {
            StopQrCountdown();
            return;
        }

        EnsureCountdownTimerRunning();
        UpdateAllCountdowns();
    }

    private void StopQrCountdown()
    {
        _qrExpiresAtUtc = null;
        QrCountdownText.Opacity = 0;
        if (_pairCodeExpiresAtUtc is null)
        {
            _qrCountdownTimer?.Stop();
        }
    }

    private void StartPairCodeCountdown(DateTimeOffset? expiresAtUtc)
    {
        _pairCodeExpiresAtUtc = expiresAtUtc;
        _pairCodeExpiryNotified = false;
        if (expiresAtUtc is null)
        {
            StopPairCodeCountdown();
            return;
        }

        EnsureCountdownTimerRunning();
        UpdateAllCountdowns();
    }

    private void StopPairCodeCountdown()
    {
        _pairCodeExpiresAtUtc = null;
        PairCodeCountdownText.Visibility = Visibility.Collapsed;
        if (_qrExpiresAtUtc is null)
        {
            _qrCountdownTimer?.Stop();
        }
    }

    private void StopAllCountdowns()
    {
        _qrExpiresAtUtc = null;
        _pairCodeExpiresAtUtc = null;
        _qrCountdownTimer?.Stop();
        QrCountdownText.Opacity = 0;
    }

    private void EnsureCountdownTimerRunning()
    {
        if (_qrCountdownTimer is null)
        {
            _qrCountdownTimer = DispatcherQueue.CreateTimer();
            _qrCountdownTimer.Interval = TimeSpan.FromMilliseconds(250);
            _qrCountdownTimer.Tick += (_, _) => UpdateAllCountdowns();
        }

        if (!_qrCountdownTimer.IsRunning)
        {
            _qrCountdownTimer.Start();
        }
    }

    private void UpdateAllCountdowns()
    {
        if (_isUnloaded)
        {
            return;
        }

        if (_qrExpiresAtUtc is { } qrExp)
        {
            int remainingSec = Math.Max(0, (int)Math.Ceiling((qrExp - DateTimeOffset.UtcNow).TotalSeconds));
            QrCountdownText.Text = remainingSec > 0
                ? $"QR code updates in {remainingSec}s"
                : "Updating QR code...";
            QrCountdownText.Opacity = 1;
        }
        else
        {
            QrCountdownText.Opacity = 0;
        }

        if (_pairCodeExpiresAtUtc is { } pcExp)
        {
            int remainingSec = Math.Max(0, (int)Math.Ceiling((pcExp - DateTimeOffset.UtcNow).TotalSeconds));
            if (remainingSec > 0)
            {
                int mins = remainingSec / 60;
                int secs = remainingSec % 60;
                PairCodeCountdownText.Text = $"Code expires in {mins}:{secs:D2}";
                PairCodeCountdownText.Visibility = Visibility.Visible;
            }
            else if (!_pairCodeExpiryNotified)
            {
                _pairCodeExpiryNotified = true;
                StopPairCodeCountdown();
                _session?.MarkPairCodeExpired();
            }
        }
    }

    private void SetQrSurfaceWhite(bool white)
    {
        QrVisualBox.Background = white
            ? new SolidColorBrush(Colors.White)
            : (Brush)Application.Current.Resources["ControlFillColorDefaultBrush"];
    }

    private void ApplyPhoneState(OnboardingSnapshot snapshot)
    {
        bool codeReady = snapshot.State == OnboardingState.LinkPhoneCodeReady && !string.IsNullOrEmpty(snapshot.PairCode);
        PhoneInputPanel.Visibility = codeReady ? Visibility.Collapsed : Visibility.Visible;
        PhoneCodePanel.Visibility = codeReady ? Visibility.Visible : Visibility.Collapsed;

        if (!codeReady)
        {
            _currentCode = null;
            CancelCopyResetTimer();
            StopPairCodeCountdown();
            _hasPhoneError = !string.IsNullOrEmpty(snapshot.ErrorDetail);
            if (_hasPhoneError)
            {
                PhoneErrorText.Text = snapshot.ErrorDetail!;
                PhoneErrorText.Visibility = Visibility.Visible;
            }
            else
            {
                PhoneErrorText.Visibility = Visibility.Collapsed;
            }
            UpdatePhoneBorderVisual();
        }
        else
        {
            CodeHeaderText.Text = snapshot.IsPairCodeExpired
                ? "Code expired"
                : "Enter this code on your phone";

            CodePhonePromptText.Text = snapshot.IsPairCodeExpired
                ? "Generate a new one-time code to continue."
                : string.IsNullOrEmpty(snapshot.PairPhoneDisplay)
                    ? "Check the WhatsApp notification on your phone:"
                    : $"Check the WhatsApp notification on {snapshot.PairPhoneDisplay}";

            if (!string.Equals(_currentCode, snapshot.PairCode, StringComparison.Ordinal))
            {
                CancelCopyResetTimer();
                _currentCode = snapshot.PairCode;
                RebuildCodeTiles(snapshot.PairCode!);
                CopyCodeButton.Content = "Copy code";
            }

            CodeTilesPanel.Opacity = snapshot.IsPairCodeExpired ? 0.35 : 1.0;
            CopyCodeButton.Visibility = snapshot.IsPairCodeExpired ? Visibility.Collapsed : Visibility.Visible;
            RegenerateCodeButton.Visibility = snapshot.IsPairCodeExpired ? Visibility.Visible : Visibility.Collapsed;
            PairCodeConfirmingPanel.Visibility = snapshot.IsPairCodeConfirming && !snapshot.IsPairCodeExpired
                ? Visibility.Visible
                : Visibility.Collapsed;

            if (snapshot.IsPairCodeExpired || snapshot.IsPairCodeConfirming)
            {
                StopPairCodeCountdown();
            }
            else
            {
                StartPairCodeCountdown(snapshot.PairCodeExpiresAtUtc);
            }

            if (!string.IsNullOrEmpty(snapshot.ActiveLinkCodeHint))
            {
                CodeHintText.Text = snapshot.ActiveLinkCodeHint;
                CodeHintText.Visibility = Visibility.Visible;
            }
            else
            {
                CodeHintText.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void ApplySelectedCountry(CountryDialEntry entry, bool manual)
    {
        _selectedCountry = entry;
        if (manual)
        {
            _countryManuallyChosen = true;
            ClearInlinePhoneErrorVisual();
        }
        SelectedCountryIsoText.Text = entry.Iso;
        SelectedCountryDialText.Text = entry.DialPrefix;
        ToolTipService.SetToolTip(CountryPickerButton, entry.DisplaySummary);
    }

    private void ClearInlinePhoneErrorVisual()
    {
        if (_hasPhoneError)
        {
            _hasPhoneError = false;
            PhoneErrorText.Visibility = Visibility.Collapsed;
            UpdatePhoneBorderVisual();
            _session?.ClearPhoneError();
        }
    }

    private void RebuildCodeTiles(string code)
    {
        CodeTilesPanel.Children.Clear();
        Brush cardBg = (Brush)Application.Current.Resources["ControlFillColorDefaultBrush"];
        Brush cardStroke = (Brush)Application.Current.Resources["ControlStrokeColorDefaultBrush"];
        Brush fg = (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"];

        for (int i = 0; i < code.Length; i++)
        {
            if (i == 4)
            {
                CodeTilesPanel.Children.Add(new TextBlock
                {
                    Text = "-",
                    FontSize = 20,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = fg,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(2, 0, 2, 0)
                });
            }

            CodeTilesPanel.Children.Add(new Border
            {
                Width = 36,
                Height = 44,
                CornerRadius = new CornerRadius(8),
                Background = cardBg,
                BorderBrush = cardStroke,
                BorderThickness = new Thickness(1),
                Child = new TextBlock
                {
                    Text = code[i].ToString(),
                    FontFamily = new FontFamily("Consolas"),
                    FontSize = 19,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = fg,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            });
        }
    }

    private async Task RenderDefaultQrAsync(string qrData)
    {
        try
        {
            byte[] pngBytes = await Task.Run(() =>
            {
                using var gen = new QRCodeGenerator();
                using QRCodeData data = gen.CreateQrCode(qrData, QRCodeGenerator.ECCLevel.L);
                using var png = new PngByteQRCode(data);
                return png.GetGraphic(8, drawQuietZones: false);
            }).ConfigureAwait(true);

            if (_isUnloaded || !string.Equals(_renderedQrData, qrData, StringComparison.Ordinal))
            {
                return;
            }

            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(pngBytes.AsBuffer());
            stream.Seek(0);

            var bitmap = new BitmapImage();
            await bitmap.SetSourceAsync(stream);

            if (!_isUnloaded && string.Equals(_renderedQrData, qrData, StringComparison.Ordinal))
            {
                QrImage.Source = bitmap;
                QrImage.Visibility = Visibility.Visible;
            }
        }
        catch (Exception ex)
        {
            if (_isUnloaded || !string.Equals(_renderedQrData, qrData, StringComparison.Ordinal))
            {
                return;
            }
            SetQrSurfaceWhite(false);
            QrLoadingPanel.Visibility = Visibility.Visible;
            QrLoadingText.Text = $"Could not display QR: {ex.Message}";
        }
    }

    private void CountryFlyout_Opening(object sender, object e)
    {
        CountrySearchBox.Text = string.Empty;
        CountryListView.ItemsSource = CountryCallingCatalog.All;
        CountryListView.SelectedItem = _selectedCountry;
        CountryListView.ScrollIntoView(_selectedCountry);
        CountrySearchBox.Focus(FocusState.Programmatic);
    }

    private void CountrySearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        var matches = CountryCallingCatalog.Search(CountrySearchBox.Text);
        CountryListView.ItemsSource = matches;
        if (matches.Count > 0)
        {
            CountryListView.SelectedIndex = 0;
        }
    }

    private void CountrySearchBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter && CountryListView.Items.Count > 0 && CountryListView.Items[0] is CountryDialEntry first)
        {
            e.Handled = true;
            ApplySelectedCountry(first, manual: true);
            CountryFlyout.Hide();
            PhoneNumberBox.Focus(FocusState.Programmatic);
        }
    }

    private void CountryListView_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is CountryDialEntry entry)
        {
            ApplySelectedCountry(entry, manual: true);
            CountryFlyout.Hide();
            PhoneNumberBox.Focus(FocusState.Programmatic);
        }
    }

    private void PhoneNumberBox_GotFocus(object sender, RoutedEventArgs e) => UpdatePhoneBorderVisual();

    private void PhoneNumberBox_LostFocus(object sender, RoutedEventArgs e) => UpdatePhoneBorderVisual();

    private void PhoneNumberBox_BeforeTextChanging(TextBox sender, TextBoxBeforeTextChangingEventArgs args)
    {
        if (string.IsNullOrEmpty(args.NewText))
        {
            return;
        }

        int prevDigits = sender.Text.Count(char.IsAsciiDigit);
        int rawNewDigits = args.NewText.Count(char.IsAsciiDigit);
        int maxDigits = PhoneNumberValidator.GetMaxDraftDigits(_selectedCountry.CallingCode, args.NewText);
        if (rawNewDigits <= prevDigits && rawNewDigits > maxDigits)
        {
            maxDigits = rawNewDigits;
        }

        string sanitized = SanitizePhoneDraft(args.NewText, maxDigits);
        if (string.Equals(sanitized, args.NewText, StringComparison.Ordinal))
        {
            return;
        }

        // Cancel disallowed single keypresses or typing past the country cap.
        args.Cancel = true;

        // If user pasted multi-character formatted text with extra labels/punctuation (e.g. "Tel: +91 98765.43210"),
        // apply the extracted digits/separators cleanly instead of discarding the paste.
        if (!string.IsNullOrEmpty(sanitized) && !string.Equals(sanitized, sender.Text, StringComparison.Ordinal))
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_isUnloaded)
                {
                    return;
                }
                PhoneNumberBox.Text = sanitized;
                PhoneNumberBox.SelectionStart = sanitized.Length;
            });
        }
    }

    private static string SanitizePhoneDraft(string raw, int maxDigits)
    {
        Span<char> buffer = raw.Length <= 64 ? stackalloc char[raw.Length] : new char[raw.Length];
        int written = 0;
        int digitCount = 0;
        bool hasPlus = false;

        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            if (char.IsAsciiDigit(c))
            {
                if (digitCount >= maxDigits)
                {
                    break;
                }
                digitCount++;
                buffer[written++] = c;
            }
            else if (c is ' ' or '-' or '(' or ')' && written > 0)
            {
                buffer[written++] = c;
            }
            else if (c == '+' && digitCount == 0 && !hasPlus)
            {
                hasPlus = true;
                buffer[written++] = c;
            }
        }

        return new string(buffer[..written]);
    }

    private void PhoneNumberBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        ClearInlinePhoneErrorVisual();
    }

    private void UpdatePhoneBorderVisual()
    {
        if (_hasPhoneError)
        {
            UnifiedPhoneBorder.BorderBrush = (Brush)Application.Current.Resources["SystemFillColorCriticalBrush"];
            UnifiedPhoneBorder.BorderThickness = new Thickness(1.5);
        }
        else if (PhoneNumberBox.FocusState != FocusState.Unfocused)
        {
            UnifiedPhoneBorder.BorderBrush = (Brush)Application.Current.Resources["AccentTextFillColorPrimaryBrush"];
            UnifiedPhoneBorder.BorderThickness = new Thickness(1.5);
        }
        else
        {
            UnifiedPhoneBorder.BorderBrush = (Brush)Application.Current.Resources["ControlStrokeColorDefaultBrush"];
            UnifiedPhoneBorder.BorderThickness = new Thickness(1);
        }
    }

    private async void BackButton_Click(object sender, RoutedEventArgs e)
    {
        if (_session is null || !BackButton.IsEnabled)
        {
            return;
        }

        BackButton.IsEnabled = false;
        try
        {
            await _session.NavigateBackFromLinkAsync().ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (!_isUnloaded)
            {
                BackButton.IsEnabled = true;
            }
        }
    }

    private async void ReloadQrButton_Click(object sender, RoutedEventArgs e)
    {
        if (_session is null || !ReloadQrButton.IsEnabled)
        {
            return;
        }

        ReloadQrButton.IsEnabled = false;
        try
        {
            await _session.ReloadQrAsync().ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (!_isUnloaded)
            {
                ReloadQrButton.IsEnabled = true;
            }
        }
    }

    private async void SwitchToPhoneButton_Click(object sender, RoutedEventArgs e)
    {
        if (_session is null || !SwitchToPhoneButton.IsEnabled)
        {
            return;
        }

        SwitchToPhoneButton.IsEnabled = false;
        try
        {
            await _session.SwitchToPhoneModeAsync().ConfigureAwait(true);
            if (!_isUnloaded)
            {
                PhoneNumberBox.Focus(FocusState.Programmatic);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (!_isUnloaded)
            {
                SwitchToPhoneButton.IsEnabled = true;
            }
        }
    }

    private async void SwitchToQrButton_Click(object sender, RoutedEventArgs e)
    {
        if (_session is null || !SwitchToQrButton.IsEnabled)
        {
            return;
        }

        SwitchToQrButton.IsEnabled = false;
        try
        {
            await _session.SwitchToQrModeAsync().ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (!_isUnloaded)
            {
                SwitchToQrButton.IsEnabled = true;
            }
        }
    }

    private void PhoneNumberBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter && RequestCodeButton.IsEnabled)
        {
            e.Handled = true;
            _ = SubmitPhoneCodeAsync();
        }
    }

    private void RequestCodeButton_Click(object sender, RoutedEventArgs e) => _ = SubmitPhoneCodeAsync();

    private async Task SubmitPhoneCodeAsync()
    {
        if (_session is null || _isSubmittingPhone)
        {
            return;
        }

        _isSubmittingPhone = true;
        string countryCode = _selectedCountry.CallingCode.ToString(CultureInfo.InvariantCulture);
        string countryName = _selectedCountry.Name;
        string number = PhoneNumberBox.Text;

        RequestCodeButton.IsEnabled = false;
        PhoneBusyRing.IsActive = true;
        PhoneBusyRing.Visibility = Visibility.Visible;
        try
        {
            await _session.RequestPhonePairCodeAsync(countryCode, number, countryName).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _isSubmittingPhone = false;
            if (!_isUnloaded)
            {
                RequestCodeButton.IsEnabled = true;
                PhoneBusyRing.IsActive = false;
                PhoneBusyRing.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void CancelCopyResetTimer()
    {
        _copyResetCts?.Cancel();
        _copyResetCts?.Dispose();
        _copyResetCts = null;
    }

    private async void CopyCodeButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_currentCode))
        {
            return;
        }

        try
        {
            var pkg = new DataPackage();
            pkg.SetText(_currentCode);
            Clipboard.SetContent(pkg);
        }
        catch
        {
            return;
        }

        CancelCopyResetTimer();
        var cts = new CancellationTokenSource();
        _copyResetCts = cts;
        CopyCodeButton.Content = "Copied";

        try
        {
            await Task.Delay(2000, cts.Token).ConfigureAwait(true);
            if (!cts.Token.IsCancellationRequested && !_isUnloaded && CopyCodeButton.Content is string s && s == "Copied")
            {
                CopyCodeButton.Content = "Copy code";
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (ReferenceEquals(_copyResetCts, cts))
            {
                _copyResetCts = null;
            }
            cts.Dispose();
        }
    }

    private async void RegenerateCodeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_session is null || !RegenerateCodeButton.IsEnabled)
        {
            return;
        }

        RegenerateCodeButton.IsEnabled = false;
        try
        {
            await _session.RegeneratePairCodeAsync().ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (!_isUnloaded)
            {
                RegenerateCodeButton.IsEnabled = true;
            }
        }
    }

    private async void NewCodeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_session is null || !NewCodeButton.IsEnabled)
        {
            return;
        }

        NewCodeButton.IsEnabled = false;
        _currentCode = null;
        CancelCopyResetTimer();
        try
        {
            await _session.ChangePhoneNumberAsync().ConfigureAwait(true);
            if (!_isUnloaded)
            {
                PhoneNumberBox.Focus(FocusState.Programmatic);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (!_isUnloaded)
            {
                NewCodeButton.IsEnabled = true;
            }
        }
    }
}
