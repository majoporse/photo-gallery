# Operator runbook

Every command is copy-pasteable and idempotent (`helm upgrade --install`, `kubectl apply`). Run them in order. Written for Helm 4, Traefik as the Ingress controller, and a single cluster.

Four things that bite people, up front:

- **The embeddings release requires destructive database recreation.** The old EF migration chain is replaced by one fresh schema. There is no existing-database upgrade, backfill or re-embedding path. Follow section 8 before the first embedding deployment; a normal `helm upgrade` against an old database is unsupported.
- **A chart version is not the operator version.** CloudNativePG chart `0.29.1` installs operator `1.30.1`. Always read `appVersion` in the chart index before assuming.
- **`Chart.yaml` cannot declare an external CRD dependency.** `dependencies:` only pulls subcharts, and `crds/` is install-only and never upgraded. Operators are separate releases, installed before anything that creates their custom resources.
- **Some charts ship CRDs in `crds/`, some as templates.** cert-manager needs `--set crds.enabled=true`; the SeaweedFS operator templates its CRD so `helm upgrade` can actually update it.

Versions below were verified against the chart indexes on 2026-10-25.

## 0. Prerequisites

`kubectl` pointed at the target cluster, Helm 4.x, Traefik installed as the Ingress controller, and DNS for `example.com`, `api.example.com`, `img.example.com` pointing at the ingress address. Set these shell variables:

```bash
export DOMAIN=example.com
export NS=photo-gallery
export REGISTRY=registry.hatal.cc
export REGISTRY_USER=...
export REGISTRY_PASSWORD=...
export OPENROUTER_API_KEY=...  # OpenRouter API key; keep it out of shell history/logs
kubectl create namespace "$NS" --dry-run=client -o yaml | kubectl apply -f -
```

## 1. cert-manager

```bash
helm repo add jetstack https://charts.jetstack.io && helm repo update
helm upgrade --install cert-manager jetstack/cert-manager \
  --namespace cert-manager --create-namespace \
  --version v1.21.3 \
  --set crds.enabled=true
```

Wait for it before continuing — an Issuer applied too early is simply retried, but the failure is confusing:

```bash
kubectl -n cert-manager rollout status deploy/cert-manager-webhook --timeout=180s
```

## 2. cert-manager issuer

The chart uses an existing `ClusterIssuer` by default; it does not own it. Check
that `letsencrypt-prod` exists and has a Traefik HTTP-01 solver:

```bash
kubectl get clusterissuer letsencrypt-prod
kubectl get clusterissuer letsencrypt-prod -o jsonpath='{.spec.acme.solvers[*].http01.ingress.class}{"\n"}'
# expect: traefik
```

To let the chart create a dedicated issuer on a fresh cluster, add
`--set platform.certManager.issuer.create=true --set
platform.certManager.issuer.email=you@example.com` to the install below.

## 3. CloudNativePG

```bash
helm repo add cnpg https://cloudnative-pg.github.io/charts && helm repo update
helm upgrade --install cnpg cnpg/cloudnative-pg \
  --namespace cnpg-system --create-namespace \
  --version 0.29.1
kubectl -n cnpg-system rollout status deploy/cnpg-cloudnative-pg --timeout=180s
```

The chart creates the `Cluster` and its bootstrap Secret `pg-bootstrap`, then
composes the DSN from `pg-rw` and `secrets.postgres.password`. The password is a
required value, not generated. Storage uses the cluster's default StorageClass;
the volume claim template is immutable.

CNPG still generates `pg-app`, but nothing reads it; `gallery-secrets` is the
app's source of truth.

## 4. SeaweedFS operator

```bash
helm repo add seaweedfs-operator https://seaweedfs.github.io/seaweedfs-operator/
helm repo update
helm upgrade --install seaweedfs-operator seaweedfs-operator/seaweedfs-operator \
  --namespace seaweedfs-system --create-namespace \
  --version 0.1.44
kubectl -n seaweedfs-system rollout status deploy/seaweedfs-operator --timeout=180s
```

