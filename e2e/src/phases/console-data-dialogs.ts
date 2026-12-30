import { arr, equal, obj, ok, str } from "../assert.ts";
import type { Context } from "../context.ts";
import { assertDialogContract, dialogMarkup } from "../dialog-contract.ts";
import { expectJson, expectStatus, type HttpResponse } from "../http.ts";
import type { Step } from "../runner.ts";
import { editorForm } from "../schema-editor.ts";
import { createTenant, type Tenant } from "../tenant.ts";

const decode = (value: string): string =>
  value
    .replace(/&#x([0-9a-f]+);/gi, (_, hex: string) => String.fromCodePoint(Number.parseInt(hex, 16)))
    .replace(/&#([0-9]+);/g, (_, dec: string) => String.fromCodePoint(Number.parseInt(dec, 10)))
    .replaceAll("&quot;", "\"").replaceAll("&lt;", "<").replaceAll("&gt;", ">").replaceAll("&amp;", "&");

const dialog = (html: string, id: string, expect: { readonly kind: "form" | "confirm"; readonly size: "compact" | "panel"; readonly busyLabel: string; readonly confirmText?: string }): void => {
  const { busyLabel, ...rest } = expect;
  assertDialogContract(html, id, rest);
  const submit = /<button\b[^>]*\bdata-dialog-submit\b[^>]*>/.exec(dialogMarkup(html, id))?.[0] ?? "";
  equal(decode(/data-busy-label="([^"]*)"/.exec(submit)?.[1] ?? ""), busyLabel, `dialog #${id} busy label`);
};

const formAction = (markup: string): string => {
  const match = /<form\b[^>]*\baction="([^"]+)"/.exec(markup);
  ok(match?.[1] !== undefined, "dialog form has an action");
  return decode(match?.[1] ?? "");
};

const guardOf = (html: string, action: string): string => {
  const forms = [...html.matchAll(/<form\b([^>]*)>/g)].map((m) => decode(m[1] ?? ""));
  const form = forms.find((attrs) => attrs.includes(`action="${action}`) || attrs.includes(`action="${action}?`));
  ok(form !== undefined, `form posting to ${action} is rendered`);
  return form ?? "";
};

