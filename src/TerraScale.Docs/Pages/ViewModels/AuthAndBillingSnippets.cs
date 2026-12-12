namespace TerraScale.Docs.Pages.ViewModels;

internal static class AuthAndBillingSnippets
{
    public const string Features = """
        curl -fsS -H "Authorization: Bearer $TS_READ_KEY" \
          "https://terrascale.tech/projects/$PROJECT_ID/auth/features/exports?tenantId=org_42"
        """;

    public const string S01 = """
        { "email": "ada@example.com", "password": "correct-horse-battery", "name": "Ada" }
        """;

    public const string S02 = """
        {
          "token": "ts_sess_...",
          "user": { "id": "01JF...", "email": "ada@example.com", "name": "Ada", "createdAt": "2026-12-03T10:00:00+00:00", "emailVerified": false }
        }
        """;

    public const string S03 = """
        { "email": "ada@example.com", "password": "correct-horse-battery" }
        """;

    public const string S04 = """
        Set-Cookie: ts_session=ts_sess_...; Path=/; Max-Age=2592000; HttpOnly; SameSite=Lax; Secure
        """;

    public const string S05 = """
        { "id": "01JF...", "name": "blog", "ownerId": "01JF...", "createdAt": "2026-12-03T10:00:05+00:00" }
        """;

    public const string S06 = """
        {
          "name": "dashboard-reader",
          "scopes": ["read"],
          "expiresAt": "2027-06-30T00:00:00Z"
        }
        """;

    public const string S07 = """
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
        """;

    public const string S08 = """
        curl -fsS "$TS_URL/oauth/revoke" \
          --data-urlencode "client_id=$CLIENT_ID" \
          --data-urlencode "token=$ACCESS_TOKEN" \
          --data-urlencode "token_type_hint=access_token"
        """;

    public const string S09 = """
        curl -s https://terrascale.tech/billing/plans
        """;

    public const string S10 = """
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
                "maxMonthlyRequests": 50000000,
                "maxMembersPerProject": 100
              }
            }
          ]
        }
        """;
}