The chart creates the `Seaweed` CR, both `Bucket` CRs (`photos`, `originals`),
the `gallery-api` `S3Identity`, its `S3Policy`/`S3PolicyBinding`, the
`gallery-s3` credentials Secret and the image ingress. `photos` is
anonymous-read; `originals` is not. `adoptExisting: true` lets it take over
buckets created by the old `weed shell` flow.

The operator exposes the S3 gateway as `seaweed-s3` on **8333**. The image
ingress publishes only the two bucket prefixes, so the IAM API on the same port
is not reachable from outside.

Storage uses the cluster's default StorageClass; volume claim templates are
immutable.

## 5. Registry credentials and passwords

The chart creates `gallery-secrets`, `pg-bootstrap`, `photo-gallery-registry`
and (through the operator or from supplied keys) `gallery-s3`. You supply the
values:

- **Registry user/password**: `secrets.registry.username` and `.password`. The
  chart derives the registry host from `image.api.repository` and creates the
  pull secret. If the registry certificate is not publicly trusted, the nodes
  need it in containerd's trust store; the symptom is `x509: certificate signed
  by unknown authority` in pod events.
- **Postgres owner password**: `secrets.postgres.password`. Required; it
  bootstraps CNPG and composes the DSN. On an existing cluster, use the current
  password.
- **Admin hash**: the password itself never goes into values; hash it with the
  API helper.
- **OpenRouter API key**: `secrets.app.embeddings.apiKey`, required for the
  default real provider. It is injected only into the API, worker and migrate
  Job, never web or notifier. Real local development uses `OPENROUTER_API_KEY` too;
  automated Development/Test runs explicitly select `Deterministic` instead.

```bash
export POSTGRES_PASSWORD="$(openssl rand -base64 24)"
export ADMIN_PASSWORD_HASH="$(dotnet run --no-launch-profile -v q --project backend/src/gallery/Gallery.Api -- hash-password 'the-admin-password')"
```

or, without a checkout, from the API image:

```bash
export ADMIN_PASSWORD_HASH="$(docker run --rm "$REGISTRY/gallery/api:$GITHUB_SHA" hash-password 'the-admin-password')"
```

## 6. The app and the platform

Keep every host and secret in the gitignored `deploy/photo-gallery/values.yaml`.
The editable `values.example.yaml` is only a starting template; do not put real
credentials in it or in the checkout. With a complete private values file, do
not repeat credentials with `--set` or create `gallery-secrets` manually.

For the first installation, use `helm upgrade --install` with your normal
namespace options. Once the `gallery` release exists and its namespace is
selected, the entire update command is:

```bash
helm upgrade gallery deploy/photo-gallery
```

The application Secret is an earlier Helm hook (weight `-10`) than the migrate
Job (weight `-5`). This means `Embeddings__ApiKey` is written before the
pre-upgrade migration Job reads it. This also fixes the old failure mode where
a required Secret entry existed in `values.yaml`, but the migration Job started
before that entry reached the cluster.

```bash
kubectl -n "$NS" rollout status deploy/gallery-api --timeout=180s
kubectl -n "$NS" rollout status deploy/gallery-worker --timeout=180s
kubectl -n "$NS" rollout status deploy/gallery-notifier --timeout=180s
```

One release now owns the API, web, worker and notifier Deployments and Services,
the ConfigMap, the chart-owned Secrets (registry, app, Postgres bootstrap, and
storage when supplied) plus the operator's `gallery-s3` when storage keys are
empty, the CNPG `Cluster`, the `Seaweed`, both `Bucket`s, the
`S3Identity`/`S3Policy`/`S3PolicyBinding`/`S3Credentials`, and the three Traefik
Ingresses (site, `api.`, `img.`). It references the existing `letsencrypt-prod`
`ClusterIssuer`; operators and their CRDs are the only prior step.

Migrations run as a Helm hook Job (`<release>-api-migrate-<revision>`,
`post-install,pre-upgrade`) using the API image with the `migrate` argument. It
is a hook rather than an init container so two replicas cannot migrate
concurrently; `post-install` because the Job reads the release's ConfigMap and
the database it creates. The Job waits up to five minutes for `pg-rw` before
running. To inspect a failed run:

```bash
kubectl -n "$NS" get jobs
kubectl -n "$NS" logs job/gallery-api-migrate-1
```

### Hosted-provider operations

Production defaults to `Embeddings__Provider=OpenRouter`, model
`cohere/embed-5-fast`, base endpoint `https://openrouter.ai/api`, 1536 dimensions
and a 20-second timeout. Text queries use `input_type=search_query`; each image
Derivative uses `search_document`. Provider calls run in parallel; there is no
bespoke outbound semaphore or anonymous per-IP search limiter. Query text is
limited to 200 characters and result sets remain bounded.
At the 2026-12-02 review the routed endpoint charged $0.08 per 1M text tokens and
$0.40 per 1M image tokens. Recheck current model rates, availability, quotas and
data-use/retention terms before enabling traffic. These figures exclude possible
OpenRouter top-up/payment fees. Cohere documents 400 image inputs/minute on direct
production keys, not an OpenRouter throughput SLA. Authorization uses one output
vector and reports charges in token units, so measure a real small Derivative before
budgeting a full index; Similar needs no inference call and costs nothing.
OpenRouter generally charges no free-tier daily cap to paid variants, but upstream
provider 429s and capacity still apply.

