# AIOStreams completion-manifest overlay

Small, independent patches for stock AIOStreams:

- **Completion manifest.** Removes recursive WebDAV file discovery after a
  freshly imported nzbdavex job completes.
- **Proxy upstream cleanup.** When a player cancels a proxied request before
  nzbdavex has answered, stock AIOStreams skips the pipe but never closes the
  upstream response (`bodyTimeout: 0`). The nzbdavex request then stays open at
  0 B/s until AIOStreams restarts. The patch destroys any unconsumed upstream
  body when the proxy handler exits.

Neither changes health verification, download timeouts, file selection, or
sports-query behavior.

## Build

From the nzbdavex repository root:

```sh
docker build -f integrations/aiostreams/Dockerfile \
  -t local/aiostreams:v2.36.0-davex-manifest.2 .
```

The default base is stock v2.36.0 pinned by digest. Only three runtime files differ:
`packages/core/dist/debrid/usenet-stream-base.js`, the new
`packages/core/dist/debrid/nzbdav-manifest.js`, and
`packages/server/dist/routes/api/proxy.js`. Nothing is built from the dirty
sports fork. Tests and throwaway test configuration are not copied into the
final image. Node 22.13+ is needed to run the local patcher/unit tests; the Docker
build supplies its own toolchain.

The build runs manifest validation tests and integration tests against the real
upstream adapter/dependencies. These cover the completion gate, failed health,
legacy fallback, public URLs/auth, and season-pack episode selection. Tests use
fake SAB/DAV responses and do not contact NNTP providers or mount production data.
A proxy test mounts upstream's real proxy route in front of a local endless
stream and checks that the upstream socket closes when the client disconnects,
both before upstream headers and mid-body.

## Updating upstream

1. Pull the desired stock release and record its immutable digest.
2. Build the overlay with the new image, choosing a new local tag:

   ```sh
   docker build -f integrations/aiostreams/Dockerfile \
     --build-arg AIOSTREAMS_IMAGE=ghcr.io/viren070/aiostreams:vVERSION@sha256:DIGEST \
     -t local/aiostreams:vVERSION-davex-manifest.2 .
   ```

3. Exact patch anchors must match once. An already patched input, missing seam,
   or changed layout fails the build instead of silently applying a partial patch.
   If upstream drifts, review `apply-patch.mjs` against the new adapter and rerun
   the full image build/tests. There is no fuzzy patch fallback.
4. Deploy only the AIOStreams service using its existing settings/data and verify
   health. No sports patch needs rebasing for this overlay.
5. Test a **new import** against the updated nzbdavex. Its completion response
   should contain `nzbdav_manifest`; AIOStreams logs
   `using completed nzbdav manifest; skipped WebDAV discovery` when it uses it.

To integrate with a future source build (including the sports fork), apply the
same seams to a fresh upstream source file:

```sh
node integrations/aiostreams/apply-patch.mjs --source \
  /path/to/AIOStreams/packages/core/src/debrid/usenet-stream-base.ts
node integrations/aiostreams/apply-patch.mjs --proxy-source \
  /path/to/AIOStreams/packages/server/src/routes/api/proxy.ts
```

This also installs the typed helper beside it. Review the diff, run the upstream
core checks/build, and keep this patch separate from sports changes. The patcher
is intentionally not idempotent: start with an unpatched file on each upgrade.

## Protocol v1

The client requests `mode=history&nzo_ids=JOB&nzbdav_manifest=1`. Only NzbDAV
single-job queries opt in; ordinary history and other services are unchanged.
A completed slot may include:

```json
{
  "nzbdav_manifest": {
    "version": 1,
    "complete": true,
    "files": [{
      "id": "12345678-1234-1234-1234-123456789abc",
      "name": "Season 1/Example.S01E02.mkv",
      "size": 123456,
      "webdav_path": "/.ids/1/2/3/4/5/12345678-1234-1234-1234-123456789abc"
    }]
  }
}
```

The backend reads committed mount metadata only, after job completion. Failed
or uncompleted jobs cannot advertise a manifest. No credentials or absolute URLs
are returned. Lists are capped at 1024 files; oversized, empty, or unknown-size
mounts omit the extension altogether rather than return a partial list.

The consumer validates the **whole** payload, including the version, completeness,
file count, safe integer sizes, names, unique IDs/names, and exact same-server
stable ID paths. Invalid/unsupported payloads fall back to upstream WebDAV
listing. Its Zod history parser deliberately accepts the extension as unknown so
an invalid extension cannot poison an otherwise valid SAB response.

Movie/episode selection and public URL/auth/proxy handling remain upstream's.
Explicit positional `fileIndex` requests retain DAV discovery to avoid changing
upstream ordering. Already-existing mounts (including cached/catalog playback)
also retain upstream discovery; this optimization targets the completion handoff,
not every possible resolution path. The initial mount-existence probe and final
stream GET are unchanged.

## Deployment boundaries

The nzbdavex half is deployed to Unraid on request. AIOStreams runs on core01.
Its NzbDAV service must point at that Unraid backend to use the fast path; neither
this overlay nor deployment scripts rewrite service URLs or proxy routing.
A still-unpatched core01 nzbdavex continues to work via ordinary DAV fallback.
Rollback of this overlay alone is an image change back to stock v2.36.0; the
extension adds no database migrations or persisted AIOStreams configuration.

## Range reuse for the local v2.39.0 image

Build this incremental overlay on the existing manifest image. The build runs
the real AIOStreams proxy against loopback fixtures, including stale-link
recovery, session isolation, expiry and cancellation.

```sh
docker build --network none -f integrations/aiostreams/Dockerfile.range \
  -t local/aiostreams:v2.39.0-davex-range.1 .
```

The proxy still authenticates and admits each GET. For encrypted proxy requests
to its own playback route, a single 307 to a DavEx file under `/.ids/` followed
by a matching 206 can establish a 30-second binding. Subsequent byte ranges
in that session can go straight from the proxy to that file. Each request
still runs the normal outbound routing and header logic. A failed connection,
unexpected response, or changed size discards the binding and retries normal
resolution once before sending headers to the player.

The proxy holds at most 256 bindings in process memory. A session change, a
different proxy token, or another replica requires fresh resolution. The
first successful reuse per binding logs `reused nzbdav range target`. Multi-hop
redirect chains, conditional requests, and plain proxy tokens use the original
path. To roll back, select the previous manifest image.
