# ADR-0018 Owner-published image normalization

Accepted 2027-01-01. This amends [ADR-0017](0017-non-archiving-image-orientation.md).

A timed-out write can succeed without returning the orientation decision to the owner.
Keep the scoped local classifier and read through a pinned signed GET. Retire the v1
orientation operation and all caller object writes. Return the bytes directly in v2.
The caller verifies the digest and publishes against its input revision and active attempt.
This increases network traffic for changed images but keeps all file lifecycle decisions
with the owner. Standardize oversized or unsupported storage encodings during the same
transformation to avoid another lossy round trip. Detection alone never produces bytes.
See the [HTTP contract](../development/image-orientation.md).
