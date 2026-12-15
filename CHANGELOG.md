# Changelog

## [1.10.0](https://github.com/needforseed1/nzbdavex/compare/v1.9.0...v1.10.0) (2026-12-15)

### Improvements

* **Queue**, **History**, and **Watchdog** are now merged into a single **Queue** table with a slide-over details drawer showing mounted files, stream links, live health status, recent reads, and watchdog attempts (with per-row deletion). Search and status filters now apply across all history pages, **All** is the default category filter, and `/watchdog` redirects to `/queue`.
* Preparation and background health checks now promote backup providers that already carry a release, confirm missing articles across providers in parallel, retry stalled check batches on idle connections, and skip redundant RAR header probes when verified PAR2 hashes already match.
* Stored media inside password-protected solid 7z archives now streams and seeks directly across volumes without full extraction, and 7z archives with unknown volume lengths resolve their boundaries before playback starts.
* The optional AIOStreams integration adds a playback-cache overlay and reuses verified range targets within an active playback session to reduce repeated probe overhead.

### Fixes

* Pipelined playback now rotates off a primary provider after consecutive missing articles for the rest of that playback session and skips retrying the same missing provider, preventing repeated stalls when a release is available on backups.
* Playback provider summary tables now include rescued, missing, timeout, and error counts across all provider roles—including primary providers that delivered zero articles—while direct and Plex attribution stays more accurate and conflicting first articles recover cleanly from alternate providers.
* Imports now require playable video data, verify articles behind blocklisted archives, exclude PAR2 parity volumes from deobfuscation and probe confirmation, and validate RAR volume boundaries, split members, and PAR2 file descriptors more reliably. Legacy multipart file metadata is preserved on read.
* Library health refreshes unlinked-file filtering, recognizes InfiniDysk mounts properly, and keeps the latest check details accurate on the **Health** page.
* Provider health benchmarks now include backup-only providers.

## [1.9.0](https://github.com/needforseed1/nzbdavex/compare/v1.8.0...v1.9.0) (2026-12-11)

### Improvements

* Releases that pack an uncompressed RAR4 or RAR5 archive inside another stored RAR archive—including classic `.rar`/`.r00` (and `.s00`–`.z99`) scene splits and `.part01.rar` sets—now import and stream directly via WebDAV and STRM without extracting to disk, and report the specific reason when an inner archive is incomplete, compressed, solid, or encrypted.
* **Settings → Usenet** adds a server-side **Benchmark all** run that tests eligible providers one by one in the background so you can leave or refresh the page and still review and apply recommended connection and pipelining settings when it finishes.
* Provider benchmarks now pause background library checks and idle connection warming while running, pick test articles each provider actually carries across multiple releases, use lighter sweeps for metered block accounts, and verify playback pipelining gains across two rounds before recommending them.
* Healthy releases 30 days or older now recheck at twice your configured interval (up to 365 days) with a wider spread across large libraries, and background library checks use Primary providers first before falling back to Backup + article checks providers on missing articles.

### Fixes

* Generic greeting or login refusals from a Usenet provider no longer lower its connection pool cap; pools now step down only when the server explicitly reports a connection or stream limit, and refusal logs omit raw server replies so echoed credentials are never recorded.

## [1.8.0](https://github.com/needforseed1/nzbdavex/compare/v1.7.0...v1.8.0) (2026-12-09)

### Improvements

* Import verification can now be configured separately for **Library / Arr imports** and **Direct streams** under **Settings → SABnzbd**, with a **Sampled** mode that checks evenly spaced articles (configurable from 128 to 4,096, default 1,024) in parallel with archive preparation and leaves full verification to background health checks.
* Multivolume RAR, 7z, and split-MKV releases now prepare far fewer volumes up front—proving uniform archive layouts directly from the first and last volumes, skipping middle volumes until needed, and handling small leading companion files in RARs without falling back to a full-archive scan.
* Direct streaming starts and seeks faster by pre-seeding opening and ending segments in memory, reusing learned segment sizes on seeks, keeping newly written file metadata in memory, and letting streaming history polls wait up to 15 seconds for an active job to finish instead of waiting for the next poll interval.
* Providers whose availability checks repeatedly report missing articles as present are now detected automatically, flagged as **STAT untrusted** on **Overview**, and excluded from check-only routing until they recover; dead NZBs are also caught earlier via a lightweight initial probe.
* Password-protected lazy RAR releases now fetch deferred volume headers in parallel while keeping decryption work bounded, and uncached lazy RAR volumes wait until active playback is underway before pre-warming in the background so startup seeks stay responsive.

### Fixes

* Uncompressed 7z releases that bundle compressed sidecar files (such as `.nfo` or subtitles) now skip the compressed sidecars and mount the uncompressed media instead of rejecting the whole archive, while genuinely compressed 7z media logs the affected entries and compression methods clearly.
* Backward seeks near the end of files with a short final segment no longer overshoot and trigger extra segment fetches, and open-ended streaming reads now ramp smoothly without capping long-running playback.
* Multi-volume RAR archives with quick-open metadata entries or mismatched PAR2 filenames now map cleanly during preparation.

## [1.7.0](https://github.com/needforseed1/nzbdavex/compare/v1.6.2...v1.7.0) (2026-12-06)

### Improvements

* Overview adds **Library health** and **Queue & imports** status cards, live Usenet and client throughput tiles, a **Timeline / Heatmap** activity view, an **Imports / API quota** indexer panel (with an 80% warning badge and rolling 24-hour expiry), and provider live connections and data-cap gauges. Missing articles appear separately from real provider errors, and lifetime totals move into **Retained highlights**.
* Health checks now cover streamed downloads in History, skip unlinked library files when the library scan can be trusted, and queue early checks after playback damage or a failed sibling file. Checks stop once 50 missing articles are confirmed, prefer providers that carry the file, and share missing results across accounts on the same server.
* Healthy releases under 7 days old now recheck every 2 days (or your configured interval if shorter) with a small per-file spread so large imports do not come due together, while repeatedly failing files back off from 1 day to 3 days to 30 days.
* The Health page replaces the searchable queue table with a collapsible **Queued for check** view of waiting and next-24-hour checks, uses labeled action buttons with **Dismiss** inline, shows only the active filename, and switches to stacked cards on narrow screens.
* Playback defaults to the **Playback** filter so real plays appear right away without mount probes, keeps an in-memory cache of recent segments for faster startup and seeks even with disk caching off, and prioritizes urgent first-byte and seek reads ahead of read-ahead while bounding read-ahead on range requests.
* Settings adds a save bar that lists unsaved sections, jumps to blocking fields, and warns before leaving with the open tab kept in the address; **Settings → Advanced → Maintenance** shows unlinked-file tools inline and asks for confirmation before converting STRM files to symlinks.
* Related pages (Health, Logs, Files, Queue history, Playback, and Overview) link directly to each other, and pages stay visible with a progress bar while the next page loads instead of going blank.
* Password-protected RAR3 and RAR5 imports resolve with much less delay, dead NZBs fail earlier before warming extra connections, and the optional AIOStreams overlay now tracks `v2.36.0`.

### Fixes

* A provider's connection-limit or protocol error no longer marks it down or counts as a missing article; connections step down and return as allowed, and stalled or closing idle connections are replaced cleanly.
* Corrupted article payloads are now rejected when their checksum fails, and paused or slow players no longer trip false pipelined timeouts or pin connections indefinitely.
* Playback keeps connections when a player cancels a request, skips unreachable providers, aborts cleanly when a client disconnects mid-stream, and clears completed single-byte probes from live reads right away.
* Seeking no longer guesses offsets or re-asks providers for known misses, recovers cleanly on obfuscated multipart releases with mismatched headers, and keeps real data on slightly short articles instead of zero-filling the whole segment.
* Direct `/content` paths now record full playback identity and damage attribution, `.ids` links send the real filename in response headers, profile `/play` supports `HEAD` requests and stays alive while any waiting player remains connected, and the AIOStreams overlay closes upstream streams on early player disconnects.
* Plex attribution now matches the selected version on multi-version titles, stays accurate when multiple sessions read the same file, and keeps prebuffering reads visible under **Playback**.
* Overview heatmaps no longer drop edge hours outside UTC, provider error links filter by hostname, failover percentages count only Usenet fetch sessions, and Playback counts and live updates stay accurate across filter switches.
* Health checks no longer give up on slow missing-article replies, drop confirmed misses when stopping early, count health checks as failover rescues, or immediately re-sweep lazy RAR imports that passed import verification; unanswered batches retry cleanly and incomplete checks back off from 1 hour to 6 hours to 24 hours.
* Unmounted or empty library folders are no longer treated as unlinked files or allowed to trigger unlinked-file cleanup, and cleanup skips actively played files, recent reads within 10 minutes, active repairs, and History folders.
* Automatic repairs now target video files only, refuse whole-season replacement while monitored episodes are still unaired, retry pre-deletion Arr errors with backoff, report the exact unmatched Arr library path, and flag ignored replacements immediately; NZB backups stay protected while a repair is active.
* Arr queue monitoring now handles queue errors as well as warnings, avoids false matches on single-word rules and duplicate deletes on season packs, and keeps stalled repair downloads searching for a replacement.
* Adding the same NZB concurrently or retrying by URL now reuses the existing job, deleting a failed duplicate from History can no longer remove the original download's files, and paused queue items no longer miss their retry window.
* Archive preparation and playback handle RAR comments, solid encrypted RARs, and 7z encrypted or multi-file stored layouts more reliably; SABnzbd `fullstatus` reports the STRM directory in STRM mode; Newznab pagination and TV/Movie categories work properly; and Watchdog retries keep the original NZB filename.

