import { createElement as h } from "react";
import type { Root } from "react-dom/client";
import { renderToString } from "react-dom/server";
import { createClient, matchResult, unwrapOr, type SdkResult } from "@terrascale/sdk";
import { check, emit, log, must, now, readEnv, runtimeInfo, sleep, waitFor, type E2eStep } from "./common.ts";
import { installDom, type BrowserDom } from "./dom.ts";
import { App, controls, posts, type Post, type PostData } from "./react-app.ts";

const env = readEnv();
const steps: E2eStep[] = [];
const consoleProblems: string[] = [];
const recoverable: string[] = [];
const startedAt = new Date().toISOString();
const TIMEOUT = 20_000;

for (const level of ["error", "warn"] as const) {
  const original = console[level].bind(console);
  console[level] = (...args: unknown[]) => {
    consoleProblems.push(`${level}: ${args.map((a) => (a instanceof Error ? a.message : String(a))).join(" ").slice(0, 300)}`);
    original(...args);
  };
}

async function step(name: string, body: () => Promise<string | undefined>): Promise<void> {
  const t0 = now();
  try {
    const detail = await body();
    steps.push({ name, ok: true, ms: Math.round((now() - t0) * 100) / 100, ...(detail === undefined ? {} : { detail }) });
    log(`  ✓ ${name}${detail === undefined ? "" : ` (${detail})`}`);
  } catch (error) {
    const detail = error instanceof Error ? error.message : String(error);
    steps.push({ name, ok: false, ms: Math.round((now() - t0) * 100) / 100, detail });
    log(`  ✗ ${name}: ${detail}`);
  }
}

const server = createClient({ url: env.url, apiKey: env.apiKey });
const serverDb = server.db(env.projectId, env.database);
const col = serverDb.collection(posts);
const other = createClient({ url: env.url, apiKey: env.apiKey }).db(env.projectId, env.database).collection(posts);

let dom: BrowserDom | null = null;
let root: Root | null = null;
let ssrHtml = "";
let initialPosts: Post[] = [];
let focusId = "";
let targetId = "";
const history: string[] = [];

const $ = (selector: string): Element | null => dom?.document.querySelector(selector) ?? null;
const text = (selector: string): string => $(selector)?.textContent ?? "";
const listTexts = (selector: string): string[] => Array.from(dom?.document.querySelectorAll(`${selector} > li`) ?? []).map((li) => li.textContent ?? "");
const rowOf = (id: string): Element | null => $(`#posts li[data-id="${id}"]`);

function feedDoc(i: number, published = true): PostData {
  return { title: `feed post ${i}`, category: "feed", published, views: 100 + i * 10, subtitle: `sub ${i}` };
}

function appProps(client: ReturnType<typeof createClient>, withWidgets: boolean) {
  return { client, database: client.db(env.projectId, env.database), initialPosts, focusId, searchText: "nebula", withWidgets };
}

await step("setup: defineCollection(posts).create() (per-SDK collection) + seed feed/search/archive/stream docs", async () => {
  must(await col.create(), "create posts");
  const feed = must(await col.bulkInsert([...Array.from({ length: 25 }, (_, i) => feedDoc(i)), ...Array.from({ length: 5 }, (_, i) => feedDoc(100 + i, false))]), "seed feed");
  focusId = feed.items.find((d) => d.data.title === "feed post 3")?.id ?? "";
  targetId = feed.items.find((d) => d.data.title === "feed post 10")?.id ?? "";
  must(await col.bulkInsert(["nebula survey alpha", "deep nebula imaging", "the crab nebula remnant"].map((title) => ({ title, category: "search", published: false, views: 1 }))), "seed search");
  for (let i = 0; i < 12; i++) {
    must(await col.insert({ title: `archive-${String(i).padStart(2, "0")}`, category: "archive", published: false, views: i }), `seed archive ${i}`);
  }
  must(await col.bulkInsert(Array.from({ length: 120 }, (_, i) => ({ title: `stream ${i}`, category: "stream", published: false, views: i }))), "seed stream");
  check(focusId !== "" && targetId !== "", "seed ids missing");
  return "25 published + 5 drafts, 3 search, 12 archive, 120 stream";
});

await step("ssr: server query().whereEq('published').sort('views','desc').limit(20).run() -> renderToString", async () => {
  const page = must(await col.query().whereEq("published", true).sort("views", "desc").limit(20).run(), "server fetch");
  initialPosts = JSON.parse(JSON.stringify(page.items)) as Post[];
  ssrHtml = renderToString(h(App, appProps(server, false)));
  const items = ssrHtml.match(/<li /g)?.length ?? 0;
  check(items === 20, `SSR rendered ${items} rows`);
  check(ssrHtml.indexOf("feed post 24") < ssrHtml.indexOf("feed post 23"), "SSR order is not views desc");
  check(!ssrHtml.includes("feed post 100"), "SSR leaked an unpublished post");
  return `${items} rows, ${ssrHtml.length} bytes`;
});

