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

TMP_WORK="$(mktemp -d)"
trap 'rm -rf "${TMP_WORK}"' EXIT
TMP_RESULTS="${TMP_WORK}/results"
TMP_PUB_CS="${TMP_WORK}/pub-csharp"
TMP_PUB_CSMIN="${TMP_WORK}/pub-csharp-minimal"
mkdir -p "${TMP_RESULTS}" "${TMP_PUB_CS}" "${TMP_PUB_CSMIN}"

echo "==> SQLite native library: ${SQLITE_SO}"
echo "==> Building C# Engine (Release)..."
dotnet build "${ROOT}/csharp/CoreBench.csproj" -c Release -warnaserror -v minimal
dotnet publish "${ROOT}/csharp/CoreBench.csproj" -c Release -r linux-x64 --no-self-contained -p:DebugType=None -p:DebugSymbols=false -v quiet -o "${TMP_PUB_CS}"

echo "==> Building C# Minimal (Release)..."
dotnet build "${ROOT}/csharp-minimal/CoreBenchMinimal.csproj" -c Release -warnaserror -v minimal
dotnet publish "${ROOT}/csharp-minimal/CoreBenchMinimal.csproj" -c Release -r linux-x64 --no-self-contained -p:DebugType=None -p:DebugSymbols=false -v quiet -o "${TMP_PUB_CSMIN}"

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

SQLITE_SIZE="$(stat -c%s "${SQLITE_SO}")"
CS_BIN_SIZE="$(find "${TMP_PUB_CS}" -maxdepth 1 -type f -name '*.dll' -printf '%s\n' | awk '{s+=$1} END {print s+0}')"
CS_DEPLOY_SIZE="$(du -sb "${TMP_PUB_CS}" | awk '{print $1}')"
CSMIN_BIN_SIZE="$(find "${TMP_PUB_CSMIN}" -maxdepth 1 -type f -name '*.dll' -printf '%s\n' | awk '{s+=$1} END {print s+0}')"
CSMIN_DEPLOY_SIZE="$(du -sb "${TMP_PUB_CSMIN}" | awk '{print $1}')"
GO_BIN_SIZE="$(stat -c%s "${GO_BIN}")"
GO_DEPLOY_SIZE="$((GO_BIN_SIZE + SQLITE_SIZE))"
ZIG_BIN_SIZE="$(stat -c%s "${ZIG_BIN}")"
ZIG_DEPLOY_SIZE="$((ZIG_BIN_SIZE + SQLITE_SIZE))"

ENGINES=(csharp csharp-minimal go zig)

measure_cold_once() {
  local mode="$1"
  local td t0 t1 ms
  td="$(mktemp -d)"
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
  echo "${ms}" >> "${TMP_RESULTS}/cold-${mode}.txt"
}

echo "==> Measuring cold start (interleaved, median of 3 spawns)..."
for ((c = 0; c < 3; c++)); do
  for ((k = 0; k < 4; k++)); do
    measure_cold_once "${ENGINES[$(((c + k) % 4))]}"
  done
done

CS_COLD="$(sort -n "${TMP_RESULTS}/cold-csharp.txt" | sed -n '2p')"
CSMIN_COLD="$(sort -n "${TMP_RESULTS}/cold-csharp-minimal.txt" | sed -n '2p')"
GO_COLD="$(sort -n "${TMP_RESULTS}/cold-go.txt" | sed -n '2p')"
ZIG_COLD="$(sort -n "${TMP_RESULTS}/cold-zig.txt" | sed -n '2p')"

run_bench() {
  local eng="$1"
  local iter="$2"
  local td
  td="$(mktemp -d)"
  case "${eng}" in
    csharp) dotnet "${CS_DLL}" --data-dir "${td}" > "${TMP_RESULTS}/${eng}-${iter}.json" ;;
    csharp-minimal) dotnet "${CSMIN_DLL}" --data-dir "${td}" > "${TMP_RESULTS}/${eng}-${iter}.json" ;;
    go) "${GO_BIN}" --data-dir "${td}" > "${TMP_RESULTS}/${eng}-${iter}.json" ;;
    zig) "${ZIG_BIN}" --data-dir "${td}" > "${TMP_RESULTS}/${eng}-${iter}.json" ;;
  esac
  rm -rf "${td}"
}

for ((r = 0; r < RUNS; r++)); do
  ORDER=()
  for ((k = 0; k < 4; k++)); do
    ORDER+=("${ENGINES[$(((r + k) % 4))]}")
  done
  echo "==> Run $((r + 1))/${RUNS} (${ORDER[*]})..."
  for eng in "${ORDER[@]}"; do
    run_bench "${eng}" "$((r + 1))"
  done
