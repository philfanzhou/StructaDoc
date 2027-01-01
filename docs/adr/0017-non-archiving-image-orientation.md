# ADR-0017: Local image orientation for caller-owned objects

- Status: Superseded by [ADR-0018](0018-read-only-orientation.md) for transport, normalization and limits
- Date: 2027-01-01

## Context

A caller may need a page made readable before analysis. Sending the full page to the caller
and back adds network traffic. The caller owns its versions, coordinates and retention.
The non-archiving layout and recognition endpoints do not authorize changes to caller data.

## Decision

Extend ADR-0001 with an opt-in, API-client-only `image:orient` capability. StructaDoc
may read one JPEG or PNG through a short-lived S3 GET capability and return a local
orientation estimate, apply a requested clockwise correction or combine both operations.
A caller authorizes a distinct output object by providing its own short-lived PUT
capability. The service sends a create-only request. It never uses its own document
storage credentials, accepts a caller-selected origin, follows redirects or deletes inputs.

Use the CPU ONNX runtime with a pinned, local four-class classifier. Apply EXIF once
before interpreting the correction. Abstain on weak evidence. Prefer a perfect JPEG
coefficient transform, otherwise encode at quality 92 without chroma subsampling.
Preserve PNG and the full page extent. Bound admission, decoded dimensions, encoded
bytes, concurrent transforms and elapsed time independently of parsing.

## Consequences

No Document, Parse Run, history, source backup or domain state is created. Callers
reconcile ambiguous writes, publish results, and retire superseded objects themselves.
No remote inference provider receives the image. Signed capabilities are secrets and must
not enter logs. CPU and native dependencies increase the image footprint. The service
requires a trusted private S3 route or TLS and storage that enforces conditional PUT.
See [the HTTP contract](../development/image-orientation.md).
