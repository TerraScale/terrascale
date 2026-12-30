import { spawnSync } from "node:child_process";
import fs from "node:fs";
import fsp from "node:fs/promises";
import { createServer, type Server } from "node:https";
import os from "node:os";
import path from "node:path";
import type { AddressInfo } from "node:net";
import type { TLSSocket } from "node:tls";
import { ok } from "./assert.ts";

export const wasmServiceHosts = {
  mtls: "mtls.test.example",
  stream: "stream.test.example",
  redirect: "redirect.test.example",
  privateBlocked: "private.test.example",
} as const;

function openssl(args: readonly string[], label: string): void {
  const result = spawnSync("openssl", [...args], { encoding: "utf8" });
  ok(result.status === 0, `${label}: openssl exited ${result.status}: ${result.stderr}`);
}

function listenHttps(server: Server): Promise<number> {
  return new Promise((resolve, reject) => {
    server.once("error", reject);
    server.listen(0, "127.0.0.1", () => {
      const address = server.address() as AddressInfo | null;
      if (address === null) {
        reject(new Error("fake TLS service has no port"));
        return;
      }
      resolve(address.port);
    });
  });
}

export type WasmTestCerts = {
  readonly caCertPath: string;
  readonly clientCertPem: string;
  readonly clientPkcs12Base64: string;
  readonly clientPkcs12Password: string;
};

export class WasmServices {
  readonly dir: string;
  readonly env: Readonly<Record<string, string>>;
  readonly mtlsUrl: string;
  readonly streamUrl: string;
  readonly redirectUrl: string;
  readonly privateBlockedUrl: string;
  readonly certs: WasmTestCerts;
  mtlsHits = 0;
  redirectHits = 0;
  readonly #servers: readonly Server[];

  private constructor(
    dir: string,
    env: Readonly<Record<string, string>>,
    mtlsUrl: string,
    streamUrl: string,
    redirectUrl: string,
    privateBlockedUrl: string,
    certs: WasmTestCerts,
    servers: readonly Server[],
  ) {
    this.dir = dir;
    this.env = env;
    this.mtlsUrl = mtlsUrl;
    this.streamUrl = streamUrl;
    this.redirectUrl = redirectUrl;
    this.privateBlockedUrl = privateBlockedUrl;
    this.certs = certs;
    this.#servers = servers;
  }

