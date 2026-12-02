# Gallery.Worker

Renders the derivative ladder and creates the hosted image embedding for uploads.
Three projects: this one is the host, `Gallery.Worker.Application` holds the
handler and the pipeline, and `Gallery.Worker.Infrastructure` is the S3 and
Magick.NET copy.

## Run

```bash
dotnet run --project src/worker/Gallery.Worker
```

Its launch profile carries the same local defaults as the API's: Postgres and
SeaweedFS on localhost and development credentials. Start the storage half first
with `docker compose -f compose.storage.yaml up -d` from the repository root.
Real processing uses Gemini by default and also requires the key. Compose maps
`GEMINI_API_KEY` to `Embeddings__ApiKey`; for this native `dotnet run`, export
`Embeddings__ApiKey="$GEMINI_API_KEY"` after setting your local key variable.

The worker needs a queue, both buckets, the embedding provider, and Postgres
only as the queue's backing store. It has no `DbContext`, no migrations, and no
admin or auth settings: every gallery row, including `PhotoEmbeddings`, belongs
to the API.

## Where the work actually is

| Concern | Location |
| --- | --- |
| Consume the queue, claim a message, retry | `Program.cs` and `Gallery.Worker.Infrastructure/Messaging` |
| Validate, hash, encode the ladder, extract EXIF | `Gallery.Worker.Application/Processing/UploadPipeline.cs` |
| Download the original, render the ladder, answer with a message | `Gallery.Worker.Application/Processing/ProcessUploadHandler.cs` |

The handler is marked `[WolverineHandler]` rather than relying on a naming
convention, and the integration tests invoke it directly without starting a
queue.

## Tuning

`Uploads__MaxParallelRenders` (default `2`) caps how many photographs this
process encodes at once. It is deliberately tied to the container's CPU and
memory limits: each slot holds a 2048px encode and its pixel cache. Raise all
three together, not the cap alone.

Provider settings share the `Embeddings` section with the API and migrate host:
`Provider=Gemini`, `Model=gemini-embedding-2`,
`BaseEndpoint=https://generativelanguage.googleapis.com`, `Dimensions=1536`,
`TimeoutSeconds=20`, `MaxConcurrency=2`, and secret `ApiKey`. Environment variables
use `Embeddings__...`. `Deterministic` is only for automated Development/Test
runs and Production startup rejects it; it is never a production fallback.
Provider charges, current quotas and paid data-use/retention terms must be checked
before real processing. Provider availability is not part of Gallery readiness.

## What a message does

1. Ask the bucket for the object's length and refuse it over 50 MB without
   downloading it.
2. Download it, validate magic bytes, dimensions and pixel count, hash it, and
   render 320/640/1280/2048 in AVIF, WebP and JPEG. Invalid files are rejected
   before provider inference.
3. Send exactly one bounded JPEG Derivative to the embedding provider. The
   renderer strips metadata, and the Original is never sent. Publish
   `PhotoProcessed` with the derivative keys, metadata, model id and 1536-value
   vector. The API inserts the Photo and embedding and marks the Upload succeeded
   in one transaction.
4. Validation failures delete the original and publish `UploadRejected`. A missing
   object is reported the same way as `MissingBytes`; provider and infrastructure
   failures use the existing 1, 5 and 15 second retry cooldowns and then publish
   `ProcessingFailed` with the exception text, so the owner learns why instead of
   waiting.

Delivery is at-least-once, so a redelivered message re-renders and overwrites
content-addressed keys. It never creates a second Photo or embedding, because no
Photo is created here. After terminal processing failure, cleanup attempts to
remove the Original and every Derivative written by complete or partial attempts.
Repeated deletion is harmless. Object storage cannot participate in the API's
database transaction, so cleanup is best effort: failures are logged without
masking the processing error or allowing success, and an undeletable artifact can
remain as a diagnosable orphan.

## What it does not do

It does not write to the gallery database and does not decide when to give up.
The API's `UploadSweeper` re-publishes uploads that never get an answer, counts
the attempts on the row, and rejects them after `Upload.MaxAttempts`.
