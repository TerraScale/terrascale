using System.Text;

namespace TerraScale.Cli.Apps;

internal static partial class AppNewCommand
{
    private const string WorkflowFileName = "terrascale-app.yml";

    internal static int WriteCiHelp()
    {
        Console.WriteLine("""
            ts app ci github [folder] [--template go|ts|rust|ID] [--output PATH]

            Write a GitHub Actions workflow (.github/workflows/terrascale-app.yml)
            that deploys a preview via POST .../previews for same-repo pull requests
            using TERRASCALE_PREVIEW_KEY (apps:preview scope only) and promotes or
            deploys on main using TERRASCALE_DEPLOY_KEY stored in a GitHub
            Environment named production (restricted to main). Neither job falls
            back to the other key.
            """);
        return AppExitCodes.Ok;
    }

    internal static async Task<int> RunCiAsync(string[] args, CancellationToken ct)
    {
        if (args.Length == 0 || args[0] is "help" or "--help" or "-h")
        {
            return WriteCiHelp();
        }

        if (!string.Equals(args[0], "github", StringComparison.Ordinal))
        {
            return AppCliOutput.WriteError($"Unsupported CI provider '{args[0]}'. Use: ts app ci github", json: false, "invalid_arguments", exitCode: AppExitCodes.Usage);
        }

        if (args.Skip(1).Any(static a => a is "--help" or "-h"))
        {
            return WriteCiHelp();
        }

        string? folderArg = null;
        string? templateArg = null;
        string? outputArg = null;
        for (var i = 1; i < args.Length; i++)
        {
            var token = args[i];
            if (!token.StartsWith('-') && folderArg is null)
            {
                folderArg = token;
                continue;
            }

            Program.SplitOption(token, out var flag, out var inlineValue);
            if (flag is "--template" or "-t")
            {
                if (!TryReadOptionValue(args, ref i, flag, inlineValue, out var value, out var error))
                {
                    return AppCliOutput.WriteError(error, json: false, "invalid_arguments", exitCode: AppExitCodes.Usage);
                }

                templateArg = value;
                continue;
            }

            if (flag is "--output" or "-o")
            {
                if (!TryReadOptionValue(args, ref i, flag, inlineValue, out var value, out var error))
                {
                    return AppCliOutput.WriteError(error, json: false, "invalid_arguments", exitCode: AppExitCodes.Usage);
                }

                outputArg = value;
                continue;
            }

            return AppCliOutput.WriteError($"Unknown argument '{token}'. Run ts app ci github --help.", json: false, "invalid_arguments", exitCode: AppExitCodes.Usage);
        }

        var root = Path.GetFullPath(folderArg ?? ".");
        if (!Directory.Exists(root))
        {
            return AppCliOutput.WriteError($"Folder not found: '{root}'.", json: false, "not_found", exitCode: AppExitCodes.NotFound);
        }

        var language = DetectLanguage(root, templateArg);
        if (language is null)
        {
            return AppCliOutput.WriteError("Could not detect app language (go.mod, package.json, or Cargo.toml). Pass --template go, ts or rust.", json: false, "invalid_arguments", exitCode: AppExitCodes.Usage);
        }

        var workflowPath = Path.GetFullPath(outputArg ?? Path.Combine(root, ".github", "workflows", WorkflowFileName));
        if (File.Exists(workflowPath))
        {
            return AppCliOutput.WriteError($"Refusing to overwrite existing workflow '{workflowPath}'. Pass --output PATH or remove the existing file first.", json: false, "file_exists", exitCode: AppExitCodes.Conflict);
        }

        var yaml = BuildGitHubWorkflow(language);
        try
        {
            var parent = Path.GetDirectoryName(workflowPath);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }

            await using var stream = new FileStream(workflowPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true);
            await stream.WriteAsync(Encoding.UTF8.GetBytes(yaml), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return AppCliOutput.WriteError($"Could not write workflow '{workflowPath}': {ex.Message}", json: false, "io_error", exitCode: AppExitCodes.Error);
        }

        Console.WriteLine($"Wrote {workflowPath} ({language})");
        Console.WriteLine("Configure these repository and environment settings before running:");
        Console.WriteLine("  Environment 'preview' (or repository secret):");
        Console.WriteLine("    Secret    TERRASCALE_PREVIEW_KEY              API key with ONLY the apps:preview scope");
        Console.WriteLine("  Environment 'production' (RESTRICT deployment branches to 'main'):");
        Console.WriteLine("    Secret    TERRASCALE_DEPLOY_KEY               API key with ONLY the apps:deploy scope");
        Console.WriteLine("              Store TERRASCALE_DEPLOY_KEY inside the 'production' environment, NOT as a repository secret.");
        Console.WriteLine("  Repository variables:");
        Console.WriteLine("    Variable  TERRASCALE_API_URL                  https://api.terrascale.tech (or your endpoint)");
        Console.WriteLine("    Variable  TERRASCALE_PROJECT_ID               Your project ID");
        Console.WriteLine("    Variable  TERRASCALE_PREVIEW_DB_OVERRIDES     Optional JSON map, e.g. {\"main\":\"app_preview\"}");
        Console.WriteLine("    Variable  TERRASCALE_PREVIEW_BUCKET_OVERRIDES Optional JSON map, e.g. {\"files\":\"uploads_preview\"}");
        Console.WriteLine();
        Console.WriteLine("Security: preview and promote use separate keys with no fallback between them.");
        Console.WriteLine("Warning: A preview uses the live databases and buckets unless overridden above (or via ts app preview --db BIND=NAME --bucket BIND=NAME).");
        Console.WriteLine("Pull requests call POST .../previews only and fail if previews are unavailable; they never touch /releases.");
        Console.WriteLine("On main, push deploys normally via /releases, or workflow_dispatch with promote_version promotes an exact tested preview via POST .../previews/{version}/promote.");
        Console.WriteLine("Note: Uses curl against the REST endpoints so CI works without waiting for a new published TerraScale.Cli NuGet package.");
        return AppExitCodes.Ok;
    }

