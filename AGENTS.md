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

- Deployment requires user authorization. For authorized deployments, default to **Unraid** and build on **core01**.
- Change the core01 application container **only when explicitly requested**. Local builds never imply deployment there.
- Report host mismatches; do not redirect deployment or change proxy routing automatically.
- After validation, complete authorized runtime deployments. Skip docs/tests-only work and respect no-deploy requests.

## Task-specific workflows

Read the applicable workflow when the task calls for it:

- [Local image builds and core01 deployment](docs/local-deployment.md).
- [Unraid deployment](docs/unraid-deployment.md).
- [Explicitly requested releases](docs/releases.md).
- Any `CHANGELOG.md` edit: follow the [release-note style](docs/releases.md#release-notes).
