# Unraid deployment

Delegate authorized rebuild/deploy runs through the project [deploy-unraid skill](../.pi/skills/deploy-unraid/SKILL.md), using the `unraid-deployer` agent on Terra with medium thinking. The parent supplies validation results; the child executes this workflow and returns a brief health report.

- Deploy to Unraid only when the user explicitly requests it. This does not authorize staging, committing, pushing source, changing versions, or publishing a release.
- SSH alias: `unraid` (`root@10.10.0.11`; remote hostname currently `nas01`). The local development/deployment host is `core01`.
- Compose file: `/mnt/appdatapool/compose/nzbdavex/docker-compose.yml`
- Application image and service: `nzbdavex:main-local` and `nzbdavex`
- Application config bind mount: `/mnt/appdatapool/appdata/nzbdavex:/config`. Preserve existing mounts, environment, and Compose settings; do not copy core01's application data to Unraid.
- Library binds are `/mnt/user/media/tv:/user/media/tv:ro,rslave` and `/mnt/user/media/movie:/user/media/movie:ro,rslave`. The library scan root is `/user/media`, matching Sonarr/Radarr's container paths. Do not substitute `/library/...` aliases: manual recovery matches Arr file paths exactly. The scanner prunes nested `fuse.rclone` mounts (including `/user/media/remote/mount`) while retaining the `fuse.shfs` library binds; it does not follow media symlinks.
- A request to transfer the built image means reuse the existing local image. Rebuild only when requested or needed to include subsequent source changes.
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

- Unraid's direct application address is `http://10.10.0.11:3000`. The shared public hostname has been configured on both hosts: core01 through Traefik labels, Unraid through Traefik file configuration. Do not use that hostname alone as proof that Unraid was reached; verify the target host directly. Do not change proxy routing unless requested.
- Keep the deployment report terse. Inspect logs only if startup or health fails, and do not expose credentials or application data.