export async function consoleDataDialogsPhase(ctx: Context, step: Step): Promise<void> {
  const { http } = ctx;
  let tenant: Tenant | undefined;
  const db = "dialogdb";
  const session = (): Tenant => tenant ?? (() => { throw new Error("tenant from the first step is missing"); })();
  const cookie = (): Record<string, string> => ({ cookie: `ts_session=${session().userToken}` });
  const page = async (path: string): Promise<string> => {
    const res = await http.get(path, { headers: cookie() });
    expectStatus(res, 200, `GET ${path}`);
    return res.text;
  };
  const post = (action: string, fields: Readonly<Record<string, string>>): Promise<HttpResponse> =>
    http.form(action, fields, { headers: { ...cookie(), origin: http.baseUrl, "datastar-request": "true" } });

  await step("console database dialogs: compact create, refused bad names, backups by name, typed delete", async () => {
    tenant = await createTenant(http, "dialogs", db);
    const { projectId, key } = session();
    const listing = await page(`/app/databases?projectId=${projectId}`);
    dialog(listing, "databases-create-slideover", { kind: "form", size: "compact", busyLabel: "Creating database…" });
    const create = formAction(dialogMarkup(listing, "databases-create-slideover"));

    const refused = await post(create, { name: "Bad Name" });
    expectStatus(refused, 200, "console create database with a bad name");
    ok(!refused.text.includes("window.location"), "a bad database name does not navigate away");
    const names = (): Promise<string[]> => http.get("/databases", { token: key }).then((res) =>
      arr(expectJson(res, 200, "GET /databases")["items"], "databases").map((item, i) => str(obj(item, `databases[${i}]`)["name"], `databases[${i}].name`)));
    ok(!(await names()).includes("Bad Name"), "a bad database name is not created");

    const created = await post(create, { name: "scratchdb" });
    expectStatus(created, 200, "console create database");
    ok((await names()).includes("scratchdb"), "console create database creates it");

    const opened = await page(`/app/databases?projectId=${projectId}&db=${db}`);
    dialog(opened, `ts-delete-db-${db}`, { kind: "confirm", size: "compact", confirmText: db, busyLabel: "Deleting database…" });
    const setting = opened.slice(opened.indexOf('id="database-consistency"'));
    equal(/<option value="(\w+)" selected/.exec(setting)?.[1], "eventual", "the settings show what happens when two writes conflict");
    for (const mode of ["regional", "strong", "eventual"]) {
      expectStatus(await post(formAction(setting), { db, consistency: mode }), 200, `console changes the setting to ${mode}`);
      equal(expectJson(await http.get(`/databases/${db}`, { token: key }), 200, "GET database")["consistency"], mode, "the database has the chosen setting");
    }
    ok(!/\b0 (backups|collections)/.test(dialogMarkup(opened, `ts-delete-db-${db}`)), "delete text never counts zero items");

    const backups = await page(`/app/databases?projectId=${projectId}&db=${db}`);
    dialog(backups, "databases-create-backup-slideover", { kind: "form", size: "compact", busyLabel: "Creating backup…" });
    const backupCreate = formAction(dialogMarkup(backups, "databases-create-backup-slideover"));
    const made = await post(backupCreate, { db, label: "before-migration" });
    expectStatus(made, 200, "console create backup");
    ok(made.text.includes("Backup created") && made.text.includes("before-migration"), "backup toast names the backup, not its id");
    const listed = arr(expectJson(await http.get(`/databases/${db}/backups`, { token: key }), 200, "GET backups")["items"], "backups.items").map((item, i) => obj(item, `backups[${i}]`));
    const backup = listed.find((item) => item["label"] === "before-migration");
    ok(backup !== undefined, "console backup exists");
    const backupId = str(backup?.["id"], "backup id");
    const toast = /class="ts-toast-message">([^<]*)</.exec(made.text)?.[1] ?? "";
    ok(toast.includes("before-migration") && !toast.includes(backupId), "backup toast hides the raw id");

    const withBackup = await page(`/app/databases?projectId=${projectId}&db=${db}`);
    const restoreId = `ts-restore-backup-${db}-${backupId}`;
    dialog(withBackup, restoreId, { kind: "confirm", size: "compact", confirmText: db, busyLabel: "Restoring backup…" });
    ok(dialogMarkup(withBackup, restoreId).includes("before-migration"), "restore dialog names the snapshot");
    const deleteGuard = guardOf(withBackup, formAction(dialogMarkup(withBackup, restoreId)).replace("backups/restore", "backups/delete"));
    ok(deleteGuard.includes("Delete this backup?") && deleteGuard.includes("before-migration") && !deleteGuard.includes(backupId), "delete backup confirm names the backup instead of its id");

    const restoreAction = formAction(dialogMarkup(withBackup, restoreId));
    const misRestored = await post(restoreAction, { db, backupId, confirmName: `${db}x` });
    expectStatus(misRestored, 200, "console restore backup with a wrong typed name");
    ok(decode(misRestored.text).includes(`does not match '${db}'. Nothing was restored.`), "a wrong typed name stops the restore");
    const unRestored = await post(restoreAction, { db, backupId });
    ok(decode(unRestored.text).includes("Type the database name to confirm the restore."), "a restore without the typed name is refused");
    const restored = await post(restoreAction, { db, backupId, confirmName: db });
    expectStatus(restored, 200, "console restore backup");
    ok(restored.text.includes("Backup restored") && restored.text.includes("dialog[open]"), "restore succeeds and closes its dialog");

    const deleteAction = formAction(dialogMarkup(opened, `ts-delete-db-${db}`));
    const misDeleted = await post(deleteAction, { db: "scratchdb", confirmName: db });
    ok(decode(misDeleted.text).includes("does not match 'scratchdb'. Nothing was deleted.") && (await names()).includes("scratchdb"), "a typed name for another database deletes nothing");
    const deleted = await post(deleteAction, { db: "scratchdb", confirmName: "scratchdb" });
    expectStatus(deleted, 200, "console delete database");
    ok(deleted.text.includes("Database deleted"), "console delete database reports success");
    ok(!(await names()).includes("scratchdb"), "console delete database removes it");
  });

  await step("console files dialogs: compact create bucket, typed name to delete a bucket that holds files", async () => {
    const { projectId, key } = session();
    const empty = await page(`/app/files?projectId=${projectId}`);
    dialog(empty, "files-create-bucket-slideover", { kind: "form", size: "compact", busyLabel: "Creating bucket…" });
    const create = formAction(dialogMarkup(empty, "files-create-bucket-slideover"));
    const refused = await post(create, { name: "Bad Name" });
    expectStatus(refused, 200, "console create bucket with a bad name");
    ok(refused.text.includes("lowercase"), "a bad bucket name explains the rule");
    for (const name of ["photos", "spare"]) {
      expectStatus(await post(create, { name }), 200, `console create bucket ${name}`);
    }
    const buckets = (): Promise<string[]> => http.get(`/projects/${projectId}/buckets`, { token: key }).then((res) =>
      arr(expectJson(res, 200, "GET buckets")["items"], "buckets").map((item, i) => str(obj(item, `buckets[${i}]`)["name"], `buckets[${i}].name`)));
    equal((await buckets()).sort(), ["photos", "spare"], "console created both buckets");
    expectStatus(await http.send("PUT", `/projects/${projectId}/buckets/photos/objects/cat.txt`, { token: key, body: "meow" }), 200, "PUT file");

    const full = await page(`/app/files?projectId=${projectId}&bucket=photos`);
    const fullGuard = guardOf(full, "/app/_/files/buckets/delete");
    ok(/\$_confirmTyped = "photos"/.test(fullGuard), "deleting a bucket that holds files asks for its name");
    ok(fullGuard.includes("Delete this bucket and its files?"), "the title says the files go too");
    dialog(full, `files-upload-slideover-${projectId}-photos`, { kind: "form", size: "panel", busyLabel: "Uploading file…" });

    const spare = await page(`/app/files?projectId=${projectId}&bucket=spare`);
    const spareGuard = guardOf(spare, "/app/_/files/buckets/delete");
    ok(/\$_confirmTyped = ""/.test(spareGuard), "deleting an empty bucket is one clear confirmation");

    const action = /<form\b[^>]*action="([^"]*buckets\/delete[^"]*)"/.exec(full)?.[1];
    const bucketDelete = decode(str(action, "bucket delete action"));
    const untyped = await post(bucketDelete, { bucket: "photos" });
    ok(decode(untyped.text).includes("photos holds files.") && (await buckets()).includes("photos"), "a bucket with files is not deleted without its typed name");
    expectStatus(await post(bucketDelete, { bucket: "photos", confirmName: "photos" }), 200, "console delete bucket");
    equal(await buckets(), ["spare"], "console delete bucket removes it with its files");
  });

  await step("console webhook dialogs: https rule at the field and on the server", async () => {
    const { projectId, key } = session();
    const html = await page(`/app/webhooks?projectId=${projectId}`);
    dialog(html, "webhooks-create", { kind: "form", size: "panel", busyLabel: "Creating webhook…" });
    const markup = dialogMarkup(html, "webhooks-create");
    ok(/id="webhooks-create-url"[^>]*pattern="https:\/\//.test(markup), "the URL field checks https before submit");
    const before = arr(expectJson(await http.get("/webhooks", { token: key }), 200, "GET webhooks")["webhooks"], "webhooks").length;
    const refused = await post(formAction(markup), { url: "http://hooks.example.com/terrascale", events: "document.created" });
    expectStatus(refused, 200, "console create webhook with http");
    ok(refused.text.includes("Check the endpoint URL") && refused.text.includes("https://"), "a non-https URL is refused with the rule");
    equal(arr(expectJson(await http.get("/webhooks", { token: key }), 200, "GET webhooks")["webhooks"], "webhooks").length, before, "no webhook created");
  });

  await step("a signed-in console sends large imports, documents and schemas, and a visitor does not", async () => {
    const { projectId, key } = session();
    const col = "bulky";
    const api = `/databases/${db}/collections/${col}`;
    expectJson(await http.post(`/databases/${db}/collections`, { name: col, mode: "Hybrid", fields: [{ name: "title", type: "Text" }] }, { token: key }), 201, "create the collection");
    const explorer = (action: string): string => `/app/_/explorer/${action}?projectId=${projectId}`;
    const rows = (prefix: string, bytes: number): string => Array.from({ length: 100 }, (_, i) => JSON.stringify({ id: `${prefix}${i}`, title: "t".repeat(bytes / 100) })).join("\n");
    for (const [prefix, bytes] of [["s", 100_000], ["l", 1_500_000]] as const) {
      const imported = await post(explorer("import"), { db, col, documents: rows(prefix, bytes) });
      expectStatus(imported, 200, `console import of ${bytes} bytes`);
      ok(imported.text.includes("Documents imported"), `the import of ${bytes} bytes is stored: ${imported.text.slice(0, 300)}`);
    }
    const inserted = await post(explorer("insert"), { db, col, json: JSON.stringify({ id: "wide", title: "w".repeat(100_000) }) });
    expectStatus(inserted, 200, "console insert of a document of 100 KB");
    const stored = obj(expectJson(await http.get(`${api}/documents/wide`, { token: key }), 200, "GET the wide document"), "wide");
    const saved = await post(explorer("update"), { db, col, id: "wide", mode: "patch", original: JSON.stringify(stored["data"]), json: JSON.stringify({ title: "v".repeat(100_000) }), expectedUpdatedAt: str(stored["updatedAt"], "wide.updatedAt") });
    expectStatus(saved, 200, "console update of a document of 100 KB");
    ok(saved.text.includes("Document updated"), `the update is stored: ${saved.text.slice(0, 300)}`);
    equal(expectJson(await http.get(`${api}/count`, { token: key }), 200, "count after the imports")["count"], 201, "both imports and the document are stored");

    const schema = (action: string): string => `/app/_/databases/schema/${action}?projectId=${projectId}`;
    const opened = editorForm(await page(`/app/_/tabs/databases?projectId=${projectId}&db=${db}&col=${col}`));
    const draft = editorForm((await post(schema("edit"), { ...opened, op: "add-field" })).text);
    const row = Number(draft["fn"]) - 1;
    const review = editorForm((await post(schema("edit"), { ...draft, [`f${row}n`]: "note", [`f${row}t`]: "Text", op: "review", paste: "p".repeat(100_000) })).text);
    const applied = await post(schema("apply"), { ...review, op: "apply", paste: "p".repeat(100_000) });
    expectStatus(applied, 200, "apply a schema with a form of 100 KB");
    ok(applied.text.includes("Schema updated"), `the schema is applied: ${applied.text.slice(0, 300)}`);

    const boundary = "terrascale-large-form";
    const upload = (headers: Record<string, string>): Promise<HttpResponse> => http.send("POST", `/app/_/files/objects/upload?projectId=${projectId}`, {
      headers: { ...headers, origin: http.baseUrl, "datastar-request": "true" },
      contentType: `multipart/form-data; boundary=${boundary}`,
      body: [["bucket", "spare"], ["key", "large.txt"]].map(([name, value]) => `--${boundary}\r\nContent-Disposition: form-data; name="${name}"\r\n\r\n${value}\r\n`).join("")
        + `--${boundary}\r\nContent-Disposition: form-data; name="file"; filename="large.txt"\r\nContent-Type: text/plain\r\n\r\n${"u".repeat(1_000_000)}\r\n--${boundary}--\r\n`,
    });
    expectStatus(await upload({}), 413, "a visitor without a session uploads no large file");
    expectStatus(await http.get(`/projects/${projectId}/buckets/spare/objects/large.txt`, { token: key }), 404, "the refused file is not stored");
    expectStatus(await upload(cookie()), 200, "console upload of 1 MB");
    equal((await http.get(`/projects/${projectId}/buckets/spare/objects/large.txt`, { token: key })).text.length, 1_000_000, "the uploaded file is stored");

    const visitor = await http.form(explorer("import"), { db, col, documents: rows("v", 100_000) }, { headers: { origin: http.baseUrl, "datastar-request": "true" } });
    expectStatus(visitor, 413, "a visitor without a session sends small forms only");
  });

  await step("every page of the console menu opens", async () => {
    const start = await page(`/app/overview?projectId=${session().projectId}`);
    const menu = [...start.matchAll(/<nav\b[^]*?<\/nav>/g)].map((nav) => nav[0]).join("");
    const pages = [...new Set([...menu.matchAll(/\bhref="(\/app\/[a-z-]+(?:\?[^"]*)?)"/g)].map((link) => decode(link[1] ?? "")))];
    ok(pages.length >= 10 && pages.some((path) => path.startsWith("/app/channels")), `pages in the menu: ${pages.join(" ")}`);
    const broken = (await Promise.all(pages.map(async (path) => [path, (await http.get(path, { headers: cookie() })).status] as const))).filter(([, status]) => status !== 200);
    equal(broken, [], "pages that do not open");
  });
}
