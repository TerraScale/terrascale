const ESBUILD_VERSION = "0.28.2";
const SDK_IMPORT = "@terrascale/functions";
const ENTRY_CANDIDATES = ["index.js", "index.ts", "index.mjs"];
const MANIFEST_TIMEOUT_MS = 5000;
const MAX_FILES = 2000;
const PATH_PATTERN = /^(?!\/)(?!.*\/\/)(?!.*\/$)[A-Za-z0-9._\-/]{1,256}$/;

let codemirror;
let esbuildReady;

const encoder = new TextEncoder();

async function sha256Hex(bytes) {
  const digest = await crypto.subtle.digest("SHA-256", bytes);
  return [...new Uint8Array(digest)].map((b) => b.toString(16).padStart(2, "0")).join("");
}

async function listDigest(entries) {
  const sorted = [...entries].sort((a, b) => (a.name < b.name ? -1 : a.name > b.name ? 1 : 0));
  let text = "";
  for (const entry of sorted) {
    text += entry.name + "\n" + (await sha256Hex(entry.bytes)) + "\n";
  }
  return sha256Hex(encoder.encode(text));
}

function loaderFor(path) {
  if (path.endsWith(".ts") || path.endsWith(".mts")) return "ts";
  if (path.endsWith(".tsx")) return "tsx";
  if (path.endsWith(".jsx")) return "jsx";
  if (path.endsWith(".json")) return "json";
  return "js";
}

function normalize(base, request) {
  const parts = base ? base.split("/").slice(0, -1) : [];
  for (const segment of request.split("/")) {
    if (segment === "" || segment === ".") continue;
    if (segment === "..") {
      if (parts.length === 0) return null;
      parts.pop();
    } else {
      parts.push(segment);
    }
  }
  return parts.join("/");
}

function resolveFile(files, path) {
  if (files.has(path)) return path;
  for (const extension of [".ts", ".tsx", ".js", ".mjs", ".json"]) {
    if (files.has(path + extension)) return path + extension;
  }
  for (const index of ["/index.ts", "/index.js"]) {
    if (files.has(path + index)) return path + index;
  }
  return null;
}

function positionOf(text, line, column) {
  let offset = 0;
  for (let current = 1; current < line; current += 1) {
    const next = text.indexOf("\n", offset);
    if (next < 0) return text.length;
    offset = next + 1;
  }
  return Math.min(offset + column, text.length);
}

async function ensureEsbuild(root) {
  if (!esbuildReady) {
    esbuildReady = (async () => {
      const esbuild = await import(root.dataset.esbuild);
      await esbuild.initialize({ wasmURL: root.dataset.esbuildWasm, worker: true });
      return esbuild;
    })();
    esbuildReady.catch(() => {
      esbuildReady = undefined;
    });
  }
  return esbuildReady;
}

async function readManifestInWorker(moduleText, manifestUrl) {
  const moduleUrl = URL.createObjectURL(new Blob([moduleText], { type: "text/javascript" }));
  const evaluator = new URL(manifestUrl, location.href).href;
  const source =
    `import * as functionModule from ${JSON.stringify(moduleUrl)};` +
    `import { readManifest } from ${JSON.stringify(evaluator)};` +
    `try { postMessage({ ok: true, manifest: readManifest(functionModule) }); }` +
    `catch (error) { postMessage({ ok: false, message: String(error && error.message || error), stack: String(error && error.stack || "") }); }`;
  const workerUrl = URL.createObjectURL(new Blob([source], { type: "text/javascript" }));
  const worker = new Worker(workerUrl, { type: "module", name: "function-manifest" });
  try {
    return await new Promise((resolve) => {
      const timer = setTimeout(() => resolve({ ok: false, message: "Top-level code did not finish within 5 seconds." }), MANIFEST_TIMEOUT_MS);
      worker.onmessage = (event) => {
        clearTimeout(timer);
        resolve(event.data);
      };
      worker.onerror = (event) => {
        clearTimeout(timer);
        event.preventDefault();
        resolve({ ok: false, message: event.message || "The module failed while it loaded.", line: event.lineno });
      };
    });
  } finally {
    worker.terminate();
    URL.revokeObjectURL(workerUrl);
    URL.revokeObjectURL(moduleUrl);
  }
}

