# Image orientation

Use `POST /api/v1/image/orient` with JSON, a dedicated `Authorization: ApiKey <credential>`
with `image:orient` and a private network or TLS. The endpoint is off by default.
It processes one caller-owned image locally without creating a Document or Parse Run.
Browser sessions, layout and recognition scopes do not grant access.

## Deployment

Set `Orientation__S3Origin` to the exact trusted S3 origin, for example
`https://objects.example.org`. Use a dedicated S3 listener with private buckets,
no redirects, no anonymous writes and enforcement of conditional PUT. The caller
must be able to sign for this origin. Do not put credentials, bucket paths, query
parameters or fragments in this setting. Restrict network access to the listener.
Only allow HTTP on an isolated trusted network. Keep signed URLs out of logs,
traces, reverse proxy body capture and error reporting.

The process reads these optional settings at startup. The default is one shared
CPU session, one thread per inference, and the following per-process limits.

| Variable | Default | Effect |
|---|---:|---|
| Orientation__MaxConcurrent | 2 | Total active requests, including reads and writes (1–8) |
| Orientation__MaxRotations | 1 | Subset allowed to transform and PUT simultaneously (1–MaxConcurrent) |
| Orientation__QueueLimit | 20 | Waiting requests before 429 (0–100), admitted before downloading |
| Orientation__TimeoutSeconds | 30 | Deadline including queue and transfer (1–120) |

The packaged PP-LCNet model and notices are under `Orientation/Assets`. The model is
checked by SHA-256 before its first use. Linux containers include jpegtran.
A host without jpegtran uses the high-quality fallback. No GPU or external model
endpoint is needed. Account for other work in this container before raising limits.

## Request

Supply caller-generated path-style SigV4 S3 GET and PUT URLs valid for at most
900 seconds. Sign the exact signed headers the operation will send (host alone
suffices). The service does not generate credentials. Use a new unique destination
key for each attempt and a tightly scoped write grant. The response never echoes
URLs. The caller retains its own destination reference.

```json
{
  "mode": "auto",
  "sourceUrl": "<presigned GET>",
  "sourceSha256": "<64 hex characters for the stored bytes>",
  "destinationUrl": "<presigned PUT for a new object>"
}
```

- `detect` takes no destination and performs no write.
- `auto` takes a destination and writes only when a correction is accepted.
- `rotate` requires a destination and `degrees` of 90, 180 or 270. This skips
  inference. Do not supply degrees for the other modes.

Use a single JPEG or PNG, at most 15 MiB, 8192 pixels per side and 16 million
pixels total. Use PNG with at most eight bits per channel. Output has the same
format and full page extent. JPEG first tries a perfect transform without trimming,
then quality 92 with 4:4:4 sampling. PNG stays lossless. File size may increase.
Outputs exceeding the byte limit are rejected. The service retains the ICC profile,
removes obsolete orientation and image metadata, and never modifies the source.

## Response and recovery

HTTP 200 returns input display `width` and `height`, clockwise `degrees` after
EXIF, `confidence` (mean model score), `votes` (out of eight), `decision` and
nullable `output`. Explicit rotation omits model evidence by returning null scores.
An accepted direction needs at least six votes, mean score 0.60 and a 0.30 lead.
Small or low-contrast pages and weak predictions return `uncertain` with null
degrees. A correct page returns `upright` with zero. A detection-only correction
returns `rotate`. Only `rotated` means a completed PUT. Its output contains
`mediaType`, `width`, `height`, `bytes`, `sha256` and `encoding` (jpeg-perfect,
jpeg-q92-444 or png).

Expect 400 for invalid parameters, 401/403 for authorization, 409 for stale
source bytes or an occupied destination, 413/415 for image limits or invalid
formats, 429 for saturation, 503 for disabled processing, 502 for storage
failure, 504 for deadline expiry and 500 for processing errors. A lost response
may follow a successful write. Reconcile the unique destination before retrying.
Callers own version checks, geometry updates, publishing and cleanup. Do not
blindly reapply a correction to already transformed bytes.
