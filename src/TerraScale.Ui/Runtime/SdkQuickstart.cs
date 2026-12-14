namespace TerraScale.Ui.Runtime;

public static class SdkQuickstart
{
    public static readonly DocsCodeTab[] Install =
    [
        new(".NET", "Shell", """
            git clone https://github.com/TerraScale/terrascale
            dotnet pack terrascale/sdk/dotnet/TerraScale.Sdk/TerraScale.Sdk.csproj -c Release -o terrascale-packages
            dotnet new console -o hello-terrascale
            cd hello-terrascale
            dotnet add package TerraScale.Sdk --version 0.1.0 --source ../terrascale-packages
            """),
        new("TypeScript", "Shell", """
            git clone https://github.com/TerraScale/terrascale
            (cd terrascale/sdk/ts && bun install --frozen-lockfile && bun pm pack)
            mkdir hello-terrascale
            cd hello-terrascale
            bun add ../terrascale/sdk/ts/terrascale-sdk-0.1.0.tgz
            """),
        new("Go", "Shell", """
            mkdir hello-terrascale
            cd hello-terrascale
            go mod init hello-terrascale
            go get github.com/TerraScale/terrascale/sdk/go@main
            """),
        new("Rust", "Shell", """
            cargo new hello-terrascale
            cd hello-terrascale
            cargo add terrascale-sdk --git https://github.com/TerraScale/terrascale
            cargo add tokio --features rt-multi-thread,macros
            cargo add serde_json
            """),
    ];
}
