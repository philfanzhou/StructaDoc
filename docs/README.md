# StructaDoc Documentation

This directory contains StructaDoc's architecture decisions, cross-component specifications, implementation notes, and deployment guidance. Documentation must distinguish target contracts from current implementation and verification facts.

## Authoritative Sources

| Subject | Authoritative source |
|---|---|
| Product position, capability summary, and entry points | [`README.md`](../README.md) |
| Repository collaboration and change rules | [`AGENTS.md`](../AGENTS.md) |
| Difficult-to-reverse architecture decisions | [`adr/`](./adr/) |
| Cross-component public contracts | [`specifications/`](./specifications/) |

## Architecture Decisions

| ADR | Status | Decision |
|---|---|---|
| [ADR-0001](./adr/0001-product-boundary.md) | Accepted | Limit the product to document ingestion and structured parsing |
| [ADR-0002](./adr/0002-parser-provider-abstraction.md) | Accepted | Adapt online and local parsers through Provider interfaces |
| [ADR-0003](./adr/0003-technology-and-single-image-deployment.md) | Accepted | Use .NET 10 and one application image containing the web UI, Workers, and LibreOffice |
| [ADR-0004](./adr/0004-relational-database-portability.md) | Accepted | Support SQLite, PostgreSQL, MySQL, and MariaDB with consistent job semantics |
| [ADR-0005](./adr/0005-authentication-and-api-clients.md) | Accepted | Separate administrator Cookie sessions, API-client keys, scopes, and antiforgery protection |
| [ADR-0006](./adr/0006-user-workspace-and-oidc.md) | Accepted | Provide a user workspace, generic OIDC, and resource-level authorization |
| [ADR-0007](./adr/0007-resource-lifecycle-and-cleanup.md) | Accepted | Use ownership, explicit sharing, and durable resource cleanup |
| [ADR-0008](./adr/0008-api-client-resource-isolation.md) | Accepted | Bound API clients by ownership and grants rather than trusting them across the workspace |
| [ADR-0009](./adr/0009-canonical-persisted-actor-identity.md) | Accepted | Persist actor identities as structured pairs; supersede parts of ADR-0004 and ADR-0008 |
| [ADR-0010](./adr/0010-setup-and-management-model.md) | Accepted | Keep StructaDoc's first-run claim and administration surface; do not adopt the ServiceMantle installation and management model |
| [ADR-0011](./adr/0011-settings-and-secret-foundation.md) | Accepted | Keep the control-plane settings and file key ring; adopt database-persisted Data Protection keys as future multi-instance work |
| [ADR-0012](./adr/0012-deterministic-document-outline.md) | Withdrawn | Proposed a deterministic Parse Run outline from declared document structure; withdrawn before acceptance because no caller needs it |
| [ADR-0013](./adr/0013-non-archiving-layout-detection.md) | Accepted (points 2 and 4 superseded in part by ADR-0014) | Adopt a non-archiving image layout-detection mode as an explicit exception to the retained-document lifecycle |
| [ADR-0014](./adr/0014-cloud-layout-backend.md) | Accepted | Serve the non-archiving layout mode through the configured MinerU Cloud Provider when explicitly selected |
| [ADR-0015](./adr/0015-non-archiving-image-text-recognition.md) | Accepted | Add a separate, explicitly enabled, non-archiving image text-recognition mode served by the configured MinerU Cloud Provider |
| [ADR-0016](./adr/0016-postgresql-control-plane.md) | Accepted | Allow an externally configured PostgreSQL control plane for a single instance |
| [ADR-0018](./adr/0018-read-only-orientation.md) | Accepted | Return normalized image bytes to the owner |
| [ADR-0017](./adr/0017-non-archiving-image-orientation.md) | Accepted | Process caller-owned images without archiving them |

## Specifications

| Specification | Purpose |
|---|---|
| [Canonical Document Model](./specifications/canonical-document-model.md) | Provider-neutral structured document semantics exposed by StructaDoc |
| [Parse Job Lifecycle](./specifications/parse-job-lifecycle.md) | Persistent Parse Run states, claims, leases, retries, cancellation, and recovery |

## Implementation Notes

