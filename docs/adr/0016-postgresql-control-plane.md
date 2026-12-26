# ADR-0016. Allow a deployment-pinned PostgreSQL control plane

- Status: Accepted
- Date: 2026-12-26
- Extends [ADR-0011](0011-settings-and-secret-foundation.md) and [ADR-0004](0004-relational-database-portability.md).

A container with a remote document database and object storage still requires its local
administrator accounts, setup claim, settings and management audit. Losing that volume
can leave an existing database behind a new setup flow.

Allow a single instance to store this state in PostgreSQL. The deployment chooses the
provider and connection before reading any stored setting. The dedicated
`structadoc_control` schema owns the control tables and an independent EF migration
history. It can share a PostgreSQL database with business tables while preserving
the startup order and preventing collisions with legacy administrator migrations.

Keep the default SQLite control plane for existing installations. A PostgreSQL failure
stops startup. A switch to a blank target requires an explicit data migration for an
existing installation. A shared database outage also prevents management access.
This choice does not introduce coordinated configuration refresh across replicas.

The [single-instance profile](../deployment/postgresql-s3.md) uses S3 and the existing
database key ring. Operators still supply the root through external configuration.
