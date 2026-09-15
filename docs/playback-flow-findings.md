# Playback flow findings and discussion

Created: 2026-09-12. Last updated: 2026-09-15.

This is the working record for our review of NZB intake, parsing, probing,
preparation, full health verification, and the delay until playback is ready.
Findings describe the current worktree, including existing local changes.
They are based on source inspection, not a live playback benchmark.

Keep finding numbers stable as we discuss them. Update each finding's evidence,
status, decision, and next action in place, and record material changes in the
discussion log. Discussion does not by itself mean a proposed change has been
implemented or validated.

Statuses: Open, Investigating, Agreed, In progress, Implemented, Validated,
Deferred, or Dismissed. Proposed priorities and remedies remain open to discussion.

## Finding tracker

| ID | Finding | Priority | Status | Decision |
| --- | --- | --- | --- | --- |
| 1 | Profile stall failover cancels progressing jobs | High | Validated | Track actual progress; remove unconditional candidate ceiling; retain total deadline |
| 2 | Failed preparation leaves sibling work running | High | Validated | Cancel and drain processor groups, including nested 7z probes |
| 3 | Encrypted lazy RAR resolves remaining parts after health | Medium | Implemented | Validated volume ranges survive interrupted warmup; resolver phase/KDF diagnostics added; live latency comparison pending |
| 4 | Preparation repeats metadata reads | Medium | Implemented | RAR prefix reuse plus complete PAR2 index reuse, bounded unused-body reads and cancellation |
| 5 | Split MKV size discovery is serial | Medium | Implemented | Bounded missing-size probes use the queue connection budget; ordered results and sibling cleanup retained |
| 6 | Health repeats samples and undersizes batches | Medium | Dismissed | User considers this unnecessary; no change planned |
| 7 | Completion polling repeats global history work | Medium | Implemented | Single-job query cleanup implemented; notification-based polling replacement deferred |
| 8 | Backup housekeeping blocks admission; XML is scanned twice | Medium / low | Deferred | Measure impact before revisiting; no change planned now |

## Current flow and boundaries

The main queue path is URL fetch or upload → durable NZB storage → optional
backup and segment-byte scan → queue admission/wait → NZB parse → optional
provider qualification → first-article probes → PAR2 descriptors → archive/file
preparation → health connection warmup/priming → full STAT verification → mount
and metadata persistence → committed completion → client detection/file selection
→ media request → stream open/remaining archive resolution → first response bytes
→ player buffering and first frame.

Qualification can run before preparation when retained files are identifiable;
otherwise it can run within the later health phase. Dedicated health connections
warm during earlier work. Cached RAR-header parsing can overlap full health.
Built-in profile playback can also fetch and sample-check candidates before
submitting a selected NZB to the queue.

The queue processes one job at a time through preparation, health, and publication.
Whole-job concurrency would need a shared provider budget: preparation and health
are deliberately separated where their provider work would compete.

Preserve full required-article verification as the completion gate for the
playback workflow under review. Proposed optimizations must preserve required
article coverage, mounted filenames and lengths, correct archive offsets, and
durable metadata before completed history is advertised. Existing category
settings determine when full health is required; this review does not change them.

## 1. Profile stall failover cancels progressing jobs

Status: Validated (regression tests). Decision: use observable forward progress during active
processing; retain the total playback deadline, but remove the unconditional
per-candidate ceiling.

The original loop watched only preparation percentage. Advancing full health
could appear stalled, and the five-second candidate ceiling could abort even
progressing jobs or jobs waiting behind another item.

Implemented on 2026-09-15:

- Native profile failover now observes preparation stages, health phases, raw
  verified-article progress, successful article counts, and downloaded bytes.
  Byte capture covers the whole queue job, including archive preparation.
- Raw health progress signals activity even below one displayed percentage point.
  Duplicate/regressing counts and percentages do not refresh the stall window.
- Queue waiting does not consume the stall window. Admission/readmission starts
  a fresh window, measured with the request's monotonic elapsed time.
- Removed the unconditional candidate ceiling and its UI control. Its old stored
  key remains accepted for compatibility but no longer controls failover. The
  configured total playback budget still bounds the request.
- An active job with no observed forward progress still takes the existing
  `CommitReason.Aborted` cleanup path. Reused jobs and external SAB/AIO submissions
  remain outside this native-candidate abort policy.

