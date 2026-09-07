# Unraid deployment

This is the deployment procedure for direct execution or delegation through the tools available in the current environment. It does not require a particular agent framework or model.

When delegating, pass the authorized scope, completed validation results, and any existing image state to one executor. Reuse passing validation while the source is unchanged. Changing executor within the authorized scope does not require another user request; use the executor's normal permissions and approval flow. Do not bypass a denied action or weaken safeguards. If no permitted executor is available, report the actual blocker.

- Deploy to Unraid only when the user explicitly requests it. This does not authorize staging, committing, pushing source, changing versions, or publishing a release.
- Keep execution scoped to building or transferring the image and replacing the application service. Do not change source/configuration, run live Arr recovery, or change core01's running application. Diagnose failures within that scope; stop on a host mismatch or a failure that requires broader changes.
- SSH alias: `unraid` (`root@10.10.0.11`; remote hostname currently `nas01`). The local development/deployment host is `core01`.
- Confirm both hostnames before mutation. Do not redirect deployment to another host.
- Compose file: `/mnt/appdatapool/compose/nzbdavex/docker-compose.yml`
- Application image and service: `nzbdavex:main-local` and `nzbdavex`
- Application config bind mount: `/mnt/appdatapool/appdata/nzbdavex:/config`. Preserve existing mounts, environment, and Compose settings; do not copy core01's application data to Unraid.
- Library binds are `/mnt/user/media/tv:/user/media/tv:ro,rslave` and `/mnt/user/media/movie:/user/media/movie:ro,rslave`. The library scan root is `/user/media`, matching Sonarr/Radarr's container paths. Do not substitute `/library/...` aliases: manual recovery matches Arr file paths exactly. The scanner prunes nested `fuse.rclone` mounts (including `/user/media/remote/mount`) while retaining the `fuse.shfs` library binds; it does not follow media symlinks.
- A request to transfer the built image means reuse the existing local image. Rebuild only when requested or needed to include subsequent source changes.
- When a build is needed, follow [Build the local image](local-deployment.md#build-the-local-image), including the current-checkout requirements. Preserve existing work.
- Inspect the existing application state before replacing it:

  ```sh
  ssh -o BatchMode=yes unraid 'docker ps -a --filter name=nzbdavex --format "{{.Names}} {{.Image}} {{.Status}}"; docker inspect nzbdavex --format "{{.Image}}"'
  ```

- Transfer the image directly over SSH without a registry push:

  ```sh
  set -o pipefail
  docker image save nzbdavex:main-local | gzip -1 | ssh -o BatchMode=yes unraid 'set -o pipefail; gzip -d | docker image load'
  ```

- After a successful transfer, recreate only the application using the loaded image. Leave `nzbdavex-rclone` untouched:

  ```sh
  ssh -o BatchMode=yes unraid 'docker compose -f /mnt/appdatapool/compose/nzbdavex/docker-compose.yml up -d --force-recreate --no-deps --pull never nzbdavex'
  ```

- Verify that the application is running and becomes healthy, and that rclone remains in its prior state:

  ```sh
  ssh -o BatchMode=yes unraid 'docker inspect nzbdavex --format "{{.Image}} {{.State.Status}} {{if .State.Health}}{{.State.Health.Status}}{{end}}"; docker ps -a --filter name=nzbdavex-rclone --format "{{.Names}} {{.Status}}"'
  ```

- Docker image IDs can differ between the hosts' image stores after save/load. If they differ, compare the ordered filesystem layer digests and creation time:

  ```sh
  docker image inspect nzbdavex:main-local --format '{{json .RootFS.Layers}} {{.Created}}'
  ssh -o BatchMode=yes unraid 'docker image inspect nzbdavex:main-local --format "{{json .RootFS.Layers}} {{.Created}}"'
  ```

- Confirm the running container uses the transferred image. Deployment is complete when that image is verified, the application is running and healthy, and rclone remains in its prior state. Report those results and any unresolved issue.
- Unraid's direct application address is `http://10.10.0.11:3000`. The shared public hostname has been configured on both hosts: core01 through Traefik labels, Unraid through Traefik file configuration. Do not use that hostname alone as proof that Unraid was reached; verify the target host directly. Do not change proxy routing unless requested.
- Keep the deployment report terse. Inspect logs only if startup or health fails and redact any secrets. Do not read or display credentials, Compose `.env` contents, or `/config` data.
