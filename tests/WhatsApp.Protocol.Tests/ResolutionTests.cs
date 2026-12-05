using Microsoft.VisualStudio.TestTools.UnitTesting;
using WhatsApp.Protocol.Binary;
using WhatsApp.Protocol.HistorySync;

namespace WhatsApp.Protocol.Tests;

[TestClass]
public sealed class ResolutionTests
{
    [TestMethod]
    public void LidPnCache_Bidirectional_Lookup_With_Normalization()
    {
        var cache = new LidPnCache();

        cache.Learn("15550100101@c.us", "100000000000101@lid");

        // LID -> PN lookup
        Assert.IsTrue(cache.TryGetPn("100000000000101@lid", out string? pn));
        Assert.AreEqual("15550100101@s.whatsapp.net", pn);

        // PN -> LID lookup (even if queried with @c.us or @s.whatsapp.net)
        Assert.IsTrue(cache.TryGetLid("15550100101@s.whatsapp.net", out string? lid1));
        Assert.AreEqual("100000000000101@lid", lid1);

        Assert.IsTrue(cache.TryGetLid("15550100101@c.us", out string? lid2));
        Assert.AreEqual("100000000000101@lid", lid2);
    }

    [TestMethod]
    public void LidPnCache_Handles_InvalidInputs_AgentSuffix_And_Remove()
    {
        var cache = new LidPnCache();

        // Null/whitespace lookups return false without throwing.
        Assert.IsFalse(cache.TryGetPn(null!, out string? pnNull));
        Assert.IsNull(pnNull);
        Assert.IsFalse(cache.TryGetPn("   ", out string? pnWs));
        Assert.IsNull(pnWs);
        Assert.IsFalse(cache.TryGetLid(null!, out string? lidNull));
        Assert.IsNull(lidNull);
        Assert.IsFalse(cache.TryGetLid(string.Empty, out string? lidEmpty));
        Assert.IsNull(lidEmpty);

        // Swapped or empty-user JIDs are ignored by Learn.
        cache.Learn("100000000000101@lid", "15550100101@s.whatsapp.net");
        cache.Learn("@s.whatsapp.net", "100000000000101@lid");
        Assert.AreEqual(0, cache.Count);

        // AD-format PN agent suffix (.0:12) is stripped, while dots in LID user part are preserved.
        cache.Learn("15550100101.0:12@s.whatsapp.net", "100000.1:3@hosted.lid", LidPnLearningSource.HistorySync, 100);
        Assert.IsTrue(cache.TryGetLid("15550100101@s.whatsapp.net", out string? lidFromPn));
        Assert.AreEqual("100000.1@lid", lidFromPn);
        Assert.IsTrue(cache.TryGetPn("100000.1@lid", out string? pnFromLid));
        Assert.AreEqual("15550100101@s.whatsapp.net", pnFromLid);

        // Removing an older LID does not clobber a newer LID for the same PN.
        cache.Learn("15550100101@s.whatsapp.net", "200000000000202@lid", LidPnLearningSource.Usync, 200);
        Assert.IsTrue(cache.Remove("100000.1@lid"));
        Assert.IsFalse(cache.TryGetPn("100000.1@lid", out _));
        Assert.IsTrue(cache.TryGetLid("15550100101@s.whatsapp.net", out string? latestLid));
        Assert.AreEqual("200000000000202@lid", latestLid);

        // Removing the current LID clears the PN -> LID mapping as well.
        Assert.IsTrue(cache.Remove("200000000000202@lid"));
        Assert.IsFalse(cache.TryGetLid("15550100101@s.whatsapp.net", out _));
        Assert.IsFalse(cache.Remove("200000000000202@lid"));
        Assert.AreEqual(0, cache.Count);
    }

    [TestMethod]
    public void GroupSyncIq_Builds_Expected_Participating_Iq()
    {
        var node = GroupSyncIq.BuildParticipatingIq("test_iq_123");

        Assert.AreEqual("iq", node.Tag);
        Assert.AreEqual("test_iq_123", node.GetAttr("id"));
        Assert.AreEqual("g.us", node.GetAttr("to"));
        Assert.AreEqual("get", node.GetAttr("type"));
        Assert.AreEqual("w:g2", node.GetAttr("xmlns"));

        var child = node.GetChild("participating");
        Assert.IsNotNull(child);
    }

