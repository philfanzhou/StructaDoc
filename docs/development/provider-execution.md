# Provider Execution Boundary

This note describes the current execution contract. Provider responsibilities follow [ADR-0002](../adr/0002-parser-provider-abstraction.md); states and recovery follow the [Parse Job Lifecycle](../specifications/parse-job-lifecycle.md).

## Internal Contract

`IParseProvider` isolates MinerU protocols and can:

- report native media types, file/page limits, and cancellation capability;
- prepare and submit a task using Parse Run ID, immutable configuration, sanitized options, and a reopenable source stream;
- return a persistent submission checkpoint when remote allocation precedes upload;
- poll by a separate external task ID;
- open final results as streams rather than buffering ZIP or large JSON;
- attempt cancellation when supported.

Provider states remain internal. `ProviderException` exposes a stable code, sanitized message, and transient/configuration/input/permanent/security category. Upstream bodies, tokens, and signed URL queries never enter exceptions or logs.

`ProviderCredential.ToString()` is always `[redacted]`; only adapter request construction can read the value explicitly. This reduces accidental logging but does not replace log review or memory hygiene.

## Layout Detection Execution

`ILayoutDetectionProvider` is a second, separate internal execution contract for the non-archiving
image layout-detection mode of [ADR-0013](../adr/0013-non-archiving-layout-detection.md), whose
serving backend is selected per [ADR-0014](../adr/0014-cloud-layout-backend.md). It is
synchronous request/response — one JPEG or PNG page image in, normalized layout regions out — and
deliberately not an `IParseProvider` operation, because it takes no Parse Run, no immutable
configuration version of its own, and no persisted result. `IParseProvider`, `ProviderCapabilities`,
and the MinerU Cloud/Local full-parsing adapters are unchanged, and neither side implements the
other's contract, so no path exists from a layout request into full document parsing.

- The request carries validated image bytes, the media type (`image/jpeg` or `image/png`), and the
  caller's bounded header inspection facts — the stored pixel dimensions and the EXIF orientation —
  bounded to 32 MiB. The endpoint that calls the contract owns request validation, authorization,
  and the caller's deadline, which arrive through the cancellation token. Cancellation propagates
  as cancellation, not as a Provider error.
- The result carries normalized regions — a generic lowercase type label plus a box in the
  canonical bounding-box convention of the Canonical Model (Section 9: top-left origin, `x`
  rightward, `y` downward, values in `[0, 1]`) — the source image dimensions the response reports,
  engine/model/version information when the backend supplies it, and a bounded diagnostics slot
  that the cloud backend always uses to state that the cloud executed its full pipeline.
- The capability is declared by resolution, not by extending `ProviderCapabilities`:
  `ILayoutDetectionProviderResolver.Resolve` reads the bound `LayoutBackendSelection` — the
  `Layout:Backend` setting plus the selected backend's configuration — and either returns the
  registered implementation or throws `ProviderException` `layout-capability-unsupported`
  (Configuration category), the explicit unsupported-capability error. The runtime backend's
  unsupported state is a blank `LayoutRuntime:BaseUrl`; the cloud backend's is a default Provider
  that is absent, disabled, not a MinerU Cloud one, or missing its credential, decided per request
  by the implementation's configuration source. There is no fallback between backends.
- The path is non-persistent: the contract, the resolution, and the adapters reference no Document,
  Parse Run, Page, Block, Asset, Artifact, or request-result store and no storage client. An
  architecture test holds that structural guarantee; the end-to-end proof (real stores stay
  empty) belongs to the endpoint task.
- Two implementations exist, exactly one registered per host by the selected backend.
  `MinerULayoutDetectionProvider` speaks the single-route runtime protocol described in
  [MinerU HTTP Provider Adapters](./mineru-http-providers.md); the runtime itself is a separate
  deployment component shipped as the optional worker under `runtime/layout-worker/`
  ([Layout Runtime](../deployment/layout-runtime.md)). `MinerUCloudLayoutDetectionProvider` runs
  the official cloud extraction exchange through the configured default MinerU Cloud Provider,
  also described in that document.

### The Public Layout Endpoint

