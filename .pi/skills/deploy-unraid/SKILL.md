---
name: deploy-unraid
description: Rebuild and redeploy nzbdavex to Unraid using a fresh Terra medium deployment subagent. Use for explicitly authorized Unraid deployments in this repository.
---

# Deploy nzbdavex to Unraid

## When to use

The user explicitly requests or confirms rebuilding/deploying this checkout to Unraid. Skill creation alone is not deployment authorization. The parent delegates routine execution instead of spending its own tokens running each deployment command.

## Procedure

1. Read the pi-subagents skill and relevant execution instructions. Call `subagent` with `action: "list"` and `action: "models"`. Require an executable, non-disabled `unraid-deployer` and registered `openai-codex/gpt-5.6-terra`. Do not substitute a different model or enable disabled agents silently.
2. Hand off the explicit authorization and already-completed validation results. Use fresh context, medium thinking, no worktree, and one asynchronous workflow. Do not fork the entire conversation or run redundant test suites.
3. Launch with this structure, filling in the validation evidence and current authorized scope:

```js
{
  async: true,
  context: "fresh",
  cwd: "/home/hugo/projects/nzbdavex",
  model: "openai-codex/gpt-5.6-terra:medium",
  workflowScript: "return await runs.run('unraid-deploy', { agent: 'unraid-deployer', task: 'The user explicitly authorized rebuilding and deploying the current checkout to Unraid. Read AGENTS.md and docs/unraid-deployment.md and execute that workflow. Validation already completed: INSERT EVIDENCE. Do not rerun those checks. Return build result, image identity, healthy application status, and confirmation rclone was untouched.' });"
}
```

4. Return control while the child runs; do not poll merely to wait. On completion, review the compact report and tell the user the deployment outcome. Never claim success until the child verifies health and image identity. If blocked, report the blocker rather than deploying through a different route.

## Deployment contract

`docs/unraid-deployment.md` is authoritative for commands and host paths. The child must:

- Confirm local host core01 and remote SSH alias unraid resolves to nas01.
- Inspect Git and existing application/rclone state.
- Build `nzbdavex:main-local` directly from the current checkout, including uncommitted changes; save verbose build output under `/tmp`.
- Transfer the image over SSH and recreate only the Unraid `nzbdavex` service with `--no-deps --pull never`.
- Verify the deployed image, running/healthy application, and unchanged rclone state. A bounded health-check wait is appropriate; inspect logs only on startup or health failure.

## Approval limitation

The local `bash-confirm.ts` guard currently requires interactive approval for Docker builds. A headless deployment agent can therefore be blocked even after user authorization; turning automode off does not remove that separate guard. Report the blocker. Do not bypass the guard, alter permissions, or silently switch execution routes. The parent may perform deployment through its normal interactive approval flow only when the user explicitly requests that fallback.

## Boundaries

No source/config changes, staging, commits, pushes, tags, releases, temporary worktrees, rollback tags, core01 runtime deployment, proxy changes, rclone recreation, or live Arr recovery. Never display credentials, Compose `.env`, or `/config` data. Stop on failure or host mismatch without broadening scope.

## Verification

The child report must confirm build success, correct deployed image, application health, and rclone preservation. Parent validation is reused when no source changes intervene. Do not infer authorization for future deployments from this skill.
