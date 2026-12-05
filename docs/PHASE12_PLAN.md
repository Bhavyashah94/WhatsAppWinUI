# Phase 12 — Rebuilt from the Extracted WhatsApp Web Source

> **Supersedes** the Phase 12 scope in [`MASTER_PLAN.md`](MASTER_PLAN.md) and the speculative
> build order in [`PHASE12_PLAN.md`](PHASE12_PLAN.md).
>
> Every behavioural claim below is cited to a **named module in the extraction** at
> `C:\Users\bhavy\waweb_src\modules\` (22,628 indexed modules, SHA-1-verified; see that tree's
> `STATUS.md` for coverage caveats). Module names in `code font` are verbatim from the `__d()`
> registration. Nothing here is inferred from the Rust reference or from `MASTER_PLAN.md` prose.
>
> **Repo baseline (verified 2026-11-29):** `dotnet build` 0/0; `Desktop.Tests` 22/22.

---

## 0. How to use this document

**The extraction is an oracle, not a template.** Canon is a 2015-era Backbone/React web app; we are
writing a native WinUI 3 client. Copying its *mechanisms* would be absurd. What it uniquely knows —
and what we cannot derive from our own code or from the Rust reference — is the **wire protocol and
server semantics**:

- which numbers on the wire mean what, and where they are *not* what they appear to be
- which state is server-authored vs. client-invented
- which sequences the server actually depends on (sentinel values, terminal chunks, monotonicity)
- what the server is *allowed* to not tell us, and what to show when it doesn't

So each claim below is tagged, and only the first kind is binding:

| Tag | Meaning | Action |
| --- | --- | --- |
| **`[wire]`** | Server/protocol semantics. Canon is authoritative because it was written against the real server. | **Match it.** Diverging means talking to the server wrong. |
| **`[render]`** | How canon presents something in its UI. | **Knowledge, not obligation.** Use it to decide *what the user should see*; implement natively. |
| **`[impl]`** | Canon's internal data structures / concurrency. | **Mine for ideas only.** Almost never a port target. |

The previous plan's failure was not that it was wrong about WhatsApp — it was that it took canon's
*implementation* as the spec. This one separates the two.

### The one principle that matters most

> **The server may tell us that it does not know yet. We must be able to say so.**

`realProgress` starting at `null` rather than `0` is the whole idea in one field. Our code invents
`10 + ratio*80` because it assumes it must always paint a number. Canon's model admits "no data
yet" as a first-class state — and so must ours. This shows up again in offline resume
(`{processed: null, total: null}`) and in `endOfRecent` (absent until the terminal chunk arrives).

---

## 0a. What the extraction corrected

| Assumption before reading canon | What the extraction shows | Tag |
| --- | --- | --- |
| Progress = elapsed fraction of chunks | `real + fake` animation over a **server-reported** `real`, capped 100, and **`null` until a real number arrives** | `[render]` |
| `endOfRecent` is a proto field to add | No such field. It's `chunkOrder` of the `RECENT` chunk whose `progress === 100`, persisted to prefs | **`[wire]`** |
| Chat list sorts by last-message timestamp | `max(previewT, draftSortTs, draftAttachSortTs, t)`, pinned chats in a separate tier ordered by **pin time** | `[render]` |
| Message list pages by timestamp | `serverId` comparator, `before`/`after` direction anchors | **`[wire]`** |
| Ack ticks come from `<receipt>` | `<ack class="N">` carries the numeric state; our code **discards it** | **`[wire]`** |
| Offline mode = retry the socket | A resume state machine with batch pacing, pause gating, and a counter-pair progress model | `[render]` |

The three bolded rows are protocol bugs, not UI preferences. They are the reason the app can look
finished and still be wrong.

---

## 1. What canon actually knows

Six subsystems, each with its tag and the specific thing we cannot learn anywhere else.

### 1.1 History-sync progress — `WAWebHistorySyncProgressModel` `[render]`

**What we can't learn elsewhere:** that progress may legitimately be *unknown*, and that `100` is
reserved for a server sentinel (§1.2) rather than a client estimate. The animation curve is
knowable by taste; the `null` state is not.

```js
var e, s = 1200, u = 30;        // pause window 1200 s, tick 30 s
...
e.incomplete       = prop(false)
e.realProgress     = prop(null)         // ← starts null, NOT 0
e.fakeProgress     = prop(0)
e.remainingPausedSeconds = prop(getHistorySyncRemainingPausedSeconds())
e.pausedForCall    = prop(false)
```

`setProgress(t)` (verbatim logic):

```js
var n = this.realProgress ?? 0;
this.realProgress = t;
if (t <= n) return;                       // monotonic — ignore regressions
this.fakeProgress = 0;                    // reset animation on real movement
clearTimeout(this._progressIncrementTimeout);
var r = unixTime();
if (t < 100) {
    var a = r - this._lastUpdateSeconds;  // seconds since last real update
    var i = t - n;                        // real delta
    var l = a / i;                        // seconds-per-point
    this._incrementFakeProgressByOne(Math.max(l, 1), Math.min(i, 100 - t));
}
this._lastUpdateSeconds = r;
```

So the fake ticker advances **one point every `max(secondsPerPoint, 1)` seconds**, and stops at
`min(delta, 100 - t)` — it can never carry the bar past 100.

`WAWebHistorySyncProgressGetters`:

```js
getProgress       = computed([realProgress, fakeProgress],
                       (t, n) => t == null ? null : Math.min(t + n, 100));
