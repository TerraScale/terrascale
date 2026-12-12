import { randomUUID } from "node:crypto"
import { createServer } from "node:http"

const region = process.env.TS_REGION ?? "local"
const server = createServer((request, response) => {
  response.setHeader("X-Request-ID", randomUUID())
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

server.listen(8080, "0.0.0.0")
process.once("SIGTERM", () => server.close())
