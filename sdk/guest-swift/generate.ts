import { readFileSync, writeFileSync } from "node:fs"
import { join } from "node:path"

type Schema = {
  type?: string
  items?: Schema
  properties?: Record<string, Schema>
  required?: string[]
  anyOf?: Schema[]
  "x-body"?: string
}
type Entry = { module: string, op: string, name: string, input: Schema, output: Schema }
const load = (name: string): Entry[] => JSON.parse(readFileSync(join(import.meta.dir, "../guest-spec", name + ".json"), "utf8"))
const title = (s: string) => s.split("_").map(w => w[0].toUpperCase() + w.slice(1)).join("")
const field = (s: string) => ["as", "where", "in", "repeat", "default", "protocol"].includes(s) ? "`" + s + "`" : s
const files = new Map<string, string[]>()
const models = new Map<string, string>()
let lines: string[]
function model(schema: Schema, name: string, direction: string): string {
  if (schema.anyOf) {
    const variants = schema.anyOf.filter(s => s.type !== "null")
    if (variants.length !== 1) return "JSONValue"
    return model(variants[0], name, direction) + (variants.length === schema.anyOf.length ? "" : "?")
  }
  switch (schema.type) {
    case "string": return "String"
    case "integer": return "Int64"
    case "boolean": return "Bool"
    case "number": return "Double"
    case "array": return "[" + model(schema.items ?? {}, name + "Item", direction) + "]"
    case "object": break
    default: return "JSONValue"
  }
  if (!schema.properties) return "[String: JSONValue]"
  const key = direction + JSON.stringify(schema)
  const existing = models.get(key)
  if (existing) {
    if (name !== existing) lines.push("typealias " + name + " = " + existing + "\n")
    return name
  }
  models.set(key, name)
  const fields = Object.entries(schema.properties).map(([k, s]) => {
    if (k === "op" && "const" in s) return '    let op = ' + JSON.stringify(s.const)
    let t = model(s, name + title(k), direction)
    if ((k === "sharedAssets" || !schema.required?.includes(k)) && !t.endsWith("?")) t += "?"
    return "    var " + field(k) + ": " + t
  })
  lines.push("struct " + name + ": " + direction + " {\n" + fields.join("\n") + "\n}\n")
  return name
}
function group(name: string) {
  if (!files.has(name)) files.set(name, ["import FoundationEssentials\n"])
  lines = files.get(name)!
}
const modules = new Set<string>()
for (const {module, op, input, output} of load("host")) {
  const service = title(module.slice(3))
  group(service)
  if (!modules.has(module)) {
    modules.add(module)
    lines.push("enum " + service + " {}\n")
  }
  const prefix = service + title(op)
  const i = model(input, prefix + "Input", "Encodable")
  const o = model(output, prefix + "Result", "Decodable")
  const body = input["x-body"] ? ", body: Data = Data()" : ""
  const result = output["x-body"] ? "Packet<" + o + ">" : o
  const init = input.required?.some(k => k !== "op") ? "" : " = .init()"
  lines.push(`extension ${service} {
    @discardableResult
    static func ${field(op)}(_ input: ${i}${init}${body}) throws -> ${result} {
        try hostCall(${module}, input${body ? ", body" : ""}, as: ${o}.self)${output["x-body"] ? "" : ".meta"}
    }
}
`)
}
group("Exports")
for (const {name, input, output} of load("exports")) {
  const n = title(name)
  const i = model(input, n + "Input", "Decodable")
  const o = model(output, n + "Output", "Encodable")
  const fn = n[0].toLowerCase() + n.slice(1)
  const http = ["handle", "before_upload", "on_ws_connect"].includes(name)
  lines.push(`${name === "handle" ? "" : "#if TS_" + name + "\n"}@_cdecl("${name}")
public func export${n}() -> Int32 {
    ${http ? "serve(" + fn + ")" : "invoke(" + fn + " as (Packet<" + i + ">) throws -> Packet<" + o + ">)"}
}
${name === "handle" ? "" : "#endif\n"}`)
}
for (const [name, content] of files) {
  const path = join(import.meta.dir, "src", name + ".generated.swift")
  const source = content.join("\n")
  if (process.argv.includes("--check")) {
    if (source !== readFileSync(path, "utf8")) throw Error("Regenerate " + path)
  } else writeFileSync(path, source)
}