    [TestMethod]
    public void GroupSyncIq_Parses_Participating_Response()
    {
        // Construct synthetic XML response: <iq type="result"><groups><group id="120363000000000101" subject="Sample Discussion Group" creation="1700000101" owner="100000000000102@lid"><description>Synthetic group</description></group></groups></iq>
        var groupNode = new Node("group")
            .SetAttr("id", "120363000000000101")
            .SetAttr("subject", "Sample Discussion Group")
            .SetAttr("creation", "1700000101")
            .SetAttr("owner", "100000000000102@lid");

        groupNode.Content = new Node[]
        {
            new Node("description", new NodeContent.StringContent("Synthetic group"))
        };

        var groupsContainer = new Node("groups", new Node[] { groupNode });
        var iqResponse = new Node("iq", new Dictionary<string, NodeValue> { ["type"] = "result" }, new Node[] { groupsContainer });

        var parsed = GroupSyncIq.ParseParticipatingResponse(iqResponse);

        Assert.AreEqual(1, parsed.Count);
        var g = parsed[0];
        Assert.AreEqual("120363000000000101@g.us", g.Id);
        Assert.AreEqual("Sample Discussion Group", g.Subject);
        Assert.AreEqual("100000000000102@lid", g.Owner);
        Assert.AreEqual(1700000101ul, g.Creation);
        Assert.AreEqual("Synthetic group", g.Description);
    }

    [TestMethod]
    public void GroupSyncIq_Builds_Participating_Iq_With_Optional_Children()
    {
        var node = GroupSyncIq.BuildParticipatingIq("test_iq_opts", includeParticipants: true, includeDescription: true);
        var participating = node.GetChild("participating");
        Assert.IsNotNull(participating);
        Assert.IsNotNull(participating.GetChild("participants"));
        Assert.IsNotNull(participating.GetChild("description"));
    }

    [TestMethod]
    public void GroupSyncIq_Parses_Canonical_Locked_Announcement_Body_And_Size()
    {
        var groupNode = new Node("group")
            .SetAttr("id", "120363000000000202@g.us")
            .SetAttr("subject", "Canonical Group")
            .SetAttr("creator", "100000000000102@lid")
            .SetAttr("creation", "1700000202")
            .SetAttr("size", "42");

        groupNode.Content = new Node[]
        {
            new Node("locked"),
            new Node("announcement"),
            new Node("description", new Dictionary<string, NodeValue> { ["id"] = "desc1", ["t"] = "1700000205" }, new Node[]
            {
                new Node("body", new NodeContent.StringContent("Canonical body text"))
            })
        };

        var truncatedNode = new Node("group")
            .SetAttr("id", "120363000000000303")
            .SetAttr("truncated", "true")
            .SetAttr("size", "1500");

        var groupsContainer = new Node("groups", new Node[] { groupNode, truncatedNode });
        var iqResponse = new Node("iq", new Dictionary<string, NodeValue> { ["type"] = "result" }, new Node[] { groupsContainer });

        var parsed = GroupSyncIq.ParseParticipatingResponse(iqResponse);

        Assert.AreEqual(2, parsed.Count);

        var g = parsed[0];
        Assert.AreEqual("120363000000000202@g.us", g.Id);
        Assert.AreEqual("Canonical Group", g.Subject);
        Assert.IsTrue(g.Restrict);
        Assert.IsTrue(g.Announce);
        Assert.AreEqual("Canonical body text", g.Description);
        Assert.AreEqual(42, g.ParticipantsCount);

        var trunc = parsed[1];
        Assert.AreEqual("120363000000000303@g.us", trunc.Id);
        Assert.AreEqual(1500, trunc.ParticipantsCount);
    }

    [TestMethod]
    public void GroupSyncIq_Ignores_Error_Iq_Response()
    {
        var errorIq = new Node("iq", new Dictionary<string, NodeValue> { ["type"] = "error" }, new Node[]
        {
            new Node("error", new Dictionary<string, NodeValue> { ["code"] = "400" })
        });

        var parsed = GroupSyncIq.ParseParticipatingResponse(errorIq);
        Assert.AreEqual(0, parsed.Count);
    }

    [TestMethod]
    public void DisplayNameResolver_Resolves_Group_Subject_Over_Numeric_Id()
    {
        var groupRegistry = new GroupRegistry();
        groupRegistry.Upsert(new GroupMetadataRecord(
            "120363000000000101@g.us",
            "Sample Discussion Group",
            "owner@lid",
            1700000101,
            "Description"
        ));

        string title = DisplayNameResolver.ResolveTitle(
            "120363000000000101@g.us",
            isGroup: true,
            groupRegistry: groupRegistry
        );

        Assert.AreEqual("Sample Discussion Group", title, "Group subject must resolve instead of raw ID 120363000000000101");
    }

    [TestMethod]
    public void DisplayNameResolver_Resolves_AddressBook_Name_Over_Pushname()
    {
        var contactRegistry = new ContactRegistry();
        contactRegistry.Upsert(
            "100000000000103@lid",
            name: "Alice Example",
            pushname: "Alice",
            phoneNumber: "15550100103@s.whatsapp.net",
            isAddressBook: true
        );

        string title = DisplayNameResolver.ResolveTitle(
            "100000000000103@lid",
            isGroup: false,
            contactRegistry: contactRegistry
        );

        Assert.AreEqual("Alice Example", title, "Address book name must take priority over pushname");
    }

