import { createEnv, type GuestEnv } from "./context.ts";
import { readInputFrame, writeOutputFrame } from "./host.ts";
import { installPolyfills } from "./polyfills.ts";
import { resetTelemetryScope } from "./telemetry.ts";
import type { JsonObject, TenantMeta } from "./types.ts";

export interface StartInput {
  readonly instance: { readonly id: string; readonly key?: string };
  readonly tenant: TenantMeta | null;
  readonly version: string;
}

export interface StopInput {
  readonly reason: "idle" | "age" | "memory" | "deploy" | "shutdown" | "evicted";
}

type Hook<T> = (input: T, env: GuestEnv) => void | Promise<void>;

async function invoke<T>(hook: Hook<T>): Promise<number> {
  installPolyfills();
  resetTelemetryScope();
  const frame = readInputFrame<T & JsonObject>();
  if (!frame.ok) throw new Error(frame.error.message);
  await hook(frame.data.meta, createEnv());
  const written = writeOutputFrame({ ok: true }, undefined, frame.data.format);
  if (!written.ok) throw new Error(written.error.message);
  return 0;
}

export function onStart(hook: Hook<StartInput>): Promise<number> {
  return invoke(hook);
}

export function onStop(hook: Hook<StopInput>): Promise<number> {
  return invoke(hook);
}
