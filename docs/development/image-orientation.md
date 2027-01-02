# Image orientation

Use `POST /api/v2/image/orient` with JSON, a dedicated `Authorization: ApiKey <credential>`
with `image:orient` and a private network or TLS. The endpoint is off by default.
It processes one caller-owned image locally without creating a Document or Parse Run.
Browser sessions, layout and recognition scopes do not grant access.

## Deployment

Set `Orientation__S3Origin` to the exact trusted S3 origin, for example
`https://objects.example.org`. Use a dedicated S3 listener with private buckets,
no redirects and no anonymous writes. The caller
must be able to sign for this origin. Do not put credentials, bucket paths, query
parameters or fragments in this setting. Restrict network access to the listener.
Only allow HTTP on an isolated trusted network. Keep signed URLs out of logs,
traces, reverse proxy body capture and error reporting.

The process reads these optional settings at startup. The default is one shared
CPU session, one thread per inference, and the following per-process limits.

| Variable | Default | Effect |
|---|---:|---|
| Orientation__MaxConcurrent | 2 | Total active requests, including reads and responses (1–8) |
| Orientation__MaxRotations | 1 | Subset allowed to normalize or rotate simultaneously (1–MaxConcurrent) |
| Orientation__QueueLimit | 20 | Waiting requests before 429 (0–100), admitted before downloading |
| Orientation__TimeoutSeconds | 30 | Deadline including queue and transfer (1–120) |

The packaged PP-LCNet model and notices are under `Orientation/Assets`. The model is
checked by SHA-256 before its first use. Linux containers include jpegtran and libheif with AV1 and HEVC decoders.
A host without jpegtran uses the high-quality fallback. No GPU or external model
endpoint is needed. Account for other work in this container before raising limits.

## Request

This replaces the v1 orientation operation. Upgrade callers before enabling them.
The only storage capability is a caller-signed path-style SigV4 GET valid for up
to 900 seconds. Use 120 seconds and sign the host. No destination is accepted.

```json
{"mode":"auto","sourceUrl":"<presigned GET>","sourceSha256":"<current stored bytes, 64 hex digits>"}
```

Use `detect` to return advice only. Use `auto` to normalize and correct when
indicated. Supply clockwise `degrees` (90, 180 or 270) only for `rotate`, which
skips inference and also normalizes. Dimensions refer to the input after EXIF.

The Linux image accepts single still JPEG, PNG (including 16 bit), WebP, BMP,
HEIC/HEIF and AVIF inputs up to 30 MiB, 16384 pixels per side and 52 million
pixels. Output is JPEG or 8-bit PNG, up to 15 MiB, 8192 pixels per side and 16
million pixels. Preserve PNG and transparency. Prefer perfect JPEG transforms,
then 4:4:4 Q92, Q88 and Q85. Fit proportionally without enlargement or cropping.
If necessary try four further 80% reductions while the long side remains at
least 1024 pixels. Reject if still too large. Preserve the original bytes and
EXIF when no change is needed.

## Response and recovery

HTTP 200 without changed bytes returns JSON. Changed bytes come as image/jpeg
or image/png with `Orientation-Result` containing standard base64 of the same
UTF-8 JSON schema. The body is raw binary. Check the media type, exact length
and SHA-256 against output before committing. Never infer a rotation from the
presence of output. Normalization alone can produce a new file.

Metadata includes decision (upright, uncertain, rotate for advice or rotated),
degrees (0, null or clockwise correction), confidence, votes, width, height,
standardized and nullable output (mediaType, width, height, bytes, sha256,
encoding). Explicit rotations omit model evidence. The classifier requires six
of eight votes, mean score 0.60 and a 0.30 lead. Weak evidence is a valid result.

Expect 400 for request errors, 401/403 for authorization, 409 for a source
digest mismatch, 413/415 for limits or invalid data, 429 with Retry-After
for saturation, 503 for disabled processing, 502 for read failure, 504 for
deadline expiry and 500 for processing errors. Discard partial responses.
Retry against the same input revision with a fresh signature. Publish at most
once under the owner's attempt and revision guard.

### Legacy JPEG trailers

The source SHA-256 covers every uploaded byte. After the first structural JPEG
end marker, the only supported trailer is an eight-byte tag (C28BFC0500000000
or B84AF73F00000000 in wire order) and the 16-byte MD5 format checksum of
the preceding JPEG. Require a full decode within the existing pixel limits.
A camera photo can also have one auxiliary JPEG. Recognize MiCamera document
rawLength, MPF gain maps with a matching Item length and gain metadata, or
MPF with ISO 21496 markers on both frames and auxiliary HDR map metadata.
Check both marker streams and require the auxiliary frame to end at the file
boundary. The primary canvas is authoritative. Preserve the container on
no change. Pixel transformations need not retain auxiliary data.

Reject other suffixes, unmarked concatenations and incomplete streams. Detect
remains read-only. Auto returns sanitized bytes even for an unchanged direction.
When possible, jpeg-original preserves the JPEG stream without recompression.
