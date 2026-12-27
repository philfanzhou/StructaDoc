# Authentication

- Status: Implementation note
- Last updated: 2026-11-14

## Current Boundary

Authentication follows [ADR-0005](../adr/0005-authentication-and-api-clients.md) and [ADR-0006](../adr/0006-user-workspace-and-oidc.md). Interactive OIDC users, the local break-glass administrator, and machine API clients are distinct subject types.

| Subject | Credential | Stable identity / stored verifier | Revocation |
|---|---|---|---|
| OIDC user | Host-managed HttpOnly Cookie after OIDC callback | Case-sensitive `(issuer, subject)` | External identity lifecycle plus local resource grants |
| Local administrator | HttpOnly, SameSite Strict Cookie | Username in the control-plane database, upgradeable password hash, security stamp, enabled state | Disable account or change stamp |
| API client | `Authorization: ApiKey <credential>` | Client UUID, secret SHA-256, scopes, enabled/revoked state | Disable or revoke client |

The browser never receives OIDC access or identity tokens. Cookie and API-key validation consult authoritative local state; current revocation does not depend on cache expiry.

## Generic OIDC

OIDC uses Authorization Code flow with PKCE, standard discovery and token validation, and configurable scope and role-claim mapping. The stable authorization key is `(issuer, subject)`, not email, display name, username, or a Provider-private identifier.

The flow runs on ASP.NET Core's own OpenID Connect handler; no Provider SDK is referenced. The authorization request uses the code flow's standard `query` response mode — several authorities, SignaCore included, answer any other encoding with `unsupported_response_mode` — and S256 PKCE. The tokens returned by the token endpoint are kept inside the encrypted, HttpOnly application cookie and never reach browser JavaScript; the stored ID token is what the standard RP-initiated logout later sends as `id_token_hint`.

Two browser entries start the same flow. The workspace entry (`GET /api/v1/session/login`) establishes a session for any valid subject. The administration entry (`GET /api/v1/admin/session/login`) arms a pre-sign-in gate: a subject whose verified ID token does not carry the configured administrator role is refused before any session is written — no ticket, no cookie — and lands on the administration sign-in page. Every protocol failure lands on one bounded outcome of the entry that started it — `denied`, `not-admin`, `unavailable`, or `failed` — carried as `?authentication=<code>` on `/signin` or `/admin/signin`, which the web application shows as one fixed message each and then removes from the address bar. No other failure detail reaches the browser.

The workspace and administration area submit an antiforgery-protected browser form to `POST /api/v1/session/logout?redirectToHome=true`. For an OIDC session, including an OIDC administrator, the browser navigates to the authority's end-session endpoint with the stored ID token as `id_token_hint` and the request-composed `SignedOutCallbackPath` as `post_logout_redirect_uri`. StructaDoc ends its local session on the same response. For a local administrator or an authority without an end-session endpoint, `redirectToHome=true` returns the browser to `/` after ending the local session. With the parameter omitted, local-only sign-out returns `204`.

Configuration is under `Oidc`:

```json
{
  "Oidc": {
    "Enabled": true,
    "Authority": "https://identity.example.com",
    "ClientId": "structadoc",
    "ClientSecret": "from-secret-store",
    "RequireHttpsMetadata": true,
    "Scopes": ["openid", "profile", "email"],
    "RoleClaim": "role",
    "AdministratorRole": "structadoc-admin"
  }
}
```

SignaCore and other standards-compliant OIDC Providers can be configured without Provider-specific business code. Inject `ClientSecret` through a deployment secret. A SignaCore client registers as Confidential with the authorization-code grant, registers the callback and post-logout URIs the administration page reports, and requests `openid profile` only — SignaCore publishes no `email` scope, so the shipped scope list's `email` entry is removed through `Oidc:Scopes`. The administrator role is whichever role value the deployment's accounts carry, mapped through `Oidc:AdministratorRole`; the role claim must arrive in the ID token, which is where SignaCore puts it.

