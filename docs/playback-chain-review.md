# Playback chain review — 2026-09-07

Reviewed NZB submission, queue ownership, preparation, full import health checks,
completion publication, Arr imports/recovery, file selection, WebDAV/proxy handling,
archive decoding, article caches and provider acquisition. The initial worktree
was clean. Changes are local; no services were deployed.

## Changes and evidence

| Stage | Finding and change | Regression coverage |
| --- | --- | --- |
| NZB parsing | XML order was used as article order. Numbered articles now follow segment numbers. Namespace prefixes, repeated metadata and whitespace around article IDs no longer break parsing. Legacy unnumbered input keeps its ordering. | `NzbDocumentTests` |
| Preparation | Files sharing a first-16-KiB hash could consume the wrong PAR2 descriptor before the size check. Matching now considers size before consuming a descriptor, retaining correct names/sizes and avoiding needless tail probes. | `GetFileInfosStepTests` |
| Split media/7z | All split MKVs or 7z archives in one NZB were sent to one processor. Grouping now uses each basename. Uppercase MKV names stay intact. Duplicate volume numbers and internal gaps fail before extra size/article reads. Contiguous zero-based, one-based and custom numbering stays supported. | `MultipartFilePreparationTests` |
| Queue ownership | Removal could occur between selection and publication of the active job. Both now use one critical section, and active ownership is cleared before disposing cancellation resources. | `QueueManagerTests` |
| Queue reporting | Prepending the active job after pagination leaked categories, exceeded page limits or omitted waiting jobs. Active ordering now happens inside the filtered database query before pagination; completed jobs cannot reappear from stale active snapshots. | `QueuePagingTests` |
| Candidate preverification | Confirmed missing-article exceptions looked like timeouts; mixed available/timeout samples looked verified. Missing articles now reject the candidate, incomplete samples remain unverified, and rejected candidates cancel remaining sample work. | `PlaybackFastVerifierTests` |
| Retained health | Saved missing evidence beyond a contiguous checkpoint could survive a subsequent successful recheck. Successful batches clear superseded misses. Missing evidence for an unrelated article remains unverified. | `HealthDamageScanTests` |
| Arr handoff/recovery | History responses repeatedly parsed provider settings for each slot. They now use one request snapshot and untracked metadata reads. Recovery monitoring stops history pagination at its durable submission baseline. | Existing completion-manifest/recovery tests; `HealthRecoveryHistoryTests` |
| Episode selection | A pack missing the requested episode could return a different episode through title similarity. Known incompatible episode/season tags are excluded before fallback selection. | `ProfileVideoSelectionTests` |
| Playback metadata | HEAD and matching WebDAV conditional requests opened media streams unnecessarily. Stored metadata now serves these responses without NNTP/archive reads or playback sessions. | `WebdavRangeTests`, including the actual `/view` HEAD action for NZB/RAR/multipart files |
| Encrypted playback | Chained deferred seeks used stale positions; interrupted seeks lost their targets. Buffered reads ignored cancellation/disposal, and truncated ciphertext could look like normal EOF. Corrected these cases and enlarged ciphertext batches to the existing plaintext-buffer size. | `AesDecoderStreamTests`, with byte comparisons and fragmented source reads |
| Article lifetime/cache | Empty reads falsely completed a body lifetime or certified cache EOF. Repeated disposal and failed competing disk-cache writers could invalidate a valid cache entry. Empty reads now preserve the lifetime and require real EOF for caching; disposal is idempotent and sidecars publish through atomic rename. | `LifetimeYencStreamTests`, `SegmentCacheNntpClientTests` |

## Performance conclusions

- HEAD/304 requests no longer open content streams in the changed paths. This
  eliminates avoidable RAR resolution and provider work for metadata requests.
- The AES fixture reads/decrypts 64 KiB in 16 source calls rather than 512, with
  identical bytes. This is an operation-count improvement, not a claim of 32x
  faster playback. Ciphertext buffering increases from 128 bytes to 4 KiB per
  encrypted stream and may read that much ahead on a small read.
