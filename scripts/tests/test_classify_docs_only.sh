#!/usr/bin/env bash
# test_classify_docs_only.sh — unit tests for scripts/ci/classify-docs-only.sh
# (verbara-meta/ADR-0016 §3.4). Each case builds a throwaway git repo and asserts the verdict over
# the WHOLE $SEED..HEAD range — which is what CI diffs (pull_request.base.sha .. github.sha).
# Wave-1's harness diffed HEAD~1..HEAD, so its multi-file cases only ever tested the LAST commit
# and passed for the wrong reason; commit_many() + the seed range fix that. Pure bash + git, ~2s.
# Runs in the ALWAYS-RUN, REQUIRED `Coverage Script Tests` job.
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
CLASSIFY="$SCRIPT_DIR/../ci/classify-docs-only.sh"
CS="$SCRIPT_DIR/../../Tests/Verbara.Sdk.DocSnippets.Tests/DocSnippetCompilationTests.cs"
GUARD_CS="$SCRIPT_DIR/../../Tests/Verbara.Sdk.DocSnippets.Tests/DocumentedDefaultsGuardTests.cs"
fails=0; pass=0
ok()   { pass=$((pass + 1)); }
bad()  { echo "FAIL: $1"; fails=$((fails + 1)); }

# Every throwaway repo lives under one root that is removed on exit, pass or fail, so a run
# leaves nothing behind in the temp directory.
TMP_ROOT="$(mktemp -d)"
trap 'rm -rf "$TMP_ROOT"' EXIT

new_repo() { # new_repo [seed-file ...]
  WORK="$(mktemp -d -p "$TMP_ROOT")"
  git -C "$WORK" init -q
  git -C "$WORK" config user.email t@t.t
  git -C "$WORK" config user.name t
  local f
  for f in "$@"; do mkdir -p "$WORK/$(dirname "$f")"; printf 'seed %s\n' "$f" > "$WORK/$f"; done
  git -C "$WORK" add -A
  git -C "$WORK" commit -q --allow-empty -m seed
  SEED="$(git -C "$WORK" rev-parse HEAD)"
}
commit_many() { # commit_many <file> [file...] — ONE commit, N paths (the real PR shape)
  local p
  for p in "$@"; do mkdir -p "$WORK/$(dirname "$p")"; printf 'x\n' > "$WORK/$p"; done
  git -C "$WORK" add -A; git -C "$WORK" commit -q -m "change $*"
}
run_case() { # run_case <expected> <description>
  local expected="$1" desc="$2" out
  out="$(cd "$WORK" && bash "$CLASSIFY" "$SEED" "$(git -C "$WORK" rev-parse HEAD)")"
  [ "$out" = "docs_only=$expected" ] && ok || bad "$desc — expected docs_only=$expected, got '$out'"
}

# --- contract ---
[ -x "$CLASSIFY" ] && ok || bad "classifier must be committed executable (mode 100755)"

# --- true cases (allowlisted) ---
new_repo; commit_many docs/operations/sub/x.md;              run_case true  "docs/ nested"
new_repo; commit_many docs/operations/x.md;                  run_case true  "docs/operations"
new_repo; commit_many CHANGELOG.md;                          run_case true  "top-level CHANGELOG.md (PRs #113/#114)"
new_repo; commit_many Examples/SessionExample/README.md;     run_case true  "Examples README (PR #93 shape)"
new_repo; commit_many SECURITY.md;                           run_case true  "top-level *.md"
new_repo; commit_many docs/ci-docs-fast-path.md;             run_case true  "the verbara-meta/ADR-0016 §6 canary payload itself"
new_repo; commit_many tools/README.md;                       run_case true  "nested README outside src/"
new_repo; commit_many docs/claim-registry.md CHANGELOG.md Examples/SessionExample/README.md
run_case true "MULTI-PATH docs + changelog + Examples README in one commit"
new_repo; commit_many "docs/café.md";                        run_case true  "non-ASCII path (core.quotePath=false)"

# --- Sdk DocSnippets carve-out (the gated Unit Tests job is their only guard) ---
new_repo; commit_many README.md;                             run_case false "top-level README.md is DocSnippets-compiled"
new_repo; commit_many docs/README-technical.md;              run_case false "docs/README-technical.md is DocSnippets-compiled"
new_repo; commit_many docs/guides/troubleshooting.md;        run_case false "docs/guides/troubleshooting.md is DocSnippets-compiled"
new_repo; commit_many docs/operations/x.md docs/guides/high-load-tuning.md
run_case false "MULTI-PATH: carve-out wins inside an otherwise-allowlisted diff"