### Upgrade notes

* The daily unlinked-file schedule now only scans and no longer deletes files automatically, because one missing library mount could wipe a library. Review its report under **Settings → Advanced → Maintenance** and remove files manually.
* Scheduled health checks now include streamed downloads, while automatic removal of damaged streamed downloads defaults to off. Enable **Remove damaged streamed downloads** under **Settings → Advanced → Library health** if you want them cleared automatically after a 10-minute playback grace window.
* Existing healthy check schedules recalculate on startup to apply the 2-day fresh-release interval and batch spread. No manual action is required.
* If you use the optional AIOStreams integration overlay, rebuild its image to pick up the `v2.36.0` base and early-disconnect cleanup fix.

## [1.6.2](https://github.com/needforseed1/nzbdavex/compare/v1.6.1...v1.6.2) (2026-09-22)

### Improvements

* Season repair explains that replacing an entire season deletes every imported file for that season, not only the damaged episodes.
* Watchdog separates imports that skipped article verification from older entries, and shows each provider's own article rate.
* Search is removed from the sidebar.

### Fixes

* Repairs that stop on a library scan error now show the cause, such as an unreadable folder.
* Dismissed repairs stay dismissed: automatic repairs no longer pick them up again after a restart or a new failed check. Manual replacement still works.
* Health diagnostics no longer count successful article checks as provider errors, and now include provider recovery attempts.
* Recheck status clears when a check finishes or is cancelled, even between progress updates. Overview covers the last 30 days in UTC.
* Playback damage counts only zero-filled data sent to the player, not data that was prefetched or skipped by a seek.
* Playback history no longer hides a long play as probes when it spans two pages.
* One unresponsive browser tab no longer delays live reads for everyone else, and Overview clears live reads after a backend restart.
* Metrics queued at shutdown are no longer lost when startup was interrupted.
* Plex playback follows a library symlink or STRM file that was replaced at the same path.

### Upgrade notes

* Dismissals made before 1.6.2 were not saved. Dismiss those repairs again after upgrading.

## [1.6.1](https://github.com/needforseed1/nzbdavex/compare/v1.6.0...v1.6.1) (2026-09-17)

### Improvements

* Added a warning beside Automatic repairs explaining that existing library files are deleted before searching for replacements.
* Expanded Health details use concise failure and replacement wording, combine check metadata into one status line, and keep provider and low-level diagnostics optional.
* Orphan cleanup shows the audit automatically after scanning, then offers removal when candidates are available.

### Fixes

* Health loads diagnostic evidence and collapsed lists on demand instead of fetching them during page load and every refresh.
* Health recheck and replacement-retry controls now use distinct, consistent icons and labels; recheck requests show queued feedback until live progress appears.

### Upgrade notes

* Some advanced repair and pipeline settings have been removed from the UI, and previous custom values may revert to sensible defaults intended to be safer for most users. Preparation limits, warm-validation concurrency and health-check lanes now use automatic values; provider qualification is always enabled.
* **Automatic repairs default to off when upgrading from the earlier repair system**, even if the old repair feature was enabled. To use automatic replacement, enable **Automatic repairs** under **Settings → Advanced → Library health** and save. Background scans do not enable repairs; manual **Find replacement** remains available independently.
* The replacement workflow introduced in 1.6.0 uses Sonarr/Radarr to replace damaged movies, episodes or season packs. **Existing library files are deleted before searching for replacements.** If no eligible replacement is found, those files remain unavailable. Whole-season replacement includes healthy episodes and files supplied by other NZBs. A repair is only marked complete after download verification and Arr import are confirmed.

## [1.6.0](https://github.com/needforseed1/nzbdavex/compare/v1.5.1...v1.6.0) (2026-09-16)

### Highlights

* Health checks can now scan complete files, resume interrupted work, group damage by source NZB, and show live progress. Confirmed missing articles can be rechecked manually or sent through a guided Arr replacement workflow.
* Optional automatic repairs can replace damaged movies, individual episodes, or complete season packs. Replacement status survives restarts, follows Arr retries, and is only marked repaired after download verification and library import are confirmed.
* Playback now protects provider capacity only while a viewer is active or waiting, allowing preparation and health work to borrow idle connections. Stall detection follows real preparation progress so healthy jobs are not abandoned because a rounded percentage stopped changing.

### Improvements

* The Health page now separates unresolved and repaired NZBs, preserves detailed article evidence, supports scoped season-pack recovery, and shows an attention count beside Health in the sidebar.
* Usenet provider routing, performance, storage, and health controls are consolidated under Advanced settings. Connection wording and automatic defaults have been simplified, while pre-warming remains configurable for Primary and Backup + health-check providers.
* Download-time article checks automatically use available provider capacity while respecting playback protection. Provider qualification, pipelined checks, and fallback preserve verified results when another connection stalls or fails.
* RAR, PAR2, split-MKV, and 7z preparation reuse retained metadata, overlap safe size probes, and cancel related work cleanly when a sibling task fails. Encrypted RAR playback can reuse validated header work after an interrupted warm-up.
* Activity and Overview retain playback evidence, refresh live data more reliably, and present clearer totals, provider contribution, recovery activity, and source-impact information.
* Unlinked-file cleanup now uses a saved dry-run snapshot with an explicit review step before deletion, and skips files that changed after the snapshot was created.
* Appearance settings add four persistent color themes while retaining the familiar davex logo. An optional AIOStreams integration can expose verified completed files through a manifest overlay.

### Fixes

* Provider, authentication, timeout, and protocol errors no longer become false missing-article verdicts. Successful rechecks clear superseded damage without discarding unrelated evidence.
* WebDAV metadata and conditional requests avoid unnecessary media reads, range handling is stricter, and interrupted or truncated encrypted streams no longer appear to complete normally.
* Queue ownership and paging no longer lose or duplicate active jobs, and targeted history polling avoids scanning unrelated entries.
* Multipart media preparation keeps separate archives and volume groups in the correct order, while playback selection no longer substitutes a different episode when a pack lacks the requested one.
* Article-cache ownership, publication, cancellation, and corruption recovery are safer across restarts and concurrent readers.

### Security

* Updated the production request parser and HTTP logger dependencies to patched releases.

## [1.5.1](https://github.com/needforseed1/nzbdavex/compare/v1.5.0...v1.5.1) (2026-09-03)

### Improvements

* Failed Watchdog attempts can now find locally saved NZBs from Queue or History and add the selected release back to Queue. Watchdog results can also be searched by title, indexer, or failure reason.
* Incoming NZB backups now have a configurable retention limit, applied across all categories while preserving the newest backups.

### Fixes

* Usenet providers now recover automatically after connection-limit responses or losing every connection instead of remaining unavailable until restart.
* Library cleanup, health checks, and STRM conversion now fail safely when link discovery is interrupted or incomplete, and relative symlinks are recognized correctly.
* Accepted settings now repair stale in-memory configuration even when the same value was already stored in the database.

## [1.5.0](https://github.com/needforseed1/nzbdavex/compare/v1.4.4...v1.5.0) (2026-08-14)

### Improvements

* Provider health preparation now coordinates connection warm-up across providers and sizes it to the configured health workload, avoiding overlapping warm-up work.

### Changes

* Warden and Watchtower have been removed, including persistent dead-release lists, shared source management, and proactive wanted-list resolution.
* Existing Warden and Watchtower persistence is left untouched and ignored during upgrades rather than being deleted.
* Search Profiles, Preflight, Watchdog fallback, provider failover, Arr and Prowlarr submission, WebDAV playback, and repairs remain available without the retired features.

## [1.4.4](https://github.com/needforseed1/nzbdavex/compare/v1.4.3...v1.4.4) (2026-08-14)

### Fixes

* Encrypted multipart RAR3 and RAR5 releases now import with substantially less CPU usage and delay when many archive volumes must be mapped.
* Repeated and simultaneous reads of the same lazy-mounted archive now share resolved volume mappings, avoiding duplicate work during imports and playback.
* Failed provider qualification now retains its sampled provider results in Watchdog statistics instead of showing providers as unrecorded.

### Improvements

