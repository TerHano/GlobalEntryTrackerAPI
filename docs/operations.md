# Operations

## Configuration reference

Configuration is standard ASP.NET Core: `appsettings.json` → `appsettings.{Environment}.json` →
user-secrets (Development) → environment variables. Section separators are `:` in JSON and `__` in
environment variables, and keys are case-insensitive. For example, `Stripe:Secret_Key` can be set
as `Stripe__Secret_Key`.

### Required at startup (the app throws without them)

| Key | Example | Used for |
|-----|---------|----------|
| `Allowed_Origins` | `https://entryalert.example.com,http://localhost:5173` | CORS origins (credentials allowed). The same list also restricts Stripe success/cancel/return URLs. |
| `Database:Server` / `Port` / `Name` / `Username` / `Password` | `localhost` / `5432` / … | Postgres connection |
| `Stripe:Secret_Key` | `sk_live_…` | All Stripe API calls |
| `Resend:Api_Key` | `re_…` | Confirm-email and reset-password emails |

### Required for specific features

| Key | Default | Needed by |
|-----|---------|-----------|
| `Stripe:Webhook_Secret` | — | `/webhook/v1/payment-success` signature check (every webhook fails without it) |
| `Stripe:Admin_Grant_Coupon_Id` | — | `POST /api/v1/admin/grant-subscription` |
| `Frontend:Base_Url` | — | Links in confirm/reset emails and the upgrade link in delayed alerts |
| `Frontend:Confirm_Email_Endpoint` | `/confirm-email` | Confirmation link path |
| `Frontend:Reset_Password_Endpoint` | `/reset-password` | Reset link path |
| `Frontend:Upgrade_Endpoint` | `/settings/subscription` | Upgrade link in Free-tier alerts |
| `Auth:Cookie_Domain` | *(empty = localhost mode)* | Auth cookie domain. A non-localhost value switches the cookie to `SameSite=None; Secure`. |
| `Jobs:Location_Fetch_Interval_In_Minutes` | `10` | How often each tracked location is polled. Changes only apply to newly scheduled jobs, i.e. after a restart. |
| `Smtp:Host` / `Port` / `Username` / `Password` / `From_Address` / `From_Name` | — | `EmailNotificationService` (email alerts, currently disabled). Only needed once email alerts are turned back on. |

### Present in `.env` / compose but unused by the code

`Auth:Issuer`, `Auth:Audience`, `Auth:Signing_Key`, `Auth:Supabase_Url`, `Auth:Supabase_Anon_Key`,
`Auth:Supabase_Service_Key`, `AWS:Access_Key`, `AWS:Secret_Key`. These are leftovers from earlier
JWT, Supabase and SES implementations. They can be dropped from deployments.

## Local development

