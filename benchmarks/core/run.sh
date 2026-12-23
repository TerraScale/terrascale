#!/usr/bin/env bash
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
RUNS="${RUNS:-3}"
WORK="$(mktemp -d)"
trap 'rm -rf "${WORK}"' EXIT

dotnet publish "${ROOT}/csharp/CoreBench.csproj" -c Release -r linux-x64 --no-self-contained -p:DebugType=None -p:DebugSymbols=false -warnaserror -v minimal -o "${WORK}/app"

bench() {
  local data
  data="$(mktemp -d -p "${WORK}")"
  dotnet "${WORK}/app/TerraScaleCoreBench.dll" --data-dir "${data}" "$@"
  rm -rf "${data}"
}

for ((run = 1; run <= RUNS; run++)); do
  echo "==> Run ${run}/${RUNS}"
  started="$(date +%s%N)"
  bench --cold-check >/dev/null
  echo $(($(date +%s%N) - started)) >> "${WORK}/cold"
  bench > "${WORK}/run-${run}.json"
done

python3 - "${WORK}" "${ROOT}/results.json" <<'PY'
import glob, json, statistics, sys

work, out = sys.argv[1:]
reports = []
for path in sorted(glob.glob(f"{work}/run-*.json")):
    with open(path, encoding="utf-8") as f:
        reports.append(json.load(f))
with open(f"{work}/cold", encoding="utf-8") as f:
    cold = statistics.median(int(line) / 1e6 for line in f)


def median(rows, digits=2):
    first = rows[0]
    return {k: round(statistics.median(r[k] for r in rows), digits) if isinstance(v, (int, float)) else v for k, v in first.items()}


summary = median([{k: v for k, v in r.items() if k != "benchmarks"} for r in reports])
summary |= {"runs": len(reports), "coldStartMs": round(cold, 2)}
summary["benchmarks"] = [median(rows) for rows in zip(*(r["benchmarks"] for r in reports))]
with open(out, "w", encoding="utf-8") as f:
    json.dump(summary, f, indent=2)

print(f"\n{'median of ' + str(len(reports)) + ' runs':<24} {'ops/s':>12} {'p50 us':>10} {'p95 us':>10} {'p99 us':>10} {'CPU ms':>10}")
for b in summary["benchmarks"]:
    print(f"{b['name']:<24} {b['opsPerSec']:>12,.1f} {b['p50Us']:>10,.1f} {b['p95Us']:>10,.1f} {b['p99Us']:>10,.1f} {b['cpuMs']:>10,.1f}")
print(", ".join(f"{k} {v}" for k, v in summary.items() if k != "benchmarks"))
print(f"Saved: {out}")
PY
