import fs from "node:fs";
import { equal } from "./assert.ts";
import { expectJson, expectStatus, type HttpClient } from "./http.ts";
import { allowPlatformFeature, expectFeatureDisabled } from "./platform-gates.ts";
import { containerAllowlistFile } from "./server.ts";

const delay = (ms: number): Promise<void> => new Promise((resolve) => setTimeout(resolve, ms));

export type CrossRegionRelease = {
  readonly gru: HttpClient;
  readonly fra: HttpClient;
  readonly gruDataDir: string;
  readonly projectId: string;
  readonly token: string;
  readonly userId: string;
  readonly platformOwnerToken: string;
};

export async function sharedCrossRegionRelease(input: CrossRegionRelease): Promise<void> {
  const { gru, fra, projectId, token } = input;
  const repository = "registry.example.com/e2e/api";
  fs.writeFileSync(containerAllowlistFile(input.gruDataDir), JSON.stringify({ services: [{ projectId, service: "api", repository, region: "gru" }] }));
  const release = (client: HttpClient) => client.post(`/projects/${projectId}/containers/api/deploy`,
    { image: `${repository}@sha256:${"a".repeat(64)}`, expectedVersion: 0 }, { token, headers: { "idempotency-key": "cross-region-release" } });
  expectFeatureDisabled(await release(gru), "release before the platform owner allows containers");
  await allowPlatformFeature(gru, input.platformOwnerToken, input.userId, "containers");
  const deadline = Date.now() + 5_000;
  let forwarded = await release(fra);
  while (forwarded.status === 403 && Date.now() < deadline) {
    await delay(50);
    forwarded = await release(fra);
  }
  expectStatus(forwarded, 202, "fra-1 forwards the owner request to gru-1");
  equal(expectJson(await release(gru), 200, "retry at the authority")["replayed"], true, "both regions share one release");
}
