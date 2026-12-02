# Photo Gallery

A single-owner photography archive, published as a public gallery. The owner uploads; everyone else looks. No reader accounts, no comments, no commerce.

## Stack

| | |
|---|---|
| API | ASP.NET Core 10, MVC controllers, Clean Architecture (Domain / Application / Infrastructure / Api) |
| Worker | ASP.NET Core 10 host consuming a Postgres-backed queue (Wolverine), rendering the derivative ladder and creating multilingual image embeddings |
| Notifier | ASP.NET Core 10 host consuming the status queue and holding the admin's SSE connections; one replica, no state |
| Data | PostgreSQL 18 + pgvector 0.8.7 via EF Core; originals and derivatives in S3-compatible storage |
| Images | Magick.NET ladder: 320/640/1280/2048 in AVIF, WebP and JPEG |
| Web | React 19, React Router 8 with SSR, TanStack Query, Tailwind 4 + shadcn, Embla, Motion |
| Deploy | Docker Compose locally; one Helm chart on Kubernetes (app + Postgres, SeaweedFS, buckets/IAM and TLS) behind Traefik. Operators are installed first |

## Run it locally

Real local development uses the paid Gemini provider by default. Copy the
example, put a Gemini Developer API key in `.env`, and start on a fresh database:

```bash
cp .env.example .env
# Edit .env and set GEMINI_API_KEY. Do not commit the real key.
docker compose down -v
docker compose up --build
```

> **Destructive fresh-schema requirement.** `down -v` permanently deletes this
> Compose project's database and object-storage volumes. The old EF migration
> chain has been replaced by one fresh PostgreSQL 18/pgvector schema: existing
> databases are not upgrade targets, and there is no upgrade, backfill or
> re-embedding path. Recreate disposable local data before every move from the
> pre-embedding migration chain; production requires the coordinated CNPG
> Cluster/PVC recreation in `docs/deploy/runbook.md`.

The API, worker and migrate host all receive the provider configuration. Search
sends only query text; upload processing sends exactly one small,
metadata-stripped JPEG Derivative to Gemini, never the Original. Check current
paid pricing, quotas/rate limits and data-use/retention terms before use. CI and
browser tests explicitly select the deterministic provider instead of making
charged or network-dependent inference calls; Production rejects that fake.

On a fresh database the `migrate` one-shot also seeds ten photographs from
Lorem Picsum (`Seed__Enabled`), so the site has something to show immediately.

Site on <http://localhost:3000>, admin on `/admin` (`admin` / `dev-password`), API on <http://localhost:8080>, admin stream on <http://localhost:8081>, images on <http://localhost:8333>, filer UI on <http://localhost:8888>.

### Storage in containers, code on your machine

Faster feedback than rebuilding images:

```bash
docker compose -f compose.storage.yaml down -v  # destructive: fresh local volumes
docker compose -f compose.storage.yaml up -d   # PostgreSQL/pgvector, SeaweedFS, buckets, S3 identity
export GEMINI_API_KEY='your-paid-development-key'
export Embeddings__ApiKey="$GEMINI_API_KEY"  # native .NET configuration binding
dotnet run --project backend/src/gallery/Gallery.Api -- migrate
dotnet run --project backend/src/gallery/Gallery.Api      # http://localhost:8080
dotnet run --project backend/src/worker/Gallery.Worker   # renders and embeds uploads; optional
dotnet run --project backend/src/notifier/Gallery.Notifier # admin live status, http://localhost:8081
cd frontend && npm run dev                        # http://localhost:3000
```

Storage itself needs no environment variables. The API and worker launch profiles
already point at those local ports with development credentials, but real text
and image inference still requires the key. `GEMINI_API_KEY` is Compose's input;
native hosts bind `Embeddings__ApiKey`, hence the explicit export above. The web app falls back to
the same local addresses and reads an optional `frontend/.env` (see
`frontend/.env.example`).

`dotnet run -- migrate` seeds ten photographs from Lorem Picsum on a fresh
database, because the development launch profile sets `Seed__Enabled=true`.
Production leave it unset, so a migrate can never invent content. Seed state is
idempotent: if the `sample` collection exists, the seeder does nothing.

## Layout

```
backend/     gallery API, worker, notifier, tests, Dockerfile
frontend/    SSR app, Dockerfile
contracts/   generated openapi.json — committed, drift-checked in CI
deploy/      one Helm chart: app + Postgres/SeaweedFS/TLS (operators are preinstalled)
docs/        ADRs, deployment runbook, agent conventions
.scratch/    the spec and tickets this was built from
```

## Tests

```bash
EMBEDDINGS_PROVIDER=Deterministic dotnet test backend/Gallery.slnx # Docker: real pgvector/Postgres and SeaweedFS
cd frontend && npm test                                            # unit tests
```

Playwright needs the Compose stack, explicitly using the deterministic fake
with no live inference. The first test needs an empty archive, so start from a
fresh unseeded database. **The reset deletes the disposable local database and
object-storage volumes; do not run it against data you want to keep.**

```bash
docker compose down -v
SEED_ENABLED=false EMBEDDINGS_PROVIDER=Deterministic DOTNET_ENVIRONMENT=Development docker compose up -d --build
cd frontend && npm run test:e2e
```

## Read this before changing the design

- `GLOSSARY.md` — the vocabulary. A photo belongs to exactly one **Collection**; "gallery" means the site.
- `docs/adr/` — four decisions that look surprising without context, including why the site publishes full EXIF and why MinIO is not used.
- `.scratch/gallery-v1/spec.md` — the contract, endpoints and storage layout.
- `docs/deploy/runbook.md` — operator installation, in order, with commands.