Evidence: [PlaybackStallTracker](../backend/Api/Controllers/Profiles/PlaybackStallTracker.cs),
[ProfilePlayController](../backend/Api/Controllers/Profiles/ProfilePlayController.cs),
[QueueManager](../backend/Queue/QueueManager.cs), and
[QueueHealthProgress](../backend/Queue/QueueHealthProgress.cs).

Regression coverage: `PlaybackStallTrackerTests` exercises health, raw counts,
bytes and articles progressing beyond five seconds, true idle stalls, queue
waiting/readmission, stage changes and regressing reports. `QueueHealthProgressTests`
checks sub-percentage progress, repeated reports and large-count arithmetic.
This is observable-work stall detection; it does not prove that every long CPU
or storage operation will produce progress within the configured window.

## 2. Failed preparation leaves sibling work running

Status: Validated (regression tests). Decision: give each bounded processor group a linked
cancellation lifetime, stop siblings on failure, and drain every started worker
before returning to job cleanup.

The original `WithConcurrencyAsync` scheduling could return on the first failed
processor while its siblings retained the original job token. Shared article
cache teardown and the next job could then overlap those abandoned reads.

Implemented on 2026-09-15:

- `QueueItemProcessor` constructs processors with their group's linked token and
  awaits `BoundedTaskGroup`. A failure, synchronous construction exception, or
  cancellation stops new work, cancels siblings, observes every worker, and
  preserves the first failure.
- The group waits for cleanup even on caller cancellation, before shared cache
  disposal or reuse of capacity by the next job. This relies on child operations
  honoring cancellation; there is deliberately no timeout that abandons them.
- 7z missing-size probes had a nested copy of the same problem. They now use the
  same lifetime rule, so draining an outer processor also drains its probes.
- Processor tasks now start inside their awaited failure-handling scope, after
  health scheduling setup. Existing provider concurrency limits are retained.

Evidence: [BoundedTaskGroup](../backend/Utils/BoundedTaskGroup.cs),
[QueueItemProcessor](../backend/Queue/QueueItemProcessor.cs), and
[SevenZipProcessor](../backend/Queue/FileProcessors/SevenZipProcessor.cs).

Regression coverage: `BoundedTaskGroupTests` covers sibling failure, delayed
cleanup, caller cancellation, suppressed queued work, synchronous failure and
bounded successful overlap/order. 7z integration coverage exercises the same
failure/cleanup boundary through real processor size discovery.

## 3. Encrypted lazy RAR resolves remaining parts after health

Status: Implemented. Decision: retain validated per-volume warmup results in a
bounded process-local cache and measure runtime resolution phases and KDF counts.
Live before/after latency confirmation remains pending.

Opening an encrypted lazy multipart file waits for resolution through the end
of the archive before returning its stream. Passworded header parsing is limited
to one concurrent operation. This can leave substantial work after completed health.

Before this change, cached-header warmup overlapped health and never waited for an unfinished
worker at the health boundary. It adopted a complete map only; otherwise it cancelled
the worker and discarded intermediate work. Old metadata, short health checks,
large archives, or insufficient cached prefixes can retain the startup fallback.

Discussion update — 2026-09-12: the user reports that adding cores did not
improve this delay. That is consistent with the code: runtime resolution caps
passworded header parsing at one operation per pass, regardless of configured
download concurrency. Cached warmup has one global worker and awaits each volume
in a sequential loop. Additional cores do not make either path parallel.

This does not rule out a CPU bottleneck: one busy thread can occupy a core while
aggregate CPU utilization remains low. Waiting for fallback Usenet reads or
storage also gains little from additional cores. The user's deployment, archive,
CPU allocation method, and phase timings have not been verified in this review.

Investigation update — 2026-09-15: unfinished warmup loses completed continuation
header parsing as well as its operation-scoped key-derivation caches. Runtime
resolution repeats that work with a separate cache. Successful retained-prefix
parsing normally requires no provider read when stored bounds contain the payload;
missing/short prefixes cause network fallback, and invalid bounds can cause a
last-article metadata repair. Serial parsing alone therefore does not identify
whether a particular delay is CPU or I/O.

The concrete reuse opportunity is private, validated per-volume header evidence
shared between warmup and runtime. Do not persist partial `FileParts` as if they
were a complete archive: the multipart stream fixes its packed length when it
opens, and AES requires validation of the complete ciphertext map first. No
runtime-resolution change was made during that investigation pass.