* Archive-preparation logs now identify whether a release uses the RAR3 or RAR5 processing path.

## [1.4.3](https://github.com/needforseed1/nzbdavex/compare/v1.4.2...v1.4.3) (2026-08-13)

### Fixes

* Improved multipart RAR preparation to minimize unnecessary full-volume processing and CPU usage.

## [1.4.2](https://github.com/needforseed1/nzbdavex/compare/v1.4.1...v1.4.2) (2026-08-13)

### Fixes

* Lazy RAR mounting now handles releases with small companion files before the main spanning video, avoiding a slow eager scan of every archive volume.
* Lazy RAR preparation now tolerates inaccurate NZB segment sizes when matching PAR2 and yEnc metadata agree, while conflicting metadata still falls back safely.
* Full health verification waits for archive preparation to finish when processors are active, preventing the two workloads from starving each other or producing unstable provider results.

## [1.4.1](https://github.com/needforseed1/nzbdavex/compare/v1.4.0...v1.4.1) (2026-08-12)

### Fixes

* Encrypted, uncompressed multipart 7z NZBs mount normally again instead of failing during preparation after the archive dependency update.

## [1.4.0](https://github.com/needforseed1/nzbdavex/compare/v1.3.20...v1.4.0) (2026-08-12)

### Highlights

* The new Activity page shows active and completed plays, source delays, provider contributions, recovery activity, and Plex playback context without treating successful fallback as a viewing failure.
* Playback now detects silent or truncated article bodies, retries stalled sequential and pipelined reads on healthy connections, and protects provider capacity for playback while preparation or health checks are busy.

### Fixes

* Troublesome NZBs now receive a bounded provider-coverage probe before full verification. Releases that cannot be verified fail promptly with the full reason and time-to-fail visible in Watchdog, while healthy providers retain the fast bulk path.
* Preparation skips files that cannot contribute useful media or recovery metadata, reducing unnecessary first-article work and avoiding delays from irrelevant payloads.
* Health checks preserve completed work when a pipelined provider stalls, grow useful provider capacity on demand, and avoid assigning normal bulk work to providers that failed qualification.
* Multi-volume and season-pack RAR preparation now handles boundary volumes and sparse metadata more reliably.
* Runtime dependencies now use patched releases for recently disclosed web-server, archive, API-schema, and SQLite security issues.

### Improvements

* Read-ahead is now configured in MiB instead of article count, providing predictable buffering and memory use across NZBs with different article sizes while automatically adapting the number of prefetched articles per stream.
* Watchdog includes provider probing in the Health and total timings, keeps detailed probe and bulk measurements in the expanded statistics, and presents failure reasons without requiring the statistics panel.
* Queue, Watchdog, activity navigation, and playback status use denser layouts that remain readable on narrow screens.
* Plex connection testing and playback attribution provide clearer evidence about scans, imports, direct play, transcoding, and viewer impact.

## [1.3.20](https://github.com/needforseed1/nzbdavex/compare/v1.3.19...v1.3.20) (2026-07-25)

### Improvements

* The Watchdog page now shows each playback attempt in far less space. The counters above the filters are gone, since the filter buttons already carry the same totals, and a run that only had one attempt no longer draws a table that repeats what the card header already says.
* Resolved and failed runs are marked with a check or a cross instead of a word, and the release size moved up beside the category so the summary line carries only timings.
* Release names that no longer fit are wrapped onto further lines instead of being cut off, on both narrow screens and full-width layouts.
* The button that opens run statistics is now a distinct control at the end of the summary line, and it stays on that line instead of dropping below the timings.
* Repeated details were removed throughout: the indexer is only named when one is known, a candidate is only listed when it differs from the release named in the card header, and the indexer and reason columns appear only when a run actually recorded them.
* On phones, run statistics are easier to read. Each figure is labelled above its value rather than beside it, and long summaries wrap by phrase instead of running together. Per-provider working time and per-provider rate are left out of the narrow layout, since both can be read from the values still shown.
* Provider shares are no longer printed on every row of the main view. Provider names remain, with the shares available in the provider popover and in the routing tables under run statistics.

## [1.3.19](https://github.com/needforseed1/nzbdavex/compare/v1.3.18...v1.3.19) (2026-07-24)

### Fixes

* Background health checks can no longer be held up by a single file. A file that could not be scheduled, whose first article was already gone, or whose check ended without a verdict is now given a verdict or a retry time instead of being retried continuously ahead of everything else.
* File checks no longer pause near completion when a provider stops responding part-way through a batch. The stalled connection is dropped after two seconds and only its unanswered articles move to another provider, instead of waiting for that provider to close the connection.
* A provider that loses a single connection is no longer set aside for the rest of a check. Only a provider that never answers is, so its remaining connections keep doing useful work.
* Large releases now get verification time proportional to their size. Previously a fixed budget could expire on every attempt, leaving those files reported as unverified after every retry.

### Improvements

* Health checks no longer pause connection upkeep on providers they are not using, so playback and preparation keep their ready connections while a check runs.

### Fixes

* Health checks now preserve pipelined article-status replies as they arrive and retire a connection if a partial batch is abandoned. Slow or interrupted batches can retain their successful work without leaving unread replies to interfere with later checks.

### Improvements

* Playback logs now correlate startup, seeks, first-byte timing, upstream and downstream stalls, connection waits, provider rotations, and backup-provider recovery in one request summary. This makes it possible to distinguish Usenet trouble from a slow player, proxy, or mobile connection.
* History can now be filtered by category. On-demand movie and series playback is shown separately from normal automation imports while retaining the physical categories expected by streaming integrations.

### Required AIOStreams setup

* In the AIOStreams NzbDav service settings, enter the NzbDavEx API key as `streaming:<NZBDAV API key>`. Keep the API key stored in NzbDavEx unchanged; the prefix is added only in AIOStreams so NzbDavEx can identify and categorize its streaming submissions.

## [1.3.17](https://github.com/needforseed1/nzbdavex/compare/v1.3.16...v1.3.17) (2026-07-23)

### Fixes

* Health checks now detect connected provider sockets that stop returning STAT responses and promptly retry only unanswered articles on another provider. This prevents an isolated stalled batch from holding the queue at 99% while preserving full article verification and treating provider outages as unverifiable rather than missing.

## [1.3.16](https://github.com/needforseed1/nzbdavex/compare/v1.3.15...v1.3.16) (2026-07-22)

This release replaces the fragile preparation and health-check fallback behavior in 1.3.15 with bounded, evidence-based provider routing. Normal complete releases retain the fast parallel path, while incomplete releases can consult backup providers without leaving queue work pinned indefinitely or treating an unavailable provider as proof that an article is missing.

### Fixes

* Bulk health checks now distribute primary lanes using established usable connections, keep failed probes out of normal batch chains, and let cold providers join after a successful late probe. Deferred checks refresh their warm capacity before starting, and foreground demand can continue growing beyond the initial ready-connection floor.
* Article verdicts now distinguish **confirmed missing** from **temporarily unverifiable**. Missing is reported only after every eligible provider answers; unavailable providers produce a bounded retryable result and cannot trigger an incorrect repair or poison the missing-article cache.
* Unresolved health batches receive one coordinated, time-bounded recovery pass. Cold plain Backup providers enter that pass directly instead of first burning a normal lane timeout, and their answers are included accurately in Watchdog provider statistics.
* First-segment preparation now uses one bounded provider pass with per-host backup admission, availability probing, and separate connection-acquisition and NNTP-command deadlines. Missing articles fail clearly, provider outages remain distinguishable, and a bad NZB no longer cycles indefinitely in the queue.
* The confirmed-missing cache now expires entries after six hours, caps itself at 100,000 segments, and still clears immediately when provider configuration changes.

### Improvements

* Queue rows show a restrained live notice only while preparation or health checking is actively consulting fallback providers. Completed recovery and failure details remain in the persistent Watchdog report.
* Watchdog records the full overlapped health runtime separately from the time health checking blocks after preparation. Compact cards show **Prep**, blocking **Health**, and their press-to-play **Total**; expanded statistics retain both health measurements and detailed preparation attempts, misses, unanswered checks, work time, and data use per provider.
* Existing providers can be saved without opening a test connection when their host, port, SSL mode, username, and password are unchanged. **Test Connection** remains available as a separate action and is still required for new or changed connection details.

### Notes

* A backup-heavy or genuinely incomplete NZB can take longer than a complete release because nzbdavex deliberately asks additional eligible providers before declaring an article missing. That search is bounded and its active fallback state is visible in the queue.
* A queue item can remain visible at 100% briefly after health checking finishes while nzbdavex creates WebDAV mount metadata and saves the import to its database. This local import phase is not a stalled provider health check.

## [1.3.15](https://github.com/needforseed1/nzbdavex/compare/v1.3.14...v1.3.15) (2026-07-19)

### Fixes

