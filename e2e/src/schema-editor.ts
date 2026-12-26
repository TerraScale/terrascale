import { arr, equal, obj, ok, str } from "./assert.ts";
import type { Context } from "./context.ts";
import { expectJson, expectStatus } from "./http.ts";

type Fields = Record<string, string>;

const decode = (value: string): string =>
  value.replaceAll("&quot;", '"').replaceAll("&#x27;", "'").replaceAll("&#39;", "'").replaceAll("&lt;", "<").replaceAll("&gt;", ">").replaceAll("&amp;", "&");

const attr = (tag: string, name: string): string | undefined => {
  const match = new RegExp(`\\s${name}="([^"]*)"`).exec(tag);
  return match?.[1] === undefined ? undefined : decode(match[1]);
};

const html = (text: string): string =>
  text.includes("data: elements ")
    ? text.split("\n").filter((line) => line.startsWith("data: elements ")).map((line) => line.slice("data: elements ".length)).join("\n")
    : text;

export function editorForm(text: string): Fields {
  const page = html(text);
  const start = page.indexOf('id="schema-editor-form"');
  ok(start >= 0, "the schema editor form is rendered");
  const form = page.slice(start, page.indexOf("</form>", start));
  const fields: Fields = {};
  for (const [tag] of form.matchAll(/<input\b[^>]*>/g)) {
    const name = attr(tag, "name");
    const type = attr(tag, "type") ?? "text";
    if (name === undefined || ((type === "checkbox" || type === "radio") && !/\schecked\b/.test(tag))) {
      continue;
    }
    fields[name] = attr(tag, "value") ?? "";
  }
  for (const [, open, body] of form.matchAll(/<select\b([^>]*)>([^]*?)<\/select>/g)) {
    const name = attr(open ?? "", "name");
    const options = [...(body ?? "").matchAll(/<option\b([^>]*)>/g)].map(([, option]) => option ?? "");
    const chosen = options.find((option) => /\sselected\b/.test(option)) ?? options[0];
    if (name !== undefined && chosen !== undefined) {
      fields[name] = attr(chosen, "value") ?? "";
    }
  }
  return fields;
}

const rowOf = (fields: Fields, name: string): number => {
  const count = Number(fields["fn"] ?? "0");
  for (let i = 0; i < count; i++) {
    if (fields[`f${i}n`] === name) {
      return i;
    }
  }
  throw new Error(`no editor row for ${name} in ${JSON.stringify(fields)}`);
};

