import { isDeepStrictEqual, inspect } from "node:util";

export class AssertionFailure extends Error {
  override name = "AssertionFailure";
}

export type JsonObject = { readonly [key: string]: unknown };

const show = (value: unknown): string => inspect(value, { depth: 6, breakLength: 120 });

export function fail(message: string): never {
  throw new AssertionFailure(message);
}

export function ok(condition: unknown, message: string): asserts condition {
  if (!condition) {
    fail(message);
  }
}

export function equal<T>(actual: unknown, expected: T, label: string): asserts actual is T {
  if (!isDeepStrictEqual(actual, expected)) {
    fail(`${label}: expected ${show(expected)} but got ${show(actual)}`);
  }
}

export function isObject(value: unknown): value is JsonObject {
  return typeof value === "object" && value !== null && !Array.isArray(value);
}

export function obj(value: unknown, label: string): JsonObject {
  if (!isObject(value)) {
    fail(`${label}: expected JSON object but got ${show(value)}`);
  }
  return value;
}

export function arr(value: unknown, label: string): readonly unknown[] {
  if (!Array.isArray(value)) {
    fail(`${label}: expected JSON array but got ${show(value)}`);
  }
  return value;
}

export function str(value: unknown, label: string): string {
  if (typeof value !== "string" || value.length === 0) {
    fail(`${label}: expected non-empty string but got ${show(value)}`);
  }
  return value;
}

export function num(value: unknown, label: string): number {
  if (typeof value !== "number" || Number.isNaN(value)) {
    fail(`${label}: expected number but got ${show(value)}`);
  }
  return value;
}

export function close(actual: unknown, expected: number, label: string): void {
  const value = num(actual, label);
  ok(Math.abs(value - expected) < 1e-9, `${label}: expected ${expected} but got ${value}`);
}

export function field(value: unknown, path: string, label: string): unknown {
  let current: unknown = value;
  for (const segment of path.split(".")) {
    current = obj(current, `${label} -> ${segment}`)[segment];
  }
  return current;
}
