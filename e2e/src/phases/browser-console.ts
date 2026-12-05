import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { equal, ok, str } from "../assert.ts";
import { dismissReveal, exists, js, lastDialog, livePill, navigate, openTab, submitIn, textOf, until, type Journey } from "../browser-kit.ts";
import type { Context } from "../context.ts";
import { expectJson } from "../http.ts";
import { verifySignature, WebhookReceiver } from "../receiver.ts";
import type { Step } from "../runner.ts";

const storage = "#database-storage";

export async function consoleJourney(j: Journey, step: Step, ctx: Context): Promise<void> {
  const b = j.browser;

  await step("databases tab: hot badge, Evict to S3 shows cold + Hydrate, Hydrate returns to hot", async () => {
    await openTab(j, "databases", exists("#databases-tab"));
    await b.click(`#databases-table tr[data-database="starter"] a`);
    await b.waitFor(`new URL(location.href).searchParams.get("db") === "starter" && document.readyState === "complete"`, 15_000, "select starter");
    await until(j, `${textOf(storage)}.includes("Hot · local disk")`, "starter is hot");
    await b.click(`${storage} form[action*="/evict"] button`);
    ok(lastDialog(j, "evict").includes("Evict starter to S3"), `evict confirm text was ${lastDialog(j, "evict")}`);
    await until(j, `${textOf(storage)}.includes("Cold · S3") && ${exists(`${storage} form[action*="/hydrate"] button`)}`, "starter turns cold with a Hydrate button", 30_000);
    await b.click(`${storage} form[action*="/hydrate"] button`);
    await until(j, `${textOf(storage)}.includes("Hot · local disk") && !(${exists(`${storage} form[action*="/hydrate"]`)})`, "starter hydrates back to hot", 30_000);
  });

  await step("files tab: create bucket, delete copy warns about ALL objects, upload via a real file input, filter by prefix", async () => {
    const dir = fs.mkdtempSync(path.join(os.tmpdir(), "terrascale-e2e-upload-"));
    try {
      const report = path.join(dir, "summary.txt");
      fs.writeFileSync(report, "chromium uploaded this report\n");
      const other = path.join(dir, "notes.txt");
      fs.writeFileSync(other, "unrelated notes\n");
      await openTab(j, "files", exists("#files-tab"));
      await submitIn(j, "#files-create-bucket form", { name: "chromium_files" });
      await until(j, exists(`#buckets-table tr[data-bucket="chromium_files"]`), "bucket appears");
      const guard = await b.evalJs<string>(`document.querySelector('#buckets-table tr[data-bucket="chromium_files"] form').getAttribute("data-on:submit__prevent")`);
      ok(!guard.includes("must be empty"), `bucket delete copy must not claim the bucket must be empty: ${guard}`);
      ok(guard.includes("ALL objects"), `bucket delete copy must warn about deleting all objects: ${guard}`);
      await b.click(`#buckets-table tr[data-bucket="chromium_files"] a`);
      await b.waitFor(`new URL(location.href).searchParams.get("bucket") === "chromium_files" && document.readyState === "complete"`, 15_000, "select bucket");
      await until(j, exists("#files-upload input[type=file]"), "upload form renders");
      await until(j, `${livePill} === "Live"`, "files live pill reaches Live");
      for (const [file, key] of [[report, "reports/summary.txt"], [other, "misc/notes.txt"]] as const) {
        await b.setFiles("#files-upload input[type=file]", [file]);
        await b.fill("#files-upload input[name=key]", key);
        await b.click("#files-upload [type=submit]");
        await until(j, exists(`#objects-table tr[data-object-key=${js(key)}]`), `object ${key} appears`);
      }
      const size = await b.evalJs<string>(textOf(`#objects-table tr[data-object-key="reports/summary.txt"]`));
      ok(size.includes("text/plain"), `uploaded object must keep its text/plain type: ${size}`);
      await submitIn(j, "#files-prefix", { prefix: "reports/" });
      await b.waitFor(`new URL(location.href).searchParams.get("prefix") === "reports/" && document.readyState === "complete"`, 15_000, "prefix filter navigates");
      await until(j, exists(`#objects-table tr[data-object-key="reports/summary.txt"]`), "filtered object shown");
      ok(!(await b.evalJs<boolean>(exists(`#objects-table tr[data-object-key="misc/notes.txt"]`))), "prefix filter must hide misc/notes.txt");
      await b.click(`#buckets-table tr[data-bucket="chromium_files"] form button`);
      const question = lastDialog(j, "bucket delete");
      ok(question.includes("ALL objects") && !question.includes("must be empty"), `bucket delete dialog said ${question}`);
      await until(j, `!(${exists(`#buckets-table tr[data-bucket="chromium_files"]`)})`, "non-empty bucket deleted with all objects");
    } finally {
      fs.rmSync(dir, { recursive: true, force: true });
    }
  });

  await step("keys tab: create a read-scoped API key, secret banner reveals it, rotate swaps the secret", async () => {
    await openTab(j, "keys", exists("#keys-api-form"));
    await b.fill("#keys-api-name", "chromium-reader");
    await b.click(`#keys-api-form input[name=scopes][value="write"]`);
    equal(await b.evalJs<string[]>(`[...document.querySelectorAll("#keys-api-form input[name=scopes]:checked")].map((i) => i.value)`), ["read"], "checked scopes");
    await b.click("#keys-api-form [type=submit]");
    const secret = await dismissReveal(j);
    ok(secret.startsWith("ts_"), `API key secret must start with ts_, got ${secret.slice(0, 6)}`);
    const row = `#keys-api-table tr[data-key-id]`;
    await until(j, `[...document.querySelectorAll(${js(row)})].some((r) => r.textContent.includes("chromium-reader") && r.textContent.includes("read") && !r.textContent.includes("write"))`, "read-scoped key listed");
    const read = `/projects/${j.projectId}/databases/starter/collections/events`;
    const base = `${read}/documents`;
    const denied = expectJson(await ctx.http.post(base, { type: "denied" }, { token: secret }), 403, "insert with the read key");
    equal(denied["code"], "insufficient_scope", "read key insert code");
    await b.click(`${row} form[action*="/rotate"] button`);
    ok(lastDialog(j, "rotate").includes("chromium-reader"), "rotate confirm names the key");
    const rotated = await dismissReveal(j);
    ok(rotated !== secret && rotated.startsWith("ts_"), "rotation must reveal a new secret");
    equal((await ctx.http.get(read, { token: secret })).status, 401, "old key secret after rotation");
    expectJson(await ctx.http.get(read, { token: rotated }), 200, "read with the rotated read key");
  });

  await step("webhooks tab: create, edit and send a signed test ping to a live receiver", async () => {
    const receiver = await WebhookReceiver.start();
    try {
      await openTab(j, "webhooks", exists("#webhooks-create-form"));
      await submitIn(j, "#webhooks-create-form", { url: receiver.url, description: "chromium hook" });
      const signing = await dismissReveal(j);
      ok(signing.startsWith("whsec_"), `webhook secret must start with whsec_, got ${signing.slice(0, 6)}`);
      const row = `#webhooks-table tr[data-webhook-id]`;
      await until(j, `${textOf(row)}.includes("chromium hook")`, "webhook listed");
      await b.click(`${row} details.inline-edit summary`);
      await submitIn(j, `${row} details.inline-edit form`, { description: "chromium hook edited" });
      await until(j, `${textOf(row)}.includes("chromium hook edited")`, "webhook description updated");
      await b.click(`${row} form[action*="/test"] button`);
      const hook = await receiver.waitFor((h) => typeof h.headers["x-terrascale-signature"] === "string", 15_000, "webhook test ping");
      ok(verifySignature(signing, hook.headers["x-terrascale-signature"], hook.body), "test ping must verify with the revealed whsec_ secret");
    } finally {
      await receiver.close();
    }
  });

  await step("billing and health tabs render plans and discovery capabilities", async () => {
    await openTab(j, "billing", exists("#billing-plans"));
    const plans = await b.evalJs<string>(textOf("#billing-plans"));
    ok(plans.includes("$29/mo") && plans.includes("$99/mo"), `billing plans: ${plans.slice(0, 200)}`);
    await openTab(j, "health", exists("#health-capabilities-table tr[data-capability]"));
    const count = await b.evalJs<number>(`document.querySelectorAll("#health-capabilities-table tr[data-capability]").length`);
    ok(count > 0, "health tab must list capabilities");
    const probe = await b.evalJs<{ href: string; cache: string }>(
      `(async () => { const href = document.querySelector("link[rel=stylesheet]").href; const r = await fetch(href, { credentials: "include" }); return { href, cache: r.headers.get("cache-control") ?? "" }; })()`,
    );
    const anonymous = (await fetch(probe.href)).headers.get("cache-control") ?? "";
    ok(!probe.cache.includes("no-store"), `fingerprinted CSS requested with the session cookie must not be no-store, got ${probe.cache}`);
    equal(probe.cache, anonymous, "fingerprinted CSS Cache-Control with and without the session cookie");
  });

  await step("account settings: rename updates the sidebar, sessions table renders, password changes", async () => {
    await openTab(j, "account", exists("#account-profile"));
    const renamed = "Chromium Renamed";
    await submitIn(j, "#account-profile form", { name: renamed });
    await until(j, `${textOf("#account-user")}.includes(${js(renamed)})`, "account card shows the new name");
    await until(j, `${textOf(".user-chip strong")} === ${js(renamed)}`, "sidebar shows the new name");
    await until(j, `[...document.querySelectorAll("#account-sessions-table tr[data-session-id]")].some((r) => r.textContent.includes("This browser"))`, "sessions table marks this browser");
    const next = "chromium-new-password-42";
    await submitIn(j, "#account-password-form", { current: j.password, password: next, confirm: next });
    await until(j, `(() => { const f = document.querySelector("#account-password-form"); return [...f.querySelectorAll("input")].every((i) => i.value === "") && document.querySelector("#ts-toast .toast") !== null; })()`, "password form resets with a confirmation toast");
    j.password = next;
  });

  await step("sign out from the sidebar lands on /login, then sign in with the new password lands on /app", async () => {
    await b.click(`#ts-sidebar form[action="/logout"] button`);
    await b.waitFor(`location.pathname === "/login" && document.readyState === "complete"`, 15_000, "sign out lands on /login");
    await navigate(j, "/app", `document.body.innerText.includes("Sign in to the TerraScale console")`);
    ok(!(await b.evalJs<boolean>(exists(".user-chip"))), "signed-out /app must not render the console shell");
    await navigate(j, "/login", exists("form input[name=password]"));
    await submitIn(j, "form[method=post]", { email: j.email, password: j.password });
    await b.waitFor(`location.pathname === "/app" && document.readyState === "complete"`, 15_000, "login lands on /app");
    await until(j, `${textOf(".user-chip strong")} === "Chromium Renamed"`, "signed-in console shows the renamed user");
    await until(j, `${livePill} === "Live"`, "console live pill after login");
    str(await b.evalJs<string>(`document.querySelector("#ts-project option")?.textContent`), "project switcher after login");
  });
}
