import { createApp, html, type Context } from "@terrascale/guest";
import { type ChatMessage, layout, renderWorkspace } from "./ui";

const MODEL = "gpt-4o-mini";
const ENDPOINT = "https://api.openai.com/v1/chat/completions";

const app = createApp();

app.use(async (c, next) => {
  c.header("content-security-policy", "default-src 'self'; style-src 'self'; script-src 'self'; img-src 'self' data:; form-action 'self'; frame-ancestors 'none'; base-uri 'none'");
  c.header("x-content-type-options", "nosniff");
  c.header("x-frame-options", "DENY");
  c.header("referrer-policy", "strict-origin-when-cross-origin");
  c.header("permissions-policy", "camera=(), microphone=(), geolocation=()");
  return await next();
});

function isSameOrigin(c: Context): boolean {
  const sfs = (c.req.header("sec-fetch-site") ?? "").toLowerCase();
  if (sfs && sfs !== "same-origin" && sfs !== "none") {
    return false;
  }
  const origin = c.req.header("origin");
  if (!origin) {
    return true;
  }
  try {
    return new URL(origin).host.toLowerCase() === c.req.host.toLowerCase();
  } catch {
    return false;
  }
}

function loadMessages(c: Context): ChatMessage[] {
  const result = c.env.db.collection<ChatMessage>("messages").query({ limit: 40 });
  if (!result.ok) {
    c.env.log.warn("message_query_failed", { code: result.error.code });
    return [];
  }
  return result.data.items
    .map((doc) => doc.data)
    .filter((m): m is ChatMessage => Boolean(m && (m.role === "user" || m.role === "assistant") && typeof m.content === "string"));
}

function askModel(
  c: Context,
  history: readonly ChatMessage[],
  prompt: string,
): { readonly reply?: string; readonly error?: string; readonly status: number } {
  const payload = JSON.stringify({
    model: MODEL,
    messages: [
      { role: "system", content: "You are a concise, practical assistant helping a founder build and ship a product." },
      ...history.slice(-10).map((m) => ({ role: m.role, content: m.content })),
      { role: "user", content: prompt },
    ],
  });
  const res = c.env.http.fetch(ENDPOINT, {
    method: "POST",
    headers: [["content-type", "application/json"]],
    secretHeaders: [["authorization", "Bearer {{AI_API_KEY}}"]],
    timeoutMs: 25000,
    body: payload,
  });
  if (!res.ok) {
    if (res.error.code === "forbidden" || res.error.code === "not_found") {
      return { status: 503, error: "Set the AI_API_KEY app secret before sending prompts." };
    }
    c.env.log.error("ai_fetch_failed", { code: res.error.code });
    return { status: 502, error: "Could not reach the configured AI endpoint." };
  }
  if (!res.data.ok) {
    c.env.log.warn("upstream_ai_error", { status: res.data.status });
    return { status: 502, error: `Upstream model returned status ${res.data.status}. Verify AI_API_KEY and billing.` };
  }
  const parsed = res.data.json<{ readonly choices?: readonly { readonly message?: { readonly content?: string } }[] }>();
  if (!parsed.ok) {
    return { status: 502, error: "Upstream model returned invalid JSON." };
  }
  const reply = parsed.data.choices?.[0]?.message?.content?.trim();
  if (!reply) {
    return { status: 502, error: "Upstream model returned an empty response." };
  }
  return { status: 200, reply };
}

function handleAsk(c: Context, wantsJson: boolean) {
  if (!isSameOrigin(c)) {
    return c.json({ error: "cross-site request blocked" }, 403);
  }
  if (c.req.bytes().length > 16384) {
    return wantsJson ? c.json({ error: "prompt too large" }, 413) : c.redirect("/?error=length", 303);
  }
  let prompt = "";
  if (wantsJson) {
    const parsed = c.req.json<{ readonly prompt?: unknown }>();
    if (!parsed.ok) {
      return c.json({ error: "invalid json body" }, 400);
    }
    prompt = typeof parsed.data.prompt === "string" ? parsed.data.prompt.trim() : "";
  } else {
    prompt = (new URLSearchParams(c.req.text()).get("prompt") ?? "").trim();
  }
  if (prompt.length < 1 || prompt.length > 2000) {
    return wantsJson ? c.json({ error: "prompt must be 1 to 2000 characters" }, 400) : c.redirect("/?error=length", 303);
  }

  const history = loadMessages(c);
  const messages = c.env.db.collection<ChatMessage>("messages");
  const savedUser = messages.insert({ role: "user", content: prompt, createdAt: new Date().toISOString() });
  if (!savedUser.ok) {
    c.env.log.error("user_message_insert_failed", { code: savedUser.error.code });
    return wantsJson ? c.json({ error: "database unavailable" }, 503) : c.redirect("/?error=save", 303);
  }

  const result = askModel(c, history, prompt);
  if (!result.reply) {
    const notice = result.error ?? "Assistant request failed.";
    if (wantsJson) {
      return c.json({ error: notice }, result.status);
    }
    return c.html(renderWorkspace(c.req, c.req.app || "{{APP_NAME}}", loadMessages(c), notice));
  }

  const savedAssistant = messages.insert({ role: "assistant", content: result.reply, createdAt: new Date().toISOString() });
  if (!savedAssistant.ok) {
    c.env.log.warn("assistant_message_insert_failed", { code: savedAssistant.error.code });
  }
  if (wantsJson) {
    return c.json({ model: MODEL, reply: result.reply });
  }
  return c.redirect("/", 303);
}

app.get("/health", (c) => c.json({ ok: true, app: c.req.app || "{{APP_NAME}}", model: MODEL }));

app.post("/api/chat", (c) => handleAsk(c, true));

app.post("/ask", (c) => handleAsk(c, false));

app.post("/clear", (c) => {
  if (!isSameOrigin(c)) {
    return c.json({ error: "cross-site request blocked" }, 403);
  }
  const cleared = c.env.db.collection<ChatMessage>("messages").bulkDelete({});
  if (!cleared.ok) {
    c.env.log.warn("clear_chat_failed", { code: cleared.error.code });
  }
  return c.redirect("/", 303);
});

app.get("/", (c) => {
  const err = c.req.queryParam("error");
  const notice = err === "length"
    ? "Enter a message between 1 and 2000 characters."
    : err === "save"
      ? "Could not save your message. Try again."
      : null;
  return c.html(renderWorkspace(c.req, c.req.app || "{{APP_NAME}}", loadMessages(c), notice));
});

app.notFound((c) => {
  const appName = c.req.app || "{{APP_NAME}}";
  return c.html(
    layout(c.req, appName, html`<section class="welcome"><h1>Page not found</h1><a class="btn" href="/">Back to chat</a></section>`),
    404,
  );
});

export function handle(): Promise<number> {
  return app.handle();
}
