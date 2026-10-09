# Operations runbook

Production runs on three services that hold copies of the same settings. When one of
them changes, the others must change in the same sitting or the API goes down.

| Where | Setting | Used for |
| --- | --- | --- |
| Railway (backend service) | `ConnectionStrings__Postgres` | API database connection (Supabase pooler, port 5432) |
| Railway (backend service) | `Supabase__Url` | Validating access tokens |
| GitHub secret (web repo) | `SUPABASE_DB_URL` | Nightly encrypted backup workflow |
| GitHub secret (web repo) | `BACKUP_PASSPHRASE` | Encrypting the nightly backup |
| Vercel (web project) | `NEXT_PUBLIC_SUPABASE_URL`, `NEXT_PUBLIC_API_URL` | Browser sign-in and API calls |

Changing a Railway variable redeploys the backend. Confirm it came back with
`GET https://microfarmmanager-backend-production.up.railway.app/health` (200 means the
database connection works).

## Rotating the database password

1. Reset the password in Supabase (Project Settings, Database).
2. Update `ConnectionStrings__Postgres` on Railway with the new password.
3. Update the `SUPABASE_DB_URL` GitHub secret (the password must be URL-encoded).
4. Check `/health` returns 200, then run the backup workflow manually once.

Skipping step 2 took production down for about 10.5 hours on 2026-09-30.

Never paste the password into chat or commit it. Pipe it into `railway variables --set`
and `gh secret set` from a `Read-Host -AsSecureString` prompt.

## Token issuer (`Supabase__Url`)

`Supabase__Url` must be the project's own address,
`https://dsoewwgokqzjlsvfgcei.supabase.co`, not the custom auth domain.

Supabase keeps issuing tokens with `iss = https://dsoewwgokqzjlsvfgcei.supabase.co/auth/v1`
even when users sign in through `https://auth.microfarmmanager.com`. If `Supabase__Url`
points at the custom domain, every authenticated request returns 401 while pages that read
Supabase directly keep working, which makes the outage easy to miss.

The web app's `NEXT_PUBLIC_SUPABASE_URL` can stay on the custom domain.

To check the real issuer after any auth or domain change:

```
GET https://auth.microfarmmanager.com/auth/v1/.well-known/openid-configuration
```

The `issuer` field, minus `/auth/v1`, is the value `Supabase__Url` needs.

Rejected tokens are logged as warnings starting with `Rejected access token`, including the
token's issuer and the expected one. Search Railway logs for that phrase when the web app
shows "Request failed with status 401".

## Monitoring

| What | Where | Alerts when |
| --- | --- | --- |
| API up | Sentry cron monitor `api-workers` (created on the first check-in, every 5 minutes) | A missed check-in: the API is down or frozen |
| API reachable | External keyword monitor on `GET /health` (UptimeRobot or Better Stack) | Status is not 200, or the body lacks `"status":"healthy"` |
| Web app up | Sentry uptime monitor "Web app" on `https://microfarmmanager.com` (project `microfarmmanager-web`, every minute) | 3 failed checks in a row |
| Background workers | Sentry cron monitor `api-workers` | Two error check-ins in a row |
| Background workers | `GET /health` field `workers` | `"failing"`; the probe itself stays 200 |
| Errors | Sentry projects for the API, web, Ops, Shiso and Tatsoi | New issues, and worker failures repeated 3 times in a row |

GitHub's scheduled `uptime.yml` stays as a fallback only: GitHub delays scheduled runs by
hours, so it cannot be the primary monitor.

Sentry refuses uptime monitors on `*.railway.app` (the shared domain is over its limit), so
the API's HTTP check lives elsewhere until the API has its own domain:

1. Create a free UptimeRobot or Better Stack account.
2. Add an HTTP keyword monitor for
   `https://microfarmmanager-backend-production.up.railway.app/health`, keyword
   `"status":"healthy"`, every 1–5 minutes, alerting your email and phone.
3. Add a second keyword monitor on the same URL with keyword `"workers":"ok"` and a
   lower-urgency alert.

## Run one API replica

Keep the Railway service at **one replica**. Scaling out needs code changes first:

- **Push notifications**: every replica's `PushDispatcher` and realtime observers act on each
  event, so two replicas send every phone notification twice.
- **Rate limits** (API calls, MCP, calendar feeds, webhooks, open realtime streams) are
  counted in memory per process, so each replica would allow the full quota again.

Safe to run on every replica already: the sync, standing-order and alert workers (advisory
locks or claimed rows), payment-link creation (advisory lock per order), idempotency keys
and the realtime stream (Postgres `NOTIFY`). For more capacity, raise the replica's CPU
and memory instead.

## Restoring the database

The nightly `Database backup` workflow in the web repo stores
`microfarm-db-<timestamp>.tar.gz.gpg` as a workflow artifact for 30 days. It holds
`roles.sql`, `schema.sql` and `data.sql` (including `auth.users`), encrypted with the
`BACKUP_PASSPHRASE` secret. Keep a copy of that passphrase in your password manager: GitHub
never shows it again, and without it the backups cannot be opened.

Restore into a **new** Supabase project (or a local stack), never over production:

1. Download the newest backup:
   `gh run download -R Akanksh2144/MicroFarmManager -n <artifact name>`
   (`gh run list -R Akanksh2144/MicroFarmManager --workflow db-backup.yml` shows the runs).
2. Decrypt and unpack:
   `gpg --decrypt microfarm-db-<timestamp>.tar.gz.gpg > backup.tar.gz` (asks for the
   passphrase), then `tar -xzf backup.tar.gz`.
3. Create the target project in Supabase (same region, Postgres 17) and copy its session
   pooler connection string (port 5432). For a local drill, run `supabase start` in an empty
   folder rather than starting only the database container: the auth service has to run
   once so its tables have every column the backup carries.
4. Load everything in one transaction:

   ```
   psql --single-transaction --variable ON_ERROR_STOP=1 \
     --file roles.sql \
     --file schema.sql \
     --command "SET session_replication_role = replica" \
     --file data.sql \
     --dbname "<target connection string>"
   ```

   `session_replication_role = replica` skips triggers and foreign-key checks while the
   data loads, so tables can arrive in any order and audit triggers do not fire twice.
5. Check the restore: compare row counts of `auth.users`, `public.organizations`,
   `public.sales_orders` and `public.batches` against the backup's date, and sign in with
   a known account.
6. The backup has no migration history, so the new project looks as if no migration ran.
   From a MicroFarmManager-DB checkout, mark them applied:
   `supabase migration repair --db-url "<target connection string>" --status applied $(ls supabase/migrations | cut -d_ -f1)`
   (add `?sslmode=disable` to a local stack's connection string). Without this, the next
   `apply_migration` works but `supabase migration list` disagrees with production.
7. To switch production to the restored project, follow the settings table at the top:
   `ConnectionStrings__Postgres` and `Supabase__Url` on Railway, `NEXT_PUBLIC_SUPABASE_URL`
   on Vercel, the app configs, and the auth hook and custom domain in Supabase.

Run a restore drill into a local stack every quarter, and record the date below.

| Date | Source | Result |
| --- | --- | --- |
| 2026-10-09 | Dump of the local stack, taken with the nightly workflow's commands | Restored in 23 s; row counts matched (8,722 users, 5,933 farms, 14,767 orders, 1,931 batches) and a restored account signed in. Found and fixed: the data dump must skip `storage.buckets_vectors` and `storage.vector_indexes`, which `postgres` can't write, and the target needs the auth service started (step 3). Migration history isn't in the backup (step 6). |