* Connection pools now keep bounded authentication handshakes running while foreground work reuses returned idle sockets, allowing health checks to grow rapidly beyond their initial warm connection count without trapping active work behind connection setup.
* Health-check STAT routing now accounts for queued acquisitions and separates connection-acquisition deadlines from command deadlines. Congested providers fail over promptly, freshly authenticated sockets receive a full command window, and unresolved batches receive one globally bounded recovery pass.
* Queue retries now wake at their advertised retry time instead of waiting for the next one-minute poll, and transient first-segment failures retry only the affected file instead of restarting all preparation work.

### Notes

* A queue item can remain visible at 100% briefly after health checking finishes while nzbdavex creates WebDAV mount metadata and saves the import to its database. This local import phase is not a stalled provider health check.

## [1.3.14](https://github.com/needforseed1/nzbdavex/compare/v1.3.13...v1.3.14) (2026-07-19)

### Improvements

* The Usenet provider overview now groups providers by role, shows pipeline overrides directly on each card, and keeps drag-and-drop ordering within the relevant provider group.

### Fixes

* Queue and health-check prewarming now establishes missing connections without borrowing authenticated idle sockets for a simultaneous validation burst, keeping foreground preparation and health work supplied.
* Ready-connection maintenance now refreshes the full idle target in rolling batches of four and runs only while the provider has no active or pending foreground work.
* Health-check STAT priming now samples at most four sockets per provider. Provider timeouts remain retryable, and canceled warmup cleanup cannot hold the queue indefinitely.

### Notes

* A queue item can remain visible at 100% briefly after its health check has completed while nzbdavex creates the WebDAV mount metadata and saves the final import to its database. This is local import work, not a stalled provider health check; import progress is not currently displayed separately.

## [1.3.13](https://github.com/needforseed1/nzbdavex/compare/v1.3.12...v1.3.13) (2026-07-18)

### Fixes

* Health checks now keep primary article checks on providers with established connections instead of reserving work for providers with no usable sockets, preventing checks from lingering at 99%.
* Stalled health-check batches now retry only unresolved articles with another provider and fail within a bounded time if no provider completes them.

## [1.3.12](https://github.com/needforseed1/nzbdavex/compare/v1.3.11...v1.3.12) (2026-07-17)

### Improvements

* Provider passwords can now be shown or hidden from inside the password field, making saved credentials easier to verify while keeping them hidden whenever the provider editor is opened.

## [1.3.11](https://github.com/needforseed1/nzbdavex/compare/v1.3.10...v1.3.11) (2026-07-17)

### Improvements

* Advanced Usenet settings can now control how many connections remain authenticated and ready on each Primary and Backup + health checks provider. Safe defaults keep 5 and 10 connections ready respectively, plain Backup providers remain recovery-only, and changes apply without restarting the app.
* Ready connections are refreshed every 30 seconds, while temporary connections opened for preparation, playback, or health checks still close after their normal idle period. The settings page shows the combined ready target and warns when higher values may compete with another download client using the same accounts.
* Playback priority now controls provider connection scheduling directly, so saved priority changes take effect immediately when playback competes with preparation or health checks.

## [1.3.10](https://github.com/needforseed1/nzbdavex/compare/v1.3.9...v1.3.10) (2026-07-17)

### Fixes

* Provider pools now restore a small validated connection reserve promptly after startup or idle expiry, keeping the first preparation and health check ready without waiting for a full warmup cycle.
* Health checks keep recovery capacity available for plain Backup providers even when health-capable providers fill the global connection limit. Backup connections are used only for unresolved articles and released afterward for normal work.
* Failed Watchdog attempts now expose the actual failure reason, the stage that stopped, partial preparation and health timings, and any provider activity captured before the failure.

## [1.3.9](https://github.com/needforseed1/nzbdavex/compare/v1.3.8...v1.3.9) (2026-07-16)

### Improvements

* Health-capable provider pools now establish their normal idle connection reserve after application startup, avoiding a fully cold first preparation and health check after a restart. Idle validation remains deliberately lightweight, and provider-setting reloads still wait for real demand.
* Warm validation connections is now one global budget shared proportionally across eligible providers. The setting shows the currently available health-check capacity, supports Automatic or a manual value from 1 to 512, and never uses more connections than are available.

## [1.3.8](https://github.com/needforseed1/nzbdavex/compare/v1.3.7...v1.3.8) (2026-07-16)

### Improvements

* Cold health checks now sample provider coverage first and fully warm only providers that can contribute. Each selected connection receives one lightweight article check instead of repeating the complete sample across every socket.
* Restarting the app or saving Usenet provider changes no longer opens large connection pools immediately. Connections ramp up aggressively when an NZB is queued, then normal idle maintenance begins after that real demand.
* Connection diagnostics now distinguish requested validation work from the number of connections confirmed warm.

## [1.3.7](https://github.com/needforseed1/nzbdavex/compare/v1.3.6...v1.3.7) (2026-07-16)

### Fixes

* NNTP connection setup now has a firm deadline and releases shared capacity when connecting, encryption, or authentication stalls. A failed provider can no longer leave the queue unable to start the current or following NZB.
* Preparation now routes around providers without usable connections and moves to another eligible provider after a bounded wait. Backup providers remain recovery paths and can rescue preparation when primary providers cannot serve an article.
* PAR2 recovery volumes no longer trigger unnecessary first-segment downloads during preparation. Their segment maps remain available, while the base PAR2 metadata used for filenames and sizes is still read normally.
* Versioned container releases now update the `latest` image tag automatically alongside the version, minor-version, and `stable` tags.

## [1.3.6](https://github.com/needforseed1/nzbdavex/compare/v1.3.5...v1.3.6) (2026-07-15)

### Fixes

* The bounded prep-to-health handoff now propagates cancellation through dedicated connection priming and primary-provider warmup. Foreground health lanes start immediately after the grace period even when a provider operation is slow to cancel, instead of remaining idle until the primer's five-second timeout.
* Late speculative cleanup is observed in the background and remains constrained by the shared connection budget. Regression coverage verifies that a warmup operation which ignores cancellation cannot block foreground health work.

## [1.3.5](https://github.com/needforseed1/nzbdavex/compare/v1.3.4...v1.3.5) (2026-07-15)

### Fixes

* Health checks no longer wait indefinitely for speculative connection warmup to finish. Preparation retains its warmup head start, but foreground health work takes over after a bounded 250 ms handoff, removing the slow first run seen with cold multi-provider pools without reducing health lanes, sampled coverage, or article verification.
* Added regression coverage for both an already-complete warmup and a stalled warmup cancelled at the foreground handoff.

## [1.3.4](https://github.com/needforseed1/nzbdavex/compare/v1.3.3...v1.3.4) (2026-07-15)

This release substantially reduces cold-start preparation and health-check time on multi-provider installations while putting firm bounds around NNTP connection creation and cleanup.

### Highlights

* Queue imports now establish and validate health-capable connections during preparation, then prime a bounded set with real `STAT` traffic before the full health check starts. Primary providers receive the same handoff after BODY preparation, avoiding the previous cold transition into health work.
* Bulk health checks qualify providers by sampled release coverage, wait briefly for enough useful capacity, and direct lanes toward providers that can contribute. Idle sockets held by non-contributors can be reclaimed temporarily and are restored after the check.
* A shared lifetime budget caps the application at 512 live NNTP sockets and 32 simultaneous handshakes across every provider pool and provider-graph reload. Connection creation, cancellation, maintenance, and disposal now drain safely instead of allowing overlapping speculative work to accumulate.

### Fixes and diagnostics

* Preparation skips known non-media and blocklisted files before first-segment work, removing large delays from sample, metadata, and other irrelevant payloads.
* Health-check-only remains readable as a legacy role, while the provider editor presents Primary and Backup + health checks as the supported operational choices. Plain Backup stays out of normal bulk health lanes but remains available as the final fallback for articles missing from the health-capable providers.
* Added an optional warm-validation concurrency control. Blank selects an automatic provider-aware value; manual values remain available for unusually large installations.
* The navigation connection bar now reports genuinely warm sockets—active or recently authenticated, validated, or used—instead of treating every open idle socket as immediately ready.
* Queue and Watchdog provider summaries stay within their columns, expose complete details on hover, and use clearer Found, Missing, Share, and Rate labels.
* Provider routing diagnostics now record sampled coverage, useful capacity, reclaimed sockets, restored pools, provider contribution, and end-to-end health throughput.

## [1.3.3](https://github.com/needforseed1/nzbdavex/compare/v1.3.2...v1.3.3) (2026-07-14)

### Fixes

* Health-only and backup-plus-health providers now prewarm 50% of their configured connections instead of the full allowance. Pools can still expand on demand, while startup authentication pressure, idle socket count, and baseline memory use are substantially reduced on high-connection installations.

## [1.3.2](https://github.com/needforseed1/nzbdavex/compare/v1.3.1...v1.3.2) (2026-07-14)

