(function () {
  const customers = {
    cus_91: "Ada Lovelace",
    cus_42: "Grace Hopper",
    cus_18: "Alan Turing"
  };

  const datasets = {
    orders_prod: {
      collection: "orders",
      region: "gru",
      mode: "Hybrid",
      bookmarkSeq: 48219,
      guarantees: [
        "Every order references an existing customer.",
        "Include the customer in the same query as the order.",
        "The total must be a number and the status must be text.",
        "Extra fields like note stay part of the document."
      ],
      rows: [
        { id: "ord_8841", customer_id: "cus_91", total: 249.0, status: "paid", note: "express air" },
        { id: "ord_8837", customer_id: "cus_42", total: 520.0, status: "paid", note: "enterprise renewal" },
        { id: "ord_8829", customer_id: "cus_91", total: 140.0, status: "shipped", note: "standard" },
        { id: "ord_8814", customer_id: "cus_18", total: 310.0, status: "paid", note: "priority courier" }
      ]
    },
    billing_ledger: {
      collection: "invoices",
      region: "sjc",
      mode: "Schema",
      bookmarkSeq: 19402,
      guarantees: [
        "Invoices accept only declared fields.",
        "Each invoice must reference an existing customer.",
        "A customer with invoices cannot be deleted.",
        "Status must be paid, open or shipped."
      ],
      rows: [
        { id: "inv_4091", customer_id: "cus_42", total: 890.0, status: "paid", note: "pro annual" },
        { id: "inv_4088", customer_id: "cus_18", total: 199.0, status: "paid", note: "starter plan" },
        { id: "inv_4082", customer_id: "cus_91", total: 450.0, status: "open", note: "usage overage" }
      ]
    },
    events_log: {
      collection: "events",
      region: "fra",
      mode: "Schemaless",
      bookmarkSeq: 91044,
      guarantees: [
        "Events can have different fields in the same collection.",
        "No field definitions are required before the first write.",
        "A customer ID here is a plain value, so no matching customer is required.",
        "Filter and search the JSON fields you store."
      ],
      rows: [
        { id: "evt_9912", customer_id: "cus_18", total: 215.0, status: "paid", note: "webhook.delivered" },
        { id: "evt_9908", customer_id: "cus_91", total: 95.0, status: "open", note: "bucket.uploaded" },
        { id: "evt_9901", customer_id: "cus_42", total: 640.0, status: "paid", note: "db.rehydrated" }
      ]
    }
  };

  function escapeHtml(value) {
    return String(value)
      .replace(/&/g, "&amp;")
      .replace(/</g, "&lt;")
      .replace(/>/g, "&gt;")
      .replace(/"/g, "&quot;");
  }

  function initDemo() {
    const root = document.querySelector("[data-ts-demo]");
    if (!root) return;

    let activeDb = "orders_prod";
    let activeRegion = "gru";
    let activeFilter = "all";
    let includeCustomer = true;
    let searchTerm = "";
    let nextIdCounter = 8845;

    const dbNameEl = root.querySelector("[data-demo-db-name]");
    const bookmarkEl = root.querySelector("[data-demo-bookmark]");
    const routeEl = root.querySelector("[data-demo-route]");
    const queryPreviewEl = root.querySelector("[data-demo-query-preview] code");
    const theadEl = root.querySelector("[data-demo-thead]");
    const tbodyEl = root.querySelector("[data-demo-tbody]");
    const streamEl = root.querySelector("[data-demo-stream]");
    const definitionEl = root.querySelector("[data-demo-definition] code");
    const guaranteesEl = root.querySelector("[data-demo-guarantees]");
    const outcomeEl = root.querySelector("[data-demo-outcome]");
    const searchInput = root.querySelector("[data-demo-search]");
    const insertForm = root.querySelector("[data-demo-insert-form]");

    function pushStream(message, tone) {
      if (!streamEl) return;
      const li = document.createElement("li");
      li.className = "ts-demo__event is-fresh";
      const dotClass = tone === "error" ? "ts-demo__dot is-error" : "ts-demo__dot";
      li.innerHTML = '<span class="' + dotClass + '" aria-hidden="true"></span><span>' + escapeHtml(message) + "</span>";
      streamEl.prepend(li);
      while (streamEl.children.length > 4) {
        streamEl.removeChild(streamEl.lastElementChild);
      }
    }

    function updateBookmark() {
      const ds = datasets[activeDb];
      if (bookmarkEl) {
        bookmarkEl.textContent = "bookmark: " + activeRegion + ":" + ds.bookmarkSeq;
      }
      if (routeEl) {
        routeEl.textContent = activeRegion === ds.region ? "Local read" : "Replicated read";
      }
    }

    function buildQueryCode() {
      const ds = datasets[activeDb];
      const parts = ['db.collection("' + ds.collection + '").query()'];
      if (activeFilter === "paid") {
        parts.push('.where("status", "eq", "paid")');
      } else if (activeFilter === "high") {
        parts.push('.where("total", "gte", 200)');
      }
      if (searchTerm.trim().length > 0) {
        parts.push('.search(' + JSON.stringify(searchTerm.trim()) + ')');
      }
      if (includeCustomer && ds.mode !== "Schemaless") {
        parts.push('.include("customer")');
      }
      parts.push('.sort("created_at", "desc").limit(25)');
      return parts.join("");
    }

    function renderTable() {
      const ds = datasets[activeDb];
      if (dbNameEl) dbNameEl.textContent = activeDb;
      if (queryPreviewEl) queryPreviewEl.textContent = buildQueryCode();

      if (theadEl) {
        theadEl.innerHTML = includeCustomer && ds.mode !== "Schemaless"
          ? "<th>id</th><th>customer_id</th><th>customer</th><th>total</th><th>status</th>"
          : "<th>id</th><th>customer_id</th><th>total</th><th>status</th>" +
            (ds.mode === "Schema" ? "" : "<th>note</th>");
      }

      const q = searchTerm.trim().toLowerCase();
      const filtered = ds.rows.filter(function (row) {
        if (activeFilter === "paid" && row.status !== "paid") return false;
        if (activeFilter === "high" && row.total < 200) return false;
        if (q.length > 0) {
          const customerName = (customers[row.customer_id] || "").toLowerCase();
          const haystack = (row.id + " " + row.customer_id + " " + customerName + " " + row.status + " " + (ds.mode === "Schema" ? "" : row.note || "")).toLowerCase();
          if (haystack.indexOf(q) === -1) return false;
        }
        return true;
      });

      if (!tbodyEl) return;
      if (filtered.length === 0) {
        tbodyEl.innerHTML = '<tr><td colspan="5" class="ts-demo__empty">No documents match the current search and filters.</td></tr>';
        return;
      }

      tbodyEl.innerHTML = filtered.slice(0, 25).map(function (row) {
        const statusClass = row.status === "paid" ? "is-paid" : "is-open";
        const rowClass = row.fresh ? ' class="is-new"' : "";
        if (includeCustomer && ds.mode !== "Schemaless") {
          return (
            "<tr" + rowClass + ">" +
            '<td class="mono">' + escapeHtml(row.id) + "</td>" +
            '<td class="mono">' + escapeHtml(row.customer_id) + "</td>" +
            "<td>" + escapeHtml(customers[row.customer_id] || "Unknown") + "</td>" +
            '<td class="mono">' + row.total.toFixed(2) + "</td>" +
            '<td><span class="ts-demo__status ' + statusClass + '">' + escapeHtml(row.status) + "</span></td>" +
            "</tr>"
          );
        }
        return (
          "<tr" + rowClass + ">" +
          '<td class="mono">' + escapeHtml(row.id) + "</td>" +
          '<td class="mono">' + escapeHtml(row.customer_id) + "</td>" +
          '<td class="mono">' + row.total.toFixed(2) + "</td>" +
          '<td><span class="ts-demo__status ' + statusClass + '">' + escapeHtml(row.status) + "</span></td>" +
          (ds.mode === "Schema" ? "" : '<td class="mono ts-muted">' + escapeHtml(row.note || "—") + "</td>") +
          "</tr>"
        );
      }).join("");
    }

    function renderSchema() {
      const ds = datasets[activeDb];
      if (definitionEl) {
        const definition = { name: ds.collection, mode: ds.mode };
        if (ds.mode !== "Schemaless") {
          const status = { name: "status", type: "Text", required: true };
          if (ds.mode === "Schema") status.allowedValues = ["paid", "open", "shipped"];
          definition.fields = [
            { name: "customer_id", type: "Ref", refCollection: "customers", required: true, onDelete: "Restrict" },
            { name: "total", type: "Real", required: true },
            status
          ];
        }
        definitionEl.textContent = JSON.stringify(definition, null, 2);
      }
      if (guaranteesEl) {
        guaranteesEl.innerHTML = ds.guarantees.map(function (item) {
          return "<li>" + escapeHtml(item) + "</li>";
        }).join("");
      }
    }

    function setView(view) {
      root.querySelectorAll("[data-demo-view]").forEach(function (btn) {
        const on = btn.getAttribute("data-demo-view") === view;
        btn.classList.toggle("is-active", on);
        btn.setAttribute("aria-selected", on ? "true" : "false");
        btn.tabIndex = on ? 0 : -1;
      });
      root.querySelectorAll("[data-demo-panel]").forEach(function (panel) {
        panel.hidden = panel.getAttribute("data-demo-panel") !== view;
      });
    }

    root.querySelectorAll("[data-demo-db]").forEach(function (btn) {
      btn.addEventListener("click", function () {
        const nextDb = btn.getAttribute("data-demo-db");
        if (!nextDb || !datasets[nextDb]) return;
        activeDb = nextDb;
        const ds = datasets[nextDb];
        activeRegion = ds.region;
        const untyped = ds.mode === "Schemaless";
        includeBtn.hidden = untyped;
        root.querySelector("[data-demo-note]").hidden = ds.mode === "Schema";
        root.querySelector("[data-demo-reference]").hidden = untyped;
        root.querySelector("[data-demo-hint]").hidden = untyped;
        insertForm.elements.customer_id.querySelector('[value="cus_999"]').textContent =
          untyped ? "cus_999" : "cus_999 (Missing customer)";
        outcomeEl.className = "ts-demo__outcome";
        outcomeEl.textContent = "Insert a sample document, then open Query to see the new document.";
        root.querySelectorAll("[data-demo-db]").forEach(function (b) {
          const on = b.getAttribute("data-demo-db") === activeDb;
          b.classList.toggle("is-active", on);
          b.setAttribute("aria-pressed", on ? "true" : "false");
        });
        root.querySelectorAll("[data-demo-region]").forEach(function (b) {
          const on = b.getAttribute("data-demo-region") === activeRegion;
          b.classList.toggle("is-active", on);
          b.setAttribute("aria-pressed", on ? "true" : "false");
        });
        updateBookmark();
        renderTable();
        renderSchema();
        pushStream("Switched to " + activeDb + " (" + datasets[activeDb].mode + ")", "ok");
      });
    });

    root.querySelectorAll("[data-demo-region]").forEach(function (btn) {
      btn.addEventListener("click", function () {
        const nextRegion = btn.getAttribute("data-demo-region");
        if (!nextRegion) return;
        activeRegion = nextRegion;
        root.querySelectorAll("[data-demo-region]").forEach(function (b) {
          const on = b.getAttribute("data-demo-region") === activeRegion;
          b.classList.toggle("is-active", on);
          b.setAttribute("aria-pressed", on ? "true" : "false");
        });
        updateBookmark();
        pushStream("Routed read to " + activeRegion + " with bookmark", "ok");
      });
    });

    const views = [...root.querySelectorAll("[data-demo-view]")];
    views.forEach(function (btn, index) {
      btn.addEventListener("keydown", function (event) {
        const next = { ArrowLeft: index - 1, ArrowRight: index + 1, Home: 0, End: views.length - 1 }[event.key];
        if (next === undefined) return;
        event.preventDefault();
        const tab = views[(next + views.length) % views.length];
        tab.click();
        tab.focus();
      });
      btn.addEventListener("click", function () {
        setView(btn.getAttribute("data-demo-view") || "query");
      });
    });

    root.querySelectorAll("[data-demo-filter]").forEach(function (btn) {
      btn.addEventListener("click", function () {
        activeFilter = btn.getAttribute("data-demo-filter") || "all";
        root.querySelectorAll("[data-demo-filter]").forEach(function (b) {
          const on = b.getAttribute("data-demo-filter") === activeFilter;
          b.classList.toggle("is-active", on);
          b.setAttribute("aria-pressed", on ? "true" : "false");
        });
        renderTable();
      });
    });

    const includeBtn = root.querySelector("[data-demo-include]");
    if (includeBtn) {
      includeBtn.classList.add("is-active");
      includeBtn.addEventListener("click", function () {
        includeCustomer = !includeCustomer;
        includeBtn.classList.toggle("is-active", includeCustomer);
        includeBtn.setAttribute("aria-pressed", includeCustomer ? "true" : "false");
        renderTable();
      });
    }

    if (searchInput) {
      searchInput.addEventListener("input", function () {
        searchTerm = searchInput.value || "";
        renderTable();
      });
    }

    if (insertForm) {
      insertForm.addEventListener("submit", function (event) {
        event.preventDefault();
        const data = new FormData(insertForm);
        const customerId = String(data.get("customer_id") || "");
        const total = Number(data.get("total") || 0);
        const status = String(data.get("status") || "paid");
        const note = String(data.get("note") || "").trim();
        const ds = datasets[activeDb];

        if (ds.mode !== "Schemaless" && !customers[customerId]) {
          if (outcomeEl) {
            outcomeEl.className = "ts-demo__outcome is-error";
            outcomeEl.innerHTML =
              '<span class="ts-demo__outcome-tag mono">409 foreign_key_violation</span>' +
              "<span>Insert rejected: customer_id '" + escapeHtml(customerId) + "' does not match a customer.</span>";
          }
          pushStream("Missing customer (" + customerId + ")", "error");
          return;
        }

        const prefix = activeDb === "billing_ledger" ? "inv_" : activeDb === "events_log" ? "evt_" : "ord_";
        const newId = prefix + String(nextIdCounter++);
        ds.rows.forEach(function (r) { r.fresh = false; });
        ds.rows.unshift({
          id: newId,
          customer_id: customerId,
          total: isFinite(total) && total > 0 ? total : 100,
          status: status,
          note: ds.mode === "Schema" ? "" : note,
          fresh: true
        });
        ds.bookmarkSeq += 1;
        updateBookmark();
        renderTable();

        if (outcomeEl) {
          outcomeEl.className = "ts-demo__outcome is-ok";
          outcomeEl.innerHTML =
            '<span class="ts-demo__outcome-tag mono">201 COMMITTED</span>' +
            "<span>Inserted " + escapeHtml(newId) + " · bookmark " + escapeHtml(activeRegion + ":" + ds.bookmarkSeq) + " · sample event added.</span>";
        }
        pushStream("Committed " + newId + " · pushed SSE diff", "ok");
      });
    }

    updateBookmark();
    renderTable();
    renderSchema();
  }

  function initInspector() {
    const container = document.querySelector("[data-ts-inspector]");
    if (!container) return;
    const tabs = Array.prototype.slice.call(container.querySelectorAll("[data-inspect]"));
    const panes = Array.prototype.slice.call(container.querySelectorAll("[data-inspect-pane]"));

    function activate(key) {
      tabs.forEach(function (tab) {
        const on = tab.getAttribute("data-inspect") === key;
        tab.classList.toggle("is-active", on);
        tab.setAttribute("aria-selected", on ? "true" : "false");
      });
      panes.forEach(function (pane) {
        pane.hidden = pane.getAttribute("data-inspect-pane") !== key;
      });
    }

    tabs.forEach(function (tab) {
      tab.addEventListener("click", function () {
        activate(tab.getAttribute("data-inspect") || "engine");
      });
    });
  }

  function initDiagramToggle() {
    const toggle = document.querySelector("[data-diagram-toggle]");
    const diagram = document.querySelector("[data-diagram-root]");
    if (!toggle || !diagram) return;

    toggle.addEventListener("click", function () {
      const paused = diagram.classList.toggle("is-paused");
      toggle.setAttribute("aria-pressed", paused ? "true" : "false");
      toggle.textContent = paused ? "Resume motion" : "Pause motion";
    });
  }

  function initHeroMap() {
    const hero = document.querySelector("[data-ts-hero]");
    if (!hero) return;

    const stage = hero.querySelector(".ts-region-stage");
    const pins = Array.prototype.slice.call(hero.querySelectorAll(".ts-region-pin"));
    if (!stage || !pins.length) return;

    const points = pins.map(function (pin) {
      return {
        code: (pin.value || "").toLowerCase(),
        x: parseFloat(pin.style.left) * 11.9,
        y: parseFloat(pin.style.top) * 6.0
      };
    }).filter(function (p) {
      return p.code && isFinite(p.x) && isFinite(p.y);
    });

    const ns = "http://www.w3.org/2000/svg";
    const svg = document.createElementNS(ns, "svg");
    svg.setAttribute("class", "ts-hero-mesh");
    svg.setAttribute("viewBox", "0 0 1190 600");
    svg.setAttribute("aria-hidden", "true");

    const cxAll = points.reduce(function (sum, p) { return sum + p.x; }, 0) / points.length;
    const cyAll = points.reduce(function (sum, p) { return sum + p.y; }, 0) / points.length;

    const links = [];
    for (let i = 0; i < points.length; i++) {
      for (let j = i + 1; j < points.length; j++) {
        const a = points[i];
        const b = points[j];
        const mx = (a.x + b.x) / 2;
        const my = (a.y + b.y) / 2;
        const dx = b.x - a.x;
        const dy = b.y - a.y;
        const dist = Math.hypot(dx, dy) || 1;
        const nx = -dy / dist;
        const ny = dx / dist;
        const sign = nx * (mx - cxAll) + ny * (my - cyAll) >= 0 ? 1 : -1;
        const lift = Math.min(dist * 0.24, 110);
        const cpx = mx + nx * sign * lift;
        const cpy = my + ny * sign * lift;

        const dForward = "M " + a.x.toFixed(1) + " " + a.y.toFixed(1) + " Q " + cpx.toFixed(1) + " " + cpy.toFixed(1) + " " + b.x.toFixed(1) + " " + b.y.toFixed(1);
        const dReverse = "M " + b.x.toFixed(1) + " " + b.y.toFixed(1) + " Q " + cpx.toFixed(1) + " " + cpy.toFixed(1) + " " + a.x.toFixed(1) + " " + a.y.toFixed(1);

        const arc = document.createElementNS(ns, "path");
        arc.setAttribute("class", "ts-hero-mesh__arc");
        arc.setAttribute("d", dForward);
        arc.dataset.route = [a.code, b.code].join("-");
        svg.appendChild(arc);

        const pulse = document.createElementNS(ns, "path");
        pulse.setAttribute("class", "ts-hero-mesh__pulse");
        pulse.setAttribute("pathLength", "100");
        pulse.setAttribute("d", dForward);
        pulse.style.setProperty("--pulse-delay", (-links.length * 1.05) + "s");
        svg.appendChild(pulse);

        links.push({
          a: a.code,
          b: b.code,
          dForward: dForward,
          dReverse: dReverse,
          arc: arc,
          pulse: pulse
        });
      }
    }

    const reticles = {};
    points.forEach(function (p) {
      const circle = document.createElementNS(ns, "circle");
      circle.setAttribute("class", "ts-hero-mesh__reticle");
      circle.setAttribute("cx", p.x.toFixed(1));
      circle.setAttribute("cy", p.y.toFixed(1));
      circle.setAttribute("r", "18");
      svg.appendChild(circle);
      reticles[p.code] = circle;
    });

    const art = stage.querySelector(".ts-region-art");
    if (art && art.nextSibling) {
      stage.insertBefore(svg, art.nextSibling);
    } else {
      stage.prepend(svg);
    }

    function selectRegion(code) {
      for (const link of links) {
        link.arc.classList.toggle("is-active", link.a === code || link.b === code);
        link.pulse.setAttribute("d", link.b === code ? link.dReverse : link.dForward);
      }
      for (const pin of pins) {
        pin.setAttribute("aria-pressed", String(pin.value === code));
        reticles[pin.value].classList.toggle("is-active", pin.value === code);
      }
    }

    pins.forEach((pin, index) => {
      pin.addEventListener("click", () => selectRegion(pin.value));
      pin.addEventListener("keydown", event => {
        const next = { ArrowUp: index - 1, ArrowLeft: index - 1, ArrowDown: index + 1, ArrowRight: index + 1, Home: 0, End: pins.length - 1 }[event.key];
        if (next === undefined) return;
        event.preventDefault();
        const target = pins[(next + pins.length) % pins.length];
        target.focus();
        target.click();
      });
    });

    selectRegion(pins[0].value);
  }

  function boot() {
    initHeroMap();
    initDemo();
    initInspector();
    initDiagramToggle();
  }

  if (document.readyState === "loading") {
    document.addEventListener("DOMContentLoaded", boot);
  } else {
    boot();
  }
})();
