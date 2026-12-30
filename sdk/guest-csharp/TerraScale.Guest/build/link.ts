import { execFileSync } from "node:child_process"
import { renameSync } from "node:fs"

const [tool, modulePath] = process.argv.slice(2)
const wat = execFileSync(tool, ["print", modulePath], { encoding: "utf8", maxBuffer: 256 << 20 })
const allowed = new Set("input_len input_read output_write error_write response_read ts_db ts_files ts_queues ts_jobs ts_auth ts_secrets ts_http_fetch ts_crypto ts_realtime ts_log ts_app_call ts_telemetry".split(" "))
const linked = wat
  .replace(/^  \(import "([^"]+)" "([^"]+)"/gm, (line, source, field) => {
    if (source === "wasi_snapshot_preview1") return line
    const name = field.replaceAll("-", "_")
    if (!["cm32p2|terrascale", "terrascale"].includes(source) || !allowed.has(name))
      throw new Error(`Unsupported guest import ${source}.${field}`)
    return `  (import "terrascale" "${name}"`
  })
  .replace(/^  \(export "cm32p2\|\|([a-z0-9-]+)"/gm, (_, name) => `  (export "${name.replaceAll("-", "_")}"`)
  .replace(/^  \(export "cm32p2_memory"/m, '  (export "memory"')
  .replace(/^  \(export "cm32p2_initialize"/m, '  (export "_initialize"')
  .replace(/^  \(export "cm32p2[^"]+".*$/gm, "")
if (!linked.includes('(export "handle"') || !linked.includes('(export "memory"'))
  throw new Error("Expected a NetWasm core module with a handle export")
if (linked !== wat) {
  const output = modulePath + ".linked"
  execFileSync(tool, ["parse", "-o", output], { input: linked })
  execFileSync(tool, ["validate", output])
  renameSync(output, modulePath)
}
