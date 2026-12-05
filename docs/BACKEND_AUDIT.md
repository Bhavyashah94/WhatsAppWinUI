# Backend Verification — 2026-11-29

Scope: **backend only.** The UI is a work in progress (sidebar phase just completed); missing
conversation/calls/status views are the plan, not findings.

Method: build, full test run, static surface analysis, and line-level reading of the seams that
connect canon → protocol → storage, with canon values read verbatim from
`C:\Users\bhavy\waweb_src\modules\`. Every claim below is reproducible with a command, and two
initial claims were **wrong and are corrected in place** (§3.1, §3.2) — the corrections are marked,
because the reasoning is more useful than the original guess.

---

## 1. Headline

**The backend is in good shape.** It is not a prototype, it is not stubbed out, and it is
substantially better tested than its position in the project implies.

| Check | Result |
| --- | --- |
| `dotnet build WhatsApp.sln` | **0 warnings, 0 errors**, 22 s |
| `dotnet test WhatsApp.sln` | **393/393 passing**, 0 skipped, 5 m 24 s |
| Backend LOC | 47,309 across 6 projects (Api 17,903 · Protocol 24,276 · Storage 4,068 · Calling 2,418 · Transport 579) |
| Public types | 656 (Api 90 · Protocol 511 · Calling 42 · Storage 2 · Transport 6) |
| Api public methods | **407** across 29 clients |
| `IWhatsAppBackend` interface methods | 89 — **all 89 implemented**, none stubbed |
| `NotImplementedException` | **0** |
| `throw new NotSupportedException` | 6 — all legitimate protocol-version guards |
| Event types declared | 98 — **98 emitted**, 0 dead |
| Assertion-free test classes | 0 (91 Api tests carry 855 asserts) |

This matters because the opposite was plausible: 656 public types and 407 methods in a project with
one screen is exactly the shape of scaffolding that compiles and does nothing. It isn't that.

---

## 2. What is genuinely verified

### 2.1 Storage implements the whole contract

All 89 interface methods across `IDeviceStore` (4), `ISignalStore` (20), `IAppSyncStore` (7),
`IProtocolStore` (12), `IMsgSecretStore` (3) and `IMessageHistoryStore` (43) have implementations in
`WhatsApp.Storage.Sqlite`. Nothing throws "not implemented".

Schema is real: 26 tables, 22 `ALTER TABLE` upgrades, versioned `schema_migrations` with 2 applied
migrations, WAL PRAGMAs, `BEGIN IMMEDIATE` retry runner (`SqliteRunner.IsRetriableLockError`).

Note `history_sync_state` already exists as a table — so gap §3.1 is a matter of *adding two columns
to a table that is already there and moving logic out of the UI*, not introducing new persistence.

### 2.2 The orchestrator exposes everything, not a curated subset

`ConnectionOrchestrator` surfaces **38 `Active*` properties** — one per client, including
`ActiveMessageSender`, `ActiveMessageReceiver`, `ActiveMediaTransfer`, `ActiveHistorySync`,
`ActiveCalls`, `ActiveGroups`, `ActiveStatus`, `ActiveSyncd`, `ActivePrivacy`, `ActiveLabels`,
`ActiveBots`, `ActiveCommunities`, `ActiveNewsletters`, `ActiveBroadcasts`, `ActiveQuickReplies`,
`ActiveCalls`, `ActiveCallSignaling`.

So the backend is *reachable*. When the conversation view is built, `ActiveMessageSender` is already
there.

### 2.3 Events are live, not decorative

All 98 declared event types are constructed somewhere in `src/` — none exist only in a declaration
or only in tests. Only two are constructed from two files each
(`BlocklistEntryUpdatedEvent`, `DecryptionFailureEvent`, `MediaRetryNotificationEvent`), and reading
those sites shows they are genuinely different triggers (live notification vs. history replay), not
duplicates.

### 2.4 The keepalive decision logic is tested against the Rust reference

`ConnectionHealth` — the actual state machine behind `HealthAction.Skip/Probe/Reconnect/Stop` — has
a dedicated test (`LifecycleOrchestrationTests.ConnectionHealth_MatchesRustKeepaliveAndDeadSocketRules`)
with 10 assertions covering skip, probe, transient failure, reconnect, and the 3-failure terminal
rule. Only the `KeepaliveWatchdog` **loop wrapper** is untested.

### 2.5 No assertion-free tests

26 test classes in `WhatsApp.Api.Tests`, 91 test methods, 855 assertions. No class asserts nothing.
`ApiScaffoldTests` is 1 test / 1 assert — the weakest file, and it's named as scaffolding.

---

## 3. Gaps found

Ordered by severity. Each is a place where the backend does not do what canon says the protocol
requires — these are correctness issues, not missing UI.

### 3.1 Sync completion is inferred in the app layer, not known by the backend

**Severity: high.** This is the defect behind the broken progress bar.

I originally framed this as "the count is never persisted". That was wrong, and the correction is the
interesting part: **the table and the columns already exist, and something does write them — but the
writer is `OnboardingSessionController`, i.e. the UI layer, and it is estimating.**

`history_sync_state` already has `total_chunks`, `last_chunk_order`, `recent_completed`,
`latest_progress`. `HistorySyncCoordinator` (the backend) never touches it — grep for
`UpsertHistorySyncProgressStateAsync` finds call sites only in `OnboardingSessionController.cs`
(`:1184, :1208, :1240, :1415`). The coordinator's entire public surface is four `Process*Async`
methods that return a batch; it has no completion notion at all.

So the arithmetic lives in `OnboardingSessionController.cs:1214-1229`:

```csharp
totalChunks = prog >= 100
    ? (int)co
    : Math.Max(totalChunks, (int)Math.Ceiling(co / (prog / 100.0)));
