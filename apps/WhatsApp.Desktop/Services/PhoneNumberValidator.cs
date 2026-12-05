using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace WhatsApp.Desktop.Services;

/// <summary>
/// Per-country phone number validator matching WhatsApp Web's <c>WACountriesV2</c>,
/// <c>WAWebInflatePhoneRegex</c>, and <c>WAWebPhoneUtils.isPhoneNumberValid</c> logic.
/// </summary>
public static partial class PhoneNumberValidator
{
    private sealed record FormatRule(Regex FullPattern, Regex[]? PrefixPatterns)
    {
        public bool Matches(string digits) =>
            FullPattern.IsMatch(digits)
            && (PrefixPatterns is null || PrefixPatterns.Any(p => p.IsMatch(digits)));
    }

    private sealed record CountryRule(
        FormatRule[] Formats,
        HashSet<int> AllowedLengths,
        Regex? ValidMobileRegex);

    private static readonly Lazy<IReadOnlyDictionary<string, string>> RawEntries = new(LoadRawEntries);
    private static readonly ConcurrentDictionary<string, CountryRule?> CompiledCache = new(StringComparer.Ordinal);

    /// <summary>
    /// All calling codes present in the embedded <c>WaCountriesV2.json</c> dataset.
    /// </summary>
    public static IEnumerable<string> CallingCodes => RawEntries.Value.Keys;

    /// <summary>
    /// Returns the maximum national significant number length (excluding country code) for
    /// <paramref name="callingCode"/>, mirroring <c>WAWebLinkDevicePhoneNumberEntryInputFormatUtils.getMaxPhoneNumberLength</c>.
    /// </summary>
    public static int? GetMaxNationalLength(int callingCode)
    {
        if (callingCode <= 0)
        {
            return null;
        }

        CountryRule? rule = GetCompiledRule(callingCode.ToString(CultureInfo.InvariantCulture));
        return rule is not null && rule.AllowedLengths.Count > 0
            ? rule.AllowedLengths.Max()
            : null;
    }

    /// <summary>
    /// Mirrors <c>WAWebLinkDevicePhoneNumberEntryInputFormatUtils.getMaxPhoneNumberInputLength</c>:
    /// <c>maxNationalLength + 1</c> (without country code), falling back to <c>15</c>.
    /// </summary>
    public static int GetMaxInputLength(int callingCode) =>
        GetMaxNationalLength(callingCode) is int maxLen && maxLen > 0
            ? maxLen + 1
            : 15;

    /// <summary>
    /// Computes the digit cap for the active textbox draft: national cap (<see cref="GetMaxInputLength"/>,
    /// without country code) unless an explicit <c>+</c> international prefix is present.
    /// </summary>
    public static int GetMaxDraftDigits(int selectedCallingCode, string? rawDraft)
    {
        if (!string.IsNullOrWhiteSpace(rawDraft) && rawDraft.TrimStart().StartsWith('+'))
        {
            string digits = new(rawDraft.Where(char.IsAsciiDigit).ToArray());
            if (TryResolveCountryCode(digits, out int parsedCc, out _))
            {
                return parsedCc.ToString(CultureInfo.InvariantCulture).Length + GetMaxInputLength(parsedCc);
            }
            return 15;
        }

        return GetMaxInputLength(selectedCallingCode);
    }

    /// <summary>
    /// Normalizes raw user input against the selected calling code (or an explicit <c>+</c>
    /// international prefix) and validates it using WhatsApp Web's per-country rules.
    /// </summary>
    public static bool NormalizeAndValidate(
        int selectedCallingCode,
        string? rawInput,
        out string normalizedE164Digits) =>
        NormalizeAndValidate(selectedCallingCode, countryName: null, rawInput, out normalizedE164Digits, out _);

