# Architecture

## Layers

```
┌──────────────────────────────────────────────────────────────────────────┐
│ GlobalEntryTrackerAPI  (host)                                            │
│  Program.cs · Endpoints/* · Middleware/ApiResponseMiddleware             │
│  Validators/* (FluentValidation) · Jobs/SyncSubscriptionRolesJob         │
│  Extensions/EntryAlertIdentityApi… (customised Identity endpoints)       │
└───────────────┬──────────────────────────────────────────────────────────┘
                │
┌───────────────▼──────────────────────────────────────────────────────────┐
│ Business                                                                 │
│  UserBusiness · UserAppointmentTrackerBusiness · SubscriptionBusiness    │
│  PlanBusiness · IdentityAuthBusiness · *NotificationSettingsBusiness     │
│  DTOs · AutoMapper profiles · BaseApplicationException + subclasses      │
└───────────────┬──────────────────────────────────────────────────────────┘
                │
┌───────────────▼──────────────────────────────────────────────────────────┐
│ Service                                                                  │
│  Jobs/GetLatestAppointmentsForLocationJob · Jobs/ActiveJobManagerJob     │
│  JobService (Quartz scheduling) · NotificationDispatcherService          │
│  NotificationManagerService · Notification/{Discord,Email}Notification…  │
│  UserAppointmentValidationService · AppointmentArchiveService            │
│  ResendEmailSender (Identity mail) · UserRoleService                     │
└───────────────┬──────────────────────────────────────────────────────────┘
                │
┌───────────────▼──────────────────────────────────────────────────────────┐
│ Database                                                                 │
│  GlobalEntryTrackerDbContext (IdentityDbContext) · Entities · Repositories│
│  Migrations · DesignTimeDbContextFactory                                 │
└──────────────────────────────────────────────────────────────────────────┘
```

Conventions:

- **Endpoints** are Minimal API extension methods (`app.MapXxxEndpoints()`), one file per area,
  registered in `Program.cs`. Handlers are thin. They validate with a FluentValidation validator they
  create in place, read the user id from claims (`ClaimsPrincipal.GetUserId()`), and call a Business
  class.
- **Business and Service classes** are concrete classes registered as scoped services. Only
  `IAuthBusiness` and `IEmailNotificationSettingsBusiness` have interfaces.
- **Repositories** take `IDbContextFactory<GlobalEntryTrackerDbContext>` and create a short-lived
  context per method. Entities returned from repositories are detached, and writes call
  `Update`/`Attach` on a fresh context.
