import { readFileSync, writeFileSync } from "node:fs"
import { resolve } from "node:path"

const root = resolve(import.meta.dirname, "../..")
const read = (name:string) => JSON.parse(readFileSync(resolve(root,"guest-spec",name+".json"),"utf8"))
const upper = (s:string) => s[0].toUpperCase()+s.slice(1)
const camel = (s:string) => s.replace(/_(.)/g,(_,c)=>c.toUpperCase())
const q = JSON.stringify
for (const kotlin of [true,false]) {
  const files = new Map<string,string[]>()
  const seen = new Map<string,string>()
  let group = ""
  function add(code:string) {
    if(!files.has(group)) files.set(group,[])
    files.get(group)!.push(code)
  }
  function model(schema:any,name:string,input:boolean):string {
    if(schema.anyOf) return model(schema.anyOf.find((v:any)=>v.type!=="null"),name,input).replace(/\?$/,"")+"?"
    if(schema.type==="array") return "List<"+model(schema.items,name+"Item",input)+">"
    if(schema.type!=="object") return (kotlin?{string:"String",integer:"Int",boolean:"Boolean",number:"Double"}:{string:"String",integer:"int",boolean:"bool",number:"num"})[schema.type as "string"] ?? (kotlin?"JsonElement":"Object?")
    if(!schema.properties || !Object.keys(schema.properties).length) return kotlin?"JsonObject":"Json"
    if(name==="OnQueueMessageOutput")name="EventResult"
    const key=q(schema)
    if(seen.has(key)) return seen.get(key)!
    seen.set(key,name)
    const fields = Object.entries(schema.properties).map(([k,v])=>{
      const t=model(v,name+upper(k),input)
      const req=schema.required?.includes(k) && !t.endsWith("?")
      return {k,v,t:req?t:t.replace(/\?$/,"")+"?",req}
    })
    if(kotlin) add("@Serializable\ndata class "+name+"(\n"+fields.map(({k,t,req})=>"    val "+(k==="as"?"`as`":k)+": "+t+ (k==="sharedAssets"?" = JsonObject(emptyMap())":req?"":" = null")).join(",\n")+"\n)")
    else add("final class "+name+" {\n"+fields.map(({k,t})=>"  final "+t+" "+k+";").join("\n")+"\n  const "+name+"({"+fields.map(({k,req})=>(req?"required ":"")+"this."+k).join(", ")+"});\n  factory "+name+".fromJson(Json data) => "+name+"(\n"+fields.map(({k,t})=>"    "+k+": "+decode(t,"data["+q(k)+"]")).join(",\n")+"\n  );\n  Json toJson() => {"+fields.map(({k,req})=>(req?"":"if ("+k+" != null) ")+q(k)+": "+k).join(", ")+"};\n}")
    return name
  }
  function decode(t:string,x:string):string {
    if(t.endsWith("?")) return x+" == null ? null : "+decode(t.slice(0,-1),x)
    if(t.startsWith("List<")) return "("+x+" as List).map((e) => "+decode(t.slice(5,-1),"e")+").toList()"
    if(["Json","String","int","bool","num","Object"].includes(t)) return x+" as "+t
    return t+".fromJson("+x+(x==="meta"?"":" as Json")+")"
  }
  for(const a of read("host")) {
    group=camel(a.module.slice(3))
    const fn=group+upper(a.op), name=upper(fn)
    const params=Object.entries(a.input.properties).filter(([k])=>k!=="op").map(([k,v])=>{
      const req=a.input.required.includes(k)
      const t=model(v,name+upper(k),true)
      return {k,t:req?t:t.replace(/\?$/,"")+"?",req}
    })
    const body=a.input["x-body"], bytes=a.output["x-body"]
    const t=model(a.output,name+"Result",false)
    const result=bytes?"Binary<"+t+">":t
    const args=[q(a.module),q(a.op)]
    if(kotlin){
      const p=params.map(({k,t,req})=>k+": "+t+ (k==="sharedAssets"?" = JsonObject(emptyMap())":req?"":" = null"))
      if(body)p.push("body: ByteArray = byteArrayOf()")
      const meta=params.map(({k,req})=>"        "+(req?"put("+q(k)+", wire.encodeToJsonElement("+k+"))":k+"?.let { put("+q(k)+", wire.encodeToJsonElement(it)) }")).join("\n")
      add("fun "+fn+"("+p.join(", ")+"): "+result+" {\n    val reply = call("+args.join(", ")+", buildJsonObject {\n"+meta+"\n    }"+(body?", body":"")+")\n    return "+(bytes?"Binary(wire.decodeFromJsonElement<"+t+">(reply.meta), reply.body)":"wire.decodeFromJsonElement(reply.meta)")+"\n}")
    }else{
      const p=params.map(({k,t,req})=>(req?"required ":"")+t+" "+k)
      if(body)p.push("Uint8List? body")
      const meta=params.map(({k,req})=>(req?"":"if ("+k+" != null) ")+q(k)+": "+k).join(", ")
      const value=decode(t,"reply.meta")
      add(result+" "+fn+"("+(p.length?"{"+p.join(", ")+"}":"")+") {\n  final reply = hostCall("+args.join(", ")+", {"+meta+"}"+(body?", body":"")+");\n  return "+(bytes?"Binary("+value+", reply.body)":value)+";\n}")
    }
  }
  group="events"
  for(const a of read("exports")){
    const n=camel(a.name), name=upper(n)
    const i=model(a.input,name+"Input",false), o=model(a.output,name+"Output",true)
    if(kotlin)add("fun App."+n+"(handler: ("+i+", ByteArray) -> "+o+") = register("+q(a.name)+") { meta, bytes ->\n    Output(wire.encodeToJsonElement(handler(wire.decodeFromJsonElement(meta), bytes)))\n}")
    else add("void "+n+"(FutureOr<"+o+"> Function("+i+", Uint8List) handler) => _register("+q(a.name)+", (meta, body) async => Output(await handler("+decode(i,"meta")+", body)));")
  }
  const parts=[]
  for(const [key,items] of files){
    const path=kotlin?"guest-kotlin/src/"+upper(key)+".kt":"guest-dart/lib/"+key+".dart"
    parts.push("part '"+key+".dart';")
    const data=(kotlin?"package terrascale\n\nimport kotlinx.serialization.*\nimport kotlinx.serialization.json.*":"part of 'terrascale.dart';")+"\n\n"+items.join("\n\n")+"\n"
    const dest=resolve(root,path)
    if(process.argv.includes("--check")) {
      if(readFileSync(dest,"utf8")!==data)throw Error("Regenerate "+path)
    }else writeFileSync(dest,data)
  }
  if(!kotlin)console.log(parts.join("\n"))
}
