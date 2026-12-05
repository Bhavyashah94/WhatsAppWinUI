# Canon Diff — partial, 24 of a planned ~420 findings

**Status: INCOMPLETE.** 140 files were reviewed and ~419 findings produced, but the workflow result
was truncated by the tool layer and only **24 findings survived**. Those 24 are recorded here because
two of them are severity `BREAK`. The remaining ~395 are lost and must be regenerated.

The raw recovered data is in [canon_audit_recovered.json](../tools/canon_audit_recovered.json).

---

## 1. The two `BREAK` findings

These are security/correctness defects on a normal path, not cosmetic.

### 1.1 DSM unwrap merge precedence is inverted — `MessageFraming.cs`

`[C]` `WAWebDeviceSentMessageProtoUtils__3623e075.js` builds the merged context by resolving **each
field explicitly**:

```js
var R = babelHelpers.extends({}, S.messageContextInfo, {
  messageSecret: ... ?? e.messageContextInfo.messageSecret,
  limitSharingV2: e.messageContextInfo.limitSharingV2,   // <- outer wins, unconditionally
  threadId: (m = S.messageContextInfo.threadId) != null ? m : e.messageContextInfo.threadId ?? [],
  ...
})
```

`[R]` `MessageFraming.cs:93-104` instead clones the outer context and merges the inner into it:

```csharp
MessageContextInfo merged = outerCtx.Clone();
if (unwrapped.MessageContextInfo is { } innerCtx) {
    if (innerCtx.ThreadId.Count > 0) { merged.ThreadId.Clear(); }
    merged.MergeFrom(innerCtx);
}
```

Two inversions:

- **`threadId`** — canon prefers the *inner* value with outer as fallback. We clear the outer and
  append the inner's repeated elements, which yields outer+inner **concatenation** rather than
  "inner, else outer". `threadId` drives reply threading.
- **`limitSharingV2`** — canon takes the *outer* value outright. Protobuf `MergeFrom` merges the
  two message-typed submessages field-by-field instead, so an inner LimitSharing setting can leak
  through where canon would discard it. This is the ACP2 / limit-sharing carrier.

Also, canon emits a context with exactly seven keys, dropping every other outer field. Our clone
retains all of them (`botMessageSecret`, `teeBotMetadata`, `reportingTokenVersion`, …), so the two
implementations produce different `MessageContextInfo` for the same input.

### 1.2 Missing proto-presence checks let malformed certificates verify — `NoiseCertVerifier.cs`

`[C]` `WAVerifyChainCertificateWA6__17906576.js` rejects absent fields **before** any signature check:

```js
if (a == null) return ...makeError("invalid-certificate");   // issuer_serial
if (u == null) return ...makeError("invalid-certificate");   // serial
```

`[R]` `NoiseCertVerifier.cs:58` and `:82` read only the **value**:

```csharp
if (intermediateDetails.IssuerSerial != RootIssuerSerial)      // :58
if (leafDetails.IssuerSerial != intermediateDetails.Serial)    // :82
```

`whatsapp.proto` declares these as proto2 `optional uint32`, so an absent field deserialises to `0`.
Because `RootIssuerSerial` is `0`, a certificate that omits `issuer_serial` entirely satisfies
`0 != 0` — false — and passes. Same hole for `serial`: an intermediate without one yields `0`, and a
leaf whose `issuerSerial` is also absent then matches `0 == 0`.

Net: **we accept a malformed chain that canon aborts.** This is weaker authentication than the
reference on the normal cert-verification path. Fix is to gate both reads on `HasIssuerSerial` /
`HasSerial`.

---

## 2. Remaining recovered findings

### Binary / WAP

