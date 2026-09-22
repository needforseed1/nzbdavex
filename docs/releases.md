# Releases

Use this workflow only for an explicitly requested release. Staging, committing, pushing, tags, and GitHub releases require explicit authorization for the applicable stage; do not request authorization already provided. A build or deployment request alone does not authorize a release.

A release is complete when the code, GitHub release, and any requested deployment agree on the same version.

## Workflow

1. Inspect `git status -sb`. Exclude unrelated local changes from staging, commits, and release builds. If the checkout is dirty, stage only the intended files or hunks and build the release from a clean detached worktree at the pushed commit.
2. Update `version.txt` with plain SemVer, such as `1.3.3`. It supplies `NZBDAV_VERSION` and the app footer version.
3. Add the newest entry at the top of `CHANGELOG.md`, with the date and a `vOLD...vNEW` comparison link. Follow the release-note guidance below.
4. Run the normal release checks from the repository root. Add focused validation when the change warrants it.

   ```sh
   dotnet test backend.Tests/NzbWebDAV.Tests.csproj
   npm --prefix frontend run typecheck
   npm --prefix frontend run build
   ```

5. Review both `git diff --cached --check` and `git diff --cached` before committing. Push the intended branch and confirm the remote contains the release commit.
6. Publish `vVERSION` on GitHub from that exact commit. Pass the full 40-character SHA to `gh release create --target`; abbreviated SHAs can be rejected. Use the changelog entry as the release notes, mark stable releases as latest, and verify the published release and remote tag.
7. Complete any explicitly requested deployment using the applicable deployment workflow linked from [AGENTS.md](../AGENTS.md) and verify its version.

## Release notes

The same style applies to every `CHANGELOG.md` edit, including an `Unreleased` section.

- Write for app users: lead with what improved or was fixed, with one clear outcome per bullet.
- Keep each bullet to one sentence, two at most. Merge closely related changes into one bullet rather than listing every commit; leave out tests, refactors, and docs-only changes.
- Describe what users notice, not how it was fixed. Use everyday words ("successful article checks", not "scalar STAT"; "clears when a check finishes", not "follows persisted completion"). Name a UI element only to say where to look.
- Phrase fixes as the new behavior: "X no longer …", "X now shows …", "X stays …".
- Use `### Improvements`, `### Fixes`, and, only when users must act or should know about a behavior change, `### Upgrade notes`. Each upgrade note says what changed and what to do, in two short sentences.
- Keep a patch entry around 250 words. If it grows past that, cut detail before cutting bullets.
- Omit private test titles, benchmark results, before/after timings, throughput figures, and other development-session measurements.
- Include exact numbers only when they describe user-visible behavior, a setting, a limit, or a compatibility requirement.
- Keep GitHub release notes consistent with the changelog; do not add extra technical or benchmark detail.

Example bullets from 1.6.2:

```md
* Repairs that stop on a library scan error now show the cause, such as an unreadable folder.
* Playback history no longer hides a long play as probes when it spans two pages.
* Dismissals made before 1.6.2 were not saved. Dismiss those repairs again after upgrading.
```
