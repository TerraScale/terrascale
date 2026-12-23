using TerraScale.Ui.Runtime;

namespace TerraScale.Docs.Pages.ViewModels;

internal static class SourceInstallSnippets
{
    public const string Dotnet = """
        repo="$(cd ../terrascale && pwd -P)"
        version="0.2.1-source.g$(git -C "$repo" rev-parse --short=12 HEAD)"
        dotnet pack "$repo/sdk/dotnet/TerraScale" -c Release -p:Version="$version" -o ./terrascale-packages
        dotnet add package TerraScale --version "$version" --source ./terrascale-packages
        """;

    public static readonly DocsCodeTab[] Tabs =
    [
        new("TypeScript", "Shell", "bun ../terrascale/sdk/ts/scripts/install.ts"),
        new(".NET", "Shell", Dotnet),
        new("Go", "Shell", """
            go mod edit -replace github.com/TerraScale/terrascale/sdk/go=../terrascale/sdk/go
            go get github.com/TerraScale/terrascale/sdk/go
            """),
        new("Rust", "Shell", "cargo add terrascale-sdk --path ../terrascale/sdk/rust"),
        new("Python", "Shell", "python -m pip install ../terrascale/sdk/python"),
        new("Dart", "Shell", "dart pub add terrascale --path ../terrascale/sdk/dart"),
        new("Kotlin", "Kotlin", """
            includeBuild("../terrascale/sdk/kotlin")
            dependencies { implementation("tech.terrascale:terrascale-sdk:0.1.0") }
            """),
        new("Swift", "Ruby", "pod 'TerraScale', :path => '../terrascale/sdk/swift'"),
        new("Blood", "Shell", """
            blood pkg add http --caps Clock,Fs,Net,Process,Random,Scheduler
            blood pkg add github:TerraScale/terrascale@$(git -C ../terrascale rev-parse HEAD) --path sdk/blood/terrascale --caps Clock,Fs,Net,Process,Random,Scheduler
            blood pkg lock
            """),
    ];
}