`POST /api/v1/layout/detect` is the surface all of the above serves. It is API-client-only —
guarded by the `layout:detect` scope, with no interactive-session branch — and takes one JPEG or
PNG in the `file` multipart field. The endpoint, not the contract, owns what reaches the backend:

- Request shape first, body later: a non-multipart request, a missing or wrong `file` field, or a
  second file answers `400 layout-request-invalid` before the body is read. The file section is
  then read directly into a bounded in-memory buffer — no form binding, no temporary files on the
  path — and bytes past the 32 MiB image bound answer `413 layout-input-too-large` mid-copy.
- Validation is against the actual bytes: the signature decides the format (`415
  layout-media-type-unsupported` for anything else or for a declared type that contradicts it),
  and the header dimensions plus EXIF orientation are bounded by fixed constants — 32,000 pixels
  per dimension and 100,000,000 pixels in total, checked against the orientation-adjusted size —
  with no settings keys involved. The MinerU Cloud backend also enforces its 10 MB upload limit.
  It re-encodes larger inputs once at the original resolution. A JPEG that still exceeds the
  limit, or a cloud size refusal, answers `413 layout-input-too-large`. An oversized source
  that cannot be decoded for conversion answers `400 layout-request-invalid`.
- Overload and the deadline: a fixed in-flight cap rejects excess layout requests with `429` plus a short
  `Retry-After` before execution begins (the adapters' own semaphores remain the only queue), and the deadline is the caller's cancellation plus the selected backend's bound — the runtime's
  `LayoutRuntime:Timeout` or the cloud route's fixed overall deadline. There is no second endpoint timer.
- Every Provider failure maps to a stable outcome: unsupported capability (including the cloud
  configuration states) `503 layout-capability-unsupported`, deadline expiry `504 layout-timeout`,
  other transient failures and malformed or oversized backend output `502`
  (`layout-runtime-unavailable` / `layout-output-invalid`), and a backend that refused the
  exchange itself `502 layout-runtime-rejected` / `503 layout-runtime-unavailable`. Caller
  cancellation closes the connection with no response written.
- The response is versioned and Provider-neutral: request identifier (the correlation ID), the
  original image's stored dimensions, an explicit `coordinateFrame` statement, the EXIF orientation
  the endpoint derived, regions with response-local IDs and generic labels, engine information when
  the backend supplies it, and a bounded `diagnostics` slot. Region geometry is always in the
  original image's stored frame — the cloud backend maps the orientation-applied geometry it
  receives back into it — so a consumer applying the reported orientation rotates exactly once. An
  explicitly empty region list is a documented success: the backend looked and found nothing.

### Image Text Recognition

`IImageRecognitionProvider` is the second non-archiving execution contract
([ADR-0015](../adr/0015-non-archiving-image-text-recognition.md)), deliberately separate from the
layout contract so a layout implementation can never return text. It takes the same inspected
image input (`LayoutDetectionRequest`) and returns `ImageRecognitionResult`: blocks in the
backend's reading order, each with a registered Canonical Model Block type, optional content in
`plain`, `html`, or `latex`, a normalized box, its lines (text plus box) for text-bearing blocks,
and optional `caption`/`footnote` text. Every box is in the stored frame of the original image.

- The capability is declared by resolution: `IImageRecognitionProviderResolver.Resolve` returns
  the registered implementation or throws `ProviderException`
  `recognition-capability-unsupported` (Configuration category). `Recognition:Enabled` (default
  false, restart-bound) decides whether `MinerUCloudImageRecognitionProvider` is registered at
  all; nothing else can serve the mode, independently of `Layout:Backend`.
- The adapter shares the cloud layout backend's exchange — HTTP clients, per-request
  configuration source, and one Host-wide `MinerUCloudExchangeLimiter` (4 concurrent exchanges
  across both modes) — and an architecture test holds that it references no persistence,
  storage, or settings store.

`POST /api/v1/image/recognize` serves the contract. It is guarded by the API-client-only
`image:recognize` scope, takes the same single `file` image under the same intake as the layout
endpoint (shared `NonArchivingImageIntake`: bounded in-memory read, signature check, byte and
pixel bounds, EXIF orientation), and has its own fixed in-flight cap (8, `429
recognition-overloaded`), so recognition load never changes how the layout route answers. Its
outcomes use their own code family: `400 recognition-request-invalid`, `413
recognition-input-too-large`, `415 recognition-media-type-unsupported`, `503
recognition-capability-unsupported` (mode off, or no usable default cloud Provider), `504
recognition-timeout`, `502 recognition-output-invalid` / `recognition-backend-unavailable` /
`recognition-backend-rejected`, and `503 recognition-backend-unavailable` for configuration and
security refusals. The response keeps the layout response's frame fields (request ID, stored
width and height, `coordinateFrame`, orientation, engine, model, version, diagnostics) and
returns `blocks` with a zero-based contiguous `sequence`, `type`, `content`, `contentFormat`, an
object `bbox` (`x0`, `y0`, `x1`, `y1`), `lines`, and optional `caption` and `footnote`. One
completion log line carries status, timing, and block and line counts only.

