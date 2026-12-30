namespace TerraScale.Docs.Pages.ViewModels;

internal static class AppsDeploySnippets
{
    public const string DeployCli = """
        export TS_API_URL="https://terrascale.tech"
        export TS_PROJECT_ID="01J8H71RSDFQBR6N2TSVVJGM95"
        export TS_API_KEY="ts_key_deploy_only"

        ts app deploy ./my-app --create-only
        ts app deploy ./my-app --expected-version "$CURRENT_VERSION"
        ts app status my-app
        ts app list
        """;

    public const string DomainCli = """
        export TS_API_URL="https://terrascale.tech"
        export TS_PROJECT_ID="01J8H71RSDFQBR6N2TSVVJGM95"
        export TS_OWNER_TOKEN="ts_owner_session"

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
        ts app status my-app
        ts app rollback my-app --version "$PREVIOUS_VERSION" --expected-version "$CURRENT_VERSION"
        """;

    public const string PreviewPinCli = """
        ts app preview ./my-app --db main=staging_db
        ts app preview list my-app
        ts app promote "$PREVIEW_VERSION" my-app --expected-version "$CURRENT_VERSION"
        ts app pin "$TENANT_ID" "$VERSION" my-app
        ts app pins my-app
        ts app unpin "$TENANT_ID" my-app
        """;

    public const string LogsCli = """
        ts app logs my-app --limit 50
        ts app logs my-app --level warn --kind guest
        ts app logs my-app --follow
        ts app issues list my-app --state open
        """;

    public const string CiWorkflow = """
        name: Deploy app
        on:
          push:
            branches: [main]
        jobs:
          deploy:
            runs-on: ubuntu-latest
            steps:
              - uses: actions/checkout@v4
              - name: Deploy hosted app
                env:
                  TS_API_URL: https://terrascale.tech
                  TS_PROJECT_ID: ${{ secrets.TS_PROJECT_ID }}
                  TS_API_KEY: ${{ secrets.TS_APPS_DEPLOY_KEY }}
                run: ts app deploy ./my-app --json
        """;

    public const string RegistryCli = """
        WORKER_IMAGE=$(./ts registry push worker ./worker-oci --tag candidate)
        ./ts registry list worker
        """;

    public const string ContainerCli = """
        ./ts container list
        ./ts container deploy worker --image "$WORKER_IMAGE" --expected-version "$VERSION"
        ./ts container status worker
        ./ts container usage
        """;
}