class FunctionEditor {
  constructor(root) {
    this.root = root;
    this.readOnly = root.dataset.readOnly === "true";
    this.files = new Map();
    this.states = new Map();
    this.problems = [];
    this.list = root.querySelector("[data-fn-file-list]");
    this.surface = root.querySelector("[data-fn-surface]");
    this.problemList = root.querySelector("[data-fn-problems]");
    this.status = root.querySelector("[data-fn-status]");
    this.form = root.querySelector("form[data-fn-deploy]");
    for (const file of JSON.parse(root.dataset.fnFiles || "[]")) {
      this.files.set(file.path, file.text);
    }
    this.active = [...this.files.keys()].sort()[0];
  }

  async mount() {
    codemirror ??= await import(this.root.dataset.codemirror);
    const cm = codemirror;
    this.languageCompartment = new cm.Compartment();
    this.lintCompartment = new cm.Compartment();
    const style = cm.HighlightStyle.define([
      { tag: cm.tags.keyword, color: "var(--ts-cat-sky)" },
      { tag: [cm.tags.string, cm.tags.special(cm.tags.string)], color: "var(--ts-cat-emerald)" },
      { tag: [cm.tags.number, cm.tags.bool, cm.tags.null], color: "var(--ts-cat-teal)" },
      { tag: [cm.tags.comment, cm.tags.lineComment, cm.tags.blockComment], color: "var(--ts-muted)", fontStyle: "italic" },
      { tag: [cm.tags.typeName, cm.tags.className], color: "var(--ts-accent)" },
      { tag: [cm.tags.function(cm.tags.variableName), cm.tags.function(cm.tags.propertyName)], color: "var(--ts-ink)", fontWeight: "500" },
      { tag: cm.tags.invalid, color: "var(--ts-danger)" },
    ]);
    this.extensions = [
      cm.lineNumbers(),
      cm.highlightActiveLineGutter(),
      cm.foldGutter(),
      cm.drawSelection(),
      cm.history(),
      cm.indentOnInput(),
      cm.bracketMatching(),
      cm.closeBrackets(),
      cm.highlightActiveLine(),
      cm.highlightSelectionMatches(),
      cm.lintGutter(),
      cm.syntaxHighlighting(style),
      cm.EditorState.readOnly.of(this.readOnly),
      cm.EditorView.contentAttributes.of({ "aria-label": "Function source", spellcheck: "false", autocapitalize: "off" }),
      cm.keymap.of([...cm.closeBracketsKeymap, ...cm.defaultKeymap, ...cm.searchKeymap, ...cm.historyKeymap, ...cm.foldKeymap, ...cm.completionKeymap, cm.indentWithTab]),
      cm.EditorView.updateListener.of((update) => {
        if (update.docChanged) {
          this.files.set(this.active, update.state.doc.toString());
          this.markDirty();
        }
      }),
    ];
    this.view = new cm.EditorView({ state: this.stateFor(this.active), parent: this.surface });
    this.surface.querySelector("[data-fn-loading]")?.remove();
    this.renderList();
    this.root.addEventListener("click", (event) => this.onClick(event));
    this.root.addEventListener("submit", (event) => this.onSubmit(event), true);
    this.root.dataset.fnReady = "true";
  }

  languageFor(path) {
    const cm = codemirror;
    if (path.endsWith(".json")) return cm.javascript();
    return cm.javascript({ typescript: path.endsWith(".ts") || path.endsWith(".tsx") || path.endsWith(".mts"), jsx: path.endsWith("x") });
  }

  stateFor(path) {
    const existing = this.states.get(path);
    if (existing) return existing;
    const cm = codemirror;
    const state = cm.EditorState.create({
      doc: this.files.get(path) ?? "",
      extensions: [...this.extensions, this.languageCompartment.of(this.languageFor(path))],
    });
    this.states.set(path, state);
    return state;
  }

