import { writeFile } from "node:fs/promises";
import { DatabaseSync } from "node:sqlite";
import { arr, equal, field, obj, ok } from "../assert.ts";
import type { Context } from "../context.ts";
import { expectJson, expectStatus } from "../http.ts";
import type { Step } from "../runner.ts";
import { containerAllowlistFile, containerLedgerFile, serverIdentity } from "../server.ts";

const repository = "registry.example.com/e2e/api";
const imageA = `${repository}@sha256:${"a".repeat(64)}`;
const imageB = `${repository}@sha256:${"b".repeat(64)}`;
const digestC = `sha256:${"c".repeat(64)}`;

function observe(dataDir: string, projectId: string, version: number, image: string): void {
  const ledger = new DatabaseSync(containerLedgerFile(dataDir));
  try {
    ledger.exec("PRAGMA busy_timeout = 5000;");
    ledger
      .prepare("INSERT INTO observations (project_id, service, version, state, image, detail, observed_at) VALUES (?, 'api', ?, 'active', ?, NULL, ?) ON CONFLICT (project_id, service, version) DO UPDATE SET state = excluded.state, image = excluded.image, observed_at = excluded.observed_at")
      .run(projectId, version, image, new Date().toISOString());
  } finally {
    ledger.close();
  }
}

export async function containersPhase(ctx: Context, step: Step): Promise<void> {
  await step("owner-only container releases stay requested until the operator reports them active, replay idempotently, reject stale versions, roll back to an observed release and stay within approved digests", async () => {
    const { http } = ctx;
    const { token } = await ctx.ensureSession();
    const { a, b } = await ctx.ensureProjects();
    const key = await ctx.ensureApiKey();
    const base = `/projects/${a.id}/containers`;
    const deploy = (body: unknown, idempotencyKey?: string) =>
      http.post(`${base}/api/deploy`, body, { token, headers: idempotencyKey === undefined ? {} : { "idempotency-key": idempotencyKey } });

    expectStatus(await http.get(`${base}/api`, { token }), 404, "GET unlisted container service");
    await writeFile(containerAllowlistFile(ctx.dataDir), JSON.stringify({ services: [{ projectId: a.id, service: "api", repository, region: serverIdentity.region }] }));

    const denied = expectJson(await http.get(base, { token: key.secret }), 403, "GET containers with an API key");
    equal(denied["code"], "owner_session_required", "API keys are rejected");
    const listed = expectJson(await http.get(base, { token }), 200, "GET containers");
    const services = arr(listed["services"], "services");
    equal(services.length, 1, "one allowlisted service");
    const service = obj(services[0], "listed service");
    equal(service["service"], "api", "allowlisted service is listed");
    equal(service["rollout"], "none", "no release requested yet");

    expectStatus(await deploy({ image: `${repository}:latest`, expectedVersion: 0 }, "e2e-tag-0001"), 400, "deploy a mutable tag");
    expectStatus(await deploy({ image: imageA, expectedVersion: 0, privileged: true }, "e2e-opts-0001"), 400, "deploy with extra options");
    expectStatus(await deploy({ image: imageA, expectedVersion: 0 }), 400, "deploy without Idempotency-Key");

    const first = expectJson(await deploy({ image: imageA, expectedVersion: 0 }, "e2e-release-0001"), 202, "deploy image A");
    equal(field(first, "version", "first"), 1, "first requested version");
    equal(field(first, "service.requested.state", "first"), "pending", "release waits for the operator");
    equal(field(first, "service.active", "first"), undefined, "nothing is active before the operator applies it");
    const replay = expectJson(await deploy({ image: imageA, expectedVersion: 0 }, "e2e-release-0001"), 200, "replay deploy");
    equal(field(replay, "replayed", "replay"), true, "same key and body replays");
    expectStatus(await deploy({ image: imageB, expectedVersion: 0 }, "e2e-release-0001"), 422, "reuse key with another body");
    expectStatus(await deploy({ image: imageB, expectedVersion: 0 }, "e2e-release-0002"), 409, "stale expectedVersion");
    expectStatus(await deploy({ image: imageB, expectedVersion: 1 }, "e2e-release-0003"), 409, "deploy while a release is pending");

    observe(ctx.dataDir, a.id, 1, imageA);
    const active = expectJson(await http.get(`${base}/api`, { token }), 200, "GET service after operator applied v1");
    equal(field(active, "active.version", "status"), 1, "operator-reported release is active");
    equal(field(active, "rollout", "status"), "active", "rollout is active");

    expectJson(await deploy({ image: imageB, expectedVersion: 1 }, "e2e-release-0004"), 202, "deploy image B");
    observe(ctx.dataDir, a.id, 2, imageB);
    const rollback = expectJson(await http.post(`${base}/api/rollback`, { expectedVersion: 2 }, { token, headers: { "idempotency-key": "e2e-rollback-0001" } }), 202, "roll back");
    const requested = obj(field(rollback, "service.requested", "rollback"), "requested release");
    equal(requested["version"], 3, "rollback is a new requested version");
    equal(requested["image"], imageA, "rollback reuses the observed image");
    equal(requested["rollbackOf"], 1, "rollback names its source release");
    equal(field(rollback, "service.active.version", "rollback"), 2, "active release stays until the operator applies the rollback");
    ok(Array.isArray(field(rollback, "service.releases", "rollback")), "release history is returned");
    const cookie = `ts_session=${token}`;
    const page = await http.get(`/app/containers?projectId=${a.id}`, { headers: { cookie } });
    expectStatus(page, 200, "open the owner's Containers dashboard");
    ok(page.text.includes('data-tab="containers"') && page.text.includes(repository), "the dashboard lists the approved repository");
    const tab = await http.get(`/app/_/tabs/containers?projectId=${a.id}`, { headers: { cookie, "datastar-request": "true" } });
    expectStatus(tab, 200, "refresh the Containers tab");
    ok(tab.text.includes(repository) && tab.text.includes("sha256:aaaaaaaaaaaa") && tab.text.includes("sha256:bbbbbbbbbbbb"), "the tab keeps the requested and active images visible");
    const other = await http.get(`/app/containers?projectId=${b.id}`, { headers: { cookie } });
    expectStatus(other, 200, "switch to a project with no services");
    ok(other.text.includes("No approved container services") && other.text.includes('class="stat-value">0</strong>'), "an empty project shows a confirmed zero");
    ok(!other.text.includes(repository), "another project never sees the service");

    const allow = (digests: unknown) =>
      writeFile(containerAllowlistFile(ctx.dataDir), JSON.stringify({ services: [{ projectId: a.id, service: "api", repository, region: serverIdentity.region, digests }] }));
    await allow(null);
    equal(expectJson(await http.get(base, { token }), 503, "GET containers with null digests")["code"], "containers_unavailable", "null digests fail closed");
    await allow([]);
    expectStatus(await http.get(base, { token }), 503, "GET containers with empty digests");
    await allow([digestC]);
    observe(ctx.dataDir, a.id, 3, imageA);
    const pinned = expectJson(await http.get(`${base}/api`, { token }), 200, "GET service with approved digests");
    equal(JSON.stringify(field(pinned, "digests", "pinned")), JSON.stringify([digestC]), "approved digests are listed");
    const restricted = await http.get(`/app/containers?projectId=${a.id}`, { headers: { cookie } });
    expectStatus(restricted, 200, "open the dashboard with digest restrictions");
    ok(restricted.text.includes("Approved image") && restricted.text.includes(`<option value="${repository}@${digestC}">`), "the owner can select the approved image");
    ok(!restricted.text.includes(`<option value="${imageB}">`) && !restricted.text.includes('name="toVersion"'), "an unapproved release is unavailable for deploy or rollback");
    expectStatus(await deploy({ image: imageB, expectedVersion: 3 }, "e2e-digest-0001"), 400, "deploy an unapproved digest");
    const blocked = expectJson(await http.post(`${base}/api/rollback`, { expectedVersion: 3 }, { token, headers: { "idempotency-key": "e2e-digest-0002" } }), 409, "roll back to an unapproved digest");
    equal(blocked["code"], "digest_not_allowed", "rollback never leaves the approved digests");
    equal(field(expectJson(await deploy({ image: `${repository}@${digestC}`, expectedVersion: 3 }, "e2e-digest-0003"), 202, "deploy an approved digest"), "version", "approved"), 4, "approved digest is requested");
  });
}
