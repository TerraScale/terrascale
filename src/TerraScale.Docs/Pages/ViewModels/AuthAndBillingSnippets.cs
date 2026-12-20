namespace TerraScale.Docs.Pages.ViewModels;

internal static class AuthAndBillingSnippets
{
    public const string Features = """
        curl -fsS -H "Authorization: Bearer $TS_READ_KEY" \
          "https://terrascale.tech/projects/$PROJECT_ID/auth/features/exports?tenantId=org_42"
        """;

    public const string LoginPageJson = """
        {
          "projectId": "01JF...",
          "customized": true,
          "branding": {
            "brandName": "Practice Club",
            "logoUrl": "https://cdn.example.com/logo.svg",
            "accent": "teal",
            "theme": "dark",
            "layout": "split",
            "heading": "Welcome back",
            "subtitle": "Sign in to book your next session.",
            "asideTitle": "Train with your club",
            "asideBody": "Schedules, payments and results in one place.",
            "termsUrl": "https://example.com/terms",
            "privacyUrl": "https://example.com/privacy"
          },
          "methods": { "password": true, "emailCode": false, "magicLink": false, "passkey": false, "google": false, "gitHub": false },
          "availableMethods": ["password"],
          "updatedAt": "2026-12-13T10:00:00+00:00"
        }
        """;

    public const string LoginPageDotnet = """
        var page = client.Auth.LoginPage(projectId);

        var saved = await page.UpdateAsync(
            new LoginPageBranding(
                BrandName: "Practice Club",
                LogoUrl: "https://cdn.example.com/logo.svg",
                Accent: "teal",
                Theme: "dark",
                Layout: "split",
                Heading: "Welcome back",
                Subtitle: "Sign in to book your next session.",
                AsideTitle: "Train with your club",
                AsideBody: "Schedules, payments and results in one place.",
                TermsUrl: "https://example.com/terms",
                PrivacyUrl: "https://example.com/privacy"),
            new LoginPageMethods(Password: true, EmailCode: false, MagicLink: false, Passkey: false, Google: false, GitHub: false));

        Console.WriteLine(saved switch
        {
            LoginPageSettings settings => $"Customized: {settings.Customized}",
            ApiFailure failure => failure.Message,
        });

        var current = await page.GetAsync();
        var reset = await page.ResetAsync();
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
              "slug": "hobby",
              "name": "Hobby",
              "monthlyPriceCents": 300,
              "currency": "usd",
              "stripePriceId": "price_...",
              "limits": {
                "maxProjects": 4,
                "maxDatabasesPerProject": 10,
                "maxBucketsPerProject": 10,
                "maxStorageBytes": 10737418240,
                "maxMonthlyRequests": 10000000,
                "maxRegionsPerDatabase": 1
              }
            }
          ]
        }
        """;

    public const string RemovalResponseJson = """
        {
          "removed": true,
          "userId": "01JFUSER...",
          "createdCredentials": { "apiKeys": 2, "webhooks": 1, "oAuthClients": 0 },
          "revokedCredentials": { "apiKeys": 1, "webhooks": 1, "oAuthClients": 0 },
          "revoked": [
            { "kind": "api_key", "id": "01JFKEY1...", "name": "ci-deploy" },
            { "kind": "webhook", "id": "01JFHOOK...", "name": "indexer" }
          ],
          "kept": [
            { "kind": "api_key", "id": "01JFKEY2...", "name": "prod-reader" }
          ]
        }
        """;

    public const string AppSignInAspNet = """
        builder.Services.AddAuthentication(options =>
            {
                options.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
                options.DefaultChallengeScheme = OpenIdConnectDefaults.AuthenticationScheme;
            })
            .AddCookie()
            .AddOpenIdConnect(options =>
            {
                options.Authority = "https://shop-0a1b2c3d.example.app/_auth";
                options.ClientId = builder.Configuration["Oidc:ClientId"];
                options.ClientSecret = builder.Configuration["Oidc:ClientSecret"];
                options.ResponseType = "code";
                options.ResponseMode = "query";
                options.UsePkce = true;
                options.Scope.Clear();
                options.Scope.Add("openid");
                options.Scope.Add("profile");
                options.Scope.Add("email");
                options.MapInboundClaims = false;
                options.GetClaimsFromUserInfoEndpoint = true;
                options.SaveTokens = true;
            });

        await context.ChallengeAsync(
            OpenIdConnectDefaults.AuthenticationScheme,
            new OpenIdConnectChallengeProperties { Prompt = "login", MaxAge = TimeSpan.Zero, RedirectUri = "/settings/security" });
        """;

    public const string AppSignInDotnet = """
        var apps = client.AppAuth(projectId, "shop");

        var created = await apps.CreateClientAsync("Back office", ["https://admin.example.com/signin-oidc"]);
        if (created is AppAuthClientCredentials credentials)
        {
            Console.WriteLine($"{credentials.Client.Issuer} {credentials.Client.Id}");
        }

        var page = await apps.ListUsersAsync(limit: 50);
        var disabled = await apps.DisableUserAsync(userId);
        var signedOut = await apps.RevokeUserSessionsAsync(userId);
        if (await apps.GetUserSessionAsync(userId, sid) is AppUserSession { Active: false })
        {
            Console.WriteLine("The hosted session ended; sign the person out locally.");
        }

        var issuer = new AppAuthIssuerClient(new Uri("https://shop-0a1b2c3d.example.app/_auth"), clientId, clientSecret);
        var userInfo = await issuer.GetUserInfoAsync(accessToken);
        var renewed = await issuer.RefreshAsync(refreshToken);
        var revoked = await issuer.RevokeAsync(accessToken);
        """;
}
