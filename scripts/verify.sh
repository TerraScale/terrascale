#!/usr/bin/env bash
set -euo pipefail

cd "$(dirname "${BASH_SOURCE[0]}")/.."

run_e2e=0
for arg in "$@"; do
  case "$arg" in
    --e2e) run_e2e=1 ;;
    -h|--help)
      echo "usage: scripts/verify.sh [--e2e]"
      exit 0
      ;;
    *)
      echo "verify: unknown argument '$arg'" >&2
      echo "usage: scripts/verify.sh [--e2e]" >&2
      exit 2
      ;;
  esac
done

step() {
  printf '\n==> %s\n' "$*"
}

roots=()
for root in src sdk sites e2e scripts .github Makefile; do
  if [[ -e "$root" ]]; then
    roots+=("$root")
  fi
done

files=()
if ((${#roots[@]} > 0)); then
  mapfile -d '' files < <(
    find "${roots[@]}" \
      \( -name node_modules -o -name bin -o -name obj -o -name dist -o -name .svelte-kit -o -name .wrangler -o -name .terrascale-data \
         -o -path '*/.vitepress/dist' -o -path '*/.vitepress/cache' \) -prune \
      -o -type f -print0
  )
fi

step "zero-comment check"
code_comment_awk="$(cat <<'AWK'
{
  line = $0
  gsub(/\\`/, "", line)
  count = gsub(delim, "", line)
}
!inside && $0 ~ /^[[:space:]]*(\/\/|\/\*|\*[[:space:]]|\*\/|\*$)/ { print FNR ":" $0 }
count % 2 == 1 { inside = !inside }
AWK
)"
comment_hits=()
for file in "${files[@]}"; do
  name="${file##*/}"
  case "$name" in
    *.lock|package-lock.json|packages.lock.json|*.md|*.svg) continue ;;
  esac
  hits=""
  case "$name" in
    *.cs)
      hits="$(awk -v delim='"""' "$code_comment_awk" "$file")"
      ;;
    *.ts|*.tsx|*.js|*.mjs)
      hits="$(awk -v delim='`' "$code_comment_awk" "$file")"
      ;;
    *.yml|*.yaml|Makefile|wrangler.toml)
      hits="$(grep -nE '^[[:space:]]*#' "$file" || true)"
      ;;
    *.sh)
      hits="$(awk 'FNR > 1 && /^[[:space:]]*#/ { print FNR ":" $0 }' "$file")"
      ;;
  esac
  if [[ -n "$hits" ]]; then
    while IFS= read -r line; do
      comment_hits+=("$file:$line")
    done <<< "$hits"
  fi
done
if ((${#comment_hits[@]} > 0)); then
  printf '%s\n' "${comment_hits[@]}" >&2
  echo "verify: ${#comment_hits[@]} comment line(s) found" >&2
  exit 1
fi
echo "ok"

step "legacy leak check"
legacy_pattern='[/]v1[/]|[p]ostgres|[n]pgsql|[e]ntityframework|[e]fcore|[d]apper|[d]rizzle|[p]risma|sites[/]landing|sites[/]status'
leak_files=()
for file in "${files[@]}"; do
  case "$file" in
    scripts/verify.sh|*/package-lock.json|package-lock.json|*/packages.lock.json|packages.lock.json) continue ;;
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
for root in src sdk; do
  if [[ -d "$root" ]]; then
    source_roots+=("$root")
  fi
done
size_roots=("${source_roots[@]}")
if [[ -d e2e ]]; then
  size_roots+=(e2e)
fi

step "file size check (<= $max_lines lines)"
oversized=()
if ((${#size_roots[@]} > 0)); then
  while IFS= read -r -d '' file; do
    lines="$(wc -l < "$file")"
    if ((lines > max_lines)); then
      oversized+=("$file: $lines lines")
    fi
  done < <(
    find "${size_roots[@]}" \
      \( -name node_modules -o -name bin -o -name obj -o -name dist \) -prune \
      -o -type f \( -name '*.cs' -o -name '*.razor' -o -name '*.ts' -o -name '*.mjs' \) -print0
  )
fi
if ((${#oversized[@]} > 0)); then
  printf '%s\n' "${oversized[@]}" >&2
  echo "verify: ${#oversized[@]} file(s) exceed $max_lines lines" >&2
  exit 1
fi
echo "ok"

step "forbidden file check"
forbidden=""
if ((${#source_roots[@]} > 0)); then
  forbidden="$(
    find "${source_roots[@]}" \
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

step "dashboard dependency check"
dashboard_project=src/TerraScale.Dashboard/TerraScale.Dashboard.csproj
if [[ ! -f "$dashboard_project" ]]; then
  echo "verify: $dashboard_project is missing" >&2
  exit 1
fi
dashboard_leaks="$(grep -nE 'TerraScale\.(Engine|Server)' "$dashboard_project" || true)"
if [[ -n "$dashboard_leaks" ]]; then
  printf '%s\n' "$dashboard_leaks" >&2
  echo "verify: $dashboard_project must reference TerraScale.Sdk only, never TerraScale.Engine or TerraScale.Server" >&2
  exit 1
fi
echo "ok"

npm_install() {
  if [[ ! -d "$1/node_modules" ]]; then
    if [[ -f "$1/package-lock.json" ]]; then
      (cd "$1" && npm ci)
    else
      (cd "$1" && npm install)
    fi
  fi
}

step "solution release build"
dotnet build TerraScale.slnx -c Release -warnaserror

if [[ -d sdk/dotnet ]]; then
  mapfile -t sdk_projects < <(find sdk/dotnet \( -name bin -o -name obj \) -prune -o -type f -name '*.csproj' -print | sort)
  for project in "${sdk_projects[@]}"; do
    step "sdk build $project"
    dotnet build "$project" -c Release -warnaserror
  done
fi

if [[ -f sdk/ts/package.json ]]; then
  step "sdk/ts build"
  npm_install sdk/ts
  (cd sdk/ts && npm run build)
fi

if [[ -f sites/docs/package.json ]]; then
  step "sites/docs build"
  npm_install sites/docs
  (cd sites/docs && npm run build)
fi

if [[ -f e2e/package.json ]]; then
  step "e2e typecheck"
  npm_install e2e
  (cd e2e && npm run typecheck)
fi

if ((run_e2e)); then
  step "e2e"
  (cd e2e && npm run e2e)
fi

step "verify passed"