Starting warmup earlier, once the lazy RAR result is authoritative and health is
already running, is another candidate. It currently starts after the remaining
file processors. It cannot add health overlap where health is deliberately
deferred, and CPU competition may slow preparation; measure eligibility first.

The existing RAR3/RAR5 measurements in
[cached-rar-header-warmup-plan](cached-rar-header-warmup-plan.md) use three volumes,
in-memory providers and a fixed synthetic health interval; the fallback also
substitutes cached parsing for the real runtime resolver. They demonstrate that
completed warmup can remove repeated stream-open parsing, but do not explain
production startup delays.

Further investigation — 2026-09-15: the actual per-volume runtime resolver was
measured separately from the earlier warmup experiment. A standalone harness
invoked `LazyRarResolver.DoResolveAsync` with cached synthetic continuation
headers, fixed payload-encryption parameters and either shared or distinct outer
header salts. Its provider dependency was absent, so any network fallback would
fail. Every returned payload/volume range was checked. Fixture construction and
one warm-up walk per case were excluded; each case had two measured repetitions.

| Format | Cached continuation volumes | Header salts | Key derivations | Elapsed time, two runs |
| --- | --- | --- | --- | --- |
| RAR3 | 32 | Shared | 1 | 21.6–21.7 ms |
| RAR3 | 32 | Distinct | 32 | 840.9–847.0 ms |
| RAR3 | 128 | Shared | 1 | 26.9–35.2 ms |
| RAR3 | 128 | Distinct | 128 | 2,758.4–2,864.1 ms |
| RAR5 | 32 | Shared | 1 | 15.9–16.2 ms |
| RAR5 | 32 | Distinct | 32 | 478.9–491.7 ms |
| RAR5 | 128 | Shared | 1 | 20.8–21.6 ms |
| RAR5 | 128 | Distinct | 128 | 1,927.7–1,974.2 ms |

RAR5 used key-derivation exponent 15. On the distinct-salt 128-volume runs,
process CPU time closely matched wall time: approximately 2.76–2.86 seconds for
RAR3 and 1.92–1.97 seconds for RAR5. This reproduces multi-second serial CPU work
without provider I/O. Both key caches reuse only the most recent password/salt
identity (plus work factor for RAR5); distinct salts require fresh derivation.
Header-encryption salts and payload-encryption parameters are separate: payload
parameters stayed fixed throughout this experiment.

This supports the user's observation that allocating more cores did not help,
but does not identify the affected production archive's header salts or KDF work
factor. The harness excludes full request scheduling, persistence, payload reads,
and warmup handoff. It uses current Debug assemblies and two measured repetitions;
these numbers establish the mechanism, not deployment latency or an optimized
performance target. Source and exact results are retained locally at
`/tmp/rar-header-benchmark-20260915/Program.cs` and `results.txt`.

A filtered read of up to the latest 100,000 Unraid container log lines returned
197 stream-open events and 183 first-byte events between September 15 00:06 and
06:58 UTC. The separate stream-open events were 0–9 ms; their sample contains no
warmup or queue health-completion events and does not identify a slow encrypted
archive import. The slowest first-byte event took 9,830 ms, with 2 ms opening and
9,827 ms in its upstream read. That particular delay was after stream opening;
it must not be attributed to header parsing. No matching events were returned
for September 11–13. These retained logs therefore do not explain the earlier
core-allocation test. No runtime configuration or application container changed.

Implemented — 2026-09-15:

- Cached header parsing publishes each individually validated continuation range
  to a process-local cache. Completed ranges survive cancellation at the health
  boundary; unfinished workers are still cancelled and incomplete maps are never
  adopted as complete results.
- Playback checks this evidence before parsing/decrypting the same volume again.
  Process-keyed identities bind entries to the archive path/password, payload AES
  parameters, resolved ranges, ordered pending membership, volume position and
  cached header bytes. Mismatches, old metadata without prefixes, eviction and
  expiry fall back to existing resolution.
- The cache holds at most 8,192 numeric ranges and opaque keyed identities for
  two minutes. It retains no header bytes or archive-derived keys and changes no
  stored metadata format. A restart loses this optimization. Scope matching is
  deliberately conservative after a partial runtime commit; encrypted stream
  opening resolves the entire remaining map in one batch.
