# Auth & Billing

Identity, API keys, OAuth and billing all live on `terrascale.tech`. The same origin serves the web console, the API and the OAuth/OIDC issuer, so there is one session and one base URL.

## Credentials

Every authenticated request carries one token, checked in this order:

1. `Authorization: Bearer <token>` header
2. `ts_session` cookie

| Token | Prefix | Issued by | Scope |
| --- | --- | --- | --- |
| Session | `ts_sess_` | `/auth/register`, `/auth/login`, social or OAuth sign-in | Every project the user owns |
| API key | `ts_key_` | `POST /projects/{projectId}/keys` | Exactly one project |

Missing or invalid tokens return `401 unauthorized`. Creating or deleting projects, managing API keys, managing OAuth clients and starting checkout require a session; API keys get `403 forbidden` there.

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

### Social login

When `TS_GOOGLE_CLIENT_ID`/`TS_GOOGLE_CLIENT_SECRET` or `TS_GITHUB_CLIENT_ID`/`TS_GITHUB_CLIENT_SECRET` are set, `/login` and `/register` offer Google and GitHub through `/auth/social/{provider}/start`. A social sign-in creates or links the TerraScale user by verified email and issues the same `ts_session` cookie.

### Rate limits

Sign-in routes (`/auth/login`, `/auth/register`, `/auth/social/*`, `/oauth/authorize`, `/oauth/consent`, `/oauth/token`) are limited per client IP to `TS_AUTH_RATE_LIMIT_PER_MINUTE` requests per minute (default 60). Excess requests return `429 rate_limited` with `Retry-After`.

## Projects

| Method | Route | Body | Response |
| --- | --- | --- | --- |
| `POST` | `/projects` | `{ "name": "blog" }` | `201` `ProjectInfo` |
| `GET` | `/projects` | | `{ "items": ProjectInfo[] }` |
| `DELETE` | `/projects/{projectId}` | | `{ "id": "...", "deleted": true }` |

```json
{ "id": "01JF...", "name": "blog", "ownerId": "01JF...", "createdAt": "2026-12-03T10:00:05+00:00" }
```

Project names match `^[a-z][a-z0-9_]{0,62}$`. Only the owner can reach a project; other users get `403 forbidden`. With an API key, `GET /projects` lists only the key's project.

## API keys

| Method | Route | Body | Response |
| --- | --- | --- | --- |
| `POST` | `/projects/{projectId}/keys` | `{ "name": "backend" }` | `201` `CreatedApiKeyResponse` |
| `GET` | `/projects/{projectId}/keys` | | `{ "items": ApiKeyInfo[] }` |
| `DELETE` | `/projects/{projectId}/keys/{keyId}` | | `{ "id": "...", "deleted": true }` |

```json
{
  "key": {
    "id": "01JFKEY...",
    "projectId": "01JFPROJ...",
    "name": "backend",
    "prefix": "ts_key_3f9a1c2",
    "createdAt": "2026-12-03T10:00:06+00:00"
  },
  "secret": "ts_key_3f9a1c2..."
}
```

- The full `secret` is returned once. TerraScale stores only a keyed hash.
- `prefix` identifies the key in listings and logs.
- Revoking a key takes effect on the next request.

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
| `GET /oauth/userinfo` | Claims for an access token |

Supported scopes are `openid`, `profile`, `email` and `offline_access`. Access tokens last 1 hour, refresh tokens 30 days and authorization codes 10 minutes. Clients authenticate with `none` (public clients with PKCE `S256`), `client_secret_basic` or `client_secret_post`.

### Register an OAuth client

| Method | Route | Body | Response |
| --- | --- | --- | --- |
| `POST` | `/projects/{projectId}/oauth/clients` | `{ "name", "redirectUris", "scopes"?, "isPublic"? }` | `201` `CreatedOAuthClientResponse` |
| `GET` | `/projects/{projectId}/oauth/clients` | | `{ "items": OAuthClientInfo[] }` |
| `DELETE` | `/projects/{projectId}/oauth/clients/{clientId}` | | `{ "id": "...", "deleted": true }` |

Confidential clients (`"isPublic": false`) receive a `clientSecret` once. Redirect URIs must match exactly.

### Flow

1. Generate a random `code_verifier` and its SHA-256 `code_challenge`.
2. Redirect the user to `/oauth/authorize` with `response_type=code`, `client_id`, `redirect_uri`, `scope=openid profile email`, `state`, `code_challenge` and `code_challenge_method=S256`.
3. A signed-out user is sent to `/login` first. TerraScale then shows `/oauth/consent`, where the user approves or denies your app.
4. On approval the user returns to `redirect_uri` with `code` and `state`. On denial, with `error=access_denied`.
5. Exchange the code at `/oauth/token` with `grant_type=authorization_code`, `code`, `redirect_uri`, `client_id` and `code_verifier`.
6. Verify the ID token signature against `jwks_uri` and check `iss`, `aud` and `exp`.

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

Going over a limit returns `402 plan_limit_exceeded`. `GET /billing/plans` is public, so pricing pages can render it directly:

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
| `GET` | `/projects/{projectId}/usage` | | `ProjectUsage` |
| `POST` | `/billing/webhook` | Stripe event | Stripe webhook receiver |

- **Checkout** opens a Stripe Checkout session. The plan activates as soon as Stripe confirms payment.
- **Portal** opens the Stripe Customer Portal for payment methods, invoices, plan changes and cancellation.
- **Usage** reports `databasesCount`, `bucketsCount`, `objectsCount`, `storageBytes`, `apiKeysCount` and `monthlyRequests` for the current `period` against the plan `limits`.

Plan changes fire the `billing.updated` [webhook](/webhooks). Without `TS_STRIPE_SECRET_KEY`, checkout and portal return `billing_not_configured`.
