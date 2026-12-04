# Auth & Billing

Identity, API keys, OAuth and billing all live on `terrascale.tech`. The same origin serves the web console, the API and the OAuth/OIDC issuer, so there is one session and one base URL.

## Credentials

Every authenticated request carries one token, checked in this order:

1. `Authorization: Bearer <token>` header
2. `ts_session` cookie

| Token | Prefix | Issued by | Scope |
| --- | --- | --- | --- |
| Session | `ts_sess_` | `/auth/register`, `/auth/login`, social or OAuth sign-in | Every project the user owns |
| API key | `ts_key_` | `POST /projects/{projectId}/keys` | Exactly one project, limited by its [scopes](#scopes) |

Missing, expired or invalid tokens return `401 unauthorized`. Some routes refuse API keys outright:

| Routes | API key response |
| --- | --- |
| `GET`, `PATCH` and `DELETE /projects/{projectId}`, every `/projects/{projectId}/keys` and `/projects/{projectId}/oauth/clients` route | `403 owner_session_required` |
| `POST /projects`, `/auth/password`, `/auth/sessions`, `/auth/logout-all`, `PATCH` and `DELETE /auth/me`, `/billing/subscription`, `/billing/usage`, `/billing/checkout`, `/billing/portal` | `403 forbidden` |

Only the project owner's session passes there, so a leaked API key can never mint more keys, rename or delete its project, or touch billing.

## Email and password

### Register

`POST /auth/register` returns `201` and sets the session cookie.

```json
{ "email": "ada@example.com", "password": "correct-horse-battery", "name": "Ada" }
```

```json
{
  "token": "ts_sess_...",
  "user": { "id": "01JF...", "email": "ada@example.com", "name": "Ada", "createdAt": "2026-12-03T10:00:00+00:00" }
}
```

Emails must contain `@`, passwords need at least 8 characters.

### Login

`POST /auth/login` returns `200` with the same `AuthResponse`, or `401 invalid_credentials`.

```json
{ "email": "ada@example.com", "password": "correct-horse-battery" }
```

### Session cookie

Register and login set:

```
Set-Cookie: ts_session=ts_sess_...; Path=/; Max-Age=2592000; HttpOnly; SameSite=Lax; Secure
```

The cookie is HTTP-only, so page scripts never see the token. It lives for 30 days and is `Secure` over HTTPS. Browser apps on `terrascale.tech` call the API with `credentials: 'include'`; servers and CLIs use the Bearer header.

### Current user and logout

`GET /auth/me` returns `UserInfo`. `POST /auth/logout` revokes the session server side, clears the cookie and returns `{ "signedOut": true }`.

## Account lifecycle

These routes need the user's own session.

| Method | Route | Body | Response |
| --- | --- | --- | --- |
| `PATCH` | `/auth/me` | `{ "name": "Ada Lovelace" }` | `UserInfo` |
| `POST` | `/auth/password` | `{ "currentPassword": "...", "newPassword": "..." }` | `{ "changed": true, "revokedSessions": 2 }` |
| `GET` | `/auth/sessions` | | `{ "items": SessionInfo[] }` |
| `DELETE` | `/auth/sessions/{sessionId}` | | `{ "id": "...", "deleted": true }` |
| `POST` | `/auth/logout-all` | | `{ "revoked": 3 }` |
| `DELETE` | `/auth/me` | | `{ "id": "...", "deletedProjects": 2, "deleted": true }` |

- **Profile**: `name` is 1 to 120 characters without control characters.
- **Password**: `newPassword` is 8 to 256 characters. A wrong `currentPassword` returns `403 invalid_credentials`; accounts created through social sign-in have no password and get `400 validation_error`. Every other session is revoked; the session that made the request stays signed in. Under heavy load the server may answer `503 auth_busy` with `Retry-After`.
- **Sessions**: `SessionInfo` is `{ "id", "createdAt", "expiresAt", "current" }`. `current` marks the session making the request. An unknown id returns `404 session_not_found`.
- **Sign out everywhere**: `logout-all` revokes every session, including the current one, and clears the cookie.
- **Delete account**: deletes every project the user owns (with their databases, files and keys), then the user, and clears the cookie. A database that is busy at that moment returns `409 database_busy`; retry the request.

Open realtime streams that authenticated with a revoked session end with a [`revoked`](/realtime#stream-endings) event.

### Social login

When `TS_GOOGLE_CLIENT_ID`/`TS_GOOGLE_CLIENT_SECRET` or `TS_GITHUB_CLIENT_ID`/`TS_GITHUB_CLIENT_SECRET` are set, `/login` and `/register` offer Google and GitHub through `/auth/social/{provider}/start`. A social sign-in creates or links the TerraScale user by verified email and issues the same `ts_session` cookie.

To start social sign-in from your own page, link to `/auth/social/{provider}/start?next=/app` (`google` or `github`). `next` (or `returnUrl`) must be a relative path starting with a single `/`, otherwise the route returns `400 invalid_return_url`. Both SDKs build this URL for you with `SocialStartUrl` / `socialStartUrl`.

### Rate limits

Sign-in routes (`/auth/login`, `/auth/register`, `/auth/social/*`, `/oauth/authorize`, `/oauth/consent`, `/oauth/token`) are limited per client IP to `TS_AUTH_RATE_LIMIT_PER_MINUTE` requests per minute (default 60). Excess requests return `429 rate_limited` with `Retry-After`.

## Projects

| Method | Route | Body | Response |
| --- | --- | --- | --- |
| `POST` | `/projects` | `{ "name": "blog" }` | `201` `ProjectInfo` |
| `GET` | `/projects?limit=&cursor=` | | `{ "items": ProjectInfo[], "nextCursor": "..." }` |
| `GET` | `/projects/{projectId}` | | `ProjectInfo` |
| `PATCH` | `/projects/{projectId}` | `{ "name": "journal" }` | `ProjectInfo` |
| `DELETE` | `/projects/{projectId}` | | `{ "id": "...", "deleted": true }` |

```json
{ "id": "01JF...", "name": "blog", "ownerId": "01JF...", "createdAt": "2026-12-03T10:00:05+00:00" }
```

Project names match `^[a-z][a-z0-9_]{0,62}$`. Only the owner can reach a project; other users get `403 forbidden`. Renaming to a name the owner already uses returns `409 conflict`. With an API key, `GET /projects` lists only the key's project.

### Cursor pagination

`GET /projects`, `/projects/{projectId}/keys`, `/projects/{projectId}/databases`, `/projects/{projectId}/buckets`, `.../buckets/{bucket}/objects` and `/projects/{projectId}/oauth/clients` share one scheme:

| Query | Default | Notes |
| --- | --- | --- |
| `limit` | `1000` | `1` to `1000` |
| `cursor` | | The previous response's `nextCursor` |

`nextCursor` is present only when another page exists. Cursors are opaque; anything malformed returns `400 validation_error`.

## API keys

| Method | Route | Body | Response |
| --- | --- | --- | --- |
| `POST` | `/projects/{projectId}/keys` | `{ "name": "backend", "scopes"?: [...], "expiresAt"?: "..." }` | `201` `CreatedApiKeyResponse` |
| `GET` | `/projects/{projectId}/keys?limit=&cursor=` | | `{ "items": ApiKeyInfo[], "nextCursor": "..." }` |
| `POST` | `/projects/{projectId}/keys/{keyId}/rotate` | | `CreatedApiKeyResponse` with a new `secret` |
| `DELETE` | `/projects/{projectId}/keys/{keyId}` | | `{ "id": "...", "deleted": true }` |

```json
{
  "name": "dashboard-reader",
  "scopes": ["read"],
  "expiresAt": "2027-06-30T00:00:00Z"
}
```

```json
{
  "key": {
    "id": "01JFKEY...",
    "projectId": "01JFPROJ...",
    "name": "dashboard-reader",
    "prefix": "ts_key_3f9a1c2",
    "createdAt": "2026-12-03T10:00:06+00:00",
    "scopes": ["read"],
    "expiresAt": "2027-06-30T00:00:00+00:00"
  },
  "secret": "ts_key_3f9a1c2..."
}
```

- The full `secret` is returned once. TerraScale stores only a keyed hash.
- `prefix` identifies the key in listings and logs. `lastUsedAt` appears once the key has authenticated. Fields without a value are omitted.
- `expiresAt` must be in the future. After it passes, the key returns `401 unauthorized`.
- **Rotate** replaces the secret in place: the key keeps its id, name, scopes and expiry, the old secret stops working on the next request, and the new one is returned once.
- Revoking a key takes effect on the next request and ends its realtime streams.

### Scopes

Omit `scopes` for a full-access key. Otherwise list one or more of `read`, `write` and `admin`; they combine, so a key that must read and write lists both. Using a key outside its scopes returns `403 insufficient_scope`.

| Scope | Allows |
| --- | --- |
| `read` | Every `GET` and `HEAD` in the project (except the admin areas below), plus `query`, `search`, `aggregate` and realtime `events` |
| `write` | Document create, update, upsert and delete, transactions, and object upload and delete |
| `admin` | Everything else: databases, collections, fields, indexes, relations, bulk updates and deletes, buckets, hydrate and evict, and every backup and webhook route, including reads |

An API key belongs to exactly one project. Using it on another project's routes returns `403 forbidden`. Databases, collections, documents, buckets, backups, webhooks and analytics are all reached through `/projects/{projectId}/...`, so the check covers every resource.

## OAuth / OIDC

`terrascale.tech` is an OpenID Connect provider, so your apps can offer "Sign in with TerraScale". Clients discover every endpoint from the metadata document.

| Route | Purpose |
| --- | --- |
| `GET /.well-known/openid-configuration` | Issuer metadata |
| `GET /.well-known/jwks.json` | Public keys for ID token verification |
| `GET /oauth/authorize` | Starts the Authorization Code flow |
| `GET /oauth/consent`, `POST /oauth/consent` | Consent screen and the user's `approve` or `deny` decision |
| `POST /oauth/token` | `authorization_code` and `refresh_token` grants |
| `GET /oauth/userinfo` | Claims for an access token. A token without the `openid` scope gets `403 insufficient_scope` |
| `POST /oauth/revoke` | RFC 7009 token revocation |

Supported scopes are `openid`, `profile`, `email` and `offline_access`. Access tokens last 1 hour, refresh tokens 30 days and authorization codes 10 minutes. Clients authenticate with `none` (public clients with PKCE `S256`), `client_secret_basic` or `client_secret_post`.

### Register an OAuth client

| Method | Route | Body | Response |
| --- | --- | --- | --- |
| `POST` | `/projects/{projectId}/oauth/clients` | `{ "name", "redirectUris", "scopes"?, "isPublic"? }` | `201` `CreatedOAuthClientResponse` |
| `GET` | `/projects/{projectId}/oauth/clients?limit=&cursor=` | | `{ "items": OAuthClientInfo[], "nextCursor": "..." }` |
| `PATCH` | `/projects/{projectId}/oauth/clients/{clientId}` | `{ "name"?, "redirectUris"? }` | `OAuthClientInfo` |
| `POST` | `/projects/{projectId}/oauth/clients/{clientId}/rotate-secret` | | `CreatedOAuthClientResponse` with a new `clientSecret` |
| `DELETE` | `/projects/{projectId}/oauth/clients/{clientId}` | | `{ "id": "...", "deleted": true }` |

Confidential clients (`"isPublic": false`) receive a `clientSecret` once. Redirect URIs must match exactly. Rotating the secret of a public client returns `400 public_client`; an unknown client returns `404 oauth_client_not_found`.

### Flow

1. Generate a random `code_verifier` and its SHA-256 `code_challenge`.
2. Redirect the user to `/oauth/authorize` with `response_type=code`, `client_id`, `redirect_uri`, `scope=openid profile email`, `state`, `code_challenge` and `code_challenge_method=S256`.
3. A signed-out user is sent to `/login` first. TerraScale then shows `/oauth/consent`, where the user approves or denies your app.
4. On approval the user returns to `redirect_uri` with `code` and `state`. On denial, with `error=access_denied`.
5. Exchange the code at `/oauth/token` with `grant_type=authorization_code`, `code`, `redirect_uri`, `client_id` and `code_verifier`.
6. Verify the ID token signature against `jwks_uri` and check `iss`, `aud` and `exp`.
7. Refresh with `grant_type=refresh_token` when you requested `offline_access`.

### Revoke tokens

`POST /oauth/revoke` takes `token`, optional `token_type_hint` (`access_token` or `refresh_token`) and the client's credentials, as a form or JSON body. Refresh tokens (`ts_rt_...`) are revoked immediately. Access tokens are short-lived JWTs and are not tracked, so revoking one returns success and the token stays valid until it expires. The response is always `{ "revoked": true }` for a valid client, including for unknown tokens, as RFC 7009 requires.

```sh
curl -s https://terrascale.tech/.well-known/openid-configuration
curl -s https://terrascale.tech/.well-known/jwks.json
```

## Billing

Billing runs on Stripe and is attached to your TerraScale account. Card details are handled by Stripe and never touch TerraScale servers.

### Plans

| Plan | `slug` | Price | Projects | Databases per project | Buckets per project | Storage | Requests per month |
| --- | --- | --- | --- | --- | --- | --- | --- |
| Free | `free` | $0 | 3 | 3 | 3 | 1 GiB | 100,000 |
| Pro | `pro` | $29/mo | 20 | 20 | 20 | 50 GiB | 5,000,000 |
| Scale | `scale` | $99/mo | 100 | 100 | 100 | 500 GiB | 50,000,000 |

Going over a limit returns `402 plan_limit_exceeded`. See [Quotas](#quotas) for exactly what is counted. `GET /billing/plans` is public, so pricing pages can render it directly:

```sh
curl -s https://terrascale.tech/billing/plans
```

```json
{
  "items": [
    {
      "id": "01JF...",
      "slug": "scale",
      "name": "Scale",
      "monthlyPriceCents": 9900,
      "currency": "usd",
      "stripePriceId": "price_...",
      "limits": {
        "maxProjects": 100,
        "maxDatabasesPerProject": 100,
        "maxBucketsPerProject": 100,
        "maxStorageBytes": 536870912000,
        "maxMonthlyRequests": 50000000
      }
    }
  ]
}
```

### Routes

| Method | Route | Body | Response |
| --- | --- | --- | --- |
| `GET` | `/billing/plans` | | `{ "items": PlanInfo[] }` |
| `GET` | `/billing/subscription` | | `SubscriptionInfo` with `planSlug`, `status`, `currentPeriodEnd`, `cancelAtPeriodEnd` and `limits` |
| `POST` | `/billing/checkout` | `{ "planSlug": "scale", "successUrl": "...", "cancelUrl": "..." }` | `{ "sessionId": "...", "url": "https://checkout.stripe.com/..." }` |
| `POST` | `/billing/portal` | `{ "returnUrl": "..." }` | `{ "url": "https://billing.stripe.com/..." }` |
| `GET` | `/billing/usage` | | `AccountUsage` across every project the user owns |
| `GET` | `/projects/{projectId}/usage` | | `ProjectUsage` |
| `POST` | `/billing/webhook` | Stripe event | Stripe webhook receiver |

- **Checkout** opens a Stripe Checkout session. The plan activates as soon as Stripe confirms payment.
- **Portal** opens the Stripe Customer Portal for payment methods, invoices, plan changes and cancellation.
- **Project usage** reports `databasesCount`, `bucketsCount`, `objectsCount`, `apiKeysCount`, `monthlyRequests` and `storageBytes` (split into `databaseBytes`, `backupBytes` and `objectBytes`) for the current `period`, plus `planSlug`, `effectivePlanSlug`, `subscriptionStatus` and the effective plan's `limits`.
- **Account usage** (`GET /billing/usage`, session only) returns the same totals summed over the account, plus `projectsCount`, and one `ProjectUsage` per project in `items`.

`planSlug` is the subscribed plan. `effectivePlanSlug` is the plan whose limits are enforced: a paid plan only while `subscriptionStatus` is `active` or `trialing`, otherwise `free`.

Plan changes fire the `billing.updated` [webhook](/webhooks). Without `TS_STRIPE_SECRET_KEY`, checkout and portal return `billing_not_configured`.

### Quotas

Limits come from the effective plan and are enforced on the server:

| Limit | Checked when | Counted |
| --- | --- | --- |
| `maxProjects` | `POST /projects` | Projects the user owns |
| `maxDatabasesPerProject` | `POST .../databases` | Databases in the project |
| `maxBucketsPerProject` | `POST .../buckets` | Buckets in the project |
| `maxStorageBytes` | Every object upload | Database files, backups and objects across all of the owner's projects, plus uploads in flight |
| `maxMonthlyRequests` | Every authenticated `/projects/{projectId}/...` request except `DELETE` and `/usage` | Requests to that project in the current calendar month |

Every limit answers `402 plan_limit_exceeded` with the plan, limit and current use in `message`. `DELETE` requests stay open so you can always free space. Storage is checked on upload only; database writes and backups are not blocked, but their bytes count toward the next upload. The request counter is cached for about 20 seconds, so it can overshoot slightly.
