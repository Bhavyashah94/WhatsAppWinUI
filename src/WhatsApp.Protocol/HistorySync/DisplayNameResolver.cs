namespace WhatsApp.Protocol.HistorySync;

/// <summary>
/// Implements WhatsApp Web's deterministic display title priority resolution:
/// Group Subject > Address Book Name > Pushname > Resolved Phone Number > Raw ID.
/// </summary>
public static class DisplayNameResolver
{
    public static string ResolveTitle(
        string jid,
        bool isGroup,
        IGroupRegistry? groupRegistry = null,
        IContactRegistry? contactRegistry = null,
        ILidPnCache? lidPnCache = null)
    {
        if (string.IsNullOrWhiteSpace(jid)) return string.Empty;

        string trimmedJid = jid.Trim();

        // 1. Group Chat (@g.us): Group Subject takes highest priority
        if (isGroup || trimmedJid.EndsWith("@g.us", StringComparison.OrdinalIgnoreCase))
        {
            if (groupRegistry != null && groupRegistry.TryGet(trimmedJid, out var group) && group != null && !string.IsNullOrWhiteSpace(group.Subject))
            {
                return group.Subject;
            }
            if (contactRegistry != null && contactRegistry.TryGet(trimmedJid, out var groupContact) && groupContact != null && !string.IsNullOrWhiteSpace(groupContact.Name))
            {
                return groupContact.Name;
            }
            return ExtractUser(trimmedJid);
        }

        // 2. Direct Contact: Address Book Name takes priority over Pushname
        ContactRecord? directContact = null;
        if (contactRegistry != null && contactRegistry.TryGet(trimmedJid, out directContact) && directContact != null)
        {
            if (!string.IsNullOrWhiteSpace(directContact.Name))
            {
                return directContact.Name;
            }
            if (!string.IsNullOrWhiteSpace(directContact.Pushname))
            {
                return directContact.Pushname;
            }
        }

        // 3. LID Address (@lid / @hosted.lid): Resolve cryptographic mapping to Phone Number
        bool isLid = trimmedJid.EndsWith("@lid", StringComparison.OrdinalIgnoreCase) ||
                     trimmedJid.EndsWith("@hosted.lid", StringComparison.OrdinalIgnoreCase);
        if (isLid)
        {
            string? resolvedPn = null;
            if (lidPnCache != null && lidPnCache.TryGetPn(trimmedJid, out var cachedPn) && !string.IsNullOrWhiteSpace(cachedPn))
            {
                resolvedPn = cachedPn;
            }
            else if (!string.IsNullOrWhiteSpace(directContact?.PhoneNumber))
            {
                resolvedPn = directContact.PhoneNumber;
            }

            if (!string.IsNullOrWhiteSpace(resolvedPn))
            {
                // Check if address book has a name mapped to the resolved phone number
                if (contactRegistry != null && contactRegistry.TryGet(resolvedPn, out var pnContact) && pnContact != null)
                {
                    if (!string.IsNullOrWhiteSpace(pnContact.Name))
                    {
                        return pnContact.Name;
                    }
                    if (!string.IsNullOrWhiteSpace(pnContact.Pushname))
                    {
                        return pnContact.Pushname;
                    }
                }

                return FormatPhoneNumber(resolvedPn);
            }
        }

        // 4. Standard Phone Number JID (@s.whatsapp.net, @c.us, @hosted): format as international number
        if (trimmedJid.EndsWith("@s.whatsapp.net", StringComparison.OrdinalIgnoreCase) ||
            trimmedJid.EndsWith("@c.us", StringComparison.OrdinalIgnoreCase) ||
            trimmedJid.EndsWith("@hosted", StringComparison.OrdinalIgnoreCase))
        {
            return FormatPhoneNumber(trimmedJid);
        }

        // 5. Last resort fallback: raw user ID string
        return ExtractUser(trimmedJid);
    }

    /// <summary>
    /// Formats E.164 phone numbers into readable international format (e.g. +91 98765 43210).
    /// </summary>
    public static string FormatPhoneNumber(string? jidOrPhone)
    {
        if (string.IsNullOrWhiteSpace(jidOrPhone)) return string.Empty;

        string trimmed = jidOrPhone.Trim();
        if (trimmed.EndsWith("@g.us", StringComparison.OrdinalIgnoreCase) ||
            trimmed.EndsWith("@lid", StringComparison.OrdinalIgnoreCase) ||
            trimmed.EndsWith("@hosted.lid", StringComparison.OrdinalIgnoreCase) ||
            trimmed.EndsWith("@newsletter", StringComparison.OrdinalIgnoreCase) ||
            trimmed.EndsWith("@broadcast", StringComparison.OrdinalIgnoreCase))
        {
            return ExtractUser(trimmed);
        }

        string raw = ExtractUser(trimmed);
        if (string.IsNullOrWhiteSpace(raw)) return trimmed;

        string digits = new string(raw.Where(char.IsDigit).ToArray());
        if (digits.Length == 0) return raw;

        // India (+91)
        if (digits.Length == 12 && digits.StartsWith("91"))
        {
            return $"+91 {digits[2..7]} {digits[7..]}";
        }
        // US / Canada (+1)
        if (digits.Length == 11 && digits.StartsWith("1"))
        {
            return $"+1 ({digits[1..4]}) {digits[4..7]}-{digits[7..]}";
        }
        // General international
        if (digits.Length >= 8)
        {
            return $"+{digits}";
        }

        return raw;
    }

    private static string ExtractUser(string jid)
    {
        int atIndex = jid.IndexOf('@');
        string userPart = atIndex != -1 ? jid[..atIndex] : jid;
        int colonIndex = userPart.IndexOf(':');
        return colonIndex != -1 ? userPart[..colonIndex] : userPart;
    }
}
