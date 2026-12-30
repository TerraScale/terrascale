import {pack} from "./scripts/pack.ts"
import {dirname,resolve} from "node:path"
import {mkdirSync} from "node:fs"

const [entry,output="dist/app.wasm",...exports]=process.argv.slice(2)
if(!entry)throw Error("Usage: bun build.ts main.dart [app.wasm] [exports...]")
const js=resolve(dirname(output),".dart/guest.js")
mkdirSync(dirname(js),{recursive:true})
if(!Bun.spawnSync(["dart","--version"]).stdout.toString().includes("version: 3.14.5 "))throw Error("Use Dart SDK 3.14.5")
const proc=Bun.spawnSync(["dart","compile","js","-O2","-o",js,resolve(entry)],{stdout:"inherit",stderr:"inherit"})
if(proc.exitCode)process.exit(proc.exitCode)
pack(js,resolve(output),exports,entry)
