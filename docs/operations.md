# Operations runbook

Production runs on three services that hold copies of the same settings. When one of
them changes, the others must change in the same sitting or the API goes down.

| Where | Setting | Used for |
| --- | --- | --- |
| AWS SSM Parameter Store (`ap-south-1`) | `ConnectionStrings__Postgres` | API database connection (Supabase pooler, port 5432) |
| AWS SSM Parameter Store (`ap-south-1`) | `Supabase__Url` | Validating access tokens |
| AWS SSM Parameter Store (`ap-south-1`) | `Supabase__SendSmsHookSecret` | Standard Webhooks secret for Auth Send SMS hook (`v1,whsec_…` from the Supabase dashboard) |
| AWS SSM Parameter Store (`ap-south-1`) | `Interakt__ApiKey` | Interakt secret (Basic token). Used by the Send SMS hook to deliver phone OTPs over WhatsApp, and for delivered messages. Never log or commit it |
| AWS SSM Parameter Store (`ap-south-1`) | `Interakt__OtpTemplateName` | Approved authentication template for login codes (`mobileappotpauth`); optional `Interakt__OtpLanguageCode` (default `en`). There is no SMS fallback; HanuOTP is no longer used |
| AWS SSM Parameter Store (`ap-south-1`) | `GOOGLE_MAPS_API_KEY` | Geocoding, Places, Compute Routes, Trace |
| AWS SSM Parameter Store (`ap-south-1`) | `GOOGLE_ROUTE_OPTIMIZATION_CREDENTIALS` | Optional dedicated service account JSON for Route Optimization. When missing, the API reuses `Push__FirebaseServiceAccountJson` (`microfarm-apps`). |
| AWS SSM Parameter Store (`ap-south-1`) | `GOOGLE_CLOUD_PROJECT` | Optional GCP project id for Route Optimization (defaults to `project_id` in the service account JSON) |

Route Optimization for long driver days (≥25 unique pins) calls `optimizeTours` on project `microfarm-apps`. Enable the API once in Google Cloud:

https://console.developers.google.com/apis/api/routeoptimization.googleapis.com/overview?project=microfarm-apps

The Firebase Admin SDK service account needs permission to call that API (Cloud Route Optimization User, or broader Cloud Platform).
| GitHub secret (web repo) | `SUPABASE_DB_URL` | Nightly encrypted backup workflow |
| GitHub secret (web repo) | `BACKUP_PASSPHRASE` | Encrypting the nightly backup |
| Vercel (web project) | `NEXT_PUBLIC_SUPABASE_URL`, `NEXT_PUBLIC_API_URL` | Browser sign-in and API calls |

The API runs on ECS Fargate Spot in Mumbai (`ap-south-1`), cluster `microfarm-backend`,
service `microfarm-api`, behind a Cloudflare tunnel. There is no load balancer. Public
URL: `https://api.microfarmmanager.com`. Production API env is Parameter Store only
(`/microfarm/api/*` in `ap-south-1`). Do not recreate a Railway project or set Railway
variables.

CLI access uses `aws login --profile MicroFarmManager` (root `login_session` in
`~/.aws/config`). Cached credentials refresh for at most 12 hours; after that run
`aws login --profile MicroFarmManager` again, then
`aws sts get-caller-identity --profile MicroFarmManager`. Do not create long-lived
access keys.

Changing a Parameter Store value does not restart tasks. Register a new task definition
revision (or force a new deployment) so tasks pick up the new secret, then confirm

`GET https://api.microfarmmanager.com/health`

200 with `"status":"healthy"` means the database connection works.

## Rotating the database password

1. Reset the password in Supabase (Project Settings, Database).
2. Update `ConnectionStrings__Postgres` in Parameter Store (`ap-south-1`) and force a new
   ECS deployment of `microfarm-api`.
3. Update the `SUPABASE_DB_URL` GitHub secret (the password must be URL-encoded).
4. Check `/health` returns 200, then run the backup workflow manually once.

Skipping step 2 took production down for about 10.5 hours on 2026-09-30.

Never paste the password into chat or commit it. Pipe it into
`aws ssm put-parameter` (SecureString) and `gh secret set` from a
`Read-Host -AsSecureString` prompt.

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
token's issuer and the expected one. Search CloudWatch logs for the `microfarm-api` task
when the web app shows "Request failed with status 401".

## Monitoring

| What | Where | Alerts when |
| --- | --- | --- |
| API up | External uptime monitor on `GET /health` (UptimeRobot or Better Stack, 1–5 minute interval) | Status is not 200, or the body lacks `"status":"healthy"` |
| Background workers | Sentry cron monitor `api-workers` (created on the first check-in) | Two error check-ins in a row, or a missed check-in (API down or frozen) |
| Background workers | `GET /health` field `workers` | `"failing"`; the probe itself stays 200 |
| Errors | Sentry projects for the API, web, Ops and Shiso | New issues, and worker failures repeated 3 times in a row |
| Customer pushes | `public.customer_push_outbox` (`skip_reason`, `sent_at`); worker name `CustomerPush` | Worker failing shows in `GET /health`. Stop all sends for a farm with `branded_app_settings.customer_push_mode = 'off'` |

GitHub's scheduled `uptime.yml` stays as a fallback only: GitHub delays scheduled runs by
hours, so it cannot be the primary monitor.

Setting up the external monitor (once):

1. Create a free UptimeRobot or Better Stack account.
2. Add an HTTP keyword monitor for
   `https://api.microfarmmanager.com/health`, keyword
   `"status":"healthy"`, every 1–5 minutes, alerting your email and phone.
3. Add a second keyword monitor on the same URL with keyword `"workers":"ok"` and a
   lower-urgency alert.
4. Add a monitor for `https://www.microfarmmanager.com` (any status below 500).

## Backend deploys

A push to `main` should start the AWS pipeline, which builds the image and updates
`microfarm-api`. The `Deploy check` workflow then waits up to 20 minutes for `/health` to
return the merged commit as `version`. A newer push cancels the older check.

If `Deploy check` is red, production is still running the old code:

1. In CodePipeline (`ap-south-1`), look for a run with the merged commit.
2. No run: check that the source stage's GitHub connection is *Available*, points at
   `main`, and starts on push. Then use **Release change**.
3. Failed run: read the build log, or the Events tab of the ECS service.
4. Re-run the workflow. It passes once the commit is live.

When a web change needs a new API field, merge the backend first. Merge the web change only
after `Deploy check` is green, because merging it deploys the web app straight away.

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
   pooler connection string (port 5432).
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
6. To switch production to the restored project, follow the settings table at the top:
   `ConnectionStrings__Postgres` and `Supabase__Url` in Parameter Store (then force a new
   ECS deployment), `NEXT_PUBLIC_SUPABASE_URL` on Vercel, the app configs, and the auth
   hook and custom domain in Supabase.

Run a restore drill into a local stack every quarter, and record the date below.

| Date | Source | Result |
| --- | --- | --- |
