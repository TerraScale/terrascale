const wat=await Bun.stdin.text()
let methods=""
const linked=wat.replace(/^  \(import "env" "guest_marker_(get|set)" \(func (\S+) \(type (\S+)\)\)\)$/gm,(_,op,id,type)=>{
 methods+=op==="get"?`  (func ${id} (type ${type}) (result i64) global.get $instance_marker)\n`:`  (func ${id} (type ${type}) (param i64) local.get 0 global.set $instance_marker)\n`
 return ""
}).replace(/^  \(export "(?:__)?blood_.*$/gm,"").replaceAll('(import "env" "clock_time_get"','(import "wasi_snapshot_preview1" "clock_time_get"').replaceAll('(import "env"', '(import "terrascale"')
process.stdout.write(methods?linked.replace(/^  \(func /m,()=>`  (global $instance_marker (mut i64) (i64.const 0))\n${methods}  (func `):linked)