This release tightens provider recovery and live reconfiguration, removes several preparation stalls, and makes the resulting work substantially easier to inspect.

### Highlights

* Provider circuit breaking is concurrency-aware, recovers promptly from transient failure bursts, and uses a controlled STAT probe to restore providers isolated during BODY preparation.
* Provider graph reloads now drain active clients instead of disposing them underneath in-flight work.
* RAR preparation reuses retained prefixes, bounds expensive parser fallbacks, and avoids redundant full-volume reads for ordinary split archives.
* Watchdog entries persist expandable health-routing and preparation breakdowns, including provider shares, misses, failures, fallback counts, and phase timings.
* Settings metadata, shared validation, and frontend state handling were consolidated; provider testing remains mandatory before save, while connection and health-pipeline benchmark recommendations are shown independently.

### Fixes

* Shared-host provider accounts keep independent bandwidth histories through stable provider IDs.
* Queue imports warm eligible provider connections earlier, and health-only providers retain their configured authenticated capacity between jobs.
* Browsers without `crypto.randomUUID()` can create providers and indexers and regenerate API keys.
* Watchdog timing distinguishes health checks that did not run from completed checks.

## Local fork changes versus upstream (2026-07-10–2026-07-14)

This section records changes in this repository that are not yet present in the `qooode/nzbdavex` upstream repository. The work focuses on getting from an added NZB to verified, playable content faster, making high-connection Usenet setups more predictable, and completing an application-wide settings audit.

### Faster preparation and health checks

* NZB preparation now starts promptly and spreads work across eligible providers based on available connection capacity.
* Article health checks use bulk, pipelined `STAT` batches instead of checking articles one at a time. Batches remain intact when work falls back to another provider.
* Health-check lanes and pipeline depth can be tuned independently from playback. Providers can override the global pipeline depth.
* A per-provider health pipeline benchmark measures throughput and reliability, then recommends a suitable depth.
* Providers can be marked as health-check-only. This is useful for fast block or trial accounts because `STAT` checks transfer very little data and the account is kept out of playback traffic.
* Partial-coverage health providers are admitted when their measured STAT speed still reduces total completion time; their misses fall directly through to a full-coverage provider instead of being repeated across similar partial accounts.
* The default Usenet connection limit is now 64 and remains configurable.
* File-size probes read only the required yEnc header instead of waiting for an entire article to be cached, removing an intermittent processor-tail delay during prep.
* Eager RAR prep parses continuation headers directly from the 16KB prefix already retained during initial inspection, avoiding a second full BODY download for nearly every ordinary split volume. Final and multi-file boundary volumes retain the full scan, and memory-heavy parser fallbacks are capped independently of very large prep-connection budgets.
* Queue imports begin warming Pool provider connections as soon as an NZB arrives, up to the configured queue connection budget.
* Health-only and backup-plus-health providers now keep their full configured connection allowance authenticated between jobs, so the first Farm- or block-backed health check starts at full capacity. Plain backup providers remain cold and recovery-only.

### More reliable connections and failover

* Frequently used provider connections are prewarmed and retained between jobs, reducing repeated connection and authentication delays.
* Connection creation is bounded so a cold start does not overwhelm a provider, while queued work can immediately reuse connections that become idle.
* Provider-reported connection limits reduce that provider's effective pool capacity without stopping other successful connection attempts.
* Cancelled connection attempts no longer leak pool capacity, and concurrent connection handshakes can no longer incorrectly disable a provider.
* Incomplete pipelined batches now count as provider failures. Repeated partial failures trip the provider circuit breaker, and later batches rotate to another eligible provider.
* Successfully completed pipelined batches return their healthy connection to the pool instead of reconnecting for the next batch.
* Provider circuit breaking is now concurrency-aware: a few simultaneous socket timeouts during a large prep job no longer sideline an otherwise healthy provider, while serial and widespread failures still trip promptly. Successful fresh-socket retries no longer count as failed logical operations, and successful work already in flight now immediately recovers a provider tripped by a transient failure burst.
* A provider tripped by BODY preparation receives one controlled STAT recovery probe at the health-phase boundary. A successful lightweight probe restores its health capacity immediately; a failed probe remains isolated behind the circuit breaker.
* Legacy host-keyed bandwidth history is no longer duplicated across multiple provider accounts that share the same NNTP hostname. Shared-host providers now use their stable IDs for independent usage and burn-rate accounting.

### Diagnostics

* Connection and health-check logging now includes enough provider, lane, batch, and timing detail to diagnose stalls and unreliable pipelining.
* Queue percentages now update inline with completed work instead of lagging behind prep at 48–49% while callbacks drain in the background.
* Overlapped health timing now stops when STAT work finishes, rather than including time spent waiting for prep processors.
* Watchdog timing now labels a category-based health check that did not run as **Not run** instead of showing an ambiguous dash beside a valid prep time.
* Completed Watchdog summaries are now clickable and persist an expandable health-routing breakdown with per-account probe coverage, bulk article allocation, share, misses, failures, and STAT rate.
* New Watchdog entries also persist an expandable prep breakdown: queue wait, first-segment, PAR2, RAR-mapping and file-processing timings, plus first-segment provider article/data shares and fallback count.
* The in-app log view shows newest entries first.
* Live prep/health-check provider attribution now converts internal stable UUIDs back to configured provider hostnames and nicknames in queue, history, and Watchdog displays. Live usage lists include only providers that actually served articles instead of padding the list with every configured provider at 0%.

### Settings experience

* Usenet provider setup now uses clear operational roles and integrates protocol overrides and all provider benchmarks into the normal edit workflow.
* Queue preparation now always balances across Primary providers; the redundant routing toggle was removed.
* Bulk health checks use all health-eligible provider capacity, weighted by measured STAT speed and open connections.
* Each provider's role controls health-check participation: **Backup + health checks** joins bulk STAT work, while plain **Backup** remains recovery-only.
* Provider action tooltips appear promptly instead of waiting for the browser's native tooltip delay.
* Prep connection limits are optional; Automatic remains the default and recommended behavior.

### Settings audit, validation, and safety

* Every settings area was reviewed across the frontend, database-backed configuration, nested provider/indexer models, hidden switches, and operational environment variables. The detailed findings and disposition are recorded in `docs/settings-audit.md` and `docs/settings-review-summary.md`.
* Settings now load effective backend values and metadata from a typed registry instead of duplicating defaults in the frontend. Metadata includes the value source (stored, environment, or default), data type, allowed range or choices, secret status, and restart requirement.
* Shared settings saves now report backend failures correctly, validate dependent values across tabs, reject malformed JSON and invalid embedded models or regular expressions, and parse scalar values consistently.
* Creating providers or indexers and regenerating SAB API keys now works in browsers that provide Web Crypto randomness but do not implement `crypto.randomUUID()`.
* Secret values returned to the UI are masked more consistently, including WebDAV and rclone credentials, so visiting and saving a settings page does not expose or accidentally replace them.
* Provider spreading, block-account cap initialization, credential-test races, indexer quota/RPM enforcement, proxy failure behavior, and request timeout handling were corrected.
* Warden, Watchtower, Search Profiles, Arr monitoring, rclone, SAB path containment, maintenance operations, and container startup received settings-related correctness and safety fixes.
* Frontend session keys persist across restarts, operational environment values receive stricter validation, disabling authentication produces a visible warning, release versions are consistent, and database backups use a consistent SQLite snapshot of the main database.

### Settings organization and cleanup

* Usenet connection budgets, streaming priority, article buffering, and decoded segment-cache controls moved from WebDAV to a clearer, full-width **Usenet → Advanced performance** disclosure. Concurrency, streaming/cache, provider-routing, and pipelining subsections have restrained visual grouping without the previous vertical accent line.
* The prep connection limit no longer has a separate enable toggle: blank directly means Automatic. Decoded segment caching is documented as recommended for Nuvio-style streaming when backed by fast local SSD/NVMe storage.
* Public Base URL moved out of the SAB page and now sits with Search Profiles, which generate and display most public adapter and playback URLs. The stored `general.base-url` key and inferred-value behavior are unchanged.
* The unreachable Library settings route was removed while retaining the underlying `media.library-dir` control where it is still used by Repairs and Maintenance.
* The duplicate global Retrieve User-Agent control was removed from SAB. Indexers is now the canonical UI for the separate global Search and Retrieve identities and their per-indexer overrides.
* The legacy blob-migration panel is now status-only and appears only while legacy database blobs remain. Automatic migration and its progress channel remain available for restored legacy databases.
* Provider data usage is presented as a compact inline status strip instead of a large panel.

### Configuration migrations and stable identity