...
bool recentDone = latestPct >= 100;
```

That `Math.Ceiling(co / (prog / 100.0))` is a **back-fitted linear estimate** from two samples. Canon
does not do this. Canon records an authoritative terminal value the moment it sees the last RECENT
chunk (`WAWebHandleHistorySyncNotification`):

```js
if (N.syncType === RECENT && progress === 100) {
    yield setChunkCountForEndOfRecentHistorySync(N.chunkOrder ?? 1);
    updateHistorySyncProgressModel();
}
```

and compares against it (`WAWebGetHistorySyncProgress`):

```js
(syncType === FULL || (syncType === RECENT && chunkOrder === n)) && (t = 100)
```

Canon additionally keeps an **estimated** count as a separate, clearly-weaker key
(`ESTIMATED_HISTORY_SYNC_CHUNK_COUNT_FOR_END_OF_RECENT_SYNC`), and its getter returns `?? 0` rather
than inventing a number. We have one column used for both purposes, so an estimate is
indistinguishable from a fact once written.

Consequences: progress can stall below 100 (estimate overshoots), or claim 100 early (estimate
undershoots); the value is unverifiable after the fact; and any non-UI consumer — the CLI, a future
headless mode, a second session — has no way to ask "is sync done?" because the answer only exists as
a side effect of the desktop view being constructed.

**Fix:** move the arithmetic into the backend, where the notification already arrives.
1. Add `end_of_recent_chunk_count` and `estimated_end_of_recent_chunk_count` columns, both default 0.
2. In `HistorySyncCoordinator.ApplyDownloadedPayloadAsync`, when
   `syncType == Recent && progress == 100`, write `chunkOrder ?? 1` to the authoritative column;
   otherwise write the linear estimate only to the estimated column.
3. Expose `IsComplete = syncType == Full || (syncType == Recent && chunkOrder == endOfRecentCount)`,
   and a `GetProgressAsync()` on the coordinator so completion is a backend query.
4. Delete `:1214-1229` from the controller; have it consume the backend value.

This is the difference between "we computed a number that looks like progress" and "the server told us
where the end is".

### 3.2 Delivery-state vocabulary is incomplete — `inactive` and the `-N` failure range are unhandled

**Severity: high.** Silent data loss on the receipt path.

What is verified versus what is inferred, so this can be argued with:

- **Verified:** `inactive` appears nowhere in `src/` (grep, zero matches). `ReceiptStanza` has no
  constant for it. The `switch` default is `_ => null`, so an unrecognised receipt is dropped with no
  log, no metric, no event.
- **Verified:** `MessageStatus` has no slot for any of the `-6…-2` failure states.
- **Inferred:** which of those states actually reach us in practice. I have not exercised a live
  `inactive` receipt. The gap is real either way, because the *dropping is silent*.

The switch (`MessageReceiver.cs:186-196`):

```csharp
MessageStatus? updatedStatus = parsed.Type switch
{
    ReceiptStanza.TypeRead   => group ? DeliveryAck : Read,
    ReceiptStanza.TypePlayed => group ? DeliveryAck : Played,
    "" or "delivery" or "sender" => DeliveryAck,
    _ => null            // <-- everything else silently dropped
};
```

Canon's vocabulary (`WAWebAck`, read verbatim) is wider on both ends:

```js
ACK = { INACTIVE:-6, CONTENT_UNUPLOADABLE:-5, CONTENT_TOO_BIG:-4, CONTENT_GONE:-3,
        EXPIRED:-2, FAILED:-1, CLOCK:0, SENT:1, RECEIVED:2, READ:3, PLAYED:4, PEER:5 }
