# Agent guidance

## Working in this repository

- Inspect `git status -sb` before making changes. Preserve existing work, keep edits focused on the request, and mention unrelated local changes in the handoff.
- Infer the intended outcome from the request and conversation, and carry authorized work through implementation, validation, and applicable deployment. Resolve routine implementation choices without asking for confirmation. Ask only when missing information materially affects the outcome and cannot reasonably be inferred; continue independent work while awaiting the answer.
- Check applicable repository and skill instructions for conflicts or stale requirements. Follow instruction precedence and the user's current scope. Do not infer approval gates from advisory guidance or request authorization already given. If an instruction blocks progress, identify its source and explain the specific conflict.
- Delegate bounded, independent subtasks when parallel work would save time or improve quality. Give each agent a clear scope, avoid overlapping edits, and review and integrate its result. Keep small or tightly coupled tasks local.
- Never stage, commit, or push unless the user explicitly requests it. Building, testing, and deploying locally do not grant that permission.
- Do not ask whether to commit or push, or suggest a release. Wait for the user to request those actions.
- Tags and GitHub releases each require explicit authorization for that stage. Deployments follow the target rules below.
- Never display or commit Compose `.env` contents, credentials, or `/config` data.
- Use plain language and concise paragraphs. Use lists when they make steps or comparisons easier to read; avoid stock phrases and unnecessary jargon. Report the outcome, relevant validation, and any unresolved issue.

## Validation and delivery

Validate in proportion to the change. Use focused checks during implementation and the relevant application checks before delivery:

```sh
dotnet test backend.Tests/NzbWebDAV.Tests.csproj
npm --prefix frontend run typecheck
npm --prefix frontend run build
```

Choose tests that verify meaningful behavior and risks. Do not add tests that merely mirror the implementation or unnecessary tests for reversible, low-impact changes. Complete required checks; once they pass, broaden or repeat verification only when new changes, failures, or unresolved concerns justify it.

- Deploy to **Unraid** by default; build on **core01**.
- Change the core01 application container **only when explicitly requested**. Local builds never imply deployment there.
- Report host mismatches; do not redirect deployment or change proxy routing automatically.
- After validation, complete authorized runtime deployments. Skip docs/tests-only work and respect no-deploy requests.

## Local build and deployment

Build directly from the current checkout, including uncommitted changes. This local workflow is separate from the clean-worktree release workflow below. Do not create temporary worktrees, isolated source copies, change digests, prerelease versions, or Docker rollback tags for local deployment. Git provides source rollback.

Local deployment must not stage, commit, push, change versions, tag, or publish anything.

Build the image from the repository root:

```sh
docker build -t nzbdavex:main-local .
```

Only when the user specifically requests deployment to core01:

```sh
docker compose -f /opt/docker/compose/nzbdavex/docker-compose.yml up -d --force-recreate --no-deps nzbdavex
```

Recreate only the `nzbdavex` application service unless the user explicitly requests another service. Confirm that the container starts and becomes healthy; inspect logs only if startup or health fails. Keep the deployment report brief unless something goes wrong.

## Unraid build and deployment

For Unraid deployments, follow [docs/unraid-deployment.md](docs/unraid-deployment.md).

## Releases

Use this workflow only for an explicitly requested release. A release is complete when the code, GitHub release, and any requested deployment agree on the same version.

1. Inspect `git status -sb`. Exclude unrelated local changes from staging, commits, and release builds. If the checkout is dirty, stage only the intended files or hunks and build the release from a clean detached worktree at the pushed commit.
2. Update `version.txt` with plain SemVer, such as `1.3.3`. It supplies `NZBDAV_VERSION` and the app footer version.
3. Add the newest entry at the top of `CHANGELOG.md`, with the date and a `vOLD...vNEW` comparison link. Follow the release-note guidance below.
4. Run the normal release checks: backend tests, frontend typecheck, and frontend build using the commands above. Add focused validation when the change warrants it.
5. Review both `git diff --cached --check` and `git diff --cached` before committing. Push the intended branch and confirm the remote contains the release commit.
6. Publish `vVERSION` on GitHub from that exact commit. Pass the full 40-character SHA to `gh release create --target`; abbreviated SHAs can be rejected. Use the changelog entry as the release notes, mark stable releases as latest, and verify the published release and remote tag.
7. Complete any explicitly requested deployment using the applicable deployment workflow and verify its version.

### Release notes

- Write for app users: lead with what improved or was fixed, with one clear outcome per bullet.
- Keep notes concise and use plain language. Include internal names or implementation details only when needed to explain behavior or compatibility.
- Omit private test titles, benchmark results, before/after timings, throughput figures, and other development-session measurements.
- Include exact numbers only when they describe user-visible behavior, a setting, a limit, or a compatibility requirement.
- Keep GitHub release notes consistent with the changelog; do not add extra technical or benchmark detail.
