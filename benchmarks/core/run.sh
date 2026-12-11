#!/usr/bin/env bash
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
RUNS="${RUNS:-3}"

SQLITE_SO="$(find "${HOME}/.nuget/packages/sqlite" -path '*/runtimes/linux-x64/native/libe_sqlite3.so' 2>/dev/null | sort -V | tail -n 1)"
if [[ -z "${SQLITE_SO}" ]]; then
  echo "error: libe_sqlite3.so not found in ~/.nuget/packages/sqlite (run dotnet restore first)" >&2
  exit 1
fi
SQLITE_DIR="$(dirname "${SQLITE_SO}")"

if zig version >/dev/null 2>&1; then
  ZIG_CMD=(zig)
elif command -v mise >/dev/null 2>&1; then
  ZIG_CMD=(mise exec zig@0.15.2 -- zig)
else
  echo "error: zig not found in PATH or mise" >&2
  exit 1
fi

echo "==> SQLite native library: ${SQLITE_SO}"
echo "==> Building C# Engine (Release)..."
dotnet build "${ROOT}/csharp/CoreBench.csproj" -c Release -warnaserror -v minimal

echo "==> Building C# Minimal (Release)..."
dotnet build "${ROOT}/csharp-minimal/CoreBenchMinimal.csproj" -c Release -warnaserror -v minimal

echo "==> Building Go (cgo -> libe_sqlite3.so)..."
(
  cd "${ROOT}/go"
  CGO_ENABLED=1 CGO_LDFLAGS="-L${SQLITE_DIR} -Wl,-rpath,${SQLITE_DIR} -le_sqlite3 -lm -ldl" \
    go build -ldflags="-s -w" -o core-bench-go .
)

echo "==> Building Zig (ReleaseFast -> libe_sqlite3.so)..."
(
  cd "${ROOT}/zig"
  "${ZIG_CMD[@]}" build -Doptimize=ReleaseFast -Dsqlite-lib-dir="${SQLITE_DIR}"
)

CS_DLL="${ROOT}/csharp/bin/Release/net11.0/TerraScaleCoreBench.dll"
CSMIN_DLL="${ROOT}/csharp-minimal/bin/Release/net11.0/TerraScaleCoreBenchMinimal.dll"
GO_BIN="${ROOT}/go/core-bench-go"
ZIG_BIN="${ROOT}/zig/zig-out/bin/core-bench-zig"

CS_SIZE="$(du -sb "${ROOT}/csharp/bin/Release/net11.0" | awk '{print $1}')"
CSMIN_SIZE="$(du -sb "${ROOT}/csharp-minimal/bin/Release/net11.0" | awk '{print $1}')"
GO_SIZE="$(stat -c%s "${GO_BIN}")"
ZIG_SIZE="$(stat -c%s "${ZIG_BIN}")"

measure_cold() {
  local mode="$1"
  local samples=()
  for _ in 1 2 3; do
    local td
    td="$(mktemp -d)"
    local t0 t1 ms
    t0="$(date +%s%N)"
    case "${mode}" in
      csharp) dotnet "${CS_DLL}" --data-dir "${td}" --cold-check >/dev/null ;;
      csharp-minimal) dotnet "${CSMIN_DLL}" --data-dir "${td}" --cold-check >/dev/null ;;
      go) "${GO_BIN}" --data-dir "${td}" --cold-check >/dev/null ;;
      zig) "${ZIG_BIN}" --data-dir "${td}" --cold-check >/dev/null ;;
    esac
    t1="$(date +%s%N)"
    rm -rf "${td}"
    ms="$(awk -v a="${t0}" -v b="${t1}" 'BEGIN { printf "%.3f", (b - a) / 1000000.0 }')"
    samples+=("${ms}")
  done
  printf '%s\n' "${samples[@]}" | sort -n | sed -n '2p'
}

echo "==> Measuring cold start (median of 3 spawns)..."
CS_COLD="$(measure_cold csharp)"
CSMIN_COLD="$(measure_cold csharp-minimal)"
GO_COLD="$(measure_cold go)"
ZIG_COLD="$(measure_cold zig)"

TMP_RESULTS="$(mktemp -d)"
trap 'rm -rf "${TMP_RESULTS}"' EXIT

run_bench() {
  local lang="$1"
  local iter="$2"
  local td
  td="$(mktemp -d)"
  case "${lang}" in
    csharp) dotnet "${CS_DLL}" --data-dir "${td}" > "${TMP_RESULTS}/${lang}-${iter}.json" ;;
    csharp-minimal) dotnet "${CSMIN_DLL}" --data-dir "${td}" > "${TMP_RESULTS}/${lang}-${iter}.json" ;;
    go) "${GO_BIN}" --data-dir "${td}" > "${TMP_RESULTS}/${lang}-${iter}.json" ;;
    zig) "${ZIG_BIN}" --data-dir "${td}" > "${TMP_RESULTS}/${lang}-${iter}.json" ;;
  esac
  rm -rf "${td}"
}

for r in $(seq 1 "${RUNS}"); do
  echo "==> Run ${r}/${RUNS} (csharp, csharp-minimal, go, zig)..."
  run_bench csharp "${r}"
  run_bench csharp-minimal "${r}"
  run_bench go "${r}"
  run_bench zig "${r}"
done