ACK_STRING = { SENDER:"sender", DELIVERY:"delivery", READ:"read", PLAYED:"played",
               INACTIVE:"inactive", READ_SELF:"read-self", PLAYED_SELF:"played-self" }
```

We cover seven of eight `ACK_STRING` values (`read-self`/`played-self` are handled on the branch
above) and **none** of the six negative `ACK` states. A receipt reporting `inactive` — the recipient's
device saying it will never display the message — is indistinguishable from a receipt we didn't
understand.

`SendMessageResult` confirms the collapse at the other end:

```csharp
public sealed record SendMessageResult(string MessageId, string ChatJid, int TargetDeviceCount,
                                       string? Phash, bool AckReceived = false);
```

A single `bool` where the protocol distinguishes sent / delivered / read / played / failed / expired.

Consequence: messages the recipient's device explicitly told us it will never show (`inactive`) look
identical to messages still in flight, and every failure code (−1…−6) is discarded. Ticks can be
wrong in the "looks pending forever" direction.

**Fix:** add `TypeInactive = "inactive"` to `ReceiptStanza`, map it (and the `-N` range) onto the
status enum, and replace `_ => null` with an explicit `unknown` case that is *reported* rather than
swallowed — so an unrecognised receipt is visible instead of silent. Carry the value through
`SendMessageResult` in place of the `bool`.

### 3.3 `MessageStatus` shifts the canon scale below `read`, and has no failure slots

**Severity: medium.** Latent — it will bite as soon as anything trusts the integers.

`HistorySyncModels.cs:17-26`:

```csharp
Unknown = -1, Error = 0, Pending = 1, ServerAck = 2, DeliveryAck = 3, Read = 4, Played = 5
```

Canon `WAWebAck`: `FAILED = -1, CLOCK = 0, SENT = 1, RECEIVED = 2, READ = 3, PLAYED = 4, PEER = 5`
(plus `INACTIVE:-6 … EXPIRED:-2` below `FAILED`).

Three concrete mismatches:

| State | Ours | Canon | Problem |
| --- | --- | --- | --- |
| failure | `-1` (`Unknown`) | `-1` (`FAILED`) | our `-1` means "we don't know", canon's means "it failed" |
| clock/sent | `0` (`Error`) | `0` (`CLOCK`) | a valid in-flight state is labelled an error |
| read | `4` | `3` | off by one from here up |
| played | `5` | `4` | off by one |
| peer | — | `5` | no slot |
| inactive…expired | — | `-6…-2` | no slots |

`Unknown = -1` colliding with canon's `FAILED = -1` is the worst of these: it makes "unknown" and
"failed" the same persisted value. The `status` column is written to SQLite, so this is not purely
cosmetic — any future interop, dump analysis, or direct wire cast misreports.

**Fix:** align to the wire values, keep `Unknown` clearly outside the wire range (e.g. `int.MinValue`
or a separate nullable), and add slots for the `-6…-2` failure band.

### 3.4 Message ordering has no `serverId` — timeline order is timestamp-only

**Severity: medium.** Blocks correct timeline paging.

Canon `WAWebChatMsgsCollectionComparator`:

```js
function e(e, t) { return e.serverId == null || t.serverId == null ? 0 : e.serverId - t.serverId; }
```

Messages order by server-assigned sequence number, and the comparator deliberately returns 0 when
either side lacks one — locally-queued messages must not reorder the list.

`MessageRecord` (`HistorySyncModels.cs`) has **no `serverId` field**, the `messages` table has no
`server_id` column (grep: zero matches), and `IMessageHistoryStore.GetMessagesAsync` takes a
`beforeTimestamp` cursor with `ORDER BY timestamp DESC, id DESC`.

Consequence: a page boundary landing inside a group of messages sharing a timestamp drops the
remainder of that group on the next page. Duplicate or missing messages at scroll boundaries.

**Fix:** add `server_id` to `MessageRecord` and the schema, order by it with the null-returns-0 rule,
and page by `(anchor, direction)` instead of `beforeTimestamp`.

### 3.5 Group `read`/`played` receipts are downgraded to `DeliveryAck`

**Severity: medium.** Loses real state.

`MessageReceiver.cs:186-196`:

```csharp
ReceiptStanza.TypeRead => receiptChatJid.EndsWith("@g.us") ? MessageStatus.DeliveryAck : MessageStatus.Read,
ReceiptStanza.TypePlayed => receiptChatJid.EndsWith("@g.us") ? MessageStatus.DeliveryAck : MessageStatus.Played,
```

Canon keeps `read` and `played` distinct regardless of chat type; only the *aggregation display*
differs for groups. "Everyone read it" cannot be represented.

### 3.6 `KeepaliveWatchdog` loop has no test

**Severity: low.** The decision logic (`ConnectionHealth`) is well covered; the async loop that
drives it — interval selection, `_isConnected` bail-out, generation-scoped reconnect, disposal —
has no test and is the only Api file with no type mentioned in any test.

---

## 4. Deliberately not counted as gaps

Recording these so they don't get re-litigated:

- **Desktop uses 21 of 407 Api methods, 81 of 90 Api types.** Expected — the UI is at the sidebar.
  When the conversation view lands, `ActiveMessageSender` and `ActiveMessageReceiver` are already
  exposed. This is latent capacity, not dead code.
- **Calls/status/conversation views missing.** Plan, not defect.
- **No `serverId` in `ChatSummary`; `Pinned` is a `bool` not a pin timestamp.** Real divergences
  (§1.4 of `PHASE12_PLAN.md`), but they are *ordering/presentation* semantics. They matter when the
  chat list is finished, and they are already tracked there.
- **12 `Package.Current` / `ApplicationData` absences in the app layer.** Unpackaged app
  (`WindowsPackageType=None`) — deliberate. Not a backend issue.

---

## 5. Suggested order

The three protocol gaps (3.1, 3.2, 3.3) are independent of any UI and each is small, testable, and
sits underneath everything else. Doing them first means the conversation view can be built on a
backend that already reports completion and delivery correctly, rather than debugging both at once.

| # | Gap | Why first |
| --- | --- | --- |
| 1 | **3.2 + 3.3** receipt vocabulary + status scale | One coherent change to the same enum and the same parse site; unblocks every tick |
| 2 | **3.1** move sync arithmetic into the backend | Removes a UI-layer guess, unblocks CLI/headless, fixes the broken progress bar with a citable rule |
| 3 | **3.4** `serverId` ordering | Needs a migration; do it before the timeline view exists, not after |
| 4 | **3.5** group receipt fidelity | Small, isolated, reversible |
| 5 | **3.6** keepalive loop test | Cheap insurance on a reconnect path that is hard to exercise manually |

Gaps 3.1 and 3.4 involve schema changes. Both are additive (`ALTER TABLE` for
`end_of_recent_chunk_count`, `estimated_end_of_recent_chunk_count`, and `messages.server_id`), so they
fit the existing 22-`ALTER` pattern and need no data rewrite.

Worth noting on §3.1: it is the one gap that is **architectural rather than a missing field**. The
protocol knowledge already arrived at the backend; the buyer for it is in the UI. Fixing it means
moving code, not only adding it — and it is the single change that most reduces the amount of
protocol semantics the view layer has to keep re-deriving.

---

## 6. Reproducing this

```powershell
dotnet build WhatsApp.sln -v m          # 0/0
dotnet test  WhatsApp.sln --no-build    # 393/393

# surface + coverage maps used above
python tools\backend_surface_audit.py
python tools\api_coverage_map.py
python tools\test_distribution.py
python tools\event_emission_audit.py
python tools\backend_interface_audit.py
```

Canon references resolve against `C:\Users\bhavy\waweb_src\modules\` — see that tree's `STATUS.md`.
