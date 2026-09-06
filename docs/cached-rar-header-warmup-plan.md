# Cached RAR header preparation during full verification

Status: feasibility review and implementation plan, 2026-09-06. Not implemented,
built or deployed. Based on the current checkout, including its existing local
changes. This plan does not change AIO polling or skip initial archive probes.

## Outcome and limits

Feasible as an optional optimization: use the remaining full-verification wait
to compute an exact archive map from downloaded prefixes. Adopt it only if the
complete map is ready when verification succeeds. Otherwise retain the existing
lazy representation and fallback. Full checking of the existing required article
population, normal persistence and completed-history publication remain intact.

The initial delivery must cover both unencrypted and supported encrypted lazy
RARs, including RAR3/RAR5 encrypted headers. An unencrypted-only delivery is not
useful for the user's workload. Cooperative key-derivation cancellation and
ciphertext-length validation are therefore part of the implementation, not a
follow-on. Individual archives whose prefixes are insufficient still retain the
existing lazy path; supporting encryption does not guarantee a warmup hit for
every release.

## Findings that determine the design

- `LazyRarProcessor.Result` already holds the first exact part, pending parts,
  cached prefixes, archive member path and expected media size.
- `LazyRarResolver.DoResolveAsync` parses a memory prefix but falls back to
  Usenet. Even successful prefix parsing calls `RarVolumeBounds`, which may read
  the final article's yEnc headers. The resolver also uses cancellation-detached
  shared tasks and asynchronous blob writes. Do not call it from queue warmup.
- The lazy result exists before full verification starts. Verification sometimes
  overlaps file processors and sometimes starts afterward. Launch the first
  experiment after all processor work and any deferred `StartHealthCheck`, just
  before the existing health await. Skip when health is absent or already done.
- `RarAggregator.ProcessLazyArchive` currently stores the first part plus pending
  parts. Existing multipart metadata can instead store all exact parts, empty
  pending parts and `IsLazy=false`; no database migration is inherently needed.
- `DavMultipartFileStream` fixes its length at construction. Pending estimates
  are adjusted to declared media size. Substituting only some exact parts could
  change that length. Do not adopt partial maps in the first increment.

## First increment

### Pure cached-prefix helper

Proposed `CachedRarHeaderParser` receives prefix bytes, the archive member path,
segment IDs, stored volume bounds and archive-scoped password/key-derivation
context where needed. It creates its own read-only memory stream
and uses the existing `RarUtil` continuation-header logic. Accept no NNTP client,
arbitrary stream factory, EF context, BlobStore or live resolver.

Return an exact `FilePart` or a typed reason to retain lazy resolution. Check
nonnegative start, positive payload size, checked arithmetic and containment in
stored volume bounds. Never call the network-capable bounds repair helper.
Insufficient or unsupported cached evidence declines the optimization; preserve
cancellation separately. Unexpected warmup errors must be observed without
replacing the actual health outcome.

Share parsing with the existing resolver where practical while preserving its
authoritative network/bounds fallback. This is code reuse, not a change to what
ordinary playback accepts or how it recovers.

### Private complete-map construction

Eligibility: fresh lazy result, valid first part, nonempty segment lists,
positive stored bounds and prefixes for all pending parts. Include passworded
archives with plaintext headers, encrypted headers, and supported encrypted
payloads. Reuse existing archive password/AES metadata rather than changing
password discovery or deriving payload keys speculatively a second time.

Walk pending parts in their established order, one at a time. Preserve segment
IDs and backing ranges; derive payload ranges from actual headers. Stop on the
first unusable prefix. Validate the first part. For plaintext media, require
the checked sum of payload sizes to equal `TotalFileSize`. For encrypted media,
validate the exact packed length, AES block alignment and decoded-length
relationship against the existing supported format semantics and fixtures;
packed length must not be equated with decoded `TotalFileSize`. Do not clamp,
pad or change advertised media length to force a match.

Build a queue-owned immutable snapshot. Never mutate original pending arrays,
EF entities or data being serialized. If using mutable DTOs, copy arrays/ranges
and transfer exclusive ownership before aggregation.

### Scheduling and cancellation

Use one speculative CPU worker globally, independent of NNTP connection limits.
Try admission without queuing; if busy, skip the optimization. Dispatch parsing
off the queue continuation because memory-stream async reads can complete
synchronously. Launch only during the remaining full-health interval.

Preserve `articlesToCheck`, provider qualification, connection settings and the
existing health await. The operation owns its task, cancellation source and a
small synchronized result slot. After health succeeds, atomically seal the slot
and take a complete validated map if already available. Do not await unfinished
parsing. Cancel it; late results cannot publish or mutate imported metadata.
On health failure or caller cancellation, seal/discard and cancel, preserving the
original outcome.

Check cancellation between headers/volumes and at stream reads. Observe all task
faults; retain the worker permit until work actually exits. Do not dispose token
resources still used by an active worker. This bounds concurrent work, not CPU
interference or instantaneous abort inside every library instruction.

### Normal import persistence

Add an optional complete mapping to the transient processor result, or pass a
separate queue-owned outcome to `RarAggregator`. Set it only after health success.

