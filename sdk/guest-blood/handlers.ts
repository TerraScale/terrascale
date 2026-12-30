import {readdirSync,readFileSync} from "node:fs"
const [name,dir]=Bun.argv.slice(2)
const entries=await Bun.file(import.meta.dir+"/../guest-spec/exports.json").json()
const source=readdirSync(dir).filter(f=>f.endsWith(".blood")&&f!=="package.blood").map(f=>readFileSync(dir+"/"+f,"utf8")).join("\n")
const output=["namespace "+name]
for(const {name:handler} of entries){
 const match=new RegExp("\\bpub fn "+handler+"\\s*\\(\\s*\\w+\\s*:\\s*([^)]*)\\)").exec(source)
 if(!match)continue
 const type=match[1].trim()
 const input=type==="terrascale.SocketEvent"?"terrascale.socket_event()?":type==="terrascale.Request"?"terrascale.request()?":"terrascale.event<"+type+">()?"
 const send=handler.startsWith("on_ws_")&&handler!=="on_ws_connect"?"terrascale.output(answer.meta,answer.bytes.view_of())":["handle","before_upload","on_ws_connect"].includes(handler)?"terrascale.send(answer)":"terrascale.output(answer,[])"
 output.push(`@export("${handler}")
pub fn guest_${handler}() -> i32 needs { terrascale.Host } {
 try {
  let answer=${handler}(${input})?
  ${send}
 } catch { terrascale.Error {code,message,..} => terrascale.failed(code,message) }
}`)
}
if(output.length===1)throw Error("No public guest handlers found")
await Bun.write(dir+"/exports.blood",output.join("\n\n")+"\n")
