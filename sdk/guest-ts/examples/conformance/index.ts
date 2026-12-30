import { createApp, QueryBuilder, requireUser } from "../../src/index.ts";

const app = createApp();
app.get("/ping", (c) => c.text("pong"));
app.get("/hello/:name", (c) => c.text("Hello " + c.req.param("name")));
app.get("/auth", requireUser((c) => c.text(c.req.user!.id)));
app.get("/hash", (c) => {
  const hash = c.env.crypto.hash("sha256", new Uint8Array([97, 98, 99]));
  if (!hash.ok) return c.text("hash failed", 500);
  return c.text(Array.from(hash.data, (b) => b.toString(16).padStart(2, "0")).join(""));
});

export function handle(): Promise<number> {
  return app.handle();
}

app.get("/session", (c) => {
  const session = c.env.auth.session();
  return session.ok && !session.data.user ? c.text("anonymous") : c.text("session failed", 500);
});
app.post("/notes", (c) => {
  const notes = c.env.db.collection<{ title: string }>("notes");
  if (!notes.insert({ title: "hello" }).ok) return c.text("insert failed", 500);
  for (const page of new QueryBuilder(notes).whereEq("title", "hello").limit(1).pages()) {
    if (!page.ok) return c.text("query failed", 500);
    if (page.data.items[0]) return c.text(page.data.items[0].data.title);
  }
  return c.text("empty", 404);
});
app.post("/files", (c) => {
  const bucket = c.env.files.bucket("files");
  if (!bucket.put("sample", new Uint8Array([97, 98, 99, 100])).ok) return c.text("put failed", 500);
  const file = bucket.get("sample", { offset: 1, length: 2 });
  return file.ok ? c.text(String.fromCharCode(...file.data.body)) : c.text("read failed", 500);
});
app.post("/queue", (c) => {
  const inbox = c.env.queues.queue<string>("inbox");
  if (!inbox.send("hello").ok) return c.text("send failed", 500);
  const batch = inbox.receive({ max: 1, leaseSeconds: 60 });
  const message = batch.ok && batch.data.messages[0];
  if (!message || !inbox.ack(message.id, message.lease).ok) return c.text("ack failed", 500);
  return c.text(message.payload);
});
app.post("/room", (c) => {
  const result = c.env.realtime.publish("lobby", "note", "hello");
  return result.ok ? c.text(result.data.delivered) : c.text("publish failed", 500);
});
app.post("/purge", (c) => {
  const result = c.env.realtime.purgeCache(["notes"]);
  return result.ok ? c.text(result.data.delivered) : c.text("purge failed", 500);
});

import {
  buildLiveDirective, buildProxyDirective, buildSocketDirective, callHostRaw,
  escapeHtml, onStart, onStop, ok, signInUrl, signOutUrl, startSpan,
  type HostFunctionName, type ManifestDescription,
} from "../../src/index.ts";

let started = "";
export function on_start() {
  return onStart(({ instance }) => { started = instance.id; });
}
export function on_stop() {
  return onStop(() => { started = ""; });
}
app.beforeUpload((c) => c.text("ok"));
export function before_upload() { return app.onBeforeUpload(); }
app.tool("handle_tool", (input) => ok({ result: input.payload }));
export function handle_tool() { return app.runTool("handle_tool"); }
const label = { "pt-BR": "Notas", en: "Notes" };
const description: ManifestDescription = {
  menu: [{ id: "notes", path: "/notes", label }],
  permissions: [{ id: "read", label }],
  tools: [{ name: "lookup", export: "handle_tool", description: label, input: { type: "object" } }],
};
app.describe(description);
export function describe_manifest() { return app.describeManifest(); }
const quote = (reference: string) => ({ reference, amount: 125, currency: "usd", title: "Note" });
const confirm = (receipt: string) => receipt.length > 0;
app.payment({
  quote: (input) => ok(quote(input.reference)),
  confirm: (input) => ok(confirm(input.receipt) ? { accepted: true } : { accepted: false, status: 400 }),
});
export function payment_quote() { return app.paymentQuote(); }
export function payment_confirm() { return app.paymentConfirm(); }
const consume = (event: { payload: string }) => event.payload;
const job = (event: { payload: string }) => event.payload;
const cron = (event: { name: string }) => event.name;
app.queue<string>((event) => { consume(event); return ok(undefined); });
app.job<string>("on_job", (event) => { job(event); return ok(undefined); });
app.cron((event) => { cron(event); return ok(undefined); });
export function on_queue_message() { return app.onQueueMessage(); }
export function on_job() { return app.runJob("on_job"); }
export function on_cron() { return app.onCron(); }

