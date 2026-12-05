# Keep this overlay independent of sports-query and upstream source checkouts.
ARG AIOSTREAMS_IMAGE=ghcr.io/viren070/aiostreams:v2.36.0@sha256:83893d1c37eaaaf9ad1e9286bd857220a6b8f042a4f1eac3fa7356017aa2b184
FROM ${AIOSTREAMS_IMAGE} AS upstream
FROM node:22-bookworm-slim AS patch
WORKDIR /patch
COPY integrations/aiostreams/ ./
COPY --from=upstream /app/packages/core/dist/debrid/usenet-stream-base.js ./upstream/usenet-stream-base.js
COPY --from=upstream /app/packages/server/dist/routes/api/proxy.js ./upstream/proxy.js
RUN node --test manifest.test.mjs && \
    node apply-patch.mjs --dist /patch/upstream/usenet-stream-base.js && \
    node --check /patch/upstream/usenet-stream-base.js && \
    node apply-patch.mjs --proxy-dist /patch/upstream/proxy.js && \
    node --check /patch/upstream/proxy.js

FROM upstream AS verify
COPY --from=patch /patch/upstream/usenet-stream-base.js /app/packages/core/dist/debrid/usenet-stream-base.js
COPY --from=patch /patch/upstream/nzbdav-manifest.js /app/packages/core/dist/debrid/nzbdav-manifest.js
COPY --from=patch /patch/upstream/proxy.js /app/packages/server/dist/routes/api/proxy.js
COPY integrations/aiostreams/adapter.test.mjs /tmp/adapter.test.mjs
COPY integrations/aiostreams/proxy.test.mjs /tmp/proxy.test.mjs
# Throwaway test-only configuration; the final image inherits stock configuration.
ENV BASE_URL=http://localhost:3000 SECRET_KEY=bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb \
    AIOSTREAMS_AUTH=test-user:test-pass LOG_LEVEL=error
RUN ["/nodejs/bin/node", "--test", "/tmp/adapter.test.mjs"]
RUN ["/nodejs/bin/node", "--test", "--test-force-exit", "/tmp/proxy.test.mjs"]

FROM upstream
COPY --from=verify /app/packages/core/dist/debrid/usenet-stream-base.js /app/packages/core/dist/debrid/usenet-stream-base.js
COPY --from=verify /app/packages/core/dist/debrid/nzbdav-manifest.js /app/packages/core/dist/debrid/nzbdav-manifest.js
COPY --from=verify /app/packages/server/dist/routes/api/proxy.js /app/packages/server/dist/routes/api/proxy.js
LABEL org.nzbdavex.aiostreams-patch="completion-manifest-v1,proxy-upstream-cleanup-v1"
