# API reference

Base URL locally: `http://localhost:5145`. All bodies are JSON with **camelCase** properties.

**Auth** column:
- `—`: anonymous
- `User`: any signed-in user (Identity cookie)
- `Admin`: the `Admin` role

Every **2xx JSON** response is wrapped by `ApiResponseMiddleware`:

```json
{ "success": true, "errors": [], "data": { ... } }
```

Errors thrown by handlers come back as:

```json
{ "success": false, "errors": [{ "code": "TrackerForLocationAndTypeExists", "message": "..." }], "data": null }
```

Identity endpoints that return `ValidationProblem` (400) use the standard RFC 7807 shape instead.
See [architecture.md → Error handling](architecture.md#error-handling).

The **Response `data`** column below describes the unwrapped payload.

---

## Authentication — `/api/auth/v1`

Session state is an HTTP-only Identity cookie. The browser client must send requests with
`credentials: "include"`.

| Method | Path | Auth | Body | Response `data` / notes |
|--------|------|------|------|--------------------------|
| POST | `/register` | — | `{ firstName, lastName, email, password, redirectUrl }` | `null`. Creates the user with role `Free`, a profile and notification settings, then sends a confirmation email. Does **not** sign in. `redirectUrl` is currently ignored. |
| POST | `/login` | — | `{ email, password, twoFactorCode?, twoFactorRecoveryCode? }` | `null` plus a `Set-Cookie`. Unconfirmed email → 401 `EmailNotConfirmed`. Bad credentials → 401 `IncorrectLoginInformation`. Lockout is enabled. |
| POST | `/logout` | User | — | `null`. Clears the cookie. |
| GET  | `/authenticated` | — | — | `{ isAuthenticated: bool }`. Safe for the SPA to call on boot. |
| POST | `/verify-email` | — | `{ userId, code, changedEmail?, email }` | `null`. Called by the frontend's confirm page. `code` is the Base64Url token from the email link. Pass `changedEmail` to confirm an email change. |
| GET  | `/confirmEmail?userId=&code=&changedEmail=` | — | — | Query-string variant of the above. It also **signs the user in** on success. |
| POST | `/resendConfirmationEmail` | — | `{ email }` | Always 200 (doesn't reveal whether the account exists). |
| POST | `/forgotPassword` | — | `{ email }` | Always 200. Emails a link to `Frontend:Base_Url + Frontend:Reset_Password_Endpoint?email=&code=` if the account exists and is confirmed. |
| POST | `/resetPassword` | — | `{ email, resetCode, newPassword }` | `null`, or a 400 `ValidationProblem`. |
| POST | `/password-recovery` | — | `{ email, redirectUrl }` | Legacy endpoint: generates a token but **sends no email**. Use `/forgotPassword`. |
| POST | `/refresh` | — | `{ refreshToken }` | Bearer-token refresh carried over from stock Identity. Login never issues bearer tokens, so the client doesn't use it. |
| GET  | `/manage/info` | User | — | `{ email, isEmailConfirmed }` |
| POST | `/manage/info` | User | `{ newEmail?, newPassword?, oldPassword? }` | Changes the password, or emails a link to confirm the new address. |
| POST | `/manage/2fa` | User | `{ enable?, twoFactorCode?, resetSharedKey, resetRecoveryCodes, forgetMachine }` | `{ sharedKey, recoveryCodesLeft, recoveryCodes?, isTwoFactorEnabled, isMachineRemembered }` |

## Current user — `/api/v1`

| Method | Path | Auth | Body | Response `data` |
|--------|------|------|------|-----------------|
| GET | `/me` | User | — | `UserDto { firstName, lastName, email, role: { id, name, code } }` |
| PUT | `/me` | User | `{ firstName, lastName }` | `null` |
| GET | `/me/permissions` | User | — | `{ canCreateTracker: bool }` (tracker count is below the role's `maxTrackers`) |
| GET | `/next-notification` | User | — | `DateTime?`: when the user's trackers will next be evaluated. `null` if they have no enabled trackers or channels. |

## Locations & notification types — `/api/v1`

| Method | Path | Auth | Body | Response `data` |
|--------|------|------|------|-----------------|
| GET  | `/location` | User | — | `AppointmentLocationDto[]` sorted by city: `{ id, name, address, addressAdditional?, city, state, postalCode, timezone }` (cached for 10 min) |
| GET  | `/location/states` | User | — | `string[]` of distinct states, sorted |
| POST | `/location` | Admin | `AppointmentLocationDto` | 201 with the location echoed back. Locations normally come from the seeder. |
| GET  | `/notification-types` | User | — | `{ id, name, description, type: "Soonest" \| "Weekends" }[]` |

## Trackers — `/api/v1`

A tracker is *(location, notification type, cut-off date, enabled)* for one user. A user can have
only one tracker per location + type, and at most their role's `maxTrackers`.

| Method | Path | Auth | Body | Response `data` |
|--------|------|------|------|-----------------|
| GET    | `/tracked-locations` | User | — | `TrackedLocationForUserDto[]`: `{ id, location, enabled, notificationType, cutOffDate, lastSeenEarliestAppointment? }` |
| GET    | `/tracked-locations/{id}` | User | — | `TrackedLocationForUserDto` (403 if it isn't yours) |
| POST   | `/track-location` | User | `{ locationId, notificationTypeId, enabled, cutOffDate: "YYYY-MM-DD" }` | 201, new tracker id. 409 `TrackerForLocationAndTypeExists` on a duplicate. Going over the role limit currently returns a generic 500. Also makes sure the location is being polled. |
| PUT    | `/track-location` | User | `{ id, locationId, notificationTypeId, enabled, cutOffDate }` | Tracker id |
| DELETE | `/track-location/{locationTrackerId}` | User | — | Deleted id |
| DELETE | `/track-location` | User | — | `null`. Deletes **all** of the caller's trackers. |

## Notification settings — `/api/v1/notification-settings`

| Method | Path | Auth | Body | Response `data` |
|--------|------|------|------|-----------------|
| GET  | `/` | User | — | `{ discordSettings?, emailSettings? }` |
| GET  | `/check` | User | — | `{ isAnyNotificationsEnabled: bool }` |
| GET  | `/discord` | User | — | `{ id, enabled, webhookUrl, maxNotificationsPerDay? }` or `null` |
| POST | `/discord` | User | `{ enabled, webhookUrl, maxNotificationsPerDay? }` | An id. Only for the user's first Discord settings. |
| PUT  | `/discord` | User | `{ id, enabled, webhookUrl, maxNotificationsPerDay? }` | An id |
| POST | `/discord/test` | User | `{ webhookUrl }` | `null`. Sends a test embed. |
| GET/POST/PUT | `/email` | User | `{ id?, enabled, maxNotificationsPerDay? }` | **503 `NotAvailable`.** Email alerts are switched off. |
| POST | `/email/test` | User | — | **503 `NotAvailable`** |

`webhookUrl` must start with `https://discord.com/api/webhooks/`. `maxNotificationsPerDay`, if set,
must be ≥ 1.

## Subscription — `/api/v1`

| Method | Path | Auth | Body | Response `data` |
|--------|------|------|------|-----------------|
| GET   | `/plans` | — | — | `PlanOptionDto[]` sorted by price: `{ id, name, description, priceId, price (minor units), priceFormatted, currency, features[], frequency: 1=Monthly \| 2=Weekly }` |
| POST  | `/subscribe` | User | `{ priceId, successUrl, cancelUrl }` | Stripe Checkout URL (string). The URLs must share scheme, host and port with an entry in `Allowed_Origins`. |
| POST  | `/manage-subscription` | User | `{ returnUrl }` | Stripe Billing Portal URL (string). Requires an existing Stripe customer. |
| PATCH | `/validate-subscription` | User | — | `bool`. Checks Stripe directly and upgrades the role to `Subscriber` if active. Call it after Checkout redirects back, so the UI doesn't have to wait for the webhook. |
| GET   | `/subscription` | User | — | `{ activeBilledSubscription, planName, planPrice, currency, planInterval, isEnding, nextPaymentDate?, cardBrand?, cardLast4Digits? }` |

## Admin — `/api/v1/admin` (role `Admin`)

| Method | Path | Body | Response `data` |
|--------|------|------|-----------------|
| GET    | `/users` | — | `UserDtoForAdmin[]` (excludes the caller) |
| GET    | `/roles` | — | `RoleDto[]` |
| DELETE | `/user/{userId}` | — | `null`. Removes only the user's **profile**. The Identity user, trackers and Stripe subscription remain. |
| POST   | `/pricing` | `{ name, description, priceId, features: "comma,separated" }` | New plan id |
| PUT    | `/pricing` | `{ id, name, description, priceId, features }` | `null` |
| DELETE | `/pricing/{id}` | — | `null` |
| POST   | `/grant-subscription` | `{ userId, priceId }` | `null`. Creates a Stripe subscription with the admin-grant coupon. |
| POST   | `/downgrade-to-free/{userId}` | — | `null`. Cancels the Stripe subscription and sets role `Free`. |
| POST   | `/sync-subscription-role/{userId}` | — | `{ userId, isActive }` |
| POST   | `/sync-subscription-roles` | — | `{ totalUsers, activeSubscriptions, freeUsers }` |

## Webhooks & infrastructure

| Method | Path | Auth | Notes |
|--------|------|------|-------|
| POST | `/webhook/v1/payment-success` | Stripe signature (`Stripe-Signature` header) | Receives **all** subscribed Stripe events, not just payment success. Bodies over 100 KB are rejected. Returns 500 on failure so Stripe retries. |
| GET  | `/health` | — | ASP.NET Core health check (`Healthy`) |
| GET  | `/swagger/v1/swagger.json` | — | Development only |
