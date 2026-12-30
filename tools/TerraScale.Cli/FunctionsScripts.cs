namespace TerraScale.Cli;

internal static class FunctionsScripts
{
    internal const string DevRunner = """
        import http from "node:http";
        import path from "node:path";
        import { pathToFileURL } from "node:url";

        const dir = process.env.TS_FN_DIR;
        const entry = process.env.TS_FN_ENTRY;
        const port = Number(process.env.TS_FN_PORT || "5081");
        const fnName = process.env.TS_FN_NAME || "local-fn";
        const entryPath = path.resolve(dir, entry);

        class UserError extends Error {
          constructor(code, message, status = 400) {
            super(message || code);
            this.name = "UserError";
            this.code = String(code);
            this.status = Number.isInteger(status) && status >= 400 && status <= 499 ? status : 400;
          }
        }

        function unavailable(feature) {
          return new Error(`${feature} is not available in offline ts functions dev; run a local TerraScale server (make local) and deploy with ts functions deploy.`);
        }

        function makeCtx(trigger, handlerName) {
          const log = (level) => (message, fields) => {
            const line = { at: new Date().toISOString(), level, handler: handlerName, message: String(message), fields: fields ?? null };
            console.log(JSON.stringify(line));
          };
          const dbProxy = new Proxy(() => { throw unavailable("ctx.db"); }, {
            get: () => () => { throw unavailable("ctx.db"); },
          });
          const filesProxy = new Proxy({}, {
            get: () => () => { throw unavailable("ctx.files"); },
          });
          const queueProxy = new Proxy({}, {
            get: () => () => { throw unavailable("ctx.queue"); },
          });
          return {
            db: dbProxy,
            files: filesProxy,
            queue: queueProxy,
            secrets: { get: (name) => process.env[String(name)] ?? null },
            fetch: globalThis.fetch,
            functions: { call: async () => { throw unavailable("ctx.functions.call"); } },
            log: { debug: log("debug"), info: log("info"), warn: log("warn"), error: log("error") },
            settings: {},
            invocation: {
              id: `dev-${Date.now().toString(36)}`,
              attempt: 1,
              trigger,
              function: fnName,
              version: "dev",
              callDepth: 0,
              startedAt: new Date().toISOString(),
            },
            UserError,
          };
        }

        async function loadModule() {
          const url = `${pathToFileURL(entryPath).href}?t=${Date.now()}`;
          return await import(url);
        }

        function sendJson(res, status, value) {
          const body = Buffer.from(JSON.stringify(value), "utf8");
          res.writeHead(status, {
            "content-type": "application/json; charset=utf-8",
            "content-length": String(body.length),
            "cache-control": "no-store",
            "x-content-type-options": "nosniff",
          });
          res.end(body);
        }

        async function readBody(req) {
          const chunks = [];
          let total = 0;
          for await (const chunk of req) {
            total += chunk.length;
            if (total > 1024 * 1024) throw new UserError("payload_too_large", "Body exceeds 1 MiB.", 413);
            chunks.push(chunk);
          }
          return Buffer.concat(chunks);
        }

        const server = http.createServer(async (req, res) => {
          try {
            const reqUrl = new URL(req.url || "/", `http://127.0.0.1:${port}`);
            const mod = await loadModule();
            if (req.method === "GET" && reqUrl.pathname === "/manifest") {
              const handlers = Object.keys(mod).filter((k) => {
                const v = mod[k];
                return typeof v === "function" || (v && typeof v === "object" && typeof v.handler === "function");
              });
              sendJson(res, 200, { function: fnName, entry, handlers });
              return;
            }
            if (req.method === "POST" && reqUrl.pathname.startsWith("/call/")) {
              const name = decodeURIComponent(reqUrl.pathname.slice("/call/".length));
              const exported = mod[name];
              const fn = typeof exported === "function" ? exported : (exported && exported.trigger === "call" ? exported.handler : null);
              if (!fn) {
                sendJson(res, 404, { error: "not_found", message: `No call handler named ${name}.` });
                return;
              }
              const raw = await readBody(req);
              const args = raw.length === 0 ? null : JSON.parse(raw.toString("utf8"));
              const output = await fn(makeCtx("call", name), args);
              sendJson(res, 200, output === undefined ? null : output);
              return;
            }
            if (reqUrl.pathname.startsWith("/http/")) {
              const rest = reqUrl.pathname.slice("/http/".length);
              const slash = rest.indexOf("/");
              const name = decodeURIComponent(slash === -1 ? rest : rest.slice(0, slash));
              const subPath = slash === -1 ? "/" : rest.slice(slash);
              const exported = mod[name];
              const fn = exported && exported.trigger === "http" ? exported.handler : null;
              if (!fn) {
                sendJson(res, 404, { error: "not_found", message: `No http handler named ${name}.` });
                return;
              }
              const body = req.method === "GET" || req.method === "HEAD" ? undefined : await readBody(req);
              const webReq = new Request(`https://function.invalid${subPath}${reqUrl.search}`, {
                method: req.method,
                body,
                headers: req.headers["content-type"] ? { "content-type": String(req.headers["content-type"]) } : undefined,
              });
              const result = await fn(makeCtx("http", name), webReq);
              const status = result instanceof Response ? result.status : 200;
              const rawType = result instanceof Response ? (result.headers.get("content-type") || "text/plain; charset=utf-8") : "application/json; charset=utf-8";
              const mime = rawType.split(";")[0].trim().toLowerCase();
              if (status >= 300 && status <= 399) {
                sendJson(res, 502, { error: "redirect_not_allowed", message: "HTTP handlers on the shared domain cannot return redirects." });
                return;
              }
              if (mime !== "application/json" && mime !== "text/plain") {
                sendJson(res, 502, { error: "content_type_not_allowed", message: "Only application/json and text/plain are allowed on the shared domain." });
                return;
              }
              const out = result instanceof Response ? Buffer.from(await result.arrayBuffer()) : Buffer.from(JSON.stringify(result === undefined ? null : result), "utf8");
              const headers = {
                "content-type": mime === "application/json" ? "application/json; charset=utf-8" : "text/plain; charset=utf-8",
                "content-length": String(out.length),
                "cache-control": "no-store",
                "x-content-type-options": "nosniff",
                "content-security-policy": "default-src 'none'; sandbox; frame-ancestors 'none'",
                "x-frame-options": "DENY",
                "referrer-policy": "no-referrer",
                "cross-origin-resource-policy": "same-origin",
                "x-robots-tag": "noindex, nofollow, noarchive",
              };
              if (mime === "text/plain") headers["content-disposition"] = 'attachment; filename="response.txt"';
              res.writeHead(status, headers);
              res.end(out);
              return;
            }
            sendJson(res, 404, { error: "not_found", message: "Use GET /manifest, POST /call/{handler}, or /http/{handler}/..." });
          } catch (err) {
            if (err && err.name === "UserError") {
              sendJson(res, err.status || 400, { code: err.code, message: err.message });
            } else {
              sendJson(res, 500, { error: "function_failed", message: String(err && err.message ? err.message : err) });
            }
          }
        });

        server.listen(port, "127.0.0.1", () => {
          console.log(`ts functions dev listening on http://127.0.0.1:${port}`);
          console.log(`POST http://127.0.0.1:${port}/call/<handler>  or  GET http://127.0.0.1:${port}/manifest`);
        });
        """;

