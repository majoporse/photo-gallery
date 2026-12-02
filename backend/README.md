# Backend

ASP.NET Core 10 MVC controllers, plus a worker that renders and embeds and a
notifier that only fans out status. Three hosts, shared contracts/policy, and a
shared hosted-embedding boundary.

```
src/gallery/Gallery.Domain            entities and invariants, no packages but Ulid
src/gallery/Gallery.Application       API use cases: admin, public gallery, upload requests,
                                      the object-store port
src/gallery/Gallery.Infrastructure    EF Core, migrations, queries, S3, Wolverine
src/gallery/Gallery.Api               controllers, auth, configuration, the only writer

src/worker/Gallery.Worker.Application       the handler, the pipeline, its own ports and policy use
src/worker/Gallery.Worker.Infrastructure    S3 and Magick.NET, its own copies
src/worker/Gallery.Worker                   the host: queue in, bytes out

src/notifier/Gallery.Notifier         the SSE endpoint and the status fan-out

src/contracts/Gallery.Contracts       the wire messages and queue names, nothing else
src/common/Gallery.Policy             the upload limits and the derivative ladder
```

The API owns every row. The worker reads the private bucket, renders the ladder,
sends one stripped JPEG Derivative to the configured embedding provider, and
answers with `PhotoProcessed` (including its vector) or `UploadRejected`; the
Original is never sent for inference. The API commits the Photo, embedding and
terminal Upload status in one transaction, then publishes an `UploadView` on the
status queue. The notifier consumes it and pushes it to the admin's open SSE
connections. See `docs/adr/0007`, `0008`, `0010` and `0011`.

The worker duplicates its object-store adapter and ports on purpose: it is meant
to be replaceable, including by a non-.NET implementation, so it shares messages
and policy with the gallery and no assemblies. `docs/adr/0009` records what still
stands in the way of that.

## Run

```bash
dotnet run --project src/gallery/Gallery.Api
```

The worker needs the same Postgres and bucket, no admin settings, and its own
launch profile supplies them:

```bash
dotnet run --project src/worker/Gallery.Worker
```

The notifier needs the signing key and the queue, not the admin password. Its
launch profile supplies both, on `http://localhost:8081`:

```bash
dotnet run --project src/notifier/Gallery.Notifier
```

`dotnet run` uses the `Gallery.Api` launch profile, which carries working
development defaults: the local connection string, the SeaweedFS endpoint and
dev credentials, a development admin (`admin` / `dev-password`), a signing key
and `http://localhost:3000` as the allowed origin. Start the storage half with
`docker compose -f compose.storage.yaml up -d` from the repository root. Real
local search and upload processing additionally require the key. Compose maps
`GEMINI_API_KEY` to `Embeddings__ApiKey`; when running natively, export
`Embeddings__ApiKey="$GEMINI_API_KEY"` (or set the bound key directly). The
default provider is Gemini in both development and production.

Without that profile — a container, or a production host — the process starts
and `/api/v1/health` answers, but `/api/v1/health/ready` returns 503 and names
the missing settings. That is deliberate: a pod with an incomplete
configuration never goes Ready.

## Configuration

Environment variables use `__` for nesting.

| Key | Meaning |
| --- | --- |
| `ConnectionStrings__Gallery` | Npgsql connection string |
| `Storage__Endpoint` | S3 endpoint, e.g. `http://seaweed-s3:8333` |
| `Storage__PublicBucket` / `Storage__PrivateBucket` | `photos` / `originals` |
| `Storage__AccessKey` / `Storage__SecretKey` | S3 credentials |
| `Admin__Username` | the single admin |
| `Admin__PasswordHash` | PBKDF2 hash, see below |
| `Auth__SigningKey` | HS256 key, 32+ bytes |
| `Cors__AllowedOrigin` | the SPA origin, e.g. `https://gallery.example.com` |
| `Uploads__MaxParallelRenders` | worker: simultaneous encodes, default `2` |
| `Embeddings__Provider` | API/worker/migrate registration: `Gemini` (default) or automated-test-only `Deterministic` |
| `Embeddings__Model` | API/worker/migrate: `gemini-embedding-2` |
| `Embeddings__BaseEndpoint` | API/worker/migrate: `https://generativelanguage.googleapis.com` |
| `Embeddings__Dimensions` | API/worker/migrate: `1536`, matching the `vector(1536)` schema |
| `Embeddings__TimeoutSeconds` / `Embeddings__MaxConcurrency` | provider call timeout `20` seconds / outbound concurrency `2` |
| `Embeddings__ApiKey` | secret paid Gemini Developer API key; Compose maps `GEMINI_API_KEY`, native hosts set this key directly, production uses chart/CI secret configuration |
| `Search__MaxQueryLength` | API: maximum trimmed query length, `200` characters |
| `Search__PermitLimit` / `Search__WindowSeconds` | API: anonymous per-IP fixed-window limit, `30` requests per `60` seconds |

