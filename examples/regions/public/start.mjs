import {open} from "./browser/Atlas.mjs"
const calm = matchMedia("(prefers-reduced-motion: reduce)")
const panels = () => [...document.querySelectorAll("#app .grid>section")]
const spot = (panel, item) => (item === 4 ? panel.querySelector("label") : panel.querySelectorAll(".note")[item]).getBoundingClientRect()
const middle = r => [r.x + r.width / 2, r.y + r.height / 2]
const flying = new Set(), counts = new Map()
const layer = document.createElement("div")
layer.className = "flight"
layer.setAttribute("aria-hidden", "true")
document.body.append(layer)
function count(target, panel, ms) {
  const node = panel.querySelector(".arrival b").firstChild
  const start = performance.now(), run = {}
  let shown = `${ms} ms`
  counts.set(target, run)
  const step = t => {
    if (counts.get(target) !== run || !node?.isConnected || node.data !== shown) return
    const k = Math.min(1, Math.max(0, (t - start) / 360))
    shown = `${Math.round(ms * (1 - (1 - k) ** 3))} ms`
    node.data = shown
    if (k < 1) requestAnimationFrame(step)
  }
  requestAnimationFrame(step)
}
function land(r) {
  const ring = document.createElement("b")
  ring.style.cssText = `left:${r.x}px;top:${r.y}px;width:${r.width}px;height:${r.height}px`
  layer.append(ring)
  ring.animate([{opacity: 1, transform: "scale(.96)"}, {opacity: 0, transform: "scale(1.06)"}], {duration: 420, easing: "ease-out"}).onfinish = () => ring.remove()
}
let wrote = 0, slowest = 0
function slow(ms) {
  const start = performance.now() - ms
  if (start - wrote > 40) {
    slowest = 0
    wrote = start
    speed.acted()
  }
  slowest = Math.max(slowest, ms)
  speed.set("own", slowest)
}
function arrive(source, target, item, ms) {
  slow(ms)
  if (calm.matches || document.hidden) return
  requestAnimationFrame(() => {
    const all = panels(), panel = all[target]
    if (!panel) return
    count(target, panel, ms)
    const goal = spot(panel, item), key = `${source}${target}`
    if (source === target || flying.has(key)) return
    flying.add(key)
    const [x, y] = middle(spot(all[source], item)), [u, v] = middle(goal)
    const far = Math.hypot(u - x, v - y), path = document.createElement("div"), dot = document.createElement("i")
    path.style.cssText = `width:${far}px;transform:translate(${x}px,${y}px) rotate(${Math.atan2(v - y, u - x)}rad)`
    path.append(dot)
    layer.append(path)
    dot.animate([{transform: "translateX(-100%)"}, {transform: `translateX(${far}px)`}], {duration: Math.min(450, Math.max(240, ms)), easing: "cubic-bezier(.3,.1,.3,1)"}).onfinish = () => {
      path.remove()
      flying.delete(key)
      land(spot(panel, item))
    }
  })
}
function swap() {
  if (calm.matches) return
  const before = panels().map(p => p.getBoundingClientRect())
  requestAnimationFrame(() => panels().forEach((p, i) => {
    const a = before[i], b = p.getBoundingClientRect()
    if (a.x === b.x && a.y === b.y && a.width === b.width) return
    p.animate([{transformOrigin: "0 0", transform: `translate(${a.x - b.x}px,${a.y - b.y}px) scale(${a.width / b.width},${a.height / b.height})`, opacity: .5}, {transformOrigin: "0 0", transform: "none", opacity: 1}], {duration: 320, easing: "cubic-bezier(.2,.7,.2,1)"})
  }))
}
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
  seed: () => document.getElementById("seed").textContent,
  arrive,
  swap,
}
const [config,app] = await Promise.all([fetch("/atlas/hosts.json").then(r => r.json()),open({modules:{platform}})])
app.start(config.regional,config.closest || location.origin)
document.getElementById("paint").remove()