getInProgress     = computed([realProgress, incomplete, remainingPausedSeconds],
                       (t, n, r) => n && (t == null || t < 100) && (r == null || r > 0));
getPaused         = computed([remainingPausedSeconds], t => t != null);
getHistorySyncPausedForCall = computed([pausedForCall, remainingPausedSeconds],
                       (t, n) => t && n == null);
```

**The single most important line: `t == null ? null : …`.** Progress is `null` — i.e. the UI must
render *indeterminate* — until the server has supplied a real figure. There is no synthetic
starting percentage anywhere in this model.

Pause semantics, from `setPaused` / `pausedExpiryCheckpoint`:

```js
setPaused(t) {
    if (t) {
        if (getPaused(this)) return;                        // idempotent
        setHistorySyncRemainingPausedSeconds(1200);
        this.remainingPausedSeconds = 1200;
        setTimeout(() => this.pausedExpiryCheckpoint(30), 30_000);
        return;
    }
    setHistorySyncRemainingPausedSeconds(null);
    this.remainingPausedSeconds = null;
}
pausedExpiryCheckpoint(n) {
    clearTimeout(this._fakePausedCompletionTimeout);
    var r = this.remainingPausedSeconds;
    if (r == null) return;
    var a = r - n;
    setHistorySyncRemainingPausedSeconds(a);
    this.remainingPausedSeconds = a;
    if (a <= 0) { logger.ERROR("[history sync] ${1200}s paused, removing UI"); return; }
    setTimeout(() => this.pausedExpiryCheckpoint(30), 30_000);
}
```

The countdown is **persisted every 30 s**, so a restart resumes mid-pause rather than restarting
the 20-minute window. `pausedForCall` is orthogonal: it gates *notification suppression*, not the
pause timer.

### 1.2 The `endOfRecent` sentinel — `WAWebGetHistorySyncProgress` **`[wire]`**

**What we can't learn elsewhere:** the completion condition itself. This is a protocol fact with
no local proxy — if we get it wrong, the bar either never reaches 100 or reaches it early.

```js
function* (e) {
    var t = e.progress;
    var n = yield getChunkCountForEndOfRecentHistorySync();
    return (
        (e.syncType === FULL ||
         (e.syncType === RECENT && e.chunkOrder === n)) && (t = 100),
        t != null ? t : 0
    );
}
```

And in `WAWebHandleHistorySyncNotification`, the count is *written* when the terminal chunk lands:

```js
if (N.syncType === HistorySyncType.RECENT && $ === 100) {   // $ = notification.progress
    var M = N.chunkOrder;
    logger.LOG("[history sync] setting total chunk count when receiving:", M);
    yield setChunkCountForEndOfRecentHistorySync(M ?? 1);
    updateHistorySyncProgressModel();
}
```

Plus the estimator, used only when the authoritative count is still `0`
(`WAWebUserPrefsHistorySync.getChunkCountForEndOfRecentHistorySync()` returns `?? 0`):

```js
// WAWebHistorySyncProgress — fallback path
var e = yield getChunkCountForEndOfRecentHistorySync();
if (e === 0 && (e = yield getEstimatedChunkCountForEndOfRecentHistorySync(), e === 0)) { … }
```

**Two separate pref keys, authoritative beats estimated:**
`HISTORY_SYNC_CHUNK_COUNT_FOR_END_OF_RECENT_SYNC` (exact) and
`ESTIMATED_HISTORY_SYNC_CHUNK_COUNT_FOR_END_OF_RECENT_SYNC` (derived), each with a `?? 0` default.

### 1.3 Offline resume — `WAWebOfflineHandler` / `WAWebOfflineResumeProgress` `[render]` + `[wire]`

**What we can't learn elsewhere:** that resume progress is a **counter pair**, not a percentage —
and that the pair is `null/null` until an offline-preview IB arrives. Also that batch size is
throttled while a call is active (`capBatchSizeForActiveCall`), which is server-visible behaviour,
not just UI.

`getOfflineResumeProgress` returns a **pair of counts, not a percentage**:

```js
var e = { processed: null, total: null };
function u() {
    if (!hasInitOfflineResumeManager() || !hasReceivedOfflinePreviewIb()) return e;
    var n = getOfflineMessageCount();          // = max(offlineMessagePreviewCounter, 0)
    return { processed: Math.min(getProcessedOfflineMessageCount(), n), total: n };
}
```

Label, `WAWebOfflineResumeProgress.getSyncingMessagesLabel`:

```js
if (e == null || t == null || t === 0) return "Syncing messages";
return "Syncing messages {processed} / {total}";
```

**No `10 + ratio*80`, no `92` ceiling.** Either `null/null` (→ "Syncing messages") or an exact
`processed / total` pair.

Resume-screen gating, `WAWebStartupSyncProgressState`:

```js
var e = 5000;   // LONG_LOAD_TOAST_DELAY_MS
function s() {  // readStartupSyncProgress
    return (Cmd.isOfflineDeliveryEnd ||
           (hasInitOfflineResumeManager() && isResumeOnSocketDisconnectInProgress()))
        ? null                                   // suppress the progress UI
        : getOfflineResumeProgress();
}
function u(e) { return e != null && e.total !== 0; }        // hasStartupSyncBacklog
function c(e, t) { return u(e) && !t.isNewsletter(); }      // isConversationSyncChipVisible
```

Completion is a separate flag: `getFinishedDownloading() { return getOfflineDeliveryProgress() === 100; }`.

`WAWebOfflineHandler` also owns batch pacing and retry backoff — `DEFAULT_MAX_BATCH_SIZE`,
`capBatchSizeForActiveCall`, and a progressive multiplier (`0.2`) that **caps the batch while a
call is active**. This is why the pause subsystem and the call state are coupled.

### 1.4 Chat list ordering — `WAWebChatComparator` + `WAWebChatSortTime` `[render]`

**What we can't learn elsewhere:** that the pinned tier is ordered by *pin time* and is frozen
against message activity, and that `pin` is a timestamp synced through app-state
(`WAWebChatPinBridge`: `merge(n.toString(), {pin: r})`). The 4-way time max is knowable; the
frozen-pin-tier rule is a product decision only canon records.

```js
// WAWebChatSortTime
function e(e) {
    return Math.max(e.previewT || 0, e.draftMessageSortTs || 0,
                    e.draftAttachMediaContentsSortTs || 0, e.t || 0);
}

