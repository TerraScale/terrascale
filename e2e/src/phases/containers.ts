import { createHash, randomUUID } from "node:crypto";
import { writeFile } from "node:fs/promises";
import { DatabaseSync } from "node:sqlite";
import { arr, equal, field, num, obj, ok, str } from "../assert.ts";
import type { Context } from "../context.ts";
import { expectJson, expectStatus } from "../http.ts";
import { allowPlatformFeature, expectFeatureDisabled, restorePlatformFeature } from "../platform-gates.ts";
import type { Step } from "../runner.ts";
import { containerAllowlistFile, containerLedgerFile, containerRegistryHost, serverIdentity } from "../server.ts";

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
  const { userId } = await ctx.ensureSession();
  const owner = await ctx.ensurePlatformOwner();
  try {
    await containerSteps(ctx, step, owner.token, userId);
  } finally {
    await restorePlatformFeature(ctx.http, owner.token, userId, "containers").catch(() => undefined);
    await restorePlatformFeature(ctx.http, owner.token, userId, "registry").catch(() => undefined);
  }
  await step("restored defaults disable containers and the registry for the ordinary owner again", async () => {
    const { token } = await ctx.ensureSession();
    const { a } = await ctx.ensureProjects();
    expectFeatureDisabled(await ctx.http.get(`/projects/${a.id}/containers`, { token }), "GET containers after restore");
    expectFeatureDisabled(await ctx.http.get(`/projects/${a.id}/containers/api/registry`, { token }), "GET registry after restore");
  });
}

