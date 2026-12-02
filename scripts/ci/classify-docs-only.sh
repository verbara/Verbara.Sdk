#!/usr/bin/env bash
# classify-docs-only.sh — prints "docs_only=true" | "docs_only=false" (verbara-meta/ADR-0016 §3.4).
# Fail-closed: empty diff or ANY non-allowlisted path => false. Rename/copy => BOTH paths
# classified (--no-renames surfaces a rename as delete(old)+add(new)); a git-diff failure
# EXITS NON-ZERO so the gate job goes red and every heavy job runs (§3.2 fail-closed).
#
# Sdk carve-out (first case block): a Markdown file that a test in the "Unit Tests" job reads is NOT
# docs-only, because that job is the one this gate can skip; editing the file must keep its guard
# running. Two tests read Markdown:
#  - Tests/Verbara.Sdk.DocSnippets.Tests/DocSnippetCompilationTests.cs Roslyn-compiles every ```csharp
#    block of its `_snippetSources` (README.md, docs/README-technical.md and a set of guides).
#  - Tests/Verbara.Sdk.DocSnippets.Tests/DocumentedDefaultsGuardTests.cs pins the option defaults and
#    fixed caps that package READMEs and guides state to the values in code.
# The carve-out is written as the documented-constants rule's scope, every src/*/README.md and every
# docs/guides/*.md, rather than as a list of the files that hold a guarded row today: a new row in
# any of them is covered without editing this file. scripts/tests/test_classify_docs_only.sh runs
# this classifier on every path both tests read and fails if one would be classified docs-only.
set -euo pipefail
BASE="${1:?usage: classify-docs-only.sh <base-sha> [head]}"
HEAD="${2:-HEAD}"
if ! raw="$(git -c core.quotePath=false diff --name-only --no-renames "$BASE" "$HEAD")"; then
  echo "classify-docs-only: git diff failed against base '$BASE'" >&2
  exit 1
fi
[ -n "$raw" ] || { echo "docs_only=false"; exit 0; }   # empty diff => fail-closed
mapfile -t files <<< "$raw"
for f in "${files[@]}"; do
  case "$f" in
    # BEGIN unit-tests-carveout (files a Unit Tests guard reads; see the header)
    README.md|docs/README-technical.md|src/*/README.md|docs/guides/*.md)
    # END unit-tests-carveout
      echo "docs_only=false"; exit 0 ;;
  esac
  case "$f" in
    docs/*|CHANGELOG.md) continue ;;              # docs + changelog
    */README.md) continue ;;                      # README at any depth outside src/ (Examples/,
                                                  # tools/, ...); src/*/README.md left above.
  esac
  case "$f" in
    */*)  echo "docs_only=false"; exit 0 ;;       # nested non-doc path
    *.md) continue ;;                             # top-level *.md only (NOT **/*.md)
    *)    echo "docs_only=false"; exit 0 ;;       # top-level non-md (gates.yaml, *.props, ... )
  esac
done
echo "docs_only=true"