- Final encrypted-map commits validate every payload range and total packed
  length against the AES-padded decoded length before changing metadata. Full
  resolution still precedes encrypted stream construction.
- One `Lazy RAR resolution walk` summary reports reused volumes, cached-prefix
  attempts/time, network-header attempts/time, bounds-repair attempts/time and
  actual RAR3/RAR5 derivation counts. It includes initiating playback identifiers
  when available, caller outcome/time and shared-work lifetime. Stage timings are
  accumulated elapsed time, not CPU measurements; network timing excludes waiting
  for its concurrency gate. Warmup logs also include validated-prefix counts.
- Derived-key caches live until shared work drains, even when its initiating
  reader cancels. Diagnostics cannot turn a successful resolution into a failure.

Next diagnostic step: correlate these summaries with warmup ready/applied/skip,
stream-open and first-byte events for an affected archive. The earlier synthetic
benchmark establishes repeated serial KDF cost; it is not a measurement of this
change's deployed latency. More cores and a larger key dictionary alone cannot
remove the first derivation for every distinct salt. Earlier warmup scheduling
and greater parsing concurrency remain separate, unimplemented candidates.

Evidence:

- [DatabaseStoreMultipartFile](../backend/WebDav/DatabaseStoreMultipartFile.cs): `GetStreamAsync` resolves encrypted lazy files through `long.MaxValue`.
- [LazyRarResolver](../backend/Services/LazyRarResolver.cs): passworded resolution concurrency.
- [CachedRarHeaderWarmup](../backend/Services/CachedRarHeaderWarmup.cs): `CompleteAfterHealthAsync` and complete-result adoption in `Seal`.
- [CachedRarHeaderParser](../backend/Services/CachedRarHeaderParser.cs): sequential continuation-header loop in `BuildCompleteMapAsync`.

Regression coverage: RAR3/RAR5 interrupted warmup retains only validated volumes;
actual runtime resolution reuses them with zero repeated KDFs, parses the remaining
volume, and preserves decrypted bytes across volume boundaries and seeks. Tests
also cover changed archive identities, duplicate volumes at different positions,
expiry/capacity fallback, and invalid final totals leaving metadata untouched.
Live provider/player health-to-open and first-byte comparison remains required to
confirm the benefit on the user's affected archive.

## 4. Preparation repeats metadata reads

Status: Implemented. Decision: reuse retained RAR headers and complete PAR2 indexes;
bound unused PAR2 body reads and propagate cancellation.

Before this change, lazy RAR opened its first volume again to parse the initial file header, despite
retaining the first 16 KiB from preparation. First-segment probes bypass the job
cache. Without a usable shared cache entry, reopening causes another article
fetch and a full-article job-cache write before parsing can continue. The eager
RAR processor already tries the retained prefix first.

Implemented — 2026-09-15: lazy RAR now tries `First16KB` through
`LongSeekablePrefixStream` before opening the full volume. It accepts a parse only
when both the archive header and a non-directory file header are present. Missing
prefixes, incomplete header lists and non-cancellation parse failures fall back to
the existing full-stream parse. Cancellation propagates without starting fallback.
Both paths retain the same archive eligibility, AES metadata, exact first-volume
size discovery and payload containment/repair checks. Long positions remain
supported for headers describing large stored entries. This avoids reopening the
first article when the retained prefix is sufficient; required size probes remain.

Previously, PAR2 descriptor extraction reopened the selected file after probing
and allocated entire bodies even for ignored packet types. Packet reads also
omitted cancellation-token propagation.

PAR2 follow-up — 2026-09-15: when the retained bytes cover the exact selected
index length and start at file offset zero, descriptor extraction reads that
complete in-memory index. Partial prefixes retain the full-stream scan so later
descriptors cannot be silently missed. Exact size discovery remains required.
Packet lengths must be at least the 64-byte header, divisible by four, and fit
the remaining stream; descriptors require their 56-byte fixed fields before
allocation. Ignored bodies use at most a 64 KiB pooled read buffer on provider
streams. Only known memory/file streams use a cheap seek; arbitrary seekable
streams are drained sequentially to avoid adding provider position probes.
Cancellation now reaches every header/body/discard read and escapes the tolerant
malformed-packet handler. This does not introduce packet checksum validation.
Unused provider bodies still consume bandwidth when a full-stream scan is needed;
this change removes packet-sized allocations rather than claiming zero transfer.