async function containerSteps(ctx: Context, step: Step, ownerToken: string, userId: string): Promise<void> {
  await step("containers stay disabled for an ordinary owner until the platform owner allows that account, then owner-only container releases stay requested until the operator reports them active, replay idempotently, reject stale versions, roll back to an observed release and stay within approved digests", async () => {
    const { http } = ctx;
    const { token } = await ctx.ensureSession();
    const { a, b } = await ctx.ensureProjects();
    const key = await ctx.ensureApiKey();
    const base = `/projects/${a.id}/containers`;
    const deploy = (body: unknown, idempotencyKey?: string) =>
      http.post(`${base}/api/deploy`, body, { token, headers: idempotencyKey === undefined ? {} : { "idempotency-key": idempotencyKey } });

    await writeFile(containerAllowlistFile(ctx.dataDir), JSON.stringify({ services: [{ projectId: a.id, service: "api", repository, region: serverIdentity.region }] }));
    expectFeatureDisabled(await http.get(base, { token }), "GET containers before the platform owner allows them");
    await allowPlatformFeature(http, ownerToken, userId, "containers");
    expectStatus(await http.get(`${base}/worker`, { token }), 404, "GET unlisted container service");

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

  await step("the registry needs its own allowance on top of containers, then owners push and pull OCI images through the project-scoped registry with deduplicated storage, digest checks and owner-only access", async () => {
    const { http } = ctx;
    const { token } = await ctx.ensureSession();
    const { a } = await ctx.ensureProjects();
    const key = await ctx.ensureApiKey();
    const lowerProjectId = a.id.toLowerCase();
    const registryRepository = `${containerRegistryHost}/ts/${lowerProjectId}/api`;
    const v2 = `/v2/ts/${lowerProjectId}/api`;
    await writeFile(containerAllowlistFile(ctx.dataDir), JSON.stringify({ services: [{ projectId: a.id, service: "api", repository: registryRepository, region: serverIdentity.region }] }));

    const summary = `/projects/${a.id}/containers/api/registry`;
    expectFeatureDisabled(await http.get(summary, { token }), "GET registry with only containers allowed");
    const hidden = expectJson(await http.get(`/projects/${a.id}/containers/api`, { token }), 200, "service without registry access");
    ok(hidden["registry"] == null, "service hides registry metadata");
    expectStatus(await http.get("/v2/", { token }), 403, "registry discovery also requires access");
    expectStatus(await http.send("POST", `${v2}/blobs/uploads/`, { token }), 403, "push with only containers allowed");
    await allowPlatformFeature(http, ownerToken, userId, "registry");
    await restorePlatformFeature(http, ownerToken, userId, "containers");
    expectFeatureDisabled(await http.get(summary, { token }), "GET registry with only the registry allowed");
    expectStatus(await http.send("POST", `${v2}/blobs/uploads/`, { token }), 403, "push with only the registry allowed");
    await allowPlatformFeature(http, ownerToken, userId, "containers");

    const sha = (bytes: Uint8Array): string => `sha256:${createHash("sha256").update(bytes).digest("hex")}`;
    const append = (location: string, query: string): string => `${location}${location.includes("?") ? "&" : "?"}${query}`;
    const relativeLocation = (headers: Headers, label: string): string => {
      const location = str(headers.get("location") ?? undefined, `${label} Location`);
      ok(location.startsWith(`${v2}/blobs/uploads/`), `${label}: Location is relative to the repository (${location})`);
      return location;
    };
    const startUpload = async (label: string): Promise<string> => {
      const started = await http.send("POST", `${v2}/blobs/uploads/`, { token });
      expectStatus(started, 202, `${label}: start upload`);
      return relativeLocation(started.headers, `${label}: start upload`);
    };
    const pushBlob = async (bytes: Uint8Array, label: string): Promise<string> => {
      const digest = sha(bytes);
      const patched = await http.send("PATCH", await startUpload(label), { token, body: bytes });
      expectStatus(patched, 202, `${label}: PATCH data`);
      const completed = await http.send("PUT", append(relativeLocation(patched.headers, `${label}: PATCH data`), `digest=${digest}`), { token });
      expectStatus(completed, 201, `${label}: PUT digest`);
      equal(completed.headers.get("docker-content-digest"), digest, `${label}: committed digest`);
      const head = await http.send("HEAD", `${v2}/blobs/${digest}`, { token });
      expectStatus(head, 200, `${label}: HEAD blob`);
      equal(head.headers.get("content-length"), String(bytes.byteLength), `${label}: HEAD length`);
      return digest;
    };

    const config = Buffer.from(JSON.stringify({ architecture: "amd64", os: "linux", rootfs: { type: "layers", diff_ids: [] } }));
    const layer = Buffer.from("terrascale e2e registry layer");
    const configDigest = await pushBlob(config, "config blob");
    const layerDigest = await pushBlob(layer, "layer blob");
    const manifest = JSON.stringify({
      schemaVersion: 2,
      mediaType: "application/vnd.oci.image.manifest.v1+json",
      config: { mediaType: "application/vnd.oci.image.config.v1+json", digest: configDigest, size: config.byteLength },
      layers: [{ mediaType: "application/vnd.oci.image.layer.v1.tar+gzip", digest: layerDigest, size: layer.byteLength }],
    });
    const manifestBytes = Buffer.from(manifest);
    const manifestDigest = sha(manifestBytes);
    const manifestType = "application/vnd.oci.image.manifest.v1+json";
    const putManifest = (tag: string, as: string) => http.send("PUT", `${v2}/manifests/${tag}`, { token: as, body: manifest, contentType: manifestType });

    const pushed = await putManifest("e2e-reg-1", token);
    expectStatus(pushed, 201, "push manifest by tag");
    equal(pushed.headers.get("docker-content-digest"), manifestDigest, "manifest digest");
    const pulled = await http.send("GET", `${v2}/manifests/${manifestDigest}`, { token, headers: { accept: manifestType } });
    expectStatus(pulled, 200, "pull manifest by digest");
    equal(sha(Buffer.from(pulled.text)), manifestDigest, "pulled manifest matches its digest");
    const pulledLayer = await http.binary(`${v2}/blobs/${layerDigest}`, token);
    equal(pulledLayer.status, 200, "pull layer by digest");
    equal(sha(pulledLayer.bytes), layerDigest, "pulled layer matches its digest");

    const registry = async (label: string) => {
      const body = expectJson(await http.get(`/projects/${a.id}/containers/api/registry`, { token }), 200, label);
      equal(body["repository"], registryRepository, `${label} repository`);
      ok(num(body["limitBytes"], `${label} limitBytes`) > 0, `${label} has a storage limit`);
      return body;
    };
    const before = await registry("registry after first push");
    const storedBytes = num(before["storedBytes"], "storedBytes");
    equal(storedBytes, config.byteLength + layer.byteLength + manifestBytes.byteLength, "stored bytes count each unique blob and manifest");

    expectStatus(await putManifest("e2e-reg-2", token), 201, "re-tag identical manifest");
    const after = await registry("registry after re-tag");
    equal(after["storedBytes"], storedBytes, "re-tagging identical bytes stores nothing new");
    const tags = arr(after["tags"], "tags").map((entry) => obj(entry, "tag"));
    equal(JSON.stringify(tags.map((entry) => entry["tag"]).sort()), JSON.stringify(["e2e-reg-1", "e2e-reg-2"]), "both tags are listed");
    for (const entry of tags) {
      equal(entry["digest"], manifestDigest, `${String(entry["tag"])} digest`);
      equal(entry["sizeBytes"], config.byteLength + layer.byteLength + manifestBytes.byteLength, `${String(entry["tag"])} size`);
    }

    const mismatch = Buffer.from("bytes that do not match the declared digest");
    const mismatchPatch = await http.send("PATCH", await startUpload("mismatch"), { token, body: mismatch });
    expectStatus(mismatchPatch, 202, "mismatch: PATCH data");
    expectStatus(await http.send("PUT", append(relativeLocation(mismatchPatch.headers, "mismatch"), `digest=sha256:${"0".repeat(64)}`), { token }), 400, "digest mismatch is rejected");

    expectStatus(await http.send("GET", `${v2}/manifests/${manifestDigest}`, { headers: { accept: manifestType } }), 401, "anonymous pull");
    expectStatus(await http.send("POST", `${v2}/blobs/uploads/`), 401, "anonymous push");
    expectStatus(await http.send("GET", `${v2}/manifests/${manifestDigest}`, { token: key.secret, headers: { accept: manifestType } }), 403, "API key pull");
    expectStatus(await putManifest("e2e-reg-3", key.secret), 403, "API key push");
    const outsider = expectJson(await http.post("/auth/register", { email: `registry-${randomUUID().slice(0, 8)}@example.com`, password: "correct-horse-battery-staple", name: "Registry Outsider" }), 201, "register another owner");
    const outsiderToken = str(outsider["token"], "outsider token");
    const foreignPull = await http.send("GET", `${v2}/manifests/${manifestDigest}`, { token: outsiderToken, headers: { accept: manifestType } });
    ok(foreignPull.status === 403 || foreignPull.status === 404, `another owner cannot pull: got ${foreignPull.status}`);
    ok(!foreignPull.text.includes(layerDigest), "another owner never sees the manifest");
    const foreignPush = await http.send("POST", `${v2}/blobs/uploads/`, { token: outsiderToken });
    ok(foreignPush.status === 403 || foreignPush.status === 404, `another owner cannot push: got ${foreignPush.status}`);
    const foreignSummary = await http.get(`/projects/${a.id}/containers/api/registry`, { token: outsiderToken });
    ok(foreignSummary.status === 403 || foreignSummary.status === 404, `another owner cannot read the registry: got ${foreignSummary.status}`);

    const detail = expectJson(await http.get(`/projects/${a.id}/containers/api`, { token }), 200, "GET service with registry");
    equal(field(detail, "registry.repository", "service detail"), registryRepository, "service detail includes the registry");
    equal(field(detail, "registry.storedBytes", "service detail"), storedBytes, "service detail reports stored bytes");
    const page = await http.get(`/app/containers?projectId=${a.id}`, { headers: { cookie: `ts_session=${token}` } });
    expectStatus(page, 200, "open the Containers dashboard with registry tags");
    ok(page.text.includes(registryRepository) && page.text.includes("e2e-reg-1"), "the dashboard lists the registry repository and tag");

    const oversizedManifest = Buffer.alloc(2 * 1024 * 1024 + 1, 0x20);
    const oversizedResp = await http.send("PUT", `${v2}/manifests/e2e-too-big`, { token, body: oversizedManifest, contentType: manifestType });
    equal(oversizedResp.status, 413, "manifest over 2 MiB is rejected with 413");

    const tokensPath = `/projects/${a.id}/containers/api/registry/tokens`;
    const pullIssued = expectJson(await http.post(tokensPath, { label: "ci-pull", scope: "pull", expiresInDays: 7 }, { token }), 201, "create pull token");
    const pullSecret = str(pullIssued["secret"], "pull token secret");
    const pullId = str(field(pullIssued, "token.id", "pull token"), "pull token id");
    ok(pullSecret.startsWith("tsr_"), "registry token uses tsr_ prefix");
    expectStatus(await http.send("GET", `${v2}/manifests/${manifestDigest}`, { token: pullSecret, headers: { accept: manifestType } }), 200, "pull token can pull manifest");
    expectStatus(await http.send("POST", `${v2}/blobs/uploads/`, { token: pullSecret }), 403, "pull token cannot push");

    const pushIssued = expectJson(await http.post(tokensPath, { label: "ci-push", scope: "push", expiresInDays: 7 }, { token }), 201, "create push token");
    const pushSecret = str(pushIssued["secret"], "push token secret");
    const pushId = str(field(pushIssued, "token.id", "push token"), "push token id");
    expectStatus(await putManifest("e2e-token-push", pushSecret), 201, "push token can publish manifest");
    expectStatus(await http.send("GET", `/v2/ts/${lowerProjectId}/other/manifests/${manifestDigest}`, { token: pushSecret }), 403, "token cannot access another service");

    const listedTokens = expectJson(await http.get(tokensPath, { token }), 200, "list registry tokens");
    ok(arr(listedTokens["tokens"], "tokens list").length >= 2, "both tokens are listed without secrets");
    expectStatus(await http.delete(`${tokensPath}/${pullId}`, { token }), 200, "revoke pull token");
    expectStatus(await http.send("GET", `${v2}/manifests/${manifestDigest}`, { token: pullSecret, headers: { accept: manifestType } }), 401, "revoked pull token is rejected immediately");
    expectStatus(await http.delete(`${tokensPath}/${pushId}`, { token }), 200, "revoke push token");

    const { readFile, stat } = await import("node:fs/promises");
    const { globSync } = await import("node:fs");
    const [backupRel] = globSync("**/system/container-ledger/latest.db", { cwd: ctx.s3Dir });
    const [hashRel] = globSync("**/system/container-ledger/latest.sha256", { cwd: ctx.s3Dir });
    ok(backupRel !== undefined && hashRel !== undefined, `container release ledger backup exists in s3Dir (${ctx.s3Dir})`);
    const dbBytes = await readFile(`${ctx.s3Dir}/${backupRel}`);
    const hashText = (await readFile(`${ctx.s3Dir}/${hashRel}`, "utf8")).trim();
    equal(createHash("sha256").update(dbBytes).digest("hex"), hashText, "container release ledger backup sha256 matches latest.db");
    ok((await stat(`${ctx.s3Dir}/${backupRel}`)).size > 0, "container release ledger backup is non-empty");
  });
}