| File | Tag | Finding |
| --- | --- | --- |
| `Binary/TokenDictionary.cs` | OK | All five token tables byte-identical to `WAWapDict` (single-byte 235 vs our 236 with `''` at index 0 — arithmetically identical) |
| `Binary/BinaryDecoder.cs` | GAP | Accepts tag `0` and `240..244`; canon throws `Unable to decode WAP buffer`. A `0x00` token decodes as empty string, shifting every following length |
| `Binary/BinaryDecoder.cs` | DIVERGE | Content stays a string; canon normalises to UTF-8 bytes immediately, so re-encode emits BINARY_x not tokens |
| `Binary/BinaryEncoder.cs` | DIVERGE | `WriteString` does JID detection; canon only routes `WapJid` instances through `re()`. A ≤48-char string that parses as a JID is silently re-encoded as JID_PAIR |
| `Binary/BinaryEncoder.cs` | DIVERGE | Interop JID with integrator 0 takes JID_PAIR here, INTEROP_JID in canon |
| `Binary/BinaryEncoder.cs` | OK | List and binary size tiers match exactly, incl. `1<<20` boundary and 20-bit big-endian split |
| `Binary/BinaryPacker.cs` | DIVERGE | `CompressZlib` emits zlib (78 9C); canon's only deflater is `fflate.Gzip` (1F 8B). Inbound safe (`decompressSync` auto-detects). Latent — no live caller |
| `Binary/BinaryPacker.cs` | OK | Format-byte dispatch matches (`& 2` flag) |
| `Binary/BinaryUtil.cs` | OK | Pure pass-through facade, unreferenced by `src/` |
| `Binary/Node.cs` | DIVERGE | `Attrs` is a `Dictionary`; order is an implementation detail. Canon's `Object.keys` order is contractual. Also canon's `DROP_ATTR` filter has no equivalent |
| `Binary/Stanzas/StanzaBuilder.cs` | OK | `ServerPn` encodes identically to canon's `S_WHATSAPP_NET` sentinel |
| `Binary/Framing.cs` | OK | 3-byte big-endian prefix and `>= 1<<24` ceiling match |

### Noise / transport

| File | Tag | Finding |
| --- | --- | --- |
| `Noise/NoiseCertVerifier.cs` | **BREAK** | — see §1.2 — |
| `Noise/NoiseCertVerifier.cs` | DIVERGE | Signature length is a hard 64-byte precondition in canon (`ensureSize`); here it's a verify-false side effect, so "malformed cert" and "bad signature" are indistinguishable |
| `Noise/NoiseCertVerifier.cs` | OK | Root key bytes, `RootIssuerSerial = 0`, and absence of validity-window enforcement all match |
| `Noise/NoiseFrameCodec.cs` | OK | `ED 00 01` magic + 3-byte length + `WA 06 03` prologue byte-identical |
| `Noise/NoiseFrameCodec.cs` | DIVERGE | Frame-size guard measures ciphertext (+16 tag) here, plaintext in canon. Boundary differs in `[2^24-16, 2^24-1]` |
| `Noise/NoiseFrameCodec.cs` | EXTRA | `ReadLength24` max-size throw is unreachable (3 bytes can't reach `1<<24`); canon has no inbound bound |
| `Noise/NoiseFrameCodec.cs` | DIVERGE | Read counter committed only after GCM success; canon burns the nonce on arrival. A failed frame desyncs us permanently instead of advancing |
| `Noise/NoiseFrameCodec.cs` | EXTRA | Encoder poisoning has no canon analogue — canon silently drops sends while draining |
| `Noise/NoiseState.cs` | OK | Shared counter, `mixIntoKey` reset, split derivation, pattern padding all match (measured: XX/IK are 32 bytes → identity branch; XXfallback 36 → hash branch, same as canon) |

### Crypto

| File | Tag | Finding |
| --- | --- | --- |
| `Crypto/MessageFraming.cs` | **BREAK** | — see §1.1 — |
| `Crypto/MessageFraming.cs` | DIVERGE | `UnpadMessage` rejects non-uniform padding; canon's `unpadPkcs7` is length-driven only. We reject messages WA Web accepts |
| `Crypto/MessageFraming.cs` | OK | phashV2 formatting, ordinal sort, 6-byte truncation, `2:` prefix, base64-strip all match |

---

## 3. What is still missing

The 140 reviewed files break down as ~24 recovered + ~395 lost. Fully unrepresented domains:

- `AppState/*` + `SyncdCoordinator` + `ChatActionsClient` (LTHash, collection/action names)
- `MessageSender` (fanout, message-type coverage, receipt vocabulary)
- `MessageReceiver` (receipt switch vs `ACK_STRING`, offline batching, retry reasons)
- `MediaCipher` / `MediaTransferClient` (HKDF info strings per media type)
- `HistorySync*` (every persisted key, every completion rule)
- Groups, communities, calling, status, newsletter, business, bot
- `Sqlite*` (object-store parity, `serverId` absence)
- `Usync` / `Mex` / `PreKey` / `ClientPayloadFactory`

## 4. Regenerating this without repeating the cost

The truncation was the whole problem: agents returned findings as tool output, and the transport
capped it. The fix is non-negotiable — **every agent writes its own JSON file to
`tools/canon_audit/<group>.json` and returns only a one-line summary.**

`tools/mechanical_diff.py` runs a zero-token literal diff and already works; it is noisy with the
locale/vendor filter but the filter is in place. Run it first, then spend model tokens only on files
it flags.

```powershell
python tools\mechanical_diff.py
```
