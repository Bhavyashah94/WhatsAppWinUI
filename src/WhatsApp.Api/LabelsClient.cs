using Whatsapp;
using WhatsApp.Protocol.AppState;
using WhatsApp.Protocol.Binary;

namespace WhatsApp.Api;

/// <summary>
/// Business Labels (<c>label_edit</c>, <c>label_jid</c>, <c>label_message</c>, <c>label_reordering</c>,
/// <c>label_sublist</c>) via AppState (<c>regular</c> collection).
/// </summary>
public sealed class LabelsClient
{
    private readonly SyncdCoordinator _syncd;
    private readonly TimeProvider _timeProvider;

    public LabelsClient(SyncdCoordinator syncd, TimeProvider? timeProvider = null)
    {
        _syncd = syncd ?? throw new ArgumentNullException(nameof(syncd));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public Task CreateOrUpdateLabelAsync(string labelId, string name, int color, CancellationToken ct = default) =>
        CreateOrUpdateLabelAsync(labelId, name, color, predefinedId: null, orderIndex: null, isActive: null, type: null, isImmutable: null, ct);

    public Task CreateOrUpdateLabelAsync(
        string labelId,
        string name,
        int color,
        int? predefinedId,
        int? orderIndex = null,
        bool? isActive = null,
        SyncActionValue.Types.LabelEditAction.Types.ListType? type = null,
        bool? isImmutable = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(labelId);
        ArgumentException.ThrowIfNullOrEmpty(name);

        var action = new SyncActionValue.Types.LabelEditAction
        {
            Name = name,
            Color = color,
            Deleted = false
        };
        if (predefinedId is { } pid)
        {
            action.PredefinedId = pid;
        }
        if (orderIndex is { } oid)
        {
            action.OrderIndex = oid;
        }
        if (isActive is { } active)
        {
            action.IsActive = active;
        }
        if (type is { } listType)
        {
            action.Type = listType;
        }
        if (isImmutable is { } immutable)
        {
            action.IsImmutable = immutable;
        }

        var value = new SyncActionValue
        {
            Timestamp = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds(),
            LabelEditAction = action
        };
        return _syncd.SendMutationAsync(
            AppStateSchemas.LabelEdit.Collection,
            SyncdMutation.Types.SyncdOperation.Set,
            AppStateSchemas.LabelEdit.BuildIndex(labelId),
            value,
            AppStateSchemas.LabelEdit.Version,
            ct);
    }

    public Task DeleteLabelAsync(string labelId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(labelId);
        var value = new SyncActionValue
        {
            Timestamp = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds(),
            LabelEditAction = new SyncActionValue.Types.LabelEditAction
            {
                Deleted = true
            }
        };
        return _syncd.SendMutationAsync(
            AppStateSchemas.LabelEdit.Collection,
            SyncdMutation.Types.SyncdOperation.Set,
            AppStateSchemas.LabelEdit.BuildIndex(labelId),
            value,
            AppStateSchemas.LabelEdit.Version,
            ct);
    }

    public Task AddChatLabelAsync(string labelId, Jid chatJid, CancellationToken ct = default) =>
        SetChatLabelAsync(labelId, chatJid, labeled: true, ct);

    public Task RemoveChatLabelAsync(string labelId, Jid chatJid, CancellationToken ct = default) =>
        SetChatLabelAsync(labelId, chatJid, labeled: false, ct);

    public Task AddMessageLabelAsync(string labelId, Jid chatJid, string messageId, CancellationToken ct = default) =>
        SetMessageLabelAsync(labelId, chatJid, messageId, fromMe: false, participant: null, labeled: true, ct);

    public Task AddMessageLabelAsync(
        string labelId,
        Jid chatJid,
        string messageId,
        bool fromMe,
        Jid? participant = null,
        CancellationToken ct = default) =>
        SetMessageLabelAsync(labelId, chatJid, messageId, fromMe, participant, labeled: true, ct);

    public Task RemoveMessageLabelAsync(string labelId, Jid chatJid, string messageId, CancellationToken ct = default) =>
        SetMessageLabelAsync(labelId, chatJid, messageId, fromMe: false, participant: null, labeled: false, ct);

    public Task RemoveMessageLabelAsync(
        string labelId,
        Jid chatJid,
        string messageId,
        bool fromMe,
        Jid? participant = null,
        CancellationToken ct = default) =>
        SetMessageLabelAsync(labelId, chatJid, messageId, fromMe, participant, labeled: false, ct);

    public Task ReorderLabelsAsync(IReadOnlyList<int> sortedLabelIds, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sortedLabelIds);
        if (sortedLabelIds.Count == 0)
        {
            throw new ArgumentException("Sorted label IDs cannot be empty.", nameof(sortedLabelIds));
        }

        var act = new SyncActionValue.Types.LabelReorderingAction();
        act.SortedLabelIds.AddRange(sortedLabelIds);
        var value = new SyncActionValue
        {
            Timestamp = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds(),
            LabelReorderingAction = act
        };
        return _syncd.SendMutationAsync(
            AppStateSchemas.LabelReordering.Collection,
            SyncdMutation.Types.SyncdOperation.Set,
            AppStateSchemas.LabelReordering.BuildIndex(),
            value,
            AppStateSchemas.LabelReordering.Version,
            ct);
    }

