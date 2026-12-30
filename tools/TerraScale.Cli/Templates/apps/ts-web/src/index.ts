import { createApp, html, type Context } from "@terrascale/guest";
import { type Bookmark, type BookmarkView, layout, renderShelf } from "./ui";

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

function safeUrl(raw: string): { href: string; host: string } | null {
  try {
    const parsed = new URL(raw);
    if (parsed.protocol !== "https:" && parsed.protocol !== "http:") {
      return null;
    }
    return { href: parsed.toString(), host: parsed.host };
  } catch {
    return null;
  }
}

function loadBookmarks(c: Context): BookmarkView[] {
  const result = c.env.db.collection<Bookmark>("bookmarks").query({ limit: 100, total: true });
  if (!result.ok) {
    c.env.log.warn("bookmark_query_failed", { code: result.error.code });
    return [];
  }
  const items: BookmarkView[] = [];
  for (const doc of result.data.items) {
    const data = doc.data;
    if (!data || typeof data.title !== "string" || typeof data.url !== "string") {
      continue;
    }
    const checked = safeUrl(data.url);
    if (!checked) {
      continue;
    }
    items.push({
      id: doc.id,
      title: data.title,
      url: checked.href,
      host: checked.host,
      tag: (data.tag || "general").toLowerCase(),
      note: data.note || "",
    });
  }
  return items.sort((a, b) => a.title.localeCompare(b.title));
}

app.get("/health", (c) => c.json({ ok: true, app: c.req.app || "{{APP_NAME}}" }));

app.get("/api/bookmarks", (c) => c.json({ items: loadBookmarks(c) }));

app.post("/bookmarks", (c) => {
  if (!isSameOrigin(c)) {
    return c.json({ error: "cross-site request blocked" }, 403);
  }
  if (c.req.bytes().length > 16384) {
    return c.redirect("/?error=invalid", 303);
  }
  const form = new URLSearchParams(c.req.text());
  const title = (form.get("title") ?? "").trim();
  const rawUrl = (form.get("url") ?? "").trim();
  const tag = (form.get("tag") ?? "general").trim().toLowerCase().slice(0, 24) || "general";
  const note = (form.get("note") ?? "").trim().slice(0, 280);
  if (title.length < 2 || title.length > 90) {
    return c.redirect("/?error=title", 303);
  }
  const checked = safeUrl(rawUrl);
  if (!checked || checked.href.length > 500) {
    return c.redirect("/?error=url", 303);
  }
  const saved = c.env.db.collection<Bookmark>("bookmarks").insert({
    title,
    url: checked.href,
    tag,
    note,
  });
  if (!saved.ok) {
    c.env.log.error("bookmark_insert_failed", { code: saved.error.code });
    return c.redirect("/?error=save", 303);
  }
  return c.redirect("/?saved=1", 303);
});

app.post("/bookmarks/delete", (c) => {
  if (!isSameOrigin(c)) {
    return c.json({ error: "cross-site request blocked" }, 403);
  }
  const id = (new URLSearchParams(c.req.text()).get("id") ?? "").trim();
  if (id && id.length <= 128) {
    const deleted = c.env.db.collection<Bookmark>("bookmarks").delete(id);
    if (!deleted.ok) {
      c.env.log.warn("bookmark_delete_failed", { code: deleted.error.code });
    }
  }
  return c.redirect("/", 303);
});

app.get("/", (c) => {
  const appName = c.req.app || "{{APP_NAME}}";
  const query = (c.req.queryParam("q") ?? "").trim();
  const activeTag = (c.req.queryParam("tag") ?? "").trim().toLowerCase();
  const all = loadBookmarks(c);
  const tags = Array.from(new Set(all.map((item) => item.tag))).sort();
  const filtered = all.filter((item) => {
    if (activeTag && item.tag !== activeTag) return false;
    if (!query) return true;
    const needle = query.toLowerCase();
    return (
      item.title.toLowerCase().includes(needle)
      || item.host.toLowerCase().includes(needle)
      || item.tag.includes(needle)
      || item.note.toLowerCase().includes(needle)
    );
  });

  let notice: { readonly kind: "ok" | "err"; readonly text: string } | null = null;
  if (c.req.queryParam("saved") === "1") {
    notice = { kind: "ok", text: "Link added to your shelf." };
  } else if (c.req.queryParam("error") === "url") {
    notice = { kind: "err", text: "Enter a valid http:// or https:// URL." };
  } else if (c.req.queryParam("error") === "title") {
    notice = { kind: "err", text: "Title must be between 2 and 90 characters." };
  } else if (c.req.queryParam("error")) {
    notice = { kind: "err", text: "Could not save that link. Try again." };
  }

  return c.html(renderShelf(c.req, appName, filtered, query, tags, activeTag, notice));
});

app.notFound((c) => {
  const appName = c.req.app || "{{APP_NAME}}";
  return c.html(
    layout(c.req, appName, html`<section class="card empty"><h1>Page not found</h1><a class="btn" href="/">Back to shelf</a></section>`),
    404,
  );
});

export function handle(): Promise<number> {
  return app.handle();
}