- A confirmed missing preverification sample cancels slow siblings instead of
  waiting for their individual timeouts before selecting another candidate.
- Arr recovery fixtures with 20,000 historical events stop after the relevant
  recent page(s), instead of reading the complete history on each monitor poll.
- Provider settings are parsed once per history response instead of once per
  history slot. No cross-request cache or stale settings are introduced.

No provider concurrency, read-ahead defaults or completion polling intervals were
changed. End-to-end startup time still depends on providers, archive shape, client
range requests and buffering; no live latency measurement was performed.

## Completion and import boundary

Preparation health remains controlled by the existing category settings; recovery
downloads still force full verification. For jobs requiring full health,
`QueueItemProcessor` waits for verification before building mount metadata and
publishing completed history. Metadata blobs are written before the database
commit. Recovery verification receipts share that completion commit. Arr refresh
notifications run afterward.

The opt-in completion manifest reads committed metadata only and retains the
ordinary WebDAV fallback. Symlink imports continue to target stable `.ids` paths;
STRM output keeps its current location and authenticated target construction.
The production frontend proxy is exercised with actual HTTP HEAD/range requests,
including preserved authorization, content length, range headers and media bytes.
The AIOStreams overlay is tested against its pinned upstream image with fake
SAB/DAV responses, including health failure and season-pack selection.

## Findings requiring broader changes

- **Missing-article zero filling uses an estimated length.**
  `NzbFileStream.ExpectedSegmentSize`, `MultiSegmentStream.ZeroFillSegment` and
  `UnbufferedMultiSegmentStream` can shift subsequent bytes when actual article
  lengths differ. Exact recovery needs trustworthy per-article bounds, or an
  explicit change to the existing degraded-playback policy. This review keeps
  that policy intact.
- **Paused SAB priority is not a complete feature.** Intake accepts priority
  `-2`, but selection only checks `PauseUntil`; there is no corresponding
  pause/resume API. Merely excluding that priority would strand such submissions.
  A complete pause/resume implementation is needed.
- **Separate eager RAR archives can collide on identical internal filenames.**
  The aggregator combines segments by inner path. Existing size/volume guards
  generally reject such collisions. Safely separating them requires archive
  identity across obfuscated volumes; filename-only grouping is insufficient.
- **Numeric continuity cannot prove a complete file.** Internal gaps and
  duplicates are now rejected, but numbering alone cannot establish a missing
  first or final volume. No artificial starting-number convention was added.
- **Skipping archive prefix probes needs stronger metadata evidence.** The
  requirements in `playback-preparation-notes.md` still apply: trustworthy PAR2
  provenance, complete archive membership, exact payload offsets and unchanged
  full-health coverage. Serial blob writes were reviewed, but parallelizing them
  without a measured bottleneck would add failure/rollback complexity.

## Validation

| Check | Result |
| --- | --- |
| `dotnet test backend.Tests/NzbWebDAV.Tests.csproj` | 1,237 passed, zero failed/skipped; baseline was 1,167. |
| `npm --prefix frontend test` | 68 passed. |
| `npm --prefix frontend run typecheck` | Passed. |
| `npm --prefix frontend run build` | Passed. |
| `npm --prefix frontend run build:server`, then `frontend/node_modules/.bin/tsx --test frontend/server/server.test.ts` | Build passed; 3 production-server tests passed, including the new playback proxy case. |
| `docker build --target verify -f integrations/aiostreams/Dockerfile .` | Passed on core01; 4 manifest/patcher tests and 5 tests against the pinned upstream adapter passed. No running container was changed. |
| `git diff --check` | Passed. |

The adapter test imports files supplied by its upstream container image; running
it directly on the host fails because those files are absent. The intended Docker
verification stage above completed successfully.

Fixtures use temporary data, synthetic article bodies and fake Arr/SAB/DAV
responses. They do not establish a live player-to-provider benchmark or a
production Arr import. Existing compiler and frontend deprecation warnings remain.
