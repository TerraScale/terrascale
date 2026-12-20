const drafts = new Map();
const inflight = new Map();
const failed = new WeakSet();
const conflicts = new Map();
let focus = null;
let rejected = false;

const actionPath = /^(?:\/[^/?#\\]+)*\/_actions\//;

const normalize = (value) => {
  try {
    const url = new URL(value, document.baseURI);
    if (url.origin !== location.origin || !actionPath.test(url.pathname)) {
      return null;
    }
    url.search = new URLSearchParams(url.search).toString();
    url.hash = "";
    return url.href;
  } catch {
    return null;
  }
};

const nativeFetch = window.fetch.bind(window);
window.fetch = async (input, init) => {
  const response = await nativeFetch(input, init);
  if (response.status === 409) {
    const key = normalize(input instanceof Request ? input.url : String(input));
    if (key) {
      conflicts.set(key, response.headers.get("X-App-Conflict") === "data" ? "data" : "release");
    }
  }
  return response;
};

const conflictOf = (form) => {
  const key = normalize(form.getAttribute("action") ?? "");
  const kind = key ? conflicts.get(key) : undefined;
  if (key) {
    conflicts.delete(key);
  }
  return kind ?? "release";
};

const actionForm = (el) => el instanceof HTMLFormElement && el.id && actionPath.test(el.getAttribute("action") ?? "") ? el : null;

const tracked = (field) => field instanceof Element && field.matches("input[name], select[name], textarea[name]")
  && !field.matches("[type=password], [type=hidden], [type=file], [type=submit], [type=button], [type=reset], [type=image]");

const keyOf = (field) => field.matches("[type=checkbox], [type=radio]") ? `${field.name}\u0000${field.value}` : field.name;

const find = (form, key) => {
  for (const field of form.elements) {
    if (tracked(field) && keyOf(field) === key) {
      return field;
    }
  }
  return null;
};

const read = (field) => field.matches("[type=checkbox], [type=radio]") ? field.checked : field.value;

const select = (field) => {
  if (focus.start !== null && typeof field.setSelectionRange === "function") {
    try {
      field.setSelectionRange(focus.start, focus.end);
    } catch {
    }
  }
};

const write = (field, value) => {
  if (read(field) === value) {
    return;
  }
  if (typeof value === "boolean") {
    field.checked = value;
  } else {
    field.value = value;
    if (focus?.field === field && document.activeElement === field) {
      select(field);
    }
  }
};

const remember = (event) => {
  const field = event.target;
  const form = tracked(field) ? actionForm(field.form) : null;
  if (!form) {
    return;
  }
  let entries = drafts.get(form.id);
  if (!entries) {
    entries = new Map();
    drafts.set(form.id, entries);
  }
  if (field.matches("[type=radio]")) {
    for (const key of entries.keys()) {
      if (key.startsWith(`${field.name}\u0000`)) {
        entries.delete(key);
      }
    }
  }
  entries.set(keyOf(field), read(field));
  if (inflight.has(form.id)) {
    inflight.set(form.id, true);
  }
  track(field);
};

const track = (field) => {
  const form = tracked(field) ? actionForm(field.form) : null;
  if (!form || document.activeElement !== field) {
    return;
  }
  let start = null;
  let end = null;
  try {
    start = field.selectionStart;
    end = field.selectionEnd;
  } catch {
  }
  focus = { field, form: form.id, key: keyOf(field), start, end };
};

const preserveRejected = () => {
  if (!rejected) {
    return;
  }
  const banner = document.getElementById("ts-release");
  if (banner && (banner.hidden || banner.dataset.state !== "rejected")) {
    banner.dataset.state = "rejected";
    banner.hidden = false;
  }
};

const restore = () => {
  preserveRejected();
  for (const [id, entries] of drafts) {
    const form = inflight.has(id) ? null : document.getElementById(id);
    if (!form) {
      continue;
    }
    for (const [key, value] of entries) {
      const field = find(form, key);
      if (field) {
        write(field, value);
      }
    }
  }
  if (!focus || focus.field.isConnected) {
    return;
  }
  const active = document.activeElement;
  if (active && active !== document.body) {
    focus = null;
    return;
  }
  const form = document.getElementById(focus.form);
  const field = form && find(form, focus.key);
  if (!field || field.disabled) {
    focus = null;
    return;
  }
  field.focus({ preventScroll: true });
  select(field);
  focus.field = field;
};

const notice = (state) => {
  const banner = document.getElementById("ts-release");
  if (banner && !(state === "conflict" && !banner.hidden && banner.dataset.state !== "conflict")) {
    banner.dataset.state = state;
    banner.hidden = false;
  }
};

const settle = () => {
  const banner = document.getElementById("ts-release");
  if (banner?.dataset.state === "conflict") {
    banner.hidden = true;
    banner.dataset.state = "updated";
  }
};

const fetched = (event) => {
  const detail = event.detail;
  const form = actionForm(detail?.el);
  if (!form) {
    return;
  }
  if (detail.type === "started") {
    failed.delete(form);
    inflight.set(form.id, false);
  } else if (detail.type === "error") {
    failed.add(form);
    if (detail.argsRaw?.status === "409") {
      const kind = conflictOf(form);
      if (kind === "release") {
        rejected = true;
      }
      notice(kind === "data" ? "conflict" : "rejected");
    }
  } else if (detail.type === "finished") {
    const edited = inflight.get(form.id);
    inflight.delete(form.id);
    if (!failed.has(form)) {
      settle();
      if (!edited) {
        drafts.delete(form.id);
      }
    }
    failed.delete(form);
    restore();
  }
};

document.addEventListener("input", remember, true);
document.addEventListener("change", remember, true);
document.addEventListener("focusin", (event) => track(event.target), true);
document.addEventListener("keyup", (event) => track(event.target), true);
document.addEventListener("pointerup", (event) => track(event.target), true);
document.addEventListener("select", (event) => track(event.target), true);
document.addEventListener("selectionchange", () => track(document.activeElement));
document.addEventListener("focusout", (event) => {
  const field = event.target;
  queueMicrotask(() => {
    if (focus?.field === field && field.isConnected && document.activeElement !== field) {
      focus = null;
    }
  });
}, true);
document.addEventListener("datastar-fetch", fetched);
new MutationObserver(restore).observe(document.documentElement, {
  subtree: true,
  childList: true,
  characterData: true,
  attributes: true,
  attributeFilter: ["value", "checked", "selected", "id"],
});

let edited = false;
let touched = false;
let navigated = false;

const island = () => document.getElementById("ts-island");

const reported = (root) => {
  const state = root?.getAttribute("data-save-state");
  return state === "saved" || state === "dirty" ? state : null;
};

const inIsland = (target) => target instanceof Node && island()?.contains(target) === true;

const changed = (field) => {
  if (field.matches("[type=checkbox], [type=radio]")) {
    return field.checked !== field.defaultChecked;
  }
  if (field instanceof HTMLSelectElement) {
    return [...field.options].some((option) => option.selected !== option.defaultSelected);
  }
  if (field.matches("[type=file]")) {
    return field.files?.length > 0;
  }
  if (field.matches("[type=password]")) {
    return field.value !== "";
  }
  if (field.matches("[type=hidden], [type=submit], [type=button], [type=reset], [type=image]")) {
    return false;
  }
  return field.value !== field.defaultValue;
};

const dirty = () => {
  if (rejected || edited || inflight.size > 0) {
    return true;
  }
  for (const entries of drafts.values()) {
    if (entries.size > 0) {
      return true;
    }
  }
  const root = island();
  if (root && (root.hasAttribute("data-unsaved") || root.hasAttribute("data-dirty"))) {
    return true;
  }
  const state = reported(root);
  if (state === "dirty" || (state === null && touched)) {
    return true;
  }
  return [...document.querySelectorAll("input, select, textarea")].some((field) => !(state && root.contains(field)) && changed(field));
};

const latest = (banner) => {
  const href = banner.querySelector("a[href]")?.getAttribute("href");
  if (!href || !href.startsWith("/") || href.startsWith("//") || href.startsWith("/\\")) {
    return null;
  }
  try {
    const url = new URL(href, location.origin);
    return url.origin === location.origin ? url.href : null;
  } catch {
    return null;
  }
};

const refresh = () => {
  preserveRejected();
  const banner = document.getElementById("ts-release");
  if (navigated || !banner || banner.hidden || banner.dataset.state !== "updated" || dirty()) {
    return;
  }
  const url = latest(banner);
  if (url) {
    navigated = true;
    location.assign(url);
  }
};

const touch = (event) => {
  const target = event.target;
  if (!(target instanceof Node)) {
    return;
  }
  if (inIsland(target)) {
    touched = true;
  } else if (!(target instanceof Element && target.matches("input, select, textarea") && actionForm(target.form))) {
    edited = true;
  }
};

for (const type of ["input", "change", "paste", "drop"]) {
  document.addEventListener(type, touch, true);
}
for (const type of ["keydown", "pointerdown"]) {
  document.addEventListener(type, (event) => {
    if (inIsland(event.target)) {
      touched = true;
    }
  }, true);
}
new MutationObserver(() => queueMicrotask(refresh)).observe(document.documentElement, {
  subtree: true,
  childList: true,
  attributes: true,
  attributeFilter: ["hidden", "data-state", "href", "data-save-state", "data-unsaved", "data-dirty"],
});
refresh();
