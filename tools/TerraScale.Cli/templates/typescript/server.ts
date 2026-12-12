import { randomUUID } from "node:crypto"
import { createServer } from "node:http"

const region = process.env.TS_REGION ?? "local"
const port = parsePort(process.env.PORT)

function parsePort(value: string | undefined): number {
  const trimmed = value?.trim()
  if (trimmed !== undefined && /^\d+$/.test(trimmed)) {
    const parsed = Number(trimmed)
    if (parsed >= 1 && parsed <= 65535) {
      return parsed
    }
  }
  return 8080
}

function resolveRequestId(header: string | string[] | undefined): string {
  const raw = Array.isArray(header) ? header[0] : header
  const candidate = raw?.trim()
  if (candidate !== undefined && /^[\x21-\x7e]{1,128}$/.test(candidate)) {
    return candidate
  }
  return randomUUID()
}

const server = createServer((request, response) => {
  response.setHeader("X-Request-ID", resolveRequestId(request.headers["x-request-id"]))
  response.setHeader("Content-Type", "text/plain; charset=utf-8")

  if (request.method !== "GET" && request.method !== "HEAD") {
    response.writeHead(405, { Allow: "GET, HEAD" })
    response.end("Method not allowed\n")
    return
  }

  const path: string = request.url?.split("?", 1)[0] ?? "/"
  switch (path) {
    case "/":
      response.end(`Hello from ${region}!\n`)
      break
    case "/health/ready":
      response.end("ready\n")
      break
    case "/api/region":
      response.setHeader("Content-Type", "application/json")
      response.end(JSON.stringify({ region }))
      break
    default:
      response.writeHead(404)
      response.end("Not found\n")
  }
})

let closing = false
function shutdown(): void {
  if (closing) {
    return
  }
  closing = true
  server.close()
}

server.listen(port, "0.0.0.0")
process.once("SIGTERM", shutdown)
process.once("SIGINT", shutdown)
