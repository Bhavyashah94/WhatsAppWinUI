using System.Collections.Concurrent;
using WhatsApp.Protocol.Binary;

namespace WhatsApp.Protocol.HistorySync;

public sealed record GroupMetadataRecord(
    string Id,
    string Subject,
    string? Owner,
    ulong Creation,
    string? Description,
    bool Restrict = false,
    bool Announce = false,
    int ParticipantsCount = 0,
    string? ParentGroupJid = null,
    bool IsParentGroup = false
);

public interface IGroupRegistry
{
    void Upsert(GroupMetadataRecord group);
    bool TryGet(string groupId, out GroupMetadataRecord? group);
    IReadOnlyCollection<GroupMetadataRecord> GetAll();
    int Count { get; }
    void Clear();
}

public sealed class GroupRegistry : IGroupRegistry
{
    private readonly ConcurrentDictionary<string, GroupMetadataRecord> _groups = new(StringComparer.OrdinalIgnoreCase);

    public int Count => _groups.Count;

    public void Upsert(GroupMetadataRecord group)
    {
        if (string.IsNullOrWhiteSpace(group.Id)) return;
        string normalizedId = NormalizeGroupId(group.Id);
        _groups[normalizedId] = group with { Id = normalizedId };
    }

    public bool TryGet(string groupId, out GroupMetadataRecord? group)
    {
        string normalizedId = NormalizeGroupId(groupId);
        return _groups.TryGetValue(normalizedId, out group);
    }

    public IReadOnlyCollection<GroupMetadataRecord> GetAll() => _groups.Values.ToList();

    public void Clear() => _groups.Clear();

    public static string NormalizeGroupId(string raw)
    {
        return raw.EndsWith("@g.us", StringComparison.OrdinalIgnoreCase) ? raw.ToLowerInvariant() : $"{raw}@g.us";
    }
}

/// <summary>
/// Handles w:g2 group queries conforming to Rust reference wacore::iq::groups.
/// </summary>
public static class GroupSyncIq
{
    public const string GroupServer = "g.us";
    public const string GroupXmlns = "w:g2";
    public const int MaxParticipatingGroups = 10_000;
    public const int MaxGroupParticipants = 19_999;

    /// <summary>
    /// Builds an IQ request to fetch all participating groups:
    /// &lt;iq id="{id}" to="g.us" type="get" xmlns="w:g2"&gt;&lt;participating&gt;...&lt;/participating&gt;&lt;/iq&gt;
    /// </summary>
    public static Node BuildParticipatingIq(string iqId, bool includeParticipants = false, bool includeDescription = false)
    {
        var attrs = new Dictionary<string, NodeValue>(StringComparer.Ordinal)
        {
            ["id"] = iqId,
            ["to"] = GroupServer,
            ["type"] = "get",
            ["xmlns"] = GroupXmlns
        };

        var participatingChildren = new List<Node>();
        if (includeParticipants)
        {
            participatingChildren.Add(new Node("participants"));
        }
        if (includeDescription)
        {
            participatingChildren.Add(new Node("description"));
        }

        var child = participatingChildren.Count > 0
            ? new Node("participating", null, participatingChildren.ToArray())
            : new Node("participating");
        return new Node("iq", attrs, new Node[] { child });
    }

    /// <summary>
    /// Parses a &lt;groups&gt; response into strongly typed GroupMetadataRecord items.
    /// </summary>
    public static IReadOnlyList<GroupMetadataRecord> ParseParticipatingResponse(Node responseNode)
    {
        ArgumentNullException.ThrowIfNull(responseNode);

        if (responseNode.Tag == "iq")
        {
            string? iqType = responseNode.GetAttr("type");
            if (iqType is not null && !string.Equals(iqType, "result", StringComparison.OrdinalIgnoreCase))
            {
                return Array.Empty<GroupMetadataRecord>();
            }
        }

        var results = new List<GroupMetadataRecord>();

        // Find <groups> or examine children directly
        var groupsContainer = responseNode.Tag == "groups"
            ? responseNode
            : responseNode.GetChild("groups") ?? responseNode;

        foreach (var groupNode in groupsContainer.GetChildren("group").Take(MaxParticipatingGroups))
        {
            string? id = groupNode.GetAttr("id");
            if (string.IsNullOrWhiteSpace(id)) continue;

            string normalizedId = GroupRegistry.NormalizeGroupId(id);
            string subject = groupNode.GetAttr("subject") ?? string.Empty;
            string? owner = groupNode.GetAttr("creator") ?? groupNode.GetAttr("owner");
            
            ulong creation = 0;
            if (ulong.TryParse(groupNode.GetAttr("creation"), out ulong cVal))
            {
                creation = cVal;
            }

            bool restrict = groupNode.GetChild("locked") is not null
                || groupNode.GetAttr("restrict") is "true" or "1";
            bool announce = groupNode.GetChild("announcement") is not null
                || groupNode.GetAttr("announce") is "true" or "1";

            string? description = null;
            var descNode = groupNode.GetChild("description");
            var descBodyNode = descNode?.GetChild("body") ?? descNode;
            if (descBodyNode?.Content is NodeContent.StringContent sc)
            {
                description = sc.Text;
            }
            else if (descBodyNode?.Content is NodeContent.BytesContent bc)
            {
                description = System.Text.Encoding.UTF8.GetString(bc.Bytes);
            }

            int participantsCount = groupNode.GetChildren("participant").Take(MaxGroupParticipants).Count();
            if (participantsCount == 0
                && int.TryParse(groupNode.GetAttr("size"), out int sizeAttr)
                && sizeAttr is >= 0 and <= MaxGroupParticipants)
            {
                participantsCount = sizeAttr;
            }

            results.Add(new GroupMetadataRecord(
                normalizedId,
                subject,
                owner,
                creation,
                description,
                restrict,
                announce,
                participantsCount
            ));
        }

        return results;
    }
}