## Execution Snapshot

`IRunExecutionContextStore` accepts only a current `RunLease` and verifies:

- the Parse Run remains `claimed` or `running`;
- claimant, concurrency version, and unexpired lease match;
- captured logical Provider configuration and version belong together;
- the Document and source object still exist.

It returns document metadata, internal object reference, sanitized options, stage, external ID, decrypted internal checkpoint, and base URL/model/backend/credential from the captured immutable version. It never switches to an administrator's later version. Sensitive values remain internal and are absent from string representations and public DTOs.

## State, Checkpoints, and Heartbeats

`IRunStateStore` permits only the live lease to update a stage. Atomic submissions persist the external ID and enter `waiting-provider` in one compare-and-set operation. Cloud first stores an encrypted continuation while remaining `submitting`, then clears it and advances after upload confirmation. External IDs are write-once.

An expired `running` job with an external ID becomes an adoption candidate. One new Worker preserves stage and attempt and resumes the existing task or checkpoint.

`ParseRunLeaseHeartbeat` serializes renewal with stage, external-ID/checkpoint, failure, and canonical result writes. Every operation receives the latest concurrency token. Before final commit it renews the lease, verifies storage, and performs the database transaction under the same session lock. A renewal failure cancels the session token, but all later writes still recheck the database lease because remote requests cannot always be cancelled.

## Recoverable Executor

`ParseRunExecution` and `ParseRunExecutor` run this sequence:

1. adopt expired resumable external work before claiming new `queued` work;
2. load the captured configuration and source and validate capabilities, media type, and size;
3. when necessary, create or reuse a constrained LibreOffice PDF snapshot;
4. perform an atomic Local submission or checkpointed Cloud submission;
5. poll with bounded delays and stream a validated result ZIP into storage;
6. rebuild a deterministic Parse Bundle from the saved archive;
7. commit canonical results under the final lease and one database transaction.

If a conversion snapshot exists, recovery reuses its PDF. If an archive exists, recovery no longer depends on Provider retention. Transient poll, download, normalization, and storage failures enter `retry-wait` while preserving recoverable state.

For a protocol without a durable submission checkpoint, an unknown submission outcome is not automatically resent; it fails with `provider-submission-outcome-unknown`. This deliberately favors avoiding duplicate external jobs over speculative resubmission.

An administrator configures an enabled default Provider; a user then uploads a document and explicitly creates a Parse Run. Uploading alone does not start parsing. The deployment must also run a Worker (`Worker__Enabled` defaults to `true`). There is no additional execution switch in the administration page: the Provider configuration selects where documents may be sent, while the deployment setting controls which Host processes queued runs.

`Worker:Enabled` remains, and is a deployment choice rather than a pause button: it lets a Host serve the API while other Hosts do the parsing. It is not settable from a browser. Pausing parsing is done by disabling the Provider, which stops new runs from being created; runs already queued still carry their own configuration snapshot and will run.

`GET /api/v1/parse-execution` reports `workerEnabled` to anyone who may read Parse Runs, because a Host with no Workers queues runs behind nothing and the person watching cannot otherwise tell that from a queue about to move.

`Worker:MaxConcurrency` sets how many Parse Runs one Host executes at a time and defaults to `1`. Each slot claims under its own Worker ID, so slots never share a lease and one long-running Parse Run does not block the others. Raise it only within Provider rate limits and the independent `LibreOffice:MaxConcurrency` bound. Multiple Hosts can parallelize further through a server database; SQLite remains single-instance.

