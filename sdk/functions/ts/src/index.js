export const SDK_VERSION = "0.1.0";

const marker = Symbol.for("terrascale.functions");

const plain = (value, what) => {
  if (value === undefined) return {};
  if (value === null || typeof value !== "object" || Array.isArray(value)) throw new TypeError(`${what} must be an object`);
  return JSON.parse(JSON.stringify(value));
};

const describe = (trigger, options, handler) => {
  if (typeof handler !== "function") throw new TypeError(`the ${trigger} handler must be a function`);
  return Object.freeze({ [marker]: SDK_VERSION, trigger, options: Object.freeze(options), handler });
};

const names = (value, what) => {
  if (value === undefined) return [];
  if (!Array.isArray(value) || value.some((item) => typeof item !== "string" || item.length === 0)) throw new TypeError(`${what} must be a list of names`);
  return [...new Set(value)];
};

export const call = (options, handler) =>
  typeof options === "function" ? describe("call", {}, options) : describe("call", plain(options, "call options"), handler);

export const http = (options, handler) => describe("http", plain(options, "http options"), handler);

export const schedule = (cron, options, handler) => {
  if (typeof cron !== "string") throw new TypeError("schedule needs a cron expression");
  return typeof options === "function"
    ? describe("schedule", { cron }, options)
    : describe("schedule", { ...plain(options, "schedule options"), cron }, handler);
};

export const onChange = (options, handler) => describe("change", plain(options, "change options"), handler);

export const onQueue = (options, handler) => describe("queue", plain(options, "queue options"), handler);

export const job = (handler) => describe("job", {}, handler);

export const defineFunction = (resources = {}) => {
  const value = plain(resources, "defineFunction resources");
  return Object.freeze({
    [marker]: SDK_VERSION,
    resources: Object.freeze({
      secrets: names(value.secrets, "secrets"),
      databases: names(value.databases, "databases"),
      buckets: names(value.buckets, "buckets"),
      queues: names(value.queues, "queues"),
    }),
  });
};