Text inference sends only the visitor's query. Image inference sends exactly one
small JPEG Derivative with rendering metadata stripped; the Original and its EXIF
are never sent. No browser receives provider configuration. A provider outage can
make text search unavailable or reject an upload after the existing retry budget,
but `/api/v1/health/ready` never performs an outbound provider check.

Terminal processing failure rejects the Upload and tries to remove its Original
and every Derivative, including partial ladders. Deletion is idempotent and best
effort: an object-store failure is logged and cannot be made transactional with
PostgreSQL or OpenRouter, so a storage orphan is possible even though no Photo or
successful Upload is committed. Text and Similar rankings stay within compatible
model spaces. There is no reindex/backfill command or cross-model fallback;
changing model/provider/dimensions, or provider retirement, can require a fresh
index and schema rather than a configuration-only rollout.

## 7. Verify

```bash
kubectl -n "$NS" wait --for=condition=Ready cluster.postgresql.cnpg.io/pg --timeout=300s
kubectl -n "$NS" exec pg-1 -- psql -U postgres -d gallery -tAc "SELECT extversion FROM pg_extension WHERE extname='vector'"  # expect 0.8.7 or later
kubectl -n "$NS" get seaweed,bucket,s3identity,s3policy,s3policybinding,s3credentials
kubectl -n "$NS" get secret gallery-secrets pg-bootstrap gallery-s3 photo-gallery-registry
kubectl -n "$NS" rollout status deploy/gallery-api --timeout=180s
kubectl -n "$NS" rollout status deploy/gallery-worker --timeout=180s
kubectl -n "$NS" rollout status deploy/gallery-notifier --timeout=180s
kubectl -n "$NS" get pods,svc,ingress,certificate
curl -sf "https://api.$DOMAIN/api/v1/health" && echo ok
curl -sf "https://api.$DOMAIN/api/v1/health/ready" && echo ready
curl -s -o /dev/null -w '%{http_code}\n' "https://api.$DOMAIN/api/v1/admin/uploads/events"   # expect 401, not 404
curl -sI "https://$DOMAIN/" | head -1
curl -s "https://api.$DOMAIN/api/v1/home" | head -c 200; echo
```