python3 - "${TMP_RESULTS}" "${ROOT}/results.json" "${RUNS}" \
  "${CS_COLD}" "${CSMIN_COLD}" "${GO_COLD}" "${ZIG_COLD}" \
  "${CS_SIZE}" "${CSMIN_SIZE}" "${GO_SIZE}" "${ZIG_SIZE}" <<'PY'
import json, os, statistics, sys

tmp_dir, out_path, runs_s, cs_cold, csmin_cold, go_cold, zig_cold, cs_sz, csmin_sz, go_sz, zig_sz = sys.argv[1:]
runs = int(runs_s)
cold_map = {"csharp": float(cs_cold), "csharp-minimal": float(csmin_cold), "go": float(go_cold), "zig": float(zig_cold)}
size_map = {"csharp": int(cs_sz), "csharp-minimal": int(csmin_sz), "go": int(go_sz), "zig": int(zig_sz)}

langs = ["csharp", "csharp-minimal", "go", "zig"]
aggregated = {}

for lang in langs:
    reports = []
    for i in range(1, runs + 1):
        with open(os.path.join(tmp_dir, f"{lang}-{i}.json"), "r", encoding="utf-8") as f:
            reports.append(json.load(f))
    base = reports[0]
    bench_names = [b["name"] for b in base["benchmarks"]]
    merged_benches = []
    for idx, name in enumerate(bench_names):
        rows = [r["benchmarks"][idx] for r in reports]
        merged_benches.append({
            "name": name,
            "ops": rows[0]["ops"],
            "totalMs": round(statistics.median(x["totalMs"] for x in rows), 3),
            "opsPerSec": round(statistics.median(x["opsPerSec"] for x in rows), 1),
            "p50Us": round(statistics.median(x["p50Us"] for x in rows), 2),
            "p95Us": round(statistics.median(x["p95Us"] for x in rows), 2),
            "p99Us": round(statistics.median(x["p99Us"] for x in rows), 2),
            "bytesOut": rows[0]["bytesOut"],
        })
    aggregated[lang] = {
        "lang": lang,
        "runtime": base["runtime"],
        "sqliteVersion": base["sqliteVersion"],
        "coldStartMs": round(cold_map[lang], 3),
        "setupMs": round(statistics.median(r["setupMs"] for r in reports), 3),
        "peakRssMb": round(statistics.median(r["peakRssKb"] for r in reports) / 1024.0, 2),
        "artifactMb": round(size_map[lang] / (1024.0 * 1024.0), 2),
        "benchmarks": merged_benches,
    }

summary = {
    "runs": runs,
    "sqliteVersion": aggregated["csharp"]["sqliteVersion"],
    "languages": aggregated,
}
with open(out_path, "w", encoding="utf-8") as f:
    json.dump(summary, f, indent=2)

print("\n=== TerraScale Core Benchmark (median of", runs, "runs, SQLite", summary["sqliteVersion"], ") ===")
print(f"{'Metric':<20} {'C# Engine':>12} {'C# Minimal':>12} {'Go':>12} {'Zig':>12} {'Go/C#Min':>9} {'Zig/C#Min':>10}")
print("-" * 92)

for i in range(len(aggregated["csharp"]["benchmarks"])):
    ce = aggregated["csharp"]["benchmarks"][i]
    cm = aggregated["csharp-minimal"]["benchmarks"][i]
    g = aggregated["go"]["benchmarks"][i]
    z = aggregated["zig"]["benchmarks"][i]
    gr = g["opsPerSec"] / cm["opsPerSec"] if cm["opsPerSec"] else 0
    zr = z["opsPerSec"] / cm["opsPerSec"] if cm["opsPerSec"] else 0
    print(f"{ce['name']:<20} {ce['opsPerSec']:>10,.1f}/s {cm['opsPerSec']:>10,.1f}/s {g['opsPerSec']:>10,.1f}/s {z['opsPerSec']:>10,.1f}/s {gr:>8.2f}x {zr:>9.2f}x")

print("-" * 92)
print(f"{'p50 latency (us)':<20} {'C# Engine':>12} {'C# Minimal':>12} {'Go':>12} {'Zig':>12}")
for i in range(len(aggregated["csharp"]["benchmarks"])):
    ce = aggregated["csharp"]["benchmarks"][i]
    cm = aggregated["csharp-minimal"]["benchmarks"][i]
    g = aggregated["go"]["benchmarks"][i]
    z = aggregated["zig"]["benchmarks"][i]
    print(f"  {ce['name']:<18} {ce['p50Us']:>10,.1f}us {cm['p50Us']:>10,.1f}us {g['p50Us']:>10,.1f}us {z['p50Us']:>10,.1f}us")

print("-" * 92)
ce_m, cm_m, go_m, zig_m = aggregated["csharp"], aggregated["csharp-minimal"], aggregated["go"], aggregated["zig"]
print(f"{'cold_start (ms)':<20} {ce_m['coldStartMs']:>12.2f} {cm_m['coldStartMs']:>12.2f} {go_m['coldStartMs']:>12.2f} {zig_m['coldStartMs']:>12.2f}")
print(f"{'peak_rss (MB)':<20} {ce_m['peakRssMb']:>12.2f} {cm_m['peakRssMb']:>12.2f} {go_m['peakRssMb']:>12.2f} {zig_m['peakRssMb']:>12.2f}")
print(f"{'artifact_size (MB)':<20} {ce_m['artifactMb']:>12.2f} {cm_m['artifactMb']:>12.2f} {go_m['artifactMb']:>12.2f} {zig_m['artifactMb']:>12.2f}")
print(f"\nSaved: {out_path}")
PY
