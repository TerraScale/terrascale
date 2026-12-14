#!/usr/bin/env bash
set -euo pipefail

cd "$(dirname "${BASH_SOURCE[0]}")/.."

run_e2e=0
run_dotnet=1
run_sdks=1
usage="usage: scripts/verify.sh [--e2e] [--skip-sdks | --only-sdks]"
for arg in "$@"; do
  case "$arg" in
    --e2e) run_e2e=1 ;;
    --skip-sdks) run_sdks=0 ;;
    --only-sdks) run_dotnet=0 ;;
    -h|--help)
      echo "$usage"
      echo "  --e2e         also run the minimal critical e2e suite"
      echo "  --skip-sdks   skip the TypeScript, Go and Rust SDK checks"
      echo "  --only-sdks   run only the policy checks and the TypeScript, Go and Rust SDK checks"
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

step() {
  printf '\n==> %s\n' "$*"
}

roots=()
for root in src sdk tools ts examples/Trainer/App e2e scripts .github Makefile Dockerfile .dockerignore; do
  if [[ -e "$root" ]]; then
    roots+=("$root")
  fi
done

files=()
if ((${#roots[@]} > 0)); then
  mapfile -d '' files < <(
    find "${roots[@]}" \
      \( -name node_modules -o -name bin -o -name obj -o -name dist -o -name target -o -name .cache -o -name .terrascale-data \) -prune \
      -o -type f -print0
  )
fi

step "zero-comment check"
code_comment_awk="$(cat <<'AWK'
FNR == 1 {
  inside = 0
  delim = FILENAME ~ /\.cs$/ ? "\"\"\"" : "`"
}
FILENAME ~ /\.(cs|ts|tsx|js|mjs|go)$/ {
  line = $0
  gsub(/\\`/, "", line)
  count = gsub(delim, "", line)
  hit = !inside && $0 ~ /^[[:space:]]*(\/\/|\/\*|\*[[:space:]]|\*\/|\*$)/
  if (count % 2 == 1) inside = !inside
}
FILENAME ~ /\.rs$/ { hit = $0 ~ /^[[:space:]]*(\/\/|\/\*|\*[[:space:]]|\*\/|\*$)/ }
FILENAME ~ /\.(yml|yaml)$|(^|\/)(Makefile|Dockerfile|\.dockerignore)$/ { hit = $0 ~ /^[[:space:]]*#/ }
FILENAME ~ /\.css$/ { hit = index($0, "/*") != 0 }
FILENAME ~ /\.razor$/ { hit = index($0, "@*") != 0 }
FILENAME ~ /\.sh$|(^|\/)ts$/ { hit = FNR > 1 && $0 ~ /^[[:space:]]*#/ }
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
    scripts/verify.sh|.github/actions/ocir-login/action.yml|*/AGENTS.md|*/package-lock.json|package-lock.json|*/Cargo.lock|Cargo.lock) continue ;;
  esac
  leak_files+=("$file")
done
leaks=""
if ((${#leak_files[@]} > 0)); then
  leaks="$(grep -IniHE "$legacy_pattern" "${leak_files[@]}" || true)"
fi
if [[ -n "$leaks" ]]; then
  printf '%s\n' "$leaks" >&2
  echo "verify: legacy references found" >&2
  exit 1
fi
echo "ok"

max_lines=800
source_roots=()
for root in src sdk tools examples/Trainer/App; do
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
      \( -name node_modules -o -name bin -o -name obj -o -name dist -o -name target -o -name .cache \) -prune \
      -o -type f \( -name '*.cs' -o -name '*.razor' -o -name '*.ts' -o -name '*.mjs' -o -name '*.go' -o -name '*.rs' \) \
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
    echo "verify: $ui_project must reference TerraScale.Sdk / TerraScale.Ui only, never TerraScale.Engine or TerraScale.Server" >&2
    exit 1
  fi
done
echo "ok"

bun_install() {
  if [[ ! -d "$1/node_modules" ]]; then
    (cd "$1" && (bun install --frozen-lockfile || bun install))
  fi
}

build_dotnet() {
  step "solution release build"
  local -a cache_args=()
  if [[ -n "${TS_COMPILE_CACHE:-}" ]]; then
    cache_args+=("-p:CustomAfterMicrosoftCommonTargets=$PWD/.github/scripts/CompileCache.targets")
  fi
  dotnet build TerraScale.slnx -c Release -warnaserror "${cache_args[@]}"
  if [[ -d sdk/dotnet ]]; then
    local solution_projects project
    local -a sdk_projects
    solution_projects="$(dotnet sln TerraScale.slnx list)"
    mapfile -t sdk_projects < <(find sdk/dotnet \( -name bin -o -name obj \) -prune -o -type f -name '*.csproj' -print | sort)
    for project in "${sdk_projects[@]}"; do
      if ! grep -Fxq -- "$project" <<< "$solution_projects"; then
        step "sdk build $project"
        dotnet build "$project" -c Release -warnaserror
      fi
    done
  fi
}

check_dotnet_sdk_package() (
  step "sdk/dotnet pack check"
  local pack_dir
  pack_dir="$(mktemp -d "${TMPDIR:-/tmp}/terrascale-pack-check.XXXXXX")"
  trap 'rm -rf -- "$pack_dir"' EXIT
  dotnet pack sdk/dotnet/TerraScale.Sdk/TerraScale.Sdk.csproj -c Release -o "$pack_dir" --no-build
  local nupkg_path="" snupkg_path="" candidate nupkg_listing
  for candidate in "$pack_dir"/TerraScale.Sdk.*.nupkg; do
    if [[ -f "$candidate" ]]; then
      nupkg_path="$candidate"
    fi
  done
  for candidate in "$pack_dir"/TerraScale.Sdk.*.snupkg; do
    if [[ -f "$candidate" ]]; then
      snupkg_path="$candidate"
    fi
  done
  if [[ -z "$nupkg_path" || -z "$snupkg_path" ]]; then
    ls -la "$pack_dir" >&2
    echo "verify: dotnet pack did not produce TerraScale.Sdk .nupkg and .snupkg" >&2
    exit 1
  fi
  nupkg_listing="$(unzip -l "$nupkg_path")"
  if ! grep -qF 'analyzers/dotnet/cs/TerraScale.Sdk.Generators.dll' <<< "$nupkg_listing"; then
    printf '%s\n' "$nupkg_listing" >&2
    echo "verify: TerraScale.Sdk .nupkg is missing analyzers/dotnet/cs/TerraScale.Sdk.Generators.dll" >&2
    exit 1
  fi
  echo "ok"
)

check_dotnet_cli_package() (
  step "app CLI pack check"
  local pack_dir
  pack_dir="$(mktemp -d "${TMPDIR:-/tmp}/terrascale-app-check.XXXXXX")"
  trap 'rm -rf -- "$pack_dir"' EXIT
  local version
  version="0.1.0-verify.$(date +%s).$$"
  dotnet pack tools/TerraScale.Cli/TerraScale.Cli.csproj -c Release -o "$pack_dir" --no-build -p:PackageVersion="$version"
  dotnet tool install --tool-path "$pack_dir/bin" TerraScale.Cli --version "$version" --add-source "$pack_dir"
  "$pack_dir/bin/ts" new "$pack_dir/demo"
  test -s "$pack_dir/demo/TerraScale/application.wit"
  test -s "$pack_dir/demo/TerraScale/Storage.cs"
  echo "ok"
)

check_typescript_sdk() {
  step "sdk/ts build & test"
  bun_install sdk/ts
  (cd sdk/ts && bun test && bun run build && bun run typecheck)

  step "sdk/ts pack check"
  local pack_listing
  pack_listing="$(cd sdk/ts && npm pack --dry-run --json --ignore-scripts)"
  if ! grep -q '"path": "dist/index.js"' <<< "$pack_listing" || ! grep -q '"path": "dist/index.d.ts"' <<< "$pack_listing" || ! grep -q '"path": "dist/react.js"' <<< "$pack_listing"; then
    printf '%s\n' "$pack_listing" >&2
    echo "verify: npm pack for sdk/ts is missing dist/index.js, dist/index.d.ts, or dist/react.js" >&2
    exit 1
  fi
  if grep -qE '"path": "(src|tests|scripts)/' <<< "$pack_listing"; then
    echo "verify: npm pack for sdk/ts must ship dist only" >&2
    exit 1
  fi
  echo "ok"
}

check_go_sdk() {
  step "sdk/go vet & build"
  (cd sdk/go && CGO_ENABLED=0 go vet ./... && CGO_ENABLED=0 go build ./...)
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
  if [[ -f sdk/go/go.mod ]] && command -v go >/dev/null 2>&1; then
    start_check check_go_sdk
  fi
  if [[ -f sdk/rust/Cargo.toml ]] && command -v cargo >/dev/null 2>&1; then
    start_check check_rust_sdk
  fi
elif ((run_dotnet)) && [[ -f e2e/package.json && -f sdk/ts/package.json ]]; then
  start_check build_typescript_for_e2e
fi

failed=0
finish_check check_typescript_sdk || failed=1
finish_check build_typescript_for_e2e || failed=1
if ((run_dotnet)) && [[ -f e2e/package.json ]] && ((failed == 0)); then
  start_check prepare_e2e
fi
if finish_check build_dotnet; then
  if ((run_dotnet)); then
    if [[ -f sdk/dotnet/TerraScale.Sdk/TerraScale.Sdk.csproj ]]; then
      start_check check_dotnet_sdk_package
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

for check in check_dotnet_sdk_package check_dotnet_cli_package check_go_sdk check_rust_sdk check_e2e; do
  finish_check "$check" || failed=1
done
if ((failed)); then
  exit 1
fi

step "verify passed"
