import host from "../guest-spec/host.json"
import handlers from "../guest-spec/exports.json"
type Schema = {type?:string,properties?:Record<string,Schema>,required?:string[],anyOf?:Schema[],items?:Schema,"x-body"?:string}
const field=(k:string)=>'@"'+k+'"'
function type(s:Schema):string{
 if(s.anyOf)return type(s.anyOf[0])
 switch(s.type){
 case "integer":return "i64"
 case "number":return "f64"
 case "boolean":return "bool"
 case "string":return "[]const u8"
 case "array":return "[]const "+(s.items?.anyOf?"?":"")+type(s.items??{})
 case "object":if(s.properties)return "struct { "+Object.entries(s.properties).map(([k,v])=>{
 const optional=!s.required?.includes(k)||v.anyOf
 return field(k)+": "+(optional?"?":"")+type(v)+(optional?" = null":"")+", "
 }).join("")+"}"
 }
 return "std.json.Value"
}
const upper=(s:string)=>s[0].toUpperCase()+s.slice(1)
const camel=(s:string)=>s.replace(/_([a-z])/g,(_,c)=>c.toUpperCase())
const lines=['const std = @import("std");','const ts = @import("terrascale.zig");']
for(const m of new Set(host.map(x=>x.module)))lines.push('extern "terrascale" fn '+m+'(ptr: [*]const u8, len: usize) usize;')
const codes=[...new Set(host.flatMap(h=>h.errors))]
lines.push("pub const HostError = error{"+codes.map(c=>upper(camel(c))).join(",")+",UnknownHostError};","pub fn hostError(code: []const u8) HostError {")
for(const c of codes)lines.push('    if (std.mem.eql(u8, code, "'+c+'")) return error.'+upper(camel(c))+';')
lines.push("    return error.UnknownHostError;","}")
lines.push("pub fn raw(ctx: *ts.Context, module: []const u8, args: std.json.Value, body: []const u8) !ts.Result(std.json.Value) {")
for(const m of new Set(host.map(x=>x.module)))lines.push('    if (std.mem.eql(u8, module, "'+m+'")) return ctx.call(std.json.Value, '+m+', args, body);')
lines.push("    return error.UnknownModule;","}")
for(const h of host){
 const n=camel(h.module.slice(3))+upper(h.op)
 const input=type(h.input).replace('@"op": []const u8, ','@"op": []const u8 = "'+h.op+'", ')
 const output=type(h.output)
 const body="x-body" in h.input
 lines.push("pub const "+upper(n)+"Args = "+input+";","pub const "+upper(n)+"Value = "+output+";")
 lines.push("pub fn "+n+"(ctx: *ts.Context, args: "+upper(n)+"Args"+(body?", body: []const u8":"")+") !ts.Result("+upper(n)+"Value) { return ctx.call("+upper(n)+"Value, "+h.module+', args, '+(body?'body':'""')+'); }')
}
for(const h of handlers){
 lines.push("pub const "+upper(camel(h.name))+"Input = "+type(h.input)+";","pub const "+upper(camel(h.name))+"Output = "+type(h.output)+";")
}
const path=import.meta.dir+"/clients.zig",next=lines.join("\n")+"\n"
if(process.argv.includes("--check")){if(next!==await Bun.file(path).text())throw Error("Regenerate guest-zig with bun generate.ts")}
else await Bun.write(path,next)
