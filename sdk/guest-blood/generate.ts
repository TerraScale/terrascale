type Shape = { type?: string, properties?: Record<string, Shape>, items?: Shape, anyOf?: Shape[], required?: string[], "x-body"?: string }
type Entry = {module:string,op:string,input:Shape,output:Shape}
const rows:Entry[]=await Bun.file(import.meta.dir+"/../guest-spec/host.json").json()
const title=(s:string)=>s.split("_").map(w=>w[0].toUpperCase()+w.slice(1)).join("")
const snake=(s:string)=>s.replace(/[A-Z]/g,m=>"_"+m.toLowerCase())
const files=new Map<string,string[]>()
for(const {module,op,input,output} of rows){
 const group=module.slice(3)
 const lines=files.get(group)??["namespace terrascale"]
 files.set(group,lines)
 const base=title(group)+title(op)
 function type(s:Shape,name:string):string{
  if(s.anyOf?.length===2&&s.anyOf[1].type==="null")return "Option<"+type(s.anyOf[0],name)+">"
  if(s.type==="array"&&s.items)return "Vec<"+type(s.items,name+"Item")+">"
  if(s.properties&&Object.keys(s.properties).length){
   let body="@derive(std.Json)\npub struct "+name+" {\n"
   for(const [k,v] of Object.entries(s.properties)){
    const field=["where","type","export","key","include","match","from","as","ref","in"].includes(k)?snake(k)+"_":snake(k)
    let t=type(v,name+title(k))
    const attrs=[]
    if(field!==k)attrs.push('rename: "'+k+'"')
    if(k!=="op"&&!s.required?.includes(k)){
     if(!t.startsWith("Option<"))t="Option<"+t+">"
     attrs.push("omit_empty: true")
     t+=" = .None"
    }
    body+="    "+(attrs.length?"@std.Json("+attrs.join(", ")+") ":"")+"pub "+field+": "+t+(k==="op"&&name===base+"Request"?' = "'+op+'"':"")+"\n"
   }
   lines.push(body+"}")
   return name
  }
  return ({string:"str",boolean:"bool",integer:"u64",number:"f64"} as Record<string,string>)[s.type??""]??"std.json.Value"
 }
 const i=type(input,base+"Request"),o=type(output,base+"Result")
 const body=!!input["x-body"],bin=!!output["x-body"]
 const params=body?", body:[u8]":""
 const args=body?",body":bin?",[]":""
 lines.push("pub fn "+group+"_"+snake(op)+"(request:"+i+params+") -> "+(bin?"Binary<"+o+">":o)+" needs { Host } fails { Error } {\n    "+(bin||body?"call_bytes":"call")+"<"+i+","+o+">(\""+module+"\",request"+args+")?"+(body&&!bin?".result":"")+"\n}")
}
for(const [group,lines] of files)await Bun.write(import.meta.dir+"/terrascale/wire_"+group+".blood",lines.join("\n\n")+"\n")
