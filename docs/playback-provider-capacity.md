# Playback routing during connection-pool growth

Playback can issue a burst of read-ahead requests after a start or seek. A
provider's configured connection limit can be much larger than the number of
authenticated sockets it currently has. Routing against that limit allowed
requests to accumulate behind a small pool while another provider could serve
them immediately.

High-priority playback now selects providers using ready idle capacity, pending
requests and established connections. Account roles remain authoritative, and
configured cascade priority still applies when peers both have ready capacity.
When pooled providers are busy, demand is balanced against live capacity. Queue
preparation and full health verification retain their existing routing.

A waiting acquisition checks for a ready pooled peer after 100 ms and then every
50 ms. It can move to that peer before sending an NNTP command. This check does
not interrupt an article that is already being received. When no peer is ready,
normal connection growth and the existing timeout budget remain available.
If the alternative lacks the article, a deferred primary is retried once before
backup accounts, using the remaining original budget. Unstarted pipeline chunks
can move intact; already returned data is not requested again.

Cancellation after acquisition but before command dispatch returns the unused
socket. Cancellation of an unfinished NNTP response still discards that socket
to preserve protocol synchronization. A late connection-factory result after
cancelled acquisition is observed and disposed; its capacity reservation stays
owned until the factory exits.

The shared handshake queue gives waiting playback priority over queued prep and
health acquisitions. Handshakes already running finish normally, and the total,
foreground and speculative creation limits remain enforced. Full article health
verification still runs; this only changes which queued connection starts next.

When an idle socket satisfies an acquisition, any replacement still waiting for
global admission is withdrawn before its factory can start. A replacement whose
handshake has already started can finish for the pool, retaining its per-provider
creation permit until completion. This keeps detached work within the same
16-per-provider creation limit instead of allowing queued attempts to accumulate
up to the provider's entire connection limit.

The original Unraid observation had Eweka at three live, busy connections with
19 queued acquisitions. The preceding seek cancelled read-ahead, but the logs
do not identify the exact reason for every removed socket. Regression tests use
controlled pools and command/handshake barriers to reproduce the small-pool
burst, a peer becoming ready during acquisition, missing-article fallback,
account-role and priority behavior, cancellation races and late factory cleanup.
Existing playback logs report acquisition waits and upstream stalls separately:
a wait while read-ahead remains buffered does not itself establish a video stall.

## Connection diagnostics

With Debug logging enabled, `nntp-pool` records socket creation and removal,
not routine borrows and returns. Provider ID and pool ID distinguish accounts
sharing a host and pools recreated by configuration reloads. A creation ID pairs
factory start with completion, cancellation or failure; a connection ID links a
completed factory to eventual removal. Factory elapsed time excludes waiting for
the shared handshake budget. The event also includes live, active, idle, pending
and in-flight creation counts, the effective limit and shared budget counters.
Snapshots are concurrent observations; factory completion is logged before its
socket is published into the live pool.
`creation-queue-cancelled` with reason `idle-return` records queued work withdrawn
without starting a handshake. Shared queue counters distinguish playback from
background waiters.

Removal reasons distinguish `body-cancelled`, `body-incomplete`, command and
pipeline failures, `validation-cancelled`, `validation-failed`, `idle-expired`,
`idle-trim`, `pool-disposed`, and late unused or cancelled creations. Playback
session/request IDs are captured when a socket is acquired, so later disposal
can be matched to the range request that owned it. Background maintenance events
can have no playback IDs. Exception types are logged without provider response
text or credentials.

`nntp-acquisition` records high-priority acquisitions lasting at least 100 ms,
plus every ready-peer cancellation race. It includes starting and ending pool
counts, peer-check count, first successful peer-check time (`peerReadyAtMs`),
time from that detection to acquisition completion (`afterPeerReadyMs`), and
the longest peer-check duration. A value of -1 means no ready peer was detected.
`nntp-ready-peer` identifies the alternative observed at that check; capacity can
change before the next selection. These Debug events supplement the existing
one-second wait counters; they do not change their threshold or playback policy.

To investigate a seek, correlate its request-end/start lines with `nntp-pool`
removals, then compare creation start/completion and `nntp-acquisition` timing.
This distinguishes a wave of cancelled bodies from idle trimming, failed
validation, slow handshakes, and waiting for any eligible peer to become ready.
