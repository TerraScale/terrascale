namespace TerraScale.Docs.Pages.ViewModels;

internal static class StacksSnippets
{
    public const string Start = """
        ./ts new ../region-demo --template typescript
        ./ts validate ../region-demo
        ./ts dev ../region-demo
        """;

    public const string Toml = """
        name = "region-demo"
        regions = ["gru", "fra"]
        replicas = 1

        [services.web]
        image = "localhost/region-demo:dev"
        port = 8080
        ready_path = "/health/ready"
        depends_on = ["broker"]
        cpu_milli = 500
        memory_mib = 256

        [services.web.environment]
        BROKER_URL = "nats://broker:4222"

        [services.broker]
        image = "docker.io/library/nats:2.15.2-alpine"
        command = ["-m", "8222"]
        """;

    public const string Compose = """
        name: region-demo
        x-terrascale:
          regions: [gru, fra]
          replicas: 1
          ready_path: /health/ready
        services:
          web:
            image: localhost/region-demo:dev
            ports: ["8080"]
            depends_on: [broker]
            x-cpu-milli: 500
            x-memory-mib: 256
            environment:
              BROKER_URL: nats://broker:4222
          broker:
            image: docker.io/library/nats:2.15.2-alpine
            command: ["-m", "8222"]
            expose: ["4222"]
        """;

    public const string Compare = """
        ./ts validate --file ../region-demo/compose.yaml --json
        ./ts dev --file ../region-demo/compose.yaml --port 5081
        """;

    public const string Deploy = """
        ./ts deploy --file ../region-demo/terrascale.toml --create-only --wait
        ./ts stack list
        ./ts stack status region-demo --json
        """;

    public const string Update = """
        ./ts deploy ../region-demo --expected-version "$CURRENT" --wait
        ./ts stack status region-demo
        ./ts stack rollback region-demo --version "$PREVIOUS" --expected-version "$NEW" --wait
        """;
}