- **Errors** are signalled by throwing (see [Error handling](#error-handling)).

## Request pipeline

`Program.cs` builds the pipeline in this order:

1. `UseSerilogRequestLogging`
2. `UseSwagger` (Development only; JSON at `/swagger/v1/swagger.json`, no UI)
3. `UseHttpsRedirection` (non-Development only)
4. `UseCors("GlobalEntryTrackerPolicy")`: origins from `Allowed_Origins`, credentials allowed
5. `ApiResponseMiddleware`: wraps responses in the envelope and maps exceptions to status codes
6. `UseAuthentication` / `UseAuthorization`
7. Endpoints, plus `/health`

### Response envelope

`ApiResponseMiddleware` buffers every response. Bodies with a **2xx** status and either no
content type or JSON are rewritten as:

```json
{ "success": true, "errors": [], "data": <original body or null> }
```

Non-JSON 2xx responses and all non-2xx responses pass through unchanged. One consequence: the
`ValidationProblem` (RFC 7807) bodies returned by the Identity endpoints (`/register`,
`/resetPassword`, …) are **not** wrapped.

### Error handling

Exceptions that reach the middleware become an envelope with `success: false`:

| Exception                         | Status                                   | `errors[].code`        |
|-----------------------------------|------------------------------------------|------------------------|
| `FluentValidation.ValidationException` | 400                                 | `GenericError`, one per failure |
| `BaseApplicationException` subclass | its own `StatusCode` (default 400)     | its `ExceptionCode`    |
| `UnauthorizedAccessException`     | 403 (with a deliberately generic message) | `GenericError`        |
| anything else                     | 500 "An unexpected error occurred."      | `GenericError`         |

`ExceptionCode` values (serialised as strings): `GenericError`, `NotAvailable`,
`TrackerForLocationAndTypeExists` (409), `IncorrectLoginInformation` (401), `ResendVerifyEmail`,
`EmailNotConfirmed` (401).

To give the client a meaningful 4xx, throw a `BaseApplicationException` subclass. Plain
`Exception`, `ApplicationException`, `NullReferenceException` and similar all surface as 500.

## Authentication & authorization

- ASP.NET Core Identity with `UserEntity : IdentityUser` and `RoleEntity : IdentityRole`, stored in
  the same Postgres database (`AspNet*` tables).
- The stock `MapIdentityApi` is replaced by `MapEntryAlertIdentityApi`
  (`Extensions/EntryAlertIdentityApiEndpointRouteBuilderExtension.cs`). The replacement adds
  first/last name capture, sends email links that point at the **frontend** (`Frontend:Base_Url` +
  endpoint), and always uses **persistent cookies** on login.
- `SignIn.RequireConfirmedEmail = true`. Users can't log in until they confirm their email. The
  confirmation link goes to the frontend, which calls `POST /api/auth/v1/verify-email`.
- Cookie settings depend on `Auth:Cookie_Domain`. For localhost the cookie is `SameSite=Lax` and
  follows the request's scheme. For a real domain it is `SameSite=None; Secure` and scoped to that
  domain, so the SPA on a sibling subdomain can send it.
- Authorization uses `RequireAuthorization()` for any signed-in user and `RequireAuthorization("Admin")`
  for the `Admin` role.

## Tiers and roles

The code assumes **each user has exactly one role**. `UserRoleRepository.AddEditRoleForUser` removes
all current roles before it adds the new one. Each role carries the knobs that make up a tier. The
seeder sets these values (`tools/GlobalEntryTrackerApiSeed/Services/RoleSeederService.cs`):

| Role            | Code             | Max trackers | Cooldown (`NotificationIntervalInMinutes`) | Release delay (`NotificationDelayInMinutes`) |
|-----------------|------------------|-------------:|------------:|------------:|
| `Free`          | `free`           | 2            | 120 min     | 45 min      |
| `Subscriber`    | `subscriber`     | 5            | 10 min      | 0           |
| `Admin`         | `admin`          | 10           | 1 min       | 0           |
| `FriendsFamily` | `friends_family` | 10           | 1 min       | 0           |

- **Cooldown**: after a user is actually notified, `UserProfile.NextNotificationAt` is set to
  `now + cooldown`. Until then none of their trackers are considered. The cooldown is per user, not
  per tracker.
- **Release delay**: a slot is only shown to a role once it has been visible to the system for at
  least this many minutes. This gives subscribers first look at new slots.
- New users get `Free` at registration.
- `Admin` and `FriendsFamily` are assigned by hand. Stripe-driven changes (webhooks,
  `validate-subscription`, the daily sync) never replace them. Only the admin
  `downgrade-to-free` endpoint does. A lapsed `Subscriber` goes back to `Free`, never to no role.

## The polling & notification pipeline

This is the core of the product.

```
           startup / every 24h                         tracker created or updated
                    │                                              │
          ActiveJobManagerJob ──────────┐          ┌───── UserAppointmentTrackerBusiness
          (prunes expired seen slots)   ▼          ▼
                               JobService.StartTrackingAppointmentLocation(locationId)
                                 one Quartz job per location: "Job-{id}" / "LocationTrackers"
                                 repeats every Jobs:Location_Fetch_Interval_In_Minutes (default 10)
                                              │
                                              ▼
                         GetLatestAppointmentsForLocationJob   [DisallowConcurrentExecution]
                         GET https://ttp.cbp.dhs.gov/schedulerapi/slots
                             ?orderBy=soonest&locationId={externalId}&minimum=1&limit=100
                                              │
                         ┌────────────────────┴─────────────────────┐
                         ▼                                          ▼
              AppointmentArchiveService                 NotificationDispatcherService
              (daily slot counts → ArchivedAppointments)            │
                                                                    ▼
```

`NotificationDispatcherService.SendNotificationForLocation` runs these steps for each scan:

1. **Record first-seen times** for every slot in the scan (`SeenAppointments`, unique on
   location + start). This runs even when nobody is due, because the release delay is measured
   from these times.
2. **Load due trackers**: enabled trackers for this location whose user's `NextNotificationAt` is in
   the past.
3. For each tracker, resolve the user's role and then:
   1. **Release filter** (`GetAppointmentsReleasedToRole`): drop slots first seen less than
      `NotificationDelayInMinutes` ago.
   2. **Preference filter** (`GetValidAppointmentsForUsers`):
      - Skip entirely if the earliest slot equals the tracker's `LastSeenEarliestAppointment`
        (nothing new).
      - `Soonest`: walk slots in order. Take at most 3 per day across at most 5 days, and only
        slots on or before `CutOffDate`.
      - `Weekends`: the first 3 Saturday/Sunday slots.
   3. **Deliver** through `NotificationManagerService`. Each enabled channel is sent in parallel,
      subject to the channel's optional `MaxNotificationsPerDay` (a rolling 24h window). Free-tier
      messages say the alert was delayed and link to `Frontend:Upgrade_Endpoint`.
      A failing channel is logged and doesn't affect the user's other channel or anyone else at
      the location. Only messages that were actually sent count toward the daily cap.
   4. If at least one channel delivered, start the user's cooldown and remember the earliest slot
      sent as `LastSeenEarliestAppointment`. If nothing was delivered, the user stays due and is
      retried on the next scan.
4. Persist the cooldowns (`UserProfiles.NextNotificationAt` only) and `LastSeenEarliestAppointment`
   (that one column, via `ExecuteUpdate`). Neither write touches the rest of the loaded entities.

Things to know:

- Quartz uses the **in-memory store**. Schedules don't survive a restart.
  `ActiveJobManagerJob` fires at startup and rebuilds a job for every location with an enabled
  tracker.
- Jobs are only ever **added**. A location keeps being polled after its last tracker is deleted or
  disabled, until the process restarts.
- A failed CBP fetch (network error, non-2xx, bad JSON) is logged as a warning and the scan is
  skipped.

### Channels

| Channel | Settings entity | Delivery | Status |
|---------|-----------------|----------|--------|
| Discord | `DiscordNotificationSettings` (webhook URL, must start with `https://discord.com/api/webhooks/`) | `DiscordNotificationService` posts an embed. Anything but 204 throws | Live |
| Email   | `EmailNotificationSettings` (address copied from the profile) | `EmailNotificationService` via `SmtpClient` | **Disabled.** `IEmailNotificationSettingsBusiness` is bound to `NotAvailableEmailNotificationBusiness`, so the settings endpoints return 503 and new users get email settings with `Enabled = false` |

Account emails (confirm address, reset password) don't use this channel. They go through
`ResendEmailSender` using the HTML templates in `Service/EmailTemplates/`.

## Subscriptions (Stripe)

```
Client ── POST /api/v1/subscribe ──► Checkout Session (mode=subscription, metadata.userId,
                                     success/cancel URLs must match Allowed_Origins)
Stripe ── POST /webhook/v1/payment-success ──► SubscriptionBusiness.HandleStripeWebhookEvents
```

- **Plans** live in `PlanOptions` (name, description, Stripe `PriceId`, feature list). Prices,
  currency and interval are read from Stripe on every `GET /api/v1/plans`.
- **Webhook handling** verifies the signature with `Stripe:Webhook_Secret` and is idempotent. Each
  event id is inserted into `StripeWebhookEvents` first, and a duplicate is acknowledged and ignored.
  If processing fails, the row is removed and the endpoint returns 500 so Stripe retries.

  | Event                            | Effect |
  |----------------------------------|--------|
  | `checkout.session.completed`     | Store customer/subscription ids. If paid, set role `Subscriber` and recompute the cooldown |
  | `customer.subscription.updated`  | Store ids. Active/trialing sets `Subscriber`, any other status moves a `Subscriber` to `Free` |
  | `customer.subscription.deleted`  | Move a `Subscriber` to `Free` and clear the stored subscription id |
  | `invoice.paid`                   | Set `Subscriber` (skipped for `billing_reason=subscription_create`, which checkout already handles) |
  | `invoice.payment_failed`         | Move a `Subscriber` to `Free` |

- **Reconciliation**: `SyncSubscriptionRolesJob` (startup and every 24h) and the admin
  `sync-subscription-role(s)` endpoints check each user's stored subscription against Stripe. Active
  becomes `Subscriber`, and anything else becomes `Free`. `Admin` and `FriendsFamily` users are never changed. If Stripe can't be reached, the role is left as it is.
- **Admin grants** (`POST /api/v1/admin/grant-subscription`) create a real Stripe subscription with
  the `Stripe:Admin_Grant_Coupon_Id` coupon applied. The role is then set by the webhook.
- **Friends & Family** is a role, not a Stripe product. `GET /api/v1/subscription` reports it as a
  free, active plan.

## Data model

Domain tables (Identity's `AspNet*` tables are omitted):

| Table (DbSet)                 | Purpose | Key relations |
|-------------------------------|---------|---------------|
| `AppointmentLocations`        | CBP enrollment centers (seeded). `ExternalId` is CBP's location id (unique) | |
| `NotificationTypes`           | `Soonest` / `Weekends` (seeded) | |
| `UserProfiles`                | Name, email, `NextNotificationAt` cooldown | 1:1 `AspNetUsers` |
| `UserTrackedLocations`        | A user's tracker: location, notification type, `CutOffDate`, `Enabled`, `LastSeenEarliestAppointment` | → user, location, type |
| `UserNotifications`           | Per-user hub that points at channel settings | → Discord settings, Email settings |
| `DiscordNotificationSettings` | Webhook URL, `Enabled`, daily cap/counter | |
| `EmailNotificationSettings`   | Email, `Enabled`, daily cap/counter | |
| `UserCustomers`               | Stripe `CustomerId` / `SubscriptionId` per user | → user |
| `PlanOptions`                 | Sellable plans → Stripe `PriceId` | |
| `StripeWebhookEvents`         | Webhook idempotency log | unique `EventId` |
| `SeenAppointments`            | First time each slot was observed per location | unique (`LocationId`, `StartTimestamp`) |
| `ArchivedAppointments`        | Per-scan daily slot counts (analytics) | → location |

`AspNetUserRoles` is mapped as a skip navigation (`UserEntity.UserRoles` ↔ `RoleEntity.Users`).

A new registration creates, in order: the Identity user, the `Free` role assignment, a
`UserProfile`, a `UserNotification` and a disabled `EmailNotificationSettings`.

## Background jobs summary

| Job | Defined in | Schedule | Does |
|-----|-----------|----------|------|
| `ActiveJobManagerJob` | Service/Jobs | At startup, then every 24h | Ensures a polling job for each actively tracked location, and prunes past `SeenAppointments` |
| `GetLatestAppointmentsForLocationJob` | Service/Jobs | Per location, every `Jobs:Location_Fetch_Interval_In_Minutes` | Polls CBP, archives counts, dispatches alerts |
| `SyncSubscriptionRolesJob` | GlobalEntryTrackerAPI/Jobs | At startup, then every 24h | Reconciles roles with Stripe |

Quartz runs on a dedicated pool of 10 threads, and shutdown waits for running jobs to finish.