await step("hydrate: <StrictMode><TerraScaleProvider> hydrateRoot with zero hydration/console errors", async () => {
  dom = installDom(env.url);
  dom.document.body.innerHTML = `<div id="root">${ssrHtml}</div>`;
  const container = dom.document.getElementById("root");
  check(container !== null, "missing #root");
  const ssrRows = listTexts("#posts");
  const browser = createClient({ url: env.url, token: env.userToken });
  const before = consoleProblems.length;
  const { hydrateRoot } = await import("react-dom/client");
  root = hydrateRoot(container as unknown as Element, h(App, appProps(browser, false)), {
    onRecoverableError: (error) => recoverable.push(error instanceof Error ? error.message : String(error)),
    onCaughtError: (error) => recoverable.push(`caught: ${error instanceof Error ? error.message : String(error)}`),
    onUncaughtError: (error) => recoverable.push(`uncaught: ${error instanceof Error ? error.message : String(error)}`),
  });
  await waitFor(() => controls.renders >= 2 && controls.mutation !== null, TIMEOUT, "hydration render");
  await sleep(100);
  check(recoverable.length === 0, `hydration errors: ${recoverable.join(" | ")}`);
  check(consoleProblems.length === before, `console output during hydration: ${consoleProblems.slice(before).join(" | ")}`);
  check(JSON.stringify(listTexts("#posts")) === JSON.stringify(ssrRows), "hydrated DOM differs from SSR DOM");
  root.render(h(App, appProps(browser, true)));
  await waitFor(() => text("#live-status") === "live", TIMEOUT, "live status");
  return `${ssrRows.length} rows hydrated, session token client, stream live`;
});

await step("realtime: insert from a second independent client auto-updates the React DOM via live SSE", async () => {
  const t0 = now();
  must(await other.insert({ title: "breaking live post", category: "feed", published: true, views: 100_000 }), "second client insert");
  await waitFor(() => listTexts("#posts")[0]?.startsWith("breaking live post|100000") === true, TIMEOUT, "live insert in DOM");
  return `DOM updated ${(now() - t0).toFixed(1)}ms after write; ${listTexts("#posts").length} rows`;
});

await step("optimistic: useMutation update + $unset renders before server ack and converges without flicker", async () => {
  const mutation = controls.mutation;
  check(mutation !== null, "useMutation not mounted");
  const original = rowOf(targetId)?.textContent ?? "";
  check(original === "feed post 10|200|sub 10", `unexpected starting row ${original}`);
  history.length = 0;
  const observer = new (globalThis as unknown as { MutationObserver: typeof MutationObserver }).MutationObserver(() => {
    const row = rowOf(targetId);
    const entry = `${row?.textContent ?? "<missing>"}#${row?.getAttribute("data-pending") ?? ""}`;
    if (history.at(-1) !== entry) {
      history.push(entry);
    }
  });
  observer.observe($("#posts") as unknown as Node, { subtree: true, childList: true, characterData: true, attributes: true });
  let acked = false;
  const write = mutation.update(targetId, { views: 777 }, { unset: ["subtitle"] }).then((result) => {
    acked = true;
    return result;
  });
  await waitFor(() => rowOf(targetId)?.textContent === "feed post 10|777|-" || acked, TIMEOUT, "optimistic DOM");
  const beforeAck = !acked && rowOf(targetId)?.textContent === "feed post 10|777|-";
  const pendingBeforeAck = rowOf(targetId)?.getAttribute("data-pending") === "true";
  const result = await write;
  check(result.ok, `update failed: ${result.ok ? "" : result.error.code}`);
  await waitFor(() => rowOf(targetId)?.getAttribute("data-pending") === "false" && text("#mutation-state") === "idle:none", TIMEOUT, "pending to clear");
  observer.disconnect();
  check(beforeAck, "DOM did not show the optimistic value before the server ack");
  check(pendingBeforeAck, "optimistic row was not flagged pending");
  check(rowOf(targetId)?.textContent === "feed post 10|777|-", `converged row ${rowOf(targetId)?.textContent ?? ""}`);
  const firstOptimistic = history.findIndex((entry) => entry.startsWith("feed post 10|777|-"));
  check(firstOptimistic >= 0 && history.slice(firstOptimistic).every((entry) => entry.startsWith("feed post 10|777|-")), `flicker: ${history.join(" -> ")}`);
  const stored = must(await col.get(targetId), "server get");
  check(stored.data.views === 777 && (stored.data.subtitle ?? null) === null, "server state differs");
  return history.join(" -> ");
});

await step("rollback: server constraint violation (views min 0) rolls the optimistic DOM back cleanly", async () => {
  const mutation = controls.mutation;
  check(mutation !== null, "useMutation not mounted");
  history.length = 0;
  let acked = false;
  let sawOptimistic = false;
  const write = mutation.update(targetId, { views: -5 }).then((result) => {
    acked = true;
    return result;
  });
  await waitFor(() => {
    sawOptimistic ||= rowOf(targetId)?.textContent === "feed post 10|-5|-";
    return sawOptimistic || acked;
  }, TIMEOUT, "optimistic -5");
  const result: SdkResult<unknown> = await write;
  check(!result.ok, "server accepted views -5");
  await waitFor(() => rowOf(targetId)?.textContent === "feed post 10|777|-" && rowOf(targetId)?.getAttribute("data-pending") === "false", TIMEOUT, "rollback");
  await waitFor(() => text("#mutation-state") === `idle:${result.ok ? "none" : result.error.code}`, TIMEOUT, "mutation error state");
  check(sawOptimistic, "optimistic -5 never reached the DOM");
  const stored = must(await col.get(targetId), "server get");
  check(stored.data.views === 777, "server state changed");
  return `rejected ${result.ok ? "" : result.error.code}, DOM restored, state "${text("#mutation-state")}"`;
});

