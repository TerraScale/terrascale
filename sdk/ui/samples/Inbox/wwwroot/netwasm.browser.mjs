const version = /\/_assets\/([a-f0-9]{64})\/netwasm\.browser\.mjs$/.exec(new URL(import.meta.url).pathname)?.[1] ?? "";
const host = document.getElementById("ts-island");
const content = () => document.getElementById("ts-content");

const scoped = async (path) => {
  const response = await fetch(new URL(path, import.meta.url), { credentials: "same-origin" });
  if (!response.ok) {
    return null;
  }
  const text = (await response.text()).replace(/(^|[\s,}])(:root|body)(?=\s*[{,])/g, "$1:scope");
  const sheet = new CSSStyleSheet();
  await sheet.replace(`@scope (#ts-island) {\n${text}\n}`);
  return sheet;
};

const current = () => host?.isConnected && host.dataset.version === version
  && (content()?.dataset.version ?? version) === version;

const run = async () => {
  if (!version || !host || host.dataset.state || !current()) {
    return;
  }
  host.dataset.state = "loading";
  const mount = host.querySelector("#inbox") ?? Object.assign(document.createElement("div"), { id: "inbox" });
  host.replaceChildren(mount);
  const sheets = (await Promise.all(["./_content/TerraScale.Apps.UIKit/styles/uikit.css", "./app.css"].map((path) => scoped(path).catch(() => null))))
    .filter(Boolean);
  document.adoptedStyleSheets = [...document.adoptedStyleSheets, ...sheets];
  const { open } = await import("./browser/Inbox.mjs");
  const app = await open();
  let closed = false;
  const stop = (state) => {
    if (closed) {
      return;
    }
    closed = true;
    watcher.disconnect();
    host.dataset.state = state;
    document.adoptedStyleSheets = document.adoptedStyleSheets.filter((sheet) => !sheets.includes(sheet));
    app.close().catch(() => {}).finally(() => host.replaceChildren());
  };
  const watcher = new MutationObserver(() => {
    if (!current()) {
      stop("replaced");
    }
  });
  watcher.observe(document.documentElement, { subtree: true, attributes: true, attributeFilter: ["data-version"] });
  watcher.observe(document.body, { childList: true });
  app.failure.then(() => stop("failed"), () => stop("failed"));
  if (!current()) {
    stop("replaced");
    return;
  }
  app.start();
  host.dataset.state = "running";
};

run().catch(() => {
  if (host) {
    host.dataset.state = "failed";
  }
});