| Document | Subject |
|---|---|
| [API Description](./development/api-description.md) | The OpenAPI document, what it says about authentication and scopes, and the page that browses it |
| [Administration Audit](./development/administration-audit.md) | Record points, control-plane storage, sensitive-content boundary, and retention for management audit |
| [Authentication](./development/authentication.md) | Local administration, generic OIDC, API keys, bootstrap, and antiforgery |
| [Canonical Result Persistence](./development/canonical-result-persistence.md) | Bundle validation, printed page labels, storage verification, and idempotent success transactions |
| [Continuous Integration](./development/continuous-integration.md) | Build, database contracts, production container, and browser validation |
| [Database Support](./development/database-support.md) | Providers, migrations, configuration, and verification matrix |
| [Document Reading](./development/document-reading.md) | Listing, detail, download, caching, and Range semantics |
| [Image orientation](./development/image-orientation.md) | Local CPU inference, caller-signed S3 requests, limits and output |
| [File Storage](./development/file-storage.md) | Local/S3 persistence, upload validation, and conflict-safe writes |
| [MinerU HTTP Providers](./development/mineru-http-providers.md) | Cloud signed upload, Local multipart, polling, result streaming, the layout runtime protocol, the cloud layout backend, and SSRF boundaries |
| [Observability](./development/observability.md) | Service identity, the sanitizing Serilog console pipeline, and their guarantees |
| [Office Conversion](./development/office-conversion.md) | Constrained LibreOffice execution, snapshots, and recovery |
| [Provider Config and Parse Runs](./development/provider-config-and-parse-runs.md) | Immutable Provider configuration, browser administration, and Parse Run creation |
| [Provider Execution](./development/provider-execution.md) | Provider capabilities, execution snapshots, heartbeats, resumable orchestration, the layout detection contract and its backends, and the public layout endpoint |
| [Provider Result Intake](./development/provider-result-intake.md) | Idempotent ZIP storage and bounded archive validation |
| [Provider Result Normalization](./development/provider-result-normalization.md) | MinerU entry discovery, deterministic identity, and canonical mapping |
| [Result API and Resource Lifecycle](./development/result-api-and-resource-lifecycle.md) | Stable DTOs, downloads, exports, and durable deletion |
| [S3 and Large PDFs](./development/s3-and-large-pdf.md) | S3-compatible storage and resumable PDF segmentation |
| [Service Settings](./development/service-settings.md) | Browser-managed configuration including storage, the business database, sign-in tuning, the Worker, Provider result, conversion, and layout-runtime tuning; precedence against the deployment, encrypted secrets, connection tests, restart, and recovery from a value that will not start |
| [User Workspace and OIDC](./development/user-workspace-oidc.md) | User-facing workspace, generic external identity, ownership, and sharing |

## Deployment

| Document | Subject |
|---|---|
| [Single Container](./deployment/single-container.md) | Building and running the Host, Vue UI, LibreOffice, fonts, and SQLite volume in one image |
| [PostgreSQL and S3](./deployment/postgresql-s3.md) | Single instance with no persistent application volume, migration boundaries and restore checks |
| [Offline recovery](./deployment/offline-recovery.md) | Recover an isolated PostgreSQL and S3 restore after losing deployment keys |
| [Layout Runtime](./deployment/layout-runtime.md) | The optional layout inference worker: model download with pinned checksums, configuration, the `LayoutRuntime` pointing procedure, sizing, and the real-image smoke; the cloud layout backend that replaces the need for it when selected |

## Documentation Rules

- The README introduces and links; it does not duplicate field-level contracts.
- ADRs record what was chosen, why it was chosen, the governing constraints, and
  consequences. Migration implementation belongs in implementation issues; ADRs do
  not include provider-specific SQL, numbered migration steps, or test checklists.
- Specifications define behavior shared across components.
- Implementation notes describe current code and verification facts.
- Planning, implementation, and verification status must remain explicit.
- Database differences must not change the domain model, public API, or job lifecycle.
- 项目文档、协作规则和代码注释使用中文，详见[协作规范](../AGENTS.md)。日志和异常消息沿用现有运行时约定。

## 文档影响与验证

- **判断影响。** 对照需求、实际改动和测试，沿[跨组件规格](specifications/)追查调用方，区分批准的契约、实现说明与部署要求。行为、契约、数据结构、配置或验证方式变化时，在同一变更中更新对应权威文档和相关示例，其他位置仅引用。纯重构或补测试通常只需检查引用。
- **检查导航。** 按用户操作或调用步骤查找入口。仅当导航遗漏或误导时更新相关索引或已有功能地图。跨仓未同步时指出受影响的仓库和入口。
- **独立复核。** 按文档操作，用对应版本的测试或实际运行结果核实结论。涉及异步处理时，核对最终任务状态及调用方能否读取相应产物。
- **修复与复验。** 文档过期就修正。实现偏离已批准的约定时保留约定，在任务范围内修复缺陷，超出范围则报告。修复后复查引用并重跑相关验证，交付时简述判断依据、结果和未验证范围。