# --- documented-constants carve-out: every src/*/README.md and every docs/guides/*.md ---
# DocumentedDefaultsGuardTests pins the defaults these files state; it runs in Unit Tests, so a PR
# that edits one of them must not skip that job. The rule is the scope, not today's row list.
new_repo; commit_many src/Verbara.Sdk.Ami/README.md;         run_case false "src/*/README.md (documented constants are guarded)"
new_repo; commit_many src/Verbara.Sdk.Resilience/README.md;  run_case false "src/*/README.md holding a guarded row"
new_repo; commit_many src/Verbara.Sdk.NotYetWritten/README.md; run_case false "a new package README is covered without editing the classifier"
new_repo; commit_many docs/guides/log-analysis-reference.md; run_case false "a guide with no guarded row yet (the rule is docs/guides/*)"
new_repo; commit_many docs/guides/README.md;                 run_case false "docs/guides README"
new_repo; commit_many docs/guides/a-new-guide.md;            run_case false "a new guide is covered without editing the classifier"
new_repo; commit_many CHANGELOG.md docs/claim-registry.md src/Verbara.Sdk.Sessions/README.md
run_case false "MULTI-PATH: a package README inside an otherwise-allowlisted diff"

# --- false cases (fail-closed) ---
new_repo; commit_many src/Verbara.Sdk/Foo.cs;                run_case false "nested code file"
new_repo; commit_many Directory.Build.props;                 run_case false "top-level non-md"
new_repo; commit_many gates.yaml;                            run_case false "top-level yaml is deliberately fail-closed (PR #123 shape)"
new_repo; commit_many docker/Dockerfile.asterisk;            run_case false "top-level dir merely STARTING with 'docs' (bash case globs cross /)"
new_repo; commit_many src/Verbara.Sdk/NOTES.md;              run_case false "nested non-README .md (blanket **/*.md is BANNED)"
new_repo; commit_many .github/workflows/ci.yml;              run_case false "workflow change (self-validation: the rollout PR is NOT docs-only)"
new_repo; commit_many scripts/ci/classify-docs-only.sh;      run_case false "the classifier itself"
new_repo; commit_many docs/operations/x.md src/Verbara.Sdk/Foo.cs
run_case false "MULTI-PATH docs + code (docs first)"
new_repo; commit_many src/Verbara.Sdk/Foo.cs docs/operations/x.md
run_case false "MULTI-PATH code + docs (docs last — order must not matter)"

# rename CODE -> DOCS: without --no-renames git prints ONLY the destination (docs/...) and this
# would read TRUE. This is the real --no-renames pin; the docs->code direction is false either way.
new_repo tools/verify-aot.sh
mkdir -p "$WORK/docs/tools"
git -C "$WORK" mv tools/verify-aot.sh docs/tools/verify-aot.sh
git -C "$WORK" commit -q -m "rename tools/verify-aot.sh -> docs/tools/verify-aot.sh"
run_case false "rename CODE->DOCS classifies both paths (--no-renames pin)"
new_repo docs/old.md
mkdir -p "$WORK/src/Verbara.Sdk"
git -C "$WORK" mv docs/old.md src/Verbara.Sdk/New.cs
git -C "$WORK" commit -q -m "rename docs/old.md -> src/Verbara.Sdk/New.cs"
run_case false "rename DOCS->CODE classifies both paths"

# --- exit-code contract (fail-closed at the gate) ---
new_repo; commit_many docs/a.md
(cd "$WORK" && bash "$CLASSIFY" "$SEED" "$SEED") | grep -qx 'docs_only=false' && ok || bad "empty diff => docs_only=false"
if (cd "$WORK" && bash "$CLASSIFY" "" >/dev/null 2>&1); then bad "empty BASE must exit non-zero"; else ok; fi
if (cd "$WORK" && bash "$CLASSIFY" deadbeefdeadbeef HEAD >/dev/null 2>&1); then bad "unreachable base must exit non-zero"; else ok; fi