Evidence:

- [LazyRarProcessor](../backend/Queue/FileProcessors/LazyRarProcessor.cs): first-volume stream opening.
- [RarProcessor](../backend/Queue/FileProcessors/RarProcessor.cs): existing retained-prefix parsing.
- [ArticleCachingNntpClient](../backend/Clients/Usenet/ArticleCachingNntpClient.cs): `FirstSegmentProbeClient` and full-article caching.
- [GetPar2FileDescriptorsStep](../backend/Queue/DeobfuscationSteps/2.GetPar2FileDescriptors/GetPar2FileDescriptorsStep.cs): reopening the PAR2 file.
- [Par2Packet](../backend/Par2Recovery/Packets/Par2Packet.cs): allocation and `ReadExactlyAsync` in `ReadAsync`.

Regression coverage includes lazy RAR metadata/provider-read parity and fallbacks,
PAR2 descriptor parity with retained versus provider data, ignored large packet
bodies followed by descriptors, invalid/truncated lengths, and cancellation.
Production preparation latency remains unmeasured. Skipping archive middle-volume
probes entirely is a separate metadata-provenance problem.

## 5. Split MKV size discovery is serial

Status: Implemented. Decision: resolve missing sizes concurrently within the
queue connection budget, preserving validated volume order.

Previously, multipart MKV processing awaited one last-article size probe per
volume when PAR2 had not supplied sizes. As the movie is one outer processor,
outer processor concurrency did not overlap those waits.

Implemented — 2026-09-15: the queue passes its configured queue connection budget
to `MultipartMkvProcessor`. `BoundedTaskGroup` runs probes up to that bound, reuses
known sizes directly, and returns results in input order even when probes finish
out of order. Failure or cancellation stops queued work, cancels siblings, and
drains them before returning. Existing volume order validation remains in place.

Evidence:

- [MultipartMkvProcessor](../backend/Queue/FileProcessors/MultipartMkvProcessor.cs): bounded preparation.
- [QueueItemProcessor](../backend/Queue/QueueItemProcessor.cs): queue budget passed to multipart MKV processing.
- [BoundedTaskGroup](../backend/Utils/BoundedTaskGroup.cs): ordered results and shared cancellation lifetime.

Regression coverage verifies bounded overlap, out-of-order probe completion with
ordered exact ranges, no requests for known sizes, and draining on failure and
caller cancellation. No live provider speedup is claimed.

## 6. Health repeats samples and undersizes batches

Status: Dismissed. Decision: User considers this unnecessary (2026-09-15).
No implementation is planned; the original observations are retained below.

Two smaller opportunities remain in health processing:

- Reusing qualification retains the provider plan but creates an empty verified
  index set, so the later full check repeats sampled articles. Socket priming is
  another separate pass whose results do not count toward full verification.
- Batch sizing uses the requested lane count, while actual admitted lanes can
  be lower during connection growth or provider backoff. With 1,000 articles
  remaining, 64 requested lanes, and depth 32, the next batch contains only eight
  articles even when actual usable capacity is much lower. This can create
  unnecessary small batches and scheduling/acquisition work.

Evidence:

- [MultiProviderNntpClient](../backend/Clients/Usenet/MultiProviderNntpClient.cs): qualification reuse in `CheckAllSegmentsPipelinedWithCollectorAsync`, primary health priming, and `BulkStatPlan.GetLaneAdmission`.
- [NntpClient](../backend/Clients/Usenet/NntpClient.cs): `TakeNextBatch` and lane admission in `CheckAllSegmentsPipelinedAsync`.
- [QueueItemProcessor](../backend/Queue/QueueItemProcessor.cs): qualification before preparation and health warmup/priming handoff.

Proposed next action: assess job-scoped reuse of exact verified article identities
with explicit evidence validity; maintain full required-article coverage. Size
batches using admitted capacity while preserving work sharing near completion.
Measure repeated STAT volume before prioritizing sample reuse over larger delays.

Validation needed: count STAT commands/batches under cold pools and provider
backoff, verify dynamic growth and tail fairness, and retain correct missing and
unverifiable outcomes. No runtime speedup is established by the arithmetic example.

## 7. Completion polling repeats global history work

