import {locations} from "./locations.ts"
import {compileGuest} from "../../guest-ts/scripts/toolchain.ts"
import {readFileSync,writeFileSync,mkdirSync} from "node:fs"
import {dirname,resolve,basename} from "node:path"

export function pack(js:string,wasm:string,extra:string[],entry:string) {
  const prefix = readFileSync(resolve(import.meta.dir,"bridge.js"),"utf8")+"\n"
  const source = prefix + readFileSync(js,"utf8")
  const names = [...new Set(["handle",...extra])]
  for(const name of names) if(!/^[a-z][a-z0-9_]{0,63}$/.test(name)) throw Error("Invalid export "+name)
  const map = JSON.parse(readFileSync(js+".map","utf8"))
  map.mappings = ";".repeat(prefix.split("\n").length-1)+map.mappings
  map.file="index.js"
  map.sources=map.sources.map((s:string)=>basename(s))
  delete map.sourceRoot
  delete map.sourcesContent
  const bytes = compileGuest(source+"\n;globalThis.tsLocations="+locations(map,entry)+";",names)
  mkdirSync(dirname(wasm),{recursive:true})
  writeFileSync(resolve(dirname(wasm),"index.js.map"),JSON.stringify(map))
  writeFileSync(wasm,bytes)
  console.log(wasm,bytes.length,"bytes")
}
