# Playback preparation improvements

## Required boundary

Full NZB health verification must complete before playback is offered. Do not
trade that guarantee for lower startup latency. Preparation work and the
post-verification handoff are separate optimization targets.

## Preparation candidate to retain

Investigate avoiding redundant first-segment downloads for large archive sets.
AIOStreams v2.34.0 can use exact PAR2 volume sizes and probe only necessary
archive volumes instead of each middle volume. Evaluate an equivalent strategy
for nzbdavex, with safe fallback when sizes or archive membership cannot be
established. This must not reduce full article-availability verification.
This is a candidate, not an implemented optimization or measured speedup.

## Post-verification handoff implementation

The opt-in completion-manifest extension and stock-AIOStreams overlay are
implemented; see [the overlay guide](../integrations/aiostreams/README.md) for
build, upstream-update, protocol, fallback, and deployment details. This changes
no health-check settings or completion ordering.

Unpatched AIOStreams polls SAB history, then discovers completed files using
recursive WebDAV listing. The overlay eliminates that discovery request for
fresh imports by consuming a versioned manifest in the completed history slot.

- Make the extension opt-in for targeted job queries so ordinary history
  listings and other SAB clients are unaffected.
- Return entries only after full verification, mount persistence, and completed
  history publication. Failed or pending jobs must not advertise playable files.
- Include stable file identity, relative filename/path, size, and a same-server
  WebDAV path. Never include credentials or use filesystem paths as playback URLs.
- Read committed file metadata without opening streams or fetching NNTP articles.
- Update AIOStreams to retain the extension when parsing history and reuse its
  existing movie/episode file-selection logic. Construct links with the existing
  public-URL, authentication, and proxy handling.
- Retain WebDAV discovery as the fallback for stock NzbDAV, absent/unsupported
  manifests, and existing-content paths that did not poll a completion slot.
- Bound large manifests and provide an explicit fallback rather than silently
  truncating a season pack's file list.

Both sides must be deployed; changing nzbdavex alone cannot make stock
AIOStreams consume the extension. It removes discovery, not the final HTTP GET,
player buffering, or all file-open work. Measure those stages separately.

## Investigation: archive probes and the delay after health completes

Source review on 2026-09-06 covered the current checkout, including existing
uncommitted changes, and AIOStreams v2.34.0. This is an investigation, not an
implemented optimization or a measured performance result. Full verification
remains the completion gate for the playback setup under discussion.

### Why skipping RAR probes is not a small standalone change

The current sequence reads selected files' first article prefixes, reads PAR2,
then matches descriptors using each file's decoded first-16-KiB hash.
`GetFileInfosStep` uses that association and a size plausibility check. Lazy RAR
metadata retains these prefixes in `PendingPart.HeaderPrefix`, so subsequent
header resolution normally needs no additional NNTP read.

PAR2 supplies an outer volume's exact length, not the inner media's payload
offsets. Actual RAR continuation headers still establish those offsets. The
current stream constructor starts resolving all trailing parts, and a tail seek
can require the complete map. Skipping prefixes without changing that behavior
can move network work from preparation to the player's first request.

There are also prerequisites before a size-based shortcut can be called trusted:

- The existing best-effort PAR2 reader does not verify packet checksums or
  consistent recovery-set identity. An optimization needs a separate bounded,
  validated descriptor index with conflict rejection.
- NZB parsing currently discards segment numbers. Preserve them to distinguish
  complete, ordered volumes from fills, gaps and duplicate parts.
- Current per-volume prefix-hash association must not silently become
  filename-only association. First/last anchor checks and a valid PAR2 checksum
  do not prove the association of every unread middle volume.
- A deliberately skipped probe needs explicit provenance, not the existing
  missing-first-segment flag. Retained archive members and their original
  article IDs must remain in the full-health population independently of which
  metadata probes ran.

Any prototype should initially restrict itself to named, contiguous, unambiguous
stored archive sets with exact descriptors for every member. Obfuscation,
conflicting names/sets, invalid PAR2, uncertain membership, missing segment
metadata and unsupported archive shapes retain the existing path. Required
article failures must still fail verification; fallback is not permission to
ignore them. Never synthesize inner payload offsets from outer volume sizes.

