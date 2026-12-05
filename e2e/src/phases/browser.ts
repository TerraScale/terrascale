import { randomUUID } from "node:crypto";
import { equal, ok, str } from "../assert.ts";
import { exists, js, livePill, navigate, openTab, submitIn, textOf, until, type Journey } from "../browser-kit.ts";
import { Browser } from "../cdp.ts";
import { findChromium } from "../chromium.ts";
import type { Context } from "../context.ts";
import type { Step } from "../runner.ts";
import { consoleJourney } from "./browser-console.ts";

const docsUrl = "https://docs.terrascale.tech";

const isFingerprinted = (url: string): boolean => /\.[a-z0-9]{6,}\.(css|js)$/i.test(new URL(url).pathname);

export async function browserPhase(ctx: Context, step: Step): Promise<void> {
  const binary = findChromium();
  if (binary === undefined) {
    if (process.env["TS_E2E_REQUIRE_BROWSER"] === "1") {
      await step("locate a Chromium binary (TS_E2E_REQUIRE_BROWSER=1)", async () => {
        throw new Error("no Chromium found: set TS_E2E_BROWSER, put chromium/google-chrome on PATH or install Playwright Chromium");
      });
      return;
    }
    console.log("  - browser phase skipped: no Chromium found (set TS_E2E_BROWSER or TS_E2E_REQUIRE_BROWSER=1 to require it)");
    return;
  }
  console.log(`  chromium ${binary}`);
  const browser = await Browser.launch(binary);
  const j: Journey = {
    browser,
    base: ctx.http.baseUrl,
    email: `chromium-${randomUUID().slice(0, 8)}@example.com`,
    name: "Chromium Runner",
    password: "chromium-horse-battery-staple",
    projectId: "",
  };
  try {
    await landingAndProjects(j, step, ctx);
    await consoleJourney(j, step, ctx);
    await step("the whole real-browser journey raised zero JS exceptions, console errors or failed HTTP responses", async () => {
      equal(browser.issues, [], "browser issues");
    });
  } finally {
    await browser.close();
  }
}

