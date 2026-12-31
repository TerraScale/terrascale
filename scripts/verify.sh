#!/usr/bin/env bash
set -euo pipefail

cd "$(dirname "${BASH_SOURCE[0]}")/.."

run_e2e=0
run_dotnet=1
run_sdks=1
run_packages=1
only_packages=0
fresh=0
usage="usage: scripts/verify.sh [--e2e] [--fresh] [--single-file] [--skip-sdks | --only-sdks] [--skip-packages | --only-packages]"
for arg in "$@"; do
  case "$arg" in
    --e2e) run_e2e=1 ;;
    --fresh) fresh=1 ;;
    --single-file) export TS_SINGLE_FILE_ANALYSIS=true ;;
    --skip-sdks) run_sdks=0 ;;
    --only-sdks) run_dotnet=0 ;;
    --skip-packages) run_packages=0 ;;
    --only-packages) only_packages=1 ;;
    -h|--help)
      echo "$usage"
      echo "  --e2e            also run the minimal critical e2e suite"
      echo "  --fresh          compile everything again and repeat checks that already passed on identical inputs"
      echo "  --single-file    also run the single-file analyzer (IL3000 to IL3005) on src/, as CI does before every deploy"
      echo "  --skip-sdks      skip the Blood, TypeScript, Go and Rust SDK checks"
      echo "  --only-sdks      run only the policy checks and the Blood, TypeScript, Go and Rust SDK checks"
      echo "  --skip-packages  skip the .NET SDK and CLI pack checks and the samples outside the solution"
      echo "  --only-packages  run only the policy checks and what --skip-packages skips, after building the .NET SDK, UIKit and CLI"
      exit 0
      ;;
    *)
      echo "verify: unknown argument '$arg'" >&2
      echo "$usage" >&2
      exit 2
      ;;
  esac
done
if ((!run_dotnet && !run_sdks)); then
  echo "verify: --skip-sdks and --only-sdks cannot be combined" >&2
  exit 2
fi
if ((run_e2e && !run_dotnet)); then
  echo "verify: --e2e needs the .NET build, so it cannot be combined with --only-sdks" >&2
  exit 2
fi
if ((only_packages && (run_e2e || !run_dotnet || !run_sdks || !run_packages))); then
  echo "verify: --only-packages runs nothing but the package checks, so it cannot be combined with --e2e, --skip-sdks, --only-sdks or --skip-packages" >&2
  exit 2
fi
if ((!run_packages && !run_dotnet)); then
  echo "verify: --only-sdks already leaves the package checks out, so it cannot be combined with --skip-packages" >&2
  exit 2
fi
if ((only_packages)); then
  run_sdks=0
fi

if ((fresh)); then
  export TS_BUILD_CACHE=off
fi
verified_root=""
if [[ "${CI:-}" != true && "${TS_BUILD_CACHE:-}" != off ]]; then
  verified_root="${TS_BUILD_CACHE:-${XDG_CACHE_HOME:-$HOME/.cache}/terrascale/build}/verified"
fi

step() {
  printf '\n==> %s\n' "$*"
}

roots=()
for root in src sdk tools ts examples/Trainer e2e scripts .github Makefile Dockerfile .dockerignore; do
  if [[ -e "$root" ]]; then
    roots+=("$root")
  fi
done

