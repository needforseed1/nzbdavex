# Keep this overlay independent of sports-query and upstream source checkouts.
ARG AIOSTREAMS_IMAGE=ghcr.io/viren070/aiostreams:v2.34.0@sha256:d25546200337f633b25fd8bd95ee8dc9ef936573fb80e77cc4e2fe1f120c40ae
FROM ${AIOSTREAMS_IMAGE} AS upstream
FROM node:22-bookworm-slim AS patch
WORKDIR /patch
COPY integrations/aiostreams/ ./
COPY --from=upstream /app/packages/core/dist/debrid/usenet-stream-base.js ./upstream/usenet-stream-base.js
RUN node --test manifest.test.mjs && \
    node apply-patch.mjs --dist /patch/upstream/usenet-stream-base.js && \
    node --check /patch/upstream/usenet-stream-base.js

FROM upstream AS verify
COPY --from=patch /patch/upstream/usenet-stream-base.js /app/packages/core/dist/debrid/usenet-stream-base.js
COPY --from=patch /patch/upstream/nzbdav-manifest.js /app/packages/core/dist/debrid/nzbdav-manifest.js
COPY integrations/aiostreams/adapter.test.mjs /tmp/adapter.test.mjs
# Throwaway test-only configuration; the final image inherits stock configuration.
ENV BASE_URL=http://localhost:3000 SECRET_KEY=bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb
RUN ["/nodejs/bin/node", "--test", "/tmp/adapter.test.mjs"]

FROM upstream
COPY --from=verify /app/packages/core/dist/debrid/usenet-stream-base.js /app/packages/core/dist/debrid/usenet-stream-base.js
COPY --from=verify /app/packages/core/dist/debrid/nzbdav-manifest.js /app/packages/core/dist/debrid/nzbdav-manifest.js
LABEL org.nzbdavex.aiostreams-patch="completion-manifest-v1"