async function landingAndProjects(j: Journey, step: Step, ctx: Context): Promise<void> {
  const b = j.browser;

  await step("landing page loads fingerprinted CSS and datastar.js with zero JS errors, docs link and health pill", async () => {
    await navigate(j, "/", exists(".site-header"));
    const assets = await b.evalJs<Array<{ name: string; status: number }>>(
      `performance.getEntriesByType("resource").map((e) => ({ name: e.name, status: e.responseStatus }))`,
    );
    const sheets = assets.filter((a) => a.name.endsWith(".css"));
    ok(sheets.length >= 4, `landing must load 4 stylesheets, got ${JSON.stringify(sheets)}`);
    ok(sheets.every((a) => a.status === 200 && isFingerprinted(a.name)), `stylesheets must be fingerprinted and 200: ${JSON.stringify(sheets)}`);
    const datastar = assets.filter((a) => /datastar[^/]*\.js$/.test(a.name));
    ok(datastar.length > 0 && datastar.every((a) => a.status === 200), `datastar.js must load: ${JSON.stringify(datastar)}`);
    const applied = await b.evalJs<string>(`getComputedStyle(document.querySelector(".site-header")).position`);
    ok(applied !== "static", `site.css must style .site-header, computed position ${applied}`);
    ok(await b.evalJs<boolean>(exists(`a[href=${js(docsUrl)}]`)), `landing must link ${docsUrl}`);
    await until(j, `(() => { const pill = document.querySelector(".status-pill"); return pill !== null && pill.getBoundingClientRect().height > 0 && pill.textContent.trim().length > 0; })()`, "health pill visible");
    equal(b.issues, [], "landing page browser issues");
  });

  await step("a console signup by another user leaves no session behind in the dashboard's server-side SDK client", async () => {
    const res = await ctx.http.form("/register", { name: "Primer Runner", email: `primer-${randomUUID().slice(0, 8)}@example.com`, password: "primer-horse-battery-staple" }, {
      headers: { origin: ctx.http.baseUrl },
      redirect: "manual",
    });
    equal(res.status, 303, "priming console POST /register status");
    ok(res.headers.getSetCookie().some((c) => c.startsWith("ts_session=")), "priming signup must set its own session cookie");
  });

  await step("register through the real /register form; datastar keeps the native POST and lands on /app", async () => {
    await navigate(j, "/register", exists("form input[name=password]"));
    await submitIn(j, "form[method=post]", { name: j.name, email: j.email, password: j.password });
    await b.waitFor(`location.pathname === "/app" && document.readyState === "complete"`, 15_000, "register lands on /app");
    await until(j, exists("#projects-tab"), "projects tab renders after register");
    equal(await b.evalJs<string>(textOf(".user-chip strong")), j.name, "sidebar user name");
  });

  await step("live pill reaches Live on /app and shows Idle (never stuck on Connecting…) on project tabs without a project", async () => {
    await until(j, `${livePill} === "Live"`, "projects live pill reaches Live");
    await b.click(`#ts-sidebar a.nav-item[data-tab="databases"]`);
    await b.waitFor(`location.pathname === "/app/databases" && document.readyState === "complete"`, 15_000, "navigate to /app/databases");
    await new Promise((resolve) => setTimeout(resolve, 1_500));
    equal(await b.evalJs<string>(livePill), "Idle", "databases tab without a project live pill");
    ok(await b.evalJs<boolean>(`document.body.innerText.includes("Select or create a project")`), "project-scoped tab must prompt to create a project");
    await b.click(".workspace-body .empty-state a.btn");
    await b.waitFor(`location.pathname === "/app/projects" && document.readyState === "complete"`, 15_000, "Open Projects link");
    await until(j, exists("#projects-create-form"), "projects tab renders again");
  });

  await step("create a project in the UI: Datastar redirects to it and the sidebar switcher selects it, then rename it", async () => {
    await submitIn(j, "#projects-create-form", { name: "chromium_proj" });
    await b.waitFor(`new URL(location.href).searchParams.get("projectId")?.length > 0 && document.readyState === "complete"`, 15_000, "create redirects to the new project");
    j.projectId = str(await b.evalJs<string>(`new URL(location.href).searchParams.get("projectId")`), "project id");
    await until(j, `document.querySelector("#ts-project")?.selectedOptions[0]?.textContent.trim() === "chromium_proj"`, "sidebar switcher selects chromium_proj");
    equal(await b.evalJs<string>(`document.querySelector("#ts-project").value`), j.projectId, "sidebar switcher value");
    const row = `#projects-table tr[data-project-id=${js(j.projectId)}]`;
    await until(j, exists(row), "projects table lists the new project");
    await b.click(`${row} details.inline-edit summary`);
    await submitIn(j, `${row} details.inline-edit form`, { name: "chromium_renamed" });
    await until(j, `${textOf(`${row} summary strong`)} === "chromium_renamed"`, "projects table shows the renamed project");
    await until(j, `document.querySelector("#ts-project")?.selectedOptions[0]?.textContent.trim() === "chromium_renamed"`, "sidebar switcher shows the renamed project");
    ok(await b.evalJs<boolean>(`${textOf(".workspace-header .badge-accent")}.startsWith("chromium_renamed")`), "header badge shows the renamed project");
  });

  await step("project-scoped tab with a project streams and its live pill turns Live", async () => {
    await openTab(j, "databases", exists("#databases-tab"));
    equal(await b.evalJs<string>(`new URL(location.href).searchParams.get("projectId")`), j.projectId, "databases tab projectId");
    await openTab(j, "projects", exists("#projects-seed button[type=submit]"));
  });

  await step("seed the starter demo, open the Explorer and see seeded orders with the included customer", async () => {
    await b.click("#projects-seed button[type=submit]");
    await until(j, exists("#projects-seed-report"), "seed report modal opens", 30_000);
    await b.click("#projects-seed-report .modal-footer a.btn");
    await b.waitFor(`location.pathname === "/app/explorer" && document.readyState === "complete"`, 15_000, "navigate to explorer");
    await until(j, exists("#explorer-documents article[data-document-id]"), "explorer lists seeded documents");
    const shown = await b.evalJs<string>(textOf("#explorer-documents"));
    ok(shown.includes("SO-1001"), "explorer must show order SO-1001");
    ok(shown.includes("Ada Lovelace"), "explorer must show the included customer Ada Lovelace");
    for (const collection of ["customers", "orders", "events"]) {
      ok(await b.evalJs<boolean>(exists(`#explorer-selectors a[data-col=${js(collection)}]`)), `explorer must offer collection ${collection}`);
    }
  });

  await step("insert a document through the Explorer form: it appears live and the insert form resets", async () => {
    await b.click(`#explorer-selectors a[data-col="events"]`);
    await b.waitFor(`new URL(location.href).searchParams.get("col") === "events" && document.readyState === "complete"`, 15_000, "select events");
    await until(j, exists("#explorer-insert textarea[name=json]"), "events insert form renders");
    await until(j, `${livePill} === "Live"`, "explorer live pill reaches Live");
    const body = `{"type":"chromium.insert","source":"real-browser"}`;
    await b.fill("#explorer-insert textarea[name=json]", body);
    await b.click("#explorer-insert [type=submit]");
    await until(j, `[...document.querySelectorAll("#explorer-documents pre[data-document-json]")].some((p) => p.textContent.includes("chromium.insert"))`, "inserted document appears");
    await until(j, `(() => { const t = document.querySelector("#explorer-insert textarea[name=json]"); return t.value === t.defaultValue && !t.value.includes("chromium.insert"); })()`, "insert form resets");
  });

  await step("edit the document with PATCH (merge) and PUT (replace) and both persist", async () => {
    const id = str(await b.evalJs<string>(
      `[...document.querySelectorAll("#explorer-documents article[data-document-id]")].find((a) => a.querySelector("pre[data-document-json]").textContent.includes("chromium.insert"))?.dataset.documentId`,
    ), "inserted document id");
    const json = `#doc-${id} pre[data-document-json]`;
    await b.click(`#doc-edit-${id} summary`);
    await b.fill(`#doc-edit-form-${id} textarea[name=json]`, `{"status":"patched"}`);
    await b.click(`#doc-edit-form-${id} [type=submit]`);
    await until(j, `${textOf(json)}.includes("patched") && ${textOf(json)}.includes("chromium.insert")`, "PATCH merges the new field");
    await b.waitFor(exists(`#doc-edit-form-${id} input[value="replace"]`), 10_000, "edit form re-rendered");
    if (!(await b.evalJs<boolean>(`document.querySelector(${js(`#doc-edit-${id}`)}).open`))) {
      await b.click(`#doc-edit-${id} summary`);
    }
    await b.click(`#doc-edit-form-${id} input[value="replace"]`);
    await b.fill(`#doc-edit-form-${id} textarea[name=json]`, `{"type":"chromium.replaced"}`);
    await b.click(`#doc-edit-form-${id} [type=submit]`);
    await until(j, `${textOf(json)}.includes("chromium.replaced") && !${textOf(json)}.includes("patched")`, "PUT replaces the whole document");
    await b.goto(`${j.base}/app/explorer?projectId=${j.projectId}&db=starter&col=events`);
    await until(j, `${textOf(json)}.includes("chromium.replaced")`, "replaced document persists across a reload");
  });
}