* Legacy `play.exclude-patterns` is migrated to `search.exclude-patterns` only when the current key is absent, then removed. An explicitly stored empty current value remains authoritative.
* Legacy per-indexer `UserAgent` values are migrated into missing Search and Retrieve User-Agent fields without overwriting explicit values; the old alias is removed while unknown indexer fields are preserved.
* Providers and indexers now receive persistent UUIDs. Provider usage, caps, failover metrics, connection snapshots, and frontend identity use provider IDs, while quota/RPM state, Search Profile references, cached candidates, and Watchtower pointers use indexer IDs.
* Existing provider host metrics remain readable during transition, and database migrations convert name-based indexer hits and Search Profile references to stable IDs.
* The one-time `UPGRADE=0.6.0` acknowledgement remains supported for irreversible upgrades from legacy databases; it is documented as migration safety rather than a normal tuning setting.

### Watchtower active-set behavior

* Watchtower's active-set cap now enforces a real least-recently-used warm/cold set. Lowering the cap cools the least recently accessed ready entries, and new resolutions make room using the same policy.
* Cold entries retain their verified winner and promote immediately when accessed, avoiding a needless re-resolution while keeping the configured warm-set bound meaningful.
* Wanted items now persist their last-access time and expose the cold state needed for deterministic rotation and UI status.

### Verification

* Added regression coverage for settings parsing and validation, provider routing, indexer quotas, Warden behavior, Watchtower active-set rotation, path safety, proxy handling, and coalesced NZB fetches.
* The current local change set passes all 140 backend tests, frontend type generation and TypeScript checks, the frontend production build, container entrypoint syntax checking, workflow YAML parsing, and `git diff --check`.

## [1.2.0](https://github.com/qooode/nzbdavex/compare/v1.1.0...v1.2.0) (2026-06-17)

Adds **Watchtower** — a time-shifted watchdog that keeps the titles on your lists pre-resolved and verified so the first read lands on a known-good release with no search at request time — alongside a major **Warden** expansion (GitHub backup, remote sources, import/export), per-indexer search/retrieve user agents with authenticated proxies, smarter search-profile fallback and identity matching, and a round of read-path and connection-pool reliability work.


### Highlights