# --- drift guard: every Markdown file a Unit Tests guard reads MUST be outside the fast path ---
# Checked by running the classifier itself on a one-file diff of each path, so the check follows
# whatever rule the carve-out is written as (a file list or a glob), not its spelling.
# The snippet guard's list is the collection named by a `foreach (var x in <name>)` in
# DocSnippetCompilationTests.cs, read from its declaration `<name> =` up to the first `;`. That holds
# for a field (`string[] _snippetSources = [...]`), a local (`var sources = new[] {...}`) or any other
# collection type, and survives a rename. Finding no declaration that lists a .md file is a loud
# failure, never a silent pass: a guard that reads nothing passes whatever the carve-out holds.
snippet_sources() { # snippet_sources <cs-file> — one path per line; exit 1 when no list is found
  local cs="$1" names n out=""
  names="$(sed -nE 's/.*foreach[[:space:]]*\([^)]*[[:space:]]in[[:space:]]+([A-Za-z_][A-Za-z0-9_]*)[[:space:]]*\).*/\1/p' "$cs" | sort -u)"
  for n in $names; do
    out+="$(awk -v n="$n" '
      !inside && $0 !~ /foreach/ && $0 ~ ("(^|[^A-Za-z0-9_.])" n "[[:space:]]*=") \
        && $0 !~ (n "[[:space:]]*=[=>]") { inside = 1 }
      inside { print; if ($0 ~ /;/) exit }' "$cs" | grep -oE '"[^"]+\.md"' | tr -d '"' || true)"$'\n'
  done
  out="$(printf '%s' "$out" | sed '/^$/d' | sort -u)"
  [ -n "$out" ] || return 1
  printf '%s\n' "$out"
}
guard_paths() { # guard_paths <cs-file> — every repo-relative .md path the defaults guard names
  local out
  out="$(grep -oE '"(src|docs)/[^"]+\.md"' "$1" | tr -d '"' | sort -u || true)"
  [ -n "$out" ] || return 1
  printf '%s\n' "$out"
}
classify_one() { # classify_one <path> — the classifier's verdict on a diff touching only <path>
  new_repo; commit_many "$1"
  (cd "$WORK" && bash "$CLASSIFY" "$SEED" "$(git -C "$WORK" rev-parse HEAD)")
}
fast_path_members() { # fast_path_members — reads paths on stdin, prints each one classified docs-only
  local s
  while IFS= read -r s; do
    [ "$(classify_one "$s")" = "docs_only=false" ] || echo "$s"
  done
}

if [ -f "$CS" ]; then
  if srcs="$(snippet_sources "$CS")"; then
    missing="$(printf '%s\n' "$srcs" | fast_path_members)"
    if [ -z "$missing" ]; then ok; else
      while IFS= read -r s; do
        bad "DocSnippets source '$s' is classified docs-only (a docs PR editing it would skip Unit Tests)"
      done <<< "$missing"
    fi
    # The guard must read a list, not one stray string: the real list holds README.md and more.
    n_read="$(printf '%s\n' "$srcs" | wc -l)"
    [ "$n_read" -ge 2 ] && ok || bad "drift guard read only $n_read snippet source(s) from $CS"
  else
    bad "drift guard read no snippet source list from $CS — it cannot vouch for the carve-out"
  fi
else
  bad "DocSnippetCompilationTests.cs not found — the carve-out drift guard cannot run"
fi

if [ -f "$GUARD_CS" ]; then
  if gpaths="$(guard_paths "$GUARD_CS")"; then
    missing="$(printf '%s\n' "$gpaths" | fast_path_members)"
    if [ -z "$missing" ]; then ok; else
      while IFS= read -r s; do
        bad "documented-defaults guard file '$s' is classified docs-only (a PR changing its constant would skip Unit Tests)"
      done <<< "$missing"
    fi
    n_read="$(printf '%s\n' "$gpaths" | wc -l)"
    [ "$n_read" -ge 5 ] && ok || bad "drift guard read only $n_read file(s) from $GUARD_CS"
  else
    bad "drift guard read no file path from $GUARD_CS — it cannot vouch for the carve-out"
  fi
else
  bad "DocumentedDefaultsGuardTests.cs not found — the carve-out drift guard cannot run"
fi

# --- drift guard negative controls: the guard must be able to turn red ---
CTRL="$(mktemp -d -p "$TMP_ROOT")"
printf '%s\n' 'class T {' '    private static readonly string[] _snippetSources =' '    [' \
  '        "README.md",' '        "docs/operations/not-in-the-carveout.md",' '    ];' \
  '    void M() { foreach (var relativePath in _snippetSources) { } }' '}' > "$CTRL/outside.cs"
out="$(snippet_sources "$CTRL/outside.cs" | fast_path_members)"
[ "$out" = "docs/operations/not-in-the-carveout.md" ] && ok \
  || bad "negative control: a source outside the carve-out must be reported, got '$out'"
printf '%s\n' 'class T {' '    private const string A = "docs/guides/x.md";' \
  '    private const string B = "docs/operations/y.md";' '}' > "$CTRL/guard.cs"
out="$(guard_paths "$CTRL/guard.cs" | fast_path_members)"
[ "$out" = "docs/operations/y.md" ] && ok \
  || bad "negative control: a guard file outside the carve-out must be reported, got '$out'"
printf '%s\n' 'class T {' '    void M() {' '        var sources = new[] { "README.md", "docs/README-technical.md" };' \
  '        foreach (var s in sources) { }' '    }' '}' > "$CTRL/local.cs"
[ "$(snippet_sources "$CTRL/local.cs")" = "$(printf '%s\n' README.md docs/README-technical.md | sort -u)" ] && ok \
  || bad "shape control: a local 'var sources = new[] {...}' list must be read"
printf '%s\n' 'class T {' '    private static readonly string[] _paths = [ "README.md" ];' '}' > "$CTRL/none.cs"
if snippet_sources "$CTRL/none.cs" >/dev/null; then
  bad "negative control: a file with no iterated source list must fail the guard, not pass it"
else ok; fi
if guard_paths "$CTRL/none.cs" >/dev/null; then
  bad "negative control: a guard file naming no src/ or docs/ path must fail the guard, not pass it"
else ok; fi

echo "---"; echo "passed=$pass failed=$fails"
[ "$fails" -eq 0 ] || exit 1
echo "OK"
