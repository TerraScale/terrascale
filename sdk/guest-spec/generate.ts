import { mkdir, readFile, readdir, writeFile } from "node:fs/promises";
import { join } from "node:path";

type Schema = {
  type?: string | string[];
  const?: string | number;
  oneOf?: Schema[];
  items?: Schema;
  properties?: Record<string, Schema>;
  required?: string[];
  anyOf?: Schema[];
};

type Entry = { module?: string; op?: string; name?: string; input: Schema; output: Schema };
type Language = "ts" | "go" | "rs" | "cs";
const root = import.meta.dir;
const entries: Entry[] = [];
for (const file of ["host.json", "exports.json"]) {
  entries.push(...JSON.parse(await readFile(join(root, file), "utf8")));
}
const pascal = (name: string) => name.replace(/(^|_)([a-z])/g, (_, _prefix, ch) => ch.toUpperCase());
const snake = (name: string) => name.replace(/[A-Z]/g, (ch) => "_" + ch.toLowerCase());
const targets = {
  ts: ["", "string", "number", "number", "boolean", "unknown"],
  go: ["package wire\n\nimport \"encoding/json\"\n", "string", "int64", "float64", "bool", "json.RawMessage"],
  rs: ["use serde::{Deserialize, Serialize};\n", "String", "i64", "f64", "bool", "serde_json::Value"],
  cs: ["#nullable enable\nusing System.Text.Json;\nusing System.Text.Json.Serialization;\nnamespace TerraScale.Guest.Wire;\n", "string", "long", "double", "bool", "JsonElement"],
};

function generate(lang: Language, entries: Entry[], part: number) {
  const [header, string, integer, number, boolean, fallback] = targets[lang];
  const primitives: Record<string, string> = { string, integer, number, boolean };
  const lines = [header];
  const records = new Set<string>();
  function render(name: string, schema: Schema, optional = false): string {
    if (optional || schema.anyOf) {
      const value = render(schema.anyOf ? name + "Value" : name, schema.anyOf?.[0] ?? schema);
      if (lang === "go") return "*" + value;
      if (lang === "rs") return "Option<" + value + ">";
      if (lang === "cs") return value + "?";
      return value + (schema.anyOf ? " | null" : "");
    }
    if (schema.oneOf) {
      if (lang !== "ts") return fallback;
      return schema.oneOf.map((variant, index) => render(name + index, variant)).join(" | ");
    }
    if (schema.items) {
      const item = render(name + "Item", schema.items);
      return { ts: "ReadonlyArray<" + item + ">", go: "[]" + item, rs: "Vec<" + item + ">", cs: item + "[]" }[lang];
    }
    if (schema.const && lang === "ts") return JSON.stringify(schema.const);
    if (Array.isArray(schema.type)) {
      if (lang === "ts") return schema.type.map((kind) => primitives[kind] ?? fallback).join(" | ");
      return fallback;
    }
    if (!schema.properties) return primitives[schema.type ?? ""] ?? fallback;
    if (records.has(name)) throw new Error("Duplicate type " + name);
    records.add(name);
    const fields = Object.entries(schema.properties).map(([key, field]) => {
      const optional = !schema.required?.includes(key);
      const type = render(name + pascal(key), field, optional);
      const tag = JSON.stringify(key);
      if (lang === "ts") return `  readonly ${key}${optional ? "?" : ""}: ${type};`;
      if (lang === "go") return `\t${pascal(key)} ${type} \`json:"${key}${optional ? ",omitempty" : ""}"\``;
      if (lang === "rs") {
        const skip = optional ? ', skip_serializing_if = "Option::is_none"' : "";
        const ident = key === "as" || key === "type" || key === "where" || key === "ref" ? "r#" + key : snake(key);
        return `    #[serde(rename = ${tag}${skip})] pub ${ident}: ${type},`;
      }
      const skip = optional ? " [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]" : "";
      return `    [JsonPropertyName(${tag})]${skip} public ${optional ? "" : "required "}${type} ${pascal(key)} { get; init; }`;
    });
    const prefix = {
      ts: "export interface ", go: "type ", rs: "#[derive(Debug, Clone, Serialize, Deserialize)]\npub struct ",
      cs: "public sealed record ",
    }[lang];
    lines.push(prefix + name + (lang === "go" ? " struct" : "") + " {", ...fields, "}\n");
    return name;
  }
  for (const entry of entries) {
    const base = entry.name ? "Export" + pascal(entry.name) : pascal(entry.module!.slice(3)) + pascal(entry.op!);
    for (const key of ["input", "output"] as const) {
      const name = base + pascal(key);
      const type = render(name, entry[key]);
      if (type !== name) {
        lines.push({
          ts: `export type ${name} = ${type};\n`, go: `type ${name} = ${type}\n`,
          rs: `pub type ${name} = ${type};\n`,
          cs: `[JsonConverter(typeof(WireConverter<${name}, ${type}>))] public sealed record ${name}(${type} Value) : IWire<${name}, ${type}> { public static ${name} From(${type} value) => new(value); }\n`,
        }[lang]);
      }
    }
  }
  if (lang === "cs" && part === 0) {
    lines.push(`public interface IWire<TWire, T> { T Value { get; } static abstract TWire From(T value); }
public sealed class WireConverter<TWire, T> : JsonConverter<TWire> where TWire : IWire<TWire, T>
{
    public override TWire Read(ref Utf8JsonReader reader, System.Type type, JsonSerializerOptions options)
        => TWire.From(JsonSerializer.Deserialize<T>(ref reader, options)!);
    public override void Write(Utf8JsonWriter writer, TWire value, JsonSerializerOptions options)
        => JsonSerializer.Serialize(writer, value.Value, options);
}`);
  }
  return lines.join("\n").trim() + "\n";
}

