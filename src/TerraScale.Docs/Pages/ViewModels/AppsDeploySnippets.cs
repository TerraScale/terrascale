namespace TerraScale.Docs.Pages.ViewModels;

internal static class AppsDeploySnippets
{
    public const string TerraScaleLogin = """
        <a href="/tasks/_auth/terrascale?client_id=CLIENT_ID&amp;page=%2Finbox">Continue with TerraScale</a>
        <form method="post" action="/tasks/_auth/logout">
          <button>Sign out</button>
        </form>
        """;

    public const string DeployCli = """
        ts login
        ts deploy ./my-app --create-only
        ts deploy ./my-app --expected-version "$CURRENT_VERSION"
        ts status my-app
        ts list
        """;

    public const string DomainCli = """
        ts login

        ts domain add '*.example.app' --app my-app --path /
        ts domain list
        ts domain verify "$ROUTE_ID"
        ts domain remove "$ROUTE_ID" --yes
        """;

    public const string RoutesJson = """
        [
          { "host": "club.example", "projectId": "01J8H71RSDFQBR6N2TSVVJGM95", "app": "site" },
          { "host": "club.example", "path": "/team", "projectId": "01J8H71RSDFQBR6N2TSVVJGM95", "app": "practice-club" },
          { "host": "*.club.example", "projectId": "01J8H71RSDFQBR6N2TSVVJGM95", "app": "practice-club" }
        ]
        """;

    public const string RollbackCli = """
        ts status my-app
        ts rollback my-app --version "$PREVIOUS_VERSION" --expected-version "$CURRENT_VERSION"
        """;

    public const string PreviewPinCli = """
        ts preview ./my-app --db main=staging_db
        ts preview list my-app
        ts promote "$PREVIEW_VERSION" my-app --expected-version "$CURRENT_VERSION"
        ts pin "$TENANT_ID" "$VERSION" my-app
        ts pins my-app
        ts unpin "$TENANT_ID" my-app
        """;

    public const string LogsCli = """
        ts logs my-app --limit 50
        ts logs my-app --level warn --kind guest
        ts logs my-app --follow
        ts issues list my-app --state open
        """;
}