    internal const string InspectManifest = """
        import path from "node:path";
        import { pathToFileURL } from "node:url";

        const marker = Symbol.for("terrascale.functions");
        const entryPath = path.resolve(process.env.TS_FN_ENTRY);
        const mod = await import(pathToFileURL(entryPath).href);
        const handlers = [];
        const secrets = new Set();
        const databases = new Set();
        const buckets = new Set();
        const queues = new Set();
        let sdkVersion = null;
        for (const name of Object.keys(mod)) {
          const value = mod[name];
          const described = value !== null && (typeof value === "object" || typeof value === "function") && Object.hasOwn(value, marker);
          if (!described) {
            if (typeof value === "function") handlers.push({ name, trigger: "call" });
            continue;
          }
          sdkVersion = String(value[marker]);
          if (Object.hasOwn(value, "resources")) {
            for (const x of value.resources.secrets ?? []) secrets.add(x);
            for (const x of value.resources.databases ?? []) databases.add(x);
            for (const x of value.resources.buckets ?? []) buckets.add(x);
            for (const x of value.resources.queues ?? []) queues.add(x);
            continue;
          }
          if (typeof value.handler === "function" && typeof value.trigger === "string") {
            const opts = JSON.parse(JSON.stringify(value.options ?? {}));
            handlers.push({ name, trigger: value.trigger, ...opts });
            if (value.trigger === "queue" && typeof opts.queue === "string") queues.add(opts.queue);
            if (value.trigger === "change" && typeof opts.database === "string") databases.add(opts.database);
          }
        }
        const manifest = {
          formatVersion: 1,
          language: "javascript",
          handlers,
          secrets: [...secrets],
          databases: [...databases],
          buckets: [...buckets],
          queues: [...queues],
        };
        if (sdkVersion) manifest.sdkVersion = sdkVersion;
        process.stdout.write(JSON.stringify(manifest));
        """;
}
