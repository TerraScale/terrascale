#!/usr/bin/env bash
set -euo pipefail

session=${OCI_API_SESSION:?OCI_API_SESSION is required}
compartments=${OCIR_COMPARTMENTS:?OCIR_COMPARTMENTS is required}
retain=${OCIR_RETAIN:-20}
namespace=${OCIR_NAMESPACE:?OCIR_NAMESPACE is required}
repository=terrascale/terrascale
regions=(sa-saopaulo-1 eu-frankfurt-1 us-sanjose-1)
keep=$(printf '%s\n' "$@" | jq -Rsc 'split("\n") | map(select(test("^sha256:[0-9a-f]{64}$")))')

[[ $retain =~ ^[0-9]+$ ]] && (( retain >= 5 )) || exit 2
[[ -r $session/key.pem && -r $session/upst ]] || exit 2
(( $(jq 'length' <<< "$keep") > 0 )) || exit 2

request() {
  local method=$1 host=$2 target=$3 out=$4 date signature cfg status
  date=$(LC_ALL=C date -u '+%a, %d %b %Y %H:%M:%S GMT')
  signature=$(printf 'date: %s\n(request-target): %s %s\nhost: %s' "$date" "${method,,}" "$target" "$host" | openssl dgst -sha256 -sign "$session/key.pem" | base64 -w0)
  cfg=$(mktemp -p "$session")
  printf 'header = "date: %s"\n' "$date" > "$cfg"
  printf 'header = "Authorization: Signature version=\\"1\\",headers=\\"date (request-target) host\\",keyId=\\"ST$%s\\",algorithm=\\"rsa-sha256\\",signature=\\"%s\\""\n' "$(<"$session/upst")" "$signature" >> "$cfg"
  status=$(curl -sS --max-time 30 -X "$method" -D "$out.headers" -o "$out" -w '%{http_code}' -K "$cfg" "https://$host$target")
  rm -f "$cfg"
  if [[ ! $status =~ ^2[0-9]{2}$ ]]; then
    echo "::error::$method https://$host$target failed (HTTP $status): $(head -c 300 "$out")" >&2
    return 1
  fi
}

prune_region() {
  local region=$1 host compartment work page target ids id registry deleted=0
  host="artifacts.$region.oci.oraclecloud.com"
  compartment=$(jq -er --arg region "$region" '.[$region] | select(test("^ocid1[.]compartment[.]"))' <<< "$compartments")
  work=$(mktemp -d)
  echo '[]' > "$work/images.json"
  page=
  while :; do
    target="/20160918/container/images?compartmentId=$compartment&repositoryName=$(jq -rn --arg r "$repository" '$r | @uri')&lifecycleState=AVAILABLE&limit=100${page:+&page=$page}"
    request GET "$host" "$target" "$work/page.json"
    jq -s '.[0] + .[1].items' "$work/images.json" "$work/page.json" > "$work/merged.json"
    mv "$work/merged.json" "$work/images.json"
    page=$(awk 'tolower($1) == "opc-next-page:" {print $2}' "$work/page.json.headers" | tr -d '\r')
    [[ -n $page ]] || break
    page=$(jq -rn --arg p "$page" '$p | @uri')
  done
  jq -e --argjson keep "$keep" '[.[].digest] as $present | all($keep[]; . as $d | $present | index($d))' "$work/images.json" >/dev/null || {
    echo "::error::$region is missing a protected digest from $keep; refusing to prune" >&2
    return 1
  }
  registry="$region.ocir.io/$namespace/$repository"
  mkdir "$work/manifests"
  jq -r '[.[].digest] | unique[]' "$work/images.json" |
    xargs -P 8 -I '{}' bash -c 'oras manifest fetch "$1" > "$2"' _ "$registry@{}" "$work/manifests/{}"
  jq -n 'reduce inputs as $manifest ({}; .[input_filename | split("/") | last] = [$manifest.manifests[]?.digest])' "$work/manifests"/* > "$work/children.json"
  ids=$(jq -r --argjson keep "$keep" --argjson retain "$retain" --slurpfile children "$work/children.json" '
    $children[0] as $children
    | ([$children[][]] | unique) as $nested
    | (sort_by(.timeCreated) | reverse) as $images
    | (reduce ($images[].digest | select(. as $d | $nested | index($d) | not)) as $d ([]; if index($d) then . else . + [$d] end)) as $revisions
    | ($revisions[:$retain] + [$images[] | select(.version == "main") | .digest] + $keep) as $roots
    | ($roots + [$roots[] | $children[.][]?]) as $live
    | [$images[] | select(.digest as $d | $live | index($d) | not)]
    | sort_by($children[.digest] | length == 0)
    | .[].id' "$work/images.json")
  for id in $ids; do
    [[ $id =~ ^ocid1[.]containerimage[.] ]] || return 1
    request DELETE "$host" "/20160918/container/images/$id" "$work/delete.json"
    deleted=$((deleted + 1))
  done
  echo "$region: kept $(( $(jq length "$work/images.json") - deleted )), deleted $deleted" | tee -a "${GITHUB_STEP_SUMMARY:-/dev/null}"
  rm -rf "$work"
}

pids=()
for region in "${regions[@]}"; do
  prune_region "$region" &
  pids+=("$!")
done
failed=0
for pid in "${pids[@]}"; do
  wait "$pid" || failed=1
done
exit "$failed"