// WAWebChatComparator
var e = function (t, n) {
    var e = t.pin || 0, r = n.pin || 0;
    if (e || r) return e !== r ? (e > r ? -1 : 1) : (t.id.toString() < n.id.toString() ? -1 : 1);
    var a = getChatSortTime(t), i = getChatSortTime(n);
    return a !== i ? (a > i ? -1 : 1) : (t.id.toString() < n.id.toString() ? -1 : 1);
};
```

Two tiers (pinned, unpinned), each sorted **descending by the 4-way max**, and — critically —
**always tie-broken by `id` string ascending**, which makes the order stable and total. A
timestamp-only sort with `OrderByDescending` is *not* equivalent: ties resolve arbitrarily.

Pinned has its own cap in `WAWebChatCollection`; our `MaxPinnedChats = 3` matches what the
comparator implies (pinned tier is separate, so over-pinning degrades gracefully).

### 1.5 Message ordering and paging — `WAWebChatMsgsCollection` **`[wire]`**

**What we can't learn elsewhere:** that messages order by `serverId`, not timestamp, and that the
comparator **returns 0 when either side has no `serverId`** — locally-queued messages must not
reorder the list until the server assigns one. Our timestamp cursor silently loses messages that
share a timestamp; anchor+direction does not.

```js
// WAWebChatMsgsCollectionComparator
function e(e, t) {
    return e.serverId == null || t.serverId == null ? 0 : e.serverId - t.serverId;
}
```

Messages sort by **`serverId`**, not timestamp, and the comparator **returns 0 when either side
lacks a `serverId`** — i.e. locally-queued messages deliberately do not reorder the list until the
server assigns one.

Paging state lives on `msgLoadState`:

```js
e.noEarlierMsgs          = prop()
e.isLoadingEarlierMsgs   = prop()
e.isLoadingRecentMsgs    = prop()
e.isLoadingAroundMsgs    = prop()
e.isRepairingMsgHistory  = prop()
e.contextLoaded          = prop()
```

and `last()` skips messages excluded from the current view mode:

```js
n.last = function () {
    return getModelsArray.call(this).findLast(e => isMessageExistingInChat(e));
};
```

`WAWebChatLoadMessages` pages with an **anchor + direction**, not a raw cursor:

```js
{ direction: c /* "before" | "after" */, anchor: l, count: t.count, threadId }
→ msgFindByDirection(...)
```

with dedup/guard states `isLoadingRecentMsgs → return loadRecentPromise` and a
`WAAbortError`/`WARaceSignal` cancellation path. Our `beforeTimestamp` cursor is a lossy
approximation of this — it silently drops messages that share a timestamp.

### 1.6 Ack state — `WAWebAck` **`[wire]`**

```js
ACK = { INACTIVE:-6, CONTENT_UNUPLOADABLE:-5, CONTENT_TOO_BIG:-4, CONTENT_GONE:-3,
        EXPIRED:-2, FAILED:-1, CLOCK:0, SENT:1, RECEIVED:2, READ:3, PLAYED:4, PEER:5 }
