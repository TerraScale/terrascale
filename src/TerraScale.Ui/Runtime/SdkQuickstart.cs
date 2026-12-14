namespace TerraScale.Ui.Runtime;

public static class SdkQuickstart
{
    public static readonly DocsCodeTab[] Install =
    [
        new(".NET", "Shell", """
            dotnet new console -o hello-terrascale
            cd hello-terrascale
            mkdir -p terrascale-packages
            curl -fsSL https://github.com/TerraScale/terrascale/releases/download/sdks-v0.1.0/TerraScale.Sdk.0.1.0.nupkg -o terrascale-packages/TerraScale.Sdk.0.1.0.nupkg
            dotnet add package TerraScale.Sdk --version 0.1.0 --source ./terrascale-packages
            """),
        new("TypeScript", "Shell", """
            mkdir hello-terrascale
            cd hello-terrascale
            bun add https://github.com/TerraScale/terrascale/releases/download/sdks-v0.1.0/terrascale-sdk-0.1.0.tgz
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
