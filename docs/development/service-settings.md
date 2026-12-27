# Service Settings

- Status: Implementation note
- Last updated: 2026-10-24

## Purpose

Administrators can manage the settings listed below under `/admin`, with their values stored in the control-plane database. The settable keys now cover the service's tuning as well as its connections: Worker lease, heartbeat, retry, and polling rhythm; the bounds on Provider result intake and normalization; the LibreOffice conversion limits; the optional layout-detection inference runtime and the layout backend choice; the local administration session lifetime and login throttling; and the console log levels, alongside storage, the business database, sign-in through an identity provider, and the upload limits. Other options remain deployment settings (see [Deployment-Minimum Keys](#deployment-minimum-keys)). Configuration files and environment variables can supply defaults or pin values that the browser cannot change.

## Where Settings Live

Stored settings live alongside administrator accounts in the control-plane database (PostgreSQL or SQLite). Clearing an ordinary setting removes its row. The OIDC role mapping has explicit stored defaults as described below.

## Precedence

1. an environment variable or command-line argument, when present;
2. a stored setting;
3. the container image's own default, when running inside the image;
4. the value the service ships with.

For ordinary keys, the service omits deployment-pinned values from the database layer so they keep precedence regardless of host builder ordering.

### OIDC administrator mapping

On the first normal startup after upgrade, keep the existing deployment configuration in place. The host captures the effective `Oidc:RoleClaim` and `Oidc:AdministratorRole` together, including any environment or command-line overrides. The two rows, a private adoption marker and an audit event commit together. A subsequent boot uses those database values even if old overrides remain. An incomplete marked pair stops startup. Other settings, including the OIDC client secret, keep their usual precedence.

Administrators can edit both fields in the OIDC panel. Clearing a field saves its shipped default (`role` or `structadoc-admin`). Restart to apply changes and verify with a new sign-in. Keep a working local administrator during the transition. A rollback to an older binary reinstates deployment precedence, so reconcile these two values before rolling back.

Level 3 is decided the same way, and had to be: `appsettings.Container.json` first tried to take its place by source position, and the web host — which reads environment variables both before and after `appsettings.json` and then chains its host configuration on at the end — has no position that is above the repository's defaults and below the deployment's at once. The file landed under `appsettings.json`, and the image started against a read-only `/app/data`. It is now applied key by key, skipping every key an environment variable or argument supplied. See [Single Container](../deployment/single-container.md) for what the image puts there.

A pinned setting is reported as managed externally and cannot be written through the API, which answers `409`. Storing a value the service would never read would report a change that did not happen.

## What a Stored Setting Reaches

A stored setting reaches the instance whose control plane holds it. Most settings are read into
configuration before anything binds options from them, so they take effect at that instance's
startup — which is why most entries in the table below say Restart.

