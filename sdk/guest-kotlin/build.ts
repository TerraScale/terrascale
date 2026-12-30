import {pack} from "../guest-dart/scripts/pack.ts"
import {createHash} from "node:crypto"
import {resolve,dirname} from "node:path"
import {mkdirSync,readFileSync,writeFileSync,realpathSync,existsSync,readdirSync,watch,renameSync} from "node:fs"
import {spawn} from "node:child_process"
import {createInterface} from "node:readline"
import {homedir} from "node:os"

const [entry,output="dist/app.wasm",...flags]=process.argv.slice(2)
if(!entry)throw Error("Usage: bun build.ts Main.kt [app.wasm] [--watch] [exports...]")
const resident=flags.includes("--resident")
if(resident){
  const parent=Number(process.env.TS_COMPILER_PARENT)
  if(!parent)throw Error("Use ts app dev for resident compilation")
  setInterval(()=>{try{process.kill(parent,0)}catch{process.exit(1)}},500).unref()
}
const kotlin=resolve(dirname(realpathSync(Bun.which("kotlinc-js")!)),"..")
if(!readFileSync(resolve(kotlin,"build.txt"),"utf8").startsWith("2.3.20-"))throw Error("Use Kotlin 2.3.20")
const cache=resolve(process.env.TS_KOTLIN_CACHE??resolve(homedir(),".cache/terrascale/kotlin/2.3.20"))
mkdirSync(cache,{recursive:true})
const libs=[resolve(kotlin,"lib/kotlin-stdlib-js.klib")]
for(const [name,hash] of Object.entries({
  core:"ff31816db244401a45dcb139f8e152686b14c6610442e4b2b46ecca8a0b0bc43",
  json:"0eef29aa57f66aec9030e4b9aa041f29c84af9a3576d703e28613198b559b2e7",
  dom:"3ab4598b1c1b30ec9f381b2e962f8ba459072745602795961d501bb9531d4673"
})){
  const path=resolve(cache,name+".klib")
  const artifact="kotlinx-serialization-"+name+"-js"
  const url="https://repo.maven.apache.org/maven2/org/jetbrains/"+(name==="dom"?"kotlin/kotlin-dom-api-compat/2.2.0/kotlin-dom-api-compat-2.2.0.klib":"kotlinx/"+artifact+"/1.9.0/"+artifact+"-1.9.0.klib")
  const bytes=existsSync(path)?readFileSync(path):Buffer.from(await (await fetch(url)).arrayBuffer())
  if(createHash("sha256").update(bytes).digest("hex")!==hash)throw Error("SHA-256 mismatch for "+url)
  if(!existsSync(path))writeFileSync(path,bytes)
  libs.push(path)
}
const dir=resolve(dirname(output),".kotlin")
mkdirSync(dir,{recursive:true})
const compiler=spawn("java",["-Xmx2g","-XX:ActiveProcessorCount=4","-Dkotlin.home="+kotlin,"-cp",resolve(kotlin,"lib/*"),resolve(import.meta.dir,"Compiler.java")],{stdio:["pipe","pipe","inherit"]})
const lines=createInterface({input:compiler.stdout})[Symbol.asyncIterator]()
async function compile(args:string[],name="guest"){
  const file=resolve(dir,"args")
  writeFileSync(file,["-Werror","-libraries",libs.join(":"),"-ir-output-name",name,...args].join("\n"))
  compiler.stdin.write(file+"\n")
  for(;;){
    const line=await lines.next()
    if(line.done)throw Error("Kotlin compiler stopped")
    if(line.value.startsWith("result="))return line.value==="result=0"
  }
}
const src=resolve(import.meta.dir,"src")
async function build(){
  const start=performance.now()
  const options=["-Xplugin="+resolve(kotlin,"lib/kotlinx-serialization-compiler-plugin.jar"),"-Xir-produce-klib-file","-ir-output-dir"]
  const files=readdirSync(src).filter(s=>s.endsWith(".kt")).map(s=>resolve(src,s))
  const watchMode=resident || flags.includes("--watch")
  if(watchMode && libs.length===4){
    const sdk=resolve(dir,"sdk")
    if(!await compile([...options,sdk,...files],"terrascale"))return false
    libs.push(resolve(sdk,"terrascale.klib"))
  }
  if(!await compile([...options,resolve(dir,"lib"),...watchMode?[]:files,resolve(entry)]))return false
  if(!await compile(["-Xir-produce-js","-Xinclude="+resolve(dir,"lib/guest.klib"),"-ir-output-dir",resolve(dir,"js"),"-Xir-dce","-module-kind","plain","-source-map"]))return false
  pack(resolve(dir,"js/guest.js"),resolve(output),flags.filter(s=>s!=="--watch" && s!=="--resident"),entry)
  console.log("Built in",Math.round(performance.now()-start),"ms")
  return true
}
if(resident){
  try {
    for await(const command of createInterface({input:process.stdin})){
      if(command==="build")console.log(await build()?"ts-build-ok":"ts-build-failed")
    }
  }finally{compiler.stdin.end()}
}else if(flags.includes("--watch")){
  let busy=false,dirty=false
  async function refresh(){
    dirty=true
    if(busy)return
    busy=true
    try {
      while(dirty){
        dirty=false
        const hash=createHash("sha256").update(readFileSync(entry)).digest("hex")
        const built=await build()
        writeFileSync(output+".ready.tmp",(built?"built ":"failed ")+hash+"\n")
        renameSync(output+".ready.tmp",output+".ready")
      }
    } catch(e){console.error(e)} finally{busy=false}
  }
  watch(dirname(resolve(entry)),(_,name)=>{if(name?.endsWith(".kt"))void refresh()})
  await refresh()
}else{
  try{if(!await build())process.exitCode=1}finally{compiler.stdin.end()}
}