- Ready: persist all exact `FileParts`, empty `PendingParts`, `IsLazy=false`.
- Otherwise: persist the unchanged first part and pending metadata.

Retain identity rules, names, sizes, release metadata and health semantics. Do
not infer health from header success or change unrelated lazy-import health
bookkeeping. Use the existing blob writes and completion transaction. Warmup
never writes a blob or publishes a manifest itself.

## Required encrypted support

Encrypted archives may benefit more: `DatabaseStoreMultipartFile` resolves all
pending parts before opening an AES stream. That establishes valid packed length
and must remain for fallbacks.

Complete these steps before delivering the optimization:

1. Propagate cooperative cancellation into RAR3/RAR5 key derivation and the
   header-reader/crypto call chain. Check between bounded iteration chunks and
   around synchronous hash operations; this cannot preempt an individual crypto
   call, so measure cancellation latency and memory bounds.
   A token passed to `Task.Run` does not interrupt an active KDF loop.
2. Make interrupted derivations exception-safe: cancellation must not leave a
   reusable cache entry associated with another password/salt/work factor. Reuse
   derived material within one archive operation only, preserve one-worker
   admission, and release sensitive scratch data. No global password cache.
3. Validate ciphertext totals, block alignment and decoded length using the
   existing AES representation. Never compare ciphertext sum directly with
   decoded `TotalFileSize`. Cover wrong passwords, changed salts and parameters.
4. Retain complete-map-only adoption and the same health/publication boundary.

The current RAR3/RAR5 KDF loops and derivation under cache locks are not promptly
cancellable. Stream cancellation alone does not solve that. Make the vendor
changes narrowly: preserve derivation outputs, archive compatibility and ordinary
reader behavior, with existing callers retaining their normal default token.
Encrypted support is feasible additional backend/vendor work, not a one-line
eligibility change.

## Implementation units

- New cached-prefix parser and queue warmup coordinator.
- `LazyRarResolver.cs` / `RarUtil.cs`: narrowly shared parsing, unchanged fallback.
- `LazyRarProcessor.cs`: optional transient exact-map result.
- `QueueItemProcessor.cs`: opportunistic start, success snapshot and cleanup.
- `RarAggregator.cs`: complete mapping or original lazy representation.
- Vendor RAR header/crypto call chain and derivation caches: cancellation,
  exception-safe cache publication and operation-scoped key reuse.
- Focused parser, orchestration, persistence and byte-range tests.

Implementation can proceed in small tested steps, but initial delivery includes
encrypted support. Keep initial probe skipping, PAR2 trust changes, network
prefetching, partial mapping and AIO changes outside this task.

## Validation before delivery

Existing resolver tests mostly cover coalescing. Multipart blob tests cover
prefix round-trip/backward compatibility. Add real RAR4/RAR5 continuation-prefix
fixtures containing generated test bytes; do not depend on production media.

| Case | Required result |
| --- | --- |
| Complete valid cached map | Identical size and bytes at start, every volume boundary, tail and after reload. |
| Short/absent/oversized prefix, missing member, invalid bounds or total | Original lazy metadata and fallback; no warmup NNTP reads. |
| Missing required article in a middle volume | Health still fails; no completed history or manifest. |
| Mapping finishes before health | Map remains private until health succeeds. |
| Health finishes first, fails or is cancelled | No map wait, partial adoption, late mutation or persistence. |
| Concurrent jobs / busy worker | One global worker maximum; normal health/import continue. |
| Valid RAR3/RAR5 encrypted headers/payload | Exact map applied when ready; identical decrypted start, boundary, unaligned-seek and tail bytes. |
| Wrong password, incomplete encrypted prefix, invalid cipher bounds | Retain existing fallback without weakening health or publishing speculative bytes. |
| Cancellation during derivation; retry with same/different salt | Prompt cooperative exit, no poisoned cache or partial derived material; identical successful derivation output. |
| Previously persisted lazy file | Resolves normally without migration or eager rewrite. |

Use controllable tasks/barriers for races rather than timing-sensitive sleeps.
Verify the exact required-message-ID sequence/multiset is unchanged. Recording
NNTP fakes should prove that sufficient prefixes add no article reads and
insufficient stored bounds cannot trigger a speculative fetch.

Run focused backend tests during implementation, then the backend suite and
applicable repository delivery checks. No tests/builds run for this plan alone.

## Measurement and acceptance

Use a narrow internal off/on switch for paired experiments; no new settings page
initially. Record eligibility/skip reason, wall/CPU time, prefixes attempted,
complete map ready/applied, health finish, committed completion, stream-open time,
first byte and immediate tail-range completion. Do not log prefixes or secrets.

Compare identical NZBs, providers, cache state and client requests with the
switch off/on. Measure health duration and total request-to-first-frame too: a
smaller post-green interval is not sufficient if CPU competition delays green.
Accept only measured improvement with unchanged verification and byte correctness.
No gain is expected for direct MKVs, non-lazy archives, insufficient prefixes,
or verification that finishes before a complete map is ready.