  open(path) {
    if (!this.files.has(path) || path === this.active) return;
    this.states.set(this.active, this.view.state);
    this.active = path;
    this.view.setState(this.stateFor(path));
    this.applyDiagnostics();
    this.renderList();
    this.view.focus();
  }

  renderList() {
    const paths = [...this.files.keys()].sort();
    this.list.replaceChildren(
      ...paths.map((path) => {
        const item = document.createElement("li");
        item.className = "ts-fn-file" + (path === this.active ? " is-active" : "");
        const button = document.createElement("button");
        button.type = "button";
        button.className = "ts-fn-file-open mono";
        button.dataset.fnOpen = path;
        button.textContent = path;
        button.setAttribute("aria-current", path === this.active ? "true" : "false");
        const count = this.problems.filter((problem) => problem.file === path && problem.severity === "error").length;
        if (count > 0) {
          const badge = document.createElement("span");
          badge.className = "ts-fn-file-errors";
          badge.textContent = String(count);
          badge.setAttribute("aria-label", `${count} ${count === 1 ? "error" : "errors"}`);
          button.append(badge);
        }
        item.append(button);
        if (!this.readOnly && paths.length > 1) {
          const remove = document.createElement("button");
          remove.type = "button";
          remove.className = "ts-btn ts-btn-ghost ts-btn-sm ts-fn-file-remove";
          remove.dataset.fnRemove = path;
          remove.setAttribute("aria-label", `Delete ${path}`);
          remove.textContent = "×";
          item.append(remove);
        }
        return item;
      }),
    );
  }

  onClick(event) {
    const open = event.target.closest("[data-fn-open]");
    if (open) {
      this.open(open.dataset.fnOpen);
      return;
    }
    const remove = event.target.closest("[data-fn-remove]");
    if (remove) {
      this.remove(remove.dataset.fnRemove);
      return;
    }
    if (event.target.closest("[data-fn-add]")) {
      this.add();
      return;
    }
    if (event.target.closest("[data-fn-build]")) {
      this.build();
    }
  }

  add() {
    const input = this.root.querySelector("[data-fn-new-path]");
    const path = (input?.value || "").trim();
    if (!PATH_PATTERN.test(path) || path.split("/").some((segment) => segment === "." || segment === "..")) {
      this.say("warn", "Use a relative path such as lib/orders.js with letters, digits, dots, hyphens and underscores.");
      input?.focus();
      return;
    }
    if (this.files.has(path)) {
      this.open(path);
      return;
    }
    if (this.files.size >= MAX_FILES) {
      this.say("warn", `A function can have at most ${MAX_FILES} files.`);
      return;
    }
    this.files.set(path, "");
    input.value = "";
    this.markDirty();
    this.open(path);
  }

  remove(path) {
    if (!this.files.has(path) || this.files.size <= 1) return;
    if (!window.confirm(`Delete ${path}? You can undo this only by reloading before you deploy.`)) return;
    this.files.delete(path);
    this.states.delete(path);
    if (this.active === path) {
      this.active = [...this.files.keys()].sort()[0];
      this.view.setState(this.stateFor(this.active));
    }
    this.problems = this.problems.filter((problem) => problem.file !== path);
    this.markDirty();
    this.renderList();
    this.renderProblems();
  }

  markDirty() {
    this.root.dataset.fnDirty = "true";
    this.built = undefined;
  }

  say(tone, message) {
    if (!this.status) return;
    this.status.dataset.tone = tone;
    this.status.textContent = message;
  }

  sourceEntries() {
    return [...this.files.entries()].map(([name, text]) => ({ name, bytes: encoder.encode(text) }));
  }

  setProblems(problems) {
    this.problems = problems;
    this.applyDiagnostics();
    this.renderList();
    this.renderProblems();
  }

  applyDiagnostics() {
    const cm = codemirror;
    const text = this.view.state.doc.toString();
    const diagnostics = this.problems
      .filter((problem) => problem.file === this.active && problem.line > 0)
      .map((problem) => {
        const from = positionOf(text, problem.line, Math.max(problem.column, 0));
        return { from, to: Math.min(from + Math.max(problem.length || 1, 1), text.length), severity: problem.severity, message: problem.message };
      });
    this.view.dispatch(cm.setDiagnostics(this.view.state, diagnostics));
  }