    [TestMethod]
    public void DisplayNameResolver_Resolves_Pushname_When_No_AddressBook_Name()
    {
        var contactRegistry = new ContactRegistry();
        contactRegistry.Upsert(
            "100000000000104@lid",
            name: null,
            pushname: "Charlie Test",
            phoneNumber: "15550100104@s.whatsapp.net"
        );

        string title = DisplayNameResolver.ResolveTitle(
            "100000000000104@lid",
            isGroup: false,
            contactRegistry: contactRegistry
        );

        Assert.AreEqual("Charlie Test", title, "Pushname must be used when address book name is absent");
    }

    [TestMethod]
    public void DisplayNameResolver_Resolves_Lid_To_Formatted_PhoneNumber_When_No_Name()
    {
        var lidPnCache = new LidPnCache();
        lidPnCache.Learn("919000000001@s.whatsapp.net", "100000000000105@lid");

        string title = DisplayNameResolver.ResolveTitle(
            "100000000000105@lid",
            isGroup: false,
            lidPnCache: lidPnCache
        );

        Assert.AreEqual("+91 90000 00001", title, "LID without name must resolve to formatted international phone number");
    }

    [TestMethod]
    public void DisplayNameResolver_Formats_E164_Numbers_Properly()
    {
        Assert.AreEqual("+91 98765 43210", DisplayNameResolver.FormatPhoneNumber("919876543210@s.whatsapp.net"));
        Assert.AreEqual("+1 (415) 555-2671", DisplayNameResolver.FormatPhoneNumber("14155552671@c.us"));
        Assert.AreEqual("120363000000000101", DisplayNameResolver.FormatPhoneNumber("120363000000000101@g.us"));
    }

    [TestMethod]
    public void ContactRegistry_Normalizes_Device_And_Legacy_Jids_And_Handles_Null_TryGet()
    {
        var registry = new ContactRegistry();
        Assert.IsFalse(registry.TryGet(null!, out var nullContact));
        Assert.IsNull(nullContact);
        Assert.IsFalse(registry.TryGet("   ", out var emptyContact));
        Assert.IsNull(emptyContact);

        registry.Upsert("15550100199:0@c.us", name: "  ", pushname: "AlicePush", isAddressBook: false, firstName: "Alice");
        Assert.IsTrue(registry.TryGet("15550100199:99@hosted", out var hostedContact));
        Assert.IsNotNull(hostedContact);
        Assert.AreEqual("15550100199@s.whatsapp.net", hostedContact.Jid);
        Assert.IsNull(hostedContact.Name);
        Assert.AreEqual("AlicePush", hostedContact.Pushname);
        Assert.AreEqual("Alice", hostedContact.FirstName);

        registry.Upsert("15550100199@s.whatsapp.net", name: "Alice Full", isAddressBook: true);
        Assert.IsTrue(registry.TryGet("15550100199@s.whatsapp.net", out var merged));
        Assert.IsNotNull(merged);
        Assert.AreEqual("Alice Full", merged.Name);
        Assert.AreEqual("AlicePush", merged.Pushname);
        Assert.AreEqual("Alice", merged.FirstName);
        Assert.IsTrue(merged.IsAddressBookContact);

        registry.Upsert("100000000000199:99@hosted.lid", pushname: "LidUser");
        Assert.IsTrue(registry.TryGet("100000000000199:2@lid", out var lidContact));
        Assert.IsNotNull(lidContact);
        Assert.AreEqual("100000000000199@lid", lidContact.Jid);
    }

    [TestMethod]
    public void DisplayNameResolver_Handles_DeviceJids_HostedDomains_ContactPhoneFallback_And_NullFormat()
    {
        Assert.AreEqual(string.Empty, DisplayNameResolver.FormatPhoneNumber(null));
        Assert.AreEqual(string.Empty, DisplayNameResolver.FormatPhoneNumber("   "));
        Assert.AreEqual("+91 98765 43210", DisplayNameResolver.FormatPhoneNumber(" 919876543210:12@s.whatsapp.net "));
        Assert.AreEqual("120363000000000101", DisplayNameResolver.FormatPhoneNumber("120363000000000101@newsletter"));
        Assert.AreEqual("1234567890", DisplayNameResolver.FormatPhoneNumber("1234567890@broadcast"));
        Assert.AreEqual("100000000000105", DisplayNameResolver.FormatPhoneNumber("100000000000105:0@hosted.lid"));

        Assert.AreEqual("+91 98765 43210", DisplayNameResolver.ResolveTitle("919876543210:12@hosted", isGroup: false));

        var lidPnCache = new LidPnCache();
        lidPnCache.Learn("919000000002@s.whatsapp.net", "100000000000106@lid");
        Assert.AreEqual("+91 90000 00002", DisplayNameResolver.ResolveTitle("100000000000106:3@hosted.lid", isGroup: false, lidPnCache: lidPnCache));

        var contactRegistry = new ContactRegistry();
        contactRegistry.Upsert("100000000000107@lid", phoneNumber: "14155552671@s.whatsapp.net");
        Assert.AreEqual("+1 (415) 555-2671", DisplayNameResolver.ResolveTitle("100000000000107@lid", isGroup: false, contactRegistry: contactRegistry));
    }
}
