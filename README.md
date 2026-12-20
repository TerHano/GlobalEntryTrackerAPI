# Global Entry Tracker API (EntryAlert)

Backend for **EntryAlert**, a service that watches the U.S. CBP Trusted Traveler scheduler for open
Global Entry interview slots and alerts users (via Discord, and email when enabled) as soon as a slot
matching their preferences appears.

Users sign up, pick one or more enrollment centers to track, choose *what* they care about (the soonest
slots before a cut-off date, or weekend slots), and connect a notification channel. Background jobs
poll the CBP API for each tracked location and send alerts. Paid subscribers (via Stripe) get more
trackers, a shorter cooldown and no alert delay.

## Tech stack

| Concern            | Choice                                                                 |
|--------------------|------------------------------------------------------------------------|
| Runtime            | .NET 10 (LTS), ASP.NET Core Minimal APIs                               |
| Database           | PostgreSQL via EF Core 10 (Npgsql), `IDbContextFactory` per operation  |
| Auth               | ASP.NET Core Identity, cookie-based sessions                           |
| Background work    | Quartz.NET (in-memory store)                                           |
| Payments           | Stripe Checkout, Billing Portal and webhooks                           |
| Transactional mail | Resend (confirm-email / reset-password templates)                      |
| Alert delivery     | Discord webhooks; SMTP email (currently switched off, see below)       |
| Validation         | FluentValidation                                                       |
| Mapping            | AutoMapper                                                             |
| Logging            | Serilog (console; rolling file in Development)                         |
| Hosting            | Docker image on GHCR, deployed by GitHub Actions over SSH              |

## Repository layout

```
GlobalEntryTrackerAPI/        ASP.NET Core host: Program.cs, endpoints, middleware, validators, Quartz job
Business/                     Use-case logic (users, trackers, subscriptions, plans), DTOs, mappers, exceptions
Service/                      Polling job, notification dispatch/delivery, email senders, Quartz scheduling
Database/                     DbContext, entities, repositories, EF Core migrations
tools/GlobalEntryTrackerApiSeed/  Console app that seeds locations, roles, notification types, admin, Stripe data
compose.yaml / compose.hosted.yaml  Docker Compose (API only / API + Postgres)
.github/workflows/main.yml    Build image, push to GHCR, redeploy server
```

Project references flow one way: `GlobalEntryTrackerAPI → Business → Service → Database`
(Business also references Database directly).

## Quick start (local)

Prerequisites: .NET 10 SDK, Docker (for Postgres), the EF Core CLI (`dotnet tool install -g dotnet-ef --version 10.*`).

1. **Start Postgres.** `appsettings.Development.json` expects it on `localhost:5420`:

   ```bash
   docker run -d --name get-db -p 5420:5432 \
     -e POSTGRES_USER=terryh -e POSTGRES_PASSWORD=globalentry -e POSTGRES_DB=globalentrytracker \
     postgres:16
   ```

2. **Provide the required secrets.** Startup throws if any of these are missing. Use user-secrets so
   nothing lands in git:

   ```bash
   cd GlobalEntryTrackerAPI
   dotnet user-secrets init
   dotnet user-secrets set "Allowed_Origins" "http://localhost:5173"
   dotnet user-secrets set "Stripe:Secret_Key" "sk_test_..."
   dotnet user-secrets set "Resend:Api_Key" "re_..."
   dotnet user-secrets set "Frontend:Base_Url" "http://localhost:5173"
   ```

3. **Create the schema.** Migrations are not applied on startup. The design-time factory reads
   `appsettings.{ASPNETCORE_ENVIRONMENT}.json`, so set the environment:

   ```bash
   ASPNETCORE_ENVIRONMENT=Development \
     dotnet ef database update --project Database --startup-project GlobalEntryTrackerAPI
   ```

4. **Seed reference data.** Roles and notification types are required. Without roles, registration
   fails. Locations are needed before anyone can create a tracker:

   ```bash
   cd tools/GlobalEntryTrackerApiSeed
   DB_HOST=localhost DB_PORT=5420 DB_USER=terryh DB_PASSWORD=globalentry DB_NAME=globalentrytracker \
     dotnet run -- --seed-roles --seed-notification-types --seed-locations
   ```

5. **Run the API.**

   ```bash
   dotnet run --project GlobalEntryTrackerAPI --launch-profile http   # http://localhost:5145
   ```

   - Health check: `GET /health`
   - OpenAPI JSON (Development only): `GET /swagger/v1/swagger.json`

See [docs/operations.md](docs/operations.md) for the full configuration reference, Stripe webhook
setup, Docker and deployment.

## Documentation

| Doc | What's in it |
|-----|--------------|
| [docs/architecture.md](docs/architecture.md) | Layers, request pipeline, auth, the polling and notification pipeline, tiers/roles, Stripe flow, data model |
| [docs/api.md](docs/api.md) | Every endpoint: method, path, auth, request/response shape, error envelope |
| [docs/operations.md](docs/operations.md) | Configuration keys, local dev, migrations, seeding, Docker, CI/CD, Stripe webhooks |
| [tools/GlobalEntryTrackerApiSeed/README.md](tools/GlobalEntryTrackerApiSeed/README.md) | Seeder modes and options |
