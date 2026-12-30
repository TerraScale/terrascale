#!/usr/bin/env bash
set -euo pipefail

cd "$(dirname "${BASH_SOURCE[0]}")/../.."

language="${1:-}"
models=src/TerraScale.Docs/Pages/ViewModels
vector=$models/VectorSearchSnippets.cs
realtime=$models/RealtimeSnippets.cs
install=$models/SourceInstallSnippets.cs
aggregate=$models/AggregateSdkSnippets.cs
queues=$models/QueuesSnippets.Sdk.cs
functions=$models/FunctionsSnippets.cs
checks=$models/TransactionCheckSnippets.cs
topics=$models/QueuesSnippets.Topics.cs
app_sdk=src/TerraScale.Docs/Pages/Views/AppsDeployPage.razor

snippet() {
  awk -v opening="$2" -v nth="${3:-1}" '
    !inside && index($0, opening) && ++seen == nth { inside = 1; next }
    inside && /^[[:space:]]*"""/ { found = 1; exit }
    inside {
      if (!indent && match($0, /[^ ]/)) indent = RSTART
      print substr($0, indent ? indent : 1)
    }
    END { exit !found }
  ' "$1" || { echo "mobile-snippets: no closed snippet after $2 in $1" >&2; exit 1; }
}

queue_file() {
  local produce consume acktx
  produce="$(snippet "$queues" "new(\"$name\", \"$name\", \"\"\"" 1)"
  consume="$(snippet "$queues" "new(\"$name\", \"$name\", \"\"\"" 2)"
  acktx="$(snippet "$queues" "new(\"$name\", \"$name\", \"\"\"" 3)"
  [[ $name != Kotlin ]] || printf 'package docs\n\n'
  grep -hE '^import ' <<< "$produce"$'\n'"$consume"$'\n'"$acktx" | sort -u
  sed -E -e '/^import /d' -e '/^(val|final|let) client = /,$d' <<< "$produce"
  printf '%s\n' "$queue_helpers"
  sed -nE '/^(val|final|let) client = /,$p' <<< "$produce"
  sed '/^import /d' <<< "$consume"
  printf '}\n\n%s\n' "$acktx_header"
  sed '/^import /d' <<< "$acktx"
  printf '}\n'
}

function_file() {
  local body
  body="$(snippet "$functions" "new(\"$name\", \"$name\", \"\"\"")"
  [[ $name != Kotlin ]] || printf 'package docs\n\n'
  grep -E '^import ' <<< "$body" | sort -u
  printf '%s\n' "$function_header"
  sed '/^import /d' <<< "$body"
  printf '}\n'
}

check_file() {
  local body
  body="$(snippet "$checks" "new(\"$name\", \"$name\", \"\"\"")"
  [[ $name != Kotlin ]] || printf 'package docs\n\n'
  { grep -E '^import ' <<< "$body" || true; printf '%s\n' "$client_import"; } | sort -u
  printf '%s\n' "${acktx_header/ackInTransactionExample/checkInTransactionExample}"
  sed '/^import /d' <<< "$body"
  printf '}\n'
}

topic_file() {
  local body
  body="$(snippet "$topics" "new(\"$name\", \"$name\", \"\"\"")"
  [[ $name != Kotlin ]] || printf 'package docs\n\n'
  { grep -E '^import ' <<< "$body" || true; printf '%s\n' "$client_import"; } | sort -u
  printf '%s\n' "${acktx_header/ackInTransactionExample/topicExample}"
  sed '/^import /d' <<< "$body"
  printf '}\n'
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
    queue_helpers='
private func fetchSessionTokenFromYourBackend() async throws -> String { "" }

private func sendEmailOnce(id: String, body: JSONValue) async throws {}

func queueExamples(projectId: String) async throws {'
    function_header='
private func fetchSessionTokenFromYourBackend() async throws -> String { "" }

func functionExample(projectId: String) async throws {'
    client_import='import TerraScale'
    acktx_header='func ackInTransactionExample(client: TerraScaleClient) async throws {'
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
    queue_helpers='
private suspend fun fetchSessionTokenFromYourBackend(): String = ""

private suspend fun sendEmailOnce(id: String, job: EmailJob) = check(id.isNotEmpty() && job.to.isNotEmpty())

suspend fun queueExamples(projectId: String) {'
    function_header='
private suspend fun fetchSessionTokenFromYourBackend(): String = ""

suspend fun functionExample(projectId: String) {'
    client_import='import tech.terrascale.sdk.TerraScaleClient'
    acktx_header='suspend fun ackInTransactionExample(client: TerraScaleClient) {'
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
    queue_helpers="
Future<String> fetchSessionTokenFromYourBackend() async => '';

Future<void> sendEmailOnce(String id, Object? body) async {}

Future<void> queueExamples(String projectId) async {"
    function_header="
Future<String> fetchSessionTokenFromYourBackend() async => '';

Future<void> functionExample(String projectId) async {"
    client_import="import 'package:terrascale/terrascale.dart';"
    acktx_header='Future<void> ackInTransactionExample(TerraScaleClient client) async {'
    ;;
  *)
    echo "usage: .github/scripts/mobile-snippets.sh swift|kotlin|dart" >&2
    exit 2
    ;;
esac

unknown="$(grep -rlE "\"$name\", \"$name\"" src/TerraScale.Docs --include='*.cs' --include='*.razor' | grep -vxF -e "$vector" -e "$realtime" -e "$install" -e "$aggregate" -e "$queues" -e "$functions" -e "$checks" -e "$topics" -e "$app_sdk" || true)"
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
queue_file > "$out/Queues.$extension"
function_file > "$out/Functions.$extension"
check_file > "$out/TransactionCheck.$extension"
topic_file > "$out/Topics.$extension"
wc -l "$out"/*
