using System.Collections.Concurrent;

namespace WhatsApp.Protocol.HistorySync;

public interface IContactRegistry
{
    void Upsert(string jid, string? name = null, string? pushname = null, string? phoneNumber = null, bool isAddressBook = false, string? firstName = null);
    bool TryGet(string jid, out ContactRecord? contact);
    IReadOnlyCollection<ContactRecord> GetAll();
    int Count { get; }
    void Clear();
}

public sealed class ContactRegistry : IContactRegistry
{
    private readonly ConcurrentDictionary<string, ContactRecord> _contacts = new(StringComparer.OrdinalIgnoreCase);

    public int Count => _contacts.Count;

    public void Upsert(string jid, string? name = null, string? pushname = null, string? phoneNumber = null, bool isAddressBook = false, string? firstName = null)
    {
        if (string.IsNullOrWhiteSpace(jid)) return;

        string normalizedJid = Normalize(jid);
        string? cleanName = NonEmptyOrNull(name);
        string? cleanPushname = NonEmptyOrNull(pushname);
        string? cleanPhone = NonEmptyOrNull(phoneNumber);
        string? cleanFirstName = NonEmptyOrNull(firstName);

        _contacts.AddOrUpdate(
            normalizedJid,
            _ => new ContactRecord(normalizedJid, cleanName, cleanPushname, cleanPhone, isAddressBook, cleanFirstName),
            (_, existing) => new ContactRecord(
                normalizedJid,
                Name: cleanName ?? existing.Name,
                Pushname: cleanPushname ?? existing.Pushname,
                PhoneNumber: cleanPhone ?? existing.PhoneNumber,
                IsAddressBookContact: isAddressBook || existing.IsAddressBookContact,
                FirstName: cleanFirstName ?? existing.FirstName
            )
        );
    }

    public bool TryGet(string jid, out ContactRecord? contact)
    {
        if (string.IsNullOrWhiteSpace(jid))
        {
            contact = null;
            return false;
        }

        string normalizedJid = Normalize(jid);
        return _contacts.TryGetValue(normalizedJid, out contact);
    }

    public IReadOnlyCollection<ContactRecord> GetAll() => _contacts.Values.ToList();

    public void Clear() => _contacts.Clear();

    private static string? NonEmptyOrNull(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value;

    private static string Normalize(string raw)
    {
        string trimmed = raw.Trim();
        int atIndex = trimmed.IndexOf('@');
        if (atIndex == -1) return StripDevice(trimmed);

        string user = StripDevice(trimmed[..atIndex]);
        string server = trimmed[(atIndex + 1)..];

        if (server.Equals("c.us", StringComparison.OrdinalIgnoreCase) ||
            server.Equals("hosted", StringComparison.OrdinalIgnoreCase))
        {
            server = "s.whatsapp.net";
        }
        else if (server.Equals("hosted.lid", StringComparison.OrdinalIgnoreCase))
        {
            server = "lid";
        }

        return $"{user}@{server.ToLowerInvariant()}";
    }

    private static string StripDevice(string userPart)
    {
        int colon = userPart.IndexOf(':');
        return colon >= 0 ? userPart[..colon] : userPart;
    }
}