The image host is part of the chart now. These are the access-control
assertions:

```bash
curl -sI "https://img.$DOMAIN/?Action=ListUsers"  | head -1   # 404 — IAM is not reachable
curl -sI "https://img.$DOMAIN/originals/"        | head -1    # 403 — no anonymous read
curl -sI "https://img.$DOMAIN/photos/"           | head -1    # 200/403 until the first upload
```

A `Certificate` stuck in `False` is almost always DNS not yet pointing at the
ingress, or the HTTP-01 path being swallowed by a catch-all rule.

## 8. Mandatory fresh-schema recreation before the embeddings release

**This is deliberate, irreversible deletion of the Gallery database. There is no
supported upgrade/backfill from the old migration chain.** Photos, Collections,
Uploads, vector data and their metadata in PostgreSQL are lost. Object-store
objects are not reindexed; unless removed separately they become unreferenced
artifacts, not preserved Gallery content. Schedule downtime and confirm the
namespace/resource names before running anything here.

For a disposable full Compose environment, the equivalent reset is simply
`docker compose down -v` followed by `docker compose up --build`; it deletes
both Compose database and object-storage volumes. For native development,
use `docker compose -f compose.storage.yaml down -v` and then `up -d`.

For an existing CNPG release, coordinate application/workload shutdown, Cluster
removal, PVC removal and recreation in this order. Do not delete only the pod or
StatefulSet (the old data survives), and do not delete PVCs before the Cluster
has finished terminating:

```bash
# 1. Stop every process that can migrate, write or consume Gallery work.
kubectl -n "$NS" scale deployment gallery-api gallery-worker gallery-notifier --replicas=0
kubectl -n "$NS" delete job -l app.kubernetes.io/component=migrate --ignore-not-found

# 2. Remove the old Cluster and wait for its finalizer/pods to finish.
kubectl -n "$NS" delete cluster.postgresql.cnpg.io/pg --ignore-not-found --wait=true

# 3. Inspect the claims, confirm they belong only to pg, then delete them.
kubectl -n "$NS" get pvc -l cnpg.io/cluster=pg
kubectl -n "$NS" delete pvc -l cnpg.io/cluster=pg --ignore-not-found
```

Create the fresh Cluster through the regular chart upgrade. Its pre-upgrade
Secret hook runs at weight `-10`, before migrate at `-5`, so the provider key is
staged automatically before migration. No `helm template`/`kubectl apply`
secret-staging command or secret-specific `--set` flag is required. Keep the
existing `pg-bootstrap` Secret and other release resources; do not uninstall the
whole chart merely to recreate PostgreSQL.

With a complete private `deploy/photo-gallery/values.yaml` in place, create the
Cluster and apply the first migration using the same normal command:

```bash
# 4. Create the Cluster and pre-upgrade Secret, then migrate and roll the app.
helm upgrade gallery deploy/photo-gallery
```

The pinned `ghcr.io/cloudnative-pg/postgresql:18.7-202611300810-standard-trixie`
image is an official CNPG operand whose SBOM includes pgvector 0.8.7. Fresh
bootstrap runs `CREATE EXTENSION IF NOT EXISTS vector` in the application
database, and the replacement EF migration enables it idempotently as well.
Finish with section 7, including the `vector` version query. An optional,
operator-run paid-provider smoke test can then verify one Derivative inference
and one multilingual query with usage/quota inspection; never put that live test
in CI and never record its key.

## 9. Upgrade order

Except for the mandatory one-time recreation above, operators first, then the
chart: cert-manager → CloudNativePG → SeaweedFS operator → `helm upgrade`. The
chart creates the `Cluster`, `Seaweed`, buckets and IAM; an existing issuer is
referenced, not owned. Never upgrade an operator past the CRD version its CRs
were written for without reading its release notes; that is the one upgrade that
can orphan data.

This ordering is what CI runs, and it is why the chart assumes the CRDs exist.
