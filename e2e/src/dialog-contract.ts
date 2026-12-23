import { equal, fail, ok } from "./assert.ts";

const decode = (value: string): string =>
  value
    .replace(/&#x([0-9a-f]+);/gi, (_, hex: string) => String.fromCodePoint(Number.parseInt(hex, 16)))
    .replace(/&#([0-9]+);/g, (_, dec: string) => String.fromCodePoint(Number.parseInt(dec, 10)))
    .replaceAll("&quot;", "\"").replaceAll("&#x27;", "'").replaceAll("&#39;", "'").replaceAll("&amp;", "&").replaceAll("&lt;", "<").replaceAll("&gt;", ">");

const tagPattern = /<([a-z][a-z0-9-]*)\b([^>]*)>/gi;

const attrPattern = /([^\s=/]+)(?:="([^"]*)")?/g;

type Tag = { readonly name: string; readonly attrs: ReadonlyMap<string, string> };

const parseTag = (name: string, raw: string): Tag => {
  const attrs = new Map<string, string>();
  for (const match of raw.matchAll(attrPattern)) {
    const key = match[1];
    if (key !== undefined) {
      attrs.set(key.toLowerCase(), decode(match[2] ?? ""));
    }
  }
  return { name: name.toLowerCase(), attrs };
};

const tags = (html: string): Tag[] => [...html.matchAll(tagPattern)].map((match) => parseTag(match[1] ?? "", match[2] ?? ""));

export type DialogExpectations = {
  readonly kind: "form" | "confirm";
  readonly size: "compact" | "panel";
  readonly busyLabel?: string;
  readonly confirmText?: string;
};

const classes = (tag: Tag): string[] => (tag.attrs.get("class") ?? "").split(/\s+/).filter((name) => name.length > 0);

const has = (tag: Tag, attr: string): boolean => tag.attrs.has(attr);

const find = (all: readonly Tag[], predicate: (tag: Tag) => boolean, label: string): Tag => {
  const found = all.find(predicate);
  return found ?? fail(`${label} is missing`);
};

export function dialogMarkup(html: string, id: string): string {
  const start = html.search(new RegExp(`<dialog\\b[^>]*\\bid="${id.replace(/[-]/g, "\\-")}"`));
  ok(start >= 0, `dialog #${id} is rendered`);
  const end = html.indexOf("</dialog>", start);
  ok(end > start, `dialog #${id} is closed`);
  return html.slice(start, end + "</dialog>".length);
}

export function assertDialogContract(html: string, id: string, expect: DialogExpectations): void {
  const markup = dialogMarkup(html, id);
  const all = tags(markup);
  const dialog = all[0] ?? fail(`dialog #${id} has no opening tag`);
  const label = `dialog #${id}`;
  const dialogClasses = classes(dialog);
  ok(dialogClasses.includes("ts-dialog"), `${label} uses the shared ts-dialog container`);
  ok(dialogClasses.includes(`ts-dialog-${expect.size}`), `${label} uses the ${expect.size} size (${dialogClasses.join(" ")})`);
  ok(dialog.attrs.get("aria-modal") === "true", `${label} is aria-modal`);
  ok(has(dialog, "data-dialog"), `${label} opts into shared dialog behaviour`);
  ok(dialog.attrs.get("data-preserve-attr") === "open", `${label} keeps its open state across live updates`);
  const titleId = dialog.attrs.get("aria-labelledby") ?? fail(`${label} has no aria-labelledby`);
  const title = find(all, (tag) => tag.attrs.get("id") === titleId, `${label} title #${titleId}`);
  ok(title.name === "h2", `${label} title is a heading`);
  const describedBy = dialog.attrs.get("aria-describedby");
  if (describedBy !== undefined) {
    find(all, (tag) => tag.attrs.get("id") === describedBy, `${label} description #${describedBy}`);
  }
  const close = find(all, (tag) => tag.name === "button" && has(tag, "data-dialog-close"), `${label} close button`);
  ok((close.attrs.get("aria-label") ?? "").length > 0, `${label} close button has an accessible name`);
  find(all, (tag) => has(tag, "data-dialog-body"), `${label} scrolling body`);
  const cancel = find(all, (tag) => tag.name === "button" && has(tag, "data-dialog-cancel"), `${label} cancel action`);
  ok(cancel.attrs.get("type") === "button", `${label} cancel never submits`);
  const submit = find(all, (tag) => tag.name === "button" && has(tag, "data-dialog-submit"), `${label} submit action`);
  ok(submit.attrs.get("type") === "submit", `${label} submit is the form's submit button`);
  const hint = find(all, (tag) => has(tag, "data-dialog-hint"), `${label} blocked-submit reason slot`);
  ok(hint.attrs.get("id") === `${id}-hint`, `${label} reason slot id`);
  const error = find(all, (tag) => has(tag, "data-drawer-error"), `${label} server error slot`);
  ok(error.attrs.get("role") === "alert", `${label} server errors are announced`);
  find(all, (tag) => has(tag, "data-dialog-live") && tag.attrs.get("aria-live") === "assertive", `${label} live region`);
  ok(all.some((tag) => tag.name === "form" && classes(tag).includes("ts-dialog-form") && (tag.attrs.get("action") ?? "").length > 0), `${label} form has an action`);
  if (expect.busyLabel !== undefined) {
    equal(submit.attrs.get("data-busy-label"), expect.busyLabel, `${label} busy label`);
  }
  if (expect.kind === "form") {
    ok(has(dialog, "data-dialog-guard"), `${label} guards unsaved input`);
    const discard = find(all, (tag) => has(tag, "data-dialog-discard"), `${label} discard prompt`);
    ok(has(discard, "hidden"), `${label} discard prompt starts hidden`);
    find(all, (tag) => tag.name === "button" && has(tag, "data-dialog-keep"), `${label} keep-editing action`);
    find(all, (tag) => tag.name === "button" && has(tag, "data-dialog-discard-confirm"), `${label} discard action`);
    return;
  }
  ok(dialog.attrs.get("role") === "alertdialog", `${label} is an alertdialog`);
  ok(!has(dialog, "data-dialog-guard"), `${label} has no discard guard`);
  const expected = expect.confirmText ?? fail(`${label} needs confirmText`);
  const input = find(all, (tag) => tag.name === "input" && tag.attrs.get("data-confirm-input") === expected, `${label} type-to-confirm input`);
  ok(has(input, "autofocus"), `${label} focuses the type-to-confirm input first`);
  ok(input.attrs.get("placeholder") !== expected, `${label} placeholder does not look like a filled value`);
  ok(has(submit, "disabled"), `${label} submit starts disabled`);
  ok(submit.attrs.get("aria-describedby") === `${id}-hint`, `${label} disabled submit points at its reason`);
  ok(markup.includes(`Type ${expected} to confirm.`), `${label} says why submit is blocked`);
  ok(!has(hint, "hidden"), `${label} reason is visible without script`);
  const trigger = find(tags(html), (tag) => tag.name === "button" && tag.attrs.get("data-dialog-open") === id, `${label} trigger`);
  ok(trigger.attrs.get("aria-controls") === id && trigger.attrs.get("aria-haspopup") === "dialog", `${label} trigger announces the dialog it opens`);
}

export function assertSharedConfirm(html: string): void {
  const start = html.search(/<div\b[^>]*\bid="ts-confirm"/);
  ok(start >= 0, "shared confirm #ts-confirm is rendered");
  const accept = html.indexOf('id="ts-confirm-accept"', start);
  const end = html.indexOf("</button>", accept);
  ok(accept > start && end > accept, "shared confirm has its accept button");
  ok(!/<(header|footer)\b/.test(html.slice(start, end)), "shared confirm has no header or footer landmark");
  const all = tags(html.slice(start, end));
  const root = all[0] ?? fail("shared confirm root is missing");
  ok(has(root, "data-attr:aria-busy"), "shared confirm exposes its busy state");
  find(all, (tag) => tag.attrs.get("role") === "alertdialog" && tag.attrs.get("aria-modal") === "true", "shared confirm alertdialog");
  find(all, (tag) => tag.name === "button" && tag.attrs.get("aria-label") === "Close dialog", "shared confirm close button");
  find(all, (tag) => classes(tag).includes("ts-dialog-target"), "shared confirm target line");
  find(all, (tag) => tag.attrs.get("role") === "alert" && classes(tag).includes("ts-dialog-error"), "shared confirm error slot");
  const input = find(all, (tag) => tag.attrs.get("id") === "ts-confirm-input", "shared confirm typed input");
  equal(input.attrs.get("placeholder"), "Type the name", "typed confirm placeholder never shows the answer");
  find(all, (tag) => tag.attrs.get("id") === "ts-confirm-hint", "shared confirm blocked reason");
  const acceptTag = find(all, (tag) => tag.attrs.get("id") === "ts-confirm-accept", "shared confirm accept");
  ok(has(acceptTag, "data-attr:disabled") && has(acceptTag, "data-attr:aria-busy"), "shared confirm accept locks while busy");
}

export function assertDialogsNamed(html: string, page: string): number {
  const roots = tags(html).filter((tag) => tag.name === "dialog" || has(tag, "aria-modal") || /^(dialog|alertdialog)$/.test(tag.attrs.get("role") ?? ""));
  ok(roots.length > 0, `${page} renders at least one dialog`);
  for (const tag of roots) {
    const label = `${page} dialog #${tag.attrs.get("id") ?? classes(tag).join(".")}`;
    ok(/^(dialog|alertdialog)$/.test(tag.attrs.get("role") ?? ""), `${label} has role dialog or alertdialog`);
    equal(tag.attrs.get("aria-modal"), "true", `${label} is aria-modal`);
    const by = (tag.attrs.get("aria-labelledby") ?? "").split(/\s+/).filter((id) => id.length > 0);
    const named = (tag.attrs.get("aria-label") ?? "").trim().length > 0 || by.length > 0 && by.every((id) => html.includes(`id="${id}"`));
    ok(named, `${label} has a label that points at rendered text`);
  }
  return roots.length;
}
