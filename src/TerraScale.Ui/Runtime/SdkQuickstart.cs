namespace TerraScale.Ui.Runtime;

public static class SdkQuickstart
{
    public const string TypeScriptSource = """
        git clone --depth 1 https://github.com/TerraScale/terrascale.git ../terrascale
        bun ../terrascale/sdk/ts/scripts/install.ts
        """;

    public static readonly DocsCodeTab[] Install =
    [
        new(".NET", "Shell", """
            dotnet new console -o hello-terrascale
            cd hello-terrascale
            dotnet add package TerraScale
            """),
        new("TypeScript", "Shell", $"""
            mkdir hello-terrascale
            cd hello-terrascale
            bun init -y
            {TypeScriptSource}
            """),
        new("Go", "Shell", """
            mkdir hello-terrascale
            cd hello-terrascale
            go mod init hello-terrascale
            go get github.com/TerraScale/terrascale/sdk/go@v0.1.0
            """),
        new("Rust", "Shell", """
            cargo new hello-terrascale
            cd hello-terrascale
            cargo add terrascale-sdk --git https://github.com/TerraScale/terrascale --tag sdks-v0.1.0
            cargo add tokio --features rt-multi-thread,macros
            cargo add serde_json
            """),
    ];
}