done

python3 - "${TMP_RESULTS}" "${ROOT}/results.json" "${RUNS}" "${SQLITE_SO}" \
  "${CS_COLD}" "${CSMIN_COLD}" "${GO_COLD}" "${ZIG_COLD}" \
  "${CS_BIN_SIZE}" "${CSMIN_BIN_SIZE}" "${GO_BIN_SIZE}" "${ZIG_BIN_SIZE}" \
  "${CS_DEPLOY_SIZE}" "${CSMIN_DEPLOY_SIZE}" "${GO_DEPLOY_SIZE}" "${ZIG_DEPLOY_SIZE}" <<'PY'
import ctypes, json, os, statistics, sys

(
    tmp_dir, out_path, runs_s, sqlite_so,
    cs_cold, csmin_cold, go_cold, zig_cold,
    cs_bin, csmin_bin, go_bin, zig_bin,
    cs_dep, csmin_dep, go_dep, zig_dep,
) = sys.argv[1:]

runs = int(runs_s)
cold_map = {
    "csharp": float(cs_cold),
    "csharp-minimal": float(csmin_cold),
    "go": float(go_cold),
    "zig": float(zig_cold),
}
bin_size_map = {
    "csharp": int(cs_bin),
    "csharp-minimal": int(csmin_bin),
    "go": int(go_bin),
    "zig": int(zig_bin),
}
deploy_size_map = {
    "csharp": int(cs_dep),
    "csharp-minimal": int(csmin_dep),
    "go": int(go_dep),
    "zig": int(zig_dep),
}

sqlite_ver = ""
try:
    lib = ctypes.CDLL(sqlite_so)
    lib.sqlite3_libversion.restype = ctypes.c_char_p
    raw_ver = lib.sqlite3_libversion()
    if raw_ver:
        sqlite_ver = raw_ver.decode("utf-8")
except Exception:
    sqlite_ver = ""

engines = ["csharp", "csharp-minimal", "go", "zig"]
aggregated = {}

for eng in engines:
    reports = []
    for i in range(1, runs + 1):
        with open(os.path.join(tmp_dir, f"{eng}-{i}.json"), "r", encoding="utf-8") as f:
            reports.append(json.load(f))
    base = reports[0]
    if not sqlite_ver and base.get("sqliteVersion"):
        sqlite_ver = base["sqliteVersion"]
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
            "cpuMs": round(statistics.median(x.get("cpuMs", 0.0) for x in rows), 3),
            "bytesOut": int(round(statistics.median(x["bytesOut"] for x in rows))),
        })
    peak_samples = [
        r["peakRssMb"] if "peakRssMb" in r else (r.get("peakRssKb", 0.0) / 1024.0)
        for r in reports
    ]
    aggregated[eng] = {
        "engine": eng,
        "runtime": base.get("runtime", ""),
        "sqliteVersion": base.get("sqliteVersion") or sqlite_ver,
        "coldStartMs": round(cold_map[eng], 3),
        "setupMs": round(statistics.median(r.get("setupMs", 0.0) for r in reports), 3),
        "totalCpuMs": round(statistics.median(r.get("totalCpuMs", 0.0) for r in reports), 3),
        "userCpuMs": round(statistics.median(r.get("userCpuMs", 0.0) for r in reports), 3),
        "sysCpuMs": round(statistics.median(r.get("sysCpuMs", 0.0) for r in reports), 3),
        "benchCpuMs": round(sum(b["cpuMs"] for b in merged_benches), 3),
        "peakRssMb": round(statistics.median(peak_samples), 2),
        "binaryMb": round(bin_size_map[eng] / (1024.0 * 1024.0), 2),
        "deployMb": round(deploy_size_map[eng] / (1024.0 * 1024.0), 2),
        "benchmarks": merged_benches,
    }

summary = {
    "runs": runs,
    "sqliteVersion": sqlite_ver,
    "engines": aggregated,
}
with open(out_path, "w", encoding="utf-8") as f:
    json.dump(summary, f, indent=2)

print(f"\n=== TerraScale Core Benchmark (median of {runs} interleaved runs, SQLite {sqlite_ver}) ===")
print(f"{'Benchmark (ops/s)':<22} {'C# Engine':>12} {'C# Minimal':>12} {'Go':>12} {'Zig':>12} {'Go/C#Min':>9} {'Zig/C#Min':>10}")
print("-" * 94)