The first normal startup records both mapping fields in the control-plane database. Review them in the OIDC settings panel after upgrade or restore. Changes take effect after a restart and a new sign-in. See [Service Settings](service-settings.md#oidc-administrator-mapping).

## Control Plane

Administrator accounts live in the deployment-pinned control plane. SQLite defaults to
`./data/control.db` or `/data/control.db` in the image. Local sign-in remains available
when a separately hosted business database is unavailable. The [PostgreSQL and S3
profile](../deployment/postgresql-s3.md) stores accounts in `structadoc_control.admin_users`.
An outage of the shared PostgreSQL database also affects sign-in.

Administrators are identified by a username, not an email address. The account is local to one deployment and never federated, so an email address would imply a mailbox the service neither verifies nor uses. A username is 3–64 characters of ASCII letters, digits, `.`, `_`, or `-`, starts and ends with a letter or digit, and is unique case-insensitively.

Deployments upgrading from the former business-database administrator table are migrated before the
business migration is allowed to remove that table. Every account, password hash, enabled state, and
security stamp is copied into the local control plane in one transaction. The old email remains a
login alias while the account receives a deterministic local username. The import is idempotent, and
an import failure stops startup rather than discarding the only administrator and reopening anonymous
first-run setup. Once any control-plane administrator exists, normal startup no longer depends on the
business database, preserving break-glass access when that database is unavailable.

## First-Run Setup

While no administrator exists, `GET /api/v1/setup` reports `setupRequired`, `GET /api/v1/session` repeats it so the web application can route without a second request, and every client route leads to `/setup`. `POST /api/v1/setup` creates the first administrator and signs it in. Once an administrator exists the endpoint returns `404` and the client route redirects away.

The endpoint is anonymous by necessity: first run has nothing to authenticate against. It requires antiforgery validation and is rate limited by the isolated `servicemantle.setup` policy (see below), so attempts against first-run setup can neither consume nor hide behind the administrator sign-in quota. The claim is atomic against concurrent callers through a fixed-primary-key row in `setup_claims`, not through a read-then-write check, so two simultaneous claims choosing different usernames cannot both succeed.

Anyone who can reach the service before the operator does can claim it. That window is not closed, it is made attributable: the claim records its source address, and `GET /api/v1/admin/setup-claim` reports it to administrators until one confirms it through `POST /api/v1/admin/setup-claim/acknowledge`. The report is administrator-only, because the claimant address is not other users' business. Deployments that cannot accept the window should provision through configuration instead, which closes setup before the service accepts requests.

## Configured Bootstrap Administrator

Unattended deployments and CI can provision without a browser:

```text
Authentication__BootstrapAdministratorUsername
Authentication__BootstrapAdministratorPassword
Authentication__BootstrapAdministratorDisplayName
```

Username and password must be configured together. Password length is 8–1024 characters. After migration, the Host creates the account only if its normalized username does not exist, which also closes first-run setup. Bootstrap settings never overwrite a stored password, enabled state, or security stamp. Remove the bootstrap password after first use.

## Authentication Configuration

The `Authentication` section is bound in two halves, and the split is what makes part of it settable:

- **Early-bound, deployment-only.** The Data Protection key ring location, persistence form, and root key, plus the bootstrap administrator credentials above. Stored settings are decrypted with the key ring these keys locate, so they are read from the raw configuration before the settings store opens — nothing stored can reach them, and architecture tests hold those keys out of the settings catalog.
- **Late-bound, settable.** `AdministratorSessionLifetime`, `LoginPermitLimit`, and `LoginRateLimitWindow`. Nothing here is needed before the store opens, so these bind from the settings-aware configuration — the one an administrator's stored values have already joined — and are settable under `/admin` (see [Service Settings](./service-settings.md)). A stored value that fails validation is dropped at startup with a recorded fault, and the shipped defaults apply, rather than stopping the service.

Both halves take effect at startup: the administrator session cookie and the two sign-in rate-limit policies are built once from the bound values, so a changed value reaches them at the next restart. An administrator who needs tighter login protection to apply immediately should still use a deployment-level pin or a reverse-proxy control; the stored values are tuning, not a live switch.

## Account Administration

Administrator Cookie endpoints under `/api/v1/admin/administrators` list accounts, add them, change passwords, enable and disable them, and delete them. All writes require antiforgery validation.

Every password change rotates the security stamp, which is what ends the sessions the old password opened. Changing your own password through `/me/password` requires the current one and re-issues the calling session, so the caller stays signed in while its other sessions do not. Resetting another administrator's password requires no current password, so it is refused against your own account; otherwise the current-password requirement would enforce nothing.

Two rules protect against locking a deployment out of itself:

- an administrator cannot disable or delete their own account, so a single mistaken request cannot remove the last way in;
- disabling or deleting an account is refused while it is the only active administrator.

Sequentially the first rule already covers the second: the only active administrator is always the caller. The second exists for the case the first cannot cover, two administrators removing each other at the same time, and is enforced by the condition travelling into the `UPDATE` or `DELETE` statement rather than being read first. Disabling takes effect on the account's next request, because cookie validation rejects an inactive account.

Deleting is irreversible and drops the account's history, while disabling keeps it
and can be undone. `CanonicalActor` now maps authenticated OIDC users, API clients,
and local administrators to the exact binary structured pair defined by
[ADR-0009](../adr/0009-canonical-persisted-actor-identity.md), classifying them by
`StructaDocClaimTypes.SubjectType` rather than administrator authorization. The
shared codec preserves accepted ASCII bytes including NUL, canonicalizes UUID-backed
subjects, and validates canonical, legacy, and optional-empty persistence states.

Document ingestion, access-grant writes, and Parse Run creation now store `created_by_issuer` and
`created_by_subject` through that shared codec, while migrated scalar values remain
opaque strict-UTF-8 bytes in `created_by_legacy`. Document owner and access-grant
principal fields use the same BLOB/bytea/varbinary mapping, including NUL, without
changing owner-or-grant authorization. Access-grant v1 responses decode principal
bytes and project canonical actors into the existing required string fields; legacy
actors return their exact decoded former value. Parse Run replay checks the canonical
pair first and then compares a migrated legacy actor payload byte-for-byte, while new
runs write only the canonical pair.
Deleting an account will not remove either actor representation, but it
will remove the ability to resolve who the actor was. Resolving a canonical
local-administrator subject requires its matching `admin_users` row in the control-plane
database, so the two databases must be restored as a matched set when that audit
resolution matters.

## Local Administrator Session Flow

1. `GET /api/v1/admin/antiforgery` and retain its Cookie plus `requestToken`.
2. `POST /api/v1/admin/session` with username/password JSON and `X-CSRF-TOKEN`.
3. After successful sign-in, fetch a new antiforgery token because the principal changed from anonymous to administrator.
4. Send that new token on subsequent Cookie-authenticated writes.
5. The browser signs out through `POST /api/v1/session/logout`. `DELETE /api/v1/admin/session` remains available for callers that only need to end the local session and also requires antiforgery validation.

Authentication failure returns `401` without revealing whether an account is absent, disabled, or has the wrong password. API endpoints do not redirect to an HTML login page.

Rate limiting comes from ServiceMantle's two isolated named policies, and only two endpoints are limited: `POST /api/v1/setup` by `servicemantle.setup` and `POST /api/v1/admin/session` by `servicemantle.management`. Everything else — every other administration endpoint included — carries no limiter. Each policy partitions its callers independently: setup by normalized remote address, sign-in by the caller's management identity when it has one and by normalized remote address otherwise. A StructaDoc principal carries no ServiceMantle management identity, so in practice sign-in is partitioned by address; the two buckets are fully isolated, so exhausting one never consumes the other's quota.

Three behaviors are intentional tightenings over the previous local fixed-window limiter:

- The window is sliding, not fixed: a caller cannot double its rate by aligning requests to a window boundary.
- A rejected request is answered with the safe `application/problem+json` body — `type` `urn:servicemantle:error:rate_limit.exceeded`, `title` `Too many requests.`, `status` `429`, `errorCode` `rate_limit.exceeded`, and the `correlationId` that matches the `x-correlation-id` response header — instead of an empty 429. The body and the middleware's log line name no client address, partition key, operator identity, or credential. `Retry-After` appears only when the failed lease carries the metadata; a sliding-window lease never does.
- Both policies read the same keys, `Authentication:LoginPermitLimit` (default 10) and `Authentication:LoginRateLimitWindow` (default 1 minute), so those keys must satisfy the narrower of the two policies: a permit limit of 1–60 and a window of 10 seconds to 10 minutes. The keys are settable under `/admin` within exactly that range — the write refuses a value outside it, so a browser cannot store one the next start would reject — while a deployment pin outside the range stops the host at startup with a stable error naming the field, instead of running with a limit one policy silently could not use. Both keys apply at the next restart; see [Authentication Configuration](#authentication-configuration) for the immediate-effect caveat.

Multi-instance limits remain per instance: the counters live in the process, so the aggregate budget of N instances is N times the configured one. The limits are abuse friction, not a DDoS or WAF control.

Behind a proxy that address is the proxy's until `ReverseProxy:TrustedProxies` names it, at which point every visitor shares one bucket and ten wrong passwords from anyone lock out everyone. Cookies are issued with `CookieSecurePolicy.SameAsRequest`, which is the same statement about the same fact: a proxy that terminates TLS forwards plain HTTP, so `Secure` is set once the forwarded scheme is believed and not before. Neither is settable from a browser, because which peer may speak for the client is a property of the network the container sits in. See [Behind a Reverse Proxy](../deployment/single-container.md#behind-a-reverse-proxy).

## Security Response Headers

Every endpoint under `/api/v1/setup` and `/api/v1/admin` is marked with `RequireServiceMantleSecurityResponseHeaders`, and the Host's pipeline turns that mark into a six-header baseline on everything those endpoints answer — success responses, validation failures such as the antiforgery `400`, `401`/`403` from authorization, the `429` from the rate limiter, and unhandled exceptions:

- `Cache-Control: no-store`
- `Pragma: no-cache`
- `X-Content-Type-Options: nosniff`
- `X-Frame-Options: DENY`
- `Referrer-Policy: no-referrer`
- `Content-Security-Policy: default-src 'none'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'`

The sign-in cookie is issued on responses that also carry `no-store`, which tells intermediaries not to cache the credential exchange while the cookie itself reaches the browser unchanged. An unhandled exception on a marked endpoint is answered by the fixed `application/problem+json` 500 fallback (see [The Fixed 500 Fallback Body](./api-description.md#the-fixed-500-fallback-body)), and that fallback response carries the six headers too: the baseline rides an on-starting callback on the response itself, so it is applied whenever that response starts, including when the fallback is what starts it. Endpoints outside those groups — the consumer API, the OIDC session routes, the SPA, and static content — are unmarked and answer exactly as before; the rendered document views keep their own stricter sandbox CSP, which is not affected by this baseline. Responses that have already started when an exception occurs are left as sent. The baseline is not HSTS and not CORS; redirecting HTTP to HTTPS remains the terminating proxy's job.

## API-Client Credentials

Credentials contain a version, public client UUID, and 256-bit random secret. The database stores only SHA-256 of the secret. Creation and rotation responses use `Cache-Control: no-store` and are the only places that reveal a full credential.

Registered scopes are:

- `documents:read`
- `documents:write`
- `parses:read`
- `parses:write`
- `layout:detect`
- `image:recognize`

Scopes are independent. Provider configuration remains administrator-only.

`layout:detect` opens the non-archiving layout endpoint (`POST /api/v1/layout/detect`, [ADR-0013](../adr/0013-non-archiving-layout-detection.md)) and is the one scope that does not admit an interactive session: that endpoint is for machine callers, so its authorization policy requires an authenticated API client holding the scope and refuses a signed-in browser session outright, unlike the four document/parse scopes, which an interactive session reaches without holding any scope.

`image:recognize` opens the non-archiving image text-recognition endpoint (`POST /api/v1/image/recognize`, [ADR-0015](../adr/0015-non-archiving-image-text-recognition.md)) under the same API-client-only rule. It is independent of `layout:detect` in both directions: a layout client receives no recognized text and cannot reach the recognition route, and a recognition client cannot call layout detection.

A scope says which verbs a key may use. It says nothing about whose resources they may be used on, which is decided by ownership: a client is a workspace principal keyed by `(structadoc:api-client, <client id>)`, it owns what it uploads, and it reaches nothing else unless a grant names it. See [Resource Boundary](#resource-boundary).

Administrator Cookie endpoints under `/api/v1/admin/api-clients` list, create, update scopes, rotate keys, and irrevocably revoke clients. All writes require antiforgery validation. Names are trimmed, scopes are de-duplicated in a stable order, unknown scopes return `400`, and concurrent or terminal-state conflicts return `409`.

## Resource Boundary

Following [ADR-0008](../adr/0008-api-client-resource-isolation.md), an API client is bounded by the same owner-or-grant rule as an OIDC user rather than reaching the whole deployment.

| Subject | Reaches |
|---|---|
| Local administrator | every resource |
| OIDC user | what `(issuer, subject)` owns or was granted |
| API client | what `(structadoc:api-client, <client id>)` owns or was granted |

The published API description states this per endpoint: which scope each one needs, which permission on the Document it needs beyond that scope, and which endpoints are reachable only from a browser. See [API Description](./api-description.md).

### Document Permissions

A grant carries a set of permissions on one Document. An owner holds all of them. They are the vocabulary `POST /api/v1/documents/{id}/access-grants` accepts, and the API description names the one each operation requires.

| Permission | Admits |
|---|---|
| `read` | the Document, its original file, its Parse Runs, and everything a run produced — Pages, Blocks, Assets, Artifacts, the canonical Markdown, and the HTML preview |
| `parse` | starting a Parse Run on the Document, and cancelling one |
| `export` | the packaged export routes under `parse-runs/{parseRunId}/exports/` |
| `delete` | deleting the Document, or one of its Parse Runs |
| `share` | listing, granting, and revoking access grants on the Document |

`export` is not a confidentiality boundary: it separates the packaged deliverable from the result surface, and a grantee holding `read` without it can still obtain every byte an export would produce. See [What `export` Gates](./result-api-and-resource-lifecycle.md#what-export-gates) before relying on it to withhold content.

There is no `write`. A Document's content is the file that was uploaded and no operation modifies one in place, so a permission over that never had anything to admit or withhold. It was accepted here until it was withdrawn, and grants written in that time still carry its bit; they report the rest of what they carry and remain valid. An unknown name returns `400`, so a caller still sending `write` is told rather than quietly given a grant that means less than it reads.

`structadoc:api-client` is a reserved issuer and cannot collide with a real one: a valid OIDC issuer is an absolute `http`/`https` URI, which this is not. Documents uploaded by an API client record it as their owner, and an owner holds every document permission.

A grant may name an API client, so `POST /api/v1/documents/{id}/access-grants` accepts `structadoc:api-client` as the issuer with a client ID as the subject. That is how a Document uploaded through the browser is handed to an integration, and it is revocable and listed like every other grant. There is no principal-level grant meaning "everything this owner has"; sharing is per Document.

A resource outside the caller's boundary answers `404`, not `403`, so holding a key does not confirm which resource IDs exist.

The implemented ownership upgrade attributed existing Documents rather than
orphaning them. At that point the scalar `created_by` audit value recorded which
client uploaded each Document, and the `AttributeApiClientDocumentOwnership`
migration recovered ownership from it in all four supported databases. The #49
migration now preserves that scalar as legacy UTF-8 bytes and changes the already-
recovered owner pair only from text to the canonical binary mapping. Documents
uploaded by an administrator stay
unowned and remain administrator-only, which is what they already were.

## Data Protection

The key ring protects Cookies, antiforgery tokens, Provider credentials, and submission checkpoints. It must be persistent, permission-restricted, and backed up with the database. Losing it invalidates sessions and can make encrypted Provider state unrecoverable. The ring has two forms, selected by `Authentication:DataProtectionKeyPersistence`:

- **File** (default, the single-container form): `Authentication:DataProtectionKeysPath` defaults to `./data/keys`, the keys are plain XML on the container's own volume, and nothing else moves. This form's behavior is unchanged.
- **Database**: keys and revocation records persist in the business database's `service_data_protection_keys` table, each row wrapped in ServiceMantle's authenticated `sm:v1:` envelope under `Authentication:DataProtectionRootKey`. Every instance pointing at that database with the same root key decrypts what any instance encrypted, which is what makes cookies and Provider credentials valid across instances.

The database form has two hard prerequisites, both fail-closed at startup:

- The business database must be pinned by the deployment. The key ring has to exist before stored settings are decrypted, and a connection string that itself needs decrypting cannot be what locates the key ring: a host started with the database form and a browser-stored `Database` section refuses to start with a stable error, rather than surfacing the cycle later as a decryption failure nobody can place. See [Database Support](./database-support.md#multi-instance-deployments-and-the-control-plane).
- `Authentication:DataProtectionRootKey` must be present, injected through an environment variable or the deployment's secret mechanism on every container, identically. It is deliberately not a stored setting — an administrator reaching the service through a browser cannot be the custodian of the key that protects the store the browser writes to — and it never appears in logs or diagnostics. An instance started with a different or wrong root key fails closed when it reads the stored envelopes, without either key in the error.

Key lifecycle — creation, activation, and revocation — stays with ASP.NET Core Data Protection in both forms; only the storage location changes. API keys are not affected by the key ring in either form.

Provider bearer tokens remain separate from every user credential. Adapters decrypt a token only from the immutable configuration version used by a leased Parse Run and attach it only to the configured Provider API origin. Signed upload and result-CDN requests never receive that token.

## Remaining Work

- configurable failed-login lockout and persistent authentication audit;
- rate limiting on the password-change endpoint, which currently shares nothing with the sign-in limiter;
- redirecting HTTP to HTTPS and emitting HSTS, which is left to the proxy that terminates TLS.