Status: Implemented for targeted query cleanup. Decision: defer notification-based
completion waiting; retain native polling.

Before this change, a targeted SAB history request for a single job executed a count, job
retrieval, and an unfiltered distinct category/submission-source query over
history, followed by mount lookup. Waiting polls repeat global category work
even before the requested job has completed.

Implemented — 2026-09-15: a request with exactly one `nzo_ids` entry and
nonnegative paging performs one filtered history lookup. Its total count is
derived before paging, and its `categories` contains only the matching job's
display category (or an empty list while absent). This is an intentional change
from the previous global-category field on targeted responses. Ordinary browsing
and multi-ID requests retain global categories and the existing query/paging
behavior. No category cache or invalidation mechanism is introduced. Mount lookup
is skipped when the selected page has no non-null download directory IDs.
Category filters, physical category handling for streaming keys, slots, and
optional completed-file manifests use their existing logic.

Native profile playback separately polls its completed-history row every 250 ms.
That adds up to one polling interval of scheduled detection delay after commit,
plus query and scheduling time. The running AIO interval has not been verified
in this review; earlier notes about deployment settings are historical evidence.

Evidence:

- [GetHistoryController](../backend/Api/SabControllers/GetHistory/GetHistoryController.cs): `GetHistoryAsync` query sequence.
- [ProfilePlayController](../backend/Api/Controllers/Profiles/ProfilePlayController.cs): `PollInterval`, commit polling, and follower polling.

Deferred: native completion notifications. Revisit only if measured polling
detection delay warrants the added lifetime and registration-race handling.

Validation needed: query counts and completion-detection delay with large history
and concurrent waiters; no missed completion on registration races, failure,
cancellation, or restart; manifest availability only after durable publication.

## 8. Backup housekeeping blocks admission; XML is scanned twice

Status: Deferred. Decision: measure backup/intake costs before further work;
no implementation is planned in this pass.

When NZB backup is enabled, copying and recursive retention scanning/sorting run
under one global semaphore before the queue is awakened. Slow backup storage or
a large backup collection can delay all incoming jobs before preparation starts.

URL intake also completes the HTTP fetch before `AddFileAsync` starts connection
prewarming. Intake writes the NZB and scans its XML for total segment bytes; the
queue later parses it again into `NzbDocument`. Native candidate preverification
can introduce another parse before submission.

Evidence:

- [NzbBackupStore](../backend/Services/NzbBackupStore.cs): `SaveAsync` global gate and `EnforceRetention`.
- [AddFileController](../backend/Api/SabControllers/AddFile/AddFileController.cs): backup, byte scan, queue insertion, and wakeup ordering.
- [AddUrlRequest](../backend/Api/SabControllers/AddUrl/AddUrlRequest.cs): buffered HTTP fetch.
- [QueueItemProcessor](../backend/Queue/QueueItemProcessor.cs): `NzbDocument.LoadAsync`.
- [PlaybackFastVerifier](../backend/Services/PlaybackFastVerifier.cs): candidate NZB parsing.

Proposed next action: separate retention housekeeping from admission while
preserving the backup completion/failure contract. Measure URL retrieval and
XML costs before attempting bounded parsed-document reuse or streaming intake.
Any streaming change needs explicit HTTP response lifetime and timeout ownership.

Validation needed: admission timing with backups enabled/disabled and slow
storage; retention correctness; unchanged segment ordering and totals; bounded
memory and resource cleanup for any future parsing/streaming change.

## Time from health completion to playback

| Boundary | Remaining work | Evidence / measurement status |
| --- | --- | --- |
| Health succeeds → committed completion | Mount aggregation, validation, optional STRM files, sequential metadata-blob writes, database commit | Ordering confirmed; duration unmeasured |
| Commit → completion observed | Native profile polling or external client's polling | Native interval is 250 ms; current AIO interval unverified |
| Completion observed → media request | Manifest/discovery, file selection, redirect and client request | Manifest avoids discovery when successfully consumed; duration unmeasured |
| Media request → stream open → first bytes | Metadata load, conditional archive resolution, provider acquisition and initial reads | Existing request-level open/first-byte telemetry covers portions of this work |
| First response bytes → first frame | Network delivery, container metadata requests, buffering and decoding | Requires player-side observation |