    /// <summary>
    /// Normalizes and validates raw user input against WhatsApp Web's per-country rules, returning
    /// a contextual inline error message when invalid.
    /// </summary>
    public static bool NormalizeAndValidate(
        int selectedCallingCode,
        string? countryName,
        string? rawInput,
        out string normalizedE164Digits,
        out string errorMessage)
    {
        normalizedE164Digits = string.Empty;
        errorMessage = string.Empty;

        if (selectedCallingCode <= 0)
        {
            errorMessage = "Select a country code.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(rawInput))
        {
            errorMessage = "Enter your phone number.";
            return false;
        }

        string selectedCc = selectedCallingCode.ToString(CultureInfo.InvariantCulture);
        string trimmed = rawInput.Trim();
        bool hadPlusPrefix = trimmed.StartsWith('+');
        string inputDigits = new(trimmed.Where(char.IsAsciiDigit).ToArray());
        if (inputDigits.Length == 0)
        {
            errorMessage = "Enter digits only for your phone number.";
            return false;
        }

        string effectiveCc = selectedCc;
        string? effectiveName = countryName;
        string nationalDigits = inputDigits;

        if (hadPlusPrefix)
        {
            if (TryResolveCountryCode(inputDigits, out int parsedCc, out string parsedNational))
            {
                effectiveCc = parsedCc.ToString(CultureInfo.InvariantCulture);
                nationalDigits = parsedNational;
                if (parsedCc != selectedCallingCode)
                {
                    effectiveName = null;
                }
            }
            else
            {
                errorMessage = "Enter a valid country code.";
                return false;
            }
        }
        else if (inputDigits.Length > selectedCc.Length
            && inputDigits.StartsWith(selectedCc, StringComparison.Ordinal)
            && !IsPhoneNumberValid(effectiveCc, inputDigits)
            && IsPhoneNumberValid(effectiveCc, inputDigits[selectedCc.Length..]))
        {
            // Support pasted national+country numbers like "919876543210" when +91 is selected,
            // without stripping a valid national prefix (e.g. Brazil DDD 55 in "55991234567").
            nationalDigits = inputDigits[selectedCc.Length..];
        }

        string countryLabel = string.IsNullOrWhiteSpace(effectiveName)
            ? $"+{effectiveCc}"
            : $"{effectiveName} (+{effectiveCc})";

        if (nationalDigits.Length == 0)
        {
            errorMessage = $"Enter a phone number for {countryLabel}.";
            return false;
        }

        string e164Digits = effectiveCc + nationalDigits;
        if (e164Digits.Length > 15)
        {
            errorMessage = $"Phone number is too long for {countryLabel}.";
            return false;
        }

        if (IsPhoneNumberValid(effectiveCc, nationalDigits))
        {
            normalizedE164Digits = e164Digits;
            return true;
        }

        CountryRule? rule = GetCompiledRule(effectiveCc);
        if (rule is not null && rule.AllowedLengths.Count > 0)
        {
            int minLen = rule.AllowedLengths.Min();
            int maxLen = rule.AllowedLengths.Max();
            if (nationalDigits.Length < minLen)
            {
                errorMessage = minLen == maxLen
                    ? $"Enter a {minLen}-digit phone number for {countryLabel}."
                    : $"Phone number is too short for {countryLabel}.";
                return false;
            }
            if (nationalDigits.Length > maxLen)
            {
                errorMessage = $"Phone number is too long for {countryLabel}.";
                return false;
            }
        }

        errorMessage = $"Enter a valid {countryLabel} phone number.";
        return false;
    }

    /// <summary>
    /// Mirrors <c>WAWebLinkDevicePhoneNumberEntryInputFormatUtils.isPhoneNumberValid</c>:
    /// checks whether <paramref name="nationalDigits"/> matches any country formatter or passes
    /// <c>lengths</c> + <c>validMobileRegex</c>.
    /// </summary>
    public static bool IsPhoneNumberValid(int callingCode, string? nationalDigits) =>
        callingCode > 0
        && IsPhoneNumberValid(callingCode.ToString(CultureInfo.InvariantCulture), nationalDigits);

    /// <summary>
    /// Mirrors <c>WAWebLinkDevicePhoneNumberEntryInputFormatUtils.isPhoneNumberValid</c>.
    /// </summary>
    public static bool IsPhoneNumberValid(string callingCode, string? nationalDigits)
    {
        if (string.IsNullOrEmpty(callingCode)
            || string.IsNullOrEmpty(nationalDigits)
            || !AsciiDigitsRegex().IsMatch(nationalDigits))
        {
            return false;
        }

        CountryRule? rule = GetCompiledRule(callingCode);
        if (rule is null)
        {
            int totalLen = callingCode.Length + nationalDigits.Length;
            return nationalDigits.Length >= 4 && totalLen is >= 6 and <= 15;
        }

        if (rule.Formats.Any(f => f.Matches(nationalDigits)))
        {
            return true;
        }

        return rule.AllowedLengths.Contains(nationalDigits.Length)
            && rule.ValidMobileRegex is not null
            && rule.ValidMobileRegex.IsMatch(nationalDigits);
    }

    /// <summary>
    /// Extracts the prefix-free E.164 calling code from <paramref name="fullDigits"/>.
    /// </summary>
    public static bool TryResolveCountryCode(string fullDigits, out int callingCode, out string nationalDigits)
    {
        callingCode = 0;
        nationalDigits = string.Empty;
        if (string.IsNullOrEmpty(fullDigits))
        {
            return false;
        }

        int maxPrefix = Math.Min(3, fullDigits.Length - 1);
        for (int len = maxPrefix; len >= 1; len--)
        {
            string candidate = fullDigits[..len];
            if (RawEntries.Value.ContainsKey(candidate))
            {
                callingCode = int.Parse(candidate, CultureInfo.InvariantCulture);
                nationalDigits = fullDigits[len..];
                return true;
            }
        }

        return false;
    }

    internal static string InflatePhoneRegex(JsonElement element)
    {
        string body;
        if (element.ValueKind == JsonValueKind.Number)
        {
            string digits = element.GetRawText();
            var parts = new List<string>(digits.Length);
            foreach (char ch in digits)
            {
                int count = ch - '0';
                parts.Add(new string('.', Math.Max(0, count)));
            }
            body = string.Join(")(", parts);
        }
        else
        {
            string raw = element.GetString() ?? string.Empty;
            body = InflateTokenRegex().Replace(raw, match =>
            {
                string tok = match.Value;
                if (tok == ";")
                {
                    return ")(";
                }

                var groups = new List<string>(tok.Length);
                foreach (char ch in tok)
                {
                    if (ch >= 'a')
                    {
                        groups.Add(new string('.', ch - 'a' + 1) + "?");
                    }
                    else
                    {
                        groups.Add(new string('.', ch - 'A' + 1));
                    }
                }
                return string.Join(")(", groups);
            });
        }

        return $"({body})";
    }

    private static CountryRule? GetCompiledRule(string callingCode) =>
        CompiledCache.GetOrAdd(callingCode, CompileRule);

    private static CountryRule? CompileRule(string callingCode)
    {
        if (!RawEntries.Value.TryGetValue(callingCode, out string? rawValue)
            || string.IsNullOrWhiteSpace(rawValue))
        {
            return null;
        }

        using JsonDocument doc = JsonDocument.Parse($"[{rawValue}]");
        JsonElement root = doc.RootElement;
        int count = root.GetArrayLength();
        if (count == 0)
        {
            return null;
        }

        Regex? mobileRegex = null;
        int lengthsIndex = count - 1;
        JsonElement last = root[count - 1];
        if (last.ValueKind == JsonValueKind.String)
        {
            string pattern = last.GetString() ?? string.Empty;
            mobileRegex = new Regex($"^(?:{pattern})$", RegexOptions.CultureInvariant);
            lengthsIndex = count - 2;
        }

        HashSet<int> allowedLengths = [];
        if (lengthsIndex >= 0)
        {
            JsonElement lenElem = root[lengthsIndex];
            if (lenElem.ValueKind == JsonValueKind.Number)
            {
                allowedLengths.Add(lenElem.GetInt32());
            }
            else if (lenElem.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in lenElem.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Number)
                    {
                        allowedLengths.Add(item.GetInt32());
                    }
                }
            }
        }