app.get("/cookie", (c) => c.text(c.req.cookie("theme") ?? ""));
app.post("/form", (c) => c.text(c.req.formValue("title") ?? ""));
app.post("/escape", (c) => c.text(escapeHtml(c.req.text())));
app.get("/shared", (c) => c.text(c.sharedAsset("theme", "theme.css") ?? ""));
app.get("/links", (c) => c.text(signInUrl("/notes") + " " + signOutUrl("/notes")));
app.get("/cache", (c) => c.cachePublic(60).text("cached"));
app.get("/instance", (c) => c.text(started && started === c.raw.instance?.id ? "started" : "missing"));
app.post("/cursor", (c) => {
  const notes = c.env.db.collection<{ title: string }>("notes");
  for (let i = 0; i < 2; i++) {
    if (!notes.insert({ title: "cursor" }).ok) return c.text("insert failed", 500);
  }
  let count = 0;
  for (const page of new QueryBuilder(notes).whereEq("title", "cursor").limit(1).pages()) {
    if (!page.ok) return c.text(page.error.code, 500);
    count += page.data.items.length;
  }
  return c.text(String(count));
});
app.post("/conflict", (c) => {
  const notes = c.env.db.collection<{ title: string }>("notes");
  const first = notes.insert({ title: "first" });
  if (!first.ok || !notes.update(first.data.id, { title: "second" }).ok) return c.text("write failed", 500);
  const stale = notes.update(first.data.id, { title: "third" }, { expectedUpdatedAt: first.data.updatedAt });
  return c.text(stale.ok ? "unexpected success" : stale.error.code);
});
app.post("/upload", (c) => c.text(c.req.uploads[0]?.fileName ?? ""));
app.get("/live", (c) => {
  const d = buildLiveDirective({ room: "notes", render: "render" });
  return c.text(d.kind + ":" + d.room);
});
app.get("/socket", (c) => {
  const d = buildSocketDirective({ room: ["notes"] });
  return c.text(d.kind + ":" + d.room?.[0]);
});
app.get("/proxy", (c) => {
  const d = buildProxyDirective({ url: "https://example.invalid/", transform: "transform" });
  return c.text(d.kind + ":" + d.transform);
});
app.get("/manifest", (c) => c.text([description.menu[0]?.id, description.menu[0]?.path,
  description.permissions[0]?.id, description.tools[0]?.name].join(":")));
app.post("/quote", (c) => {
  const payment = quote(c.req.text());
  return c.text([payment.reference, payment.amount, payment.currency].join(":"));
});
app.post("/confirm", (c) => c.text(confirm(c.req.text()) ? "200" : "400"));
app.post("/consumer", (c) => c.text(consume({ payload: c.req.text() })));
app.post("/job", (c) => c.text(job({ payload: c.req.text() })));
app.post("/cron", (c) => c.text(cron({ name: c.req.text() })));
app.post("/timing-error", async (c) => {
  const probe = new Error("probe");
  try {
    await startSpan("failure", async () => {
      await Promise.resolve();
      throw probe;
    });
  } catch (error) {
    if (error !== probe) throw error;
    return c.text("caught");
  }
  return c.text("unexpected");
});
app.post("/timing", (c) => {
  const end = startSpan("timing");
  const response = c.text("timed");
  end();
  return response;
});
app.post("/host/:module/:op", (c) => {
  const module = c.req.param("module") as HostFunctionName;
  const input = c.req.json<Record<string, unknown>>();
  if (!input.ok || input.data.op !== c.req.param("op")) return c.text("invalid operation", 400);
  const raw = new TextEncoder().encode(c.req.header("X-Probe-Body") ?? "");
  const outcome = callHostRaw<unknown>(module, input.data, raw);
  if (!outcome.ok) return c.json({ code: outcome.error.code });
  const result = module === "ts_secrets" ? { value: "[redacted]" } : outcome.data.result;
  return c.json({ result, bytes: outcome.data.body.length });
});
