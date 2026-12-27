# PostgreSQL and S3 without a persistent application volume

Use [compose.postgresql-s3.yaml](../../compose.postgresql-s3.yaml) for **one instance**.
The application image must include [ADR-0016](../adr/0016-postgresql-control-plane.md).
An older image may ignore the control provider and write to disposable SQLite.

| State | Location |
| --- | --- |
| Documents, grants, API clients, Providers, Parse Runs, work queues, protected key ring | PostgreSQL business tables in the default schema |
| Administrators, first-run claim, settings, management audit | PostgreSQL schema `structadoc_control`, including its own migration history |
| Original files, result archives, segments, Assets, Artifacts | Private S3 bucket under the configured prefix and original storage references |
| Conversion, type detection, upload, export and normalization scratch files | Disposable `/tmp` and `/data` tmpfs mounts |

The profile pins both database connections to one target. The Host reads
`ControlPlane__Provider=PostgreSql` and `ControlPlane__PostgreSqlConnectionString`
before reading stored settings. These deployment settings never come from the
administrator UI. A separate PostgreSQL control database is possible by overriding
the latter and backing up both databases. Leaving the control provider unset retains
SQLite for compatibility. PostgreSQL connection failures stop startup.

## New installation

1. Provision an empty PostgreSQL database and a private bucket or dedicated prefix.
   The migration principal must be able to create the control schema and migrate both
   contexts. Keep PostgreSQL's default search path. Grant the service read, conditional
   write, metadata and delete access within its object namespace.
2. Supply the following values using protected deployment configuration. Keep the
   resolved Compose configuration, environment and inspection output private.

| Input | Meaning |
| --- | --- |
| `STRUCTADOC_IMAGE` | Reviewed image containing these migrations, pinned by digest |
| `STRUCTADOC_POSTGRES` | Npgsql connection string including Host and Database |
| `STRUCTADOC_S3_URL`, `STRUCTADOC_BUCKET` | Endpoint reachable from the container and private bucket |
| `STRUCTADOC_ACCESS_KEY`, `STRUCTADOC_SECRET_KEY` | S3 service credentials |
| `STRUCTADOC_ROOT_KEY` | Stable random external Data Protection root, supplied at each start |
| `STRUCTADOC_PREFIX`, `STRUCTADOC_REGION`, `STRUCTADOC_PORT` | Default to structadoc, us-east-1 and loopback port 8080 |
| `Authentication__BootstrapAdministratorUsername`, `Authentication__BootstrapAdministratorPassword` | Inject together for initial bootstrap, remove after verifying access |

3. Keep network access restricted during setup. Validate the configuration and start
   the service from the repository root.

```sh
docker compose -f compose.postgresql-s3.yaml config --quiet
docker compose -f compose.postgresql-s3.yaml up -d
```

4. Check `/health/ready`, sign in, verify the setup claim and audit, and upload and
   download a sample through a scoped client. Compare the bytes. Readiness checks
   the databases only. Recreate the container without bootstrap credentials and
   verify the same administrator, client, settings and file again. Size temporary
   mounts and available memory for concurrent uploads and conversion workloads.
   The image's non-root UID is 1654. Adjust tmpfs ownership if the image UID changes.

## Existing SQLite and local storage

**Do not switch a live instance to an empty target.** Provider selection and
`--migrate-business-database` create or upgrade schema only. There is no automatic
cross-engine data import. Rehearse on an isolated copy before scheduling a cutover.

1. Stop writers and cleanup. Capture consistent snapshots of both SQLite databases
   and the referenced storage tree. Keep a rollback copy. Inventory pending Provider
   checkpoints and encrypted values before changing the key ring.
2. Use the same application build to prepare a clean PostgreSQL target with the
   [one-shot command](single-container.md). Keep ordinary startup, bootstrap, jobs and
   external calls disabled. Transfer business and control records with their original
   identifiers, actor bytes, relationships, versions, audit entries and timestamps.
   Keep the target's EF migration histories. Verify foreign keys, unique indexes,
   sequence values, enabled states and row counts.
3. Copy every referenced object under the new prefix preserving the relative
   `storage_ref`, length and SHA-256 metadata. Verify by downloading and hashing
   each object. Check queued cleanup and in-flight segment references separately.
4. The file key ring and database key ring use different persistence formats.
   Re-enter protected settings and issue new Provider configuration versions with
   replacement credentials when changing rings. Drain protected submissions first.
   A new root cannot open existing encrypted material. Keep the original deployment
   isolated and intact until historical content, grants, admin sign-in, audit,
   uploads, downloads and a synthetic parse pass. On failure discard the isolated
   target and return to the untouched source before allowing new writes.

## Recovery

Back up all schemas of the PostgreSQL database and all referenced S3 objects at a
consistent point. A public-only dump loses administration. Preserve the external root
independently if existing encrypted Provider credentials and checkpoints must survive.
Do not store it in the image or the object archive. A new empty working directory
requires no copied local database, key directory or object tree.
If the root has been lost, use [offline key recovery](offline-recovery.md)
before starting the service. Set `STRUCTADOC_PAUSE_WORKERS=true` during verification.
