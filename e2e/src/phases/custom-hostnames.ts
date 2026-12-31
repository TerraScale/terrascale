import { randomBytes, randomUUID } from "node:crypto";
import { mkdtemp, rm, writeFile } from "node:fs/promises";
import os from "node:os";
import path from "node:path";
import { arr, equal, obj, ok, str } from "../assert.ts";
import { CustomHostnamesMock, type CustomHostname } from "../custom-hostnames.ts";
import { expectJson, HttpClient } from "../http.ts";
import { linkToken, waitForMail } from "../mail.ts";
import type { Step } from "../runner.ts";
import { startProbedServer } from "../server-probe.ts";
import { PLATFORM_OWNER_EMAIL, reservePorts } from "../server.ts";

const secondsBetweenChecks = 2;
const delay = (ms: number): Promise<void> => new Promise((resolve) => setTimeout(resolve, ms));

type Domain = { readonly host: string; readonly verify: string };
type Https = { readonly status: string; readonly message: string; readonly challenge: string | undefined };

export async function customHostnamesStep(step: Step): Promise<void> {
  await step("custom domain certificates on two servers: verifying again starts one new check per hostname and interval, also for presses at the same moment, revives stopped and moved hostnames with their current settings, promises no check it cannot start, leaves working and foreign hostnames alone", async () => {
    const provider = await CustomHostnamesMock.start();
    const shared = await mkdtemp(path.join(os.tmpdir(), "terrascale-domains-e2e-"));
    const reservation = await reservePorts(2);
    const servers = ["gru", "fra"].map((region, index) => ({ region, internalPort: reservation.ports[index]! }));
    const file = async (name: string, content: string): Promise<string> => {
      const target = path.join(shared, name);
      await writeFile(target, content, { mode: 0o600 });
      return target;
    };
    const env = {
      TS_E2E_DNS: provider.baseUrl,
      TS_APP_CUSTOM_HOSTNAMES_FILE: await file("custom-hostnames.json", JSON.stringify({
        zoneId: "0123456789abcdef0123456789abcdef",
        zoneName: "edge-e2e.net",
        target: "apps.edge-e2e.net",
        tokenFile: await file("custom-hostnames-token", "e2e-custom-hostnames-token"),
        apiBaseUrl: provider.baseUrl,
        secondsBetweenChecks,
      })),
      TS_MASTER_KEY_FILE: await file("master-key", randomBytes(24).toString("hex")),
      TS_PEER_SECRET_FILE: await file("peer-secret", randomBytes(24).toString("hex")),
      TS_PEERS_FILE: await file("peers.json", JSON.stringify(servers.map(({ region, internalPort }) => ({ nodeId: `${region}-1`, region, host: "127.0.0.1", internalHttpPort: internalPort })))),
      TS_REPLICATION_INTERVAL_MS: "250",
      TS_INTERNAL_BIND: "127.0.0.1",
      TS_TENANCY_AUTHORITY_NODE: "gru-1",
      TS_OIDC_ISSUER: "http://domains-cluster.test",
    };
    const started = await Promise.allSettled(servers.map(({ region, internalPort }) =>
      startProbedServer(async () => ({ ...env, TS_REGION: region, TS_NODE: `${region}-1`, TS_INTERNAL_PORT: String(internalPort) }))));
    try {
      const [gru, fra] = started.map((result) => {
        if (result.status === "rejected") throw result.reason;
        return result.value;
      });
      ok(gru !== undefined && fra !== undefined, "two servers");
      const [http, other] = [new HttpClient(gru.baseUrl), new HttpClient(fra.baseUrl)];
      equal((await http.post("/auth/login/magic", { email: PLATFORM_OWNER_EMAIL })).status, 202, "owner magic link");
      const mail = await waitForMail(gru.mailDir, PLATFORM_OWNER_EMAIL, "Sign in to TerraScale", new Set());
      const token = str(expectJson(await http.post("/auth/login/magic/verify", { token: linkToken(mail, "/login/magic") }), 200, "owner sign in")["token"], "owner token");
      const projectId = str(expectJson(await http.post("/projects", { name: "domains" }, { token }), 201, "create project")["id"], "project id");
      const domains = `/projects/${projectId}/app-domains`;

      const route = async (name: string): Promise<Domain> => {
        const host = `${name}.e2e-${randomUUID().slice(0, 8)}.com`;
        const created = expectJson(await http.post(domains, { host, app: "shop", path: "/" }, { token }), 201, `route ${host}`);
        const record = obj(created["verification"], "DNS challenge");
        provider.txt.set(str(record["name"], "challenge name"), str(record["value"], "challenge value"));
        return { host, verify: `${domains}/${str(created["id"], "route id")}/verify` };
      };
      const press = async (domain: Domain, status: string, label: string, client = http): Promise<Https> => {
        const https = obj(expectJson(await client.post(domain.verify, {}, { token }), 200, label)["https"], `${label} https`);
        equal(https["status"], status, `${label}: ${String(https["message"])}`);
        const challenge = arr(https["records"] ?? [], "records").map((item) => obj(item, "record")).find((item) => String(item["name"]).startsWith("_acme-challenge."));
        return { status, message: str(https["message"], "message"), challenge: challenge === undefined ? undefined : str(challenge["value"], "challenge") };
      };
      const checks = (domain: Domain): number => provider.checks.filter((host) => host === domain.host).length;
      const report = (domain: Domain, status: string, ssl: string): CustomHostname => {
        const hostname = provider.hostnames.get(domain.host)!;
        hostname.status = status;
        hostname.ssl = { ...hostname.ssl, status: ssl };
        return hostname;
      };

      const [shop, moved, live, replaced, leaving, taken] = await Promise.all([route("shop"), route("moved"), route("live"), route("replaced"), route("leaving"), route("taken")]);
      provider.hostnames.set(taken.host, { id: randomUUID(), hostname: taken.host, custom_metadata: { terrascale_claim: "another-claim-of-this-zone" }, status: "active", ssl: { method: "txt", type: "dv", status: "validation_timed_out" } });
      const registered = Date.now();
      const first = await press(shop, "pending", "request the certificate");
      ok(first.challenge !== undefined, "the certificate challenge is shown");
      await Promise.all([moved, live, replaced, leaving].map((domain) => press(domain, "pending", "request the certificate")));
      const refused = await press(taken, "failed", "a hostname registered outside this claim");
      ok(refused.message.includes("was not adopted"), `foreign hostname: ${refused.message}`);
      const deadline = Date.now() + 20_000;
      while ((await other.get(domains, { token })).status !== 200 || arr(expectJson(await other.get(domains, { token }), 200, "domains on the second server")["items"], "domains").length < 6) {
        ok(Date.now() < deadline, "the second server knows the six domains");
        await delay(100);
      }
      const spaced = (domain: Domain, since: number, before: number): boolean =>
        checks(domain) - before <= Math.floor((Date.now() - since) / (secondsBetweenChecks * 1000));
      await Promise.all([press(shop, "pending", "press right after the request"), press(shop, "pending", "press right after the request", other)]);
      ok(spaced(shop, registered, 1), `the request itself counts as a check, got ${checks(shop)} checks`);

      const settings = { min_tls_version: "1.3", http2: "on" };
      const stoppedHostname = report(shop, "pending", "validation_timed_out");
      stoppedHostname.ssl = { ...stoppedHostname.ssl, settings, validation_errors: [{ message: "no TXT record found" }] };
      report(moved, "moved", "deleted");
      report(live, "active_redeploying", "active");
      report(leaving, "pending_deletion", "active");
      report(replaced, "active", "deactivating");
      provider.restarts = false;
      await delay(secondsBetweenChecks * 1000);

      const [before, burst] = [checks(shop), Date.now()];
      const answers = await Promise.all(Array.from({ length: 12 }, (_, index) => press(shop, "failed", "the provider still reports the stopped check", index % 2 === 0 ? http : other)));
      ok(checks(shop) > before && spaced(shop, burst, before + 1), `presses at the same moment on both servers start one check, got ${checks(shop) - before}`);
      for (const { message } of answers) {
        ok(message.includes("verify the hostname again to start a new check") && message.includes("no TXT record found"), `the message names the cause and the next step: ${message}`);
      }

      provider.restarts = true;
      await press(live, "ready", "a working hostname that is being redeployed");
      for (const domain of [leaving, replaced]) {
        const { message } = await press(domain, "failed", "the provider removes the hostname or its certificate");
        ok(!message.includes("new check") && message.includes("add it again"), `no check is promised: ${message}`);
      }
      equal([live, leaving, replaced, taken].map(checks), [1, 1, 1, 0], "working, leaving and foreign hostnames are not changed");
      await press(moved, "pending", "verify again after the domain left the provider");
      equal(checks(moved), 2, "a moved hostname is checked again");
      await delay(secondsBetweenChecks * 1000);
      const again = await press(shop, "pending", "verify again after the interval", other);
      ok(again.challenge !== undefined && again.challenge !== first.challenge, "the new challenge is shown");
      equal(provider.patches.at(-1), { ssl: { method: "txt", type: "dv", settings } }, "the new check keeps the hostname's current settings");
    } finally {
      await Promise.all(started.map((result) => (result.status === "fulfilled" ? result.value.stop() : undefined)));
      await provider.close();
      await reservation.release();
      await rm(shared, { recursive: true, force: true });
    }
  });
}