1. **Watchtower: keep your lists ready before you ask.** A new background service pre-resolves the titles on your lists to a healthy release and re-verifies them over time, so a request lands on a known-good release with no search on the hot path — the same watchdog ranker and STAT health check, run *ahead* of time instead of on demand. It is pointer-only by design (it stores the winning NZB's segment map and a small verified shortlist, never the file itself) and `resolve-only` by default, so nothing downloads until a title is actually requested. Sources are agnostic: a manual IMDb id, any Stremio catalog URL (Trakt, MDBList, Letterboxd, and anything wrapped as a catalog addon), a URL/JSON list, or a whole series expanded into episodes via TVmaze with finished seasons warmed as a single season bundle. A dedicated Watchtower page shows the wanted-set live, and a Settings tab exposes the full `watchtower.*` tuning surface. ([abd53d5](https://github.com/qooode/nzbdavex/commit/abd53d5), [c5bdc0f](https://github.com/qooode/nzbdavex/commit/c5bdc0f), [75b16e5](https://github.com/qooode/nzbdavex/commit/75b16e5), [100eee3](https://github.com/qooode/nzbdavex/commit/100eee3), [b258aca](https://github.com/qooode/nzbdavex/commit/b258aca))
2. **Warden, grown into a portable, multi-source filter list.** The dead-release filter gains scheduled backup and restore to a GitHub repo, remote fingerprint sources with per-source trust levels (full/corroborate/observe) that refresh on their own cadence, bulk import/export of those sources as a shareable JSON bundle, gzip-compressed fingerprint import/export, drag-and-drop import, and backbone-scoped filtering that only applies a source when its provider matches one of yours. ([6b7d3c2](https://github.com/qooode/nzbdavex/commit/6b7d3c2), [3eff1cd](https://github.com/qooode/nzbdavex/commit/3eff1cd), [567ed2d](https://github.com/qooode/nzbdavex/commit/567ed2d), [1bc001d](https://github.com/qooode/nzbdavex/commit/1bc001d), [125e975](https://github.com/qooode/nzbdavex/commit/125e975), [631b755](https://github.com/qooode/nzbdavex/commit/631b755))
3. **Per-indexer user agents and authenticated proxies.** Each indexer can now carry its own search and retrieve user agent (blank falls back to the global default), proxy URLs may embed `user:pass@` credentials, and the HTTP pool was rebuilt on `SocketsHttpHandler` with connection-lifetime and keep-alive tuning plus a one-shot retry on transient failures, so flaky indexers and authenticated proxies behave. ([be18f22](https://github.com/qooode/nzbdavex/commit/be18f22), [c23fec1](https://github.com/qooode/nzbdavex/commit/c23fec1), [43548ff](https://github.com/qooode/nzbdavex/commit/43548ff), [3920eaf](https://github.com/qooode/nzbdavex/commit/3920eaf))
4. **Smarter search profiles.** Movies and TV now get independent fallback modes and thresholds, series results are filtered against the canonical title (`FilenameMatcher` identity verification) to cut cross-show false positives, and Watchtower's already-verified pick is boosted to the top of the candidate list when present. ([16fecb2](https://github.com/qooode/nzbdavex/commit/16fecb2), [c1c8619](https://github.com/qooode/nzbdavex/commit/c1c8619), [b258aca](https://github.com/qooode/nzbdavex/commit/b258aca), [b460138](https://github.com/qooode/nzbdavex/commit/b460138))


### Features

* **Watchtower engine:** source-agnostic wanted-set built from a three-loop background service (sync, resolve, keep-fresh) over new `ListSource`/`WantedItem` models, warming `PreflightCache` with the verified winner so `ProfilePlayController` hits it instantly; bounded by an active warm-set cap, daily resolve budget, and per-resolve grab cap, and reusing `IndexerHitTracker`/`NewznabRateLimiter` for the same per-indexer safety as the watchdog. ([abd53d5](https://github.com/qooode/nzbdavex/commit/abd53d5), [75b16e5](https://github.com/qooode/nzbdavex/commit/75b16e5), [165dc16](https://github.com/qooode/nzbdavex/commit/165dc16), [10b8339](https://github.com/qooode/nzbdavex/commit/10b8339))
* **Watchtower sources & series:** manual IMDb add, Stremio catalog discovery (`WatchtowerDiscoverController` parses addon manifests), URL/JSON lists, and whole-series expansion via TVmaze with `series-scope` bounding, finished seasons warmed as a single season bundle, and a `season-bundle-fallback` to per-episode warming. ([c5bdc0f](https://github.com/qooode/nzbdavex/commit/c5bdc0f), [3b89593](https://github.com/qooode/nzbdavex/commit/3b89593), [100eee3](https://github.com/qooode/nzbdavex/commit/100eee3), [9d755f2](https://github.com/qooode/nzbdavex/commit/9d755f2))
* **Warden backup:** `WardenBackupService` pushes a compressed `.ndjson.gz` of your list (local or merged scope) to a GitHub repo on a 1–30 day schedule with content-hash dedup, plus manual back-up-now and restore from the Warden settings. ([3eff1cd](https://github.com/qooode/nzbdavex/commit/3eff1cd), [b4f443c](https://github.com/qooode/nzbdavex/commit/b4f443c), [b97ab5b](https://github.com/qooode/nzbdavex/commit/b97ab5b))
* **Warden remote sources:** `WardenRemoteSourceService` tracks multiple remote fingerprint URLs, each with its own trust level, enable toggle, ETag-cached refresh on a 1–720 hour cadence, and manual refresh; bulk import/export of the source set as a JSON bundle. ([567ed2d](https://github.com/qooode/nzbdavex/commit/567ed2d), [0733c63](https://github.com/qooode/nzbdavex/commit/0733c63), [1bc001d](https://github.com/qooode/nzbdavex/commit/1bc001d))
* **Warden import/export & scope:** import `.ndjson`/`.ndjson.gz` merged or as separate sources, export local or merged-and-deduped, gzip on the wire, drag-and-drop in the UI, and a `warden.backbone-scope` toggle that applies remote/imported sources only when their backbone provider (matched by `RootDomain`) is one of yours. ([125e975](https://github.com/qooode/nzbdavex/commit/125e975), [7b159a5](https://github.com/qooode/nzbdavex/commit/7b159a5), [631b755](https://github.com/qooode/nzbdavex/commit/631b755), [799c38e](https://github.com/qooode/nzbdavex/commit/799c38e))
* **Indexer user agents & proxy:** separate `SearchUserAgent`/`RetrieveUserAgent` per indexer with global fallback, `AddUrlRequest` honoring per-indexer agent and proxy, and clearer settings guidance. ([be18f22](https://github.com/qooode/nzbdavex/commit/be18f22), [c23fec1](https://github.com/qooode/nzbdavex/commit/c23fec1), [43548ff](https://github.com/qooode/nzbdavex/commit/43548ff), [98d20fb](https://github.com/qooode/nzbdavex/commit/98d20fb))
* **Search profile fallback:** independent movie/TV fallback modes with their own minimum-result thresholds (legacy single-threshold config auto-migrated), with per-indexer query estimates surfaced in the fallback help text. ([16fecb2](https://github.com/qooode/nzbdavex/commit/16fecb2), [c1c8619](https://github.com/qooode/nzbdavex/commit/c1c8619), [12985ad](https://github.com/qooode/nzbdavex/commit/12985ad))


### Performance & reliability

* Fast seek in `NzbFileStream`: estimate the target segment from file size and probe yEnc headers instead of scanning, so in-file seeks land quickly. ([9d72a08](https://github.com/qooode/nzbdavex/commit/9d72a08))
* `DavMultipartFileStream` resolves trailing RAR volumes in the background so the first read returns on byte 0 immediately, with on-demand resolution covering later seeks and pre-warm errors never breaking a read. ([fa9f8a8](https://github.com/qooode/nzbdavex/commit/fa9f8a8))
* Separate on-demand-read and queue connection semaphores in `DownloadingNntpClient`/`MultiConnectionNntpClient`, so queue work no longer competes with on-demand reads against the provider connection limit. ([02976ae](https://github.com/qooode/nzbdavex/commit/02976ae))
* `NzbFetchCoalescer` deduplicates concurrent NZB downloads by URL and `PlayResolutionCoalescer` collapses concurrent resolves of the same content, cutting redundant indexer fetches and duplicate work during request bursts. ([0b7436e](https://github.com/qooode/nzbdavex/commit/0b7436e), [963e92b](https://github.com/qooode/nzbdavex/commit/963e92b))
* `NewznabClient` retries once on transient network errors, and the `SocketsHttpHandler` pool adds keep-alive probing to detect dead peers faster. ([3920eaf](https://github.com/qooode/nzbdavex/commit/3920eaf))
* Disable SQLite connection pooling in `DavDatabaseContext` to avoid concurrency stalls under load. ([e2ba41c](https://github.com/qooode/nzbdavex/commit/e2ba41c))
* Stremio catalog fetching paginates (deduping by `type:id`, with a page ceiling and item cap) so large lists enumerate fully. ([1cd7da4](https://github.com/qooode/nzbdavex/commit/1cd7da4))
* Tighter read verification with per-segment STAT timeouts that release a stalled provider connection. ([8a9ec1a](https://github.com/qooode/nzbdavex/commit/8a9ec1a), [2c4c9b9](https://github.com/qooode/nzbdavex/commit/2c4c9b9))


### Documentation

* Add `docs/watchtower.md` documenting the design, sources, safety model, and full `watchtower.*` configuration. ([48c0b72](https://github.com/qooode/nzbdavex/commit/48c0b72))
* Document IPv6 support in the README and setup guide, and extend the Docker CI workflow to mirror images to Docker Hub. ([1879dd1](https://github.com/qooode/nzbdavex/commit/1879dd1))

## [1.1.0](https://github.com/qooode/nzbdavex/compare/v1.0.0...v1.1.0) (2026-06-01)

Builds on the 1.0.0 foundation with an on-disk segment cache, a live failover-savings dashboard, smarter title resolution (TMDB and anime), and paginated queue/history views, plus a round of streaming reliability and performance work.


### Highlights

1. **On-disk segment cache.** davex can now persist decoded Usenet segments to disk and serve repeat reads from the cache instead of refetching them from your provider, cutting provider load and speeding up re-reads. Enable it from the WebDAV settings, with a configurable cache path and maximum size. ([876f226](https://github.com/qooode/nzbdavex/commit/876f226), [fc6a2b1](https://github.com/qooode/nzbdavex/commit/fc6a2b1), [0ad8e54](https://github.com/qooode/nzbdavex/commit/0ad8e54))
2. **Failover-savings dashboard.** A new Overview panel quantifies how often provider failover rescued a read: articles recovered, reads saved, a per-provider rescuer ranking, peak-rescue stats, and a cumulative saves trend over time, all backed by new metrics that persist across restarts. ([d4fe020](https://github.com/qooode/nzbdavex/commit/d4fe020), [925bffd](https://github.com/qooode/nzbdavex/commit/925bffd), [2614782](https://github.com/qooode/nzbdavex/commit/2614782))
3. **Smarter title resolution: TMDB and anime.** Search profiles now resolve TMDB IDs (rewritten to IMDb/TVDB queries) and fall back to community anime-list mappings when Kitsu's data is incomplete, with an added Wikidata fallback and a TVDB name-search last resort, so more requests find a match. ([7402f76](https://github.com/qooode/nzbdavex/commit/7402f76), [06e8c22](https://github.com/qooode/nzbdavex/commit/06e8c22), [b7ae972](https://github.com/qooode/nzbdavex/commit/b7ae972))
4. **Paginated queue and history.** The Queue and History tables now paginate with navigation controls instead of loading everything at once, with clearer live-update status. ([3a1cfba](https://github.com/qooode/nzbdavex/commit/3a1cfba), [7ffc6ad](https://github.com/qooode/nzbdavex/commit/7ffc6ad))


### Features

* **Segment cache:** disk-backed cache of decoded segments in `UsenetStreamingClient`, with cache status/path/size wired through `ConfigManager` and new WebDAV settings (enable, path, max size) including validation. ([876f226](https://github.com/qooode/nzbdavex/commit/876f226))
* **Failover metrics & dashboard:** `FailoverSaves` tracking on read sessions and provider rollups, a `FailoverBlock` in the overview stats response, miss/edge tracking with new database migrations, and the FailoverSaves panel with rescuer ranking, peak-rescue, and a saves trend. ([d4fe020](https://github.com/qooode/nzbdavex/commit/d4fe020), [925bffd](https://github.com/qooode/nzbdavex/commit/925bffd), [bf13a97](https://github.com/qooode/nzbdavex/commit/bf13a97), [ac5dbac](https://github.com/qooode/nzbdavex/commit/ac5dbac), [c65f493](https://github.com/qooode/nzbdavex/commit/c65f493), [db47f36](https://github.com/qooode/nzbdavex/commit/db47f36), [2614782](https://github.com/qooode/nzbdavex/commit/2614782))
* **TMDB resolver:** `TmdbIdResolver` singleton, `tmdb` id-prefix support in the profile manifest, and TMDB→IMDb/TVDB query building in `SearchProfileService`. ([7402f76](https://github.com/qooode/nzbdavex/commit/7402f76))
* **Anime list mapping:** `AnimeListMappingResolver` plus an `ExternalIdResolver` title fallback that consults community datasets when Kitsu's mapping is incomplete, used as a last-resort search query. ([06e8c22](https://github.com/qooode/nzbdavex/commit/06e8c22))
* **Resolver fallbacks & caching:** Wikidata fallback in `ImdbTitleResolver`, a TVDB name-search last resort, multiple fallback query variants, and in-memory caching of resolved IDs with a reduced 6s HTTP timeout. ([b7ae972](https://github.com/qooode/nzbdavex/commit/b7ae972), [2d2a0c7](https://github.com/qooode/nzbdavex/commit/2d2a0c7))


### Performance & reliability

* Drain each segment into memory in `MultiSegmentStream` so the connection returns to the pool immediately and following segments prefetch. ([e52166b](https://github.com/qooode/nzbdavex/commit/e52166b))
* Fail fast on a definitively missing first segment, and retry transient segment failures (up to two attempts) before zero-filling, so the player surfaces a real error instead of silently corrupt playback. ([88d8e16](https://github.com/qooode/nzbdavex/commit/88d8e16), [871843c](https://github.com/qooode/nzbdavex/commit/871843c))
* Resolve lazy RAR files in `DatabaseStoreMultipartFile` when metadata still shows pending parts. ([b1a0c61](https://github.com/qooode/nzbdavex/commit/b1a0c61))
* Use hourly rollup data for long Overview windows (7 days and up) and hide widgets that would otherwise show misleading data. ([7dd8cd4](https://github.com/qooode/nzbdavex/commit/7dd8cd4))
* Rework the activity heatmap to aggregate by local days and weeks correctly and build its grid without the extra lookup map. ([ebb587f](https://github.com/qooode/nzbdavex/commit/ebb587f))


### Documentation

* Rename NzbDav to NzbDavEx across the README, setup guide, and issue templates, and switch the documented Docker image tag from `:latest` to `:stable`. ([17ee7fc](https://github.com/qooode/nzbdavex/commit/17ee7fc))

## [1.0.0](https://github.com/qooode/nzbdavex/releases/tag/v1.0.0) (2026-05-28)

**First official release of davex.** davex is an independent fork of [nzbdav](https://github.com/nzbdav-dev/nzbdav), rebuilt into a fast on-demand usenet client with a token-scoped search API, self-healing content resolution, and a live observability dashboard. This release captures everything the fork added since it diverged from nzbdav 0.6.4.


### Highlights

1. **Search Profiles: a token-scoped, multi-adapter search API.** Each profile exposes its own Newznab adapter, JSON search, and NZB proxy endpoints behind a scoped token, so *arr apps and other external clients can search and fetch straight from davex. This is the backbone of the fork. ([93e61fc](https://github.com/qooode/nzbdavex/commit/93e61fc), [81e6e20](https://github.com/qooode/nzbdavex/commit/81e6e20))
2. **Watchdog: self-healing resolution with a live dashboard.** When a client requests an item, davex works down the ranked candidates across your indexers and providers and automatically falls through dead, incomplete, or excluded releases until one resolves, so a single bad release no longer breaks the request. The Watchdog page shows it happening live: every click grouped into its attempts with indexer, provider, size, outcome, fail reason, and timing, plus the winning release and how fast it resolved. Filter by live, resolved, failed, or excluded, and the whole history persists across restarts. ([476484a](https://github.com/qooode/nzbdavex/commit/476484a), [874681b](https://github.com/qooode/nzbdavex/commit/874681b), [6bb315f](https://github.com/qooode/nzbdavex/commit/6bb315f), [6f805ad](https://github.com/qooode/nzbdavex/commit/6f805ad))
3. **Live Overview dashboard.** A real-time control center built from scratch: throughput chart, error donut, activity heatmap, provider and indexer scoreboards, lifetime totals, and an active-reads panel showing exactly what is being served right now, all pushed live over WebSocket. ([93e89b7](https://github.com/qooode/nzbdavex/commit/93e89b7), [3130a89](https://github.com/qooode/nzbdavex/commit/3130a89), [051112f](https://github.com/qooode/nzbdavex/commit/051112f))
4. **Preflight verification.** davex can pre-verify the top search candidates and cache their NZB bytes before a client ever connects, so the first read lands on a known-good release. Mode, candidate count, TTL, and max indexer wait are all configurable. ([e4ae7cc](https://github.com/qooode/nzbdavex/commit/e4ae7cc))
5. **Size-aware content variants.** When the same title shows up as several releases, the variant resolver keeps the best one by size (with configurable tolerance and eviction) instead of re-downloading duplicates. ([2e6951c](https://github.com/qooode/nzbdavex/commit/2e6951c))
6. **Faster RAR access.** Lazy RAR mounting parses only the first volume at import and defers the rest to first read, dropping click-to-mount from roughly 5 to 15 seconds down to 1 to 2 seconds on typical releases. Trailing volumes then pre-warm in the background so the first read no longer stutters. Toggle via `api.lazy-rar-parsing`; unsupported archives fall back to the eager processor automatically. ([18f6a67](https://github.com/qooode/nzbdavex/commit/18f6a67), [88f6a14](https://github.com/qooode/nzbdavex/commit/88f6a14))
7. **Provider usage tracking and data caps.** Track each Usenet provider's usage against a configurable data cap, toggle providers on and off, and give them nicknames, all surfaced in the client and on the scoreboards. ([1855512](https://github.com/qooode/nzbdavex/commit/1855512), [989673a](https://github.com/qooode/nzbdavex/commit/989673a), [3f53915](https://github.com/qooode/nzbdavex/commit/3f53915), [17ce0b9](https://github.com/qooode/nzbdavex/commit/17ce0b9))


### Features

**Search and indexers**

* ID resolvers for TVDB, IMDb titles, and external IDs, with a configurable query fallback when the first search returns too few results. ([60896c6](https://github.com/qooode/nzbdavex/commit/60896c6), [6d7397f](https://github.com/qooode/nzbdavex/commit/6d7397f), [f0b54b3](https://github.com/qooode/nzbdavex/commit/f0b54b3))
* Strict matching to cut false positives, plus per-indexer category overrides (extra movie/TV categories and an ignore-filter toggle). ([4fa8222](https://github.com/qooode/nzbdavex/commit/4fa8222), [d31404f](https://github.com/qooode/nzbdavex/commit/d31404f))
* Result filtering by age and grab count, with richer result metadata. ([174e7cb](https://github.com/qooode/nzbdavex/commit/174e7cb), [0d393fc](https://github.com/qooode/nzbdavex/commit/0d393fc))
* Per-indexer request timeouts, custom User-Agent, and proxy support, plus a Newznab rate limiter and an NZB resolution cache. ([2335550](https://github.com/qooode/nzbdavex/commit/2335550), [e9e2d4a](https://github.com/qooode/nzbdavex/commit/e9e2d4a), [9c1bb8f](https://github.com/qooode/nzbdavex/commit/9c1bb8f), [c451079](https://github.com/qooode/nzbdavex/commit/c451079))
* Indexer API-usage tracking: hits against each indexer's configured limits, shown on the Overview and Indexer settings. ([0f17473](https://github.com/qooode/nzbdavex/commit/0f17473))

**Content delivery**

* New profile delivery pipeline with active read sessions and a session registry. ([051112f](https://github.com/qooode/nzbdavex/commit/051112f), [6212172](https://github.com/qooode/nzbdavex/commit/6212172))
* Suffix-length range requests (`bytes=-N`), video-resolution caching, extended content-type mappings, and Cache-Control headers. ([f06f896](https://github.com/qooode/nzbdavex/commit/f06f896), [3f8173e](https://github.com/qooode/nzbdavex/commit/3f8173e), [ba0749f](https://github.com/qooode/nzbdavex/commit/ba0749f))

**Observability**

* Live log viewer that pushes backend logs over WebSocket in real time, with download. ([ef0111b](https://github.com/qooode/nzbdavex/commit/ef0111b))
* Transfer metrics (bytes served and throughput) feeding the live dashboard. ([67f1016](https://github.com/qooode/nzbdavex/commit/67f1016), [ade1815](https://github.com/qooode/nzbdavex/commit/ade1815))

**UI and settings**

* Rebrand from nzbdav to davex with refreshed branding and app icons. ([17db1a4](https://github.com/qooode/nzbdavex/commit/17db1a4), [7596bc4](https://github.com/qooode/nzbdavex/commit/7596bc4), [b7b2dd4](https://github.com/qooode/nzbdavex/commit/b7b2dd4))
* Reworked Indexers settings (card layout and modal), an advanced settings tab with accordion, a cleaner SABnzbd settings page, and an explore route with a toolbar, multi-select, and delete. ([c808876](https://github.com/qooode/nzbdavex/commit/c808876), [166bf94](https://github.com/qooode/nzbdavex/commit/166bf94), [7b2002e](https://github.com/qooode/nzbdavex/commit/7b2002e), [9faedbb](https://github.com/qooode/nzbdavex/commit/9faedbb))
* Custom checkboxes and toggle switches across the app. ([49213ab](https://github.com/qooode/nzbdavex/commit/49213ab))

**Packaging**

* Multi-arch Docker images (`linux/amd64` and `linux/arm64`) published to GHCR with `edge` and semver tags, and removal of the legacy workflows and Dependabot config. ([6317dcc](https://github.com/qooode/nzbdavex/commit/6317dcc), [b5c49c1](https://github.com/qooode/nzbdavex/commit/b5c49c1))


### Bug Fixes

* forward `/adapters/*` to the backend so addon manifest and Newznab URLs stop 404ing. ([e42f9d8](https://github.com/qooode/nzbdavex/commit/e42f9d8))
* harden `MultiSegmentStream` and handle NNTP read timeouts more gracefully. ([51c6c1b](https://github.com/qooode/nzbdavex/commit/51c6c1b), [817cccd](https://github.com/qooode/nzbdavex/commit/817cccd))
* lazy RAR resolver: skip SharpCompress seek-past-data stalls and serialize concurrent persistence. ([f04113a](https://github.com/qooode/nzbdavex/commit/f04113a), [7f4c57e](https://github.com/qooode/nzbdavex/commit/7f4c57e))
* negative-cache failed WebDAV item lookups and return structured request errors. ([8e8a2e8](https://github.com/qooode/nzbdavex/commit/8e8a2e8), [d875049](https://github.com/qooode/nzbdavex/commit/d875049))
* drop static `XElement` references in WebDAV property managers to avoid cross-request races. ([14fbaaf](https://github.com/qooode/nzbdavex/commit/14fbaaf))
* cap search results at 100, normalize titles, and raise the regex timeout for exclude-pattern matching. ([ff6e10c](https://github.com/qooode/nzbdavex/commit/ff6e10c), [77c8176](https://github.com/qooode/nzbdavex/commit/77c8176), [d52aea7](https://github.com/qooode/nzbdavex/commit/d52aea7))
* cancel in-flight verify tasks more reliably, with consistent route paths and NWebDav path-segment exclusions. ([216b5d5](https://github.com/qooode/nzbdavex/commit/216b5d5), [7467446](https://github.com/qooode/nzbdavex/commit/7467446), [ce6f177](https://github.com/qooode/nzbdavex/commit/ce6f177))