await step("useLiveDoc: document view follows a write from the second client", async () => {
  await waitFor(() => text("#doc") === "feed post 3|130|sub 3", TIMEOUT, "doc initial");
  must(await other.update(focusId, { views: 4242 }), "second client update");
  await waitFor(() => text("#doc") === "feed post 3|4242|sub 3", TIMEOUT, "doc update");
  return text("#doc");
});

await step("useLiveAggregate: server count/sum update live when a document is inserted", async () => {
  await waitFor(() => text("#agg") !== "loading", TIMEOUT, "aggregate initial");
  const [n0, v0] = text("#agg").split("|").map(Number);
  check(n0 === 26, `initial count ${n0}`);
  must(await other.insert({ title: "aggregate probe", category: "feed", published: true, views: 5 }), "insert probe");
  await waitFor(() => text("#agg") === `${(n0 ?? 0) + 1}|${(v0 ?? 0) + 5}`, TIMEOUT, "aggregate update");
  return `${n0}|${v0} -> ${text("#agg")}`;
});

await step("useLiveSearch: FTS5 BM25 results update live", async () => {
  await waitFor(() => listTexts("#search").length === 3, TIMEOUT, "search initial");
  must(await other.insert({ title: "nebula breakthrough announced", category: "search", published: false, views: 2 }), "insert search doc");
  await waitFor(() => listTexts("#search").includes("nebula breakthrough announced"), TIMEOUT, "search update");
  return listTexts("#search").join(", ");
});

await step("useQuery: fetchNextPage + automatic invalidation after useMutation insert", async () => {
  await waitFor(() => listTexts("#archive").length === 5, TIMEOUT, "archive page 1");
  check(listTexts("#archive")[0] === "archive-11", `archive order ${listTexts("#archive").join(",")}`);
  check($("#archive")?.getAttribute("data-next") === "true", "archive has no next page");
  await controls.archive?.fetchNextPage();
  await waitFor(() => listTexts("#archive").length === 10, TIMEOUT, "archive page 2");
  check(listTexts("#archive")[9] === "archive-02", `page 2 tail ${listTexts("#archive")[9] ?? ""}`);
  const inserted = await controls.mutation?.insert({ title: "archive-new", category: "archive", published: false, views: 0 });
  check(inserted?.ok === true, "archive insert failed");
  await waitFor(() => listTexts("#archive")[0] === "archive-new" && $("#archive")?.getAttribute("data-fetching") === "false", TIMEOUT, "invalidated refetch");
  return listTexts("#archive").join(",");
});

await step("streamPages()/streamItems() over 120 docs (limit 25) + matchResult/unwrapOr", async () => {
  const ids = new Set<string>();
  let pages = 0;
  for await (const page of col.query().whereEq("category", "stream").limit(25).includeTotal(false).streamPages()) {
    matchResult(
      page,
      (data) => {
        pages++;
        for (const item of data.items) {
          ids.add(item.id);
        }
      },
      (error) => {
        throw new Error(`page ${pages}: ${error.code}`);
      },
    );
  }
  check(pages === 5 && ids.size === 120, `streamPages saw ${ids.size} docs in ${pages} pages`);
  let items = 0;
  for await (const item of col.query().whereEq("category", "stream").limit(25).streamItems()) {
    const doc = unwrapOr(item, null);
    check(doc !== null && ids.has(doc.id), "streamItems yielded an unknown doc");
    items++;
  }
  check(items === 120, `streamItems yielded ${items}`);
  const missing = await col.get("missing-document-id");
  const fallback = unwrapOr(missing, null);
  const code = matchResult(missing, () => "ok", (error) => error.code);
  check(fallback === null && code === "document_not_found", `matchResult/unwrapOr gave ${code}`);
  return `${pages} pages, ${items} items, missing -> ${code}`;
});

await step("react: zero console errors, hydration warnings or React recoverable errors for the whole session", async () => {
  root?.unmount();
  await sleep(50);
  check(recoverable.length === 0, recoverable.join(" | "));
  check(consoleProblems.length === 0, consoleProblems.join(" | "));
  return `renders ${controls.renders}`;
});

await (dom as BrowserDom | null)?.close();
emit({ sdk: env.sdk, suite: "e2e", runtime: runtimeInfo(), startedAt, finishedAt: new Date().toISOString(), benchmarks: [], e2e: { passed: steps.filter((s) => s.ok).length, failed: steps.filter((s) => !s.ok).length, steps } });
process.exit(steps.every((s) => s.ok) ? 0 : 1);
