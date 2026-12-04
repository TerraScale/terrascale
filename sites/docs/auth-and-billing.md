# Auth & Billing

Identity, API keys and billing all live on `terrascale.tech`. The same origin serves the web console, the API and the OAuth/OIDC issuer, so there is one session and one base URL.

## Credentials

Every authenticated request carries one token, checked in this order:

1. `Authorization: Bearer <token>` header
2. `ts_session` cookie

| Token | Prefix | Issued by | Scope |
| --- | --- | --- | --- |
| Session | `ts_sess_` | `/auth/register`, `/auth/login`, OAuth sign-in | Every project the user owns |
| API key | `ts_key_` | `POST /projects/{projectId}/keys` | Exactly one project |

Missing or invalid tokens return `401 unauthorized`.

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

### Current user

`GET /auth/me` returns `UserInfo`:

```json
{ "id": "01JF...", "email": "ada@example.com", "name": "Ada", "createdAt": "2026-12-03T10:00:00+00:00" }
```

### Logout

`POST /auth/logout` revokes the session server side and clears the cookie.

```json
{ "signedOut": true }
```

## OAuth / OIDC

`terrascale.tech` is an OpenID Connect provider. Clients discover every endpoint from the metadata document instead of hard-coding paths.

| Route | Purpose |
| --- | --- |
| `GET /.well-known/openid-configuration` | Issuer metadata: `issuer`, `authorization_endpoint`, `token_endpoint`, `userinfo_endpoint`, `jwks_uri`, supported scopes and grant types |
| `GET /.well-known/jwks.json` | Public signing keys for ID token verification |

Use the Authorization Code flow with PKCE (`S256`). Public clients such as SPAs, mobile apps and CLIs never hold a client secret.

1. Generate a random `code_verifier` and its SHA-256 `code_challenge`.
2. Redirect the user to `authorization_endpoint` with `response_type=code`, `client_id`, `redirect_uri`, `scope=openid profile email`, `state`, `code_challenge` and `code_challenge_method=S256`.
3. The user signs in on `terrascale.tech/login` and is redirected back with `code` and `state`.
4. Exchange the code at `token_endpoint` with `grant_type=authorization_code`, `code`, `redirect_uri`, `client_id` and `code_verifier`.
5. Verify the ID token signature against `jwks_uri` and check `iss`, `aud` and `exp`.

```sh
curl -s https://terrascale.tech/.well-known/openid-configuration
curl -s https://terrascale.tech/.well-known/jwks.json
```

### Social login

`/login` and `/register` offer social providers next to email and password. A social sign-in creates or links the TerraScale user by verified email and issues the same `ts_session` cookie, so the rest of the API behaves identically.

## Projects

| Method | Route | Body | Response |
| --- | --- | --- | --- |
| `POST` | `/projects` | `{ "name": "blog" }` | `201` `ProjectInfo` |
| `GET` | `/projects` | | `{ "items": ProjectInfo[] }` |
| `DELETE` | `/projects/{projectId}` | | `{ "id": "...", "deleted": true }` |

```json
{ "id": "01JF...", "name": "blog", "ownerId": "01JF...", "createdAt": "2026-12-03T10:00:05+00:00" }
```

Project names match `^[a-z][a-z0-9_]{0,62}$`. Only the owner's session can reach a project, other users get `403 forbidden`.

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

- The full `secret` is returned once. TerraScale stores only its hash.
- `prefix` (first 14 characters) identifies the key in listings and logs.
- Revoking a key takes effect on the next request.

### Cross-project isolation

An API key belongs to exactly one project. Using it on any other project's routes returns:

```json
{ "code": "forbidden", "message": "API key does not have access to this project." }
```

with status `403`. Databases, collections, documents, buckets and objects are all reached through `/projects/{projectId}/...`, so the check covers every resource.

## Billing

Billing runs on Stripe and is attached to your TerraScale account.

### Plans

`GET /billing/plans` lists the available plans with their prices and included limits. It is public, so pricing pages can render it directly.

```sh
curl -s https://terrascale.tech/billing/plans
```

### Usage tracking

TerraScale meters usage per project: databases, stored documents, storage bytes across databases and buckets, and API requests. Current usage against plan limits appears in the console at `https://terrascale.tech/app`.

### Checkout and portal

- **Checkout**: choosing a paid plan in the console opens a Stripe Checkout session. The plan activates as soon as Stripe confirms payment.
- **Portal**: the Stripe Customer Portal manages payment methods, invoices, plan changes and cancellation.

Card details are handled by Stripe and never touch TerraScale servers.
