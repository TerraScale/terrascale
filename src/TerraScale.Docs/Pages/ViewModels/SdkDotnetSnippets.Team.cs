namespace TerraScale.Docs.Pages.ViewModels;

internal static partial class SdkDotnetSnippets
{
    public const string S08 = """
        static T? Report<T>(ApiFailure error) where T : class
        {
            Console.Error.WriteLine($"{error.Code}: {error.Message}");
            return null;
        }

        var registered = await client.Auth.RegisterAsync("ada@example.com", "correct-horse-battery", "Ada");
        var sessionToken = registered switch
        {
            AuthResponse auth => auth.Token,
            ApiFailure failure => Report<string>(failure),
        };
        if (sessionToken is null) return;
        using var session = client.WithToken(sessionToken);

        var newProjectId = await session.Projects.CreateAsync("blog") switch
        {
            ProjectInfo created => created.Id,
            ApiFailure failure => Report<string>(failure),
        };
        if (newProjectId is null) return;
        var key = await session.Projects.CreateApiKeyAsync(newProjectId, "backend") switch
        {
            CreatedApiKeyResponse created => created,
            ApiFailure failure => Report<CreatedApiKeyResponse>(failure),
        };
        if (key is null) return;
        Console.WriteLine(key.Key.Id);

        Console.WriteLine(await session.Projects.CreateDatabaseAsync(newProjectId, "main") switch
        {
            DatabaseInfo database => database.Name,
            ApiFailure failure => failure.Message,
        });
        """;

    public const string S09 = """
        Console.WriteLine(await client.Auth.LoginAsync("ada@example.com", "correct-horse-battery") switch
        {
            AuthResponse auth => auth.User.Id,
            MfaChallengeRequired => "Complete the second factor to sign in.",
            ApiFailure failure => failure.Message,
        });
        """;

    public const string S10 = """
        Console.WriteLine(await session.Auth.UpdateMeAsync("Ada Lovelace") switch
        {
            UserInfo updated => updated.Name,
            ApiFailure failure => failure.Message,
        });

        var sessions = await session.Auth.ListSessionsAsync() switch
        {
            IReadOnlyList<AccountSession> items => items,
            ApiFailure failure => Report<IReadOnlyList<AccountSession>>(failure),
        };
        if (sessions is null) return;
        Console.WriteLine($"{sessions.Count} active sessions");

        Console.WriteLine(client.Auth.SocialStartUrl(SocialProviders.GitHub, next: "/app") switch
        {
            Uri start => start.AbsoluteUri,
            ApiFailure failure => failure.Message,
        });
        """;

    public const string S11 = """
        Console.WriteLine(await session.Projects.UpdateProjectAsync(newProjectId, "blog_prod") switch
        {
            ProjectInfo updated => updated.Name,
            ApiFailure failure => failure.Message,
        });

        var reader = await session.Projects.CreateApiKeyAsync(
            newProjectId,
            "analytics-reader",
            [ApiKeyScopes.Read],
            expiresAt: TimeProvider.System.GetUtcNow().AddDays(30)) switch
        {
            CreatedApiKeyResponse created => created,
            ApiFailure failure => Report<CreatedApiKeyResponse>(failure),
        };
        if (reader is null) return;

        var rotated = await session.Projects.RotateApiKeyAsync(newProjectId, reader.Key.Id) switch
        {
            CreatedApiKeyResponse created => created,
            ApiFailure failure => Report<CreatedApiKeyResponse>(failure),
        };
        if (rotated is null) return;
        Console.WriteLine(rotated.Key.Id);
        """;

    public const string TeamInvite = """
        var invite = await session.Projects.InviteMemberAsync(newProjectId, "grace@example.com", ProjectRoles.Viewer) switch
        {
            CreatedProjectInviteResponse created => created,
            ApiFailure failure => Report<CreatedProjectInviteResponse>(failure),
        };
        if (invite is null) return;
        """;

    public const string Team = """
        using var grace = client.WithToken(graceSessionToken);
        var joined = await grace.Projects.AcceptInviteAsync(invite.Token) switch
        {
            AcceptedProjectInviteResponse accepted => accepted,
            ApiFailure failure => Report<AcceptedProjectInviteResponse>(failure),
        };
        if (joined is null) return;

        var graceId = await grace.Auth.GetCurrentUserAsync() switch
        {
            UserInfo user => user.Id,
            ApiFailure failure => Report<string>(failure),
        };
        if (graceId is null) return;

        Console.WriteLine(await session.Projects.UpdateMemberRoleAsync(joined.ProjectId, graceId, ProjectRoles.Member) switch
        {
            ProjectMemberRoleResponse updated => updated.Role,
            ApiFailure failure => failure.Message,
        });

        Console.WriteLine(await session.Projects.ListAuditLogsAsync(newProjectId, new PageOptions(50), action: "member.joined") switch
        {
            ItemPage<AuditLogEntry> page => string.Join('\n', page.Items.Select(e => $"{e.CreatedAt:u} {e.ActorId} {e.Action} {e.TargetId}")),
            ApiFailure failure => failure.Message,
        });
        """;

    public const string LoginPage = """
        var loginPage = session.Auth.LoginPage(newProjectId);
        var current = await loginPage.GetAsync() switch
        {
            LoginPageSettings settings => settings,
            ApiFailure failure => Report<LoginPageSettings>(failure),
        };
        if (current is null) return;

        var branding = current.Branding with
        {
            BrandName = "Acme Notes",
            Accent = "teal",
            Theme = "light",
            Layout = "split",
            Heading = "Welcome back",
            AsideTitle = "Your notes, everywhere.",
        };
        Console.WriteLine(await loginPage.UpdateAsync(branding, current.Methods) switch
        {
            LoginPageSettings saved => $"customized={saved.Customized} methods={string.Join(',', saved.AvailableMethods)}",
            ApiFailure failure => failure.Message,
        });

        Console.WriteLine(await loginPage.ResetAsync() switch
        {
            LoginPageSettings reset => $"customized={reset.Customized}",
            ApiFailure failure => failure.Message,
        });
        """;
}
