import hosts from "../guest-spec/host.json";
import exports from "../guest-spec/exports.json";
import {join} from "node:path";

const snake = (s: string) => s.replace(/[A-Z]/g, c => "_" + c.toLowerCase());
const title = (s: string) => s.replace(/(^|_)(.)/g, (_, p, c) => c.toUpperCase());
const types = new Map<string, string>();
function type(s: any, name: string): string {
  if (Array.isArray(s.type)) return s.type.map((t: string, i: number) => type({...s, type:t}, name+i)).join(" | ");
  const choices = s.anyOf ?? s.oneOf;
  if (choices) return choices.map((x: any, i: number) => type(x, name+i)).join(" | ");
  if (s.enum) return "Literal[" + s.enum.map((x: string) => JSON.stringify(x)).join(", ") + "]";
  if (s.type === "array") return "list[" + type(s.items ?? {}, name+"Item") + "]";
  if (s.type === "object") {
    if (!Object.keys(s.properties ?? {}).length) return "dict[str, Any]";
    const fields = Object.entries(s.properties).map(([k,v]) => {
      const t = type(v, name+title(k));
      return JSON.stringify(k)+": "+(s.required?.includes(k) ? t : "NotRequired["+t+"]");
    });
    types.set(name, name+' = TypedDict("'+name+'", {'+fields.join(", ")+"})");
    return name;
  }
  return ({integer:"int", number:"float", boolean:"bool", string:"str", null:"None"} as Record<string,string>)[s.type] ?? "Any";
}

let impl = "from .wire import call\n";
let stub = "from typing import Any, Literal, NotRequired, TypedDict\n";
const modules = [...new Set(hosts.map(h => h.module))];
for (const mod of modules) {
  const key = mod.slice(3);
  const cls = title(key)+"Client";
  impl += "\n\nclass "+cls+":\n";
  stub += "\n\nclass "+cls+":\n";
  for (const h of hosts.filter(h => h.module === mod)) {
    const op = h.op ?? "call";
    const prefix = title(key)+title(op);
    const input: any = h.input;
    const output: any = h.output;
    const fields = Object.entries(input.properties).filter(([k]) => k !== "op");
    const args = ["self", ...(fields.length || input["x-body"] ? ["*"] : [])];
    const typed = [...args];
    const meta = h.op ? ['"op": "'+op+'"'] : [];
    for (const [k,v] of fields) {
      const optional = !input.required?.includes(k);
      args.push(snake(k)+(optional ? "=None" : ""));
      typed.push(snake(k)+": "+type(v,prefix+title(k))+(optional ? " | None = ..." : ""));
      meta.push('"'+k+'": '+snake(k));
    }
    if (input["x-body"]) {
      args.push('body=b""');
      typed.push("body: bytes = ...");
    }
    let result = type(output,prefix+"Result");
    const binary = !!output["x-body"];
    if (binary) result = "tuple["+result+", bytes]";
    const def = "    def "+snake(op)+"(";
    stub += def+typed.join(", ")+") -> "+result+": ...\n";
    impl += def+args.join(", ")+'):\n        return call("'+mod+'", {'+meta.join(", ")+'}, '+(input["x-body"] ? "body" : 'b""')+', '+(binary ? "True" : "False")+')\n';
  }
  impl += "\n\n"+key+" = "+cls+"()\n";
  stub += "\n"+key+": "+cls+"\n";
}
for (const e of exports) {
  type(e.input,title(e.name)+"Input");
  type(e.output,title(e.name)+"Output");
}
for (const [file, data] of Object.entries({
  "examples/conformance/fixtures/operations.py": "import json\n\noperations = json.loads(" + JSON.stringify(JSON.stringify(hosts.map((h: any) => [h.module, h.op, snake(h.op), Object.fromEntries(Object.entries(h.example).map(([k,v]) => [snake(k),v])), !!h.input["x-body"], !!h.output["x-body"]]))) + ")\n",
  "terrascale_guest/clients.py": impl,
  "terrascale_guest/clients.pyi": stub+"\n"+[...types.values()].join("\n")+"\n",
  "engine/services.h": modules.map(m => "SERVICE("+m+")\n").join(""),
  "engine/handlers.h": exports.map(e => "HANDLER("+e.name+")\n").join(""),
})) {
  const path = join(import.meta.dir,file);
  if (process.argv.includes("--check")) {
    if ((await Bun.file(path).text()) !== data) throw Error("Regenerate "+file);
  } else await Bun.write(path,data);
}