Metadata writes precede the database commit in
[DavDatabaseContext.SaveChangesAsync](../backend/Database/DavDatabaseContext.cs).
Queue removal, history publication, and verification receipts commit together in
[QueueItemProcessor](../backend/Queue/QueueItemProcessor.cs). Consider bounded
independent blob writes only if measured, without parallelizing the shared
database context or publishing completion before metadata is durable.

Current timing labels cannot isolate the full chain:

- `queuedMs` is sampled after NZB parsing and qualification, so it includes those
  stages. It excludes intake storage/backup/scan before `QueueItem.CreatedAt`.
- `scanAndBackupMs` combines XML scanning and optional backup work.
- `firstByteMs` starts with the media request, not health completion, and records
  server response progress rather than the player's first decoded frame.

Measurement proposal, still open for discussion: correlate queue/history ID,
selected DAV item, and playback session. Record request received, URL fetch done,
NZB stored, backup done, scan done, queue selected, parse done, qualification done,
prep done, health done, metadata committed, completion observed, media GET started,
stream opened, first byte written, and client first frame. Separate direct media,
ordinary RAR, encrypted RAR, and split 7z results. Report both typical and slow
cases before assigning latency budgets.

## Existing improvements to retain

- The completion-manifest overlay can replace recursive DAV discovery for fresh
  imports. Existing mounts and absent/unsupported manifests retain fallback.
- Cached RAR-header preparation already overlaps health and does not wait for
  unfinished work after health success.
- Arr/rclone refresh and completion notifications run after commit without being
  awaited as further completion stages.
- Existing segment ordering, PAR2 descriptor matching, multipart grouping,
  metadata-only HEAD handling, and queue ownership changes are already present.

Related records: [earlier playback-chain review](playback-chain-review.md) and
[playback preparation notes](playback-preparation-notes.md). Those documents
include historical implementation and deployment observations; this document
tracks the remaining findings from the current discussion.

## Validation — 2026-09-15, findings 1–2

- Backend: **1,317 passed**, zero failed/skipped on the findings 1–2 tree using
  `dotnet test backend.Tests/NzbWebDAV.Tests.csproj --no-build --no-restore -- xUnit.MaxParallelThreads=1`.
  Collections were serialized; explicit task concurrency within tests still ran.
- Frontend: **72 passed**; typecheck and production build passed.
- `git diff --check` passed. Existing compiler and frontend deprecation warnings remain.
- Parallel backend runs were intermittent: one full run passed all 1,317;
  others failed existing short-timeout KDF cancellation/provider fallback tests.
  The initial KDF/routing failures passed focused reruns; the final serialized
  run passed all cases, including the later pipeline timeout failures. No timing
  limits were relaxed. These intermittent parallel failures remain a test-suite
  limitation, not a claimed production fix.
- The new 7z test fixture initially omitted required provider JSON fields; that
  fixture was corrected before final validation.

## Validation — 2026-09-15, finding 3

- Final backend tree: **1,338 passed**, zero failed/skipped using
  `dotnet test backend.Tests/NzbWebDAV.Tests.csproj --no-restore -- xUnit.MaxParallelThreads=1`.
- `git diff --check` passed.

- Focused RAR parser, warmup, evidence, resolver and metrics checks: **61 passed**
  before the final two diagnostics-failure regression cases were added.
- Frontend typecheck and production build passed. No frontend files were changed
  for this finding; the earlier 72-test frontend result above is from findings 1–2.
- Existing compiler/deprecation warnings remain. Collections are serialized for
  the full backend check because of the previously documented timing flakes;
  explicit concurrency within tests still runs.

No live provider/player benchmark or runtime deployment was performed. Finding 3
is implemented with live latency confirmation pending; findings 4–8 remain Open.

## Discussion log

| Date | Finding | Update |
| --- | --- | --- |
| 2026-09-12 | All | Recorded the eight findings, source evidence, proposed next actions, and validation needs. All remain open; no implementation decisions yet. |
| 2026-09-12 | Timing | Recorded the post-health sequence and measurement gaps. No live benchmark performed. |
| 2026-09-12 | 3 | User reports no improvement from extra cores. Confirmed serial passworded resolution and cached warmup; marked Investigating. CPU versus I/O contribution remains unmeasured. |
| 2026-09-15 | 1 | Implemented and regression-validated stage/raw-progress-aware stall detection; removed unconditional candidate ceiling; total deadline retained. |
| 2026-09-15 | 2 | Implemented and regression-validated cancellation/draining for file processors and nested 7z size probes; serialized per-processor progress reports. |
| 2026-09-15 | 3 | Confirmed repeated intermediate header work and safe-reuse constraints; production CPU/I/O contribution remains unmeasured. |
| 2026-09-15 | 3 | Measured actual cached per-volume resolution: 128 distinct salts take ~1.9–2.9 s versus ~21–35 ms shared; recent retained logs do not reproduce the older archive-open delay. Source/results retained in a standalone temporary harness. |