ACK_STRING = { SENDER:"sender", DELIVERY:"delivery", READ:"read", PLAYED:"played",
               INACTIVE:"inactive", READ_SELF:"read-self", PLAYED_SELF:"played-self" }
```

Our `MessageStatus` is `{ Unknown=-1, Error=0, Pending=1, ServerAck=2, DeliveryAck=3, Read=4,
Played=5 }` — **a different, shifted scale that does not correspond to these wire values.**
`Error` collides with `CLOCK`, `Read` collides with `PLAYED`. See §3.2.

---

## 2. What the extraction says to build, in order

Ordering is by **dependency and risk**, not by screen count. Each slice names its canon module and
its acceptance test.

Before starting any slice, the question to ask canon is never *"how did you build this?"* It is:

1. **What does the server send, and what does it leave out?** (→ `[wire]`)
2. **What is the client allowed to not know, and what does it show then?** (→ `[render]`)
3. **What invariant would the server break if I ignored?** (→ `[wire]`)

Anything that survives those three questions is a protocol obligation. Everything else is design
advice from a different era of the web, and we are free to do better natively.

### Slice A — Ack plumbing (blocks every tick in the UI) **`[wire]`**

**Canon:** `WAWebAck`, `WAWebSendMsgChatAction`, `WAWebSendMsgResultAction`

**The unknown being resolved:** the tick states are published by the server as a numeric
`<ack class>` and as `ACK_STRING` receipt types, and their numeric values are **not sequential from
zero** — they start at `-6` and the "sent" value is `1`, not `0`. Guess this and every tick is
off by one.

- `WAWebSendMsgResultAction` defines the terminal outcomes the composer must surface:
  `OK, ERROR_NETWORK, ERROR_EXPIRED, ERROR_CANCELLED, ERROR_UPLOAD, ERROR_UNKNOWN,
  ERROR_RATE_LIMIT`.
- Replace `MessageStatus` with a scale that preserves the wire numbers (or add an explicit
  `AckValue` field), and parse `<ack class>` numerically instead of discarding it.
- Mirror the `ACK_STRING` receipt types (`sender`/`delivery`/`read`/`played`/`inactive`/
  `read-self`/`played-self`) — we currently handle a subset and fold group `read` into
  `DeliveryAck`, which hides genuine read state in groups.

**Done when:** a sent message advances SENT → RECEIVED → READ from real `<ack>` stanzas alone,
with `<receipt>` absent.

### Slice B — History-sync progress, rebuilt to spec **`[render]` + `[wire]` for the sentinel**

**The unknown being resolved:** whether a progress number is trustworthy, and what "done" actually
means. Canon answers both: the number is `null` until the server says otherwise, and "done" is a
sentinel — never a client estimate.


**Canon:** `WAWebHistorySyncProgressModel`, `WAWebHistorySyncProgressGetters`,
`WAWebGetHistorySyncProgress`, `WAWebHandleHistorySyncNotification`, `WAWebUserPrefsHistorySync`

- `realProgress` starts **`null`**, not `0`; `IsSyncProgressDeterminate` is derived from it.
- Implement the fake ticker exactly: reset on real movement, `1 pt / max(secPerPoint,1)s`, ceiling
  `min(delta, 100 - t)`, and never exceed 100.
- Split persisted state into **authoritative** and **estimated** chunk counts (two keys, `?? 0`),
  authoritative wins. Write the authoritative count only when `syncType == RECENT && progress == 100`,
  using that chunk's `chunkOrder` (`?? 1`).
- Progress = `100` iff `FULL`, or `RECENT && chunkOrder == endOfRecentCount`.
- Port the pause countdown verbatim: 1200 s window, 30 s persisted ticks, idempotent `setPaused`,
  early-out at `<= 0`, `pausedForCall` kept orthogonal.

**Done when:** the bar is indeterminate on a fresh pair until the phone reports a figure, and
reaches 100 only on the sentinel — verified against a replayed capture.

### Slice C — Offline resume screen **`[render]`**

**The unknown being resolved:** that the sync unit is a *message count*, not a percentage of an
unknown whole — and that the honest UI before the first offline-preview IB is the bare label
"Syncing messages", with no number at all.


**Canon:** `WAWebOfflineHandler`, `WAWebOfflineResumeProgress`, `WAWebStartupSyncProgressState`

- Replace the synthetic band at `OnboardingStateMachine.cs:643` with the
  `{processed, total}` pair and the exact label `"Syncing messages {p} / {t}"` (or
  `"Syncing messages"` when either is null/0).
- Suppress the progress UI when `isOfflineDeliveryEnd` or a disconnect-resume is in flight.
- Completion is `getOfflineDeliveryProgress() === 100`, tracked separately from the pair.
- Port call-aware batch capping (`capBatchSizeForActiveCall`) so an active call throttles sync
  rather than being starved by it.

**Done when:** killing the network mid-sync yields an exact `processed / total` label, and the app
stays on the chat list (see Slice E) instead of failing.

### Slice D — Chat list and timeline ordering **`[render]` + `[wire]` for message order**

**The unknown being resolved:** which of the several timestamps a chat actually carries is the one
users expect to sort by, and that message order is keyed on a server-assigned sequence number that
locally-sent messages do not have yet.


**Canon:** `WAWebChatComparator`, `WAWebChatSortTime`, `WAWebChatMsgsCollection`,
`WAWebChatMsgsCollectionComparator`, `WAWebChatLoadMessages`

- Chat list: implement the two-tier comparator with the 4-way sort-time max **and the `id`
  tie-break**. `ChatListCoordinator` already has the `id` tie-break (`:184`) but sorts the pinned
  tier by message activity; canon sorts it by **`pin` timestamp descending** (`§3.4`). Model
  `ChatSummary.Pinned` as a `long? PinTimestamp` (0 = unpinned) instead of `bool`, extend
  `GetEffectiveSortTimestamp(:223)` to the full 4-way max, and add
  `draftAttachMediaContentsSortTs` as a `ChatSummary` field. Keep `ChatJid` as the final tie-break.
- Timeline: sort by `serverId` with the **return-0-on-null** rule so local echoes don't reorder;
  page by `anchor + direction` instead of `beforeTimestamp`; carry the `msgLoadState` flags
  (`noEarlierMsgs`, `isLoadingEarlierMsgs`, `isLoadingRecentMsgs`, `isLoadingAroundMsgs`) into the
  view so the UI can show "no earlier messages" and guard concurrent loads.
- Reuse the `WAAbortError`/`WARaceSignal` cancellation idea: a superseded page load must abort,
  not race.

**Done when:** a pinned chat keeps its position when it receives a new message (canon orders the
pinned tier by pin time, not activity), and two chats with identical timestamps order
deterministically across restarts.

### Slice E — Offline-first boot `[render]`

**The unknown being resolved:** that the client is *designed* to show persisted state before the
network answers, and that offline sync is a background activity layered on top — not a gate.


**Canon:** `WAWebStartupSyncProgressState`, `WAWebOfflineHandler.isResumeComplete`,
`WAWebCmd.isOfflineDeliveryEnd`

The extraction confirms the model the old plan guessed: persisted state is displayed, and network
sync is a *background* activity layered on top. Concretely, in
`OnboardingSessionController.InitializeAsync` (`:615`):

1. Load credentials, counts, progress state → if `chatCount > 0`, publish `ReadyForChats`
   immediately with `IsBackgroundSyncing = true`.
2. Start the orchestrator **after** that publish, off the UI path.
3. On `ConnectFailureEvent` with `chatCount > 0`: stay on the chat list, show the existing
   `BackgroundSyncBanner` (`MainShellView.xaml:556`), retry on the existing backoff. `NetworkError`
   only when `chatCount == 0`.

**Done when:** with the network unplugged, launch → chat list with every local chat, no error screen.

### Slice F — Notification suppression `[render]`

**The unknown being resolved:** the full list of reasons the real client stays *silent*. Several
are non-obvious — `OfflineResumeInProgress`, `ReadByPeer`, `AlreadyNotifiedKic`,
`HatchApprovalChatOnScreen` — and each corresponds to a case where a naive implementation would
toast spuriously.


**Canon:** `WAWebNotificationMuteReason`, `WAWebNotificationController`, `WAWebPresenceModel`

`WAWebNotificationMuteReason` enumerates the full suppression contract — 34 reasons including
`MutedChat`, `ArchivedChat`, `OfflineResumeInProgress`, `IgnoreGroupMsg`, `AlreadyNotifiedKic`,
`AIRepliesOn`, `ReadByPeer`, `HatchApprovalChatOnScreen`.

- Implement the reasons we can honour locally first: `MutedChat`, `ArchivedChat`,
  `OfflineResumeInProgress`, `ReadByPeer`, `ParentMsgMissing`.
- `OfflineResumeInProgress` is the important one: do **not** toast while the offline resume is
  running — the extraction treats that as a mute reason, not a delay.
- Presence/composing (`WAWebPresenceModel`): debounce chatstate, `preserveUserOrder` for multi-user
  typing, and `isOnline` derived from `available` on the newest chatstate.

### Slice G — Media download policy `[render]` + `[impl]`

**The unknown being resolved:** that auto-download quality is a three-state enum
(`AUTO:-1, STANDARD:0, HD:1`), not a boolean, and that history chunks and thumbnails have separate
concurrency budgets. The queue class itself is `[impl]` — we already have
`MediaTransferClient.DownloadMessageMediaAsync` as transport; only the scheduling policy is worth
borrowing.


**Canon:** `WAWebDownloadManager`, `WAWebMediaAutoDownloadQuality.flow`,
`WAWebMediaAutoDownloadQueue`

- `MediaAutoDownloadQuality = { AUTO:-1, STANDARD:0, HD:1 }` — three-state, not a boolean.
- `WAWebDownloadManager` uses two `WAConcurrentPriorityPromiseQueue`s: a preloader
  (concurrency 10, per-key `{thumbnail:4, histSyncChunk:3}`) and a load sequence
  (concurrency 50, `{thumbnail:5}`). Port the *shape*: separate download concurrency from decrypt
  concurrency, and priority-order history chunks and thumbnails.
- Reuse our existing `MediaTransferClient.DownloadMessageMediaAsync` as the transport; this slice
  is scheduling and policy, not crypto.

---

## 3. Defects found while reading the extraction

These are not scope items — they are bugs that will make the UI wrong no matter how it is built.

### 3.1 Numeric `<ack>` state is discarded — **ticks never advance from acks**

`MessageSender.TryResolveMessageAck` (`:1373-1388`) reads only `id`, `error`, `error_text`:

```csharp
string? id = ackNode.GetAttr("id");
if (string.IsNullOrEmpty(id) || !_ackWaiters.TryRemove(id, out var tcs)) return false;
return tcs.TrySetResult((ackNode.GetAttr("error"), ackNode.GetAttr("error_text") ?? ackNode.GetAttr("text")));
```

The numeric `class` attribute (`1`=SENT … `4`=PLAYED) is never parsed, and `SendMessageResult`
(`record SendMessageResult(string MessageId, string ChatJid, int TargetDeviceCount, string? Phash,
bool AckReceived = false)`) collapses every success to a `bool`. Receipt handling
(`MessageReceiver.cs:186-196`) never handles `inactive` or the numeric scale.

Consequence: outbound ticks depend entirely on `<receipt>` arriving. For a message the recipient has
already read before we reconnect, or in a group where only `sender` receipts come back, the UI shows
an unresolved tick permanently.

### 3.2 `MessageStatus` uses a non-canonical numeric scale

| Concept | Canon `WAWebAck` | Ours `MessageStatus` |
| --- | --- | --- |
| sent | 1 | `Pending = 1` |
| received | 2 | `ServerAck = 2` |
| read | 3 | `DeliveryAck = 3` |
| played | 4 | `Read = 4` |
| failure | `-1` (and `-2…-6`) | `Error = 0` |

Every value is off by one from `read` onward, and `Error = 0` collides with `CLOCK = 0`. Any future
code that trusts these integers (persisted `status` column, cross-device comparison) is wrong.

### 3.3 Group `read` receipt downgraded to `DeliveryAck`

`MessageReceiver.cs:186-193` maps group `read` → `DeliveryAck` and group `played` → `DeliveryAck`.
Canon keeps `read` and `played` distinct regardless of chat type; only the *aggregation display*
differs for groups. This silently loses "everyone read it" state.

### 3.4 Pinned chats ignore pin time — they reorder on every message

`ChatListCoordinator.FilterAndSortChats` (`:182-184`):

```csharp
.OrderByDescending(c => filter != ChatListFilter.Archived && c.Pinned)
.ThenByDescending(GetEffectiveSortTimestamp)
.ThenBy(c => c.ChatJid, StringComparer.Ordinal)
```

The `ChatJid` tie-break is present and correct — it matches canon's `id` ascending. **My earlier
claim that the sort "is not total" was wrong**, and the tie-break is not the problem.

The real divergence is the *secondary key*. Canon sorts **pinned chats by `pin` descending**, and
`pin` is a **timestamp**, not a boolean — `WAWebChatPinBridge.setPin` writes `{pin: newPinTime}`
(`i = r !== 0` distinguishes pin from unpin), and `WAWebChatComparator` does
`var e = t.pin || 0; if (e || r) return e !== r ? (e > r ? -1 : 1) : …`.

So in the real client, the pinned tier is ordered by **when you pinned**, newest pin first, and
message activity does *not* move a chat within it. Our code re-sorts the pinned tier by message
activity, so a pinned chat jumps up and down inside the pinned block as messages arrive. That is a
visible behavioural difference from the client our users compare against.

Also worth recording, since our cap is hard-coded at 3
(`ChatListCoordinator.MaxPinnedChats`, matching `MAX_PINNED_CHATS = 3`): canon has
`MAX_PINNED_CHATS_PREMIUM = 20` and `MAX_PINNED_NEWSLETTERS = 2`, so a premium account may keep 20.

**Fix:** store `pin` as a timestamp on `ChatSummary` (currently `bool Pinned`), sort the pinned tier
by it descending, and keep `ChatJid` as the final tie-break in both tiers.

### 3.5 Timeline cursor is lossy

`IMessageHistoryStore.GetMessagesAsync` takes `beforeTimestamp` and the SQL is
`WHERE timestamp < $beforeTs ORDER BY timestamp DESC, id DESC`. Canon pages by `anchor + direction`
with a `serverId` comparator. A page boundary landing inside a group of same-timestamp messages
skips the remainder of that group on the next page.

---

## 4. Where the remaining unknowns are

The user's framing is right and worth writing down: **canon is worse, but it knows things we don't.**
The sidebar work surfaced that in five specific places. This section is the standing list of
questions to take *to* the extraction, so the next phase does not rediscover them by accident.

### 4.1 Questions already answered (this document)

| Question | Answer | Where |
| --- | --- | --- |
| How is sync progress computed? | server `realProgress` (may be `null`) + bounded fake ticker | §1.1 |
| What means "history sync done"? | `FULL`, or `RECENT` with `chunkOrder == persisted endOfRecent count` | §1.2 |
| Is progress a percentage of chunks? | No — a counter pair `{processed, total}`, or `null/null` | §1.3 |
| What sorts the chat list? | 4-way time max; pinned tier by **pin time** | §1.4 |
| What sorts messages? | `serverId`; ties return 0 so local echoes don't reorder | §1.5 |
| Where do ticks come from? | numeric `<ack class>` (−6…5) and `ACK_STRING` receipts | §1.6 |

### 4.2 Questions still open — ask these before the next phase

These are the areas where we *know* our implementation is guessing, and canon has not yet been read:

1. **Receipt aggregation for groups.** We fold group `read` → `DeliveryAck`. Canon keeps the
   distinction. How does the real client decide when a group message shows "read by all" vs
   partial? (start at `WAWebFrontendMsgGetters`, `WAWebGroupMsgReceiptUtils`)
2. **Mute semantics.** `MuteEndTimestamp` exists in our `ChatSummary`, but mute is also an app-state
   field with its own expiry. Does canon treat an expired mute as still-muted until sync?
   (`WAWebNotificationMuteReason` lists the reasons; `WAWebUserPrefsNotifications` holds the prefs)
3. **Unread counting.** We take `UnreadCount` straight from sync. Canon derives unread from
   messages in the collection. Which survives a partial sync correctly?
   (`WAWebChatModel` unread getters, `WAWebUnreadCounts`)
4. **Draft persistence.** We store `DraftText` + `DraftTimestampMs` per chat. Canon also has
   `draftAttachMediaContentsSortTs`, implying attachment drafts are separately tracked and affect
   ordering. Do we need attachment drafts at all for parity?
5. **Archived-chat scoping.** Our filter is a local `Archived` bool. Canon treats archive as an
   app-state mutation with its own sync semantics. What happens to an archived chat that receives a
   message — does it auto-unarchive?
6. **Presence decay.** `WAWebPresenceModel` debounces chatstate and derives `isOnline` from the
   newest entry. We have `PresenceModel` types but the decay rules (when a stale "typing" expires)
   are unread.
7. **`initial_stage` JSON.** 45 files of server-injected modules we have never inspected. Some of
   the 731 dangling deps resolve there. Could contain startup-sequence truth.

**Rule for the next phase:** when a behaviour is uncertain, the cost of reading the canon module is
one file read. The cost of guessing is a shipped bug that looks like polish. Read first.

---

## 5. Verification

The prior failure mode was claiming success without exercising the data flow. Each slice must pass,
in this order:

1. **Replay** — drive the pure logic from a recorded capture
   (`wa_sync_ui.txt`, `wa_qr_live.txt`, `wa_pair_audit.txt` in the scratch dir are live captures).
   A progress change that is not in the capture is a failure.
2. **Offline** — the exact flow with the network down. Slice E's gate is literally
   "unplug, relaunch, chat list".
3. **Unit** — logic in a WinUI-free service under `Desktop.Tests`. The `Compile Include` list in
   `WhatsApp.Desktop.Tests.csproj:13-17` must grow with every extracted service; `.xaml.cs` stays glue.
4. **Live** — only for wire assertions (send, ack, receipt, media). Live success proves
   reachability, never correctness.

Forbidden as evidence of completion: a green `dotnet build`; a test asserting a constant against
itself; "it compiled and looks right".

---

## 6. Order, and why

| # | Slice | Rationale |
| --- | --- | --- |
| 0 | Commit the sidebar work as one unit | It is a completed phase, not 60 loose edits — and `OnboardingSessionController.cs` (63 KB) is rewritten by Slices C/E, so it must be a restore point first |
| 1 | **A** Ack plumbing | Every tick in every screen depends on it; cheapest to fix in isolation, at the bottom of the stack |
| 2 | **B** Sync progress to spec | Fixes the two known Nov-28 complaints with a citable algorithm instead of a guess |
| 3 | **D** Ordering | Pure functions, highest test value, no UI needed to prove correctness |
| 4 | **E** Offline-first boot | The user-visible milestone: app works without network |
| 5 | **C** Offline resume screen | Needs B and E in place to have anything true to display |
| 6 | **G** Media policy | Scheduling only; depends on D's paging being stable |
| 7 | **F** Notification suppression | Last, because it depends on resume state (C) and mute state (D) |

Slices **A**, **B**, **D** are pure logic and can be finished and proven before any XAML changes.
That is deliberate: it front-loads the parts that are verifiable, and leaves the untestable
code-behind work for after the semantics are locked.

---

## 7. Definition of done

- [ ] Outbound ticks advance SENT → RECEIVED → READ from `<ack>` alone
- [ ] `MessageStatus` numeric values match `WAWebAck`, incl. the negative failure range
- [ ] Group `read`/`played` preserved distinctly from `delivery`
- [ ] Sync progress `null` (indeterminate) until a real figure; `+fake` ticker capped at 100
- [ ] Progress is 100 only on `FULL` or `RECENT && chunkOrder == endOfRecent`
- [ ] Authoritative and estimated chunk counts stored separately, authoritative wins
- [ ] Pause countdown 1200 s in 30 s persisted ticks; survives restart mid-pause
- [ ] Offline label is exactly `Syncing messages {p} / {t}`
- [ ] Chat list two-tier sort, 4-way time max, pinned tier by pin-time descending, `id` tie-break
- [ ] Pinning a chat does not reorder it when that chat receives a message
- [ ] Timeline sorted by `serverId`, paged by anchor+direction, no skip/duplicate at boundaries
- [ ] Launch with no network → full chat list, no error screen
- [ ] No toast while `OfflineResumeInProgress`
- [ ] Every canon-derived service has tests in `Desktop.Tests`
