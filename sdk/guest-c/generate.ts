import host from "../guest-spec/host.json"
import handlers from "../guest-spec/exports.json"
type Schema = {type?:string,properties?:Record<string,Schema>,required?:string[],anyOf?:Schema[],items?:Schema,"x-body"?:string}
const snake=(name:string)=>name.replace(/[A-Z]/g,x=>"_"+x.toLowerCase()).replace(/^(export|delete|namespace|operator|class)$/,"$1_")
const unwrap=(s:Schema)=>s.anyOf?.[0]??s
const fields=(s:Schema)=>Object.entries(unwrap(s).properties??{}).filter(([k])=>k!=="op")
const ctype=(s:Schema,out=false)=>({string:"ts_str",integer:"ts_number",boolean:"ts_number"}[unwrap(s).type??""]??(out?"ts_json":"ts_str"))
const decode=(s:Schema,k:string)=> {
 const get='ts_get(root,TS("'+k+'"))'
 return ctype(s,true)==="ts_json"?get:(ctype(s,true)==="ts_str"?"ts_text":"ts_read_number")+"("+get+")"
}
function encode(s:Schema,k:string){
 const v="a."+snake(k)
 switch(unwrap(s).type){
 case "string":return v+".ptr?ts_quote("+v+"):empty"
 case "integer":return v+".set?ts_integer("+v+".value):empty"
 case "boolean":return v+'.set?('+v+'.value?TS("true"):TS("false")):empty'
 default:return v
 }
}
const marker="#define TS_GENERATED_CLIENTS"
const path=import.meta.dir+"/terrascale.h"
const existing=await Bun.file(path).text()
const c=[existing.split(marker)[0].trimEnd(),marker,"#if defined(__wasm__) || defined(TS_NATIVE_HOST)","#ifdef __cplusplus","#define TS_DEFAULT = {}","#else","#define TS_DEFAULT","#endif","#ifdef __cplusplus",'extern "C" {',"#endif"]
for(const m of new Set(host.map(x=>x.module))) c.push("TS_MODULE("+m+");")
function structure(name:string,s:Schema,out:boolean){
 const f=fields(s)
 c.push("typedef struct { "+(f.map(([k,v])=>ctype(v,out)+" "+snake(k)+";").join(" ")||"ts_json raw;")+" } "+name+";")
 if(out)c.push("static inline "+name+" "+name+"_read(ts_json root){return TS_INIT("+name+"){"+(f.map(([k,s])=>decode(s,k)).join(",")||"root")+"};}")
 else c.push("static inline ts_str "+name+"_write("+name+" a){const ts_str empty={NULL,0};(void)empty;(void)a;"+(f.length?'ts_field f[]={'+f.map(([k,s])=>'{TS("'+k+'"),'+encode(s,k)+'}').join(",")+'};return ts_object(f,'+f.length+');':'return TS("{}");')+'}')
}
for(const h of handlers){
 structure("ts_"+h.name+"_input",h.input,true)
 structure("ts_"+h.name+"_output",h.output,false)
}
const cpp=[]
for(const h of host){
 const name=h.module+"_"+snake(h.op),args=fields(h.input),body="x-body" in h.input
 const list=args.map(([k,s])=>ctype(s)+" "+snake(k)+" TS_DEFAULT;")
 if(body)list.push("ts_str body TS_DEFAULT;")
 const param=list.length?name+"_args a":"void"
 if(list.length)c.push("typedef struct "+name+"_args { "+list.join(" ")+" } "+name+"_args;")
 structure(name+"_value",h.output,true)
 c.push("typedef struct { ts_result response; "+name+"_value value; } "+name+"_result;")
 c.push("static inline "+name+"_result "+name+"("+param+"){")
 c.push('const ts_str empty={NULL,0};(void)empty;ts_field f[]={{TS("op"),TS("\\"'+h.op+'\\"")}'+args.map(([k,s])=>',{TS("'+k+'"),'+encode(s,k)+'}').join("")+'};')
 c.push("ts_result r=ts_call(ts_import_"+h.module+",ts_object(f,"+(args.length+1)+"),"+(body?"a.body":"empty")+");return TS_INIT("+name+"_result){r,"+name+"_value_read(r.value)};}")
 cpp.push("inline Result<"+name+"_value> "+name.slice(3)+"("+param+") noexcept {auto r="+name+"("+(list.length?"a":"")+");return {r.response,r.value};}")
}
c.push(`typedef struct { ts_str name; uint64_t start; bool failed; } ts_span;
static inline ts_span ts_start_span(ts_str name) {
  return TS_INIT(ts_span){name, ts_monotonic_ns(), false};
}
static inline void ts_span_fail(ts_span *step) {
  step->failed = true;
}
static inline void ts_end_span(ts_span *step) {
  uint64_t end = ts_monotonic_ns();
  int64_t us = end >= step->start ? (int64_t)((end - step->start) / 1000) : 0;
  ts_telemetry_span_args args = TS_INIT(ts_telemetry_span_args){
      step->name, TS_NUM(us), TS_NUM(us), {NULL, 0}, {NULL, 0}};
  if (step->failed) args.attributes = TS("{\\"error\\":\\"true\\"}");
  (void)ts_telemetry_span(args);
}
#define TS_SPAN(variable, name) ts_span variable __attribute__((cleanup(ts_end_span))) = ts_start_span(name)`)
cpp.push(`class Span {
  ts_span step;
#if defined(__cpp_exceptions)
  int exceptions = std::uncaught_exceptions();
#endif
public:
  explicit Span(ts_str name) noexcept : step(ts_start_span(name)) {}
  Span(const Span &) = delete;
  Span &operator=(const Span &) = delete;
  void fail() noexcept { ts_span_fail(&step); }
  ~Span() {
#if defined(__cpp_exceptions)
    if (std::uncaught_exceptions() > exceptions) fail();
#endif
    ts_end_span(&step);
  }
};`)
c.push("#ifdef __cplusplus","}","#if defined(__cpp_exceptions)","#include <exception>","#endif","namespace terra {",...cpp,"}","#endif","#endif","")
const next=c.join("\n")
if(process.argv.includes("--check")){if(next!==existing)throw Error("Regenerate guest-c with bun generate.ts")}
else await Bun.write(path,next)