    public Task SetLabelSublistAsync(int predefinedId, Jid chatJid, int subListId, CancellationToken ct = default)
    {
        var value = new SyncActionValue
        {
            Timestamp = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds(),
            LabelSublistAction = new SyncActionValue.Types.LabelSublistAction { SubListId = subListId }
        };
        return _syncd.SendMutationAsync(
            AppStateSchemas.LabelSublist.Collection,
            SyncdMutation.Types.SyncdOperation.Set,
            AppStateSchemas.LabelSublist.BuildIndex(predefinedId.ToString(System.Globalization.CultureInfo.InvariantCulture), chatJid.ToNonAdString()),
            value,
            AppStateSchemas.LabelSublist.Version,
            ct);
    }

    public Task RemoveLabelSublistAsync(int predefinedId, Jid chatJid, CancellationToken ct = default)
    {
        var value = new SyncActionValue
        {
            Timestamp = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds()
        };
        return _syncd.SendMutationAsync(
            AppStateSchemas.LabelSublist.Collection,
            SyncdMutation.Types.SyncdOperation.Remove,
            AppStateSchemas.LabelSublist.BuildIndex(predefinedId.ToString(System.Globalization.CultureInfo.InvariantCulture), chatJid.ToNonAdString()),
            value,
            AppStateSchemas.LabelSublist.Version,
            ct);
    }

    private Task SetChatLabelAsync(string labelId, Jid chatJid, bool labeled, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(labelId);
        var value = new SyncActionValue
        {
            Timestamp = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds(),
            LabelAssociationAction = new SyncActionValue.Types.LabelAssociationAction { Labeled = labeled }
        };
        return _syncd.SendMutationAsync(
            AppStateSchemas.LabelJid.Collection,
            SyncdMutation.Types.SyncdOperation.Set,
            AppStateSchemas.LabelJid.BuildIndex(labelId, chatJid.ToNonAdString()),
            value,
            AppStateSchemas.LabelJid.Version,
            ct);
    }

    private Task SetMessageLabelAsync(
        string labelId,
        Jid chatJid,
        string messageId,
        bool fromMe,
        Jid? participant,
        bool labeled,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(labelId);
        ArgumentException.ThrowIfNullOrEmpty(messageId);
        var value = new SyncActionValue
        {
            Timestamp = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds(),
            LabelAssociationAction = new SyncActionValue.Types.LabelAssociationAction { Labeled = labeled }
        };
        return _syncd.SendMutationAsync(
            AppStateSchemas.LabelMessage.Collection,
            SyncdMutation.Types.SyncdOperation.Set,
            AppStateSchemas.LabelMessage.BuildIndex(
                labelId,
                chatJid.ToNonAdString(),
                messageId,
                fromMe ? "1" : "0",
                participant?.ToNonAdString() ?? "0"),
            value,
            AppStateSchemas.LabelMessage.Version,
            ct);
    }
}
