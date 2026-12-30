globalThis.self = globalThis
const encoder = new TextEncoder()
const decoder = new TextDecoder("utf-8", {fatal:true, ignoreBOM:true})
function encode(meta, body) {
  const bytes = encoder.encode(meta)
  const frame = new Uint8Array(8 + bytes.length + body.length)
  frame[0] = 1
  new DataView(frame.buffer).setUint32(4, bytes.length, true)
  frame.set(bytes, 8)
  frame.set(body, 8 + bytes.length)
  return frame
}
function decode(frame) {
  const view = new DataView(frame.buffer, frame.byteOffset, frame.byteLength)
  if (view.getUint32(0,true) !== 1) throw Error("Set manifest wire to json")
  const end = view.getUint32(4,true) + 8
  if (end > frame.length) throw Error("Truncated TerraScale frame")
  return [decoder.decode(frame.subarray(8,end)),frame.subarray(end)]
}
globalThis.tsCall = (name,meta,body) => decode(__host(name,encode(meta,body)))
globalThis.tsOutput = (meta,body) => __output(encode(meta,body))
globalThis.tsRegister = (name,handler) => {
  module.exports[name] = () => {
    try {
      const result = handler(...decode(__input()))
      return result instanceof Promise ? result.catch(reportGuestError) : result
    } catch (error) {
      reportGuestError(error)
    }
  }
}
globalThis.dartPrint = message => tsCall("ts_log",JSON.stringify({op:"write",level:"info",message:String(message)}),new Uint8Array())
console.log = dartPrint
globalThis.setTimeout = globalThis.setInterval = () => { throw Error("Timers are unsupported in TerraScale apps. Schedule a job instead.") }
globalThis.scheduleImmediate = queueMicrotask;
function reportGuestError(error) {
  const stack = String(error?.stack ?? error)
  const {source,table} = tsLocations
  for (const match of stack.matchAll(/index\.js:(\d+):(\d+)/g)) {
    const segments = table[match[1]]
    if (!segments) continue
    const position = segments.findLast(item => item[0] <= Number(match[2])) ?? segments[0]
    if (position) throw Error(source+":"+position[1]+":"+position[2]+" "+String(error?.message ?? error))
  }
  throw Error(String(error?.message ?? error)+"\n"+stack)
}
