# CI: docs/data-only fast-path

Docs-only PRs — markdown, OpenSpec-archive `git mv` moves, `CHANGELOG.md` — skip the
heavy required CI jobs. A `gate` job in `ci.yml` and `codeql.yml` classifies the diff
(strict fail-closed allowlist, event-specific base) and the heavy jobs are guarded to
skip when the diff is docs-only. A job skipped via `if:` reports `skipped`, which GitHub
treats as satisfying a required check, so the PR still merges in both the `pull_request`
and `merge_group` phases. The diff-relevant required checks (e.g. OpenSpec Validate) still
run unconditionally — and the matrix-suffixed `Functional Tests (Testcontainers) (22)`, `(23)`
and `(24)` contexts keep running their job so each suffixed check-run name still materializes.

**Do not** replace this with a workflow-level `paths-ignore` on a required-context
workflow — that strands the required contexts `Expected` forever and blocks the PR.

The classifier is `scripts/ci/classify-docs-only.sh`; the guards are the `gate` jobs and the
`if:` conditions in `.github/workflows/ci.yml` and `.github/workflows/codeql.yml`.