`Worker:MaxExecutionDuration` bounds a single attempt end to end, including Provider polling, and defaults to one hour. Exceeding it ends that attempt as a retriable `parse-run-execution-timeout` and frees the slot. The deadline may be shorter or longer than `Worker:LeaseDuration`: shorter guarantees the lease is still valid when the timeout is recorded, and longer relies on the heartbeat that already renews ahead of expiry. `00:00:00` disables the bound.

## Result Intake and Normalization

`IResultIntake` stores Provider ZIP results at a fixed logical key and validates compressed size, entries, expanded size, ratio, paths, duplicates, and special files. `IResultNormalizer` deterministically maps recognized MinerU Markdown, content lists, layouts, model output, and images into canonical resources. Stable logical keys and UUIDs make crash replay produce the same bundle fingerprint.

See [Provider Result Intake](./provider-result-intake.md), [Provider Result Normalization](./provider-result-normalization.md), and [MinerU HTTP Provider Adapters](./mineru-http-providers.md).

## Verified Behavior and Remaining Work

Automated coverage includes capabilities, redaction, duplicate Provider registration, encrypted Cloud checkpoint recovery, token isolation, signed-target SSRF controls, Local multipart, state/error mapping, stream ownership, immutable execution contexts, conditional stages and IDs, adoption, heartbeat concurrency, ZIP limits, Cloud/Local layout recognition, deterministic canonical mapping, and executor-to-commit integration. Real PostgreSQL, MySQL, MariaDB, production-image, and Chromium contracts pass in GitHub Actions.

The layout contract is covered against an instrumented stub runtime: success with normalized regions, the single-route guarantee (any non-layout request fails the test), malformed and oversized output rejection, deadline expiry, cancellation with slot release, the concurrency bound, unsupported-capability resolution, registration with and without a runtime, and the structural no-persistence guarantee. The cloud backend carries its own suite against an instrumented stub cloud: the official protocol route-by-route (any non-protocol request fails the test), credential isolation between the API host and the signed hosts, the observed `layout.json` shapes (upright and EXIF-rotated) reduced to the public contract, nested line/span entries not duplicated, blank pages as valid empty answers, malformed and incompatible output rejection, the per-request configuration states, the overall deadline, cancellation, and the fixed concurrency bound. The public endpoint adds the end-to-end half: every outcome row is tested against the real host with a stub provider, backend selection for both values of `Layout:Backend` and the cloud configuration error are tested through the real registration, the stores stay empty after success, failure, timeout, cancellation, and concurrent runs, no temporary files appear on the path, and the `layout:detect` scope admits API clients while refusing every other scope and interactive sessions. The recognition mode has the same two halves. Against the instrumented stub cloud: the recognition submission switches, the observed flat `layout.json` and a synthetic nested word-list shape reduced to blocks with lines, table HTML, formula LaTeX, captions, and footnotes (upright and EXIF-rotated, block and line boxes alike), nested lines, spans, and child blocks never reported as peers, `para_blocks` preferred over `preproc_blocks`, malformed output rejected under `mineru-recognition-cloud-layout-response-invalid`, the configuration states, the deadline, cancellation, the bound shared with layout exchanges, and the off-by-default registration. Against the real host with a stub provider: the response shape, the off-by-default and missing-credential configuration errors through the real registration, the failure mapping, the shared input rules, the in-flight cap, empty stores and no temporary files, log hygiene, and the `image:recognize` scope refusing `layout:detect`-only clients, other scopes, and interactive sessions while `image:recognize` does not open the layout route. The shipped runtime worker carries its own weight-free suite — wire conformance, the full-parsing guard, bounded concurrency, and the no-persistence and log hygiene inspections — plus an adapter-acceptance check that runs the real `MinerULayoutDetectionProvider` against the worker over HTTP ([Layout Runtime](../deployment/layout-runtime.md)).

Remaining work is upstream cancellation support, detailed attempt records, broader production fixtures, and deployment-specific base-URL trust policy. The final issue acceptance for the cloud layout backend and for the recognition mode — an end-to-end smoke through the deployed public endpoint with the deployment's real MinerU Cloud credential — is an environment input recorded on each issue, not a local test.