files=()
if ((${#roots[@]} > 0)); then
  mapfile -d '' files < <(
    find "${roots[@]}" \
      \( -name node_modules -o -name bin -o -name obj -o -name dist -o -name target -o -name .cache -o -name .blood -o -name .terrascale-data \) -prune \
      -o -type f -print0
  )
fi

step "zero-comment check"
code_comment_awk="$(cat <<'AWK'
FNR == 1 {
  inside = 0
  delim = FILENAME ~ /\.cs$/ ? "\"\"\"" : "`"
  code = FILENAME ~ /\.(cs|ts|tsx|js|mjs|go)$/
  is_go = FILENAME ~ /\.go$/
  rust = FILENAME ~ /\.rs$/
  config = FILENAME ~ /\.(yml|yaml)$|(^|\/)(Makefile|Dockerfile|\.dockerignore)$/
  css = FILENAME ~ /\.css$/
  razor = FILENAME ~ /\.razor$/
  shell = FILENAME ~ /\.sh$|(^|\/)ts$/
}
code {
  hit = !inside && $0 ~ /^[[:space:]]*(\/\/|\/\*|\*[[:space:]]|\*\/|\*$)/ && !(is_go && $0 ~ /^\/\/go:/)
  if (index($0, delim) || index($0, "\\`")) {
    line = $0
    gsub(/\\`/, "", line)
    if (gsub(delim, "", line) % 2 == 1) inside = !inside
  }
}
rust { hit = $0 ~ /^[[:space:]]*(\/\/|\/\*|\*[[:space:]]|\*\/|\*$)/ }
config { hit = $0 ~ /^[[:space:]]*#/ }
css { hit = index($0, "/*") != 0 }
razor { hit = index($0, "@*") != 0 }
shell { hit = FNR > 1 && $0 ~ /^[[:space:]]*#/ }
hit { print FILENAME ":" FNR ":" $0; hit = 0 }
AWK
)"
comment_files=()
for file in "${files[@]}"; do
  case "$file" in
    src/*/wwwroot/vendor/*) continue ;;
  esac
  case "${file##*/}" in
    *.cs|*.ts|*.tsx|*.js|*.mjs|*.go|*.rs|*.yml|*.yaml|Makefile|Dockerfile|.dockerignore|*.css|*.razor|ts|*.sh)
      comment_files+=("$file") ;;
  esac
done
if ((${#comment_files[@]} > 0)); then
  comment_hits="$(printf '%s\0' "${comment_files[@]}" | xargs -0 awk "$code_comment_awk")"
  if [[ -n "$comment_hits" ]]; then
    printf '%s\n' "$comment_hits" >&2
    echo "verify: $(wc -l <<< "$comment_hits") comment line(s) found" >&2
    exit 1
  fi
fi
echo "ok"

step "legacy leak check"
legacy_pattern='[/]v1[/]|[p]ostgres|[n]pgsql|[e]ntityframework|[e]fcore|[d]apper|[d]rizzle|[p]risma|sites[/]landing|sites[/]status|sites[/]docs'
leak_files=()
for file in "${files[@]}"; do
  case "$file" in
    *.gz.b64|scripts/verify.sh|.github/actions/ocir-login/action.yml|*/AGENTS.md|*/package-lock.json|package-lock.json|*/Cargo.lock|Cargo.lock) continue ;;
  esac
  leak_files+=("$file")
done
leaks=""
if ((${#leak_files[@]} > 0)); then
  leaks="$(
    grep -IniHE "$legacy_pattern" "${leak_files[@]}" |
      sed -E 's@(Add|Deleted)AppErrorIssue@@g; s@https://(api[.]example[.]com|api[.]openai[.]com|fake-ai[.]example[.]invalid)/v1/chat/completions@@g' |
      grep -iE "$legacy_pattern" || true
  )"
fi
if [[ -n "$leaks" ]]; then
  printf '%s\n' "$leaks" >&2
  echo "verify: legacy references found" >&2
  exit 1
fi
echo "ok"

step "no primary/replica check"
replica_pattern='\breplicas?\b|primary region|read replica|· primary'
ui_copy_files=()
for file in "${files[@]}"; do
  case "$file" in
    src/TerraScale.*/wwwroot/vendor/*) continue ;;
    src/TerraScale.Dashboard/*|src/TerraScale.Docs/*|src/TerraScale.Landing/*|src/TerraScale.Ui/*)
      case "${file##*/}" in
        *.cs|*.razor|*.js|*.mjs|*.ts|*.tsx) ui_copy_files+=("$file") ;;
      esac
      ;;
  esac
done
replica_leaks=""
if ((${#ui_copy_files[@]} > 0)); then
  replica_leaks="$(grep -IniHE "$replica_pattern" "${ui_copy_files[@]}" || true)"
fi
if [[ -n "$replica_leaks" ]]; then
  printf '%s\n' "$replica_leaks" >&2
  echo "verify: primary/replica terminology found in user-facing UI/docs; every database and region is multi-write and multi-read" >&2
  exit 1
fi
echo "ok"

max_lines=800
source_roots=()
for root in src sdk tools examples/Trainer; do
  if [[ -d "$root" ]]; then
    source_roots+=("$root")
  fi
done
size_roots=("${source_roots[@]}")
if [[ -d e2e ]]; then
  size_roots+=(e2e)
fi

step "file size check (<= $max_lines lines)"
if ((${#size_roots[@]} > 0)); then
  oversized="$(
    find "${size_roots[@]}" \
      \( -name node_modules -o -name bin -o -name obj -o -name dist -o -name target -o -name .cache -o -name '*-bundle.css' \) -prune \
      -o -type f \( -name '*.cs' -o -name '*.razor' -o -name '*.css' -o -name '*.ts' -o -name '*.mjs' -o -name '*.go' -o -name '*.rs' \) \
      -exec awk -v max="$max_lines" '
        FNR == 1 && lines > max { print file ": " lines " lines" }
        { file = FILENAME; lines = FNR }
        END { if (lines > max) print file ": " lines " lines" }
      ' {} +
  )"
  if [[ -n "$oversized" ]]; then
    printf '%s\n' "$oversized" >&2
    echo "verify: $(wc -l <<< "$oversized") file(s) exceed $max_lines lines" >&2
    exit 1
  fi
fi
echo "ok"

step "forbidden file check"
forbidden=""
if [[ -d src ]]; then
  forbidden="$(
    find src \
      \( -name node_modules -o -name bin -o -name obj -o -name dist \) -prune \
      -o -type f \( -name '*JsonContext*' -o -name '*Template*.cs' -o -name 'WebAssetBundle*' -o -name 'OAuthClientStore.cs' \) -print
  )"
fi
if [[ -n "$forbidden" ]]; then
  printf '%s\n' "$forbidden" >&2
  echo "verify: forbidden files found (source-generated JSON contexts, C# HTML templates, asset bundles or OAuthClientStore)" >&2
  exit 1
fi
echo "ok"

step "ui dependency check"
ui_projects=(
  src/TerraScale.Ui/TerraScale.Ui.csproj
  src/TerraScale.Dashboard/TerraScale.Dashboard.csproj
  src/TerraScale.Docs/TerraScale.Docs.csproj
  src/TerraScale.Landing/TerraScale.Landing.csproj
)
for ui_project in "${ui_projects[@]}"; do
  if [[ ! -f "$ui_project" ]]; then
    echo "verify: $ui_project is missing" >&2
    exit 1
  fi
  ui_leaks="$(grep -nE 'TerraScale\.(Engine|Server)' "$ui_project" || true)"
  if [[ -n "$ui_leaks" ]]; then
    printf '%s\n' "$ui_leaks" >&2
    echo "verify: $ui_project must reference TerraScale / TerraScale.Ui only, never TerraScale.Engine or TerraScale.Server" >&2
    exit 1
  fi
done
echo "ok"

step "color contrast check"
if ((only_packages)); then
  echo "skipped: the checks without --only-packages run it"
else
  bun scripts/contrast.ts
fi

step "system call lists check"
if ((only_packages)); then
  echo "skipped: the checks without --only-packages run it"
else
  bun scripts/system-calls.ts
fi

step "console page consistency check"
console_issues=""
console_renderer=src/TerraScale.Dashboard/Runtime/WorkspaceTabRenderer.cs
if [[ -f "$console_renderer" ]]; then
  mapfile -t console_views < <(grep -oE 'RenderAsync<[A-Za-z0-9_]+>' "$console_renderer" | sed -E 's/RenderAsync<(.*)>/\1/' | sort -u)
  declare -A console_files=()
  while IFS= read -r razor_file; do
    razor_name="${razor_file##*/}"
    razor_name="${razor_name%.razor}"
    console_files["$razor_name"]="${console_files["$razor_name"]:-$razor_file}"
  done < <(find src/TerraScale.Dashboard/Pages src/TerraScale.Dashboard/Components -name '*.razor')
  if ((${#console_views[@]} == 0)); then
    console_issues+="$console_renderer: no tab views found"$'\n'
  fi
  for console_view in "${console_views[@]}"; do
    view_file="$(find src/TerraScale.Dashboard/Pages -name "$console_view.razor" -print -quit)"
    if [[ -z "$view_file" ]]; then
      console_issues+="$console_view: view file not found"$'\n'
      continue
    fi
    if ! grep -q '<ConsolePage' "$view_file"; then
      console_issues+="$view_file: wrap the tab in <ConsolePage>"$'\n'
    fi
    stray_roots="$(grep -nE '^<[A-Za-z]' "$view_file" | grep -v ':<ConsolePage' || true)"
    if [[ -n "$stray_roots" ]]; then
      console_issues+="$view_file: top-level markup outside <ConsolePage>: ${stray_roots%%$'\n'*}"$'\n'
    fi
    header_sources=("$view_file")
    while IFS= read -r child; do
      child_file="${console_files["$child"]:-}"
      if [[ -n "$child_file" ]]; then
        header_sources+=("$child_file")
      fi
    done < <(grep -oE '<[A-Z][A-Za-z0-9]+' "$view_file" | cut -c2- | sort -u)
    if ! grep -qE '<(PageHeader|DatabaseFrame)[[:space:]>]' "${header_sources[@]}"; then
      console_issues+="$view_file: render a <PageHeader> (or <DatabaseFrame>) in the tab or a component it renders"$'\n'
    fi
  done
fi
if [[ -d src/TerraScale.Dashboard/Pages ]]; then
  width_leaks="$(grep -rnE 'ts-page-(readable|standard|fluid)|ts-wrap-fluid' src/TerraScale.Dashboard/Pages --include='*.razor' || true)"
  if [[ -n "$width_leaks" ]]; then
    console_issues+="$width_leaks"$'\n'"page width belongs to WorkspaceMain, not to tab views"$'\n'
  fi
  level_one="$(grep -rnE '<SectionHeader[^>]*Level="1"' src/TerraScale.Dashboard/Pages --include='*.razor' || true)"
  if [[ -n "$level_one" ]]; then
    console_issues+="$level_one"$'\n'"use <PageHeader> for page titles"$'\n'
  fi
fi
if [[ -d src ]]; then
  raw_counts="$(grep -rnE 'class="ts-tab-count' src --include='*.razor' --include='*.cs' | grep -v 'Components/CountBadge.razor:' || true)"
  if [[ -n "$raw_counts" ]]; then
    console_issues+="$raw_counts"$'\n'"render collection counts with <CountBadge> and a CollectionCount"$'\n'
  fi
fi
if [[ -n "$console_issues" ]]; then
  printf '%s' "$console_issues" >&2
  echo "verify: console pages must use ConsolePage, PageHeader and CountBadge" >&2
  exit 1
fi
echo "ok (${#console_views[@]} tab views)"

bun_install() {
  if [[ ! -d "$1/node_modules" ]]; then
    (cd "$1" && (bun install --frozen-lockfile || bun install))
  fi
}

build_dotnet() {
  local target
  local -a targets=(TerraScale.slnx tools/tear/engine/TerraScale.TearHost.csproj) cache_args=()
  if ((only_packages)); then
    targets=("${dotnet_sdk_packages[@]}" tools/TerraScale.Cli/TerraScale.Cli.csproj)
  fi
  if [[ -n "${TS_COMPILE_CACHE:-}" ]]; then
    cache_args+=("-p:CustomAfterMicrosoftCommonTargets=$PWD/.github/scripts/CompileCache.targets")
  fi
  for target in "${targets[@]}"; do
    step "release build $target"
    dotnet build "$target" -c Release -warnaserror "${cache_args[@]}"
  done
}

build_dotnet_samples() {
  local solution_projects project
  local -a sdk_projects
  solution_projects="$(sed -n 's/.*<Project Path="\([^"]*\)".*/\1/p' TerraScale.slnx)"
  mapfile -t sdk_projects < <(find sdk/dotnet sdk/ui \( -name bin -o -name obj \) -prune -o -type f -name '*.csproj' -print 2>/dev/null | sort)
  for project in "${sdk_projects[@]}"; do
    if ! grep -Fxq -- "$project" <<< "$solution_projects"; then
      step "sdk build $project"
      dotnet build "$project" -c Release -warnaserror
    fi
  done
}

check_dotnet_sdk() {
  check_dotnet_sdk_package
  build_dotnet_samples
  step "sdk/dotnet test"
  dotnet sdk/dotnet/TerraScale.Tests/bin/Release/net11.0/TerraScale.Tests.dll
}

dotnet_sdk_packages=(
  sdk/dotnet/TerraScale/TerraScale.csproj
  sdk/ui/TerraScale.Apps.UIKit/TerraScale.Apps.UIKit.csproj
)

verify_package_version() {
  local project version declared
  for project in "${dotnet_sdk_packages[@]}" tools/TerraScale.Cli/TerraScale.Cli.csproj; do
    declared="$(sed -n 's:.*<Version>\([^<]*\)</Version>.*:\1:p' "$project")"
    if [[ -z "$declared" || "$declared" != "${version:-$declared}" ]]; then
      echo "verify: $project must declare the same version as the SDK" >&2
      return 1
    fi
    version="$declared"
  done
  printf '%s-verify.%s.%s' "${version%%+*}" "$(date +%s)" "$$"
}

check_sdk_project_paths() {
  local project reference resolved sdk_root bad=""
  sdk_root="$(realpath sdk)"
  for project in "$@"; do
    while IFS= read -r reference; do
      [[ -n "$reference" ]] || continue
      resolved="$(realpath -m "$(dirname "$project")/${reference//\\//}")"
      if [[ "$resolved" != "$sdk_root"/* || ! -f "$resolved" ]]; then
        bad+="$project -> $reference"$'\n'
      fi
    done < <(sed -n 's/.*<ProjectReference[^>]*Include="\([^"]*\)".*/\1/p' "$project")
  done
  if [[ -n "$bad" ]]; then
    printf '%s' "$bad" >&2
    echo "verify: packable SDK projects may only reference existing projects under sdk/" >&2
    return 1
  fi
}

write_sdk_consumer() {
  local dir="$1" source="$2" version="$3" program="$4"
  shift 4
  mkdir -p "$dir"
  printf '%s\n' '<Project />' > "$dir/Directory.Build.props"
  printf '%s\n' '<Project />' > "$dir/Directory.Build.targets"
  printf '%s\n' '<Project><PropertyGroup><ManagePackageVersionsCentrally>false</ManagePackageVersionsCentrally></PropertyGroup></Project>' > "$dir/Directory.Packages.props"
  cat > "$dir/NuGet.config" <<XML
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="verify" value="$source" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" protocolVersion="3" />
  </packageSources>
</configuration>
XML
  {
    printf '%s\n' '<Project Sdk="Microsoft.NET.Sdk">' '  <PropertyGroup>' \
      '    <OutputType>Exe</OutputType>' '    <TargetFramework>net11.0</TargetFramework>' \
      '    <LangVersion>preview</LangVersion>' '    <Nullable>enable</Nullable>' '    <ImplicitUsings>enable</ImplicitUsings>' \
      '    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>' '    <EnableTrimAnalyzer>true</EnableTrimAnalyzer>' \
      '    <EnableAotAnalyzer>true</EnableAotAnalyzer>' '    <EnableSingleFileAnalyzer>true</EnableSingleFileAnalyzer>' \
      '  </PropertyGroup>' '  <ItemGroup>'
    local package
    for package in "$@"; do
      printf '    <PackageReference Include="%s" Version="%s" />\n' "$package" "$version"
    done
    printf '%s\n' '  </ItemGroup>' '</Project>'
  } > "$dir/Consumer.csproj"
  printf '%s\n' "$program" > "$dir/Program.cs"
}

check_dotnet_sdk_package() (
  step "sdk/dotnet pack check"
  local pack_dir packages_root version
  pack_dir="$(mktemp -d "${TMPDIR:-/tmp}/terrascale-pack-check.XXXXXX")"
  version="$(verify_package_version)"
  packages_root="$(dotnet nuget locals global-packages --list | sed -n 's/^global-packages: //p')"
  trap '
    for id in terrascale terrascale.apps.uikit; do
      if [[ -n "$packages_root" ]]; then
        rm -rf -- "${packages_root:?}/$id/${version:?}"
      fi
    done
    rm -rf -- "$pack_dir"
  ' EXIT
  local project
  local -a packed=()
  for project in "${dotnet_sdk_packages[@]}"; do
    if [[ -f "$project" ]]; then
      packed+=("$project")
    fi
  done
  check_sdk_project_paths "${packed[@]}"
  for project in "${packed[@]}"; do
    dotnet pack "$project" -c Release -o "$pack_dir/nupkg" --no-build -p:PackageVersion="$version"
  done

  local id nupkg_path listing nuspec dependency
  for project in "${packed[@]}"; do
    id="$(basename "$project" .csproj)"
    nupkg_path="$pack_dir/nupkg/$id.$version.nupkg"
    if [[ ! -f "$nupkg_path" ]]; then
      ls -la "$pack_dir/nupkg" >&2
      echo "verify: dotnet pack did not produce $id.$version.nupkg" >&2
      exit 1
    fi
    if grep -q '<IncludeSymbols>true</IncludeSymbols>' "$project" && [[ ! -f "$pack_dir/nupkg/$id.$version.snupkg" ]]; then
      echo "verify: dotnet pack did not produce $id.$version.snupkg" >&2
      exit 1
    fi
    listing="$(unzip -l "$nupkg_path")"
    nuspec="$(unzip -p "$nupkg_path" "$id.nuspec")"
    while IFS= read -r dependency; do
      [[ -n "$dependency" ]] || continue
      if [[ ! -f "$pack_dir/nupkg/$dependency.$version.nupkg" ]]; then
        printf '%s\n' "$nuspec" >&2
        echo "verify: $id depends on $dependency, which is not one of the packed SDK packages" >&2
        exit 1
      fi
    done < <(grep -o '<dependency id="TerraScale\.[^"]*"' <<< "$nuspec" | sed 's/<dependency id="\(.*\)"/\1/' | sort -u)
    case "$id" in
      TerraScale)
        local entry
        for entry in lib/net10.0/TerraScale.dll lib/net11.0/TerraScale.dll analyzers/dotnet/cs/TerraScale.Generators.dll buildTransitive/TerraScale.targets buildTransitive/Hosted/TypedDocuments.cs; do
          if ! grep -qF "$entry" <<< "$listing"; then
            printf '%s\n' "$listing" >&2
            echo "verify: $id .nupkg is missing $entry" >&2
            exit 1
          fi
        done
        ;;
      TerraScale.Apps.UIKit)
        if ! grep -qF 'nwui-assets/styles/uikit.css' <<< "$listing" || ! grep -qF "buildTransitive/$id.targets" <<< "$listing"; then
          printf '%s\n' "$listing" >&2
          echo "verify: $id .nupkg is missing nwui-assets/styles/uikit.css or buildTransitive/$id.targets" >&2
          exit 1
        fi
        ;;
    esac
  done

  local codec_check
  codec_check="$(cat <<'CS'
if (!TerraScale.TerraScaleCodecRegistry.TryGetCodec<VerifyItem>(out _)
    || !TerraScale.TerraScaleCodecRegistry.TryGetCollectionName<VerifyItem>(out var name)
    || name != "verify_items")
{
    return 1;
}
CS
)"
  local -a sdk_packages=(TerraScale)
  local uikit_check=""
  if [[ -f "$pack_dir/nupkg/TerraScale.Apps.UIKit.$version.nupkg" ]]; then
    sdk_packages+=(TerraScale.Apps.UIKit)
    uikit_check="if (typeof(TerraScale.Apps.UIKit.Draft<VerifyItem>).Name.Length == 0) { return 3; }"
  fi
  write_sdk_consumer "$pack_dir/sdk" "$pack_dir/nupkg" "$version" "$codec_check
$uikit_check
using var client = new TerraScale.TerraScaleClient(new Uri(\"http://127.0.0.1:9\"));
return client is null ? 2 : 0;

[TerraScale.TerraScaleCollection(\"verify_items\")]
public sealed record VerifyItem(string Name);" "${sdk_packages[@]}"
  step "sdk/dotnet sdk package consumer"
  dotnet build "$pack_dir/sdk/Consumer.csproj" -c Release -warnaserror -o "$pack_dir/sdk/out"
  dotnet "$pack_dir/sdk/out/Consumer.dll"
  test -s "$pack_dir/sdk/out/TerraScale.dll"
  echo "ok"
)

check_dotnet_cli_package() (
  step "app CLI pack check"
  local pack_dir
  pack_dir="$(mktemp -d "${TMPDIR:-/tmp}/terrascale-app-check.XXXXXX")"
  trap 'rm -rf -- "$pack_dir"' EXIT
  local version
  version="$(verify_package_version)"
  dotnet pack tools/TerraScale.Cli/TerraScale.Cli.csproj -c Release -o "$pack_dir" --no-build -p:PackageVersion="$version"
  dotnet tool install --tool-path "$pack_dir/bin" TerraScale.Cli --version "$version" --add-source "$pack_dir"
  if [[ -z "${DOTNET_ROOT:-}" ]]; then
    DOTNET_ROOT="$(dotnet --list-runtimes | sed -n 's|^Microsoft.NETCore.App [^ ]* \[\(.*\)/shared/Microsoft.NETCore.App\]$|\1|p' | tail -n 1)"
    export DOTNET_ROOT
  fi
  export TS_NO_UPDATE=1 GOPROXY=off GOTOOLCHAIN=local
  if ! go env GOVERSION | grep -Eq '^go1\.(2[6-9]|[3-9][0-9])([.]|$)'; then
    echo "Install Go 1.26 or newer for the offline CLI check." >&2
    exit 1
  fi
  (cd "$pack_dir" && "$pack_dir/bin/ts" new demo --template go-web --json) | jq -e '.template == "go-web" and .language == "go"' >/dev/null
  (cd "$pack_dir/demo" && "$pack_dir/bin/ts" build --json) | jq -e '.bytes > 0 and (.sha256 | length) == 64' >/dev/null
  test -s "$pack_dir/demo/dist/app.wasm"
  "$pack_dir/bin/ts" domain help | grep -F "ts domain verify" >/dev/null
  echo "ok"
)

check_typescript_sdk() {
  step "sdk/ts build & test"
  bun_install sdk/ts
  (cd sdk/ts && bun test && bun run build && bun run typecheck)

  step "sdk/ts pack check"
  local pack_listing entry archive
  archive="$(mktemp -d)"
  (cd sdk/ts && bun pm pack --ignore-scripts --silent --filename "$archive/sdk.tgz")
  pack_listing="$(tar -tzf "$archive/sdk.tgz")"
  rm -f "$archive/sdk.tgz"
  rmdir "$archive"
  for entry in package/dist/{index,signals,react,react-watch,react-pagination,jobs,vector-search}.{js,d.ts}; do
    if ! grep -qxF "$entry" <<< "$pack_listing"; then
      echo "verify: sdk/ts package is missing $entry" >&2
      exit 1
    fi
  done
  if grep -qE '^package/(src|tests|scripts)/' <<< "$pack_listing"; then
    echo "verify: sdk/ts package must ship dist only" >&2
    exit 1
  fi
  echo "ok"
}

check_blood_sdk() {
  step "sdk/blood check"
  if [[ ${GITHUB_ACTIONS:-} == true && ${RUNNER_OS:-} == Linux && ${RUNNER_ARCH:-} == X64 ]]; then
    local version=0.0.28 dir="$verification_logs/blood"
    local sha256=6722f48ec0407017595c0539682077132385607710f1657e3766884a6483365b
    mkdir -p "$dir"
    curl -fsSL --retry 3 --max-time 120 "https://github.com/anomalyco/blood/releases/download/v$version/blood-$version-linux-x86_64.tar.gz" -o "$dir/sdk.tar.gz"
    echo "$sha256  $dir/sdk.tar.gz" | sha256sum --check --strict -
    tar -xzf "$dir/sdk.tar.gz" -C "$dir"
    export PATH="$dir:$PATH"
  fi
  (cd sdk/blood && blood pkg fetch && blood check --frozen && blood test --frozen)
}

check_go_sdk() {
  step "sdk/go vet, build & test"
  (cd sdk/go && CGO_ENABLED=0 go vet ./... && CGO_ENABLED=0 go build ./... && CGO_ENABLED=0 go test ./...)
  if [[ -f sdk/guest-go/go.mod ]]; then
    step "sdk/guest-go vet, build & test"
    (cd sdk/guest-go && CGO_ENABLED=0 go vet ./... && CGO_ENABLED=0 go build ./... && CGO_ENABLED=0 go test ./...)
    (cd sdk/guest-go && GOOS=wasip1 GOARCH=wasm go build ./...)
    local example
    for example in sdk/guest-go/examples/{shop,cache}; do
      (cd "$example" && GOOS=wasip1 GOARCH=wasm go build -buildmode=c-shared -o /dev/null .)
    done
  fi
  echo "ok"
}

check_guest_ts_sdk() {
  step "Guest SDK generated bindings"
  for generator in sdk/guest-{python,swift,c,zig,dart/scripts}/generate.ts; do
    bun "$generator" --check
  done
  step "sdk/guest-ts typecheck and Wasm build"
  bun_install sdk/guest-ts
  (cd sdk/guest-ts && bun run typecheck && bun run build:example)
  echo "ok"
}

check_rust_guest_sdk() {
  if [[ ! -f sdk/guest-rust/Cargo.toml ]]; then
    return
  fi
  step "sdk/guest-rust test, clippy & wasm32-wasip1 check"
  (cd sdk/guest-rust && cargo test --locked --jobs "$(nproc)" && cargo clippy --all-targets -- -D warnings && cargo check --target wasm32-wasip1 --locked)
  local example
  for example in sdk/guest-rust/examples/{invoice,cache}; do
    step "$example wasm32-wasip1 build"
    (cd "$example" && cargo build --release --target wasm32-wasip1 --locked --jobs "$(nproc)")
  done
  echo "ok"
}

check_rust_sdk() {
  step "sdk/rust test & clippy"
  (cd sdk/rust && cargo test --jobs "$(nproc)" && cargo clippy --all-targets -- -D warnings)
  echo "ok"

  step "sdk/rust rustdoc"
  (cd sdk/rust && RUSTDOCFLAGS="-D warnings" cargo doc --no-deps --lib --locked)
  echo "ok"

  if command -v rustup >/dev/null 2>&1; then
    local rust_msrv
    rust_msrv="$(sed -n 's/^rust-version = "\(.*\)"$/\1/p' sdk/rust/Cargo.toml)"
    step "sdk/rust check on rust $rust_msrv"
    if ! grep -q "^$rust_msrv-" <<< "$(rustup toolchain list)"; then
      rustup toolchain install "$rust_msrv" --profile minimal --no-self-update
    fi
    (cd sdk/rust && cargo "+$rust_msrv" check --lib --locked --target-dir target/msrv)
    echo "ok"
  fi
}

rust_sdk_inputs() {
  local dir config rust_msrv
  rust_msrv="$(sed -n 's/^rust-version = "\(.*\)"$/\1/p' sdk/rust/Cargo.toml)"
  {
    declare -f check_rust_sdk
    uname -srm
    env | { grep -E '^(CARGO|RUST|CC|CFLAGS|LD)' || true; } | LC_ALL=C sort
    (cd sdk/rust && rustc -vV && cargo -vV && cargo clippy -V && cc --version)
    if command -v rustup >/dev/null 2>&1; then
      rustup run "$rust_msrv" rustc -vV
    fi
    dir="$PWD/sdk/rust"
    while [[ -n "$dir" ]]; do
      dir="${dir%/*}"
      for config in "$dir/.cargo/config" "$dir/.cargo/config.toml"; do
        if [[ -f "$config" ]]; then sha256sum "$config"; fi
      done
    done
    git ls-files -coz --exclude-standard sdk/rust | LC_ALL=C sort -z | xargs -0 sha256sum
  } | sha256sum | cut -d ' ' -f 1
}

check_or_reuse_rust_sdk() {
  local inputs="" record
  if [[ -n "$verified_root" ]]; then
    inputs="$(rust_sdk_inputs 2>/dev/null)" || inputs=""
  fi
  record="$verified_root/rust-sdk/$inputs"
  if [[ -n "$inputs" && -n "$(find "$record" -mtime -7 2>/dev/null)" ]]; then
    step "sdk/rust"
    echo "ok (every check passed on identical files, tools and settings: $(<"$record"); --fresh repeats them)"
    return
  fi
  check_rust_sdk
  if [[ -n "$inputs" && "$(rust_sdk_inputs 2>/dev/null)" == "$inputs" ]]; then
    mkdir -p "$verified_root/rust-sdk"
    find "$verified_root/rust-sdk" -type f -mtime +7 -delete
    printf '%s in %s\n' "$(date -u +%Y-%m-%dT%H:%M:%SZ)" "$PWD" > "$record.$$"
    mv "$record.$$" "$record"
  fi
}

prepare_e2e() {
  step "e2e typecheck"
  bun_install e2e
  (cd e2e && bun run typecheck)
}

build_typescript_for_e2e() {
  step "sdk/ts build for e2e"
  bun_install sdk/ts
  (cd sdk/ts && bun run build)
}

check_e2e() {
  step "e2e"
  (cd e2e && bun run e2e)
}

verification_logs="$(mktemp -d "${TMPDIR:-/tmp}/terrascale-verify.XXXXXX")"
trap 'rm -rf -- "$verification_logs"' EXIT
declare -A verification_jobs=()

start_check() {
  local check="$1"
  printf 'Running %s\n' "${check//_/ }"
  "$check" > "$verification_logs/$check" 2>&1 &
  verification_jobs["$check"]=$!
}

finish_check() {
  local check="$1" status=0
  if [[ -v verification_jobs["$check"] ]]; then
    wait "${verification_jobs["$check"]}" || status=$?
    cat "$verification_logs/$check" || return
    unset 'verification_jobs[$check]'
  fi
  return "$status"
}

if ((run_dotnet)); then
  start_check build_dotnet
fi
if ((run_sdks)); then
  if [[ -f sdk/ts/package.json ]]; then
    start_check check_typescript_sdk
  fi
  if [[ -f sdk/guest-ts/package.json ]]; then
    start_check check_guest_ts_sdk
  fi
  if [[ -f sdk/blood/workspace.blood ]] && { [[ ${GITHUB_ACTIONS:-} == true ]] || command -v blood >/dev/null 2>&1; }; then
    start_check check_blood_sdk
  fi
  if [[ -f sdk/go/go.mod ]] && command -v go >/dev/null 2>&1; then
    start_check check_go_sdk
  fi
  if [[ -f sdk/rust/Cargo.toml ]] && command -v cargo >/dev/null 2>&1; then
    start_check check_or_reuse_rust_sdk
  fi
  if [[ -f sdk/guest-rust/Cargo.toml ]] && command -v cargo >/dev/null 2>&1; then
    start_check check_rust_guest_sdk
  fi
elif ((run_dotnet && !only_packages)) && [[ -f e2e/package.json && -f sdk/ts/package.json ]]; then
  start_check build_typescript_for_e2e
fi

failed=0
finish_check check_typescript_sdk || failed=1
finish_check build_typescript_for_e2e || failed=1
if ((run_dotnet && !only_packages)) && [[ -f e2e/package.json ]] && ((failed == 0)); then
  start_check prepare_e2e
fi
if finish_check build_dotnet; then
  if ((run_dotnet && run_packages)); then
    if [[ -f sdk/dotnet/TerraScale/TerraScale.csproj ]]; then
      start_check check_dotnet_sdk
    fi
    if [[ -f tools/TerraScale.Cli/TerraScale.Cli.csproj ]]; then
      start_check check_dotnet_cli_package
    fi
  fi
else
  failed=1
fi
finish_check prepare_e2e || failed=1
if ((run_e2e && failed == 0)); then
  start_check check_e2e
fi

for check in check_dotnet_sdk check_dotnet_cli_package check_guest_ts_sdk check_blood_sdk check_go_sdk check_or_reuse_rust_sdk check_rust_guest_sdk check_e2e; do
  finish_check "$check" || failed=1
done
if ((failed)); then
  exit 1
fi

step "verify passed"
