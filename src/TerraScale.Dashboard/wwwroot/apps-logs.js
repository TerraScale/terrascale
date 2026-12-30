(() => {
  const MAX_LINES_DEFAULT = 10000;
  const ROW_HEIGHT_DEFAULT = 28;
  const OVERSCAN = 16;

  function relativeLabel(iso) {
    const ms = Date.parse(iso);
    if (!Number.isFinite(ms)) return iso || "";
    const diff = Math.round((Date.now() - ms) / 1000);
    if (Math.abs(diff) < 45) return diff < 0 ? "in under a minute" : "just now";
    const abs = Math.abs(diff);
    let label;
    if (abs < 3600) label = Math.max(1, Math.round(abs / 60)) + "m";
    else if (abs < 86400) label = Math.max(1, Math.round(abs / 3600)) + "h";
    else label = Math.max(1, Math.round(abs / 86400)) + "d";
    return diff < 0 ? "in " + label : label + " ago";
  }

  function safeTone(level) {
    switch ((level || "").toLowerCase()) {
      case "error": return "danger";
      case "warn": return "warn";
      case "info": return "info";
      default: return "muted";
    }
  }

  function formatCopy(entry) {
    if (entry.text) return entry.text;
    const lvl = (entry.level || "debug").toUpperCase();
    return `${entry.at} [${entry.node}] ${lvl} ${entry.summary} version=${entry.version || ""}`;
  }

  function initLogTail(root) {
    if (root.dataset.logInitialized === "1") return;
    root.dataset.logInitialized = "1";

    const section = root.closest("#app-logs-section") || document;
    const viewport = root.querySelector("[data-log-viewport]");
    const spacer = root.querySelector("[data-log-spacer]");
    const list = root.querySelector("[data-log-list]");
    const searchInput = root.querySelector("[data-log-search]");
    const clearBtn = root.querySelector("[data-log-clear]");
    const toggleBtn = section.querySelector("[data-log-toggle]");
    const toggleLabel = section.querySelector("[data-log-toggle-label]");
    const copyVisibleBtn = section.querySelector("[data-log-copy-visible]");
    const countEl = section.querySelector("[data-log-count]");
    const statusEl = section.querySelector("[data-log-status]");
    const serversEl = section.querySelector("[data-log-servers]");
    const emptyEl = section.querySelector("#app-logs-empty");

    if (!viewport || !spacer || !list) return;

    const maxLines = Math.max(100, Number(root.dataset.maxLines) || MAX_LINES_DEFAULT);
    const rowHeight = Math.max(20, Number(root.dataset.rowHeight) || ROW_HEIGHT_DEFAULT);
    const streamUrl = root.dataset.streamUrl || "";
    const pageBase = root.dataset.pageBase || window.location.pathname;

    const rows = [];
    const domRows = list.querySelectorAll("li.ts-log-row");
    for (const el of domRows) {
      const id = el.dataset.logId || "";
      const timeEl = el.querySelector(".ts-log-time");
      const msgEl = el.querySelector(".ts-log-msg");
      rows.push({
        id,
        kind: el.dataset.logKind || "guest",
        level: el.dataset.logLevel || "debug",
        node: el.dataset.logNode || "",
        at: el.dataset.logAt || "",
        version: el.dataset.logVersion || "",
        summary: msgEl ? msgEl.textContent || "" : "",
        text: el.dataset.logText || "",
        href: timeEl ? timeEl.getAttribute("href") || "" : "",
        selected: el.classList.contains("is-selected"),
      });
    }

    let filtered = rows;
    let paused = false;
    let query = "";
    let rafPending = false;
    let filterDirty = false;
    let source = null;
    const pending = [];

    function rebuildFilter() {
      filterDirty = false;
      const q = query.trim().toLowerCase();
      if (!q) {
        filtered = rows;
      } else {
        filtered = rows.filter((r) => (r.text || "").toLowerCase().includes(q) || (r.summary || "").toLowerCase().includes(q) || (r.node || "").toLowerCase().includes(q));
      }
    }

    function updateMeta() {
      if (countEl) {
        const suffix = query.trim() ? ` (${filtered.length.toLocaleString()} shown)` : "";
        countEl.textContent = `${rows.length.toLocaleString()} loaded (cap ${maxLines.toLocaleString()})${suffix}`;
      }
      const hasAny = filtered.length > 0;
      viewport.style.display = hasAny ? "" : "none";
      if (emptyEl) emptyEl.style.display = rows.length === 0 ? "" : "none";
    }

    function createRowEl(entry) {
      const li = document.createElement("li");
      li.className = entry.selected ? "ts-log-row is-selected" : "ts-log-row";
      li.style.height = rowHeight + "px";

      const link = document.createElement("a");
      link.className = "ts-log-time mono tabular-nums";
      link.href = entry.href || (pageBase + (pageBase.includes("?") ? "&" : "?") + "request=" + encodeURIComponent(entry.id));
      link.title = `Open entry ${entry.id} (${entry.at})`;
      link.textContent = relativeLabel(entry.at);

      const badge = document.createElement("span");
      badge.className = `ts-log-level badge badge-${safeTone(entry.level)} mono`;
      badge.textContent = (entry.level || "debug").toUpperCase();

      const node = document.createElement("span");
      node.className = "ts-log-node mono muted";
      node.textContent = entry.node;

      const msg = document.createElement("span");
      msg.className = "ts-log-msg mono";
      msg.textContent = entry.summary;

      const copy = document.createElement("button");
      copy.type = "button";
      copy.className = "ts-log-copy ts-copy-btn copy-btn";
      copy.dataset.copy = formatCopy(entry);
      copy.dataset.copyValue = formatCopy(entry);
      copy.title = "Copy line";
      copy.setAttribute("aria-label", `Copy log line ${entry.id}`);
      copy.textContent = "Copy";

      li.append(link, badge, node, msg, copy);
      return li;
    }

    function flushPending() {
      if (pending.length === 0) return;
      const batch = pending.splice(0, pending.length);
      batch.reverse();
      const merged = batch.length >= maxLines ? batch.slice(0, maxLines) : batch.concat(rows).slice(0, maxLines);
      rows.length = 0;
      for (let i = 0; i < merged.length; i++) {
        rows.push(merged[i]);
      }
      filterDirty = true;
    }

    function renderWindow() {
      rafPending = false;
      flushPending();
      if (filterDirty) {
        rebuildFilter();
      }
      const total = filtered.length;
      const totalHeight = total * rowHeight;
      spacer.style.height = totalHeight + "px";
      const scrollTop = viewport.scrollTop;
      const viewHeight = viewport.clientHeight || 560;
      const start = Math.max(0, Math.floor(scrollTop / rowHeight) - OVERSCAN);
      const end = Math.min(total, Math.ceil((scrollTop + viewHeight) / rowHeight) + OVERSCAN);

      list.style.transform = `translateY(${start * rowHeight}px)`;
      const frag = document.createDocumentFragment();
      for (let i = start; i < end; i++) {
        frag.appendChild(createRowEl(filtered[i]));
      }
      list.replaceChildren(frag);
      updateMeta();
    }

    function scheduleRender() {
      if (rafPending) return;
      rafPending = true;
      window.requestAnimationFrame(renderWindow);
    }

    function setStatus(text) {
      if (statusEl) statusEl.textContent = text;
    }

    function appendEntry(raw) {
      if (paused) return;
      const id = raw.id || `${raw.node || ""}:${raw.sequence || ""}`;
      const entry = {
        id,
        kind: raw.kind || "guest",
        level: raw.level || "debug",
        node: raw.node || "",
        at: raw.at || new Date().toISOString(),
        version: raw.version || "",
        summary: raw.summary || raw.message || "",
        text: raw.text || "",
        href: `${pageBase}${pageBase.includes("?") ? "&" : "?"}request=${encodeURIComponent(id)}`,
        selected: false,
      };
      entry.text = formatCopy(entry);
      pending.push(entry);
      if (pending.length > maxLines) {
        pending.splice(0, pending.length - maxLines);
      }
      scheduleRender();
    }

    function connect() {
      if (!streamUrl || typeof window.EventSource !== "function" || source) return;
      source = new window.EventSource(streamUrl);
      source.onopen = () => setStatus("Live tail connected");
      source.addEventListener("servers", (evt) => {
        try {
          const data = JSON.parse(evt.data);
          if (serversEl && Array.isArray(data.servers)) {
            const frag = document.createDocumentFragment();
            for (const server of data.servers) {
              const span = document.createElement("span");
              span.className = "badge badge-muted mono";
              span.textContent = String(server);
              frag.appendChild(span);
            }
            if (data.servers.length === 0) {
              const empty = document.createElement("span");
              empty.className = "muted";
              empty.textContent = "No servers answered.";
              frag.appendChild(empty);
            }
            serversEl.replaceChildren(frag);
          }
        } catch {
        }
      });
      source.addEventListener("log", (evt) => {
        try {
          appendEntry(JSON.parse(evt.data));
        } catch {
        }
      });
      source.addEventListener("gap", (evt) => {
        try {
          const data = JSON.parse(evt.data);
          setStatus(`Skipped ${data.missed} entries on ${data.node}`);
        } catch {
        }
      });
      source.addEventListener("error", () => {
        if (!paused) setStatus("Stream disconnected");
      });
    }

    function disconnect() {
      if (source) {
        source.close();
        source = null;
      }
    }

    viewport.classList.add("is-virtual");
    viewport.addEventListener("scroll", scheduleRender, { passive: true });
    window.addEventListener("resize", scheduleRender, { passive: true });

    if (searchInput) {
      searchInput.addEventListener("input", () => {
        query = searchInput.value || "";
        rebuildFilter();
        viewport.scrollTop = 0;
        scheduleRender();
      });
    }

    if (clearBtn) {
      clearBtn.addEventListener("click", () => {
        rows.length = 0;
        rebuildFilter();
        scheduleRender();
      });
    }

    if (toggleBtn) {
      toggleBtn.addEventListener("click", () => {
        paused = !paused;
        toggleBtn.setAttribute("aria-pressed", paused ? "true" : "false");
        if (toggleLabel) toggleLabel.textContent = paused ? "Resume tail" : "Pause tail";
        if (paused) {
          disconnect();
          setStatus("Paused");
        } else {
          setStatus("Connecting…");
          connect();
        }
      });
    }

    if (copyVisibleBtn) {
      copyVisibleBtn.addEventListener("click", () => {
        flushPending();
        if (filterDirty) rebuildFilter();
        const text = filtered.slice(0, maxLines).map(formatCopy).join("\n");
        if (navigator.clipboard && navigator.clipboard.writeText) {
          navigator.clipboard.writeText(text).then(() => setStatus("Copied loaded lines"), () => setStatus("Copy failed"));
        }
      });
    }

    renderWindow();
    connect();

    const observer = new MutationObserver(() => {
      if (!document.body.contains(root)) {
        disconnect();
        observer.disconnect();
      }
    });
    observer.observe(document.body, { childList: true, subtree: true });
  }

  function scan() {
    document.querySelectorAll("[data-log-tail]").forEach(initLogTail);
  }

  if (document.readyState === "loading") {
    document.addEventListener("DOMContentLoaded", scan, { once: true });
  } else {
    scan();
  }

  const pageObserver = new MutationObserver(scan);
  pageObserver.observe(document.documentElement, { childList: true, subtree: true });
})();
