import { randomUUID } from "node:crypto";
import type { IncomingHttpHeaders } from "node:http";
import { equal, ok, str } from "../assert.ts";
import type { Context } from "../context.ts";
import { WebhookReceiver } from "../receiver.ts";
import type { Step } from "../runner.ts";
import type { FetchLike, SdkResult } from "../../../sdk/ts/dist/index.js";
import { sdksAdvancedDataSteps } from "./sdks-advanced-data.ts";
import { expectError, loadSdk, must, type AdvancedEnv } from "./sdks-advanced-support.ts";

const ownerPassword = "sdk-advanced-horse-battery";

const headerOf = (headers: IncomingHttpHeaders, name: string): string => {
  const value = headers[name];
  return str(typeof value === "string" ? value : undefined, `header ${name}`);
};

export async function sdksAdvancedPhase(ctx: Context, step: Step): Promise<void> {
  const suffix = randomUUID().slice(0, 8);
  let current: AdvancedEnv | undefined;
  const env = (): AdvancedEnv => {
    ok(current !== undefined, "sdk advanced bootstrap did not complete");
    return current;
  };

  await step("bootstrap: register a fresh SDK owner with a project, database and bucket", async () => {
    const sdk = await loadSdk();
    const client = sdk.createClient({ url: ctx.http.baseUrl });
    must(await client.auth.register({ email: `sdkadv-${suffix}@example.com`, password: ownerPassword, name: "SDK Advanced" }), "auth.register");
    const project = must(await client.projects.create("sdk_advanced"), "projects.create");
    must(await client.projects.createDatabase(project.id, "advdb"), "projects.createDatabase");
    must(await client.db(project.id, "advdb").createCollection(sdk.defineCollection({ name: "notes", mode: "schemaless" })), "create notes");
    must(await client.files(project.id).createBucket("advfiles"), "createBucket advfiles");
    current = { sdk, client, baseUrl: ctx.http.baseUrl, projectId: project.id, database: "advdb" };
  });

  await step("dot-segment traversal is rejected locally with validation_error and zero HTTP requests", async () => {
    const { sdk, client, baseUrl, projectId, database } = env();
    let calls = 0;
    const counting: FetchLike = async (input, init) => {
      calls += 1;
      return fetch(input, init);
    };
    const guarded = sdk.createClient({ url: baseUrl, token: client.token, fetch: counting });
    const db = guarded.db(projectId, database);
    const files = guarded.files(projectId);
    const attempts: readonly (readonly [string, SdkResult<unknown>])[] = [
      ["collection.delete('..')", await db.collection("notes").delete("..")],
      ["collection.get('.')", await db.collection("notes").get(".")],
      ["db.dropCollection('..')", await db.dropCollection("..")],
      ["collection('..').drop()", await db.collection("..").drop()],
      ["files.deleteObject('x/../..')", await files.deleteObject("advfiles", "x/../..")],
      ["bucket.get('a/./b')", await files.bucket("advfiles").get("a/./b")],
      ["files.headObject('../escape')", await files.headObject("advfiles", "../escape")],
    ];
    for (const [label, result] of attempts) {
      const error = expectError(result, "validation_error", null, label);
      equal(error.kind, "invalid", `${label} kind`);
      ok(error.message.includes("'.' and '..'"), `${label} message must explain the dot-segment rule: ${error.message}`);
    }
    equal(calls, 0, "dot-segment calls must not reach fetch");
    expectError(await db.collection("notes").get("missing_doc"), "document_not_found", 404, "control request");
    equal(calls, 1, "the counting fetch must observe the control request");
  });

  await step("verifyWebhookSignature validates live deliveries, rotateSecret dual-signs with old and new secrets", async () => {
    const { sdk, client, projectId, database } = env();
    const receiver = await WebhookReceiver.start();
    const hooks = client.webhooks(projectId);
    let hookId: string | undefined;
    try {
      const created = must(await hooks.create({ url: receiver.url, events: ["document.created"] }), "webhooks.create");
      hookId = created.id;
      const oldSecret = created.secret;
      const notes = client.db(projectId, database).collection("notes");
      must(await notes.insert({ id: "wh_before", body: "first" }), "insert wh_before");
      const first = await receiver.waitFor((h) => h.headers["x-terrascale-event"] === "document.created" && h.body.includes("wh_before"), 10_000, "pre-rotation delivery");
      const firstHeader = headerOf(first.headers, sdk.WEBHOOK_SIGNATURE_HEADER);
      equal(sdk.parseWebhookSignature(firstHeader)?.signatures.length, 1, "pre-rotation signature count");
      equal(must(await sdk.verifyWebhookSignature(oldSecret, firstHeader, first.body), "verify pre-rotation").signatureIndex, 0, "pre-rotation signatureIndex");
      expectError(await sdk.verifyWebhookSignature(oldSecret, firstHeader, `${first.body} `), "signature_mismatch", null, "tampered pre-rotation payload");
      expectError(await sdk.verifyWebhookSignature("whsec_wrong", firstHeader, first.body), "signature_mismatch", null, "wrong secret");
      expectError(await sdk.verifyWebhookSignature(oldSecret, undefined, first.body), "signature_missing", null, "missing header");
      expectError(await sdk.verifyWebhookSignature(oldSecret, "v1=nothex", first.body), "signature_malformed", null, "malformed header");
      expectError(
        await sdk.verifyWebhookSignature(oldSecret, firstHeader, first.body, { now: Date.now() + 3_600_000 }),
        "signature_expired",
        null,
        "expired timestamp",
      );
      const rotated = must(await hooks.rotateSecret(created.id), "webhooks.rotateSecret");
      const newSecret = rotated.secret;
      ok(newSecret.startsWith("whsec_") && newSecret !== oldSecret, "rotateSecret must issue a distinct whsec_ secret");
      equal(rotated.id, created.id, "rotated.id");
      ok(Date.parse(rotated.previousSecretExpiresAt) > Date.now(), `previousSecretExpiresAt must be in the future: ${rotated.previousSecretExpiresAt}`);
      must(await notes.insert({ id: "wh_after", body: "second" }), "insert wh_after");
      const second = await receiver.waitFor((h) => h.headers["x-terrascale-event"] === "document.created" && h.body.includes("wh_after"), 10_000, "post-rotation delivery");
      const dual = headerOf(second.headers, sdk.WEBHOOK_SIGNATURE_HEADER);
      ok(/^t=[0-9]+,v1=[0-9a-f]{64},v1=[0-9a-f]{64}$/.test(dual), `post-rotation header must carry dual v1 signatures: ${dual}`);
      equal(sdk.parseWebhookSignature(dual)?.signatures.length, 2, "post-rotation signature count");
      equal(must(await sdk.verifyWebhookSignature(newSecret, dual, second.body), "verify with new secret").signatureIndex, 0, "new secret signatureIndex");
      equal(must(await sdk.verifyWebhookSignature(oldSecret, dual, second.body), "verify with old secret").signatureIndex, 1, "old secret signatureIndex");
      const bytes = new TextEncoder().encode(second.body);
      must(await sdk.verifyWebhookSignature(newSecret, dual, bytes), "verify Uint8Array payload");
      const tampered = second.body.replace("wh_after", "wh_forged");
      expectError(await sdk.verifyWebhookSignature(newSecret, dual, tampered), "signature_mismatch", null, "tampered payload with new secret");
      expectError(await sdk.verifyWebhookSignature(oldSecret, dual, tampered), "signature_mismatch", null, "tampered payload with old secret");
    } finally {
      if (hookId !== undefined) {
        await hooks.delete(hookId);
      }
      await receiver.close();
    }
  });

  await step("scoped API keys: read-only key reads but cannot write (insufficient_scope); rotateKey retires the old secret", async () => {
    const { sdk, client, baseUrl, projectId, database } = env();
    const owner = client.db(projectId, database).collection("notes");
    must(await owner.insert({ id: "scoped_seed", body: "visible" }), "owner insert scoped_seed");
    const created = must(await client.projects.createKey(projectId, "sdk-reader", { scopes: ["read"] }), "projects.createKey read");
    equal(created.key.scopes, ["read"], "created key scopes");
    const reader = sdk.createClient({ url: baseUrl, apiKey: created.secret });
    const readerNotes = reader.db(projectId, database).collection("notes");
    equal(must(await readerNotes.get("scoped_seed"), "reader get").data, { body: "visible" }, "reader get data");
    equal(must(await readerNotes.query().where("body", "eq", "visible").run(), "reader query").items.length, 1, "reader query count");
    expectError(await readerNotes.insert({ id: "scoped_denied", body: "nope" }), "insufficient_scope", 403, "reader insert");
    expectError(await readerNotes.update("scoped_seed", { body: "changed" }), "insufficient_scope", 403, "reader update");
    expectError(await reader.files(projectId).bucket("advfiles").put("denied.txt", "nope"), "insufficient_scope", 403, "reader put object");
    expectError(await reader.webhooks(projectId).list(), "insufficient_scope", 403, "reader list webhooks");
    expectError(await owner.get("scoped_denied"), "document_not_found", 404, "denied insert must not persist");
    const rotated = must(await client.projects.rotateKey(projectId, created.key.id), "projects.rotateKey");
    ok(rotated.secret !== created.secret, "rotateKey must issue a new secret");
    equal(rotated.key.scopes, ["read"], "rotated key keeps its scopes");
    expectError(await readerNotes.get("scoped_seed"), "unauthorized", 401, "old secret after rotation");
    const rotatedReader = sdk.createClient({ url: baseUrl, apiKey: rotated.secret }).db(projectId, database).collection("notes");
    equal(must(await rotatedReader.get("scoped_seed"), "rotated reader get").data, { body: "visible" }, "rotated reader data");
    expectError(await rotatedReader.insert({ id: "scoped_denied", body: "nope" }), "insufficient_scope", 403, "rotated reader insert");
    must(await client.projects.revokeKey(projectId, rotated.key.id), "projects.revokeKey");
    expectError(await rotatedReader.get("scoped_seed"), "unauthorized", 401, "revoked secret");
  });

  const lifecycleEmail = `sdkadv-life-${suffix}@example.com`;
  const firstPassword = "lifecycle-first-password";
  const secondPassword = "lifecycle-second-password";
  let lifecycleUserId = "";

  await step("account: updateMe, listSessions and changePassword revoke the other sessions", async () => {
    const { sdk, baseUrl } = env();
    const first = sdk.createClient({ url: baseUrl });
    const registered = must(await first.auth.register({ email: lifecycleEmail, password: firstPassword, name: "Lifecycle" }), "register lifecycle user");
    lifecycleUserId = registered.user.id;
    const second = sdk.createClient({ url: baseUrl });
    must(await second.auth.login({ email: lifecycleEmail, password: firstPassword }), "second login");
    equal(must(await first.auth.updateMe({ name: "Lifecycle Renamed" }), "auth.updateMe").name, "Lifecycle Renamed", "updateMe name");
    equal(must(await second.auth.me(), "second me").name, "Lifecycle Renamed", "profile visible from second session");
    const sessions = must(await first.auth.listSessions(), "auth.listSessions");
    ok(sessions.length >= 2, `listSessions must include both sessions, got ${sessions.length}`);
    equal(sessions.filter((s) => s.current).length, 1, "exactly one session is current");
    const changed = must(await first.auth.changePassword({ currentPassword: firstPassword, newPassword: secondPassword }), "auth.changePassword");
    equal(changed.changed, true, "changePassword.changed");
    ok(changed.revokedSessions >= 1, `changePassword must revoke the other session, got ${changed.revokedSessions}`);
    expectError(await second.auth.me(), "unauthorized", 401, "second session after password change");
    equal(must(await first.auth.me(), "first me after password change").id, lifecycleUserId, "current session survives password change");
    expectError(await sdk.createClient({ url: baseUrl }).auth.login({ email: lifecycleEmail, password: firstPassword }), "invalid_credentials", 401, "login with old password");
  });

  await step("account: projects.get/update, logoutAll revokes every session, deleteMe removes the account", async () => {
    const { sdk, baseUrl } = env();
    const third = sdk.createClient({ url: baseUrl });
    must(await third.auth.login({ email: lifecycleEmail, password: secondPassword }), "login with new password");
    const project = must(await third.projects.create("lifecycle_app"), "lifecycle projects.create");
    equal(must(await third.projects.get(project.id), "projects.get").ownerId, lifecycleUserId, "project ownerId");
    equal(must(await third.projects.update(project.id, { name: "lifecycle_renamed" }), "projects.update").name, "lifecycle_renamed", "updated name");
    equal(must(await third.projects.get(project.id), "projects.get after update").name, "lifecycle_renamed", "persisted name");
    const fourth = sdk.createClient({ url: baseUrl });
    must(await fourth.auth.login({ email: lifecycleEmail, password: secondPassword }), "fourth login");
    const revoked = must(await third.auth.logoutAll(), "auth.logoutAll");
    ok(revoked.revoked >= 2, `logoutAll must revoke every session, got ${revoked.revoked}`);
    equal(third.token, null, "logoutAll clears the client token");
    expectError(await fourth.auth.me(), "unauthorized", 401, "fourth session after logoutAll");
    const last = sdk.createClient({ url: baseUrl });
    must(await last.auth.login({ email: lifecycleEmail, password: secondPassword }), "login before deleteMe");
    const deleted = must(await last.auth.deleteMe(), "auth.deleteMe");
    equal({ id: deleted.id, deleted: deleted.deleted, deletedProjects: deleted.deletedProjects }, { id: lifecycleUserId, deleted: true, deletedProjects: 1 }, "deleteMe result");
    equal(last.token, null, "deleteMe clears the client token");
    expectError(await sdk.createClient({ url: baseUrl }).auth.login({ email: lifecycleEmail, password: secondPassword }), "invalid_credentials", 401, "login after deleteMe");
  });

  await sdksAdvancedDataSteps(env, step);
}