| 2026-09-15 | 3 | Implemented bounded per-volume warmup evidence reuse, complete encrypted-map validation, and resolver phase/KDF diagnostics. Live before/after comparison remains pending. |
| 2026-09-15 | 4 | Implemented lazy RAR retained-prefix first-header parsing with full-stream fallback; PAR2 work remains open. |

The September 15 pass changes application code, regression tests and this record.
Finding 4 is partially implemented; findings 5–8 remain open. Existing unrelated local work was preserved; no staging,
commit, push, or deployment was performed.

### Finding 4 follow-up — 2026-09-15

The lazy RAR retained-prefix change is local only. The preceding finding 3 build
was deployed to nas01 and the user reported stable behavior in brief testing;
that feedback does not establish a measured startup improvement. PAR2 and split
MKV changes are outside this follow-up's scope.

Focused validation: **9 tests passed**, including five fallback variants for each
RAR3/RAR5 plaintext/encrypted case. Complete prefixes caused zero article BODY
requests; each fallback caused one, with identical metadata. Frontend typecheck
and build passed; existing warnings remain.

Final backend validation: **1,347 passed**, zero failed/skipped using
`dotnet test backend.Tests/NzbWebDAV.Tests.csproj --no-restore -- xUnit.MaxParallelThreads=1`.
Collections were serialized for the previously documented timing flakes;
explicit task concurrency still ran. `git diff --check` passed. Existing unrelated
local changes were preserved. This follow-up was not deployed.

### Findings 5 and 4 completion — 2026-09-15

Implemented bounded split MKV size discovery, followed by the remaining PAR2
work in finding 4. Finding 6 is dismissed at the user's request. Findings 7–8
remain open. These changes are local; no deployment was requested for this pass.

Focused checks passed: **19 split MKV/multipart tests** (including four new
concurrency/lifetime cases) and **17 PAR2 tests**. Frontend typecheck and build
passed. Existing unrelated local changes were preserved.

Final validation: **1,368 backend tests passed**, zero failed/skipped using
`dotnet test backend.Tests/NzbWebDAV.Tests.csproj --no-restore -- xUnit.MaxParallelThreads=1`.
The previously documented serialized-collection setting was retained; explicit
concurrency tests still ran. `git diff --check` passed. Existing compiler and
frontend warnings remain. No live latency benchmark or deployment was performed.

### Targeted history cleanup — 2026-09-15

Implemented the narrow single-job portion of finding 7. Its remaining notification
work and finding 8 are deferred. Finding 6 remains dismissed. No further items
are currently selected for implementation. Existing unrelated work is preserved;
this change is local and has not been deployed.

Focused validation: **11 SQLite/controller tests passed**. Waiting polls issue a
single filtered history SELECT, with no count/global-category/mount query. Tests
also cover present jobs, empty-page counts, category filter behavior, global
browse/multi-ID categories and completed-file manifest availability. Frontend
typecheck and build passed. No live polling-latency improvement is claimed.

Initial full backend run: 1,378 passed and one unrelated pipelined STAT test failed
in TCP listener teardown (`SocketException: Operation canceled` from
`AcceptTcpClientAsync` during `StatServer.DisposeAsync`). The fixture catches
`OperationCanceledException` but does not catch that socket cancellation variant.
All **24** targeted history/pipelined STAT cases passed the focused rerun without
source changes. This is recorded as a test teardown limitation, not a history fix.

Final full backend rerun: **1,379 passed**, zero failed/skipped, using
`dotnet test backend.Tests/NzbWebDAV.Tests.csproj --no-build --no-restore -- xUnit.MaxParallelThreads=1`.
No source changes were needed after the initial build. `git diff --check` passed.
Existing compiler/frontend warnings remain. No deployment was performed.
