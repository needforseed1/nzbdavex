# Local build and deployment

Build directly from the current checkout, including uncommitted changes. This local workflow is separate from the [release workflow](releases.md), which uses clean release sources. Do not create temporary worktrees, isolated source copies, change digests, prerelease versions, or Docker rollback tags for local deployment. Git provides source rollback.

Local deployment must not stage, commit, push, change versions, tag, or publish anything.

## Build the local image

Confirm that the build host is `core01`, inspect `git status -sb`, and build from the repository root:

```sh
docker build -t nzbdavex:main-local .
```

Save verbose build output under `/tmp` and summarize the result. A build does not authorize changing core01's running application. For Unraid, continue with the [Unraid deployment workflow](unraid-deployment.md) when deployment is authorized.

## Deploy to core01

Only when the user specifically requests deployment to core01:

```sh
docker compose -f /opt/docker/compose/nzbdavex/docker-compose.yml up -d --force-recreate --no-deps nzbdavex
```

Recreate only the `nzbdavex` application service unless the user explicitly requests another service. Confirm that the container starts and becomes healthy; inspect logs only if startup or health fails. Keep the deployment report brief unless something goes wrong.
