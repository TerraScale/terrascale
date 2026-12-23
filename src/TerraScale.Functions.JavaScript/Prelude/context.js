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

  const transactionApi = (id) => {
    const write = (op, name, docId, data, o) => callSync("tx.write", { transaction: id, write: { op, collection: name, id: docId === undefined || docId === null ? null : String(docId), data: data ?? null, expectedVersion: options(o).expectedVersion ?? null } });
    return freeze({
      get: (name, docId) => call("tx.get", { transaction: id, collection: name, id: String(docId) }, ["notFound"]),
      query: (name, query = {}) => call("tx.query", { transaction: id, collection: name, query }),
      insert: (name, data, o) => write("insert", name, options(o).id, data, o),
      update: (name, docId, data, o) => write("update", name, docId, data, o),
      upsert: (name, docId, data, o) => write("upsert", name, docId, data, o),
      delete: (name, docId, o) => write("delete", name, docId, null, o),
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

  const later = (name) => () => { throw N.notAvailable(name); };
  const laterAsync = (name) => async () => { throw N.notAvailable(name); };
  const files = freeze({ get: laterAsync("ctx.files"), put: laterAsync("ctx.files"), delete: laterAsync("ctx.files"), list: laterAsync("ctx.files"), signedUrl: laterAsync("ctx.files") });

  const log = (level) => (message, fields) => N.log(level, fields === undefined ? [message] : [message, fields]);

  N.makeContext = (info, trigger) => {
    const settings = freeze({ ...info.settings });
    return freeze({
      db,
      files,
      secrets: freeze({ get: later("ctx.secrets") }),
      settings,
      fetch: globalThis.fetch,
      log: freeze({ debug: log("debug"), info: log("info"), warn: log("warn"), error: log("error") }),
      functions: freeze({ call: laterAsync("ctx.functions"), runAfter: laterAsync("ctx.functions") }),
      queue: freeze({ enqueue: laterAsync("ctx.queue") }),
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

  N.UserError = UserError;
  N.HostError = HostError;
})(__native);