for (const lang of Object.keys(targets) as Language[]) {
  const dir = join(root, "generated", lang);
  if (process.argv.includes("--check")) {
    const files = (await readdir(dir)).filter((name) => /^wire[0-9]+[.]/.test(name));
    if (files.length !== Math.ceil(entries.length / 16)) throw new Error("Unexpected generated file count in " + dir);
  }
  for (let part = 0; part * 16 < entries.length; part++) {
    const path = join(dir, "wire" + part + "." + lang);
    let output = generate(lang, entries.slice(part * 16, part * 16 + 16), part);
    if (lang === "go" && !output.includes("json.RawMessage")) output = output.replace('import "encoding/json"\n', "");
    if (process.argv.includes("--check")) {
      if ((await readFile(path, "utf8")) !== output) throw new Error("Regenerate " + path);
    } else {
      await mkdir(dir, { recursive: true });
      await writeFile(path, output);
    }
  }
}

if (process.argv.includes("--check")) {
  const sources = {
    Go: "go/telemetry.go",
    TypeScript: "ts/src/telemetry.ts",
    Rust: "rust/src/clients/telemetry.rs",
    Python: "python/terrascale_guest/__init__.py",
    Swift: "swift/src/HTTP.swift",
    C: "c/terrascale.h",
    "C++": "c/terrascale.h",
    Zig: "zig/terrascale.zig",
    Kotlin: "kotlin/src/App.kt",
    Dart: "dart/lib/terrascale.dart",
    "C#": "csharp/TerraScale.Guest/Http.cs",
    Blood: "blood/terrascale/http.blood",
  };
  const rows = (await readFile(join(root, "parity.tsv"), "utf8")).trim().split("\n").map(row => row.split("\t"));
  const scripts = rows.find(row => row[0] === "Auto update script");
  for (const [language, file] of Object.entries(sources)) {
    const name = scripts?.[rows[0].indexOf(language)];
    const source = await readFile(join(root, "../guest-" + file), "utf8");
    if (!name || !source.includes(name + "(") || !source.includes("/_ts/u.js")) {
      throw new Error("Missing auto update script in " + language);
    }
  }
}