If the existing per-volume hash evidence must be established before completion,
those prefix reads cannot simply be omitted. Split 7z, where volumes concatenate
into one container, is a separate candidate rather than justification for a RAR
shortcut.

### What remains after full health completes

The relevant sequence is:

1. Full health succeeds.
2. Mount metadata, file blobs and completed history are persisted.
3. AIO notices completion through its SAB history polling loop.
4. AIO consumes the manifest, or falls back to WebDAV discovery, selects the
   file, and returns the playback target through its normal routing.
5. The playback request opens the file, resolves required archive mapping,
   obtains media bytes and writes the first response bytes.
6. The client obtains container metadata, buffers, decodes and displays video.

Important findings:

- The running core01 AIO container uses the completion-manifest overlay, and
  its installed adapter contains both manifest opt-in and consumption. This
  does not prove a particular request used the extension or reached Unraid.
- The installed adapter still defaults to a two-second polling interval, with
  a configurable override. Follow-up inspection confirmed the running
  container's mounted settings database already overrides NZBDav to 250 ms,
  with no environment override. Other service intervals remain unchanged.
  The dashboard exposes this under Built-in → Download poll intervals (ms);
  no image patch or restart is required. The two-second stock default is
  therefore not evidence of a two-second delay in this deployment.
- Websocket notifications, rclone refresh and Arr refresh after the database
  save are already fire-and-forget; they are not awaited completion stages.
- Metadata blob compression/writes precede the completed-history commit and
  currently run serially per file. Measure that cost on packs before considering
  bounded independent blob writes. Do not parallelize a shared EF context or
  publish completion before metadata is durable. Filesystem STRM writes are an
  additional stage only when that import strategy is selected.
- Lazy multipart files with AES parameters synchronously resolve all remaining
  archive parts before opening. Ordinary lazy RARs start prewarming on open;
  a tail metadata request may also need all preceding parts resolved.
- Existing first-byte telemetry measures the server's first completed body
  write. It does not measure client receipt, buffering completion or first
  decoded frame.

The recent container stdout inspected during this review contained no matching
completion/first-byte timing events, so it did not establish a live bottleneck.
The client/device and its initial range-request pattern still need identifying.

### Most useful implementation experiments

The cached-header experiment now has a separate
[feasibility and implementation plan](cached-rar-header-warmup-plan.md).
Initial delivery includes unencrypted and supported encrypted RARs, with the
required cancellation and packed-length work. Adoption remains complete-map-only
and opportunistic; insufficient cached prefixes retain the existing fallback.

1. Resolve already-cached continuation headers during the remaining full-health
   verification window, with bounded CPU use and cancellation. Keep the health
   gate intact and preserve exact encrypted-stream length requirements. This
   may hide work currently paid on first open without weakening metadata
   evidence or introducing additional NNTP reads. It needs an explicit
   cached-only path; the ordinary resolver may fetch when a prefix is short.
2. Measure completion polling separately from manifest discovery. NZBDav is
   already configured for 250-ms polling; an opt-in bounded completion wait can
   avoid the polling gap without repeatedly querying history. Any notification
   must follow committed completion, handle failure/cancellation/restart races,
   and retain stock-client fallback. Avoid increasing all clients' polling load.
3. Only then prototype probe skipping with explicit descriptor provenance and
   mapping safeguards. Compare total metadata reads across preparation AND
   startup, not just the preparation counter.

Useful measurement boundaries are health success, committed completion, AIO
completion receipt, manifest/discovery completion, first media request, stream
open, first response byte, tail-range completion and client first frame. Keep
separate results for direct media, ordinary RAR, encrypted RAR and split 7z.

Acceptance requires unchanged mounted file names, lengths and boundary/tail
bytes; an identical required article population; rejection of a missing article
in a skipped middle volume; reliable fallback for invalid or ambiguous metadata;
and no premature completed slot or manifest. Check concurrent opening/seeking,
cancellation and existing persisted metadata as well as the successful path.