    private static string? DetectLanguage(string root, string? explicitTemplate)
    {
        if (!string.IsNullOrWhiteSpace(explicitTemplate))
        {
            var normalized = explicitTemplate.Trim().ToLowerInvariant();
            if (normalized is "go" or "ts" or "rust")
            {
                return normalized;
            }

            return Templates.FirstOrDefault(t => t.Id == normalized)?.Language;
        }

        if (File.Exists(Path.Combine(root, "go.mod")))
        {
            return "go";
        }

        if (File.Exists(Path.Combine(root, "Cargo.toml")))
        {
            return "rust";
        }

        if (File.Exists(Path.Combine(root, "package.json")))
        {
            return "ts";
        }

        return null;
    }

    internal static string BuildGitHubWorkflow(string language)
    {
        var buildStepsPreview = BuildSetupSteps(language, stepCondition: null);
        var buildStepsPromote = BuildSetupSteps(language, stepCondition: "github.event_name == 'push' || inputs.promote_version == ''");

        var uploadBlobsScript = """
            if [ -z "${TS_API_URL:-}" ] || [ -z "${TS_PROJECT_ID:-}" ] || [ -z "${AUTH_TOKEN:-}" ]; then
              echo "Missing TERRASCALE_API_URL, TERRASCALE_PROJECT_ID or required API key secret." >&2
              exit 1
            fi
            APP_NAME="$(jq -er '.name' terrascale.app.json)"
            if [ -z "${APP_NAME:-}" ]; then
              echo "terrascale.app.json is missing name." >&2
              exit 1
            fi
            MODULE_SHA="$(sha256sum dist/app.wasm | awk '{print $1}')"
            BASE="${TS_API_URL%/}/projects/${TS_PROJECT_ID}/apps/${APP_NAME}"
            CURL_AUTH="$(mktemp)"
            RESP_BODY="$(mktemp)"
            trap 'rm -f "$CURL_AUTH" "$RESP_BODY"' EXIT
            chmod 600 "$CURL_AUTH"
            printf 'header = "Authorization: Bearer %s"\n' "$AUTH_TOKEN" > "$CURL_AUTH"
            ASSETS_JSON="[]"
            DIGESTS_JSON="$(jq -cn --arg m "$MODULE_SHA" '[$m]')"
            if [ -d public ]; then
              ASSETS_JSON="$(find public -type f | sort | while IFS= read -r f; do
                rel="${f#public/}"
                sha="$(sha256sum "$f" | awk '{print $1}')"
                bytes="$(wc -c < "$f" | tr -d ' ')"
                case "$rel" in
                  *.css) ct="text/css; charset=utf-8" ;;
                  *.js) ct="text/javascript; charset=utf-8" ;;
                  *.html) ct="text/html; charset=utf-8" ;;
                  *.svg) ct="image/svg+xml" ;;
                  *.png) ct="image/png" ;;
                  *.json) ct="application/json" ;;
                  *) ct="application/octet-stream" ;;
                esac
                jq -cn --arg path "$rel" --arg sha256 "$sha" --arg contentType "$ct" --argjson bytes "$bytes" --arg file "$f" '{path:$path,sha256:$sha256,contentType:$contentType,bytes:$bytes,file:$file}'
              done | jq -s '.')"
              DIGESTS_JSON="$(printf '%s' "$ASSETS_JSON" | jq -c --arg m "$MODULE_SHA" '([$m] + map(.sha256)) | unique')"
            fi
            MISS_CODE="$(curl -sS -K "$CURL_AUTH" -o "$RESP_BODY" -w '%{http_code}' -X POST -H "Content-Type: application/json" -d "{\"digests\":${DIGESTS_JSON}}" "${BASE}/blobs/missing")"
            if [ "$MISS_CODE" -lt 200 ] || [ "$MISS_CODE" -ge 300 ]; then
              echo "Checking missing blobs failed with HTTP ${MISS_CODE}:" >&2
              cat "$RESP_BODY" >&2
              exit 1
            fi
            MISSING="$(jq -r '.missing[]?' "$RESP_BODY")"
            if printf '%s\n' "$MISSING" | grep -qx "$MODULE_SHA"; then
              curl -fsSL -K "$CURL_AUTH" -X PUT -H "Content-Type: application/octet-stream" --data-binary @dist/app.wasm "${BASE}/blobs/${MODULE_SHA}"
            fi
            if [ "$ASSETS_JSON" != "[]" ]; then
              printf '%s' "$ASSETS_JSON" | jq -c '.[]' | while IFS= read -r entry; do
                sha="$(printf '%s' "$entry" | jq -r '.sha256')"
                file="$(printf '%s' "$entry" | jq -r '.file')"
                if printf '%s\n' "$MISSING" | grep -qx "$sha"; then
                  curl -fsSL -K "$CURL_AUTH" -X PUT -H "Content-Type: application/octet-stream" --data-binary "@${file}" "${BASE}/blobs/${sha}"
                fi
              done
            fi
            ASSETS_REQ="$(printf '%s' "$ASSETS_JSON" | jq -c 'map(del(.file))')"
            """;

        var previewScript = """
            set -euo pipefail
            if [ -z "${TS_PREVIEW_KEY:-}" ]; then
              echo "Missing TERRASCALE_PREVIEW_KEY (apps:preview scope). Refusing to fall back to any other key." >&2
              exit 1
            fi
            AUTH_TOKEN="$TS_PREVIEW_KEY"
            """ + "\n" + uploadBlobsScript + "\n" + """
            DB_OVERRIDES="${DB_OVERRIDES:-}"
            BUCKET_OVERRIDES="${BUCKET_OVERRIDES:-}"
            if [ -n "$DB_OVERRIDES" ]; then
              printf '%s' "$DB_OVERRIDES" | jq -e 'type == "object"' > /dev/null
            else
              DB_OVERRIDES="null"
            fi
            if [ -n "$BUCKET_OVERRIDES" ]; then
              printf '%s' "$BUCKET_OVERRIDES" | jq -e 'type == "object"' > /dev/null
            else
              BUCKET_OVERRIDES="null"
            fi
            PAYLOAD="$(jq -n --slurpfile manifest terrascale.app.json --arg module "$MODULE_SHA" --argjson assets "$ASSETS_REQ" --argjson db "$DB_OVERRIDES" --argjson bucket "$BUCKET_OVERRIDES" '{manifest: $manifest[0], module: $module, assets: $assets} + (if $db == null then {} else {databaseOverrides: $db} end) + (if $bucket == null then {} else {bucketOverrides: $bucket} end)')"
            HTTP_CODE="$(curl -sS -K "$CURL_AUTH" -o "$RESP_BODY" -w '%{http_code}' -X POST -H "Content-Type: application/json" -d "$PAYLOAD" "${BASE}/previews")"
            if [ "$HTTP_CODE" = "404" ] || [ "$HTTP_CODE" = "405" ] || [ "$HTTP_CODE" = "501" ]; then
              echo "Preview endpoint unavailable (POST ${BASE}/previews returned HTTP ${HTTP_CODE}). Failing without modifying the live app." >&2
              exit 1
            fi
            if [ "$HTTP_CODE" -lt 200 ] || [ "$HTTP_CODE" -ge 300 ]; then
              echo "Preview deployment failed with HTTP ${HTTP_CODE}:" >&2
              cat "$RESP_BODY" >&2
              exit 1
            fi
            jq -r '"Preview ready: " + .url + " (" + .shortVersion + ")"' "$RESP_BODY"
            WARN="$(jq -r '.bindingWarning // empty' "$RESP_BODY")"
            if [ -n "$WARN" ]; then
              echo "$WARN" >&2
            fi
            """;

        var productionScript = """
            set -euo pipefail
            if [ -z "${TS_DEPLOY_KEY:-}" ]; then
              echo "Missing TERRASCALE_DEPLOY_KEY in the production GitHub Environment. Refusing to fall back to any other key." >&2
              exit 1
            fi
            AUTH_TOKEN="$TS_DEPLOY_KEY"
            """ + "\n" + uploadBlobsScript + "\n" + """
            HTTP_CODE="$(jq -n --slurpfile manifest terrascale.app.json --arg module "$MODULE_SHA" --argjson assets "$ASSETS_REQ" '{manifest: $manifest[0], module: $module, assets: $assets}' | curl -sS -K "$CURL_AUTH" -o "$RESP_BODY" -w '%{http_code}' -X POST -H "Content-Type: application/json" -d @- "${BASE}/releases")"
            if [ "$HTTP_CODE" -lt 200 ] || [ "$HTTP_CODE" -ge 300 ]; then
              echo "Production deployment failed with HTTP ${HTTP_CODE}:" >&2
              cat "$RESP_BODY" >&2
              exit 1
            fi
            jq -r '"Live release active: " + .url + " (" + .version + ")"' "$RESP_BODY"
            """;

        var promoteVersionScript = """
            set -euo pipefail
            if [ -z "${TS_API_URL:-}" ] || [ -z "${TS_PROJECT_ID:-}" ] || [ -z "${TS_DEPLOY_KEY:-}" ]; then
              echo "Missing TERRASCALE_API_URL, TERRASCALE_PROJECT_ID or TERRASCALE_DEPLOY_KEY (in production environment)." >&2
              exit 1
            fi
            PROMOTE_VERSION="${PROMOTE_VERSION:-}"
            if ! printf '%s' "$PROMOTE_VERSION" | grep -Eq '^[0-9a-f]{8}([0-9a-f]{56})?$'; then
              echo "Invalid promote_version: expected an 8 or 64 character lowercase hex SHA-256 version." >&2
              exit 1
            fi
            APP_NAME="$(jq -er '.name' terrascale.app.json)"
            BASE="${TS_API_URL%/}/projects/${TS_PROJECT_ID}/apps/${APP_NAME}"
            CURL_AUTH="$(mktemp)"
            RESP_BODY="$(mktemp)"
            trap 'rm -f "$CURL_AUTH" "$RESP_BODY"' EXIT
            chmod 600 "$CURL_AUTH"
            printf 'header = "Authorization: Bearer %s"\n' "$TS_DEPLOY_KEY" > "$CURL_AUTH"
            HTTP_CODE="$(curl -sS -K "$CURL_AUTH" -o "$RESP_BODY" -w '%{http_code}' -X POST -H "Content-Type: application/json" -d '{}' "${BASE}/previews/${PROMOTE_VERSION}/promote")"
            if [ "$HTTP_CODE" -lt 200 ] || [ "$HTTP_CODE" -ge 300 ]; then
              echo "Preview promotion failed with HTTP ${HTTP_CODE}:" >&2
              cat "$RESP_BODY" >&2
              exit 1
            fi
            jq -r '"Promoted live release: " + .url + " (" + .version + ")"' "$RESP_BODY"
            """;

        return $$$"""
            name: TerraScale App Deploy

            on:
              pull_request:
                branches: [main]
              push:
                branches: [main]
              workflow_dispatch:
                inputs:
                  promote_version:
                    description: Optional preview version (8 or 64 lowercase hex) to promote instead of building
                    required: false
                    type: string

            permissions: {}

            jobs:
              preview:
                if: github.event_name == 'pull_request' && github.event.pull_request.head.repo.full_name == github.repository
                runs-on: ubuntu-24.04
                permissions:
                  contents: read
                environment: preview
                concurrency:
                  group: terrascale-preview-${{ github.event.pull_request.number }}
                  cancel-in-progress: true
                timeout-minutes: 15
                steps:
                  - name: Checkout
                    uses: actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1
                    with:
                      persist-credentials: false
            {{{buildStepsPreview}}}
                  - name: Verify core WebAssembly module
                    run: |
                      HEADER="$(od -An -tx1 -N8 dist/app.wasm | tr -d ' \n')"
                      test "$HEADER" = "0061736d01000000"
                  - name: Deploy preview
                    env:
                      TS_API_URL: ${{ vars.TERRASCALE_API_URL }}
                      TS_PROJECT_ID: ${{ vars.TERRASCALE_PROJECT_ID }}
                      TS_PREVIEW_KEY: ${{ secrets.TERRASCALE_PREVIEW_KEY }}
                      DB_OVERRIDES: ${{ vars.TERRASCALE_PREVIEW_DB_OVERRIDES }}
                      BUCKET_OVERRIDES: ${{ vars.TERRASCALE_PREVIEW_BUCKET_OVERRIDES }}
                    run: |
            {{{Indent(previewScript, 10)}}}

              promote:
                if: (github.event_name == 'push' && github.ref == 'refs/heads/main') || (github.event_name == 'workflow_dispatch' && github.ref == 'refs/heads/main')
                runs-on: ubuntu-24.04
                permissions:
                  contents: read
                environment: production
                concurrency:
                  group: terrascale-production
                  cancel-in-progress: false
                timeout-minutes: 15
                steps:
                  - name: Checkout
                    uses: actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1
                    with:
                      persist-credentials: false
                  - name: Promote existing preview version
                    if: github.event_name == 'workflow_dispatch' && inputs.promote_version != ''
                    env:
                      TS_API_URL: ${{ vars.TERRASCALE_API_URL }}
                      TS_PROJECT_ID: ${{ vars.TERRASCALE_PROJECT_ID }}
                      TS_DEPLOY_KEY: ${{ secrets.TERRASCALE_DEPLOY_KEY }}
                      PROMOTE_VERSION: ${{ inputs.promote_version }}
                    run: |
            {{{Indent(promoteVersionScript, 10)}}}
            {{{buildStepsPromote}}}
                  - name: Verify core WebAssembly module
                    if: github.event_name == 'push' || inputs.promote_version == ''
                    run: |
                      HEADER="$(od -An -tx1 -N8 dist/app.wasm | tr -d ' \n')"
                      test "$HEADER" = "0061736d01000000"
                  - name: Deploy release to production
                    if: github.event_name == 'push' || inputs.promote_version == ''
                    env:
                      TS_API_URL: ${{ vars.TERRASCALE_API_URL }}
                      TS_PROJECT_ID: ${{ vars.TERRASCALE_PROJECT_ID }}
                      TS_DEPLOY_KEY: ${{ secrets.TERRASCALE_DEPLOY_KEY }}
                    run: |
            {{{Indent(productionScript, 10)}}}
            """;
    }

