import { spawnSync } from "node:child_process";
import fs from "node:fs";
import path from "node:path";
import { pathToFileURL } from "node:url";
import { equal, fail, ok } from "../assert.ts";
import type { CollectionChangeEvent, CollectionSubscription, SdkError, SdkResult, TerraScaleClient } from "../../../sdk/ts/dist/index.js";

export type Sdk = typeof import("../../../sdk/ts/dist/index.js");

export type AdvancedEnv = {
  readonly sdk: Sdk;
  readonly client: TerraScaleClient;
  readonly baseUrl: string;
  readonly projectId: string;
  readonly database: string;
};

const sdkRoot = path.resolve(import.meta.dirname, "..", "..", "..", "sdk", "ts");
const sdkEntry = path.join(sdkRoot, "dist", "index.js");

export const loadSdk = async (): Promise<Sdk> => {
  if (!fs.existsSync(sdkEntry)) {
    const install = fs.existsSync(path.join(sdkRoot, "node_modules")) ? null : spawnSync("npm", ["ci"], { cwd: sdkRoot, stdio: "inherit" });
    ok(install === null || install.status === 0, "npm ci in sdk/ts failed");
    const build = spawnSync("npm", ["run", "build"], { cwd: sdkRoot, stdio: "inherit" });
    ok(build.status === 0, "npm run build in sdk/ts failed");
  }
  const loaded: Sdk = await import(pathToFileURL(sdkEntry).href);
  return loaded;
};

export const must = <T>(result: SdkResult<T>, label: string): T => {
  if (!result.ok) {
    fail(`${label}: ${result.error.code} ${result.error.message} (HTTP ${String(result.error.status)})`);
  }
  return result.data;
};

export const mustFail = <T>(result: SdkResult<T>, label: string): SdkError => {
  if (result.ok) {
    fail(`${label}: expected an SDK error but the call succeeded`);
  }
  return result.error;
};

export const expectError = <T>(result: SdkResult<T>, code: string, status: number | null, label: string): SdkError => {
  const error = mustFail(result, label);
  equal({ code: error.code, status: error.status }, { code, status }, `${label} error`);
  return error;
};

export const delay = (ms: number): Promise<void> => new Promise((resolve) => setTimeout(resolve, ms));

export const sortedIds = (items: readonly { readonly id: string }[]): string[] => items.map((item) => item.id).sort();

export class EventTap {
  readonly events: CollectionChangeEvent[] = [];
  readonly #subscription: CollectionSubscription;
  #ended = false;
  #failure: string | undefined;

  constructor(subscription: CollectionSubscription) {
    this.#subscription = subscription;
    void this.#pump();
  }

  async #pump(): Promise<void> {
    try {
      for await (const event of this.#subscription) {
        this.events.push(event);
      }
    } catch (error) {
      this.#failure = error instanceof Error ? error.message : String(error);
    } finally {
      this.#ended = true;
    }
  }

  summary(): string {
    return JSON.stringify(this.events.map((event) => `${event.eventType}:${event.documentId}`));
  }

  async until(predicate: (events: readonly CollectionChangeEvent[]) => boolean, timeoutMs: number, label: string): Promise<void> {
    const deadline = Date.now() + timeoutMs;
    while (!predicate(this.events)) {
      if (this.#ended) {
        fail(`${label}: subscription ended (${this.#failure ?? JSON.stringify(this.#subscription.error)}) after ${this.summary()}`);
      }
      if (Date.now() > deadline) {
        fail(`${label}: timed out after ${timeoutMs}ms with ${this.summary()}`);
      }
      await delay(25);
    }
  }

  close(): void {
    this.#subscription.close();
  }
}
