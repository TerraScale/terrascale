const marker = Symbol.for("terrascale.functions");
const keys = Object.keys;
const own = Object.hasOwn;
const stringify = JSON.stringify;
const parse = JSON.parse;
const descriptorOf = Object.getOwnPropertyDescriptor;
const reserved = new Set(["name", "trigger"]);

export const formatVersion = 1;

const isClass = (value) => {
  const prototype = descriptorOf(value, "prototype");
  return prototype !== undefined && prototype.writable === false;
};

const optionsOf = (name, value) => {
  const options = parse(stringify(value.options ?? {}));
  if (options === null || typeof options !== "object" || Array.isArray(options)) throw new TypeError(`handler ${name}: its options must be an object`);
  for (const key of keys(options)) {
    if (reserved.has(key)) throw new TypeError(`handler ${name}: the option ${key} is not allowed`);
  }
  return options;
};

export const readManifest = (namespace) => {
  const handlers = [];
  const versions = new Set();
  const secrets = new Set();
  const databases = new Set();
  const buckets = new Set();
  const queues = new Set();
  for (const name of keys(namespace)) {
    const value = namespace[name];
    const described = value !== null && (typeof value === "object" || typeof value === "function") && own(value, marker);
    if (!described) {
      if (typeof value === "function" && !isClass(value)) handlers.push({ name, trigger: "call" });
      continue;
    }
    versions.add(String(value[marker]));
    if (own(value, "resources")) {
      if (name !== "default") throw new TypeError(`defineFunction must be the default export, not ${name}`);
      const resources = value.resources;
      for (const item of resources.secrets) secrets.add(item);
      for (const item of resources.databases) databases.add(item);
      for (const item of resources.buckets) buckets.add(item);
      for (const item of resources.queues) queues.add(item);
      continue;
    }
    if (typeof value.handler !== "function" || typeof value.trigger !== "string") throw new TypeError(`export ${name} is not a handler made by @terrascale/functions`);
    const options = optionsOf(name, value);
    handlers.push({ name, trigger: value.trigger, ...options });
    if (value.trigger === "change" && typeof options.database === "string") databases.add(options.database);
    if (value.trigger === "queue" && typeof options.queue === "string") queues.add(options.queue);
  }
  if (versions.size > 1) throw new TypeError(`the module bundles more than one version of @terrascale/functions: ${[...versions].join(", ")}`);
  const manifest = {
    formatVersion,
    language: "javascript",
    handlers,
    secrets: [...secrets],
    databases: [...databases],
    buckets: [...buckets],
    queues: [...queues],
  };
  if (versions.size === 1) manifest.sdkVersion = [...versions][0];
  return manifest;
};
