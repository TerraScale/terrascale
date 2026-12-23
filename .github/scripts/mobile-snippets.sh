#!/usr/bin/env bash
set -euo pipefail

cd "$(dirname "${BASH_SOURCE[0]}")/../.."

language="${1:-}"
models=src/TerraScale.Docs/Pages/ViewModels
vector=$models/VectorSearchSnippets.cs
realtime=$models/RealtimeSnippets.cs
install=$models/SourceInstallSnippets.cs
aggregate=$models/AggregateSdkSnippets.cs

snippet() {
  awk -v opening="$2" '
    !inside && index($0, opening) { inside = 1; next }
    inside && /^[[:space:]]*"""/ { found = 1; exit }
    inside {
      if (!indent && match($0, /[^ ]/)) indent = RSTART
      print substr($0, indent ? indent : 1)
    }
    END { exit !found }
  ' "$1" || { echo "mobile-snippets: no closed snippet after $2 in $1" >&2; exit 1; }
}

case "$language" in
  swift)
    name=Swift
    out=sdk/swift/Tests/TerraScaleTests/DocsSnippets
    extension=swift
    context='import TerraScale

private let tickets = try! TerraScaleClient(url: "http://127.0.0.1:1").db("main").collection("tickets")

private func render(_ items: [StoredDocument<[String: JSONValue]>]) {}
'
    ;;
  kotlin)
    name=Kotlin
    out=sdk/kotlin/src/test/kotlin/docs
    extension=kt
    context='package docs

import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.launch
import kotlinx.serialization.json.JsonObject
import tech.terrascale.sdk.StoredDocument
import tech.terrascale.sdk.TerraScaleClient

private val tickets = TerraScaleClient(url = "http://127.0.0.1:1").db("main").collection("tickets")

private fun render(items: List<StoredDocument<JsonObject>>) = check(items.size >= 0)
'
    ;;
  dart)
    name=Dart
    out=sdk/dart/tool/docs
    extension=dart
    context="import 'package:terrascale/terrascale.dart';

final tickets = TerraScaleClient(url: 'http://127.0.0.1:1').db('main').collection('tickets');

void render(List<StoredDocument<JsonMap>> items) {}

void showError(Object error) {}
"
    ;;
  *)
    echo "usage: .github/scripts/mobile-snippets.sh swift|kotlin|dart" >&2
    exit 2
    ;;
esac

unknown="$(grep -rlE "\"$name\", \"$name\"" src/TerraScale.Docs --include='*.cs' --include='*.razor' | grep -vxF -e "$vector" -e "$realtime" -e "$install" -e "$aggregate" || true)"
if [[ -n "$unknown" ]]; then
  echo "mobile-snippets: $unknown has $name snippets that are not compiled; add the file here and to the paths of mobile-sdks.yml" >&2
  exit 1
fi

mkdir -p "$out"
snippet "$vector" "const string $name = \"\"\"" > "$out/VectorSearch.$extension"
snippet "$aggregate" "const string $name = \"\"\"" > "$out/Aggregate.$extension"
{
  printf '%s\n' "$context"
  snippet "$realtime" "new(\"$name\", \"$name\", \"\"\""
} > "$out/Realtime.$extension"
wc -l "$out"/*