See the [README quick start](../README.md#quick-start-local). Some extra notes:

- **Logging**: Serilog writes to the console. In Development it also writes rolling daily files to
  `GlobalEntryTrackerAPI/logs/` (30 kept). In Debug builds EF sensitive-data logging is on.
- **OpenAPI**: `GET /swagger/v1/swagger.json` in Development. There's no Swagger UI. Import the JSON
  into Postman/Insomnia/Bruno, or add `app.UseSwaggerUI()`.
- **Polling the real CBP API**: creating a tracker locally starts polling
  `ttp.cbp.dhs.gov` for that location. Disable your local trackers when you're not testing alerts.
- **Discord**: create a webhook in a private Discord channel and use the `/discord/test` endpoint to
  check delivery.

## Database migrations

Migrations live in `Database/Migrations` and are **not** applied automatically on startup.

```bash
# Add a migration after changing entities / the DbContext
ASPNETCORE_ENVIRONMENT=Development \
  dotnet ef migrations add <Name> --project Database --startup-project GlobalEntryTrackerAPI

# Apply to the database described by appsettings.{ASPNETCORE_ENVIRONMENT}.json + env vars
ASPNETCORE_ENVIRONMENT=Development \
  dotnet ef database update --project Database --startup-project GlobalEntryTrackerAPI

# Generate an idempotent script for production
dotnet ef migrations script --idempotent -o migrate.sql \
  --project Database --startup-project GlobalEntryTrackerAPI
```

`DesignTimeDbContextFactory` looks for `appsettings.json` in the current directory, then
`./GlobalEntryTrackerAPI`, then `../GlobalEntryTrackerAPI`. It also reads `Database__*`
environment variables, so you can point it at any database:

```bash
Database__Server=prod-host Database__Port=5432 Database__Name=… Database__Username=… Database__Password=… \
  dotnet ef database update --project Database --startup-project GlobalEntryTrackerAPI
```

`script.sql` is gitignored, which suggests production migrations are applied from a generated script.

## Seeding

`tools/GlobalEntryTrackerApiSeed` is a separate console app (and Docker image). A fresh database
needs, in order:

1. `--seed-roles`: `Free`, `Subscriber`, `Admin`, `FriendsFamily` with their tier settings. **Required
   before anyone can register.**
2. `--seed-notification-types`: `Soonest`, `Weekends`.
3. `--seed-locations`: US, non-temporary enrollment centers from the CBP API (upsert, safe to re-run).
4. `--seed-admin-user`: optional, from `ADMIN_EMAIL` / `ADMIN_PASSWORD`.
5. `--seed-stripe-catalog`: optional. Imports active Stripe prices into `PlanOptions`.
6. `--backfill-stripe-subscribers`: one-off recovery. Links Stripe subscriptions to users.

Every mode supports `--dry-run`. See the [seeder README](../tools/GlobalEntryTrackerApiSeed/README.md)
for its environment variables.

## Stripe setup

1. Create a Product with a recurring Price, then add it as a plan via `POST /api/v1/admin/pricing`
   or `--seed-stripe-catalog`.
2. Add a webhook endpoint pointing at `https://<api-host>/webhook/v1/payment-success` and subscribe
   to:
   - `checkout.session.completed`
   - `customer.subscription.updated`
   - `customer.subscription.deleted`
   - `invoice.paid`
   - `invoice.payment_failed`

   Put its signing secret in `Stripe:Webhook_Secret`.
3. Enable the Customer Portal in the Stripe dashboard (used by `/manage-subscription`).
4. For admin grants, create a 100%-off *forever* coupon and set `Stripe:Admin_Grant_Coupon_Id`.

To test locally:

```bash
stripe listen --forward-to localhost:5145/webhook/v1/payment-success
# copy the printed whsec_… into Stripe:Webhook_Secret
```

## Docker

`GlobalEntryTrackerAPI/Dockerfile` is a multi-stage build (SDK 10.0 → aspnet 10.0, non-root
`$APP_UID`). Build from the repository root:

```bash
docker build -f GlobalEntryTrackerAPI/Dockerfile --build-arg BUILD_CONFIGURATION=Release -t globalentrytracker-api .
```

`compose.hosted.yaml` runs the API (host port `5145` → container `80`) alongside a
`postgres:latest` container (host port `5450`, named volume `globalentrytracker_data`). Every
setting is passed through from a `.env` file next to it. The committed `.env` is an empty template.

```bash
docker compose -f compose.hosted.yaml --env-file .env up -d --build
```

The API container uses `restart: always`, and `/health` is exposed for an external monitor or
reverse proxy. Neither compose file defines a `healthcheck:`.

## CI/CD

`.github/workflows/main.yml` runs on pushes and pull requests to `main`, and on manual dispatch:

1. Build the Docker image (Release).
2. Log in to GHCR and push `ghcr.io/<owner>/globalentrytracker-api:<tag>`. Pushes to `main` are
   tagged `latest`, and tags `vX.Y.Z` are tagged `X.Y.Z`.
3. SSH to the server (`ORACLE_HOST`/`ORACLE_USERNAME`/`ORACLE_KEY`/`ORACLE_PORT` secrets), `docker pull`
   the `latest` image, and `docker compose up -d` in `/home/ubuntu/docker_projects/global-entry-tracker-api`.

The workflow doesn't run tests (the repo has none) and doesn't apply migrations. Apply migrations
yourself before deploying a release that includes one.

## Runbook

| Symptom | Where to look |
|---------|---------------|
| No alerts going out | Logs for `Appointment fetch … returned 429/5xx` (CBP rate-limiting), `Discord webhook failed`, or `No known role for user`. Check that the location has an enabled tracker, and that the user's `NextNotificationAt` is in the past. |
| A subscriber still sees Free limits | `POST /api/v1/admin/sync-subscription-role/{userId}`. Check `StripeWebhookEvents` for the event and whether it reached `IsProcessed`. |
| Webhook returns 500 repeatedly | Logs for `Error processing Stripe webhook event`. Stripe retries automatically, and the idempotency row is released on failure. |
| Users can't log in after registering | They haven't confirmed their email. Check the Resend dashboard, and that `Frontend:Base_Url` is set. |
| Registration fails with a 500 | Roles haven't been seeded (`--seed-roles`). |
