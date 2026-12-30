import {open} from "./browser/Atlas.mjs"
const platform = {
  socket: url => new WebSocket(url),
  request: (url, body) => fetch(url, body ? {method:"POST",body,signal:AbortSignal.timeout(10000)} : {}),
  header: (r, name) => r.headers.get(name) ?? "",
  status: r => r.status,
  text: r => r.text(),
  reader: r => r.body.pipeThrough(new TextDecoderStream()).getReader(),
  read: async stream => (await stream.read()).value ?? "",
  now: () => performance.now(),
  uuid: () => crypto.randomUUID(),
}
const [config,app] = await Promise.all([fetch("/atlas/hosts.json").then(r => r.json()),open({modules:{platform}})])
app.start(config.regional,config.closest || location.origin)
document.getElementById("paint").remove()