  static async start(): Promise<WasmServices> {
    const dir = await fsp.mkdtemp(path.join(os.tmpdir(), "terrascale-wasm-svc-"));
    const caKey = path.join(dir, "ca.key");
    const caCert = path.join(dir, "ca.crt");
    const serverKey = path.join(dir, "server.key");
    const serverCsr = path.join(dir, "server.csr");
    const serverCert = path.join(dir, "server.crt");
    const serverExt = path.join(dir, "server.ext");
    const clientKey = path.join(dir, "client.key");
    const clientCsr = path.join(dir, "client.csr");
    const clientCert = path.join(dir, "client.crt");
    const clientExt = path.join(dir, "client.ext");
    const clientPfx = path.join(dir, "client.p12");
    const clientPassword = "e2e-client-cert-password";

    openssl(["req", "-x509", "-newkey", "rsa:2048", "-nodes", "-days", "2", "-keyout", caKey, "-out", caCert, "-subj", "/CN=TerraScale E2E CA"], "generate CA");
    openssl(["req", "-newkey", "rsa:2048", "-nodes", "-keyout", serverKey, "-out", serverCsr, "-subj", "/CN=mtls.test.example"], "generate server CSR");
    await fsp.writeFile(
      serverExt,
      `subjectAltName=DNS:${wasmServiceHosts.mtls},DNS:${wasmServiceHosts.stream},DNS:${wasmServiceHosts.redirect},DNS:${wasmServiceHosts.privateBlocked}\nextendedKeyUsage=serverAuth\n`,
    );
    openssl(["x509", "-req", "-in", serverCsr, "-CA", caCert, "-CAkey", caKey, "-CAcreateserial", "-out", serverCert, "-days", "2", "-extfile", serverExt], "sign server cert");

    openssl(["req", "-newkey", "rsa:2048", "-nodes", "-keyout", clientKey, "-out", clientCsr, "-subj", "/CN=wasm-e2e-client"], "generate client CSR");
    await fsp.writeFile(clientExt, "basicConstraints=CA:FALSE\nkeyUsage=digitalSignature,keyEncipherment\nextendedKeyUsage=clientAuth\n");
    openssl(["x509", "-req", "-in", clientCsr, "-CA", caCert, "-CAkey", caKey, "-CAcreateserial", "-out", clientCert, "-days", "2", "-extfile", clientExt], "sign client cert");
    openssl(["pkcs12", "-export", "-inkey", clientKey, "-in", clientCert, "-out", clientPfx, "-passout", `pass:${clientPassword}`], "export client pkcs12");

    const caPem = await fsp.readFile(caCert);
    const serverKeyPem = await fsp.readFile(serverKey);
    const serverCertPem = await fsp.readFile(serverCert);
    const clientCertPem = await fsp.readFile(clientCert, "utf8");
    const clientPkcs12Base64 = (await fsp.readFile(clientPfx)).toString("base64");

    let holder: WasmServices | undefined;

    const mtlsServer = createServer(
      { key: serverKeyPem, cert: serverCertPem, ca: caPem, requestCert: true, rejectUnauthorized: true },
      (req, res) => {
        if (holder !== undefined) holder.mtlsHits += 1;
        const chunks: Buffer[] = [];
        req.on("data", (c: Buffer) => chunks.push(c));
        req.on("end", () => {
          const socket = req.socket as TLSSocket;
          const peer = socket.getPeerCertificate();
          const body = Buffer.concat(chunks).toString("utf8");
          res.writeHead(200, { "content-type": "application/json", connection: "close" });
          res.end(JSON.stringify({
            ok: true,
            authorized: socket.authorized,
            clientCn: peer.subject?.CN ?? "",
            method: req.method,
            path: req.url,
            authorization: req.headers["authorization"] ?? "",
            body,
          }));
        });
      },
    );

    const streamServer = createServer({ key: serverKeyPem, cert: serverCertPem }, (req, res) => {
      req.resume();
      res.writeHead(200, {
        "content-type": "text/event-stream",
        "cache-control": "no-cache",
        connection: "keep-alive",
      });
      const events = [
        { event: "delta", data: "alpha" },
        { event: "delta", data: "beta" },
        { event: "done", data: "complete" },
      ];
      let index = 0;
      const sendNext = (): void => {
        if (res.writableEnded || res.destroyed) return;
        const ev = events[index];
        if (ev === undefined) {
          res.end();
          return;
        }
        index += 1;
        res.write(`event: ${ev.event}\ndata: ${ev.data}\n\n`);
        setTimeout(sendNext, 25);
      };
      sendNext();
    });

    const redirectServer = createServer({ key: serverKeyPem, cert: serverCertPem }, (req, res) => {
      req.resume();
      if (holder !== undefined) holder.redirectHits += 1;
      res.writeHead(302, { location: "https://169.254.169.254/latest/meta-data/", connection: "close" });
      res.end();
    });

    const [mtlsPort, streamPort, redirectPort] = await Promise.all([
      listenHttps(mtlsServer),
      listenHttps(streamServer),
      listenHttps(redirectServer),
    ]);

    const env: Record<string, string> = {
      TS_APPS_EGRESS_TEST_HOSTS: [
        `${wasmServiceHosts.mtls}=127.0.0.1`,
        `${wasmServiceHosts.stream}=127.0.0.1`,
        `${wasmServiceHosts.redirect}=127.0.0.1`,
        `${wasmServiceHosts.privateBlocked}=127.0.0.1`,
      ].join(","),
      TS_APPS_EGRESS_TEST_ENDPOINTS: [
        `127.0.0.1:${mtlsPort}`,
        `127.0.0.1:${streamPort}`,
        `127.0.0.1:${redirectPort}`,
      ].join(","),
      SSL_CERT_FILE: caCert,
    };

    holder = new WasmServices(
      dir,
      env,
      `https://${wasmServiceHosts.mtls}:${mtlsPort}`,
      `https://${wasmServiceHosts.stream}:${streamPort}`,
      `https://${wasmServiceHosts.redirect}:${redirectPort}`,
      `https://${wasmServiceHosts.privateBlocked}`,
      {
        caCertPath: caCert,
        clientCertPem,
        clientPkcs12Base64,
        clientPkcs12Password: clientPassword,
      },
      [mtlsServer, streamServer, redirectServer],
    );
    return holder;
  }

  async close(): Promise<void> {
    await Promise.all(
      this.#servers.map(
        (server) =>
          new Promise<void>((resolve) => {
            server.closeAllConnections?.();
            server.close(() => resolve());
          }),
      ),
    );
    await fsp.rm(this.dir, { recursive: true, force: true });
  }
}

export async function verifyXmlSignatureIndependently(
  signedXml: string,
  caCertPath: string,
  idElementName = "infNFe",
): Promise<void> {
  const dir = await fsp.mkdtemp(path.join(os.tmpdir(), "terrascale-xmlsec-"));
  try {
    const xmlPath = path.join(dir, "signed.xml");
    await fsp.writeFile(xmlPath, signedXml, "utf8");
    const verify = spawnSync(
      "xmlsec1",
      ["--verify", "--id-attr:Id", idElementName, "--trusted-pem", caCertPath, xmlPath],
      { encoding: "utf8" },
    );
    ok(verify.status === 0, `xmlsec1 failed to verify XML signature (exit ${verify.status}): ${verify.stderr || verify.stdout}`);
  } finally {
    await fsp.rm(dir, { recursive: true, force: true });
  }
}

export function extractCertPemFromPfx(pkcs12Base64: string, password: string): string {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), "terrascale-pfx-"));
  try {
    const pfxPath = path.join(dir, "in.p12");
    fs.writeFileSync(pfxPath, Buffer.from(pkcs12Base64, "base64"));
    const out = spawnSync("openssl", ["pkcs12", "-in", pfxPath, "-clcerts", "-nokeys", "-passin", `pass:${password}`], { encoding: "utf8" });
    ok(out.status === 0, `openssl failed to extract certificate from pkcs12: ${out.stderr}`);
    return out.stdout;
  } finally {
    fs.rmSync(dir, { recursive: true, force: true });
  }
}
