#!/usr/bin/env node

import { spawn } from 'node:child_process';
import { createHash, randomBytes } from 'node:crypto';
import { existsSync, mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { createServer } from 'node:net';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { setTimeout as sleep } from 'node:timers/promises';

const REPO_ROOT = resolve(dirname(fileURLToPath(import.meta.url)), '..');
const RELEASE_DLL = join(REPO_ROOT, 'src/TerraScale.Server/bin/Release/net11.0/terrascale.dll');
const SERVER_PROJECT = join(REPO_ROOT, 'src/TerraScale.Server/TerraScale.Server.csproj');

const PEER_SECRET_HEADER = 'X-TerraScale-Peer-Secret';
const BOOKMARK_HEADER = 'X-TerraScale-Bookmark';
const BOOKMARK_RE = /^([A-Za-z0-9_.-]+):(\d+):(\d+)$/;
const SQLITE_MAGIC = Buffer.from('SQLite format 3\0', 'latin1');

const REPLICATION_INTERVAL_MS = 500;
const READY_TIMEOUT_MS = 90_000;
const REQUEST_TIMEOUT_MS = 15_000;
const LOG_TAIL_LINES = 120;

const NODE_SPECS = [
  { node: 'gru-1', region: 'gru' },
  { node: 'fra-1', region: 'fra' },
  { node: 'sjc-1', region: 'sjc' },
];

const MASTER_KEY = `e2e-master-${randomBytes(24).toString('hex')}`;
const PEER_SECRET = `e2e-peer-${randomBytes(24).toString('hex')}`;

const T0 = performance.now();
const elapsed = () => `${Math.round(performance.now() - T0)}ms`.padStart(8);
let stepCount = 0;
let passCount = 0;

function log(msg) {
  process.stdout.write(`[${elapsed()}] ${msg}\n`);
}

function section(title) {
  process.stdout.write(`\n[${elapsed()}] ━━ ${title}\n`);
}

class AssertionFailure extends Error {
  constructor(message, details) {
    super(message);
    this.name = 'AssertionFailure';
    this.details = details;
  }
}

function assert(cond, message, details) {
  if (!cond) throw new AssertionFailure(message, details);
}

function assertEq(actual, expected, message) {
  if (actual !== expected) {
    throw new AssertionFailure(`${message}: expected ${JSON.stringify(expected)}, got ${JSON.stringify(actual)}`);
  }
}

function assertStatus(res, expected, message) {
  if (res.status !== expected) {
    throw new AssertionFailure(
      `${message}: expected HTTP ${expected}, got ${res.status} (${res.method} ${res.node} ${res.path})`,
      res.text?.slice(0, 2000),
    );
  }
}

async function step(name, fn) {
  stepCount++;
  const started = performance.now();
  try {
    const result = await fn();
    passCount++;
    log(`  ✔ PASS ${name} (${Math.round(performance.now() - started)}ms)`);
    return result;
  } catch (err) {
    log(`  ✘ FAIL ${name} (${Math.round(performance.now() - started)}ms)`);
    throw err;
  }
}

async function eventually(label, fn, { timeoutMs = 10_000, intervalMs = 100 } = {}) {
  const started = performance.now();
  let attempts = 0;
  let lastErr;
  while (performance.now() - started < timeoutMs) {
    attempts++;
    try {
      const value = await fn();
      log(`    ↳ ${label}: converged after ${attempts} attempt(s), ${Math.round(performance.now() - started)}ms`);
      return value;
    } catch (err) {
      lastErr = err;
    }
    await sleep(intervalMs);
  }
  const msg = `${label}: did not converge within ${timeoutMs}ms (${attempts} attempts). Last error: ${lastErr?.message ?? lastErr}`;
  throw new AssertionFailure(msg, lastErr?.details);
}

function freePort() {
  return new Promise((resolvePort, reject) => {
    const srv = createServer();
    srv.unref();
    srv.on('error', reject);
    srv.listen(0, '127.0.0.1', () => {
      const { port } = srv.address();
      srv.close(() => resolvePort(port));
    });
  });
}

async function allocatePorts(n) {
  const ports = new Set();
  while (ports.size < n) ports.add(await freePort());
  return [...ports];
}

const tempRoot = mkdtempSync(join(tmpdir(), 'terrascale-repl-e2e-'));

const nodes = new Map();
let cleanedUp = false;

function launchCommand() {
  if (existsSync(RELEASE_DLL)) {
    return { cmd: 'dotnet', args: ['exec', RELEASE_DLL], label: `dotnet exec ${RELEASE_DLL}` };
  }
  return {
    cmd: 'dotnet',
    args: ['run', '--no-build', '-c', 'Release', '--project', SERVER_PROJECT],
    label: `dotnet run --no-build -c Release --project ${SERVER_PROJECT}`,
  };
}

function pushLog(handle, stream, chunk) {
  const lines = chunk.toString('utf8').split(/\r?\n/);
  for (const line of lines) {
    if (line.length === 0) continue;
    handle.logs.push(`[gen${handle.generation} ${stream}] ${line}`);
  }
  if (handle.logs.length > 4000) handle.logs.splice(0, handle.logs.length - 4000);
}

function startNode(handle, peersFile) {
  const { cmd, args } = launchCommand();
  handle.generation++;
  const env = {
    ...process.env,
    TS_PORT: String(handle.port),
    TS_DATA_DIR: handle.dataDir,
    TS_REGION: handle.region,
    TS_NODE: handle.node,
    TS_PUBLIC_URL: handle.url,
    TS_MASTER_KEY: MASTER_KEY,
    TS_PEER_SECRET: PEER_SECRET,
    TS_PEERS_FILE: peersFile,
    TS_REPLICATION_INTERVAL_MS: String(REPLICATION_INTERVAL_MS),
    DOTNET_NOLOGO: '1',
    DOTNET_CLI_TELEMETRY_OPTOUT: '1',
  };
  delete env.TS_PEERS;
  delete env.TS_MASTER_KEY_FILE;

  const proc = spawn(cmd, args, {
    cwd: REPO_ROOT,
    env,
    stdio: ['ignore', 'pipe', 'pipe'],
    detached: true,
  });
  handle.proc = proc;
  proc.stdout.on('data', (c) => pushLog(handle, 'out', c));
  proc.stderr.on('data', (c) => pushLog(handle, 'err', c));
  handle.exited = new Promise((resolveExit) => {
    proc.on('exit', (code, signal) => {
      pushLog(handle, 'sys', Buffer.from(`process exited code=${code} signal=${signal}`));
      resolveExit({ code, signal });
    });
    proc.on('error', (err) => {
      pushLog(handle, 'sys', Buffer.from(`spawn error: ${err.message}`));
      resolveExit({ code: -1, signal: null });
    });
  });
  return handle;
}

function signalGroup(proc, signal) {
  if (!proc?.pid) return;
  try {
    process.kill(-proc.pid, signal);
  } catch {
    try {
      proc.kill(signal);
    } catch {

    }
  }
}

async function stopNode(handle, { graceMs = 5000 } = {}) {
  const proc = handle.proc;
  if (!proc || proc.exitCode !== null || proc.signalCode !== null) {
    handle.proc = null;
    return handle.exited ? await handle.exited : { code: null, signal: null };
  }
  signalGroup(proc, 'SIGTERM');
  const result = await Promise.race([handle.exited, sleep(graceMs).then(() => null)]);
  if (result) {
    handle.proc = null;
    return result;
  }
  signalGroup(proc, 'SIGKILL');
  const killed = await handle.exited;
  handle.proc = null;
  return killed;
}

async function waitReady(handle, timeoutMs = READY_TIMEOUT_MS) {
  const started = performance.now();
  while (performance.now() - started < timeoutMs) {
    if (handle.proc && (handle.proc.exitCode !== null || handle.proc.signalCode !== null)) {
      throw new AssertionFailure(`${handle.node} exited before becoming ready (code=${handle.proc.exitCode})`);
    }
    try {
      const res = await fetch(`${handle.url}/ready`, { signal: AbortSignal.timeout(2000) });
      if (res.status === 200) {
        const body = await res.json();
        return body;
      }
    } catch {

    }
    await sleep(150);
  }
  throw new AssertionFailure(`${handle.node} did not become ready within ${timeoutMs}ms`);
}

function cleanupSync() {
  for (const h of nodes.values()) {
    if (h.proc) signalGroup(h.proc, 'SIGKILL');
  }
  try {
    rmSync(tempRoot, { recursive: true, force: true });
  } catch {

  }
}

async function cleanup() {
  if (cleanedUp) return;
  cleanedUp = true;
  await Promise.all([...nodes.values()].map((h) => stopNode(h, { graceMs: 3000 }).catch(() => {})));
  try {
    rmSync(tempRoot, { recursive: true, force: true });
  } catch (err) {
    log(`warn: failed to remove ${tempRoot}: ${err.message}`);
  }
}

function dumpLogs() {
  for (const h of nodes.values()) {
    const tail = h.logs.slice(-LOG_TAIL_LINES);
    process.stderr.write(`\n──────── ${h.node} (${h.url}) — last ${tail.length} log lines ────────\n`);
    process.stderr.write(tail.join('\n') + '\n');
  }
}

for (const sig of ['SIGINT', 'SIGTERM']) {
  process.on(sig, async () => {
    log(`received ${sig}, tearing down…`);
    await cleanup();
    process.exit(sig === 'SIGINT' ? 130 : 143);
  });
}
process.on('exit', () => {
  if (!cleanedUp) cleanupSync();
});

async function http(handle, method, path, opts = {}) {
  const headers = { ...(opts.headers ?? {}) };
  if (opts.token) headers.Authorization = `Bearer ${opts.token}`;
  if (opts.bookmark) headers[BOOKMARK_HEADER] = opts.bookmark;
  let body;
  if (opts.json !== undefined) {
    headers['Content-Type'] = 'application/json';
    body = JSON.stringify(opts.json);
  } else if (opts.raw !== undefined) {
    headers['Content-Type'] = opts.contentType ?? 'application/octet-stream';
    body = opts.raw;
  }
  const res = await fetch(`${handle.url}${path}`, {
    method,
    headers,
    body,
    signal: AbortSignal.timeout(REQUEST_TIMEOUT_MS),
  });
  const bytes = Buffer.from(await res.arrayBuffer());
  const text = opts.binary ? undefined : bytes.toString('utf8');
  let json;
  if (!opts.binary && text && (res.headers.get('content-type') ?? '').includes('json')) {
    try {
      json = JSON.parse(text);
    } catch {

    }
  }
  return {
    node: handle.node,
    method,
    path,
    status: res.status,
    headers: res.headers,
    bookmark: res.headers.get(BOOKMARK_HEADER),
    bytes,
    text: text ?? `<${bytes.length} bytes>`,
    json,
  };
}

function bookmarkOf(res, expectedOrigin) {
  const bm = res.bookmark;
  assert(bm, `${res.method} ${res.path} on ${res.node} did not return ${BOOKMARK_HEADER}`);
  const m = BOOKMARK_RE.exec(bm);
  assert(m, `bookmark "${bm}" does not match <origin>:<seq>:<hlc>`);
  if (expectedOrigin) assertEq(m[1], expectedOrigin, `bookmark origin for ${res.method} ${res.path}`);
  return bm;
}

const sha256Hex = (buf) => createHash('sha256').update(buf).digest('hex');

async function main() {
  section('Bootstrap: 3-region TerraScale cluster on loopback');
  const { label } = launchCommand();
  log(`server command: ${label}`);
  log(`temp root: ${tempRoot}`);

  const ports = await allocatePorts(NODE_SPECS.length);
  NODE_SPECS.forEach((spec, i) => {
    const dataDir = join(tempRoot, spec.node);
    mkdirSync(dataDir, { recursive: true });
    nodes.set(spec.node, {
      ...spec,
      port: ports[i],
      url: `http://127.0.0.1:${ports[i]}`,
      dataDir,
      proc: null,
      exited: null,
      logs: [],
      generation: 0,
    });
  });

  const peersFile = join(tempRoot, 'peers.json');
  const peers = [...nodes.values()].map((h) => ({ node: h.node, region: h.region, url: h.url }));
  writeFileSync(peersFile, JSON.stringify(peers, null, 2));
  log(`peers file ${peersFile}: ${JSON.stringify(peers)}`);

  const gru = nodes.get('gru-1');
  const fra = nodes.get('fra-1');
  const sjc = nodes.get('sjc-1');
  const all = [gru, fra, sjc];

  await step('start gru-1, fra-1, sjc-1 and wait for /ready', async () => {
    for (const h of all) startNode(h, peersFile);
    const ready = await Promise.all(all.map((h) => waitReady(h)));
    ready.forEach((r, i) => {
      assertEq(r?.region, all[i].region, `/ready region on ${all[i].node}`);
      assertEq(r?.node, all[i].node, `/ready node on ${all[i].node}`);
      log(`    ↳ ${all[i].node} ready at ${all[i].url} (pid ${all[i].proc.pid})`);
    });
  });

  await step('GET /health is 200 on all nodes', async () => {
    for (const h of all) assertStatus(await http(h, 'GET', '/health'), 200, `/health on ${h.node}`);
  });

  section('Scenario 0 — Peer auth & topology');

  await step('/internal/replication/status rejects missing and wrong peer secret (401)', async () => {
    for (const h of all) {
      const missing = await http(h, 'GET', '/internal/replication/status');
      assertStatus(missing, 401, `status without secret on ${h.node}`);
      const wrong = await http(h, 'GET', '/internal/replication/status', {
        headers: { [PEER_SECRET_HEADER]: `wrong-${randomBytes(8).toString('hex')}` },
      });
      assertStatus(wrong, 401, `status with wrong secret on ${h.node}`);
    }
  });

  await step('/internal/replication/status with valid secret shows 2 peers per node (from TS_PEERS_FILE)', async () => {
    for (const h of all) {
      const res = await http(h, 'GET', '/internal/replication/status', {
        headers: { [PEER_SECRET_HEADER]: PEER_SECRET },
      });
      assertStatus(res, 200, `status with valid secret on ${h.node}`);
      const s = res.json;
      assert(s && typeof s === 'object', `status body on ${h.node} is not JSON`, res.text);
      assertEq(s.node, h.node, `status.node on ${h.node}`);
      assertEq(s.region, h.region, `status.region on ${h.node}`);
      assert(s.currentHlc !== undefined && s.currentHlc !== null, `status.currentHlc missing on ${h.node}`, res.text);
      assert(Array.isArray(s.peers), `status.peers is not an array on ${h.node}`, res.text);
      assertEq(s.peers.length, 2, `peer count on ${h.node}`);
      const expected = all.filter((o) => o !== h).map((o) => o.node).sort();
      const names = s.peers.map((p) => (typeof p === 'string' ? p : p.node ?? p.name)).filter(Boolean).sort();
      if (names.length === 2) assertEq(names.join(','), expected.join(','), `peer names on ${h.node}`);
      assert('databases' in s, `status.databases missing on ${h.node}`, res.text);
      log(`    ↳ ${h.node}: peers=[${names.join(', ')}] hlc=${s.currentHlc}`);
    }
  });

  section('Scenario 1 — Schema + FK + user/project/db replication (gru-1 → fra-1 & sjc-1)');

  const email = `e2e-${randomBytes(6).toString('hex')}@terrascale.test`;
  let token;
  let bookmark;

  const userId = await step('register user on gru-1 returns token + gru-1 bookmark', async () => {
    const res = await http(gru, 'POST', '/auth/register', {
      json: { email, password: 'Sup3r-Secret-Passw0rd!', name: 'Replication E2E' },
    });
    assertStatus(res, 201, 'register on gru-1');
    token = res.json?.token;
    assert(typeof token === 'string' && token.length > 0, 'register returned no token', res.text);
    assertEq(res.json?.user?.email, email, 'registered email');
    bookmark = bookmarkOf(res, 'gru-1');
    log(`    ↳ bookmark ${bookmark}`);
    return res.json.user.id;
  });

  await step('GET /auth/me succeeds on fra-1 and sjc-1 with gru-1 bookmark (shared master key)', async () => {
    for (const h of [fra, sjc]) {
      const res = await http(h, 'GET', '/auth/me', { token, bookmark });
      assertStatus(res, 200, `/auth/me on ${h.node}`);
      assertEq(res.json?.id, userId, `/auth/me id on ${h.node}`);
      assertEq(res.json?.email, email, `/auth/me email on ${h.node}`);
    }
  });

  const project = await step('create project "acme" on gru-1', async () => {
    const res = await http(gru, 'POST', '/projects', { token, json: { name: 'acme' } });
    assertStatus(res, 201, 'create project');
    assertEq(res.json?.name, 'acme', 'project name');
    assertEq(res.json?.ownerId, userId, 'project owner');
    bookmark = bookmarkOf(res, 'gru-1');
    return res.json;
  });
  const projectId = project.id;
  const dbBase = `/projects/${encodeURIComponent(projectId)}/databases/main`;
  const postsBase = `${dbBase}/collections/posts`;

  await step('create database "main" on gru-1', async () => {
    const res = await http(gru, 'POST', `/projects/${projectId}/databases`, { token, json: { name: 'main' } });
    assertStatus(res, 201, 'create database');
    assertEq(res.json?.name, 'main', 'database name');
    assertEq(res.json?.projectId, projectId, 'database projectId');
    bookmark = bookmarkOf(res, 'gru-1');
  });

  await step('create schema collections "users" and "posts" (Ref author_id → users, Cascade)', async () => {
    const users = await http(gru, 'POST', `${dbBase}/collections`, {
      token,
      json: {
        name: 'users',
        mode: 'Schema',
        fields: [
          { name: 'email', type: 'Text', required: true, unique: true },
          { name: 'name', type: 'Text', required: true },
        ],
        indexes: [],
        relations: [],
      },
    });
    assertStatus(users, 201, 'create users collection');
    bookmark = bookmarkOf(users, 'gru-1');

    const posts = await http(gru, 'POST', `${dbBase}/collections`, {
      token,
      json: {
        name: 'posts',
        mode: 'Schema',
        fields: [
          { name: 'title', type: 'Text', required: true, searchable: true },
          { name: 'body', type: 'Text', searchable: true },
          { name: 'author_id', type: 'Ref', required: true, refCollection: 'users', onDelete: 'Cascade' },
        ],
        indexes: [],
        relations: [],
      },
    });
    assertStatus(posts, 201, 'create posts collection');
    assertEq(posts.json?.mode, 'Schema', 'posts mode');
    bookmark = bookmarkOf(posts, 'gru-1');
  });

  const SEARCH_TOKEN = `zephyrquokka${randomBytes(3).toString('hex')}`;

  const u1 = await step('insert user u1 on gru-1', async () => {
    const res = await http(gru, 'POST', `${dbBase}/collections/users/documents`, {
      token,
      json: { email: 'ada@acme.test', name: 'Ada Lovelace' },
    });
    assertStatus(res, 201, 'insert u1');
    bookmark = bookmarkOf(res, 'gru-1');
    return res.json;
  });

  const p1 = await step('insert post p1 (author_id = u1) on gru-1', async () => {
    const res = await http(gru, 'POST', `${postsBase}/documents`, {
      token,
      json: { title: 'Hello Multi-Region', body: `Replicated across regions ${SEARCH_TOKEN}`, author_id: u1.id },
    });
    assertStatus(res, 201, 'insert p1');
    assertEq(res.json?.data?.author_id, u1.id, 'p1.author_id');
    bookmark = bookmarkOf(res, 'gru-1');
    log(`    ↳ p1=${res.json.id} bookmark ${bookmark}`);
    return res.json;
  });

  for (const h of [fra, sjc]) {
    await step(`${h.node} sees project, database, collections, u1 and p1 (causal bookmark)`, async () => {
      await eventually(`${h.node} catalog+docs`, async () => {
        const projects = await http(h, 'GET', '/projects', { token, bookmark });
        assertStatus(projects, 200, `GET /projects on ${h.node}`);
        assert(projects.json?.items?.some((p) => p.id === projectId && p.name === 'acme'), `project missing on ${h.node}`, projects.text);

        const dbs = await http(h, 'GET', `/projects/${projectId}/databases`, { token, bookmark });
        assertStatus(dbs, 200, `GET databases on ${h.node}`);
        assert(dbs.json?.items?.some((d) => d.name === 'main'), `database main missing on ${h.node}`, dbs.text);

        const cols = await http(h, 'GET', `${dbBase}/collections`, { token, bookmark });
        assertStatus(cols, 200, `GET collections on ${h.node}`);
        const byName = Object.fromEntries((cols.json?.items ?? []).map((c) => [c.name, c]));
        assert(byName.users && byName.posts, `collections missing on ${h.node}`, cols.text);
        assertEq(byName.posts.mode, 'Schema', `posts.mode on ${h.node}`);
        const authorField = byName.posts.fields?.find((f) => f.name === 'author_id');
        assertEq(authorField?.type, 'Ref', `posts.author_id.type on ${h.node}`);
        assertEq(authorField?.refCollection, 'users', `posts.author_id.refCollection on ${h.node}`);
        assertEq(authorField?.onDelete, 'Cascade', `posts.author_id.onDelete on ${h.node}`);

        const u = await http(h, 'GET', `${dbBase}/collections/users/documents/${u1.id}`, { token, bookmark });
        assertStatus(u, 200, `GET u1 on ${h.node}`);
        assertEq(u.json?.data?.email, 'ada@acme.test', `u1.email on ${h.node}`);

        const p = await http(h, 'GET', `${postsBase}/documents/${p1.id}`, { token, bookmark });
        assertStatus(p, 200, `GET p1 on ${h.node}`);
        assertEq(p.json?.data?.title, 'Hello Multi-Region', `p1.title on ${h.node}`);
        assertEq(p.json?.data?.author_id, u1.id, `p1.author_id on ${h.node}`);
      }, { timeoutMs: 5000 });
    });

    await step(`${h.node} FTS5 search finds p1`, async () => {
      const res = await http(h, 'POST', `${postsBase}/search`, { token, bookmark, json: { query: SEARCH_TOKEN, limit: 10 } });
      assertStatus(res, 200, `search on ${h.node}`);
      assert(res.json?.items?.some((d) => d.id === p1.id), `p1 not found by FTS on ${h.node}`, res.text);
    });
  }

  await step('fra-1 enforces FK on replicated schema: post with unknown author_id → 409', async () => {
    const res = await http(fra, 'POST', `${postsBase}/documents`, {
      token,
      json: { title: 'Orphan', body: 'should be rejected', author_id: `missing-${randomBytes(6).toString('hex')}` },
    });
    assertStatus(res, 409, 'orphan post insert on fra-1');
  });

  section('Scenario 2 — Write on fra-1 → immediate causal read-your-writes on gru-1 & sjc-1');

  const p2 = await step('insert post p2 on fra-1 returns fra-1 bookmark', async () => {
    const res = await http(fra, 'POST', `${postsBase}/documents`, {
      token,
      json: { title: 'Written in Frankfurt', body: 'causal consistency via bookmark', author_id: u1.id },
    });
    assertStatus(res, 201, 'insert p2 on fra-1');
    assert(/^fra-1:\d+:\d+$/.test(res.bookmark ?? ''), `fra-1 bookmark malformed: ${res.bookmark}`);
    bookmark = res.bookmark;
    log(`    ↳ p2=${res.json.id} bookmark ${bookmark}`);
    return res.json;
  });

  await step('zero-sleep GET p2 on gru-1 and sjc-1 with fra-1 bookmark → 200 + exact data', async () => {
    const results = await Promise.all(
      [gru, sjc].map((h) => http(h, 'GET', `${postsBase}/documents/${p2.id}`, { token, bookmark })),
    );
    for (const res of results) {
      assertStatus(res, 200, `causal read of p2 on ${res.node}`);
      assertEq(res.json?.data?.title, p2.data.title, `p2.title on ${res.node}`);
      assertEq(res.json?.data?.body, p2.data.body, `p2.body on ${res.node}`);
    }
  });

  section('Scenario 3 — Crash sjc-1, mutate on gru-1, restart sjc-1, anti-entropy + blob catch-up');

  await step('stop sjc-1 and confirm it exited', async () => {
    const result = await stopNode(sjc);
    log(`    ↳ sjc-1 exited code=${result.code} signal=${result.signal}`);
    let refused = false;
    try {
      await fetch(`${sjc.url}/health`, { signal: AbortSignal.timeout(1500) });
    } catch {
      refused = true;
    }
    assert(refused, 'sjc-1 still answers HTTP after stop');
  });

  const blobPayload = Buffer.from(
    Array.from({ length: 64 }, (_, i) => `line ${String(i).padStart(2, '0')}: TerraScale blob sync ✓ gru→fra→sjc\n`).join(''),
    'utf8',
  );
  const blobSha = sha256Hex(blobPayload);
  const blobPath = `/projects/${projectId}/buckets/assets/objects/docs/hello.txt`;

  const p3 = await step('while sjc-1 is down: insert p3, PATCH p1, DELETE p2, upload blob on gru-1', async () => {
    const ins = await http(gru, 'POST', `${postsBase}/documents`, {
      token,
      json: { title: 'Before Conflict', body: 'Initial body', author_id: u1.id },
    });
    assertStatus(ins, 201, 'insert p3');
    bookmarkOf(ins, 'gru-1');

    const upd = await http(gru, 'PATCH', `${postsBase}/documents/${p1.id}`, { token, json: { title: 'Updated While SJC Down' } });
    assertStatus(upd, 200, 'patch p1');
    assertEq(upd.json?.data?.title, 'Updated While SJC Down', 'patched p1.title');
    bookmarkOf(upd, 'gru-1');

    const del = await http(gru, 'DELETE', `${postsBase}/documents/${p2.id}`, { token });
    assertStatus(del, 200, 'delete p2');
    assertEq(del.json?.deleted, true, 'delete p2 response.deleted');
    bookmarkOf(del, 'gru-1');

    const bucket = await http(gru, 'POST', `/projects/${projectId}/buckets`, { token, json: { name: 'assets' } });
    assertStatus(bucket, 201, 'create bucket assets');

    const put = await http(gru, 'PUT', blobPath, { token, raw: blobPayload, contentType: 'text/plain; charset=utf-8' });
    assertStatus(put, 200, 'put docs/hello.txt');
    assertEq(put.json?.key, 'docs/hello.txt', 'object key');
    assertEq(Number(put.json?.sizeBytes), blobPayload.length, 'object sizeBytes');
    assertEq(String(put.json?.sha256).toLowerCase(), blobSha, 'object sha256 reported by server');
    bookmark = put.bookmark ? bookmarkOf(put, 'gru-1') : bookmarkOf(del, 'gru-1');
    log(`    ↳ p3=${ins.json.id} blob ${blobPayload.length}B sha256=${blobSha.slice(0, 16)}… bookmark ${bookmark}`);
    return ins.json;
  });

  await step('fra-1 already sees p3, updated p1, 404 for p2 and exact blob bytes', async () => {
    await eventually('fra-1 live replication', async () => {
      const r3 = await http(fra, 'GET', `${postsBase}/documents/${p3.id}`, { token, bookmark });
      assertStatus(r3, 200, 'p3 on fra-1');
      assertEq(r3.json?.data?.title, 'Before Conflict', 'p3.title on fra-1');
      const r1 = await http(fra, 'GET', `${postsBase}/documents/${p1.id}`, { token, bookmark });
      assertStatus(r1, 200, 'p1 on fra-1');
      assertEq(r1.json?.data?.title, 'Updated While SJC Down', 'p1.title on fra-1');
      const r2 = await http(fra, 'GET', `${postsBase}/documents/${p2.id}`, { token, bookmark });
      assertStatus(r2, 404, 'p2 on fra-1');
      const blob = await http(fra, 'GET', blobPath, { token, bookmark, binary: true });
      assertStatus(blob, 200, 'blob on fra-1');
      assert(blob.bytes.equals(blobPayload), `blob bytes differ on fra-1 (${blob.bytes.length}B vs ${blobPayload.length}B)`);
      assertEq(sha256Hex(blob.bytes), blobSha, 'blob sha256 on fra-1');
    }, { timeoutMs: 5000 });
  });

  await step('restart sjc-1 on the same port + data dir and wait for /ready', async () => {
    startNode(sjc, peersFile);
    const r = await waitReady(sjc);
    assertEq(r?.node, 'sjc-1', '/ready node after restart');
    log(`    ↳ sjc-1 back at ${sjc.url} (pid ${sjc.proc.pid}, generation ${sjc.generation})`);
  });

  await step('sjc-1 catches up via periodic anti-entropy (no bookmark) within 10s', async () => {
    await eventually('sjc-1 anti-entropy catch-up', async () => {
      const r3 = await http(sjc, 'GET', `${postsBase}/documents/${p3.id}`, { token });
      assertStatus(r3, 200, 'p3 on sjc-1');
      assertEq(r3.json?.data?.title, 'Before Conflict', 'p3.title on sjc-1');
      const r1 = await http(sjc, 'GET', `${postsBase}/documents/${p1.id}`, { token });
      assertStatus(r1, 200, 'p1 on sjc-1');
      assertEq(r1.json?.data?.title, 'Updated While SJC Down', 'p1.title on sjc-1');
      const r2 = await http(sjc, 'GET', `${postsBase}/documents/${p2.id}`, { token });
      assertStatus(r2, 404, 'p2 on sjc-1');
      const blob = await http(sjc, 'GET', blobPath, { token, binary: true });
      assertStatus(blob, 200, 'blob on sjc-1');
      assert(blob.bytes.equals(blobPayload), `blob bytes differ on sjc-1 (${blob.bytes.length}B vs ${blobPayload.length}B)`);
      assertEq(sha256Hex(blob.bytes), blobSha, 'blob sha256 on sjc-1');
    }, { timeoutMs: 10_000, intervalMs: 200 });
  });

  await step('gru-1 serves SQLite snapshots for _system and p_<projectId>_main to peers', async () => {
    for (const key of ['_system', `p_${projectId}_main`]) {
      const path = `/internal/replication/snapshot/${encodeURIComponent(key)}`;
      const denied = await http(gru, 'GET', path, { binary: true });
      assertStatus(denied, 401, `snapshot ${key} without secret`);
      const res = await http(gru, 'GET', path, { binary: true, headers: { [PEER_SECRET_HEADER]: PEER_SECRET } });
      assertStatus(res, 200, `snapshot ${key}`);
      assert(
        res.bytes.length >= SQLITE_MAGIC.length && res.bytes.subarray(0, SQLITE_MAGIC.length).equals(SQLITE_MAGIC),
        `snapshot ${key} does not start with "SQLite format 3\\0" (got ${JSON.stringify(res.bytes.subarray(0, 16).toString('latin1'))})`,
      );
      log(`    ↳ ${key}: ${res.bytes.length} bytes`);
    }
  });

  section('Scenario 4 — Concurrent conflicting PATCHes on gru-1 & fra-1 → deterministic LWW');

  const ROUNDS = 3;
  let finalRound;
  await step(`fire ${ROUNDS} rounds of concurrent PATCH p3 on gru-1 and fra-1`, async () => {
    for (let round = 1; round <= ROUNDS; round++) {
      const last = round === ROUNDS;
      const gruPatch = last ? { title: 'From GRU', body: 'gru-edit' } : { title: `From GRU (round ${round})`, body: `gru-edit-r${round}` };
      const fraPatch = last ? { title: 'From FRA', body: 'fra-edit' } : { title: `From FRA (round ${round})`, body: `fra-edit-r${round}` };
      const [rg, rf] = await Promise.all([
        http(gru, 'PATCH', `${postsBase}/documents/${p3.id}`, { token, json: gruPatch }),
        http(fra, 'PATCH', `${postsBase}/documents/${p3.id}`, { token, json: fraPatch }),
      ]);
      assertStatus(rg, 200, `round ${round} PATCH on gru-1`);
      assertStatus(rf, 200, `round ${round} PATCH on fra-1`);
      log(`    ↳ round ${round}: gru ${rg.bookmark} | fra ${rf.bookmark}`);
      if (last) finalRound = [gruPatch, fraPatch];
    }
  });

  const snapshotP3 = async () => {
    const rows = await Promise.all(all.map((h) => http(h, 'GET', `${postsBase}/documents/${p3.id}`, { token })));
    return rows.map((r) => {
      assertStatus(r, 200, `p3 on ${r.node}`);
      return { node: r.node, title: r.json?.data?.title, body: r.json?.data?.body, updatedAt: r.json?.updatedAt };
    });
  };
  const sameState = (rows) => {
    const [a, ...rest] = rows;
    for (const b of rest) {
      if (a.title !== b.title || a.body !== b.body || a.updatedAt !== b.updatedAt) {
        throw new AssertionFailure(`nodes diverge: ${JSON.stringify(rows)}`);
      }
    }
    return a;
  };

  const winner = await step('all 3 nodes converge to identical p3 (title, body, updatedAt) within 5s', async () => {
    return await eventually('LWW convergence', async () => sameState(await snapshotP3()), { timeoutMs: 5000, intervalMs: 100 });
  });

  await step('converged state is stable across further anti-entropy rounds', async () => {
    await sleep(REPLICATION_INTERVAL_MS * 3);
    const again = sameState(await snapshotP3());
    assertEq(again.title, winner.title, 'stable title');
    assertEq(again.body, winner.body, 'stable body');
    assertEq(again.updatedAt, winner.updatedAt, 'stable updatedAt');
  });

  await step('LWW winner is one of the final round\'s writes (title/body never mixed)', async () => {
    const match = finalRound.find((w) => w.title === winner.title && w.body === winner.body);
    assert(match, `winner ${JSON.stringify(winner)} is not one of ${JSON.stringify(finalRound)}`);
    log(`    ↳ winner: "${winner.title}" / "${winner.body}" @ ${winner.updatedAt}`);
  });
}

let exitCode = 0;
try {
  await main();
  section(`RESULT: PASS — ${passCount}/${stepCount} steps green in ${elapsed().trim()}`);
} catch (err) {
  exitCode = 1;
  section(`RESULT: FAIL — ${passCount}/${stepCount} steps passed before failure`);
  process.stderr.write(`\n${err?.stack ?? err}\n`);
  if (err?.details) process.stderr.write(`details: ${typeof err.details === 'string' ? err.details : JSON.stringify(err.details)}\n`);
  dumpLogs();
} finally {
  await cleanup();
}
process.exit(exitCode);
