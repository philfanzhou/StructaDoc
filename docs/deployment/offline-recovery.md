# Offline recovery when every deployment key is lost

Use this command for the [single-instance PostgreSQL and S3 profile](postgresql-s3.md).
It targets one isolated, writable PostgreSQL restore containing both schemas. It
requires no previous root or API credentials. It cannot recover unreadable database
backups, missing S3 objects, third-party accounts or forgotten user passwords.
A separate control database and the legacy SQLite deployment are outside this command.
Use ordinary restoration when the original root is available.

## Prepare a private recovery target

1. Retain an untouched backup. Restore the entire database including `public`,
   `structadoc_control` and both migration histories to an isolated instance. Restore
   the private bucket from the same recovery point. Preserve object references, prefix,
   sizes, checksums and SHA-256 metadata. Block production traffic and external calls.
   Do not start the Host, workers or a second recovery process.
2. Use a build matching the restored migrations. Verify database identity, the active
   local administrator and the intended grants against the backup inventory. Have
   the administrator's existing password available. The command neither resets
   passwords nor reopens setup. Deployment-provisioned administrators may legitimately
   have no interactive setup claim.
3. Inject `STRUCTADOC_RECOVERY_CONNECTION` for the isolated PostgreSQL database
   using fresh credentials. Use a role with access to both schemas on that copy only.
   Set `STRUCTADOC_RECOVERY_DIRECTORY` to a new empty, absolute, private directory on
   secure storage outside logs, web roots, source control and disposable container
   storage. Use mode 0700 on Unix or an owner-only ACL on Windows. Avoid symlinks
   anywhere in the path. Never print generated files to CI or terminal logs.

## Preview and apply

Run the published application assembly directly. The recovery branch runs before
Host startup and ignores the normal database configuration. It starts no HTTP
listener, calls no Provider and performs no migrations or object writes.

```sh
dotnet StructaDoc.Host.dll --recover-keys
dotnet StructaDoc.Host.dll --recover-keys --apply PLAN
```

The first command opens a read-only transaction and reports counts and a plan ID.
Check the target, expected counts and number of interrupted jobs. Substitute the
preview ID for `PLAN` only after reviewing those effects. The ID guards against stale
recovery inputs. It cannot verify the entire backup, authorize access or prove that
a target is isolated. Exit 0 means success, 2 indicates invalid arguments or missing
inputs, and 1 indicates refusal or failure.

Apply uses one serializable transaction across the two PostgreSQL contexts. It
changes administrator security stamps, removes this service's unreadable key ring,
rotates active client secrets in place, removes stored secret settings, turns off
stored OIDC and recognition switches, clears the stored layout runtime URL, and
records a system audit event. Existing account IDs, password hashes, disabled
accounts, setup records, client IDs and scopes, revocations, document ownership,
access grants, completed results, storage references and historical audit rows stay
in place. Review any grants, revocations or deletions after the backup separately.

A Provider whose current version contains an unreadable credential is disabled and
loses default selection. Its new current version retains the non-secret configuration.
Historical versions remain immutable. Interrupted Parse Runs that depend on a lost
Provider credential or protected submission checkpoint cannot continue safely. See
[Parse Run recovery](../specifications/parse-job-lifecycle.md#offline-key-loss).
An upstream job may still be running or have incurred a charge.

## Controlled restart

- Install the contents of `root-key` as the new `STRUCTADOC_ROOT_KEY`. Keep this
  external secret stable across ordinary restarts. The first use creates new
  protected keys in the business database.
- `clients.json` contains the new credential and existing scopes for each active
  client ID. Distribute each credential only to its authorized consumer after checking
  revocations. Remove temporary copies after acceptance.
- `reconciliation.json` lists disabled Provider IDs and interrupted Parse Run IDs.
  Reconcile external task IDs and billing before manually submitting new work.
  Supply replacement Provider credentials, verify endpoints, then explicitly restore
  enabled and default selection. Reconfigure OIDC with the same issuer and subjects,
  and supply a new client secret. Verify the restored role claim and administrator
  role under OIDC settings. Backups made before the first successful mapping import
  still need the original mapping at startup. Review deployment overrides,
  including layout and recognition settings.
- Remove recovery and bootstrap variables. Point both normal database connections
  and fresh S3 credentials at the restored copies. Set `STRUCTADOC_PAUSE_WORKERS=true`
  in Compose or `Recovery__PauseWorkers=true` directly. This pauses parse execution,
  maintenance and resource cleanup. HTTP writes and on-demand integrations remain
  possible, so maintain isolation.
- Verify that old cookies and keys fail. Sign in as the original administrator.
  Compare grants and ownership, test denied access, download originals and results
  using reissued credentials, check hashes and restart again. Review pending cleanup,
  deletions and unaffected jobs before clearing the pause flag and restarting.
  Check a synthetic parse before reopening traffic.

## Failure and rollback

Secret files are created exclusively before database commit. A filesystem and
PostgreSQL cannot commit atomically. For an uncertain result, quarantine all output,
revoke any distributed credentials, discard the isolated target and repeat from the
untouched backup with an empty output directory. Never mix files from separate runs.
