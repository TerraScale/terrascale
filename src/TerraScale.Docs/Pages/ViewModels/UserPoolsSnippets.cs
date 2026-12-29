namespace TerraScale.Docs.Pages.ViewModels;

internal static class UserPoolsSnippets
{
    public const string SignIn = """
        client, err := terrascale.NewClient(terrascale.ClientOptions{URL: "https://terrascale.tech", APIKey: os.Getenv("TS_AUTH_KEY")})
        pool := client.UserPool(projectID, "shop")

        result, err := pool.SignIn(ctx, terrascale.PoolSignIn{
            Identifier: form.Email,
            Password:   form.Password,
            Client:     &terrascale.PoolClientInfo{IP: visitorIP, UserAgent: r.UserAgent()},
        })
        switch {
        case err != nil:
            showSignInError(w, err)
        case result.Status == terrascale.PoolMFARequired:
            askForCode(w, result.Challenge.Token)
        default:
            setSessionCookies(w, result.Session)
        }
        """;

    public const string Create = """
        curl -s -X PUT "https://terrascale.tech/projects/$PROJECT_ID/user-pools/shop" \
          -H "Authorization: Bearer $TS_ADMIN_KEY" -H "Content-Type: application/json" \
          -d '{
            "displayName": "Shop",
            "requireVerifiedEmail": true,
            "passkeys": { "rpId": "shop.example.com", "rpName": "Shop", "origins": ["https://shop.example.com"] },
            "redirectUris": ["https://shop.example.com/auth/google"],
            "providers": { "google": { "clientId": "...", "clientSecret": "..." } }
          }'
        """;

    public const string Verify = """
        verifier, err := pool.NewVerifier(ctx, terrascale.PoolVerifierOptions{
            OnRevoked: func(r terrascale.PoolRevocation) { closeSockets(r.SessionID) },
        })
        defer verifier.Close()

        claims, err := verifier.Verify(r.Context(), accessToken)
        if err != nil {
            http.Error(w, "sign in again", http.StatusUnauthorized)
            return
        }
        userID := claims.UserID
        """;

    public const string Reset = """
        delivery, err := pool.StartPasswordReset(ctx, form.Email, client)
        if err == nil && delivery != nil {
            err = mailer.Send(delivery.To, "Reset your password", "https://shop.example.com/reset#"+delivery.Token)
        }
        showText(w, "If this address has an account, you get an email.")

        user, err := pool.ResetPassword(ctx, terrascale.PoolPasswordReset{Token: form.Token, NewPassword: form.NewPassword, Client: client})
        """;

    public const string VerifyEmail = """
        user, err := pool.VerifyEmail(ctx, terrascale.PoolEmailVerification{
            Token:       form.Token,
            AccessToken: sessionCookie(r),
            Password:    form.Password,
        })
        var failure *terrascale.SdkError
        if errors.As(err, &failure) && failure.Code == terrascale.CodeAccountProofRequired {
            askForPassword(w, form.Token)
        }
        """;

    public const string Import = """
        result, err := pool.Import(ctx, []terrascale.PoolImportUser{{
            ID:                 old.ID,
            Email:              old.Email,
            EmailVerified:      old.EmailConfirmed,
            PasswordHash:       old.PasswordHash,
            TOTPSecret:         old.AuthenticatorKey,
            RecoveryCodeHashes: old.RecoveryCodeSHA256,
        }}, terrascale.PoolImportOptions{})
        for _, row := range result.Rows {
            if row.Code != "" {
                log.Printf("user %d: %s, %s: %s", row.Index, row.Status, row.Code, row.Message)
            }
        }
        """;
}