`example.json` next to this README lists every key with its development default.
It is a reference only: nothing loads it, and the credentials in it are the same
committed `dev-password` hash as `.env.example`.

The migrate host constructs the same provider registration but does not make
inference calls. The API sends only trimmed search query text; the worker sends
one bounded JPEG Derivative with metadata stripped, never the Original. Text
results use only the configured model space, while Similar uses the source
Photo's stored model. Changing provider/model/dimensions is not a reindex:
there is no backfill or cross-model fallback, and dimension changes also require
a matching fresh schema. Search is an exact PostgreSQL cosine-distance scan with
no HNSW/IVFFlat index, intended for fewer than 20,000 Photos.

`Deterministic` is valid only in automated Development/Test environments;
Production startup rejects it. E2E selects it explicitly together with
`DOTNET_ENVIRONMENT=Development`. Secretless OpenAPI builds remain on the real
wiring without making a provider call, and readiness never checks the outbound
provider. Before using a paid key, verify current model availability,
pricing, quotas/rate limits and data-use/retention terms with Google.

Terminal processing failure rejects the Upload and attempts to delete the
Original and every Derivative, including partial attempts. Cleanup is idempotent
and best effort: its failure is logged without hiding the processing error or
committing a Photo/success, but an object-storage orphan is still possible.

## Admin password hash

```bash
dotnet run --no-launch-profile -v q --project src/gallery/Gallery.Api -- hash-password 'your password'
```

Paste the output into `Admin__PasswordHash`. Nothing ever stores or logs the plaintext.

Check a password against the hash you are about to deploy:

```bash
dotnet run --no-launch-profile -v q --project src/gallery/Gallery.Api -- verify-password 'your password' "$ADMIN_PASSWORD_HASH"
```

It exits 0 on a match and 1 on a mismatch, so it can guard a deploy script.
`--no-launch-profile -v q` keeps `dotnet run`'s own output off stdout, leaving
only the hash for command substitution.

## Migrations

`dotnet-ef` is pinned in `dotnet-tools.json`:

```bash
dotnet tool restore
dotnet ef migrations add <Name> -p src/gallery/Gallery.Infrastructure -s src/gallery/Gallery.Api -o Persistence/Migrations
```

The design-time factory reads `GALLERY_CONNECTION` and otherwise falls back to localhost, so generating a migration needs no running API.

> **Fresh databases only.** The previous migration sequence has been replaced by
> one complete schema including `CREATE EXTENSION IF NOT EXISTS vector` and
> `PhotoEmbeddings`. It is not an upgrade from an existing Gallery database and
> ships no data-preserving migration, backfill or re-embedding flow. For local
> storage, run the destructive `docker compose -f compose.storage.yaml down -v`
> and then `up -d` before `dotnet run -- migrate`; for full Compose use
> `docker compose down -v`. For CNPG, follow the coordinated Cluster-then-PVC
> recreation procedure in `docs/deploy/runbook.md`. Never run this migration
> against an existing database as though it were an in-place upgrade.

## Tests

```bash
EMBEDDINGS_PROVIDER=Deterministic dotnet test
```

Integration tests start real containers (pgvector 0.8.7 on PostgreSQL 18 and
SeaweedFS) via Testcontainers, so Docker must be running. S3 and vector ranking
use the real infrastructure; only hosted inference is replaced with the explicit
deterministic test provider. No test requires a Gemini key or live inference.

## Contract

`dotnet build` writes `contracts/openapi.json`. Commit it; CI fails when it drifts from the code. The frontend generates its client from that file, so a stale contract is a broken frontend.