  renderProblems() {
    if (!this.problemList) return;
    this.problemList.replaceChildren(
      ...this.problems.map((problem) => {
        const item = document.createElement("li");
        item.className = "ts-fn-problem is-" + problem.severity;
        const location = document.createElement("button");
        location.type = "button";
        location.className = "ts-fn-problem-at mono";
        location.textContent = problem.file ? `${problem.file}:${problem.line}:${problem.column + 1}` : "build";
        if (problem.file) {
          location.addEventListener("click", () => {
            this.open(problem.file);
            const position = positionOf(this.view.state.doc.toString(), problem.line, problem.column);
            this.view.dispatch({ selection: { anchor: position }, scrollIntoView: true });
            this.view.focus();
          });
        }
        const message = document.createElement("span");
        message.textContent = problem.message;
        item.append(location, message);
        return item;
      }),
    );
    this.problemList.hidden = this.problems.length === 0;
  }

  async build() {
    if (this.building) return this.building;
    this.building = this.runBuild().finally(() => {
      this.building = undefined;
      this.root.removeAttribute("aria-busy");
    });
    return this.building;
  }

  async runBuild() {
    this.root.setAttribute("aria-busy", "true");
    this.say("info", "Building…");
    const started = performance.now();
    let esbuild;
    try {
      esbuild = await ensureEsbuild(this.root);
    } catch {
      this.say("danger", "The build tools could not load. Check your connection and try again.");
      return undefined;
    }
    const entry = ENTRY_CANDIDATES.find((candidate) => this.files.has(candidate));
    if (!entry) {
      this.setProblems([{ file: "", line: 0, column: 0, severity: "error", message: "Add index.js as the entry file." }]);
      this.say("warn", "The build needs an entry file.");
      return undefined;
    }
    const files = this.files;
    const sdkUrl = this.root.dataset.sdk;
    const plugin = {
      name: "terrascale-sources",
      setup(build) {
        build.onResolve({ filter: /.*/ }, (args) => {
          if (args.kind === "entry-point") return { path: args.path, namespace: "source" };
          if (args.path === SDK_IMPORT) return { path: SDK_IMPORT, namespace: "sdk" };
          if (args.path.startsWith(".") || args.path.startsWith("/")) {
            const target = normalize(args.importer, args.path.replace(/^\/+/, ""));
            const found = target === null ? null : resolveFile(files, target);
            if (found) return { path: found, namespace: "source" };
            return { errors: [{ text: `Cannot find ${args.path} next to ${args.importer}.` }] };
          }
          return { errors: [{ text: `npm packages are not available in the console yet, so "${args.path}" cannot be imported. Only ${SDK_IMPORT} and your own files can be imported.` }] };
        });
        build.onLoad({ filter: /.*/, namespace: "source" }, (args) => ({ contents: files.get(args.path), loader: loaderFor(args.path) }));
        build.onLoad({ filter: /.*/, namespace: "sdk" }, async () => {
          const response = await fetch(sdkUrl, { credentials: "same-origin" });
          if (!response.ok) return { errors: [{ text: "The TerraScale functions library is not available on this server." }] };
          return { contents: await response.text(), loader: "js" };
        });
      },
    };
    let result;
    try {
      result = await esbuild.build({
        entryPoints: [entry],
        bundle: true,
        write: false,
        format: "esm",
        platform: "neutral",
        target: "es2023",
        sourcemap: "external",
        sourcesContent: true,
        keepNames: true,
        minify: false,
        outfile: "module.js",
        logLevel: "silent",
        plugins: [plugin],
      });
    } catch (failure) {
      const messages = [...(failure.errors || []), ...(failure.warnings || [])];
      this.setProblems(messages.map((message) => this.problemFrom(message, failure.errors?.includes(message) ? "error" : "warning")));
      this.say("danger", `The build failed with ${failure.errors?.length || 1} ${failure.errors?.length === 1 ? "error" : "errors"}.`);
      return undefined;
    }
    const module = result.outputFiles.find((file) => file.path.endsWith("module.js"));
    const map = result.outputFiles.find((file) => file.path.endsWith("module.js.map"));
    const warnings = result.warnings.map((message) => this.problemFrom(message, "warning"));
    const read = await readManifestInWorker(module.text, this.root.dataset.manifest);
    if (!read.ok) {
      this.setProblems([...warnings, { file: "", line: 0, column: 0, severity: "error", message: `Reading the handlers failed: ${read.message}` }]);
      this.say("danger", "The build could not read the handlers from your module.");
      return undefined;
    }
    const outputs = [
      { name: "module.js", role: "module", type: "text/javascript", bytes: module.contents },
      { name: "module.js.map", role: "linemap", type: "application/json", bytes: map.contents },
    ];
    const manifest = {
      ...read.manifest,
      formatVersion: 1,
      language: "javascript",
      build: {
        origin: "console",
        toolchain: { esbuild: ESBUILD_VERSION, "@terrascale/functions": read.manifest.sdkVersion || "0" },
        inputDigest: await listDigest(this.sourceEntries()),
        outputDigest: await listDigest(outputs.map((output) => ({ name: output.name, bytes: output.bytes }))),
        builtAt: new Date().toISOString(),
      },
    };
    this.setProblems(warnings);
    const handlers = manifest.handlers?.length || 0;
    if (handlers === 0) {
      this.say("warn", "The build has no handlers. Export a function, such as export async function hello(ctx, args) { … }.");
      return undefined;
    }
    this.say("ok", `Built ${handlers} ${handlers === 1 ? "handler" : "handlers"} in ${Math.round(performance.now() - started)} ms.`);
    this.built = { manifest, outputs };
    return this.built;
  }

