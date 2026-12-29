import { spawnSync } from "node:child_process";
import fs from "node:fs";
import { createServer, type Server } from "node:https";
import net from "node:net";
import path from "node:path";
import { ok } from "./assert.ts";

const hosts = ["oauth2.googleapis.com", "www.googleapis.com", "github.com", "api.github.com"] as const;

const listen = (server: net.Server | Server): Promise<number> =>
  new Promise((resolve, reject) => {
    server.once("error", reject);
    server.listen(0, "127.0.0.1", () => {
      const address = server.address();
      if (address === null || typeof address === "string") {
        reject(new Error("the social provider stand-in has no port"));
        return;
      }
      resolve(address.port);
    });
  });

export class SocialProviders {
  readonly env: Readonly<Record<string, string>>;
  readonly #servers: readonly (net.Server | Server)[];
  readonly #sockets: Set<net.Socket>;

  private constructor(env: Readonly<Record<string, string>>, servers: readonly (net.Server | Server)[], sockets: Set<net.Socket>) {
    this.env = env;
    this.#servers = servers;
    this.#sockets = sockets;
  }

  static async start(dir: string, email: string): Promise<SocialProviders> {
    const key = path.join(dir, "providers.key");
    const cert = path.join(dir, "providers.crt");
    const made = spawnSync("openssl", [
      "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-days", "2", "-keyout", key, "-out", cert,
      "-subj", "/CN=TerraScale e2e providers", "-addext", `subjectAltName=${hosts.map((host) => `DNS:${host}`).join(",")}`,
    ], { encoding: "utf8" });
    ok(made.status === 0, `openssl makes the provider certificate: ${made.stderr}`);
    const answers: Readonly<Record<string, unknown>> = {
      "oauth2.googleapis.com/token": { access_token: "stand-in" },
      "www.googleapis.com/oauth2/v3/userinfo": { sub: "google-1", email: `google-${email}`, email_verified: true, name: "Google User" },
      "github.com/login/oauth/access_token": { access_token: "stand-in" },
      "api.github.com/user": { id: 1, login: "octo", name: "GitHub User" },
      "api.github.com/user/emails": [{ email: `github-${email}`, primary: true, verified: true }],
    };
    const providers = createServer({ key: fs.readFileSync(key), cert: fs.readFileSync(cert) }, (req, res) => {
      req.resume();
      const answer = answers[`${req.headers.host ?? ""}${req.url ?? ""}`];
      res.writeHead(answer === undefined ? 404 : 200, { "content-type": "application/json", connection: "close" });
      res.end(JSON.stringify(answer ?? {}));
    });
    const providersPort = await listen(providers);
    const sockets = new Set<net.Socket>();
    const track = (socket: net.Socket): void => {
      sockets.add(socket);
      socket.on("error", () => socket.destroy());
      socket.on("close", () => sockets.delete(socket));
    };
    const tunnel = net.createServer((client) => {
      track(client);
      let head = "";
      const read = (chunk: Buffer): void => {
        head += chunk.toString("latin1");
        if (!head.includes("\r\n\r\n")) {
          return;
        }
        client.off("data", read);
        const host = /^CONNECT ([^:\s]+):443 /.exec(head)?.[1];
        if (host === undefined || !hosts.some((known) => known === host)) {
          client.end("HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\n\r\n");
          return;
        }
        const upstream = net.connect(providersPort, "127.0.0.1", () => {
          client.write("HTTP/1.1 200 Connection Established\r\n\r\n");
          client.pipe(upstream);
          upstream.pipe(client);
        });
        track(upstream);
      };
      client.on("data", read);
    });
    const tunnelPort = await listen(tunnel);
    return new SocialProviders({
      HTTPS_PROXY: `http://127.0.0.1:${tunnelPort}`,
      https_proxy: `http://127.0.0.1:${tunnelPort}`,
      SSL_CERT_FILE: cert,
      TS_GOOGLE_CLIENT_ID: "google-stand-in",
      TS_GOOGLE_CLIENT_SECRET: "google-stand-in-secret",
      TS_GITHUB_CLIENT_ID: "github-stand-in",
      TS_GITHUB_CLIENT_SECRET: "github-stand-in-secret",
    }, [tunnel, providers], sockets);
  }

  stop(): void {
    for (const socket of this.#sockets) {
      socket.destroy();
    }
    for (const server of this.#servers) {
      server.close();
    }
  }
}