export async function schemaEditorJourney(ctx: Context): Promise<void> {
  const http = ctx.http;
  const setup = await ctx.ensureDatabase();
  const session = await ctx.ensureSession();
  const db = setup.base.split("/").at(-1) ?? "";
  const projectId = setup.project.id;
  const collection = "se_orders";
  const api = `${setup.base}/collections/${collection}`;
  const headers = { cookie: `ts_session=${session.token}`, origin: http.baseUrl, "datastar-request": "true" };
  const edit = `/app/_/databases/schema/edit?projectId=${projectId}`;
  const apply = `/app/_/databases/schema/apply?projectId=${projectId}`;

  const created = await http.form(`/app/_/databases/collections/create?projectId=${projectId}`, { db, collection: "se_events", mode: "Hybrid", fields: "", description: "  Activity log  " }, { headers });
  expectStatus(created, 200, "console creates a collection with a description");
  ok(created.text.includes("Collection created") && created.text.includes("#db-schema"), "the new collection opens in the schema editor");
  const events = expectJson(await http.get(`${setup.base}/collections/se_events`, { token: setup.key.secret }), 200, "GET se_events");
  equal([events["mode"], arr(events["fields"], "se_events.fields").length], ["Hybrid", 0], "the console default is Hybrid with no declared fields");
  equal(events["description"], "Activity log", "collection description is trimmed and stored");
  const anyDoc = { id: "e1", kind: "signup", meta: { source: ["web", 2], ok: true }, score: 1.5 };
  expectJson(await http.post(`${setup.base}/collections/se_events/documents`, anyDoc, { token: setup.key.secret }), 201, "insert any JSON into se_events");
  equal(expectJson(await http.get(`${setup.base}/collections/se_events/documents/e1`, { token: setup.key.secret }), 200, "GET e1")["data"], { kind: "signup", meta: { source: ["web", 2], ok: true }, score: 1.5 }, "Hybrid with no fields keeps any JSON document as written");

  expectJson(
    await http.post(`${setup.base}/collections`, {
      name: collection,
      mode: "Schema",
      fields: [
        { name: "title", type: "Text", required: true },
        { name: "qty", type: "Whole" },
      ],
    }, { token: setup.key.secret }),
    201,
    "POST se_orders",
  );
  for (const [id, qty] of [["o1", 1], ["o2", 2], ["o3", 3]] as const) {
    expectJson(await http.post(`${api}/documents`, { id, title: `Order ${id}`, qty }, { token: setup.key.secret }), 201, `insert ${id}`);
  }

  const tab = await http.get(`/app/_/tabs/databases?projectId=${projectId}&db=${db}&col=${collection}`, { headers });
  expectStatus(tab, 200, "open the schema editor");
  ok(tab.text.includes('id="se-field-table"') && tab.text.includes("Add field"), "the field table and Add field render for an owner");
  ok(tab.text.includes("Add description") && tab.text.includes('maxlength="500"'), "an owner can describe an existing collection");
  const description = "Shipping <draft> & returns";
  const saveDescription = (text: string, expected: string) => http.form(
    `/app/_/databases/collections/description?projectId=${projectId}`,
    { db, collection, description: text, expectedDescription: expected }, { headers });
  const saved = await saveDescription(description, "");
  ok(saved.text.includes("Description saved") && saved.text.includes("Shipping &lt;draft&gt; &amp; returns") && saved.text.includes("Edit description"), "description is escaped and editable");
  ok((await saveDescription("stale", "")).text.includes("description changed"), "stale form cannot overwrite a newer description");
  expectStatus(await http.send("PUT", `${api}/description`, { token: setup.key.secret, json: { description: "x".repeat(501) } }), 400, "reject oversized description");
  const opened = editorForm(tab.text);
  equal([opened["fn"], opened[`f${rowOf(opened, "qty")}t`]], ["2", "Whole"], "the editor lists both saved fields with their types");

  const added = await http.form(edit, { ...opened, op: "add-field" }, { headers });
  expectStatus(added, 200, "stage a new field row");
  const draft = editorForm(added.text);
  equal(draft["fn"], "3", "Add field appends a row without saving anything");
  const fresh = Number(draft["fn"]) - 1;
  const qty = rowOf(draft, "qty");
  const staged: Fields = { ...draft, [`f${fresh}n`]: "note", [`f${fresh}t`]: "Text", [`f${qty}t`]: "Real" };

  const invalid = await http.form(edit, { ...staged, [`f${fresh}n`]: "Note!", op: "review" }, { headers });
  expectStatus(invalid, 200, "review with an invalid name");
  ok(html(invalid.text).includes('id="se-err-f2n"') && !html(invalid.text).includes('id="schema-review"'), "an invalid name is reported at the field and blocks the review");
  ok(editorForm(invalid.text)["f2n"] === "Note!", "the typed name is kept after the error");

  const review = await http.form(edit, { ...staged, op: "review" }, { headers });
  expectStatus(review, 200, "review changes");
  const reviewed = html(review.text);
  ok(reviewed.includes('id="schema-review"') && reviewed.includes("3 saved values of qty are deleted"), "the review counts the values a type change deletes");
  ok(reviewed.includes("Type <code") && reviewed.includes("se-confirm"), "a destructive review asks for the collection name");
  const plan = editorForm(review.text);
  ok((plan["plan"] ?? "").length > 0, "the review carries the plan it showed");

  const unconfirmed = await http.form(apply, { ...plan, op: "apply", confirm: "wrong" }, { headers });
  expectStatus(unconfirmed, 200, "apply without the typed confirmation");
  ok(unconfirmed.text.includes("Confirm first"), "a destructive apply is refused without the collection name");
  equal(
    arr(expectJson(await http.get(api, { token: setup.key.secret }), 200, "GET se_orders")["fields"], "fields").map((f) => str(obj(f, "field")["type"], "type")),
    ["Text", "Whole"],
    "nothing changed before confirmation",
  );

  const stale = await http.form(apply, { ...plan, op: "apply", confirm: collection, plan: "stale" }, { headers });
  expectStatus(stale, 200, "apply an outdated plan");
  ok(stale.text.includes("Review again"), "an outdated plan is reviewed again instead of applied");

  const applied = await http.form(apply, { ...plan, op: "apply", confirm: collection }, { headers });
  expectStatus(applied, 200, "apply reviewed changes");
  ok(applied.text.includes("Schema updated") && applied.text.includes("is-done"), "the apply streams finished steps and a success toast");
  const after = expectJson(await http.get(api, { token: setup.key.secret }), 200, "GET se_orders after apply");
  equal(after["description"], description, "description survives schema edits");
  ok((await saveDescription("", description)).text.includes("Description removed"), "empty description clears the text");
  equal(expectJson(await http.get(api, { token: setup.key.secret }), 200, "GET after clearing description")["description"] ?? null, null, "description stays cleared");
  equal(
    arr(after["fields"], "fields").map((f) => [str(obj(f, "field")["name"], "name"), str(obj(f, "field")["type"], "type")]).sort(),
    [["note", "Text"], ["qty", "Real"], ["title", "Text"]],
    "the type change and the new field are applied",
  );
  equal(expectJson(await http.get(`${api}/documents/o2`, { token: setup.key.secret }), 200, "GET o2")["data"], { title: "Order o2", qty: null, note: null }, "the reviewed deletion of qty values happened and nothing else changed");

  const reopened = editorForm((await http.get(`/app/_/tabs/databases?projectId=${projectId}&db=${db}&col=${collection}`, { headers })).text);
  const grown = editorForm((await http.form(edit, { ...reopened, op: "add-field" }, { headers })).text);
  const memo = Number(grown["fn"]) - 1;
  const mine: Fields = { ...grown, [`f${memo}n`]: "memo", [`f${memo}t`]: "Text", [`f${rowOf(grown, "qty")}t`]: "Text" };
  const changeField = async (name: string, type: string) => {
    expectJson(await http.delete(`${api}/fields/${name}`, { token: setup.key.secret }), 200, `someone else drops ${name}`);
    expectJson(await http.post(`${api}/fields`, { field: { name, type } }, { token: setup.key.secret }), 200, `someone else adds ${name} as ${type}`);
  };
  await changeField("note", "Whole");
  await changeField("qty", "Whole");
  const merged = await http.form(edit, { ...mine, op: "review" }, { headers });
  expectStatus(merged, 200, "review a draft made before someone else changed the schema");
  const mergedHtml = html(merged.text);
  ok(mergedHtml.includes("Someone changed qty to") && mergedHtml.includes("Keep theirs") && !mergedHtml.includes('id="schema-review"'), "a field changed on both sides is a question at that field and blocks the review");
  const conflicted = editorForm(merged.text);
  ok(!mergedHtml.includes("Change note") && conflicted[`f${rowOf(conflicted, "note")}t`] === "Whole", "a field only someone else changed shows their version and is not part of the plan");
  const theirs = await http.form(edit, { ...conflicted, op: `keep-theirs:${rowOf(conflicted, "qty")}` }, { headers });
  const resolved = editorForm(theirs.text);
  equal(resolved[`f${rowOf(resolved, "qty")}t`], "Whole", "Keep theirs puts their version of qty back in the row");
  const second = await http.form(edit, { ...resolved, op: "review" }, { headers });
  const secondHtml = html(second.text);
  ok(secondHtml.includes('id="schema-review"') && secondHtml.includes("Add memo") && !secondHtml.includes("Change note") && !secondHtml.includes("Change qty"), "the review then has only the step this person made");
  const done = await http.form(apply, { ...editorForm(second.text), op: "apply" }, { headers });
  ok(done.text.includes("Schema updated"), "the merged draft applies");
  equal(
    arr(expectJson(await http.get(api, { token: setup.key.secret }), 200, "GET se_orders after merge")["fields"], "fields").map((f) => [str(obj(f, "field")["name"], "name"), str(obj(f, "field")["type"], "type")]).sort(),
    [["memo", "Text"], ["note", "Whole"], ["qty", "Whole"], ["title", "Text"]],
    "someone else's changes survive and only memo was added",
  );
}