for i in range(len(aggregated["csharp"]["benchmarks"])):
    ce = aggregated["csharp"]["benchmarks"][i]
    cm = aggregated["csharp-minimal"]["benchmarks"][i]
    g = aggregated["go"]["benchmarks"][i]
    z = aggregated["zig"]["benchmarks"][i]
    gr = g["opsPerSec"] / cm["opsPerSec"] if cm["opsPerSec"] else 0.0
    zr = z["opsPerSec"] / cm["opsPerSec"] if cm["opsPerSec"] else 0.0
    print(f"{ce['name']:<22} {ce['opsPerSec']:>10,.1f}/s {cm['opsPerSec']:>10,.1f}/s {g['opsPerSec']:>10,.1f}/s {z['opsPerSec']:>10,.1f}/s {gr:>8.2f}x {zr:>9.2f}x")

print("-" * 94)
print(f"{'CPU time (ms)':<22} {'C# Engine':>12} {'C# Minimal':>12} {'Go':>12} {'Zig':>12}")
for i in range(len(aggregated["csharp"]["benchmarks"])):
    ce = aggregated["csharp"]["benchmarks"][i]
    cm = aggregated["csharp-minimal"]["benchmarks"][i]
    g = aggregated["go"]["benchmarks"][i]
    z = aggregated["zig"]["benchmarks"][i]
    print(f"  {ce['name']:<20} {ce['cpuMs']:>10,.2f}ms {cm['cpuMs']:>10,.2f}ms {g['cpuMs']:>10,.2f}ms {z['cpuMs']:>10,.2f}ms")

print("-" * 94)
print(f"{'p50 latency (us)':<22} {'C# Engine':>12} {'C# Minimal':>12} {'Go':>12} {'Zig':>12}")
for i in range(len(aggregated["csharp"]["benchmarks"])):
    ce = aggregated["csharp"]["benchmarks"][i]
    cm = aggregated["csharp-minimal"]["benchmarks"][i]
    g = aggregated["go"]["benchmarks"][i]
    z = aggregated["zig"]["benchmarks"][i]
    print(f"  {ce['name']:<20} {ce['p50Us']:>10,.1f}us {cm['p50Us']:>10,.1f}us {g['p50Us']:>10,.1f}us {z['p50Us']:>10,.1f}us")

print("-" * 94)
ce_m, cm_m, go_m, zig_m = aggregated["csharp"], aggregated["csharp-minimal"], aggregated["go"], aggregated["zig"]
print(f"{'cold_start (ms)':<22} {ce_m['coldStartMs']:>12.2f} {cm_m['coldStartMs']:>12.2f} {go_m['coldStartMs']:>12.2f} {zig_m['coldStartMs']:>12.2f}")
print(f"{'setup (ms)':<22} {ce_m['setupMs']:>12.2f} {cm_m['setupMs']:>12.2f} {go_m['setupMs']:>12.2f} {zig_m['setupMs']:>12.2f}")
print(f"{'bench_cpu (ms)':<22} {ce_m['benchCpuMs']:>12.2f} {cm_m['benchCpuMs']:>12.2f} {go_m['benchCpuMs']:>12.2f} {zig_m['benchCpuMs']:>12.2f}")
print(f"{'total_cpu (ms)':<22} {ce_m['totalCpuMs']:>12.2f} {cm_m['totalCpuMs']:>12.2f} {go_m['totalCpuMs']:>12.2f} {zig_m['totalCpuMs']:>12.2f}")
print(f"{'user_cpu (ms)':<22} {ce_m['userCpuMs']:>12.2f} {cm_m['userCpuMs']:>12.2f} {go_m['userCpuMs']:>12.2f} {zig_m['userCpuMs']:>12.2f}")
print(f"{'sys_cpu (ms)':<22} {ce_m['sysCpuMs']:>12.2f} {cm_m['sysCpuMs']:>12.2f} {go_m['sysCpuMs']:>12.2f} {zig_m['sysCpuMs']:>12.2f}")
print(f"{'peak_rss (MB)':<22} {ce_m['peakRssMb']:>12.2f} {cm_m['peakRssMb']:>12.2f} {go_m['peakRssMb']:>12.2f} {zig_m['peakRssMb']:>12.2f}")
print(f"{'binary_size (MB)':<22} {ce_m['binaryMb']:>12.2f} {cm_m['binaryMb']:>12.2f} {go_m['binaryMb']:>12.2f} {zig_m['binaryMb']:>12.2f}")
print(f"{'deploy_size (MB)':<22} {ce_m['deployMb']:>12.2f} {cm_m['deployMb']:>12.2f} {go_m['deployMb']:>12.2f} {zig_m['deployMb']:>12.2f}")
print(f"\nSaved: {out_path}")
PY
