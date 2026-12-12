namespace TerraScale.Docs.Pages.ViewModels;

internal static partial class SdkRustSnippets
{
    public const string Stacks = """
        use terrascale_sdk::{DeployStackRequest, StackService, StackSpec};

        let stacks = client.stacks(&project_id);
        let mut web = StackService::new("web", web_image).http(8080, "/health/ready");
        web.environment.insert("API_URL".into(), "http://api:8080".into());
        web.depends_on.push("api".into());
        let api = StackService::new("api", api_image);
        let spec = StackSpec::new("practice", ["gru", "fra"], vec![web, api]);
        let mut deploy = DeployStackRequest::new(spec);
        deploy.create_only = true;
        let target = stacks.deploy(&deploy, None).await?;
        println!("{} {}", target.status, target.version);
        """;

    public const string StackHealth = """
        let stack = client.stacks(&project_id).get("practice", None).await?;
        if stack.version != expected_version {
            eprintln!("Deployment changed");
        } else if let Some(message) = &stack.error {
            eprintln!("{message}");
        } else if stack.status == "ready" && stack.active_version.as_ref() == Some(&expected_version) {
            println!("{}", stack.url);
        } else {
            for r in &stack.regions {
                println!("{} {}/{} {}", r.region, r.ready, r.desired, r.status);
            }
        }
        """;

    public const string Apps = """
        use terrascale_sdk::{AppPlacement, DeployAppRequest, InvokeAppRequest};

        let apps = client.apps(&project_id);
        let mut release = DeployAppRequest::new(component);
        release.create_only = true;
        release.placement = Some(AppPlacement {
            regions: vec!["gru".into(), "fra".into()],
            primary_region: "gru".into(),
        });
        let app = apps.deploy("practice-club", &release, None).await?;
        let request = InvokeAppRequest {
            path: "/api/goal".into(),
            body: "7".into(),
            expected_version: Some(app.version),
        };
        let result = apps.invoke(&app.name, &request, None).await?;
        if (200..300).contains(&result.status) {
            println!("{} {}", app.url, result.body);
        } else {
            eprintln!("App returned {}", result.status);
        }
        """;
}
