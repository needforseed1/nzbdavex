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

- Write for app users: lead with what improved or was fixed, with one clear outcome per bullet.
- Keep notes concise and use plain language. Include internal names or implementation details only when needed to explain behavior or compatibility.
- Omit private test titles, benchmark results, before/after timings, throughput figures, and other development-session measurements.
- Include exact numbers only when they describe user-visible behavior, a setting, a limit, or a compatibility requirement.
- Keep GitHub release notes consistent with the changelog; do not add extra technical or benchmark detail.
