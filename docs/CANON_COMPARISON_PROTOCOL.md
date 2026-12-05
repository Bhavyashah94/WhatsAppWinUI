# Canon Comparison Protocol

Rules for the exhaustive comparison. Every source file gets the same treatment, and every finding
must be reproducible.

## The unit of work

One source file ↔ its canon counterpart(s). Not "the backend" vs "canon". Per file, four questions:

1. **Does the counterpart exist in canon?** If canon has no equivalent, that is itself a finding
   (invented surface) — or a legitimate local concern (storage, transport).
2. **What does canon do that we do not?** Named behaviours, cited by module + function.
3. **What do we do that canon does not?** Divergence, and whether it is justified.
4. **Where do constants disagree?** Numbers and string literals are the cheapest hard evidence.

## Evidence standard

Every finding must carry one of:

- `[M]` measured — a command output, a grep count, a test result.
- `[C]` cited — canon module name + the verbatim expression.
- `[R]` read — line-level reading of our file, with line numbers.

A finding with none of these is speculation and must be labelled as such or dropped.

## Severity scale

| Tag | Meaning |
| --- | --- |
| `BREAK` | Produces wrong behaviour or data loss on a normal path |
| `GAP` | Canon behaviour missing; a path exists but is incomplete |
| `DIVERGE` | We do something differently; may be intentional — must be adjudicated |
| `EXTRA` | We have surface canon lacks; check it is justified |
| `OK` | Compared, materially aligned |

## Constant triage (mechanical, high yield)

Canon's minified but *format-preserved* source keeps numeric constants and string literals intact.
So for each file we extract:
- numeric literals (excluding 0/1/2 and obvious loop indices)
- protocol string literals (tags, attribute names, namespaces, error codes)

and diff them against canon. A constant present in canon but absent in ours is either an unhandled
case or an excuse to justify. This finds the `inactive`-class of bug at scale.

## What is explicitly in scope

All 157 files under `src/`:
- `WhatsApp.Api` (47)
- `WhatsApp.Protocol` (88)
- `WhatsApp.Storage.Sqlite` (10)
- `WhatsApp.Transport` (3)
- `WhatsApp.Calling` (8)
- `WhatsApp.WaProto` (1)

## What is out of scope

- `apps/` — UI in progress by design.
- Test files, except where a test asserts behaviour contradicted by canon.
- Generated code (`*.g.cs`, `whatsapp.pb.*`).

## Output

`docs/CANON_DIFF.md` — one section per file, findings tagged, ordered by severity. Plus a summary
table at the top so the shape is visible without reading 157 sections.
