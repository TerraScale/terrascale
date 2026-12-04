using TerraScale.Endpoints;

namespace TerraScale.Server.Features.Dashboard;

public sealed class DashboardEndpoint(ServerConfig config) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/");
        AllowAnonymous();
        Tags("Dashboard");
        Produces(StatusCodes.Status200OK);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var html = BuildHtml(config.Region, config.Node);
        return ValueTask.FromResult(Results.Content(html, "text/html; charset=utf-8"));
    }

    private static string BuildHtml(string region, string node) => $$"""
        <!doctype html>
        <html lang="en">
        <head>
          <meta charset="utf-8" />
          <meta name="viewport" content="width=device-width, initial-scale=1" />
          <title>TerraScale</title>
          <link rel="icon" type="image/svg+xml" href="/assets/icon.svg" />
          <style>
            :root { color-scheme: dark; --bg: #090b10; --panel: #111520; --border: #202738; --text: #eef2ff; --muted: #8b95b0; --accent: #3b82f6; --danger: #ef4444; --ok: #22c55e; }
            * { box-sizing: border-box; }
            body { margin: 0; font-family: ui-sans-serif, system-ui, -apple-system, sans-serif; background: var(--bg); color: var(--text); }
            header { display: flex; align-items: center; justify-content: space-between; padding: 14px 24px; border-bottom: 1px solid var(--border); background: var(--panel); }
            header img { height: 26px; }
            nav { display: flex; gap: 16px; align-items: center; font-size: 14px; }
            a { color: var(--muted); text-decoration: none; }
            a:hover { color: var(--text); }
            main { max-width: 1120px; margin: 28px auto; padding: 0 20px; display: grid; gap: 20px; }
            .grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(300px, 1fr)); gap: 16px; }
            .card { background: var(--panel); border: 1px solid var(--border); border-radius: 10px; padding: 18px; }
            h1, h2, h3 { margin: 0 0 12px; font-weight: 600; }
            h2 { font-size: 16px; }
            label { display: block; font-size: 12px; color: var(--muted); margin-bottom: 4px; }
            input, select, textarea { width: 100%; background: #0b0e16; color: var(--text); border: 1px solid var(--border); border-radius: 6px; padding: 8px 10px; font-size: 14px; margin-bottom: 10px; font-family: inherit; }
            textarea { font-family: ui-monospace, SFMono-Regular, monospace; min-height: 92px; }
            button { background: var(--accent); color: #fff; border: 0; border-radius: 6px; padding: 8px 14px; font-size: 14px; font-weight: 500; cursor: pointer; }
            button.ghost { background: transparent; border: 1px solid var(--border); color: var(--text); }
            button.danger { background: var(--danger); }
            .row { display: flex; gap: 8px; align-items: center; flex-wrap: wrap; }
            .pill { font-size: 12px; padding: 2px 8px; border-radius: 999px; border: 1px solid var(--border); color: var(--muted); }
            .pill.ok { color: var(--ok); border-color: rgba(34,197,94,.35); }
            pre { background: #07090e; border: 1px solid var(--border); border-radius: 8px; padding: 12px; overflow: auto; font-size: 12px; margin: 10px 0 0; }
            .list { display: grid; gap: 8px; margin-top: 10px; }
            .item { display: flex; justify-content: space-between; align-items: center; padding: 10px 12px; background: #0b0e16; border: 1px solid var(--border); border-radius: 8px; cursor: pointer; }
            .item.active { border-color: var(--accent); }
            .hidden { display: none; }
            .err { color: var(--danger); font-size: 13px; margin-top: 6px; }
          </style>
        </head>
        <body>
          <header>
            <div class="row">
              <img src="/assets/logo.svg" alt="TerraScale" />
              <span class="pill ok">{{region}} · {{node}}</span>
            </div>
            <nav>
              <a href="/docs">API Reference</a>
              <a href="/discovery">Discovery</a>
              <button id="logoutBtn" class="ghost hidden">Sign out</button>
            </nav>
          </header>

          <main>
            <section id="authView" class="grid">
              <div class="card">
                <h2>Sign in</h2>
                <label for="loginEmail">Email</label>
                <input id="loginEmail" type="email" autocomplete="username" />
                <label for="loginPass">Password</label>
                <input id="loginPass" type="password" autocomplete="current-password" />
                <button id="loginBtn">Sign in</button>
                <div id="loginErr" class="err"></div>
              </div>
              <div class="card">
                <h2>Create account</h2>
                <label for="regName">Name</label>
                <input id="regName" type="text" />
                <label for="regEmail">Email</label>
                <input id="regEmail" type="email" />
                <label for="regPass">Password</label>
                <input id="regPass" type="password" />
                <button id="regBtn">Create account</button>
                <div id="regErr" class="err"></div>
              </div>
            </section>

            <section id="appView" class="hidden">
              <div class="grid">
                <div class="card">
                  <h2>Projects</h2>
                  <div class="row">
                    <input id="projectName" placeholder="my_app" style="margin:0;flex:1" />
                    <button id="createProjectBtn">Create</button>
                  </div>
                  <div id="projectsList" class="list"></div>
                </div>

                <div class="card">
                  <h2>Databases</h2>
                  <div class="row">
                    <input id="dbName" placeholder="main" style="margin:0;flex:1" />
                    <button id="createDbBtn">Create</button>
                  </div>
                  <div id="dbsList" class="list"></div>
                </div>

                <div class="card">
                  <h2>Collections</h2>
                  <div class="row">
                    <input id="colName" placeholder="users" style="margin:0;flex:1" />
                    <select id="colMode" style="margin:0;width:130px">
                      <option value="Schemaless">Schemaless</option>
                      <option value="Schema">Schema</option>
                      <option value="Hybrid">Hybrid</option>
                    </select>
                    <button id="createColBtn">Create</button>
                  </div>
                  <div id="colsList" class="list"></div>
                </div>
              </div>

              <div class="grid">
                <div class="card">
                  <h2>Insert Document</h2>
                  <textarea id="docPayload">{"title":"Hello TerraScale","published":true}</textarea>
                  <button id="insertDocBtn">Insert</button>
                  <div id="docErr" class="err"></div>
                  <pre id="docsOutput">[]</pre>
                </div>

                <div class="card">
                  <h2>API Keys &amp; Buckets</h2>
                  <div class="row">
                    <input id="keyName" placeholder="backend-sdk" style="margin:0;flex:1" />
                    <button id="createKeyBtn">Create Key</button>
                  </div>
                  <pre id="keyOutput" class="hidden"></pre>
                  <div id="keysList" class="list"></div>
                </div>
              </div>
            </section>
          </main>

          <script>
            const state = { project: null, db: null, col: null };
            const $ = (id) => document.getElementById(id);

            async function api(path, opts = {}) {
              const res = await fetch(path, {
                credentials: 'same-origin',
                headers: { 'Content-Type': 'application/json', ...(opts.headers || {}) },
                ...opts,
              });
              const body = await res.json().catch(() => ({}));
              if (!res.ok) throw new Error(body.message || res.statusText);
              return body;
            }

            async function boot() {
              try {
                await api('/auth/me');
                $('authView').classList.add('hidden');
                $('appView').classList.remove('hidden');
                $('logoutBtn').classList.remove('hidden');
                await loadProjects();
              } catch {
                $('authView').classList.remove('hidden');
                $('appView').classList.add('hidden');
                $('logoutBtn').classList.add('hidden');
              }
            }

            async function loadProjects() {
              const { items } = await api('/projects');
              const el = $('projectsList');
              el.innerHTML = '';
              items.forEach((p) => {
                const div = document.createElement('div');
                div.className = 'item' + (state.project?.id === p.id ? ' active' : '');
                div.textContent = p.name;
                div.onclick = async () => { state.project = p; state.db = null; state.col = null; await loadProjects(); await loadDbs(); await loadKeys(); };
                el.appendChild(div);
              });
              if (!state.project && items.length) {
                state.project = items[0];
                await loadProjects();
                await loadDbs();
                await loadKeys();
              }
            }

            async function loadDbs() {
              if (!state.project) return;
              const { items } = await api(`/projects/${state.project.id}/databases`);
              const el = $('dbsList');
              el.innerHTML = '';
              items.forEach((d) => {
                const div = document.createElement('div');
                div.className = 'item' + (state.db?.name === d.name ? ' active' : '');
                div.textContent = d.name;
                div.onclick = async () => { state.db = d; state.col = null; await loadDbs(); await loadCols(); };
                el.appendChild(div);
              });
            }

            async function loadCols() {
              if (!state.project || !state.db) return;
              const { items } = await api(`/projects/${state.project.id}/databases/${state.db.name}/collections`);
              const el = $('colsList');
              el.innerHTML = '';
              items.forEach((c) => {
                const div = document.createElement('div');
                div.className = 'item' + (state.col?.name === c.name ? ' active' : '');
                div.innerHTML = `<span>${c.name}</span><span class="pill">${c.mode}</span>`;
                div.onclick = async () => { state.col = c; await loadCols(); await loadDocs(); };
                el.appendChild(div);
              });
            }

            async function loadDocs() {
              if (!state.project || !state.db || !state.col) return;
              const res = await api(`/projects/${state.project.id}/databases/${state.db.name}/collections/${state.col.name}/query`, {
                method: 'POST',
                body: JSON.stringify({ limit: 50 }),
              });
              $('docsOutput').textContent = JSON.stringify(res.items, null, 2);
            }

            async function loadKeys() {
              if (!state.project) return;
              const { items } = await api(`/projects/${state.project.id}/keys`);
              const el = $('keysList');
              el.innerHTML = '';
              items.forEach((k) => {
                const div = document.createElement('div');
                div.className = 'item';
                div.innerHTML = `<span>${k.name}</span><span class="pill">${k.prefix}...</span>`;
                el.appendChild(div);
              });
            }

            $('loginBtn').onclick = async () => {
              $('loginErr').textContent = '';
              try {
                await api('/auth/login', { method: 'POST', body: JSON.stringify({ email: $('loginEmail').value, password: $('loginPass').value }) });
                await boot();
              } catch (e) { $('loginErr').textContent = e.message; }
            };

            $('regBtn').onclick = async () => {
              $('regErr').textContent = '';
              try {
                await api('/auth/register', { method: 'POST', body: JSON.stringify({ name: $('regName').value, email: $('regEmail').value, password: $('regPass').value }) });
                await boot();
              } catch (e) { $('regErr').textContent = e.message; }
            };

            $('logoutBtn').onclick = async () => {
              await api('/auth/logout', { method: 'POST' });
              await boot();
            };

            $('createProjectBtn').onclick = async () => {
              const name = $('projectName').value.trim();
              if (!name) return;
              await api('/projects', { method: 'POST', body: JSON.stringify({ name }) });
              $('projectName').value = '';
              await loadProjects();
            };

            $('createDbBtn').onclick = async () => {
              if (!state.project) return;
              const name = $('dbName').value.trim();
              if (!name) return;
              await api(`/projects/${state.project.id}/databases`, { method: 'POST', body: JSON.stringify({ name }) });
              $('dbName').value = '';
              await loadDbs();
            };

            $('createColBtn').onclick = async () => {
              if (!state.project || !state.db) return;
              const name = $('colName').value.trim();
              if (!name) return;
              await api(`/projects/${state.project.id}/databases/${state.db.name}/collections`, {
                method: 'POST',
                body: JSON.stringify({ name, mode: $('colMode').value }),
              });
              $('colName').value = '';
              await loadCols();
            };

            $('insertDocBtn').onclick = async () => {
              $('docErr').textContent = '';
              if (!state.project || !state.db || !state.col) return;
              try {
                const payload = JSON.parse($('docPayload').value);
                await api(`/projects/${state.project.id}/databases/${state.db.name}/collections/${state.col.name}/documents`, {
                  method: 'POST',
                  body: JSON.stringify(payload),
                });
                await loadDocs();
              } catch (e) { $('docErr').textContent = e.message; }
            };

            $('createKeyBtn').onclick = async () => {
              if (!state.project) return;
              const name = $('keyName').value.trim();
              if (!name) return;
              const created = await api(`/projects/${state.project.id}/keys`, { method: 'POST', body: JSON.stringify({ name }) });
              $('keyOutput').textContent = `Secret (shown once): ${created.secret}`;
              $('keyOutput').classList.remove('hidden');
              $('keyName').value = '';
              await loadKeys();
            };

            boot();
          </script>
        </body>
        </html>
        """;
}
