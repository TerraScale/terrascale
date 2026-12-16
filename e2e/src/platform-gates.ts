import { equal } from "./assert.ts";
import { expectJson, expectStatus, type HttpClient, type HttpResponse } from "./http.ts";

export const platformProjectId = "00000000000000000000000001";

export type PlatformFeature = "apps" | "containers" | "registry";

const gate = (key: PlatformFeature): string => `/projects/${platformProjectId}/auth/features/${key}`;

export function expectFeatureDisabled(res: HttpResponse, label: string): void {
  equal(expectJson(res, 403, label)["code"], "feature_disabled", `${label} is disabled by default`);
}

export async function allowPlatformFeature(http: HttpClient, ownerToken: string, userId: string, key: PlatformFeature): Promise<void> {
  expectStatus(await http.send("PUT", gate(key), { token: ownerToken, json: { enabled: false } }), 204, `${key} stays disabled for everyone else`);
  expectStatus(await http.send("PUT", gate(key), { token: ownerToken, json: { tenantId: userId, enabled: true } }), 204, `allow ${key} for one console user`);
}

export async function restorePlatformFeature(http: HttpClient, ownerToken: string, userId: string, key: PlatformFeature): Promise<void> {
  expectStatus(await http.delete(`${gate(key)}?tenantId=${encodeURIComponent(userId)}`, { token: ownerToken }), 204, `restore the ${key} default`);
}