        int formatsCount = Math.Max(0, lengthsIndex);
        var formats = new List<FormatRule>(formatsCount);
        for (int i = 0; i < formatsCount; i++)
        {
            formats.Add(CompileFormatRule(root[i]));
        }

        return new CountryRule([.. formats], allowedLengths, mobileRegex);
    }

    private static FormatRule CompileFormatRule(JsonElement entry)
    {
        if (entry.ValueKind != JsonValueKind.Array)
        {
            string pattern = InflatePhoneRegex(entry);
            return new FormatRule(new Regex($"^{pattern}$", RegexOptions.CultureInvariant), null);
        }

        string inflated = InflatePhoneRegex(entry[0]);
        var fullPattern = new Regex($"^{inflated}$", RegexOptions.CultureInvariant);
        Regex[]? prefixPatterns = null;

        if (entry.GetArrayLength() >= 2)
        {
            JsonElement pref = entry[1];
            bool skip = pref.ValueKind == JsonValueKind.Null
                || (pref.ValueKind == JsonValueKind.Number && pref.TryGetInt32(out int numVal) && numVal == -1);

            if (!skip)
            {
                if (pref.ValueKind == JsonValueKind.Array)
                {
                    var list = new List<Regex>();
                    foreach (JsonElement p in pref.EnumerateArray())
                    {
                        string ps = p.ValueKind == JsonValueKind.String ? p.GetString() ?? string.Empty : p.GetRawText();
                        list.Add(new Regex($"^({ps})", RegexOptions.CultureInvariant));
                    }
                    prefixPatterns = [.. list];
                }
                else
                {
                    string ps = pref.ValueKind == JsonValueKind.String ? pref.GetString() ?? string.Empty : pref.GetRawText();
                    prefixPatterns = [new Regex($"^({ps})", RegexOptions.CultureInvariant)];
                }
            }
        }

        return new FormatRule(fullPattern, prefixPatterns);
    }

    private static IReadOnlyDictionary<string, string> LoadRawEntries()
    {
        Assembly asm = typeof(PhoneNumberValidator).Assembly;
        const string resourceName = "WhatsApp.Desktop.Assets.WaCountriesV2.json";
        using Stream stream = asm.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Missing embedded resource '{resourceName}'.");

        var dict = JsonSerializer.Deserialize<Dictionary<string, string>>(stream)
            ?? throw new InvalidOperationException("Failed to deserialize WaCountriesV2.json.");
        return new Dictionary<string, string>(dict, StringComparer.Ordinal);
    }

    [GeneratedRegex("^[0-9]+$")]
    private static partial Regex AsciiDigitsRegex();

    [GeneratedRegex(";|[a-zA-Z]+")]
    private static partial Regex InflateTokenRegex();
}
