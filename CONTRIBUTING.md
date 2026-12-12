# Contributing to Verbara.Sdk

Thank you for your interest in contributing to Verbara.Sdk! This document provides guidelines and instructions for contributing.

## Getting Started

### Prerequisites

- [.NET 10.0.100+](https://dotnet.microsoft.com/download) (pinned in `global.json`)
- Docker (for running Asterisk containers in integration/functional tests)
- An Asterisk 22 or 23 instance with AMI enabled (for manual testing; see `docs/guides/asterisk-version-matrix.md`)

### Setup

```bash
git clone https://github.com/verbara/Verbara.Sdk.git
cd Verbara.Sdk
dotnet build Verbara.Sdk.slnx
dotnet test Verbara.Sdk.slnx

# One-time: install the pre-commit hook that lints CLAUDE.md + .claude/
# on every commit using claudelint. Install claudelint first:
#   npm install -g claude-code-lint
./tools/install-hooks.sh
```

### Project Structure

```
src/                    # 29 SDK packages: 9 core + 8 VoiceAi + 4 Push + 2 Sessions backends
                        # + 2 Cluster (Primitives + Postgres) + 1 Data.Npgsql + 1 Resilience
                        # + 1 OpenTelemetry meta + 1 SourceGenerators analyzer
Examples/               # 25 example applications (BasicAmi, FastAGI, ARI, Sessions, VoiceAi, ...)
Tests/                  # 34 test projects — Unit, Functional, Integration (Testcontainers) —
                        # plus 3 shared test-infrastructure libraries and the benchmarks
docker/                 # Docker Compose stacks for development and testing
docs/                   # Architecture (specs + decisions + research) and guides
```

## Development Workflow

### Branch Naming

- `feat/description` — New features
- `fix/description` — Bug fixes
- `docs/description` — Documentation only
- `test/description` — Test additions or fixes
- `refactor/description` — Code refactoring

### Commit Messages

We use [Conventional Commits](https://www.conventionalcommits.org/):

```
feat(ami): add PJSIPShowRegistrationsAction
fix(live): fix race condition in ChannelManager state update
docs: update high-load tuning guide
test: add functional tests for queue events
refactor(agi): extract command parser into separate class
```

Scope is optional but recommended. Common scopes: `ami`, `agi`, `ari`, `live`, `sessions`, `push`, `hosting`, `voiceai`, `activities`, `config`, `audio`, `docker`.

### Code Conventions

- **AOT constraint:** No reflection at runtime. Use source generators, `[JsonSerializable]`, `[OptionsValidator]`.
- **Async-first:** All I/O uses `ValueTask`/`Task` with `CancellationToken` support.
- **Private fields:** `_camelCase` prefix.
- **File-scoped namespaces** (warning-level enforcement).
- **TreatWarningsAsErrors** is on globally — build must be 0 warnings.
- **Test naming:** `Method_ShouldExpected_WhenCondition`.
- **Test stack:** xUnit v3 (`xunit.v3`), FluentAssertions and NSubstitute. Their versions are pinned in `Directory.Packages.props`; read them there, because a copy here goes stale.
- **xUnit v3 on VSTest:** every test project runs through `xunit.runner.visualstudio` (`IsTestingPlatformApplication` is `false` in `Directory.Build.props`), so `dotnet test`, the Category filter and `coverlet.runsettings` work as before. Pass `TestContext.Current.CancellationToken` to calls that take a token (analyzer rule xUnit1051; the build treats it as an error, and it is fixed, never suppressed), and do test cleanup in `IAsyncLifetime.DisposeAsync`: v3 never calls `Dispose` on a class that also implements `IAsyncLifetime`.
- **Central package management:** All NuGet versions in `Directory.Packages.props`.

### Build & Test

```bash
# Build entire solution
dotnet build Verbara.Sdk.slnx

# Run the unit lane (the filter CI's Unit Tests job uses)
dotnet test Verbara.Sdk.slnx --filter "Category!=Functional&Category!=Integration&Category!=Realtime&Category!=Spike"

# Run a specific test project
dotnet test Tests/Verbara.Sdk.Ami.Tests/

# Run a single test by name
dotnet test Tests/Verbara.Sdk.Ami.Tests/ --filter "FullyQualifiedName~AmiProtocolReaderTests"

# Run functional + integration tests (requires Docker; Testcontainers starts the containers)
dotnet test Verbara.Sdk.slnx --filter "Category=Functional|Category=Integration|Category=Realtime" -- RunConfiguration.MaxCpuCount=1
```

Every Docker network and container a test run creates is named `{prefix}{purpose}-{8 hex}` and labelled
`org.verbara.test.prefix={prefix}`. Two optional environment variables keep runs that share one Docker daemon apart:

- `VERBARA_FUNCTIONAL_DOCKER_PREFIX` — the name prefix and label value (default `verbara-`). Give each concurrent run
  its own, for example `agent7-`. It must start with a letter or digit and hold only letters, digits, `_`, `.` or `-`.
- `VERBARA_FUNCTIONAL_DOCKER_SUBNET` — an IPv4 range of prefix length `/24` or shorter (for example `10.215.0.0/20`).
  When set, each network takes a free `/24` of it, moving to the next one when the daemon reports the slot in use;
  when unset, the daemon picks the subnet. Give concurrent runs disjoint ranges, and keep them outside Docker's
  default address pools (`172.17.0.0/16` to `172.31.0.0/16`, and `192.168.0.0/16`): a slot there takes a whole
  default block away from the runs that set no range, and once one of those runs holds the block, every slot inside
  it is refused. Tests where Asterisk dials back to the test host (AGI, AudioSocket, external media) need traffic from
  the range to reach the host: if a host firewall admits `172.16.0.0/12`, a range in `172.16.0.0/16` (for example
  `172.16.0.0/20`) is admitted and lies outside the default pools; otherwise admit the range in the firewall, or
  those tests time out.

A malformed value of either variable fails every fixture when it asks for its run name, before it creates anything.
To list what one run left behind:

```bash
docker network ls --filter label=org.verbara.test.prefix=agent7- ; docker ps -a --filter label=org.verbara.test.prefix=agent7-
```

## Pull Request Process

1. **Fork and branch** from `main`.
2. **Write tests first** — follow TDD. New features need unit tests. Bug fixes need a regression test.
3. **Build must pass** with 0 warnings (`TreatWarningsAsErrors` is on).
4. **All existing tests must pass.**
5. **Keep PRs focused** — one feature or fix per PR. Don't mix refactoring with features.
6. **Update CHANGELOG.md** if your change is user-facing.
7. **Submit PR** with a clear description of what and why.

### PR Review Criteria

- Does it build with 0 warnings?
- Are there tests? Do they pass?
- Does it follow the code conventions above?
- Is it AOT-safe (no runtime reflection)?
- Is the commit message conventional?

## Release Process (Maintainers)

Releases are driven by tag pushes matching `v*` (e.g. `v1.12.0`, `v1.12.1`). The `.github/workflows/publish.yml` workflow checks that the tagged commit was built green on `main`, builds in Release, packs every shipping project, builds the release notes from `CHANGELOG.md`, pushes all `.nupkg` files to nuget.org via `dotnet nuget push --skip-duplicate`, and creates the GitHub Release. No manual `dotnet nuget push` or `gh release create` is needed.

### One-time setup — nuget.org Trusted Publishing

`publish.yml` holds no API key. It pushes through nuget.org [Trusted Publishing](https://learn.microsoft.com/nuget/nuget-org/trusted-publishing): the job requests a GitHub OIDC token (`id-token: write`) and the `NuGet/login` step exchanges it with nuget.org for a push key that is valid for one hour. nuget.org issues that key only to this repository's `publish.yml`, as a Trusted Publishing policy on the package owner's account allows.

Two things must be in place, both set once:

1. **A Trusted Publishing policy on nuget.org** (account menu → *Trusted Publishing*), on the account that owns the `Verbara.Sdk*` packages:
   - Repository owner `verbara`, repository `Verbara.Sdk`, workflow file `publish.yml`, no environment.
   - Scope *Push new packages and package versions*, glob pattern `Verbara.Sdk*`.

   When editing an existing policy, check the glob field before saving: the edit form can show it empty, and saving it empty leaves the policy covering no package.
2. **The `NUGET_USER` repository variable**: the nuget.org profile name of that account (the policy's *Package owner*), never an e-mail address. A variable is not masked in logs, which are public here, so it must hold only what the nuget.org profile already shows:

   ```bash
   gh variable set NUGET_USER --repo verbara/Verbara.Sdk --body <nuget.org profile name>
   ```

A dispatched dry run (step 3 below) runs the login too, so it proves the exchange works before a tag depends on it; its log reads `Successfully exchanged OIDC token for NuGet API key.` and the key it gets is never used.

### Cutting a release

A release is two pull requests and one tag push. `main` takes changes only through the merge queue, so neither the version bump nor the baseline move is committed to it directly.

```bash
# 1. Read the current state from the tree, not from memory.
git switch main && git pull --ff-only && git fetch --tags
grep -o '<PackageVersion>[^<]*' Directory.Build.props
git tag --list 'v*' --sort=-v:refname | head -3

# 2. Release PR, titled `chore(release): X.Y.Z`. It touches four files:
#    - Directory.Build.props   <PackageVersion> → X.Y.Z
#    - CHANGELOG.md            rename `## [Unreleased]` to `## [X.Y.Z] - YYYY-MM-DD`
#                              and open a new, empty `## [Unreleased]` above it
#    - README.md               the Status block headline → **vX.Y.Z**
#                              (StatusBlockCoherenceTests fails while it disagrees with <PackageVersion>)
#    - docs/claim-registry.md  the headline-version row
#    A section with a `### Changed — BREAKING` heading ships as a minor. A section whose
#    breaking entries are all `### Fixed — BREAKING` may ship as a patch.

# 3. Optional readiness check, after the release PR is merged: run publish.yml on main by
#    workflow_dispatch. It is a dry run — it packs, verifies the version and builds the notes
#    from the CHANGELOG section, and publishes nothing. A dry run that FAILS leaves a failed
#    check run on the release commit, and the tag's provenance check refuses that commit until
#    the run is re-run green.
gh workflow run publish.yml --ref main

# 4. Tag the merged release commit and push the tag. This fires publish.yml.
#    The `release-tags` ruleset restricts creating, updating and deleting v* tags
#    to organisation admins.
git tag -a vX.Y.Z -m "vX.Y.Z" <release-commit-sha>
git push origin vX.Y.Z
gh run watch --exit-status

# 5. publish.yml polls the feed for ONE package. Confirm all of them:
for d in src/*/; do
  p="$(basename "$d" | tr '[:upper:]' '[:lower:]')"
  curl -fsS "https://api.nuget.org/v3-flatcontainer/$p/index.json" | grep -q '"X.Y.Z"' || echo "not on the feed yet: $p"
done

# 6. Baseline PR, titled `chore(release): move the package validation baseline to X.Y.Z`,
#    opened only after the tag exists:
#    - Directory.Build.props   <PackageValidationBaselineVersion> → X.Y.Z
#    - delete every src/**/CompatibilitySuppressions.xml
```

Between the two PRs the **Release Hygiene** workflow reports two expected states: after the release PR merges, *Publish Liveness* stays green and carries a "Release staged" notice (the version is staged but never tagged) until the tag is pushed; after the tag is pushed, *ApiCompat Baseline* fails, saying the baseline is behind the newest tag, until the baseline PR merges (`scripts/ci/check-publish-liveness.sh`, `scripts/ci/check-apicompat-baseline.sh`). Neither blocks a merge or a publish. *Publish Liveness* reports everything else it finds the same way, as notices on a green run — shipped content waiting a while ("Release cadence"), an `[Unreleased]` section near the release-body cap ("Release notes size") — and goes red only when it cannot read the version.

If `publish.yml` refuses or fails, **do not delete and re-push the tag** — the `release-tags` ruleset blocks it for everyone except organisation admins, and no failure needs it:

- **The provenance check refused the tag** (a completed check run on the tagged commit did not conclude success, skipped or neutral — `scripts/ci/check-release-provenance.sh`). Re-run the failed check, then re-run the publish run:

  ```bash
  gh run rerun <failed-run-id> --failed
  gh run rerun <publish-run-id>
  ```

- **The Trusted Publishing login failed.** Nothing was pushed. Check that the nuget.org policy is active and still names this repository, `publish.yml` and the `Verbara.Sdk*` glob, and that `NUGET_USER` holds the policy owner's profile name; then re-run the publish run.

- **The push stopped partway through.** Fix the cause and re-run the publish run. `--skip-duplicate` skips the packages already on the feed, and the run then checks the feed and creates the GitHub Release if it does not exist yet.

## Reporting Issues

- Use [GitHub Issues](https://github.com/verbara/Verbara.Sdk/issues) for bugs and feature requests.
- For security vulnerabilities, see [SECURITY.md](SECURITY.md).

## License

By contributing, you agree that your contributions will be licensed under the [MIT License](LICENSE).
