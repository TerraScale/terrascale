(function (N) {
  "use strict";
  const freeze = Object.freeze;
  const stringify = JSON.stringify;

  class UserError extends Error {
    constructor(code, message, status) {
      super(message === undefined ? String(code) : String(message));
      this.name = "UserError";
      this.code = String(code);
      this.status = Number.isInteger(status) && status >= 400 && status <= 499 ? status : 400;
    }
  }
  class HostError extends Error {
    constructor(op, kind, answer) {
      super(typeof answer.message === "string" ? answer.message : `${op} answered ${kind}`);
      this.name = kind === "conflict" ? "ConflictError" : kind === "denied" ? "PermissionError" : "HostError";
      this.kind = String(kind);
      this.code = String(kind);
      this.capability = typeof answer.capability === "string" ? answer.capability : String(op).split(".")[0];
      if (typeof answer.scope === "string") this.scope = answer.scope;
    }
  }

  const unwrap = (op, answer, nullKinds) => {
    if (answer === null || typeof answer !== "object") throw new HostError(op, "invalid", { message: `${op} returned no answer` });
    if (nullKinds.includes(answer.kind)) return null;
    if (answer.kind === "ok" || answer.kind === "document" || answer.kind === "value") return answer.value;
    if (answer.kind === "documents") return answer.value.items;
    throw new HostError(op, answer.kind, answer);
  };
  const call = async (op, request, nullKinds = []) => unwrap(op, await N.host(op, request, undefined), nullKinds);
  const callSync = (op, request, nullKinds = []) => unwrap(op, N.hostSync(op, request), nullKinds);
  const options = (o) => (o && typeof o === "object" ? o : {});

  const collection = (database, name, tenant) => freeze({
    get: (id) => call("db.get", { database, collection: name, id: String(id), tenant }, ["notFound"]),
    query: (query = {}) => call("db.query", { database, collection: name, query, tenant }),
    search: (search) => call("db.search", { database, collection: name, search, tenant }),
    vectorSearch: (vector) => call("db.vector", { database, collection: name, vector, tenant }),
    aggregate: (aggregate) => call("db.aggregate", { database, collection: name, aggregate, tenant }),
    insert: (data, o) => call("db.write", { database, tenant, write: { op: "insert", collection: name, id: options(o).id ?? null, data } }),
    update: (id, data, o) => call("db.write", { database, tenant, write: { op: "update", collection: name, id: String(id), data, expectedVersion: options(o).expectedVersion ?? null } }),
    upsert: (id, data, o) => call("db.write", { database, tenant, write: { op: "upsert", collection: name, id: String(id), data, expectedVersion: options(o).expectedVersion ?? null } }),
    delete: (id, o) => call("db.write", { database, tenant, write: { op: "delete", collection: name, id: String(id), data: null, expectedVersion: options(o).expectedVersion ?? null } }, ["notFound"]),
  });

  const queueRequest = (queue, payload, o) => {
    const opts = options(o);
    const req = {
      queue: String(queue),
      payload: payload === undefined ? null : payload,
    };
    if (opts.delayMs !== undefined) req.delayMs = opts.delayMs;
    if (opts.deliverAt !== undefined) req.deliverAt = opts.deliverAt;
    if (opts.deduplicationId !== undefined) req.deduplicationId = opts.deduplicationId;
    else if (opts.key !== undefined) req.key = opts.key;
    if (opts.group !== undefined) req.group = opts.group;
    return req;
  };

  const transactionApi = (id) => {
    const write = (op, name, docId, data, o) => callSync("tx.write", { transaction: id, write: { op, collection: name, id: docId === undefined || docId === null ? null : String(docId), data: data ?? null, expectedVersion: options(o).expectedVersion ?? null } });
    const enqueue = (queue, payload, o) => callSync("tx.enqueue", { transaction: id, ...queueRequest(queue, payload, o) });
    return freeze({
      get: (name, docId) => call("tx.get", { transaction: id, collection: name, id: String(docId) }, ["notFound"]),
      query: (name, query = {}) => call("tx.query", { transaction: id, collection: name, query }),
      insert: (name, data, o) => write("insert", name, options(o).id, data, o),
      update: (name, docId, data, o) => write("update", name, docId, data, o),
      upsert: (name, docId, data, o) => write("upsert", name, docId, data, o),
      delete: (name, docId, o) => write("delete", name, docId, null, o),
      enqueue,
      send: enqueue,
    });
  };

  const transaction = async (database, fn, o) => {
    const tenant = options(o).tenant ?? null;
    const attempts = Math.max(1, Math.min(5, options(o).attempts ?? 5));
    for (let attempt = 1; ; attempt++) {
      const begun = await call("tx.begin", { database, tenant });
      const id = begun.transaction;
      let value;
      try {
        value = await fn(transactionApi(id));
      } catch (error) {
        try { N.hostSync("tx.abort", { transaction: id }); } catch { }
        throw error;
      }
      const committed = await N.host("tx.commit", { transaction: id }, undefined);
      if (committed.kind === "committed" || committed.kind === "ok") return value;
      if (committed.kind !== "conflict" || attempt >= attempts) throw new HostError("tx.commit", committed.kind, committed);
      await new Promise((resolve) => setTimeout(resolve, Math.floor(Math.random() * 20 * attempt)));
    }
  };

  const db = (database, o) => {
    const tenant = options(o).tenant ?? null;
    return freeze({ collection: (name) => collection(database, name, tenant), transaction: (fn, t) => transaction(database, fn, { tenant, ...options(t) }) });
  };
  db.get = (database, name, id, o) => collection(database, name, options(o).tenant ?? null).get(id);
  db.query = (database, name, query, o) => collection(database, name, options(o).tenant ?? null).query(query);
  db.search = (database, name, search, o) => collection(database, name, options(o).tenant ?? null).search(search);
  db.vectorSearch = (database, name, vector, o) => collection(database, name, options(o).tenant ?? null).vectorSearch(vector);
  db.aggregate = (database, name, aggregate, o) => collection(database, name, options(o).tenant ?? null).aggregate(aggregate);
  db.insert = (database, name, data, o) => collection(database, name, options(o).tenant ?? null).insert(data, o);
  db.update = (database, name, id, data, o) => collection(database, name, options(o).tenant ?? null).update(id, data, o);
  db.upsert = (database, name, id, data, o) => collection(database, name, options(o).tenant ?? null).upsert(id, data, o);
  db.delete = (database, name, id, o) => collection(database, name, options(o).tenant ?? null).delete(id, o);
  db.transaction = transaction;
  freeze(db);

  const laterAsync = (name) => async () => { throw N.notAvailable(name); };
  const fileObject = (value) => {
    if (value === null || typeof value !== "object") return value;
    const decode = () => N.base64Decode(value.base64 || "");
    return freeze({
      key: value.key,
      contentType: value.contentType,
      size: value.size,
      base64: value.base64,
      bytes: async () => decode(),
      arrayBuffer: async () => { const b = decode(); return b.buffer.slice(b.byteOffset, b.byteOffset + b.byteLength); },
      text: async () => N.utf8Decode(decode(), false),
      json: async () => JSON.parse(N.utf8Decode(decode(), false)),
    });
  };
  const files = freeze({
    get: async (bucket, key) => fileObject(await call("files.get", { bucket: String(bucket), key: String(key) }, ["notFound"])),
    put: (bucket, key, data, o) => {
      const opts = options(o);
      const req = { bucket: String(bucket), key: String(key) };
      if (opts.contentType !== undefined) req.contentType = String(opts.contentType);
      if (typeof data === "string") req.text = data;
      else if (data instanceof ArrayBuffer || ArrayBuffer.isView(data)) req.base64 = N.base64Encode(N.toBytes(data));
      else if (data === null || data === undefined) req.text = "";
      else req.text = String(data);
      return call("files.put", req);
    },
    delete: (bucket, key) => call("files.delete", { bucket: String(bucket), key: String(key) }, ["notFound"]),
    list: (bucket, o) => {
      const opts = options(o);
      const req = { bucket: String(bucket) };
      if (opts.prefix !== undefined) req.prefix = String(opts.prefix);
      if (opts.limit !== undefined) req.limit = opts.limit;
      if (opts.cursor !== undefined) req.cursor = String(opts.cursor);
      return call("files.list", req);
    },
    signedUrl: (bucket, key, o) => {
      const opts = options(o);
      const req = { bucket: String(bucket), key: String(key) };
      if (opts.expiresInSeconds !== undefined) req.expiresInSeconds = opts.expiresInSeconds;
      else if (opts.expiresIn !== undefined) req.expiresInSeconds = opts.expiresIn;
      if (opts.disposition !== undefined) req.disposition = String(opts.disposition);
      return call("files.signed-url", req);
    },
  });
  const enqueue = (queue, payload, o) => call("queue.enqueue", queueRequest(queue, payload, o));
  const queue = freeze({ enqueue, send: enqueue });

  N.makeFetchError = (answer) => {
    if (answer && answer.kind === "timed_out") {
      const error = new DOMException(typeof answer.message === "string" ? answer.message : "The fetch timed out.", "TimeoutError");
      error.code = "timed_out";
      return error;
    }
    if (answer && answer.kind === "blocked") {
      return new HostError("fetch", answer.code || "blocked", answer);
    }
    return new HostError("fetch", (answer && answer.kind) || "failed", answer || {});
  };

  const log = (level) => (message, fields) => N.log(level, fields === undefined ? [message] : [message, fields]);

  N.makeContext = (info, trigger) => {
    const settings = freeze({ ...info.settings });
    return freeze({
      db,
      files,
      secrets: freeze({ get: (name) => callSync("secrets.get", { name: String(name) }, ["notFound"]) }),
      settings,
      fetch: globalThis.fetch,
      log: freeze({ debug: log("debug"), info: log("info"), warn: log("warn"), error: log("error") }),
      functions: freeze({
        call: (target, args) => call("functions.call", { function: String(target), args: args === undefined ? null : args }),
        runAfter: laterAsync("ctx.functions"),
      }),
      queue,
      invocation: freeze({ id: info.invocationId, attempt: info.attempt, trigger, function: info.functionName, version: info.versionId, callDepth: info.callDepth, startedAt: info.startedAt }),
      UserError,
    });
  };

  N.resolveExport = (namespace, name) => {
    const value = namespace[name];
    if (!Object.hasOwn(namespace, name)) return null;
    if (typeof value === "function") return { kind: "function", fn: value, self: undefined };
    if (value && typeof value === "object") {
      if (typeof value.handler === "function") return { kind: "handler", fn: value.handler, self: value };
    }
    return null;
  };

  N.classify = (error) => error instanceof UserError ? "user" : error instanceof HostError ? "host" : "plain";

  N.track = (value) => {
    const state = { done: false, ok: false, value: undefined };
    Promise.resolve(value).then((v) => { state.done = true; state.ok = true; state.value = v; }, (e) => { state.done = true; state.ok = false; state.value = e; });
    return state;
  };

  N.makeRequest = (event) => {
    const method = String(event.method || "GET").toUpperCase();
    const init = { method, headers: event.headers || [] };
    if (event.bodyBase64 && method !== "GET" && method !== "HEAD") {
      init.body = N.base64Decode(event.bodyBase64);
    }
    return new N.Request(String(event.url), init);
  };

  N.readHttpResponse = (value) => {
    if (value instanceof N.Response) {
      const raw = N.bodyOf(value);
      const headers = [];
      for (const [name, headerVal] of value.headers) headers.push([name, headerVal]);
      return {
        status: value.status,
        headers,
        bodyBase64: raw && raw.byteLength > 0 ? N.base64Encode(raw) : "",
      };
    }
    if (typeof value === "string") {
      return {
        status: 200,
        headers: [["content-type", "text/plain; charset=utf-8"]],
        bodyBase64: value.length > 0 ? N.base64Encode(N.utf8Encode(value)) : "",
      };
    }
    const text = JSON.stringify(value === undefined ? null : value);
    return {
      status: 200,
      headers: [["content-type", "application/json; charset=utf-8"]],
      bodyBase64: N.base64Encode(N.utf8Encode(text === undefined ? "null" : text)),
    };
  };

  N.UserError = UserError;
  N.HostError = HostError;
})(__native);
