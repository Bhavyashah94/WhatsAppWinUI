using System.Collections.Concurrent;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using Microsoft.UI.Dispatching;
using Whatsapp;
using WhatsApp.Api;
using WhatsApp.Protocol.Abstractions;
using WhatsApp.Protocol.Binary;
using WhatsApp.Protocol.Binary.Stanzas;
using WhatsApp.Protocol.Crypto;
using WhatsApp.Protocol.HistorySync;
using WhatsApp.Storage.Sqlite;
using WhatsApp.Transport;

namespace WhatsApp.Desktop.Services;

/// <summary>
/// Owns the standalone GUI <see cref="SqliteBackend"/>, <see cref="ConnectionOrchestrator"/>,
/// and <see cref="DispatcherQueue"/> event delivery for the onboarding flow.
/// </summary>
public sealed class OnboardingSessionController : INotifyPropertyChanged, IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly OnboardingStateMachine _machine = new();
    private readonly ConcurrentDictionary<string, string?> _profilePicPaths = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _profilePicInFlight = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _pendingProfilePicJids = new();
    private readonly SemaphoreSlim _profilePicFetchGate = new(3, 3);
    private readonly ConcurrentDictionary<string, byte> _bizNameAttempted = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _blockedJids = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _pendingBizNameJids = new();
    private int _bizNameFlushScheduled;
    private volatile IReadOnlyDictionary<string, string>? _lidToPnCache;
    private volatile string? _ownPnJid;
    private volatile string? _ownLidJid;
    private DispatcherQueue? _dispatcher;
    private SqliteBackend? _backend;
    private WhatsAppHttpClient? _httpClient;
    private ConnectionOrchestrator? _orchestrator;
    private CancellationTokenSource? _pumpCts;
    private Task? _pumpTask;
    private CancellationTokenSource? _phoneRequestCts;
    private long _phoneRequestVersion;
    private string? _lastSubmittedPhoneDigits;
    private int _signingOut;
    private int _disposed;
    private OnboardingSnapshot _snapshot;
    private HistorySyncProgressState _historyProgressState = new(false, false, 0, 0, 0);
    private long _lastBootstrapActivityUtcMs;
    private volatile bool _isOfflineCatchupActive;
    private long _lastOfflineChatsUpdatedUtcMs;
    private int _activeInitialBootstrapDownloads;
    private int _bootstrapWatchdogActive;
    private static readonly object SyncDiagLock = new();
    private readonly ConcurrentDictionary<string, byte> _groupPicMetadataChecked = new(StringComparer.Ordinal);
    private CancellationTokenSource? _bgPauseWatchdogCts;
    private CancellationTokenSource? _bgExpiryWatchdogCts;

    public event PropertyChangedEventHandler? PropertyChanged;
    public event EventHandler? ChatsUpdated;
    public event EventHandler<string>? ProfilePictureUpdated;
    public event EventHandler<ChatStateEvent>? ChatStateUpdated;
    public event EventHandler<MessageReceivedEvent>? MessageReceived;
    public event EventHandler<ReceiptReceivedEvent>? ReceiptUpdated;
    public event EventHandler<MessageAddOnEvent>? MessageAddOnUpdated;
    public event EventHandler<PresenceUpdateEvent>? PresenceUpdated;

    public string? TryGetCachedProfilePicturePath(string chatJid)
    {
        if (string.IsNullOrEmpty(chatJid))
        {
            return null;
        }

        if (_profilePicPaths.TryGetValue(chatJid, out string? existing))
        {
            if (existing is null || File.Exists(existing))
            {
                return existing;
            }
            _profilePicPaths.TryRemove(chatJid, out _);
        }

        string candidate = DesktopStoragePaths.GetProfilePictureCachePath(chatJid);
        if (File.Exists(candidate))
        {
            _profilePicPaths[chatJid] = candidate;
            return candidate;
        }

        return null;
    }

    public void RequestProfilePicture(string chatJid)
    {
        if (string.IsNullOrWhiteSpace(chatJid) || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (_profilePicPaths.ContainsKey(chatJid) || TryGetCachedProfilePicturePath(chatJid) is not null)
        {
            return;
        }

        if (_orchestrator?.ActiveProfilePictures is null)
        {
            if (_pendingProfilePicJids.Count < 500)
            {
                _pendingProfilePicJids.Enqueue(chatJid);
            }
            return;
        }

        if (!_profilePicInFlight.TryAdd(chatJid, 0))
        {
            return;
        }

        _ = Task.Run(() => FetchAndCacheProfilePictureAsync(chatJid));
    }

    private async Task FetchAndCacheProfilePictureAsync(string chatJid)
    {
        try
        {
            await _profilePicFetchGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _signingOut) != 0)
                {
                    return;
                }

                ProfilePictureClient? picClient = _orchestrator?.ActiveProfilePictures;
                if (picClient is null || !Jid.TryParse(chatJid, out Jid parsedJid))
                {
                    return;
                }

                ProfilePictureLookupResult lookup;
                if (parsedJid.Server == Server.Group)
                {
                    GroupMetadataRecord? groupMeta = _backend is not null
                        ? await _backend.History.GetGroupAsync(parsedJid.ToNonAdString(), CancellationToken.None).ConfigureAwait(false)
                        : null;
                    Jid? parentGroupJid = groupMeta?.ParentGroupJid is { Length: > 0 } parentStr && Jid.TryParse(parentStr, out Jid pj)
                        ? pj
                        : null;
                    bool isCommunityGroup = parentGroupJid is not null || (groupMeta?.IsParentGroup ?? false);

                    lookup = await picClient
                        .GetProfilePictureAsync(
                            parsedJid,
                            ProfilePictureType.Preview,
                            isCommunity: isCommunityGroup,
                            parentGroupJid: parentGroupJid,
                            ct: CancellationToken.None)
                        .ConfigureAwait(false);

                    if (lookup.Status == ProfilePictureLookupStatus.NotFound
                        && !isCommunityGroup
                        && _orchestrator?.ActiveGroups is { } groupClient
                        && _groupPicMetadataChecked.TryAdd(chatJid, 0))
                    {
                        try
                        {
                            GroupMetadata? liveMeta = await groupClient
                                .QueryMetadataAsync(parsedJid, bypassCache: false, ct: CancellationToken.None)
                                .ConfigureAwait(false);
                            if (liveMeta is not null && (liveMeta.ParentGroupJid is not null || liveMeta.IsParentGroup))
                            {
                                parentGroupJid = liveMeta.ParentGroupJid;
                                lookup = await picClient
                                    .GetProfilePictureAsync(
                                        parsedJid,
                                        ProfilePictureType.Preview,
                                        isCommunity: true,
                                        parentGroupJid: parentGroupJid,
                                        ct: CancellationToken.None)
                                    .ConfigureAwait(false);
                            }
                        }
                        catch
                        {
                            // Best-effort metadata lookup for pre-migration groups; preserve NotFound on failure.
                        }
                    }

                    // Community announcement groups (LINKED_ANNOUNCEMENT_GROUP) have no own picture and display
                    // their parent community's picture (WAWebGroupChatImage.react -> parentGroupChatId).
                    if (lookup.Status == ProfilePictureLookupStatus.NotFound && parentGroupJid is Jid fallbackParentJid)
                    {
                        lookup = await picClient
                            .GetProfilePictureAsync(
                                fallbackParentJid,
                                ProfilePictureType.Preview,
                                isCommunity: true,
                                ct: CancellationToken.None)
                            .ConfigureAwait(false);
                    }
                }
                else
                {
                    lookup = await picClient
                        .GetProfilePictureAsync(parsedJid, ProfilePictureType.Preview, ct: CancellationToken.None)
                        .ConfigureAwait(false);
                }

                if (lookup.Status == ProfilePictureLookupStatus.NotFound && parsedJid.IsLid())
                {
                    string? pnStr = await ResolveMappedPnAsync(parsedJid.ToNonAdString()).ConfigureAwait(false);
                    if (!string.IsNullOrEmpty(pnStr) && Jid.TryParse(pnStr, out Jid pnJid))
                    {
                        lookup = await picClient
                            .GetProfilePictureAsync(pnJid, ProfilePictureType.Preview, ct: CancellationToken.None)
                            .ConfigureAwait(false);
                    }
                }

                if (lookup.Status is ProfilePictureLookupStatus.NotFound or ProfilePictureLookupStatus.NotAuthorized)
                {
                    _profilePicPaths[chatJid] = null;
                    WriteDiag($"PicMiss jid={chatJid} status={lookup.Status}");
                    return;
                }

                if (lookup.Status == ProfilePictureLookupStatus.Found && lookup.Picture is { } picInfo)
                {
                    byte[]? bytes = await picClient.DownloadProfilePictureBytesAsync(picInfo, CancellationToken.None).ConfigureAwait(false);
                    if (bytes is { Length: > 0 } && Volatile.Read(ref _signingOut) == 0 && Volatile.Read(ref _disposed) == 0)
                    {
                        Directory.CreateDirectory(DesktopStoragePaths.ProfilePicturesDirectory);
                        string targetPath = DesktopStoragePaths.GetProfilePictureCachePath(chatJid);
                        string tmpPath = targetPath + ".tmp";
                        await File.WriteAllBytesAsync(tmpPath, bytes, CancellationToken.None).ConfigureAwait(false);
                        File.Move(tmpPath, targetPath, overwrite: true);
                        _profilePicPaths[chatJid] = targetPath;
                        RaiseProfilePictureUpdated(chatJid);
                    }
                }
            }
            catch (ProfilePictureIqException ex) when (ex.Code is 401 or 404 or 406)
            {
                _profilePicPaths[chatJid] = null;
                WriteDiag($"PicErr jid={chatJid} code={ex.Code}");
            }
            catch (Exception ex)
            {
                WriteDiag($"PicEx jid={chatJid} type={ex.GetType().Name} msg={ex.Message}");
                // Transient network / rate-limit failure; keep eligible for retry on next realization.
            }
            finally
            {
                _profilePicFetchGate.Release();
            }
        }
        finally
        {
            _profilePicInFlight.TryRemove(chatJid, out _);
        }
    }

    private async Task<string?> ResolveMappedPnAsync(string lidJid)
    {
        IReadOnlyDictionary<string, string>? map = _lidToPnCache;
        if (map is null && _backend is not null)
        {
            try
            {
                IReadOnlyList<LidPnMappingRecord> all = await _backend.Protocol.LoadLidPnMappingsAsync().ConfigureAwait(false);
                var dict = new Dictionary<string, string>(all.Count, StringComparer.Ordinal);
                foreach (LidPnMappingRecord rec in all)
                {
                    if (!string.IsNullOrEmpty(rec.LidJid) && !string.IsNullOrEmpty(rec.PnJid))
                    {
                        dict[rec.LidJid] = rec.PnJid;
                    }
                }
                _lidToPnCache = dict;
                map = dict;
            }
            catch
            {
                return null;
            }
        }

        return map is not null && map.TryGetValue(lidJid, out string? pn) ? pn : null;
    }

    private void RaiseProfilePictureUpdated(string chatJid)
    {
        if (_dispatcher is null || _dispatcher.HasThreadAccess)
        {
            ProfilePictureUpdated?.Invoke(this, chatJid);
        }
        else
        {
            _dispatcher.TryEnqueue(() => ProfilePictureUpdated?.Invoke(this, chatJid));
        }
    }

    public void RequestBusinessName(string chatJid)
    {
        if (string.IsNullOrWhiteSpace(chatJid) || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (!_bizNameAttempted.TryAdd(chatJid, 0))
        {
            return;
        }

        _pendingBizNameJids.Enqueue(chatJid);
        ScheduleBusinessNameFlush();
    }

    private void ScheduleBusinessNameFlush()
    {
        if (_orchestrator?.ActiveBusiness is null || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _bizNameFlushScheduled, 1, 0) == 0)
        {
            _ = Task.Run(FlushBusinessNameQueueAsync);
        }
    }

    private async Task FlushBusinessNameQueueAsync()
    {
        try
        {
            while (Volatile.Read(ref _disposed) == 0
                && Volatile.Read(ref _signingOut) == 0
                && !_pendingBizNameJids.IsEmpty)
            {
                await Task.Delay(120).ConfigureAwait(false);

                BusinessClient? business = _orchestrator?.ActiveBusiness;
                IWhatsAppBackend? backend = _backend;
                if (business is null || backend is null || Volatile.Read(ref _disposed) != 0)
                {
                    break;
                }

                var batchJids = new List<string>(20);
                while (batchJids.Count < 20 && _pendingBizNameJids.TryDequeue(out string? jid))
                {
                    batchJids.Add(jid);
                }
                if (batchJids.Count == 0)
                {
                    break;
                }

                var queryToOriginal = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var queryJids = new List<Jid>(batchJids.Count * 2);
                foreach (string orig in batchJids)
                {
                    if (!Jid.TryParse(orig, out Jid parsed))
                    {
                        continue;
                    }

                    Jid bare = parsed.ToNonAd();
                    queryToOriginal.TryAdd(bare.ToString(), orig);
                    queryJids.Add(bare);

                    if (bare.IsLid())
                    {
                        string? pnStr = await ResolveMappedPnAsync(bare.ToString()).ConfigureAwait(false);
                        if (!string.IsNullOrEmpty(pnStr) && Jid.TryParse(pnStr, out Jid pnJid))
                        {
                            Jid barePn = pnJid.ToNonAd();
                            queryToOriginal.TryAdd(barePn.ToString(), orig);
                            queryJids.Add(barePn);
                        }
                    }
                }

                if (queryJids.Count == 0)
                {
                    continue;
                }

                IReadOnlyDictionary<string, UsyncUserResult> results;
                try
                {
                    results = await business.GetVerifiedNamesAsync(queryJids, UsyncContext.Background, CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch
                {
                    continue;
                }

                var contactsToSave = new List<InlineContactRecord>();
                foreach (UsyncUserResult user in results.Values)
                {
                    string? bizName = !string.IsNullOrWhiteSpace(user.VerifiedName?.Name)
                        ? user.VerifiedName!.Name!.Trim()
                        : (!string.IsNullOrWhiteSpace(user.ContactUsername) ? user.ContactUsername.Trim() : null);

                    if (string.IsNullOrWhiteSpace(bizName))
                    {
                        continue;
                    }

                    string? userBare = user.Jid?.ToNonAdString();
                    string? origChat = userBare is not null && queryToOriginal.TryGetValue(userBare, out string? foundOrig)
                        ? foundOrig
                        : userBare;

                    string? pn = user.PnJid?.ToNonAdString()
                        ?? (user.Jid is { } uj && uj.IsPn() ? uj.ToNonAdString() : null)
                        ?? (origChat is not null && origChat.EndsWith("@s.whatsapp.net", StringComparison.OrdinalIgnoreCase) ? origChat : null);
                    string? lid = user.Lid?.ToNonAdString()
                        ?? (user.Jid is { } ul && ul.IsLid() ? ul.ToNonAdString() : null)
                        ?? (origChat is not null && origChat.EndsWith("@lid", StringComparison.OrdinalIgnoreCase) ? origChat : null);

                    if (!string.IsNullOrEmpty(pn) || !string.IsNullOrEmpty(lid))
                    {
                        contactsToSave.Add(new InlineContactRecord(
                            PnJid: pn,
                            LidJid: lid,
                            FullName: null,
                            FirstName: null,
                            Username: bizName));
                    }
                }

                if (contactsToSave.Count > 0 && Volatile.Read(ref _signingOut) == 0 && Volatile.Read(ref _disposed) == 0)
                {
                    await backend.History.UpsertBatchAsync(new HistorySyncBatch(
                        global::Whatsapp.HistorySync.Types.HistorySyncType.Recent,
                        ChunkOrder: null,
                        Progress: null,
                        LidMappings: [],
                        Pushnames: [],
                        InlineContacts: contactsToSave,
                        Conversations: []), CancellationToken.None).ConfigureAwait(false);
                    RaiseChatsUpdated();
                }
            }
        }
        catch
        {
        }
        finally
        {
            Interlocked.Exchange(ref _bizNameFlushScheduled, 0);
            if (!_pendingBizNameJids.IsEmpty
                && _orchestrator?.ActiveBusiness is not null
                && Volatile.Read(ref _disposed) == 0
                && Volatile.Read(ref _signingOut) == 0)
            {
                ScheduleBusinessNameFlush();
            }
        }
    }

    private void ClearProfilePictureCache()
    {
        _profilePicPaths.Clear();
        _profilePicInFlight.Clear();
        while (_pendingProfilePicJids.TryDequeue(out _)) { }
        _bizNameAttempted.Clear();
        while (_pendingBizNameJids.TryDequeue(out _)) { }
        _lidToPnCache = null;
        _ownPnJid = null;
        _ownLidJid = null;
        try
        {
            if (Directory.Exists(DesktopStoragePaths.ProfilePicturesDirectory))
            {
                Directory.Delete(DesktopStoragePaths.ProfilePicturesDirectory, recursive: true);
            }
        }
        catch
        {
        }
    }

    public Task<IReadOnlyList<WhatsApp.Protocol.HistorySync.ChatSummary>> GetSidebarChatsAsync(CancellationToken ct = default)
    {
        if (_backend is null || Volatile.Read(ref _disposed) != 0)
        {
            return Task.FromResult<IReadOnlyList<WhatsApp.Protocol.HistorySync.ChatSummary>>([]);
        }

        return Task.Run(async () =>
            await _backend.History.GetChatsAsync(limit: 2000, ct: ct).ConfigureAwait(false), ct);
    }

    public Task<(IReadOnlyList<LabelRecord> Labels, IReadOnlyDictionary<string, IReadOnlySet<string>> ChatJidsByLabelId)> GetSidebarLabelFiltersAsync(CancellationToken ct = default)
    {
        if (_backend is null || Volatile.Read(ref _disposed) != 0)
        {
            return Task.FromResult<(IReadOnlyList<LabelRecord>, IReadOnlyDictionary<string, IReadOnlySet<string>>)>(
                ([], new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)));
        }

        return Task.Run<(IReadOnlyList<LabelRecord>, IReadOnlyDictionary<string, IReadOnlySet<string>>)>(async () =>
        {
            IReadOnlyList<LabelRecord> allLabels = await _backend.History.GetLabelsAsync(includeDeleted: false, ct).ConfigureAwait(false);
            var filteredLabels = new List<LabelRecord>(allLabels.Count);
            var map = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal);
            foreach (LabelRecord label in allLabels)
            {
                if (label.Deleted || !label.IsActive || string.IsNullOrWhiteSpace(label.Name))
                {
                    continue;
                }

                // Only surface canonical filter-pill ListTypes (null/NONE=0, PREDEFINED=4, CUSTOM=5, COMMUNITY=6);
                // skip built-in UNREAD(1)/GROUPS(2)/FAVORITES(3) (deduplicated against fixed pills) and non-pill types.
                if (label.Type is int listType && listType is not (0 or 4 or 5 or 6))
                {
                    continue;
                }

                string trimmedName = label.Name.Trim();
                if (trimmedName.Equals("All", StringComparison.OrdinalIgnoreCase)
                    || trimmedName.Equals("Unread", StringComparison.OrdinalIgnoreCase)
                    || trimmedName.Equals("Favourites", StringComparison.OrdinalIgnoreCase)
                    || trimmedName.Equals("Favorites", StringComparison.OrdinalIgnoreCase)
                    || trimmedName.Equals("Groups", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                IReadOnlyList<string> chatJids = await _backend.History.GetLabelChatJidsAsync(label.LabelId, ct).ConfigureAwait(false);
                filteredLabels.Add(label);
                map[label.LabelId] = new HashSet<string>(chatJids, StringComparer.Ordinal);
            }

            return (filteredLabels, map);
        }, ct);
    }

    public Task<IReadOnlySet<string>> SearchSidebarChatJidsAsync(string query, CancellationToken ct = default)
    {
        if (_backend is null || string.IsNullOrWhiteSpace(query) || Volatile.Read(ref _disposed) != 0)
        {
            return Task.FromResult<IReadOnlySet<string>>(new HashSet<string>(StringComparer.Ordinal));
        }

        return Task.Run<IReadOnlySet<string>>(async () =>
        {
            var matches = new HashSet<string>(StringComparer.Ordinal);
            var contacts = await _backend.History.SearchContactsAsync(query, limit: 50, ct).ConfigureAwait(false);
            foreach (var c in contacts)
            {
                matches.Add(c.Jid);
            }

            var messages = await _backend.History.SearchMessagesAsync(query, limit: 40, ct: ct).ConfigureAwait(false);
            foreach (var m in messages)
            {
                matches.Add(m.RemoteJid);
            }

            return matches;
        }, ct);
    }

    public Task<IReadOnlyList<ContactRecord>> GetSidebarContactsAsync(string query, int limit = 100, CancellationToken ct = default)
    {
        if (_backend is null || Volatile.Read(ref _disposed) != 0)
        {
            return Task.FromResult<IReadOnlyList<ContactRecord>>([]);
        }

        return Task.Run(async () =>
            await _backend.History.SearchContactsAsync(query, limit, ct).ConfigureAwait(false), ct);
    }

    public Task<IReadOnlyList<MessageRecord>> GetStarredMessagesAsync(int limit = 100, CancellationToken ct = default)
    {
        if (_backend is null || Volatile.Read(ref _disposed) != 0)
        {
            return Task.FromResult<IReadOnlyList<MessageRecord>>([]);
        }

        return Task.Run(async () =>
            await _backend.History.GetStarredMessagesAsync(limit, ct).ConfigureAwait(false), ct);
    }

    public Task<IReadOnlyList<MessageRecord>> GetChatMessagesAsync(
        string chatJid,
        ulong? beforeTimestamp = null,
        int limit = 60,
        CancellationToken ct = default)
    {
        if (_backend is null || string.IsNullOrWhiteSpace(chatJid) || Volatile.Read(ref _disposed) != 0)
        {
            return Task.FromResult<IReadOnlyList<MessageRecord>>([]);
        }

        return Task.Run(async () =>
            await _backend.History.GetMessagesAsync(chatJid, beforeTimestamp, limit, ct).ConfigureAwait(false), ct);
    }

    public Task<IReadOnlyList<MessageRecord>> SearchChatMessagesAsync(
        string chatJid,
        string query,
        int limit = 50,
        CancellationToken ct = default)
    {
        if (_backend is null || string.IsNullOrWhiteSpace(chatJid) || string.IsNullOrWhiteSpace(query) || Volatile.Read(ref _disposed) != 0)
        {
            return Task.FromResult<IReadOnlyList<MessageRecord>>([]);
        }

        return Task.Run(async () =>
            await _backend.History.SearchMessagesAsync(query.Trim(), chatJid, limit, ct).ConfigureAwait(false), ct);
    }

    public Task<MessageRecord?> GetMessageByIdAsync(
        string messageId,
        string? chatJid = null,
        CancellationToken ct = default)
    {
        if (_backend is null || string.IsNullOrWhiteSpace(messageId) || Volatile.Read(ref _disposed) != 0)
        {
            return Task.FromResult<MessageRecord?>(null);
        }

        return Task.Run(async () =>
            await _backend.History.GetMessageByIdAsync(messageId, chatJid, ct).ConfigureAwait(false), ct);
    }

    public Task<ContactRecord?> GetContactAsync(string contactJid, CancellationToken ct = default)
    {
        if (_backend is null || string.IsNullOrWhiteSpace(contactJid) || Volatile.Read(ref _disposed) != 0)
        {
            return Task.FromResult<ContactRecord?>(null);
        }

        return Task.Run(async () =>
            await _backend.History.GetContactAsync(contactJid, ct).ConfigureAwait(false), ct);
    }

    public async Task<IReadOnlySet<string>> GetChatJidAliasesAsync(string chatJid, CancellationToken ct = default)
    {
        var aliases = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(chatJid))
        {
            return aliases;
        }

        aliases.Add(chatJid);
        if (Jid.TryParse(chatJid, out Jid parsed))
        {
            aliases.Add(parsed.ToNonAdString());
        }

        if (_lidToPnCache is null && _backend is not null && Volatile.Read(ref _disposed) == 0)
        {
            _ = await ResolveMappedPnAsync(chatJid).ConfigureAwait(false);
        }

        IReadOnlyDictionary<string, string>? lidToPn = _lidToPnCache;
        if (lidToPn is not null)
        {
            if (lidToPn.TryGetValue(chatJid, out string? mappedPn) && !string.IsNullOrEmpty(mappedPn))
            {
                aliases.Add(mappedPn);
            }

            foreach (KeyValuePair<string, string> kv in lidToPn)
            {
                if (string.Equals(kv.Value, chatJid, StringComparison.Ordinal))
                {
                    aliases.Add(kv.Key);
                }
            }
        }

        return aliases;
    }

    public async Task<GroupMetadata?> GetGroupMetadataAsync(
        string groupJid,
        bool refreshFromServer = false,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(groupJid)
            || Volatile.Read(ref _disposed) != 0
            || !Jid.TryParse(groupJid, out Jid parsedGroup)
            || parsedGroup.Server != Server.Group)
        {
            return null;
        }

        GroupClient? groups = _orchestrator?.ActiveGroups;
        if (groups is null)
        {
            return null;
        }

        if (!refreshFromServer && groups.TryGetCached(parsedGroup, out GroupMetadata? cached))
        {
            return cached;
        }

        try
        {
            return await groups.QueryMetadataAsync(parsedGroup, bypassCache: refreshFromServer, ct: ct).ConfigureAwait(false);
        }
        catch
        {
            return groups.TryGetCached(parsedGroup, out GroupMetadata? fallback) ? fallback : null;
        }
    }

    public async Task SubscribeChatPresenceAsync(string chatJid, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(chatJid)
            || Volatile.Read(ref _disposed) != 0
            || !Jid.TryParse(chatJid, out Jid parsed)
            || parsed.Server is Server.Group or Server.Broadcast or Server.Newsletter)
        {
            return;
        }

        PresenceClient? presence = _orchestrator?.ActivePresence;
        if (presence is null)
        {
            return;
        }

        try
        {
            await presence.SubscribeAsync(parsed.ToNonAd(), ct: ct).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    public async Task SendChatStateAsync(string chatJid, ChatActivity activity, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(chatJid)
            || Volatile.Read(ref _disposed) != 0
            || !Jid.TryParse(chatJid, out Jid parsed)
            || parsed.Server is Server.Broadcast or Server.Newsletter)
        {
            return;
        }

        PresenceClient? presence = _orchestrator?.ActivePresence;
        if (presence is null)
        {
            return;
        }

        try
        {
            await presence.SendChatStateAsync(parsed.ToNonAd(), activity, ct: ct).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    public async Task MarkChatOpenedAndReadAsync(
        string chatJid,
        uint previousUnreadCount,
        CancellationToken ct = default)
    {
        if (_backend is null || string.IsNullOrWhiteSpace(chatJid) || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (previousUnreadCount == 0)
        {
            return;
        }

        await MarkChatAsReadAsync(chatJid, read: true, previousUnreadCount, ct).ConfigureAwait(false);

        if (_orchestrator?.ActiveMessageReceiver is not { } receiver
            || !Jid.TryParse(chatJid, out Jid parsedChat)
            || parsedChat.Server is Server.Broadcast or Server.Newsletter)
        {
            return;
        }

        try
        {
            int fetchLimit = (int)Math.Clamp(previousUnreadCount, 1u, 100u);
            IReadOnlyList<MessageRecord> recent = await _backend.History.GetMessagesAsync(chatJid, null, fetchLimit * 2, ct).ConfigureAwait(false);
            var unreadInbound = new List<MessageRecord>(fetchLimit);
            foreach (MessageRecord msg in recent)
            {
                if (!msg.FromMe && !string.IsNullOrWhiteSpace(msg.Id))
                {
                    unreadInbound.Add(msg);
                    if (unreadInbound.Count >= fetchLimit)
                    {
                        break;
                    }
                }
            }

            if (unreadInbound.Count == 0)
            {
                return;
            }

            if (parsedChat.Server == Server.Group)
            {
                // Canonical WAWebSendReadReceiptJob: group read receipts are grouped per sender participant.
                foreach (IGrouping<string?, MessageRecord> group in unreadInbound.GroupBy(m => m.SenderJid, StringComparer.Ordinal))
                {
                    if (string.IsNullOrWhiteSpace(group.Key) || !Jid.TryParse(group.Key, out Jid participantJid))
                    {
                        continue;
                    }

                    var ids = group.Select(m => m.Id).ToList();
                    await receiver.SendReadReceiptAsync(
                        ids[0],
                        parsedChat.ToNonAd(),
                        isSelf: false,
                        played: false,
                        participant: participantJid.ToNonAd(),
                        additionalIds: ids.Count > 1 ? ids.GetRange(1, ids.Count - 1) : null,
                        ct: ct).ConfigureAwait(false);
                }
            }
            else
            {
                var ids = unreadInbound.Select(m => m.Id).ToList();
                await receiver.SendReadReceiptAsync(
                    ids[0],
                    parsedChat.ToNonAd(),
                    isSelf: false,
                    played: false,
                    participant: null,
                    additionalIds: ids.Count > 1 ? ids.GetRange(1, ids.Count - 1) : null,
                    ct: ct).ConfigureAwait(false);
            }
        }
        catch
        {
        }
    }

    public async Task<(bool Success, string? MessageId, string? ErrorMessage)> SendTextMessageAsync(
        string chatJid,
        string text,
        MessageRecord? quotedMessage = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(chatJid) || string.IsNullOrWhiteSpace(text))
        {
            return (false, null, "Message text is empty.");
        }

        MessageSender? sender = _orchestrator?.ActiveMessageSender;
        if (_backend is null || sender is null || Volatile.Read(ref _disposed) != 0)
        {
            return (false, null, "Not connected to WhatsApp.");
        }

        if (!Jid.TryParse(chatJid, out Jid toJid))
        {
            return (false, null, "Invalid chat JID.");
        }

        toJid = toJid.ToNonAd();
        IReadOnlyList<Jid>? groupParticipants = null;
        if (toJid.Server == Server.Group)
        {
            GroupMetadata? meta = await GetGroupMetadataAsync(toJid.ToString(), refreshFromServer: false, ct).ConfigureAwait(false);
            if (meta is not null && meta.Participants.Count > 0)
            {
                groupParticipants = meta.Participants.Select(p => p.Jid).ToArray();
            }
            else
            {
                return (false, null, "Group participant list not available yet.");
            }
        }

        try
        {
            SendMessageResult sendResult;
            if (quotedMessage is not null && !string.IsNullOrWhiteSpace(quotedMessage.Id))
            {
                sendResult = await sender.SendReplyTextAsync(
                    toJid,
                    text,
                    quotedMessage.Id,
                    quotedMessage.FromMe,
                    quotedParticipant: quotedMessage.SenderJid,
                    quotedText: quotedMessage.Text,
                    groupParticipants: groupParticipants,
                    ct: ct).ConfigureAwait(false);
            }
            else
            {
                sendResult = await sender.SendTextAsync(
                    toJid,
                    text,
                    groupParticipants: groupParticipants,
                    ct: ct).ConfigureAwait(false);
            }

            await _backend.History.SaveDraftAsync(chatJid, null, 0, ct).ConfigureAwait(false);
            RaiseChatsUpdated();
            return (true, sendResult.MessageId, null);
        }
        catch (Exception ex)
        {
            return (false, null, ex.Message);
        }
    }

    public async Task SaveDraftAsync(string chatJid, string? draftText, CancellationToken ct = default)
    {
        if (_backend is null || string.IsNullOrWhiteSpace(chatJid) || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        string? normalized = string.IsNullOrWhiteSpace(draftText) ? null : draftText;
        long tsMs = normalized is not null ? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() : 0L;
        await _backend.History.SaveDraftAsync(chatJid, normalized, tsMs, ct).ConfigureAwait(false);
        RaiseChatsUpdated();
    }

    public IReadOnlySet<string> GetOwnJidAliases()
    {
        var set = new HashSet<string>(StringComparer.Ordinal) { "me" };
        if (!string.IsNullOrEmpty(_ownPnJid))
        {
            set.Add(_ownPnJid);
        }
        if (!string.IsNullOrEmpty(_ownLidJid))
        {
            set.Add(_ownLidJid);
        }
        return set;
    }

    private async Task<(Jid? ToJid, IReadOnlyList<Jid>? GroupParticipants, string? ErrorMessage)> ResolveSendTargetAsync(
        string chatJid,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(chatJid) || !Jid.TryParse(chatJid, out Jid parsed))
        {
            return (null, null, "Invalid chat JID.");
        }

        Jid toJid = parsed.ToNonAd();
        if (toJid.Server != Server.Group)
        {
            return (toJid, null, null);
        }

        GroupMetadata? meta = await GetGroupMetadataAsync(toJid.ToString(), refreshFromServer: false, ct).ConfigureAwait(false);
        if (meta is not null && meta.Participants.Count > 0)
        {
            return (toJid, meta.Participants.Select(p => p.Jid).ToArray(), null);
        }

        return (null, null, "Group participant list not available yet.");
    }

    public async Task<(bool Success, string? ErrorMessage)> SendReactionAsync(
        string chatJid,
        MessageRecord target,
        string emoji,
        CancellationToken ct = default)
    {
        MessageSender? sender = _orchestrator?.ActiveMessageSender;
        if (_backend is null || sender is null || Volatile.Read(ref _disposed) != 0)
        {
            return (false, "Not connected to WhatsApp.");
        }

        (Jid? toJid, IReadOnlyList<Jid>? groupParticipants, string? targetError) = await ResolveSendTargetAsync(chatJid, ct).ConfigureAwait(false);
        if (toJid is null)
        {
            return (false, targetError);
        }

        try
        {
            // Clear any legacy "me" or alternate PN/LID self-reaction key before sending so
            // changing or removing a HistorySync reaction never leaves duplicate self-reactions.
            long nowSec = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            foreach (string alias in GetOwnJidAliases())
            {
                await _backend.History.UpsertMessageReactionAsync(chatJid, target.Id, alias, string.Empty, fromMe: true, nowSec, ct).ConfigureAwait(false);
            }

            await sender.SendReactionAsync(
                toJid.Value,
                target.Id,
                target.FromMe,
                emoji,
                targetParticipant: target.SenderJid,
                groupParticipants: groupParticipants,
                ct: ct).ConfigureAwait(false);

            RaiseChatsUpdated();
            return (true, null);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public async Task<(bool Success, string? ErrorMessage)> EditTextMessageAsync(
        string chatJid,
        MessageRecord target,
        string newText,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(newText))
        {
            return (false, "Message text is empty.");
        }

        long ageSec = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - unchecked((long)target.Timestamp);
        if (!target.FromMe || target.IsRevoked || ageSec > 900)
        {
            return (false, "This message can no longer be edited.");
        }

        MessageSender? sender = _orchestrator?.ActiveMessageSender;
        if (_backend is null || sender is null || Volatile.Read(ref _disposed) != 0)
        {
            return (false, "Not connected to WhatsApp.");
        }

        (Jid? toJid, IReadOnlyList<Jid>? groupParticipants, string? targetError) = await ResolveSendTargetAsync(chatJid, ct).ConfigureAwait(false);
        if (toJid is null)
        {
            return (false, targetError);
        }

        try
        {
            await sender.SendTextEditAsync(
                toJid.Value,
                target.Id,
                target.FromMe,
                newText,
                originalParticipant: target.SenderJid,
                groupParticipants: groupParticipants,
                ct: ct).ConfigureAwait(false);
            RaiseChatsUpdated();
            return (true, null);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public async Task<(bool Success, string? ErrorMessage)> RevokeMessageAsync(
        string chatJid,
        MessageRecord target,
        CancellationToken ct = default)
    {
        MessageSender? sender = _orchestrator?.ActiveMessageSender;
        if (_backend is null || sender is null || Volatile.Read(ref _disposed) != 0)
        {
            return (false, "Not connected to WhatsApp.");
        }

        (Jid? toJid, IReadOnlyList<Jid>? groupParticipants, string? targetError) = await ResolveSendTargetAsync(chatJid, ct).ConfigureAwait(false);
        if (toJid is null)
        {
            return (false, targetError);
        }

        try
        {
            await sender.SendRevokeAsync(
                toJid.Value,
                target.Id,
                target.FromMe,
                targetParticipant: target.SenderJid,
                isAdminRevoke: !target.FromMe,
                groupParticipants: groupParticipants,
                ct: ct).ConfigureAwait(false);
            await _backend.History.MarkMessageRevokedAsync(chatJid, target.Id, ct).ConfigureAwait(false);
            RaiseChatsUpdated();
            return (true, null);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public async Task<(bool Success, string? ErrorMessage)> DeleteMessageForMeAsync(
        string chatJid,
        MessageRecord target,
        CancellationToken ct = default)
    {
        if (_backend is null || string.IsNullOrWhiteSpace(chatJid) || Volatile.Read(ref _disposed) != 0)
        {
            return (false, "Not connected to WhatsApp.");
        }

        try
        {
            await _backend.History.DeleteMessageAsync(chatJid, target.Id, ct).ConfigureAwait(false);
            if (_orchestrator?.ActiveChatActions is { } actions && Jid.TryParse(chatJid, out Jid parsed))
            {
                Jid? participant = parsed.Server == Server.Group && !string.IsNullOrWhiteSpace(target.SenderJid) && Jid.TryParse(target.SenderJid, out Jid pj)
                    ? pj.ToNonAd()
                    : null;
                await actions.DeleteMessageForMeAsync(
                    parsed.ToNonAd(),
                    new ChatMessageRef(target.Id, target.FromMe, participant, unchecked((long)target.Timestamp)),
                    ct: ct).ConfigureAwait(false);
            }

            RaiseChatsUpdated();
            return (true, null);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public async Task<(bool Success, string? ErrorMessage)> SetMessageStarredAsync(
        string chatJid,
        MessageRecord target,
        bool starred,
        CancellationToken ct = default)
    {
        if (_backend is null || string.IsNullOrWhiteSpace(chatJid) || Volatile.Read(ref _disposed) != 0)
        {
            return (false, "Not connected to WhatsApp.");
        }

        try
        {
            await _backend.History.SetMessageStarredAsync(chatJid, target.Id, starred, ct).ConfigureAwait(false);
            if (_orchestrator?.ActiveChatActions is { } actions && Jid.TryParse(chatJid, out Jid parsed))
            {
                Jid? participant = parsed.Server == Server.Group && !string.IsNullOrWhiteSpace(target.SenderJid) && Jid.TryParse(target.SenderJid, out Jid pj)
                    ? pj.ToNonAd()
                    : null;
                await actions.StarMessageAsync(
                    parsed.ToNonAd(),
                    new ChatMessageRef(target.Id, target.FromMe, participant, unchecked((long)target.Timestamp)),
                    starred,
                    ct: ct).ConfigureAwait(false);
            }

            RaiseChatsUpdated();
            return (true, null);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public async Task<(bool Success, string? GroupJid, string? ErrorMessage)> CreateGroupAsync(
        string subject,
        IReadOnlyList<string> participantJids,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(subject))
        {
            return (false, null, "Group subject is required.");
        }

        GroupClient? groups = _orchestrator?.ActiveGroups;
        if (_backend is null || groups is null || Volatile.Read(ref _disposed) != 0)
        {
            return (false, null, "Not connected to WhatsApp.");
        }

        var parsedParticipants = new List<GroupParticipantOptions>(participantJids.Count);
        foreach (string raw in participantJids)
        {
            if (Jid.TryParse(raw, out Jid pj))
            {
                parsedParticipants.Add(new GroupParticipantOptions(pj));
            }
        }

        try
        {
            GroupMetadata created = await groups.CreateGroupAsync(
                new GroupCreateOptions(subject.Trim(), parsedParticipants),
                ct).ConfigureAwait(false);
            string groupJid = created.Id.ToNonAdString();
            await _backend.History.UpdateChatStateAsync(groupJid, archived: false, ct: ct).ConfigureAwait(false);
            RaiseChatsUpdated();
            return (true, groupJid, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, null, ex.Message);
        }
    }

    public async Task<(bool Success, int ClearedCount, string? ErrorMessage)> MarkAllChatsAsReadAsync(
        IReadOnlyList<string> chatJids,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(chatJids);
        if (_backend is null || Volatile.Read(ref _disposed) != 0)
        {
            return (false, 0, "Session is not initialized.");
        }

        int cleared = 0;
        string? lastError = null;
        foreach (string chatJid in chatJids)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(chatJid))
            {
                continue;
            }

            (bool ok, string? err) = await MarkChatAsReadAsync(chatJid, read: true, previousUnreadCount: 1, ct: ct).ConfigureAwait(false);
            if (ok)
            {
                cleared++;
            }
            else if (err is not null)
            {
                lastError = err;
            }
        }

        return (lastError is null, cleared, lastError);
    }

    public async Task<(bool Success, string? ErrorMessage)> SetChatPinnedAsync(
        string chatJid,
        bool pinned,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(chatJid);
        if (_backend is null || Volatile.Read(ref _disposed) != 0)
        {
            return (false, "Session is not initialized.");
        }

        if (pinned)
        {
            IReadOnlyList<WhatsApp.Protocol.HistorySync.ChatSummary> chats = await GetSidebarChatsAsync(ct).ConfigureAwait(false);
            if (!ChatListCoordinator.CanPinChat(chats, chatJid, out _))
            {
                return (false, $"You can only pin up to {ChatListCoordinator.MaxPinnedChats} chats.");
            }
        }

        return await ExecuteChatMutationAsync(
            chatJid,
            applyLocal: (store, token) => store.UpdateChatStateAsync(chatJid, pinned: pinned, ct: token).AsTask(),
            revertLocal: (store, token) => store.UpdateChatStateAsync(chatJid, pinned: !pinned, ct: token).AsTask(),
            pushRemote: (actions, jid, token) => pinned ? actions.PinChatAsync(jid, token) : actions.UnpinChatAsync(jid, token),
            actionNoun: "pin state",
            ct).ConfigureAwait(false);
    }

    public Task<(bool Success, string? ErrorMessage)> SetChatArchivedAsync(
        string chatJid,
        bool archived,
        CancellationToken ct = default) =>
        ExecuteChatMutationAsync(
            chatJid,
            applyLocal: (store, token) => store.UpdateChatStateAsync(chatJid, archived: archived, ct: token).AsTask(),
            revertLocal: (store, token) => store.UpdateChatStateAsync(chatJid, archived: !archived, ct: token).AsTask(),
            pushRemote: (actions, jid, token) => archived ? actions.ArchiveChatAsync(jid, ct: token) : actions.UnarchiveChatAsync(jid, ct: token),
            actionNoun: "archive state",
            ct);

    public Task<(bool Success, string? ErrorMessage)> SetChatMutedAsync(
        string chatJid,
        bool muted,
        TimeSpan? duration = null,
        long? previousMuteEndTimestamp = null,
        CancellationToken ct = default)
    {
        long? targetEnd = !muted
            ? null
            : (duration.HasValue ? DateTimeOffset.UtcNow.Add(duration.Value).ToUnixTimeMilliseconds() : -1L);
        return ExecuteChatMutationAsync(
            chatJid,
            applyLocal: (store, token) => store.UpdateChatStateAsync(
                chatJid,
                muteEndTimestamp: targetEnd,
                clearMute: !muted,
                ct: token).AsTask(),
            revertLocal: (store, token) => store.UpdateChatStateAsync(
                chatJid,
                muteEndTimestamp: previousMuteEndTimestamp is > 0 or -1 ? previousMuteEndTimestamp : null,
                clearMute: previousMuteEndTimestamp is null or 0,
                ct: token).AsTask(),
            pushRemote: (actions, jid, token) =>
            {
                if (!muted) return actions.UnmuteChatAsync(jid, token);
                return targetEnd is > 0
                    ? actions.MuteChatUntilAsync(jid, targetEnd.Value, token)
                    : actions.MuteChatAsync(jid, token);
            },
            actionNoun: "mute state",
            ct);
    }

    public async Task<(bool Success, string? ErrorMessage)> MarkChatAsReadAsync(
        string chatJid,
        bool read,
        uint previousUnreadCount = 0,
        CancellationToken ct = default)
    {
        SyncActionValue.Types.SyncActionMessageRange? messageRange = null;
        if (_backend is not null && Volatile.Read(ref _disposed) == 0)
        {
            IReadOnlyList<MessageRecord> latest = await _backend.History
                .GetMessagesAsync(chatJid, beforeTimestamp: null, limit: 1, ct)
                .ConfigureAwait(false);
            long lastTs = latest.Count > 0
                ? checked((long)latest[0].Timestamp)
                : DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            messageRange = new SyncActionValue.Types.SyncActionMessageRange
            {
                LastMessageTimestamp = lastTs
            };
            if (latest.Count > 0)
            {
                MessageRecord msg = latest[0];
                var key = new MessageKey
                {
                    RemoteJid = chatJid,
                    FromMe = msg.FromMe,
                    Id = msg.Id
                };
                if (!msg.FromMe && Jid.TryParse(chatJid, out Jid parsedChat) && parsedChat.Server == Server.Group && !string.IsNullOrEmpty(msg.SenderJid))
                {
                    key.Participant = msg.SenderJid;
                }
                messageRange.Messages.Add(new SyncActionValue.Types.SyncActionMessage
                {
                    Key = key,
                    Timestamp = checked((long)msg.Timestamp)
                });
            }
        }

        return await ExecuteChatMutationAsync(
            chatJid,
            applyLocal: (store, token) => store.UpdateChatReadStateAsync(chatJid, read, token).AsTask(),
            revertLocal: (store, token) => store.UpdateChatReadStateAsync(chatJid, read: previousUnreadCount == 0, token).AsTask(),
            pushRemote: (actions, jid, token) => actions.MarkChatAsReadAsync(jid, read, messageRange, ct: token),
            actionNoun: "read state",
            ct).ConfigureAwait(false);
    }

    public async Task<(bool Success, string? ErrorMessage)> DeleteChatAsync(
        string chatJid,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(chatJid);
        if (_backend is null || Volatile.Read(ref _disposed) != 0)
        {
            return (false, "Session is not initialized.");
        }

        if (_orchestrator?.ActiveChatActions is { } actions)
        {
            try
            {
                await actions.DeleteChatAsync(Jid.Parse(chatJid), ct: ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return (false, $"Couldn't delete chat: {ex.Message}");
            }
        }

        await _backend.History.DeleteChatAsync(chatJid, ct).ConfigureAwait(false);
        RaiseChatsUpdated();
        return (true, null);
    }

    public async Task<(bool Success, string? ErrorMessage)> SetChatFavoriteAsync(
        string chatJid,
        bool isFavorite,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(chatJid);
        if (_backend is null || Volatile.Read(ref _disposed) != 0)
        {
            return (false, "Session is not initialized.");
        }

        IReadOnlyList<ChatSummary> chats = await GetSidebarChatsAsync(ct).ConfigureAwait(false);
        var previousFavs = chats.Where(c => c.IsFavorite).Select(c => c.ChatJid).Distinct(StringComparer.Ordinal).ToList();
        var nextFavs = new List<string>(previousFavs);
        if (isFavorite)
        {
            if (!nextFavs.Contains(chatJid, StringComparer.Ordinal))
            {
                nextFavs.Add(chatJid);
            }
        }
        else
        {
            nextFavs.RemoveAll(id => string.Equals(id, chatJid, StringComparison.Ordinal));
        }

        return await ExecuteChatMutationAsync(
            chatJid,
            applyLocal: (store, token) => store.SetFavoriteChatsAsync(nextFavs, token).AsTask(),
            revertLocal: (store, token) => store.SetFavoriteChatsAsync(previousFavs, token).AsTask(),
            pushRemote: (actions, _, token) => actions.SetFavoritesAsync(nextFavs.Select(Jid.Parse), token),
            actionNoun: "favourite state",
            ct).ConfigureAwait(false);
    }

    public async Task<(bool Success, string? ErrorMessage)> ClearChatAsync(
        string chatJid,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(chatJid);
        if (_backend is null || Volatile.Read(ref _disposed) != 0)
        {
            return (false, "Session is not initialized.");
        }

        if (_orchestrator?.ActiveChatActions is { } actions)
        {
            try
            {
                await actions.ClearChatAsync(Jid.Parse(chatJid), ct: ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return (false, $"Couldn't clear chat: {ex.Message}");
            }
        }

        await _backend.History.ClearChatMessagesAsync(chatJid, preserveStarred: true, ct).ConfigureAwait(false);
        RaiseChatsUpdated();
        return (true, null);
    }

    public async Task<(bool Success, string? ErrorMessage)> LeaveGroupAsync(
        string chatJid,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(chatJid);
        if (_backend is null || Volatile.Read(ref _disposed) != 0)
        {
            return (false, "Session is not initialized.");
        }

        if (_orchestrator?.ActiveGroups is not { } groups)
        {
            return (false, "Not connected to WhatsApp.");
        }

        try
        {
            await groups.LeaveAsync(Jid.Parse(chatJid), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, $"Couldn't exit group: {ex.Message}");
        }

        RaiseChatsUpdated();
        return (true, null);
    }

    public bool IsContactBlocked(string chatJid) =>
        !string.IsNullOrEmpty(chatJid) && _blockedJids.ContainsKey(chatJid);

    private void UpdateBlockedJidsFromEvent(WhatsAppEvent evt)
    {
        if (evt is BlocklistUpdatedEvent blocklistEvt)
        {
            _blockedJids.Clear();
            foreach (BlocklistEntry entry in blocklistEvt.Entries)
            {
                _blockedJids[entry.Jid.ToNonAdString()] = 0;
            }
        }
        else if (evt is BlocklistEntryUpdatedEvent blockEntryEvt)
        {
            if (blockEntryEvt.Blocked)
            {
                _blockedJids[blockEntryEvt.TargetJid] = 0;
            }
            else
            {
                _blockedJids.TryRemove(blockEntryEvt.TargetJid, out _);
            }
        }
        else if (evt is ChatStateEvent chatStateEvt)
        {
            if (_dispatcher is null || _dispatcher.HasThreadAccess)
            {
                ChatStateUpdated?.Invoke(this, chatStateEvt);
            }
            else
            {
                _dispatcher.TryEnqueue(() => ChatStateUpdated?.Invoke(this, chatStateEvt));
            }
        }
    }

    public async Task<(bool Success, string? ErrorMessage)> SetContactBlockedAsync(
        string chatJid,
        bool blocked,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(chatJid);
        if (_backend is null || Volatile.Read(ref _disposed) != 0)
        {
            return (false, "Session is not initialized.");
        }

        if (_orchestrator?.ActiveBlocking is not { } blocking)
        {
            return (false, "Not connected to WhatsApp.");
        }

        try
        {
            Jid target = Jid.Parse(chatJid);
            if (blocked)
            {
                await blocking.BlockAsync(target, ct).ConfigureAwait(false);
                _blockedJids[chatJid] = 0;
            }
            else
            {
                await blocking.UnblockAsync(target, ct).ConfigureAwait(false);
                _blockedJids.TryRemove(chatJid, out _);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, $"Couldn't {(blocked ? "block" : "unblock")} contact: {ex.Message}");
        }

        RaiseChatsUpdated();
        return (true, null);
    }

    private async Task<(bool Success, string? ErrorMessage)> ExecuteChatMutationAsync(
        string chatJid,
        Func<IMessageHistoryStore, CancellationToken, Task> applyLocal,
        Func<IMessageHistoryStore, CancellationToken, Task> revertLocal,
        Func<ChatActionsClient, Jid, CancellationToken, Task> pushRemote,
        string actionNoun,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(chatJid);
        if (_backend is null || Volatile.Read(ref _disposed) != 0)
        {
            return (false, "Session is not initialized.");
        }

        await applyLocal(_backend.History, ct).ConfigureAwait(false);
        RaiseChatsUpdated();

        if (_orchestrator?.ActiveChatActions is { } actions)
        {
            try
            {
                await pushRemote(actions, Jid.Parse(chatJid), ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await revertLocal(_backend.History, CancellationToken.None).ConfigureAwait(false);
                RaiseChatsUpdated();
                return (false, $"Couldn't update {actionNoun}: {ex.Message}");
            }
        }

        return (true, null);
    }

    public OnboardingSnapshot Snapshot
    {
        get => _snapshot;
        private set
        {
            if (!Equals(_snapshot, value))
            {
                _snapshot = value;
                OnPropertyChanged();
            }
        }
    }

    public OnboardingSessionController()
    {
        _snapshot = _machine.Current;
    }

    public void AttachDispatcher(DispatcherQueue dispatcher)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
    }

    public Task InitializeAsync(CancellationToken ct = default)
    {
        return Task.Run(async () =>
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            bool isRegistered;
            try
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                EnsureDirectory();
                _backend = new SqliteBackend(DesktopStoragePaths.DatabasePath, deviceId: 1);
                await _backend.InitializeAsync(ct).ConfigureAwait(false);

                DeviceCredentials creds = await _backend.Device.LoadOrCreateAsync(ct).ConfigureAwait(false);
                _ownPnJid = creds.Pn?.ToNonAdString();
                _ownLidJid = creds.Lid?.ToNonAdString();
                if (!creds.IsRegistered && string.IsNullOrWhiteSpace(creds.PushName))
                {
                    creds.PushName = "WhatsApp Desktop";
                    await _backend.Device.SaveAsync(creds, ct).ConfigureAwait(false);
                }

                isRegistered = creds.IsRegistered;
                if (!isRegistered)
                {
                    ClearProfilePictureCache();
                }
                if (!string.IsNullOrWhiteSpace(creds.PushName) || creds.Pn is not null)
                {
                    _machine.SetAccountName(!string.IsNullOrWhiteSpace(creds.PushName) ? creds.PushName : $"+{creds.Pn?.User}");
                }
                int chatCount = await _backend.History.GetChatCountAsync(ct).ConfigureAwait(false);
                int msgCount = await _backend.History.GetMessageCountAsync(ct: ct).ConfigureAwait(false);
                HistorySyncProgressState? savedProgress = isRegistered
                    ? await _backend.History.GetHistorySyncProgressStateAsync(ct).ConfigureAwait(false)
                    : null;
                IReadOnlyList<PendingHistorySyncRecord> pendingSyncs = isRegistered
                    ? await _backend.History.GetPendingHistorySyncRecordsAsync(ct).ConfigureAwait(false)
                    : [];

                _historyProgressState = isRegistered
                    ? (savedProgress ?? new HistorySyncProgressState(
                        InitialCompleted: chatCount > 0,
                        RecentCompleted: chatCount > 0 && pendingSyncs.Count == 0,
                        LastChunkOrder: 0,
                        TotalChunks: 0,
                        LatestProgress: chatCount > 0 && pendingSyncs.Count == 0 ? 100 : 0))
                    : new HistorySyncProgressState(false, false, 0, 0, 0);
                Volatile.Write(ref _lastBootstrapActivityUtcMs, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                Interlocked.Exchange(ref _activeInitialBootstrapDownloads, 0);

                _machine.SetSyncedCounts(chatCount, msgCount);
                _machine.SetStorageLoaded(isRegistered);
                OnboardingSnapshot initialSnapshot = isRegistered
                    ? _machine.RestorePersistedSyncState(savedProgress, pendingSyncs.Count, chatCount)
                    : _machine.Current;
                PublishSnapshot(initialSnapshot);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                PublishSnapshot(_machine.ApplyEvent(new ConnectFailureEvent(-1, ex.Message)));
                return;
            }
            finally
            {
                _gate.Release();
            }

            if (isRegistered)
            {
                _ = StartRegisteredOrchestratorAsync();
            }
        }, ct);
    }

    private async Task StartRegisteredOrchestratorAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _signingOut) != 0 || _backend is null)
            {
                return;
            }
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }
            if (_orchestrator is null || !_orchestrator.IsRunning)
            {
                await StartOrchestratorLockedAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            PublishSnapshot(_machine.ApplyEvent(new ConnectFailureEvent(-1, ex.Message)));
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task BeginLinkingAsync(CancellationToken ct = default)
    {
        CancelPendingPhoneRequest();
        PublishSnapshot(_machine.BeginQrLinking());

        return Task.Run(async () =>
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return;
                }
                await StopOrchestratorLockedAsync().ConfigureAwait(false);
                await StartOrchestratorLockedAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                PublishSnapshot(_machine.ApplyEvent(new ConnectFailureEvent(-1, ex.Message)));
            }
            finally
            {
                _gate.Release();
            }
        }, ct);
    }

    public async Task BackToWelcomeAsync(CancellationToken ct = default)
    {
        CancelPendingPhoneRequest();
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_orchestrator?.ActivePairing is { } pairing)
            {
                await pairing.CancelPairCodeFlowAsync(ct).ConfigureAwait(false);
            }
            await StopOrchestratorLockedAsync().ConfigureAwait(false);
            PublishSnapshot(_machine.ReturnToWelcome());
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task NavigateBackFromLinkAsync(CancellationToken ct = default)
    {
        if (_machine.Current.State == OnboardingState.LinkPhoneCodeReady)
        {
            await ChangePhoneNumberAsync(ct).ConfigureAwait(false);
            return;
        }
        await BackToWelcomeAsync(ct).ConfigureAwait(false);
    }

    public async Task ChangePhoneNumberAsync(CancellationToken ct = default)
    {
        CancelPendingPhoneRequest();
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_orchestrator?.ActivePairing is { } pairing)
            {
                await pairing.CancelPairCodeFlowAsync(ct).ConfigureAwait(false);
            }
            PublishSnapshot(_machine.SwitchToPhoneInput());
            await StopOrchestratorLockedAsync().ConfigureAwait(false);
            await StartOrchestratorLockedAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SwitchToPhoneModeAsync(CancellationToken ct = default)
    {
        CancelPendingPhoneRequest();
        PublishSnapshot(_machine.SwitchToPhoneInput());
        if (_orchestrator?.ActivePairing is { } pairing)
        {
            await pairing.CancelQrRotationAsync(ct).ConfigureAwait(false);
        }
        _ = EnsureGeoIpInBackgroundAsync();
    }

    public void ClearPhoneError()
    {
        PublishSnapshot(_machine.ClearInlinePhoneError());
    }

    public void MarkPairCodeExpired()
    {
        PublishSnapshot(_machine.MarkPairCodeExpired());
    }

    private async Task EnsureGeoIpInBackgroundAsync()
    {
        if (_machine.Current.DetectedCountryIso is not null)
        {
            return;
        }
        try
        {
            PairingHandler pairing = await WaitForActivePairingAsync(TimeSpan.FromSeconds(12), CancellationToken.None).ConfigureAwait(false);
            string? iso = await pairing.GetLinkCountryIsoAsync().ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(iso))
            {
                PublishSnapshot(_machine.SetDetectedCountryIso(iso));
            }
        }
        catch
        {
            // Country detection falls back to Windows RegionInfo cleanly on UI side.
        }
    }

    public async Task SwitchToQrModeAsync(CancellationToken ct = default)
    {
        CancelPendingPhoneRequest();
        if (_orchestrator?.ActivePairing is { } pairing)
        {
            await pairing.CancelPairCodeFlowAsync(ct).ConfigureAwait(false);
        }
        OnboardingSnapshot next = _machine.SwitchToQrMode();
        PublishSnapshot(next);
        if (next.State == OnboardingState.LinkQrConnecting || _orchestrator is null || !_orchestrator.IsRunning)
        {
            await ReloadQrAsync(ct).ConfigureAwait(false);
        }
    }

    public async Task ReloadQrAsync(CancellationToken ct = default)
    {
        await BeginLinkingAsync(ct).ConfigureAwait(false);
    }

    public async Task RequestPhonePairCodeAsync(string countryCodeDigits, string phoneLocalDigits, string? countryName = null, CancellationToken ct = default)
    {
        string ccDigits = new(countryCodeDigits.Where(char.IsAsciiDigit).ToArray());
        if (!int.TryParse(ccDigits, out int selectedCallingCode))
        {
            PublishSnapshot(_machine.SetInlinePhoneError("Select a country code."));
            return;
        }

        string? resolvedName = countryName
            ?? CountryCallingCatalog.All.FirstOrDefault(c => c.CallingCode == selectedCallingCode)?.Name;
        if (!PhoneNumberValidator.NormalizeAndValidate(selectedCallingCode, resolvedName, phoneLocalDigits, out string rawDigits, out string validationError))
        {
            PublishSnapshot(_machine.SetInlinePhoneError(validationError));
            return;
        }

        _lastSubmittedPhoneDigits = rawDigits;
        await ExecutePairCodeRequestAsync(rawDigits, showPushNotification: true, OnboardingState.LinkPhoneInput, ct).ConfigureAwait(false);
    }

    public async Task RegeneratePairCodeAsync(CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(_lastSubmittedPhoneDigits))
        {
            await ChangePhoneNumberAsync(ct).ConfigureAwait(false);
            return;
        }

        await ExecutePairCodeRequestAsync(_lastSubmittedPhoneDigits, showPushNotification: false, OnboardingState.LinkPhoneCodeReady, ct).ConfigureAwait(false);
    }

    private async Task ExecutePairCodeRequestAsync(string rawDigits, bool showPushNotification, OnboardingState expectedOriginState, CancellationToken ct)
    {
        (long myVersion, CancellationTokenSource requestCts) = StartPhoneRequest();
        using CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, requestCts.Token);

        try
        {
            PairingHandler pairing = await WaitForActivePairingAsync(TimeSpan.FromSeconds(12), linkedCts.Token).ConfigureAwait(false);
            await pairing.CancelPairCodeFlowAsync(linkedCts.Token).ConfigureAwait(false);
            await pairing.CancelQrRotationAsync(linkedCts.Token).ConfigureAwait(false);

            string code = await pairing.RequestPairCodeAsync(new PairCodeOptions
            {
                PhoneNumber = rawDigits,
                ShowPushNotification = showPushNotification
            }, linkedCts.Token).ConfigureAwait(false);

            if (IsStalePhoneRequest(myVersion, expectedOriginState))
            {
                await pairing.CancelPairCodeFlowAsync(CancellationToken.None).ConfigureAwait(false);
                return;
            }

            PublishSnapshot(_machine.SetPairCodeReady(code, $"+{rawDigits}", PairCodeCrypto.DefaultCodeValidity));
        }
        catch (OperationCanceledException) when (requestCts.IsCancellationRequested || IsStalePhoneRequest(myVersion, expectedOriginState))
        {
            // Navigation moved away (e.g., Back or Switch to QR) — drop cleanly without switching screens.
        }
        catch (Exception ex)
        {
            if (IsStalePhoneRequest(myVersion, expectedOriginState))
            {
                return;
            }

            PublishSnapshot(_machine.SetInlinePhoneError(FormatPairCodeRequestError(ex)));
        }
    }

    private (long Version, CancellationTokenSource Cts) StartPhoneRequest()
    {
        long nextVersion = Interlocked.Increment(ref _phoneRequestVersion);
        var nextCts = new CancellationTokenSource();
        CancellationTokenSource? prev = Interlocked.Exchange(ref _phoneRequestCts, nextCts);
        if (prev is not null)
        {
            try { prev.Cancel(); } catch { }
            prev.Dispose();
        }
        return (nextVersion, nextCts);
    }

    private void CancelPendingPhoneRequest()
    {
        Interlocked.Increment(ref _phoneRequestVersion);
        CancellationTokenSource? prev = Interlocked.Exchange(ref _phoneRequestCts, null);
        if (prev is not null)
        {
            try { prev.Cancel(); } catch { }
            prev.Dispose();
        }
    }

    private bool IsStalePhoneRequest(long version, OnboardingState expectedOriginState) =>
        Volatile.Read(ref _phoneRequestVersion) != version
        || _machine.Current.State != expectedOriginState;

    internal static string FormatPairCodeRequestError(Exception ex) => ex switch
    {
        IqException iq => PairCodeCrypto.ClassifyRejection(iq.ErrorCode, iq.ErrorText) switch
        {
            PairCodeRejectionCode.RateOverlimit => "Too many attempts. Please wait a bit and try again, or link with QR code.",
            PairCodeRejectionCode.FeatureNotAvailable => "Phone number linking isn't available for this account yet. Link with QR code instead.",
            PairCodeRejectionCode.BadRequest => "WhatsApp couldn't link this number. Check your country code and number, or use QR code.",
            PairCodeRejectionCode.Forbidden => "This phone number cannot be linked right now. Try linking with QR code instead.",
            PairCodeRejectionCode.InternalServerError => "WhatsApp servers couldn't generate a code right now. Please try again.",
            _ => "Couldn't generate a pairing code right now. Try again or link with QR code."
        },
        TimeoutException => "Connection is taking too long. Check your internet and try again.",
        _ => ex.Message
    };

    public Task RetryAsync(CancellationToken ct = default)
    {
        PublishSnapshot(_machine.BeginRetry());

        return Task.Run(async () =>
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return;
                }
                await StopOrchestratorLockedAsync().ConfigureAwait(false);
                await StartOrchestratorLockedAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                PublishSnapshot(_machine.ApplyEvent(new ConnectFailureEvent(-1, ex.Message)));
            }
            finally
            {
                _gate.Release();
            }
        }, ct);
    }

    public async Task SignOutAndResetAsync(CancellationToken ct = default)
    {
        CancelPendingPhoneRequest();
        try
        {
            await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        Interlocked.Exchange(ref _signingOut, 1);
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            // Capture in-memory socket/identity and dispatch remove-companion-device immediately
            // without waiting on its RTT before wiping disk, so End Task cannot leave local chats behind.
            Task? unlinkTask = null;
            if (_backend is not null && _orchestrator?.ActiveAccountSafety is { } safety)
            {
                try
                {
                    DeviceCredentials? creds = await _backend.Device.LoadAsync(CancellationToken.None).ConfigureAwait(false);
                    _ownPnJid = creds?.Pn?.ToNonAdString();
                    _ownLidJid = creds?.Lid?.ToNonAdString();
                    if (creds?.IsRegistered == true && (creds.Lid ?? creds.Pn) is Jid deviceJid)
                    {
                        unlinkTask = safety.RemoveCompanionDeviceAsync(deviceJid, reason: "user_initiated", CancellationToken.None);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                }
            }

            // Atomic SQLite wipe (chats, messages, keys, pending syncs, device) BEFORE awaiting remote unlink.
            _lastSubmittedPhoneDigits = null;
            ResetLocalSessionState();
            if (_backend is not null)
            {
                await _backend.Device.ClearPairingAsync(CancellationToken.None).ConfigureAwait(false);
            }
            PublishSnapshot(_machine.SetStorageLoaded(isRegistered: false));

            if (unlinkTask is not null)
            {
                try
                {
                    await unlinkTask.WaitAsync(TimeSpan.FromSeconds(2), CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Local logout already succeeded; ignore offline/timeout remote unlink errors.
                }
            }

            await StopOrchestratorLockedAsync().ConfigureAwait(false);

            // Final <1ms sweep in case an inbound stanza persisted right before StopOrchestratorLockedAsync.
            if (_backend is not null)
            {
                await _backend.Device.ClearPairingAsync(CancellationToken.None).ConfigureAwait(false);
            }
            ResetLocalSessionState();
        }
        finally
        {
            Interlocked.Exchange(ref _signingOut, 0);
            _gate.Release();
        }
    }

    private async Task<PairingHandler> WaitForActivePairingAsync(TimeSpan timeout, CancellationToken ct)
    {
        if (_orchestrator is null || !_orchestrator.IsRunning)
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                if (_orchestrator is null || !_orchestrator.IsRunning)
                {
                    await StopOrchestratorLockedAsync().ConfigureAwait(false);
                    await StartOrchestratorLockedAsync(ct).ConfigureAwait(false);
                }
            }
            finally
            {
                _gate.Release();
            }
        }

        DateTimeOffset deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (_orchestrator?.ActivePairing is { } active)
            {
                return active;
            }
            await Task.Delay(100, ct).ConfigureAwait(false);
        }
        throw new TimeoutException("Still connecting to WhatsApp. Try again in a moment.");
    }

    private async Task StartOrchestratorLockedAsync(CancellationToken ct)
    {
        if (_backend is null)
        {
            throw new InvalidOperationException("Storage backend is not initialized.");
        }

        _httpClient ??= new WhatsAppHttpClient();
        _orchestrator = new ConnectionOrchestrator(
            _backend,
            new WebSocketTransportFactory(),
            new ConnectionOrchestratorOptions
            {
                Endpoints = [ConnectionOrchestratorOptions.DefaultChatWebSocketUri],
                HttpClient = _httpClient,
                PairingOptions = new PairingOptions
                {
                    QrDisplaySafetyBuffer = PairingOptions.DefaultQrDisplaySafetyBuffer
                },
                AutoSendActiveIq = true,
                AutoUploadPreKeys = true,
                AutoSyncAppState = true,
                ReconnectOnQrExhausted = false
            });

        _pumpCts = new CancellationTokenSource();
        if (_machine.Current.IsInitialPostPairSync)
        {
            Volatile.Write(ref _lastBootstrapActivityUtcMs, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            EnsureInitialBootstrapWatchdog(_pumpCts.Token);
        }
        _pumpTask = Task.Run(() => PumpEventsAsync(_orchestrator, _pumpCts.Token));
        await _orchestrator.StartAsync(ct).ConfigureAwait(false);
    }

    private async Task StopOrchestratorLockedAsync()
    {
        CancelBackgroundSyncWatchdogs();
        _isOfflineCatchupActive = false;
        Volatile.Write(ref _lastOfflineChatsUpdatedUtcMs, 0);
        Interlocked.Exchange(ref _bootstrapWatchdogActive, 0);
        Interlocked.Exchange(ref _activeInitialBootstrapDownloads, 0);

        if (_pumpCts is not null)
        {
            await _pumpCts.CancelAsync().ConfigureAwait(false);
        }
        if (_orchestrator is not null)
        {
            await _orchestrator.DisposeAsync().ConfigureAwait(false);
            _orchestrator = null;
        }
        if (_pumpTask is not null)
        {
            try { await _pumpTask.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            _pumpTask = null;
        }
        _pumpCts?.Dispose();
        _pumpCts = null;
    }

    private async Task PumpEventsAsync(ConnectionOrchestrator orchestrator, CancellationToken ct)
    {
        try
        {
            await foreach (WhatsAppEvent evt in orchestrator.Events.ReadAllAsync(ct).ConfigureAwait(false))
            {
                if (Volatile.Read(ref _signingOut) != 0)
                {
                    continue;
                }
                TraceSyncEvent(evt);
                if (evt is LoggedOutEvent)
                {
                    _lastSubmittedPhoneDigits = null;
                    ResetLocalSessionState();
                    if (_backend is not null)
                    {
                        try { await _backend.Device.ClearPairingAsync(ct).ConfigureAwait(false); }
                        catch { /* keep LoggedOut UI state even if clear fails */ }
                    }
                }

                int? latestChats = null;
                int? latestMsgs = null;
                UpdateBlockedJidsFromEvent(evt);

                if (evt is OfflineSyncCompletedEvent or HistorySyncReceivedEvent or AppStateUpdatedEvent or MessageReceivedEvent && _backend is not null)
                {
                    try
                    {
                        latestChats = await _backend.History.GetChatCountAsync(ct).ConfigureAwait(false);
                        latestMsgs = await _backend.History.GetMessageCountAsync(ct: ct).ConfigureAwait(false);
                        _machine.SetSyncedCounts(latestChats.Value, latestMsgs.Value);
                    }
                    catch
                    {
                    }
                }

                long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                if (evt is PairSuccessEvent)
                {
                    _historyProgressState = new HistorySyncProgressState(false, false, 0, 0, 0);
                    Interlocked.Exchange(ref _activeInitialBootstrapDownloads, 0);
                    _lidToPnCache = null;
        _ownPnJid = null;
        _ownLidJid = null;
                    _isOfflineCatchupActive = false;
                    Volatile.Write(ref _lastBootstrapActivityUtcMs, nowMs);
                    CancelBackgroundSyncWatchdogs();
                }
                else if (evt is OfflineSyncPreviewEvent preEvt)
                {
                    if (preEvt.ExpectedCount > 0 || preEvt.Messages > 0)
                    {
                        _isOfflineCatchupActive = true;
                        Volatile.Write(ref _lastOfflineChatsUpdatedUtcMs, nowMs);
                    }
                    Volatile.Write(ref _lastBootstrapActivityUtcMs, nowMs);
                }
                else if (evt is OfflineSyncCompletedEvent or DisconnectedEvent)
                {
                    _isOfflineCatchupActive = false;
                    Volatile.Write(ref _lastBootstrapActivityUtcMs, nowMs);
                }
                else if (evt is AppStateUpdatedEvent or MessageReceivedEvent
                    || (evt is MessageAddOnEvent mao && mao.Kind == "app_state_sync_key_share"))
                {
                    Volatile.Write(ref _lastBootstrapActivityUtcMs, nowMs);
                }
                else if (evt is HistorySyncNotificationReceivedEvent hsNotif)
                {
                    Volatile.Write(ref _lastBootstrapActivityUtcMs, nowMs);
                    if (hsNotif.SyncType == global::Whatsapp.HistorySync.Types.HistorySyncType.InitialBootstrap)
                    {
                        Interlocked.Increment(ref _activeInitialBootstrapDownloads);
                    }
                    else if (hsNotif.SyncType is global::Whatsapp.HistorySync.Types.HistorySyncType.Recent
                             or global::Whatsapp.HistorySync.Types.HistorySyncType.Full)
                    {
                        int notifPct = hsNotif.Progress is uint np && np > 0 ? (int)Math.Min(np, 100u) : 0;
                        bool shouldPersist = _historyProgressState.PausedUntilUtcMs is not null
                            || notifPct > _historyProgressState.LatestProgress
                            || (_historyProgressState.RecentCompleted && notifPct < 100);
                        if (shouldPersist)
                        {
                            int nextPct = Math.Max(_historyProgressState.LatestProgress, notifPct);
                            _historyProgressState = _historyProgressState with
                            {
                                InitialCompleted = true,
                                RecentCompleted = nextPct >= 100,
                                LatestProgress = nextPct,
                                PausedUntilUtcMs = null
                            };
                            if (_backend is not null)
                            {
                                try { await _backend.History.UpsertHistorySyncProgressStateAsync(_historyProgressState, ct).ConfigureAwait(false); }
                                catch { }
                            }
                        }
                        ResetBackgroundSyncPauseWatchdog(ct);
                    }
                }
                else if (evt is DecryptionFailureEvent df && df.Reason == "HistorySyncDownloadError")
                {
                    Volatile.Write(ref _lastBootstrapActivityUtcMs, nowMs);
                    int remaining = Interlocked.Decrement(ref _activeInitialBootstrapDownloads);
                    if (remaining < 0)
                    {
                        Interlocked.Exchange(ref _activeInitialBootstrapDownloads, 0);
                    }
                }

                if (evt is HistorySyncReceivedEvent hsEvt && _backend is not null)
                {
                    Volatile.Write(ref _lastBootstrapActivityUtcMs, nowMs);
                    if (hsEvt.Batch.LidMappings.Count > 0)
                    {
                        _lidToPnCache = null;
        _ownPnJid = null;
        _ownLidJid = null;
                    }
                    if (hsEvt.Batch.SyncType == global::Whatsapp.HistorySync.Types.HistorySyncType.InitialBootstrap)
                    {
                        Interlocked.Exchange(ref _activeInitialBootstrapDownloads, 0);
                        _historyProgressState = _historyProgressState with { InitialCompleted = true };
                        try { await _backend.History.UpsertHistorySyncProgressStateAsync(_historyProgressState, ct).ConfigureAwait(false); }
                        catch { }
                    }
                    else if (hsEvt.Batch.SyncType is global::Whatsapp.HistorySync.Types.HistorySyncType.Recent
                             or global::Whatsapp.HistorySync.Types.HistorySyncType.Full)
                    {
                        int chunkOrder = Math.Max(_historyProgressState.LastChunkOrder, (int)(hsEvt.Batch.ChunkOrder ?? 0));
                        int totalChunks = _historyProgressState.TotalChunks;
                        if (hsEvt.Batch.ChunkOrder is uint co && co > 0 && hsEvt.Batch.Progress is uint prog && prog > 0)
                        {
                            totalChunks = prog >= 100
                                ? (int)co
                                : Math.Max(totalChunks, (int)Math.Ceiling(co / (prog / 100.0)));
                        }

                        int computedPct = hsEvt.Batch.Progress is uint p
                            ? (int)Math.Min(p, 100u)
                            : (totalChunks > 0 && chunkOrder > 0
                                ? Math.Clamp((int)Math.Floor((double)chunkOrder / totalChunks * 100.0), 0, 100)
                                : _historyProgressState.LatestProgress);
                        int latestPct = Math.Max(_historyProgressState.LatestProgress, computedPct);
                        bool recentDone = latestPct >= 100;

                        _historyProgressState = _historyProgressState with
                        {
                            InitialCompleted = true,
                            RecentCompleted = _historyProgressState.RecentCompleted || recentDone,
                            LastChunkOrder = chunkOrder,
                            TotalChunks = totalChunks,
                            LatestProgress = latestPct,
                            PausedUntilUtcMs = null
                        };
                        try { await _backend.History.UpsertHistorySyncProgressStateAsync(_historyProgressState, ct).ConfigureAwait(false); }
                        catch { }

                        if (_historyProgressState.RecentCompleted)
                        {
                            CancelBackgroundSyncWatchdogs();
                        }
                        else
                        {
                            ResetBackgroundSyncPauseWatchdog(ct);
                        }
                    }
                }

                if (evt is ConnectedEvent && _machine.Current.IsInitialPostPairSync)
                {
                    Volatile.Write(ref _lastBootstrapActivityUtcMs, nowMs);
                    EnsureInitialBootstrapWatchdog(ct);
                }

                if (evt is ConnectedEvent ce)
                {
                    if (_machine.Current.IsBackgroundSyncing)
                    {
                        if (_machine.Current.IsBackgroundSyncPaused && _historyProgressState.PausedUntilUtcMs is long pausedUntil)
                        {
                            SchedulePausedExpiryWatchdog(pausedUntil, ct);
                        }
                        else
                        {
                            ResetBackgroundSyncPauseWatchdog(ct);
                        }
                    }

                    if (string.IsNullOrWhiteSpace(_machine.Current.AccountName))
                    {
                        _machine.SetAccountName(ce.PnJid.Split('@')[0].Split(':')[0] is { Length: > 0 } pn ? $"+{pn}" : null);
                    }

                    while (_pendingProfilePicJids.TryDequeue(out string? pendingJid))
                    {
                        RequestProfilePicture(pendingJid);
                    }
                    ScheduleBusinessNameFlush();
                }

                if (evt is QrCodeEvent
                    && _machine.Current.State is OnboardingState.LinkPhoneInput or OnboardingState.LinkPhoneCodeReady
                    && orchestrator.ActivePairing is { } activePairing)
                {
                    await activePairing.CancelQrRotationAsync(ct).ConfigureAwait(false);
                }

                OnboardingSnapshot next = _machine.ApplyEvent(evt);
                if (latestChats.HasValue && latestMsgs.HasValue)
                {
                    next = _machine.SetSyncedCounts(latestChats.Value, latestMsgs.Value);
                }
                PublishSnapshot(next);

                if (evt is PictureUpdateEvent picEvt)
                {
                    HandlePictureUpdateEvent(picEvt);
                }
                else if (evt is MessageReceivedEvent msgEvt)
                {
                    RaiseDispatcherEvent(MessageReceived, msgEvt);
                }
                else if (evt is ReceiptReceivedEvent rcptEvt)
                {
                    RaiseDispatcherEvent(ReceiptUpdated, rcptEvt);
                }
                else if (evt is MessageAddOnEvent addOnEvt)
                {
                    RaiseDispatcherEvent(MessageAddOnUpdated, addOnEvt);
                }
                else if (evt is PresenceUpdateEvent presEvt)
                {
                    RaiseDispatcherEvent(PresenceUpdated, presEvt);
                }

                if (evt is OfflineSyncCompletedEvent)
                {
                    RaiseChatsUpdated();
                }
                else if (evt is HistorySyncReceivedEvent
                    or AppStateUpdatedEvent
                    or MessageReceivedEvent
                    or ReceiptReceivedEvent
                    or PinUpdatedEvent
                    or MuteUpdatedEvent
                    or ArchiveUpdatedEvent
                    or MarkChatAsReadUpdatedEvent
                    or LockChatUpdatedEvent
                    or FavoritesUpdatedEvent
                    or LabelEditUpdatedEvent
                    or LabelAssociationUpdatedEvent
                    or ContactUpdatedEvent
                    or ContactRemovedEvent
                    or DeleteMessageForMeUpdatedEvent
                    or ClearChatUpdatedEvent
                    or DeleteChatUpdatedEvent)
                {
                    if (!_isOfflineCatchupActive)
                    {
                        RaiseChatsUpdated();
                    }
                    else
                    {
                        long lastOfflineTick = Volatile.Read(ref _lastOfflineChatsUpdatedUtcMs);
                        if (nowMs - lastOfflineTick >= ChatListCoordinator.BackgroundSyncRefreshIntervalMs)
                        {
                            Volatile.Write(ref _lastOfflineChatsUpdatedUtcMs, nowMs);
                            RaiseChatsUpdated();
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void EnsureInitialBootstrapWatchdog(CancellationToken ct)
    {
        if (Interlocked.CompareExchange(ref _bootstrapWatchdogActive, 1, 0) != 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            bool hintedWaiting = false;
            try
            {
                while (!ct.IsCancellationRequested
                    && Volatile.Read(ref _disposed) == 0
                    && Volatile.Read(ref _signingOut) == 0)
                {
                    await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);

                    OnboardingSnapshot snap = _machine.Current;
                    if (!snap.IsPaired
                        || !snap.IsInitialPostPairSync
                        || snap.State is not (OnboardingState.Syncing or OnboardingState.Connecting or OnboardingState.PairingFinishing))
                    {
                        break;
                    }

                    long idleMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - Volatile.Read(ref _lastBootstrapActivityUtcMs);
                    bool downloading = Volatile.Read(ref _activeInitialBootstrapDownloads) > 0;

                    if (!downloading && !hintedWaiting && idleMs >= 10_000)
                    {
                        hintedWaiting = true;
                        PublishSnapshot(_machine.SetBootstrapWaitingHint(
                            "Waiting for your phone...",
                            "Keep WhatsApp open on your phone"));
                    }

                    long stallThresholdMs = downloading ? 180_000 : 45_000;
                    if (idleMs >= stallThresholdMs)
                    {
                        if (_historyProgressState.InitialCompleted || snap.SyncedChatCount > 0)
                        {
                            PublishSnapshot(_machine.CompleteInitialSyncFallback());
                        }
                        else
                        {
                            PublishSnapshot(_machine.FailInitialSync(
                                downloading ? "Initial sync stalled" : "Your phone didn't finish sending chats",
                                "Open WhatsApp on your phone and tap Try again, or Log out to link again."));
                        }
                        break;
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                Interlocked.Exchange(ref _bootstrapWatchdogActive, 0);
            }
        }, ct);
    }

    private void ResetBackgroundSyncPauseWatchdog(CancellationToken sessionCt)
    {
        var nextCts = CancellationTokenSource.CreateLinkedTokenSource(sessionCt);
        CancellationTokenSource? prev = Interlocked.Exchange(ref _bgPauseWatchdogCts, nextCts);
        prev?.Cancel();
        prev?.Dispose();

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(120), nextCts.Token).ConfigureAwait(false);
                if (nextCts.Token.IsCancellationRequested
                    || Volatile.Read(ref _disposed) != 0
                    || Volatile.Read(ref _signingOut) != 0
                    || _historyProgressState.RecentCompleted
                    || !_machine.Current.IsBackgroundSyncing)
                {
                    return;
                }

                long pausedUntilMs = DateTimeOffset.UtcNow.AddMinutes(20).ToUnixTimeMilliseconds();
                _historyProgressState = _historyProgressState with { PausedUntilUtcMs = pausedUntilMs };
                if (_backend is not null)
                {
                    try { await _backend.History.UpsertHistorySyncProgressStateAsync(_historyProgressState, sessionCt).ConfigureAwait(false); }
                    catch { }
                }

                PublishSnapshot(_machine.SetBackgroundSyncPaused(true));
                SchedulePausedExpiryWatchdog(pausedUntilMs, sessionCt);
            }
            catch (OperationCanceledException)
            {
            }
        }, nextCts.Token);
    }

    private void SchedulePausedExpiryWatchdog(long pausedUntilUtcMs, CancellationToken sessionCt)
    {
        var nextCts = CancellationTokenSource.CreateLinkedTokenSource(sessionCt);
        CancellationTokenSource? prev = Interlocked.Exchange(ref _bgExpiryWatchdogCts, nextCts);
        prev?.Cancel();
        prev?.Dispose();

        TimeSpan remaining = DateTimeOffset.FromUnixTimeMilliseconds(pausedUntilUtcMs) - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero)
        {
            PublishSnapshot(_machine.ClearPausedBannerAfterExpiry());
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(remaining, nextCts.Token).ConfigureAwait(false);
                if (!nextCts.Token.IsCancellationRequested && Volatile.Read(ref _disposed) == 0 && Volatile.Read(ref _signingOut) == 0)
                {
                    PublishSnapshot(_machine.ClearPausedBannerAfterExpiry());
                }
            }
            catch (OperationCanceledException)
            {
            }
        }, nextCts.Token);
    }

    private void CancelBackgroundSyncWatchdogs()
    {
        CancellationTokenSource? pauseCts = Interlocked.Exchange(ref _bgPauseWatchdogCts, null);
        pauseCts?.Cancel();
        pauseCts?.Dispose();

        CancellationTokenSource? expiryCts = Interlocked.Exchange(ref _bgExpiryWatchdogCts, null);
        expiryCts?.Cancel();
        expiryCts?.Dispose();
    }

    private void ResetLocalSessionState()
    {
        CancelBackgroundSyncWatchdogs();
        _isOfflineCatchupActive = false;
        Volatile.Write(ref _lastOfflineChatsUpdatedUtcMs, 0);
        _historyProgressState = new HistorySyncProgressState(false, false, 0, 0, 0);
        Interlocked.Exchange(ref _activeInitialBootstrapDownloads, 0);
        _blockedJids.Clear();
        ClearProfilePictureCache();
        _machine.SetSyncedCounts(0, 0);
    }

    private void HandlePictureUpdateEvent(PictureUpdateEvent picEvt)
    {
        if (string.IsNullOrWhiteSpace(picEvt.Jid))
        {
            return;
        }

        var affectedJids = new HashSet<string>(StringComparer.Ordinal) { picEvt.Jid };
        IReadOnlyDictionary<string, string>? lidToPn = _lidToPnCache;
        if (lidToPn is not null)
        {
            if (lidToPn.TryGetValue(picEvt.Jid, out string? mappedPn) && !string.IsNullOrEmpty(mappedPn))
            {
                affectedJids.Add(mappedPn);
            }

            foreach (KeyValuePair<string, string> kvp in lidToPn)
            {
                if (string.Equals(kvp.Value, picEvt.Jid, StringComparison.OrdinalIgnoreCase))
                {
                    affectedJids.Add(kvp.Key);
                }
            }
        }

        foreach (string jid in affectedJids)
        {
            try
            {
                string cachedPath = DesktopStoragePaths.GetProfilePictureCachePath(jid);
                if (File.Exists(cachedPath))
                {
                    File.Delete(cachedPath);
                }
            }
            catch
            {
            }

            if (picEvt.Removed)
            {
                _profilePicPaths[jid] = null;
                RaiseProfilePictureUpdated(jid);
            }
            else
            {
                _profilePicPaths.TryRemove(jid, out _);
                RequestProfilePicture(jid);
            }
        }
    }

    private static void EnsureDirectory()
    {
        Directory.CreateDirectory(DesktopStoragePaths.AppDataDirectory);
    }

    private static void WriteDiag(string line)
    {
        string stamp = DateTimeOffset.Now.ToString("HH:mm:ss.fff");
        WriteDiagRaw($"[{stamp}] {line}{Environment.NewLine}");
    }

    private static void WriteDiagRaw(string text)
    {
        try
        {
            lock (SyncDiagLock)
            {
                EnsureDirectory();
                File.AppendAllText(DesktopStoragePaths.SyncDiagnosticLogPath, text);
            }
        }
        catch
        {
        }
    }

    private static void TraceSyncEvent(WhatsAppEvent evt)
    {
        string? line = evt switch
        {
            PairSuccessEvent => "PairSuccess",
            PairErrorEvent pe => $"PairError code={pe.ErrorCode} text={pe.ErrorText}",
            ConnectedEvent => "Connected",
            DisconnectedEvent d => $"Disconnected reason={d.Reason} reconnect={d.WillReconnect}",
            StreamErrorEvent se => $"StreamError kind={se.Kind} code={se.Code}",
            StreamReplacedEvent => "StreamReplaced",
            ConnectFailureEvent cf => $"ConnectFailure code={cf.ReasonCode} msg={cf.Message}",
            LoggedOutEvent l => $"LoggedOut onConnect={l.OnConnect} code={l.ReasonCode}",
            OfflineSyncPreviewEvent p => $"OfflinePreview expected={p.ExpectedCount} msgs={p.Messages} receipts={p.Receipts} notifs={p.Notifications} appData={p.AppDataChanges}",
            OfflineSyncCompletedEvent c => $"OfflineCompleted processed={c.ProcessedCount} timedOut={c.TimedOut}",
            DirtyStateEvent ds => $"DirtyState type={ds.DirtyType}",
            HistorySyncNotificationReceivedEvent hn => $"HistNotif type={hn.SyncType} order={hn.ChunkOrder} progress={hn.Progress} inline={hn.IsInline}",
            HistorySyncReceivedEvent hr => $"HistBatch type={hr.Batch.SyncType} chats={hr.Batch.Conversations.Count} lid={hr.Batch.LidMappings.Count} push={hr.Batch.Pushnames.Count} contacts={hr.Batch.InlineContacts.Count}",
            AppStateUpdatedEvent a => $"AppState col={a.Collection} ver={a.NewVersion} mutations={a.MutationCount}",
            MarkChatAsReadUpdatedEvent m => $"MarkRead jid={m.ChatJid} read={m.Read}",
            PinUpdatedEvent pin => $"Pin pinned={pin.Pinned}",
            ArchiveUpdatedEvent arc => $"Archive archived={arc.Archived}",
            MuteUpdatedEvent mut => $"Mute muted={mut.Muted}",
            FavoritesUpdatedEvent fav => $"Favorites count={fav.FavoriteIds.Count}",
            ReceiptReceivedEvent r => r.Type is "read-self" or "played-self"
                ? $"Receipt type={r.Type} jid={r.ChatJid} ids={r.MessageIds.Count}"
                : $"Receipt type={r.Type} ids={r.MessageIds.Count}",
            MessageReceivedEvent msg => $"Message type={msg.Message.Type} fromMe={msg.Message.FromMe} status={msg.Message.Status}",
            MessageAddOnEvent mao => $"AddOn kind={mao.Kind} bool={mao.BoolFlag}",
            DecryptionFailureEvent df => $"DecryptFail reason={df.Reason}",
            _ => null
        };
        if (line is null)
        {
            return;
        }

        if (evt is PairSuccessEvent)
        {
            string stamp = DateTimeOffset.Now.ToString("HH:mm:ss.fff");
            WriteDiagRaw($"--- New PairSuccess [{stamp}] ---{Environment.NewLine}");
        }
        else
        {
            WriteDiag(line);
        }
    }

    private void PublishSnapshot(OnboardingSnapshot next)
    {
        if (_dispatcher is null || _dispatcher.HasThreadAccess)
        {
            Snapshot = next;
        }
        else
        {
            _dispatcher.TryEnqueue(() => Snapshot = next);
        }
    }

    private void RaiseChatsUpdated()
    {
        if (_dispatcher is null || _dispatcher.HasThreadAccess)
        {
            ChatsUpdated?.Invoke(this, EventArgs.Empty);
        }
        else
        {
            _dispatcher.TryEnqueue(() => ChatsUpdated?.Invoke(this, EventArgs.Empty));
        }
    }

    private void RaiseDispatcherEvent<T>(EventHandler<T>? handler, T args)
    {
        if (handler is null)
        {
            return;
        }

        if (_dispatcher is null || _dispatcher.HasThreadAccess)
        {
            handler.Invoke(this, args);
        }
        else
        {
            _dispatcher.TryEnqueue(() => handler.Invoke(this, args));
        }
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        CancelPendingPhoneRequest();
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopOrchestratorLockedAsync().ConfigureAwait(false);
            if (_backend is not null)
            {
                await _backend.DisposeAsync().ConfigureAwait(false);
                _backend = null;
            }
            _httpClient?.Dispose();
            _httpClient = null;
        }
        finally
        {
            _gate.Release();
        }
    }
}