The exceptions are `Worker:MaxConcurrency`, `Documents:MaxUploadBytes`, and the three
`Logging:LogLevel:*` keys, which the running service re-reads through a change listener: a stored
write applies on the instance that served it without a restart. The concurrency ceiling and the
upload limit are held in runtime state — the execution Worker's claim gate, and a live upload
limit read per request by the upload endpoint's request-size bound and by the storage write that
is the authoritative size rejection. Lowering the concurrency ceiling does not interrupt Parse
Runs already executing (under the lease model a started attempt runs to its own outcome); it
stops the Worker from claiming more until the running count falls below the new ceiling. The log
levels flip the level switches of the console pipeline the events written after them follow; see
[Observability](./observability.md#structured-logging-pipeline) for the pre-filter relation a
chosen level sits inside and for what a level chosen after the pipeline exists cannot do.

A listener that fails to apply does not pass silently: the stored value stays, the write is
answered with the restart it still needs, the read reports the change as pending, and the failure
is written to the log. `isPendingRestart` for these keys is reported from the value the
running service actually holds, not from what startup bound.

In the shipped single-instance deployment, one instance is the whole service, so one control plane
is the whole audience. A multi-instance deployment — several containers against one server
business database — does not widen that audience: a value written through `/admin` is stored by the
instance that served the write and read by that instance alone; the other instances' control planes
never see the row. A value that has to apply to every instance is a deployment pin (an environment
variable or command-line argument, supplied identically on each container), not a stored setting.
See [Database Support](./database-support.md) for the multi-instance control-plane boundary as a
whole.

## Settable Keys

| Key | Type | Effect |
|---|---|---|
| `Worker:MaxConcurrency` | integer, 1–64 | Live on the writing instance |
| `Worker:MaintenanceInterval` | duration, ≥ 100 ms | Restart |
| `Worker:RecoveryBatchSize` | integer, 1–10,000 | Restart |
| `Worker:LeaseDuration` | duration, ≥ 500 ms | Restart |
| `Worker:HeartbeatInterval` | duration, ≥ 50 ms and < `Worker:LeaseDuration` | Restart |
| `Worker:RetryDelay` | duration, > 0 | Restart |
| `Worker:MinimumPollDelay` | duration, ≥ 100 ms | Restart |
| `Worker:MaximumPollDelay` | duration, ≥ 100 ms and ≥ `Worker:MinimumPollDelay` | Restart |
| `Worker:MaxExecutionDuration` | duration, 0 or ≥ 1 s; `00:00:00` disables the bound | Restart |
| `Documents:UploadApiEnabled` | boolean | Restart |
| `Documents:MaxUploadBytes` | integer, 1024–8 GiB | Live on the writing instance |
| `Oidc:Enabled` | boolean | Restart |
| `Oidc:Authority` | address | Restart |
| `Oidc:ClientId` | text | Restart |
| `Oidc:ClientSecret` | secret | Restart |
| `Oidc:RequireHttpsMetadata` | boolean | Restart |
| `Oidc:NameClaim`, `Oidc:EmailClaim`, `Oidc:RoleClaim`, `Oidc:AdministratorRole` | text | Restart |
| `Authentication:AdministratorSessionLifetime` | duration, 5 minutes–7 days | Restart |
| `Authentication:LoginPermitLimit` | integer, 1–60 | Restart |
| `Authentication:LoginRateLimitWindow` | duration, 10 s–10 min | Restart |
| `Storage:Provider` | `Local` or `S3` | Restart |
| `Storage:RootPath` | text | Restart |
| `Storage:ServiceUrl` | address | Restart |
| `Storage:Region`, `Storage:Bucket`, `Storage:Prefix` | text | Restart |
| `Storage:AccessKey`, `Storage:SecretKey` | secret | Restart |
| `Storage:ForcePathStyle` | boolean | Restart |
| `Database:Provider` | `Sqlite`, `PostgreSql`, `MySql`, or `MariaDb` | Restart |
| `Database:ConnectionString` | secret | Restart |
| `Database:ServerVersion` | text | Restart |
| `ProviderResults:MaxArchiveBytes` | integer, 1–8 GiB | Restart |
| `ProviderResults:MaxEntryCount` | integer, 1–1,000,000 | Restart |
| `ProviderResults:MaxEntryBytes` | integer, 1–8 GiB | Restart |
| `ProviderResults:MaxExpandedBytes` | integer, 1–8 GiB, ≥ `MaxEntryBytes` | Restart |
| `ProviderResults:MaxCompressionRatio` | number, ≥ 1 | Restart |
| `ProviderResults:MaxEntryPathBytes` | integer, 64–16,384 | Restart |
| `ProviderResults:MaxCentralDirectoryBytes` | integer, 1–8 GiB | Restart |
| `ProviderResultNormalization:MaxMarkdownBytes` | integer, 1–`Int32.MaxValue` | Restart |
| `ProviderResultNormalization:MaxJsonBytes` | integer, 1–`Int32.MaxValue` | Restart |
| `ProviderResultNormalization:MaxAssetBytes` | integer, 1–8 GiB | Restart |
| `LibreOffice:Enabled` | boolean | Restart |
| `LibreOffice:MaxConcurrency` | integer, 1–64 | Restart |
| `LibreOffice:Timeout` | duration, ≥ 1 s | Restart |
| `LibreOffice:ResourceInspectionInterval` | duration, 50 ms–5 s | Restart |
| `LibreOffice:MaxInputBytes` | integer, 1–8 GiB | Restart |
| `LibreOffice:MaxOutputBytes` | integer, 1–8 GiB | Restart |
| `LibreOffice:MaxTemporaryBytes` | integer, 1–8 GiB, ≥ both byte limits above | Restart |
| `LayoutRuntime:BaseUrl` | address, absolute HTTP(S) without user info, query, or fragment; blank means no runtime | Restart |
| `LayoutRuntime:Credential` | secret | Restart |
| `LayoutRuntime:Timeout` | duration, ≥ 1 s | Restart |
| `LayoutRuntime:MaxConcurrency` | integer, 1–64 | Restart |
| `Layout:Backend` | `layout-runtime` or `mineru-cloud` | Restart |
| `Recognition:Enabled` | boolean, default `false` | Restart |
| `Logging:LogLevel:Default` | `Trace`–`Critical` | Live on the writing instance |
| `Logging:LogLevel:Microsoft.AspNetCore` | `Trace`–`Critical` | Live on the writing instance |
| `Logging:LogLevel:Microsoft.EntityFrameworkCore.Database.Command` | `Trace`–`Critical` | Live on the writing instance |

The three log levels are closed to the standard level names, in the spelling the
`Logging:LogLevel` configuration section has always used. Their catalog defaults restate the
shipped `appsettings.json` values — Information for the root, Warning for the two categories —
and the configuration section keeps its place in front of the pipeline, so a level chosen here
moves the switch the running console filters at but cannot widen what the deployment's own
`Logging:LogLevel` values hold back; see
[Observability](./observability.md#structured-logging-pipeline). A `Logging__LogLevel__*` pin
seeds the switch at startup, is reported as managed by the deployment, and answers `409` on
write like every other pin.

A duration is written the way the configuration files write one — `00:00:30` for thirty seconds, `1.00:00:00` for a day, with an optional fractional part for sub-second values. Any spelling the runtime accepts is stored, and the API reports the one canonical spelling back, so a saved value never looks different from itself after a reload. A number may carry a fractional part and is parsed and stored in the invariant culture only.

The `LayoutRuntime` section configures the optional layout-detection inference runtime (ADR-0013). It is a settings section rather than a Provider configuration on purpose: a layout runtime is never offered as a document-parsing Provider, creates no Parse Run, and has no immutable configuration version to snapshot. A blank `LayoutRuntime:BaseUrl` is the shipped state — no runtime configured — in which the layout capability resolves to an explicit unsupported error rather than a fallback into document parsing; the credential is optional because a runtime on a trusted network needs none, and once set it is a secret reported the same way as the others. See [MinerU HTTP Provider Adapters](./mineru-http-providers.md) for the protocol the runtime serves and [Provider Execution](./provider-execution.md) for the execution contract.

`Layout:Backend` selects which backend answers the layout-detection mode (ADR-0014): `layout-runtime` — the default, so an absent value is the shipped behavior described above — or `mineru-cloud`, which routes the exchange through the configured default MinerU Cloud Provider's official API. The choice is deliberate: nothing guesses it from a URL and no failed runtime request falls back to the cloud. The cloud route needs no `LayoutRuntime` keys, model files, Python, or a worker; it needs the enabled default MinerU Cloud Provider with its credential, and a deployment missing that answers the explicit configuration error naming what is missing. The cloud service runs its full extraction pipeline for the submitted image; the response still carries layout regions only. See [MinerU HTTP Provider Adapters](./mineru-http-providers.md#mineru-cloud-layout-backend) for the exchange and its bounds.

`Recognition:Enabled` turns on the non-archiving image text-recognition mode (ADR-0015, `POST /api/v1/image/recognize`). It is off by default, and off means no recognition implementation is registered: requests answer the explicit `recognition-capability-unsupported` error and nothing leaves the process. When it is on, the configured default MinerU Cloud Provider serves the mode — whatever `Layout:Backend` says, because the local layout runtime detects layout only — and the submitted image is transferred to that external service. A deployment without an enabled default MinerU Cloud Provider and its credential answers the same configuration error naming what is missing. See [MinerU HTTP Provider Adapters](./mineru-http-providers.md#mineru-cloud-recognition-mode).

`Storage:Provider` and `Database:Provider` are closed sets. A value outside one is refused by the write rather than at the next start, which is the only moment an administrator is still looking at what they typed. The list of accepted spellings is reported with the setting, so the web interface offers a choice instead of asking anyone to guess, and an architecture test holds it against what the options classes accept.

`Storage:AccessKey` is a secret alongside `Storage:SecretKey`. An access key identifies a credential rather than being the whole of it, but storage credentials do not go to browsers here, and whether one is set is all an administrator needs to manage it.

`Database:ConnectionString` is a secret because it usually carries a password. It is the one setting whose catalog default is deliberately empty rather than restated: a default here would be a credential compiled into the image, and what actually applies with no stored row comes from the configuration the build ships.

Settings are an allowlist. A key that could reach the store without appearing in the catalog would change behaviour no test covers, and would let one compromised administrator session reach configuration that was never meant to be writable from a browser, including paths and credentials. Unknown keys answer `404`.

The catalog restates each default because several of these keys are absent from `appsettings.json` and take their default from the options class. Tests assert the restatements against those classes, so a default cannot drift into a claim about behaviour that is not true. An empty default means the service ships without a value for that key rather than with an empty one, which is the honest description of an authority nothing supplies.

`Oidc:Scopes` is an array and cannot be expressed as one key and one value, so it is not settable. `CallbackPath` and `SignedOutCallbackPath` are not settable either, because they are addresses registered at the identity provider rather than choices. All three are reported by `GET /api/v1/admin/settings/oidc` so an administrator can see them.

The `Authentication` section is split in two. Its key-ring and bootstrap half — `DataProtectionKeysPath`, `DataProtectionKeyPersistence`, `DataProtectionRootKey`, and the `BootstrapAdministrator*` credentials — is read from the raw configuration before the store is opened, because the key ring it locates is what decrypts the stored secrets; none of it is settable, and an architecture test holds those keys out of the catalog. The tuning half — the three keys above — is bound after the stored settings have joined the configuration, which is what makes it settable: the session cookie and both sign-in rate-limit policies are built once at startup from the bound values, so a changed value reaches them at the next restart.

The two login keys are narrower than the range their options class alone accepts (1–1000 permits, a 1-second–1-hour window). Both values feed the two ServiceMantle sign-in policies, which accept a permit limit of 1–60 and a window of 10 s–10 min and stop the host at startup outside that range, so the write-time bound refuses a value there first — a browser can never store one the next start rejects. A deployment pin outside the range keeps the fail-fast startup behaviour, because whoever set it has a command line. See [Authentication](./authentication.md#local-administrator-session-flow) for what the limits protect and what needs immediate effect rather than a restart.

Nothing under `ReverseProxy` is settable either, for a different reason. It names the peer allowed to say what scheme, host, and address a request really had, which is a fact about the network the container was placed in; an administrator reaches the service through that proxy and cannot see what is in front of it, and a wrong answer lets a caller choose its own apparent address. It stays with whoever placed the container, and a test holds it out of this catalog. See [Behind a Reverse Proxy](../deployment/single-container.md#behind-a-reverse-proxy).

An address is stored without its trailing slash. An authority written with one and the issuer a provider reports without one are the same address, and the sign-in middleware compares them literally.

## Deployment-Minimum Keys

Everything an administrator adjusts from the browser reaches the service at the next restart and no earlier, which means one set of keys has to exist before the first restart can mean anything: the deployment layer. A minimal deployment supplies

- the listening port or URL prefix (`ASPNETCORE_URLS`, `--urls`),
- `ControlPlane__Provider`, the matching `ControlPlane__DatabasePath` or `ControlPlane__PostgreSqlConnectionString`, and the Data Protection key ring location (`Authentication__DataProtectionKeysPath` or database persistence with its external root key),
- `ReverseProxy__*`, because which peer may state a request's real scheme and host is a fact about the network in front of the container,
- `Database__ApplyMigrationsOnStartup` when the deployment manages migrations itself,
- bootstrap administrator credentials for the first start, and
- the pinned server-database connection details, in any deployment whose database must not depend on a browser-set value.

Everything else on the settable list above — the tuning, the limits, the storage form, even which database holds business data in a single-instance deployment — is adjustable from `/admin`. Keys the deployment pins stay readable there but answer `409` on write and are reported as managed by the deployment. The paths an administrator cannot see from inside the browser stay deployment-only altogether: `ParseExports:TemporaryPath`, `ProviderResults:TemporaryPath`, `ProviderResultNormalization:TemporaryPath`, `LibreOffice:TemporaryPath`, and `LibreOffice:ExecutablePath` name locations inside the running image, and `Worker:Enabled` stays with whoever placed the container, because a Worker switch on the page is the silent-queue failure mode removed once already (see [Taking Effect](#taking-effect)).

## Secrets

A secret is encrypted with the Data Protection key ring — `/data/keys` in the default file form, or the business database's `service_data_protection_keys` table when the deployment uses the database form — the same ring that already protects Provider credentials. The control-plane database sits beside the rest of a deployment's data and travels with every backup, so a client secret written there in the clear would travel with it.

The read API reports only whether a secret is set. Its value never reaches a browser, so an administration session that is read cannot give up a credential the reader did not write. Clearing it deletes the row, as for any other setting.

Losing or replacing the key ring makes a stored secret unreadable rather than breaking the deployment. It is dropped at startup and recorded as a fault, reported as set so it can be written over, and never reported as pending a restart, because restarting would drop it again.

## Failing to Start

A value written from a browser can be wrong in ways a configuration file cannot, because nobody is watching a container log when an administrator presses save. Settings are also written one key at a time, so a combination such as `Oidc:Enabled` without `Oidc:Authority` is reachable in an ordinary order of work and no single write can see it coming.

Refusing to start on that would take away the only surface such a deployment could be fixed from. A stored section that fails validation is dropped instead, the service starts without it, and `GET /api/v1/admin/settings/oidc` reports what was rejected. The whole section goes rather than the failing key alone: half a configuration is harder to reason about than none. The stored values are still reported so an administrator can see what they wrote; the fault is what says they are not in effect.

Tuning keys are written one at a time in exactly the same way, so the same rescue covers the combinations their own rules compare across keys: a `Worker:HeartbeatInterval` no shorter than its `Worker:LeaseDuration`, a `Worker:MaximumPollDelay` below its floor, an expansion allowance that no longer covers the entry limit, a `LibreOffice:MaxTemporaryBytes` below the limits it has to house, and a `Worker:MaxExecutionDuration` between zero and one second. Each value is one its key accepts alone, so no single write can refuse the combination; the next start drops the stored section and runs on the shipped tuning instead. A `LayoutRuntime:BaseUrl` the Provider address rule rejects is the same event for its section: the stored section is dropped, the service starts with no runtime configured, and layout requests answer the explicit unsupported-capability error until the address is corrected.

The distinction is the source of the value, not the error. Anything the deployment pins still stops the service, because whoever set it has a command line.

`Oidc`, `Authentication` (the tuning half above), `Storage`, `Database`, `Worker`, `ProviderResults`, `ProviderResultNormalization`, `LibreOffice`, `LayoutRuntime`, `Layout`, and `Recognition` are the recoverable sections. A `Layout:Backend` outside its closed set is the same event for the `Layout` section: the write itself refuses it, and a hand-edited stored value is dropped at the next start with the service back on the runtime backend. Each is dropped to the shipped default when a stored value fails to bind or validate, and each records why. An architecture test holds that every recoverable section is one the catalog can write to, since a section no browser can produce is not one that needs rescuing. More than one can be wrong at once — moving a deployment to object storage and an external database in the same sitting is an ordinary way to do that — so faults are kept per section rather than one at a time.

The identity-provider, storage, and database panels report their own fault beside the values that produced it. The tuning sections have no panel of their own, so `GET /api/v1/admin/settings/startup-faults` answers every dropped section and why — one place an administrator can check before trusting what the page reports as in force.

The business database goes further, because a wrong value there is not always a value that fails to validate. A connection string can be perfectly well formed and point at a server that is not there, credentials that are refused, or a database this build cannot migrate, and none of that is visible until the service starts. Refusing to start on it would take away the administration area, which is the only place it can be corrected from, so a startup migration that fails against a *stored* configuration is recorded and the service starts without a usable business database. Administrator sign-in, settings, storage, and the database panel all still work, because they run on the control plane. Readiness still fails, so nothing routes real traffic to a service that cannot store a document. A database the deployment pinned still stops startup exactly as before.

The administration page loads its panels independently rather than together for the same reason: Providers and API clients live in the business database, and if one failed read blanked the page, the settings needed to repair it would go with it.

## Taking Effect

Options are bound once at startup, so a stored value reaches the running service only through a
change listener. Five settings have one: `Worker:MaxConcurrency` moves the execution Worker's claim
gate; `Documents:MaxUploadBytes` moves the live upload limit that the upload endpoint's
request-size bound and the storage write during ingestion both read per request; and the three
`Logging:LogLevel:*` keys flip the console pipeline's level switches, so the events written after
the change are filtered at the new level. A write to any of them takes effect on the instance
that served it — new claims respect the concurrency ceiling, the next upload answers from the new
size limit, the next log event answers from the new level — and the report says so by reading
back what the running service holds rather than what startup bound.

`Worker:ExecutionEnabled` was the one setting that used to have such a listener and was removed,
because a switch that stood between an administrator configuring a Provider and the Worker acting
on it added nothing to that decision while producing deployments where a requested Parse Run queued
forever with nothing failing and nothing logged. The lesson shapes the listeners that exist
now: an apply that fails must be visible — the write answers that a restart is still needed, the
read reports the change as pending, and the log records the failure — and the upload limit's
authoritative rejection stays with the storage write, so a request that slips past a stale outer
bound still cannot store an oversized document.

Everything else needs a restart, and the API reports that from what actually happened rather than
from the catalog flag, so a setting that lost its listener says a restart is needed instead of
claiming an effect it did not have. `GET /api/v1/admin/settings` reports `isPendingRestart` for a
stored value the running process has not picked up.

## Restart

`POST /api/v1/admin/system/restart` stops the Host. Nothing in the image starts it again: what brings the service back is the container restart policy, so a container started without one stays down until it is started by hand. The web interface says so before asking for confirmation, and the response repeats it. Run the container with `--restart unless-stopped` if administrators are expected to use this.

The Host exits cleanly, with status `0`, so `on-failure` does not restart it. `unless-stopped` and `always` do.

## Endpoints

| Method | Path | Purpose |
|---|---|---|
| `GET` | `/api/v1/admin/settings` | Current value, source, and pending state of every settable key |
| `PUT` | `/api/v1/admin/settings` | Set or clear one key |
| `GET` | `/api/v1/admin/settings/startup-faults` | Every stored configuration section refused while starting, and why |
| `GET` | `/api/v1/admin/settings/oidc` | What sign-in is running, what was rejected at startup, and the addresses to register |
| `POST` | `/api/v1/admin/settings/oidc/test` | Fetch an authority's discovery document and check it |
| `GET` | `/api/v1/admin/settings/storage` | Which storage the running service uses, and what was rejected at startup |
| `POST` | `/api/v1/admin/settings/storage/test` | Write and remove one probe object at a candidate location |
| `GET` | `/api/v1/admin/settings/database` | Which database the running service uses, whether it answers, and whether it needs migrating |
| `POST` | `/api/v1/admin/settings/database/test` | Open a candidate database and read its migration history |
| `POST` | `/api/v1/admin/system/restart` | Stop the Host so its supervisor restarts it |

All are administrator-only, and the writes require antiforgery validation. A connection test counts as a write for that purpose: it makes the service reach an address the caller chose.

## Testing Before Committing

Storage and the database each take effect only after a restart, so a wrong value is discovered by a service that does not come back. Both can therefore be tried first, and both tests take the same shape: every field is optional and an omitted one falls back to what is in force. An administrator can check a bucket name without retyping a Secret Key the service never sends back, or test exactly what is already saved.

The storage probe writes a small object under the configured prefix and removes it again. Listing is not enough: a bucket that lists but refuses writes accepts every upload attempt and fails each one, and a local path that exists inside a read-only container looks fine until the first document arrives. The client is built the same way the running service builds its own, so a probe that passes describes the deployment that would actually run.

The database probe connects and reads migration history. It creates nothing, because a connection string pointing at the wrong database must not leave StructaDoc tables behind in it. It separates a database that is current from one that answers but has not been migrated yet, since the second is fine and the first restart fixes it.

Both report a stable code the web interface translates, plus a bounded detail. A driver's message is the useful part of a failed connection, but it is written by something that was handed a credential and may quote it back, so any message containing the submitted connection string or storage key is dropped rather than repeated to a browser.

## Rate Limiting

The three connection tests share one rate limit, because they are the settings endpoints that make the service reach an address the caller chose: twenty attempts per minute, as a sliding window, counted per administrator identity — the same stable `(issuer, subject)` pair the service persists for principals — with the caller's address standing in for requests that arrive unauthenticated. All three tests spend the one budget, so probing any of them consumes the same allowance; reading the status endpoints, writing settings, and sign-in are not limited. The limits are fixed in code rather than settable, because the budget the policy protects is the service's own outbound requests, not a tuning an administrator is better placed to choose.

A refused attempt answers with the same safe `application/problem+json` body sign-in limiting produces — the rule that fired, a correlation id, and nothing about the address probed or the caller — and each refusal is logged as a warning through the console pipeline, which is the trace it leaves. The policy is local rather than one of ServiceMantle's because neither library policy can count by StructaDoc administrator: the management policy partitions by the library's own operator identity, and consumer policies by client address alone. Registering on the same rate-limiting pipeline is what keeps the refusal identical to sign-in's.

## Remaining Work

- change listeners for the remaining restart-class keys, so fewer settings need a restart at all;
- moving existing objects and rows when storage or the database changes, which today is left where it belongs — with whoever is doing the migration.