    private static string BuildSetupSteps(string language, string? stepCondition)
    {
        var ifLine = stepCondition is null ? "" : $"        if: {stepCondition}\n";
        var cacheIf = stepCondition is null
            ? "        if: steps.cargo.outputs.cache-hit != 'true'\n"
            : $"        if: ({stepCondition}) && steps.cargo.outputs.cache-hit != 'true'\n";

        return language switch
        {
            "go" =>
                $"      - name: Set up Go\n{ifLine}" +
                "        uses: actions/setup-go@d8cbb8045d7f43706b9177cceb36c1f91a6644d5\n" +
                "        with:\n" +
                "          go-version: '1.26'\n" +
                "          cache: true\n" +
                $"      - name: Build module\n{ifLine}" +
                "        run: |\n" +
                "          mkdir -p dist\n" +
                "          GOOS=wasip1 GOARCH=wasm go build -buildmode=c-shared -ldflags=\"-s -w\" -o dist/app.wasm .",
            "ts" =>
                $"      - name: Set up Bun\n{ifLine}" +
                "        uses: oven-sh/setup-bun@0c5077e51419868618aeaa5fe8019c62421857d6\n" +
                "        with:\n" +
                "          bun-version: '1.4.5'\n" +
                $"      - name: Build module\n{ifLine}" +
                "        run: bun vendor/terrascale-guest/scripts/ts-app-build.ts --entry src/index.ts --out dist/app.wasm",
            "rust" =>
                $"      - name: Set up Rust\n{ifLine}" +
                "        uses: dtolnay/rust-toolchain@df2a88e9fe4098bad09cb42c3dec7187f15861fc\n" +
                "        with:\n" +
                "          toolchain: stable\n" +
                "          targets: wasm32-wasip1\n" +
                $"      - name: Restore Cargo cache\n        id: cargo\n{ifLine}" +
                "        uses: actions/cache/restore@55cc8345863c7cc4c66a329aec7e433d2d1c52a9\n" +
                "        with:\n" +
                "          path: |\n" +
                "            ~/.cargo/registry/index/\n" +
                "            ~/.cargo/registry/cache/\n" +
                "            ~/.cargo/git/db/\n" +
                "            target/\n" +
                "          key: cargo-${{ runner.os }}-${{ runner.arch }}-${{ hashFiles('Cargo.toml', 'Cargo.lock') }}\n" +
                $"      - name: Build module\n{ifLine}" +
                "        run: |\n" +
                "          cargo build --release --target wasm32-wasip1\n" +
                "          mkdir -p dist\n" +
                "          cp target/wasm32-wasip1/release/app.wasm dist/app.wasm\n" +
                $"      - name: Save Cargo cache\n{cacheIf}" +
                "        continue-on-error: true\n" +
                "        uses: actions/cache/save@55cc8345863c7cc4c66a329aec7e433d2d1c52a9\n" +
                "        with:\n" +
                "          path: |\n" +
                "            ~/.cargo/registry/index/\n" +
                "            ~/.cargo/registry/cache/\n" +
                "            ~/.cargo/git/db/\n" +
                "            target/\n" +
                "          key: ${{ steps.cargo.outputs.cache-primary-key }}",
            _ => "",
        };
    }

    private static string Indent(string text, int spaces)
    {
        var pad = new string(' ', spaces);
        return string.Join('\n', text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').Select(line => line.Length == 0 ? "" : pad + line));
    }
}
