# Continuous Integration

The repository [CI workflow](../../.github/workflows/ci.yml) runs on pushes, pull requests, and manual dispatch. It supplies Docker, real server databases, and Chromium when a development machine does not have them.

## Jobs

Eight jobs run independently:

1. **Web dependency audit** runs `npm audit` against `web/package-lock.json`. It is its own job so that an advisory published upstream cannot end the run before anything has been built.
2. **Build and unit tests** installs .NET 10 and Node.js 24, restores the backend, builds the backend and frontend, and runs tests that do not require Docker.
3. **Verify .NET formatting** restores the solution in its own parallel job and runs `dotnet format StructaDoc.slnx --verify-no-changes --no-restore`, keeping formatting out of the build-and-test critical path while still gating releases.
4. **LibreOffice legacy format integration** restores the Ubuntu package archives from an Actions cache and installs the same LibreOffice no-GUI components as the production image. Downloading those packages is what makes the job slow on a hosted runner; apt still verifies each cached package against the signed package indexes before installing it. The job enables the environment-gated integration test and converts checked-in real DOC, XLS, and PPT fixtures through the production converter and process runner.
5. **Layout worker tests** installs the optional layout inference worker's pinned Python environment from `runtime/layout-worker/uv.lock` and runs its weight-free pytest suite — including one check that runs the real `MinerULayoutDetectionProvider` adapter against the worker over HTTP. Model weights are never downloaded in CI; the real-image smoke is a manual procedure in the [layout runtime deployment guide](../deployment/layout-runtime.md).
6. **Generated consumer SDK** starts the built Host, exports the consumer OpenAPI document, runs the pinned OpenAPI Generator C# client generator, and compiles the generated project. This catches schemas that are valid OpenAPI but unusable by the supported generator.
7. **PostgreSQL, MySQL, and MariaDB contracts** sets `STRUCTADOC_RUN_DATABASE_CONTRACT_TESTS=1`; Testcontainers starts PostgreSQL 17, MySQL 8.4, and MariaDB 11.4 and runs the same migration, persistence, lease, recovery, and canonical-commit contracts.
8. **Production container and browser smoke test** builds the real Dockerfile (reusing the release registry cache read-only), starts it with a read-only root filesystem and dropped capabilities, verifies health and system endpoints, checks that the running image reports the commit that built it, checks that a forwarded header from a peer nothing trusts is refused and reported, and uses Chromium to exercise administrator sign-in, Provider configuration, PDF upload, parsing, the administration area, and the API description page. The same job also seeds a succeeded Parse Run whose Assets together exceed the 256 MiB `/tmp` mount and exports it through the real API in its own container: the served ZIP must be larger than that mount, staged under `/data/temp/exports` rather than the bounded tmpfs, and leave nothing staged once the response is disposed. That large-export check runs only here, because the production image's own container flags are what make the quota conflict real.

Two more publish, both only for a release tag:

9. **Publish image to GitHub Container Registry** waits for all eight, builds the same Dockerfile for `linux/amd64` and `linux/arm64`, and pushes one multi-platform tag to `ghcr.io`. The multi-platform build runs in this job, so an ARM64-only failure stops the release before a manifest is pushed. A stable `v*` tag publishes the stable release names, a prerelease tag publishes only its exact version, and a push to `main` publishes nothing. See [Published Images](#published-images).
10. **Publish GitHub release** runs for a `v*` tag alone. It waits for the image, then creates either a normal release for a stable tag or a prerelease for a tag with a SemVer prerelease suffix. Its notes are the ones GitHub generates from the pull requests merged since the previous tag, with the `docker pull` line placed above them.

TRX results, Playwright HTML reports, screenshots, failure traces/videos, and container logs are uploaded as Actions artifacts. Temporary administrator credentials exist only in the isolated runner environment and are not repository secrets or production defaults.

## Published Images

`ghcr.io/philfanzhou/structadoc` receives `latest`, `<version>`, and `<major>.<minor>` from a stable `v*` tag, and only the exact `<version>` from a prerelease tag such as `v0.1.9-rc.1`. Nothing else publishes: a push to `main` runs CI and pushes no image.

`latest` names the newest stable release. Whoever pulls it did not choose a tag, and a `latest` reporting an `-rc` version would be a release candidate handed to someone who never asked for one, so the rule that produces it is gated on a stable tag rather than given to whichever build published most recently.

There is no `edge` tag. A push to `main` runs every check job and publishes nothing, so every tag in the registry names a release and no mutable name follows the default branch.

`sha-<commit>` is not published. A deployment that named a commit names a version instead, or a digest, which is the only immutable name in either case. Images already published under a commit name stay in the registry; no new ones appear.

Releasing is one push. `git tag -a v0.1.0 && git push origin v0.1.0` produces a stable release, while `git tag -a v0.1.1-rc.1 && git push origin v0.1.1-rc.1` produces a GitHub prerelease and only the exact `0.1.1-rc.1` image tag. A prerelease never moves `latest` or stable major/minor names. The tag also supplies the `VERSION` build argument, so the version the registry advertises and the version the running service reports come from the same place and cannot drift. The publishing job runs only for a release tag, so the image the registry receives always carries the tag's version rather than the placeholder `Directory.Build.props` declares.

Both image-building jobs pass `SOURCE_REVISION`, and the container job then asks the running image for it. This is checked rather than assumed because nothing inside the image can derive it: `.dockerignore` excludes `.git`, so the SourceLink the SDK ships finds no repository and stamps nothing. A build argument that quietly stopped being passed would leave every deployment unable to say which commit it is, while every health check still passed.

Publishing waits on all eight check jobs above it, so a tag in the registry is an image whose legacy Office fixtures converted through real LibreOffice, whose layout worker suite passed, whose consumer SDK generated and compiled, and which built, started under the production security flags, answered readiness, and served a browser flow. An image that failed any of that is never pushed, which is what keeps `latest` from being the least tested thing in the registry. The release job waits on publishing in turn, so a release never names an image nobody can pull.

A tag whose run failed that way is not moved onto the fix. A name that has been pushed stays where it is even when it published nothing, and the next tag carries the release instead. A tag that can be repointed is not something a deployment can be pinned to, and the run that failed stays legible as what it was rather than being overwritten by a later attempt.

Note that a release builds rather than promotes: the tag run compiles the source again and stamps the version the tag names into it. No image from an earlier run is retagged, and none is kept waiting for a release to claim it.

The publish job reads and writes a shared BuildKit cache at `ghcr.io/philfanzhou/structadoc:buildcache`. An Actions cache is scoped to one ref, so a release tag could not restore the cache exported by the previous tag; the registry cache is shared across tags and lets a later release reuse the runtime layers. The container smoke job also reads that cache with `--cache-from` but never writes it, so pull-request builds can reuse base layers without evicting entries the next release depends on.

The push is authenticated with the workflow's own `GITHUB_TOKEN` rather than a stored credential; no registry secret exists in this repository. Each image carries a signed build provenance attestation naming the workflow, commit, and build parameters that produced it, and an SBOM. `gh attestation verify oci://ghcr.io/philfanzhou/structadoc:latest --owner philfanzhou` checks one against this repository.

The container job still builds the image itself rather than pulling this one. It runs in parallel with publishing, and a smoke test that depended on a registry would be testing a previous commit's artifact.

## What Covers Parsing

Parsing is the part of the product that is hardest to reach from a test, and the coverage is split deliberately:

- `ParseRunExecutorTests` substitutes the Provider and covers the orchestration around it: conversion, checkpoints, deadlines, and the failure classes.
- `ParseExecutionEndToEndTests` substitutes nothing below the public API. It starts a MinerU-shaped HTTP server on a real socket, configures a real `mineru-local` Provider against it, and lets the resident Worker carry a Parse Run from `queued` to `succeeded`. It then reads the Blocks, Pages, Assets, Artifacts, Markdown, and a ZIP export back through the API. This is what exercises the real HTTP adapter, the archive download, normalization, and the canonical commit together.
- The browser job runs the production image as shipped and points a Provider at an address the Host itself refuses. That covers what is specific to the image: the resident Worker starts, claims a queued run, calls out over HTTP, records a final status, and the workspace shows it without anyone pressing refresh. It passes no `Worker__` variable, so it also holds that a configured Provider is the only thing standing between an upload and an execution attempt.

What no test covers is a real MinerU service. Nothing in CI can supply one, so the first real parse remains a deployment step rather than a verified one; everything up to the Provider's own behaviour is verified.

## Test Runner

Tests run on Microsoft.Testing.Platform rather than VSTest. `global.json` selects it for the whole repository, so the commands below need no extra argument and no project opts in on its own. Each test project builds as its own executable, and xunit v3 supplies the runner directly instead of a separate VSTest adapter.

The difference shows up in reporting: a TRX file comes from `--report-trx` rather than `--logger "trx;..."`. The .NET 10 SDK cannot drive Microsoft.Testing.Platform through VSTest at all, so the old form is an error rather than a slower path to the same result.

## Local Reproduction

Without Docker:

```bash
cd web
npm ci
npm run build
npm run test:e2e -- --list
cd ..
dotnet restore StructaDoc.slnx
dotnet format StructaDoc.slnx --verify-no-changes --no-restore
dotnet test StructaDoc.slnx
```

The formatting command above is the authoritative local check. CI runs the same command in its
own parallel job after the .NET restore.

With a Docker-compatible engine, run the real database contracts:

```bash
STRUCTADOC_RUN_DATABASE_CONTRACT_TESTS=1 \
dotnet test tests/StructaDoc.DatabaseContractTests/StructaDoc.DatabaseContractTests.csproj
```

PowerShell:

```powershell
$env:STRUCTADOC_RUN_DATABASE_CONTRACT_TESTS = '1'
dotnet test tests/StructaDoc.DatabaseContractTests/StructaDoc.DatabaseContractTests.csproj
```

With LibreOffice installed, run the real legacy Office conversions:

```bash
STRUCTADOC_RUN_LIBREOFFICE_INTEGRATION_TESTS=1 \
dotnet test tests/StructaDoc.Persistence.Tests/StructaDoc.Persistence.Tests.csproj
```

PowerShell:

```powershell
$env:STRUCTADOC_RUN_LIBREOFFICE_INTEGRATION_TESTS = '1'
dotnet test tests/StructaDoc.Persistence.Tests/StructaDoc.Persistence.Tests.csproj
```

Set `STRUCTADOC_LIBREOFFICE_EXECUTABLE` only when the executable is not available as `libreoffice` on `PATH`.

Browser tests default to `http://127.0.0.1:8080`. Override it with `STRUCTADOC_E2E_BASE_URL`; inject the test administrator through `STRUCTADOC_E2E_ADMIN_USERNAME` and `STRUCTADOC_E2E_ADMIN_PASSWORD`.

## Interpretation Rules

- Local build success does not substitute for the real database or production-container jobs.
- A workflow definition is not proof that its jobs passed; use the run associated with the current commit.
- A red run in the history is not the current status. Compare a run's head SHA with `origin/main` and read the newest one; an older failure is usually one a later commit already fixed.
- Do not weaken tests or suppress package audits to make CI green.
- Preserve failure artifacts long enough to diagnose database, browser, and container regressions.
