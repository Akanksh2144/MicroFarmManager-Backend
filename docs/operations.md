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