  problemFrom(message, severity) {
    return {
      file: (message.location?.file || "").replace(/^source:/, "").replace(/^sdk:.*/, ""),
      line: message.location?.line || 0,
      column: message.location?.column || 0,
      length: message.location?.length || 1,
      severity,
      message: message.text,
    };
  }

  async onSubmit(event) {
    if (event.target !== this.form || this.form.dataset.fnFilled === "true") {
      if (event.target === this.form) delete this.form.dataset.fnFilled;
      return;
    }
    event.preventDefault();
    event.stopImmediatePropagation();
    const testing = event.submitter?.hasAttribute("data-fn-test") === true;
    const built = this.built || (await this.build());
    if (!built) return;
    const put = (name, files) => {
      const input = this.form.querySelector(`input[type=file][name="${name}"]`);
      const transfer = new DataTransfer();
      for (const file of files) transfer.items.add(file);
      input.files = transfer.files;
    };
    put("manifest", [new File([JSON.stringify(built.manifest)], "manifest.json", { type: "application/json" })]);
    put("source", [...this.files.entries()].map(([path, text]) => new File([text], path, { type: "text/plain" })));
    put("build", built.outputs.map((output) => new File([output.bytes], output.name, { type: output.type })));
    this.form.querySelector("input[name=roles]").value = JSON.stringify(Object.fromEntries(built.outputs.map((output) => [output.name, output.role])));
    this.form.querySelector("input[name=activate]").value = String(!testing);
    this.form.dataset.fnFilled = "true";
    setTimeout(() => this.form.requestSubmit(), 0);
  }
}

function mountAll(scope) {
  for (const root of scope.querySelectorAll("[data-fn-editor]")) {
    if (root.fnEditor) continue;
    const editor = new FunctionEditor(root);
    root.fnEditor = editor;
    editor.mount().catch(() => {
      root.fnEditor = undefined;
      const status = root.querySelector("[data-fn-status]");
      if (status) {
        status.dataset.tone = "danger";
        status.textContent = "The editor could not load. Reload the page to try again.";
      }
    });
  }
}

mountAll(document);
new MutationObserver((records) => {
  for (const record of records) {
    for (const node of record.addedNodes) {
      if (node.nodeType === Node.ELEMENT_NODE) mountAll(node.matches?.("[data-fn-editor]") ? node.parentElement || node : node);
    }
  }
}).observe(document.documentElement, { childList: true, subtree: true });
