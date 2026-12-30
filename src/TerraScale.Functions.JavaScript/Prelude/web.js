(function (N) {
  "use strict";
  const define = (name, value) => Object.defineProperty(globalThis, name, { value, writable: true, configurable: true, enumerable: false });
  const isBytes = (v) => v instanceof Uint8Array;
  const toBytes = (v) => {
    if (v instanceof Uint8Array) return v;
    if (v instanceof ArrayBuffer) return new Uint8Array(v);
    if (ArrayBuffer.isView(v)) return new Uint8Array(v.buffer, v.byteOffset, v.byteLength);
    throw new TypeError("expected an ArrayBuffer or a typed array");
  };
  N.toBytes = toBytes;
  N.host = (op, request, signal) => {
    const pending = N.hostCall(op, request);
    if (!signal) return pending;
    return new Promise((resolve, reject) => {
      if (signal.aborted) { reject(signal.reason); return; }
      signal.addEventListener("abort", () => reject(signal.reason), { once: true });
      pending.then(resolve, reject);
    });
  };

  class TextEncoder {
    get encoding() { return "utf-8"; }
    encode(input = "") { return N.utf8Encode(String(input)); }
    encodeInto(input, dest) {
      const bytes = N.utf8Encode(String(input));
      const n = Math.min(bytes.length, dest.length);
      dest.set(bytes.subarray(0, n));
      return { read: n === bytes.length ? String(input).length : N.utf8Decode(bytes.subarray(0, n), false).length, written: n };
    }
  }
  class TextDecoder {
    #fatal; #ignoreBOM;
    constructor(label = "utf-8", options = {}) {
      const l = String(label).trim().toLowerCase();
      if (l !== "utf-8" && l !== "utf8" && l !== "unicode-1-1-utf-8") throw new RangeError(`The encoding "${label}" is not supported`);
      this.#fatal = !!options.fatal;
      this.#ignoreBOM = !!options.ignoreBOM;
    }
    get encoding() { return "utf-8"; }
    get fatal() { return this.#fatal; }
    get ignoreBOM() { return this.#ignoreBOM; }
    decode(input) {
      if (input === undefined) return "";
      let bytes = toBytes(input);
      if (!this.#ignoreBOM && bytes.length >= 3 && bytes[0] === 0xef && bytes[1] === 0xbb && bytes[2] === 0xbf) bytes = bytes.subarray(3);
      return N.utf8Decode(bytes, this.#fatal);
    }
  }
  define("TextEncoder", TextEncoder);
  define("TextDecoder", TextDecoder);
  define("btoa", (s) => N.btoa(String(s)));
  define("atob", (s) => N.atob(String(s)));

  const encodeForm = (s) => encodeURIComponent(s).replace(/%20/g, "+").replace(/[!'()~]/g, (c) => "%" + c.charCodeAt(0).toString(16).toUpperCase());
  const decodeForm = (s) => { try { return decodeURIComponent(s.replace(/\+/g, " ")); } catch { return s; } };
  class URLSearchParams {
    #list = []; #url = null;
    constructor(init = "") {
      if (typeof init === "object" && init !== null) {
        if (typeof init[Symbol.iterator] === "function") {
          for (const pair of init) {
            const p = [...pair];
            if (p.length !== 2) throw new TypeError("Each query pair must be a name and a value");
            this.#list.push([String(p[0]), String(p[1])]);
          }
        } else {
          for (const k of Object.keys(init)) this.#list.push([k, String(init[k])]);
        }
      } else {
        this.#parse(String(init));
      }
    }
    #parse(s) {
      this.#list = [];
      if (s.startsWith("?")) s = s.slice(1);
      for (const part of s.split("&")) {
        if (!part) continue;
        const i = part.indexOf("=");
        this.#list.push(i < 0 ? [decodeForm(part), ""] : [decodeForm(part.slice(0, i)), decodeForm(part.slice(i + 1))]);
      }
    }
    static _attach(params, url, search) { params.#url = url; params.#parse(search); }
    static _reset(params, search) { params.#parse(search); }
    #update() { if (this.#url) N.setSearch(this.#url, this.toString()); }
    get size() { return this.#list.length; }
    append(k, v) { this.#list.push([String(k), String(v)]); this.#update(); }
    delete(k, v) { k = String(k); this.#list = this.#list.filter(([a, b]) => a !== k || (v !== undefined && b !== String(v))); this.#update(); }
    get(k) { k = String(k); const e = this.#list.find(([a]) => a === k); return e ? e[1] : null; }
    getAll(k) { k = String(k); return this.#list.filter(([a]) => a === k).map(([, b]) => b); }
    has(k, v) { k = String(k); return this.#list.some(([a, b]) => a === k && (v === undefined || b === String(v))); }
    set(k, v) {
      k = String(k); v = String(v);
      const i = this.#list.findIndex(([a]) => a === k);
      if (i < 0) this.#list.push([k, v]);
      else { this.#list[i][1] = v; this.#list = this.#list.filter(([a], j) => a !== k || j === i); }
      this.#update();
    }
    sort() { this.#list.sort((a, b) => (a[0] < b[0] ? -1 : a[0] > b[0] ? 1 : 0)); this.#update(); }
    forEach(fn, thisArg) { for (const [k, v] of this.#list) fn.call(thisArg, v, k, this); }
    keys() { return this.#list.map(([k]) => k)[Symbol.iterator](); }
    values() { return this.#list.map(([, v]) => v)[Symbol.iterator](); }
    entries() { return this.#list.map(([k, v]) => [k, v])[Symbol.iterator](); }
    [Symbol.iterator]() { return this.entries(); }
    toString() { return this.#list.map(([k, v]) => encodeForm(k) + "=" + encodeForm(v)).join("&"); }
    get [Symbol.toStringTag]() { return "URLSearchParams"; }
  }
  const attachParams = URLSearchParams._attach;
  const resetParams = URLSearchParams._reset;
  delete URLSearchParams._attach;
  delete URLSearchParams._reset;
  define("URLSearchParams", URLSearchParams);

  const parts = ["href", "protocol", "username", "password", "hostname", "port", "pathname", "search", "hash"];
  class URL {
    #p; #params;
    constructor(input, base) {
      const parsed = N.parseUrl(String(input), base === undefined ? undefined : String(base));
      if (parsed === null) throw new TypeError(`Invalid URL: ${String(input)}`);
      this.#p = parsed;
      this.#params = new URLSearchParams();
      attachParams(this.#params, this, this.#p[7]);
    }
    static canParse(input, base) { return N.parseUrl(String(input), base === undefined ? undefined : String(base)) !== null; }
    static parse(input, base) { try { return new URL(input, base); } catch { return null; } }
    static _setSearch(url, search) { url.#set(7, search ? "?" + search : "", false); }
    #set(index, value, sync = true) {
      const next = this.#p.slice();
      next[index] = value;
      const rebuilt = N.buildUrl(next);
      const parsed = rebuilt === null ? null : N.parseUrl(rebuilt, undefined);
      if (parsed !== null) {
        this.#p = parsed;
        if (sync) resetParams(this.#params, this.#p[7]);
      }
    }
    get href() { return this.#p[0]; }
    set href(v) { const p = N.parseUrl(String(v), undefined); if (p === null) throw new TypeError(`Invalid URL: ${v}`); this.#p = p; resetParams(this.#params, p[7]); }
    get origin() { return this.#p[1] === "http:" || this.#p[1] === "https:" ? this.#p[1] + "//" + this.host : "null"; }
    get protocol() { return this.#p[1]; }
    set protocol(v) { v = String(v); this.#set(1, v.endsWith(":") ? v : v + ":"); }
    get username() { return this.#p[2]; }
    set username(v) { this.#set(2, String(v)); }
    get password() { return this.#p[3]; }
    set password(v) { this.#set(3, String(v)); }
    get host() { return this.#p[5] ? this.#p[4] + ":" + this.#p[5] : this.#p[4]; }
    set host(v) { v = String(v); const i = v.lastIndexOf(":"); if (i > 0 && !v.endsWith("]")) { this.#set(4, v.slice(0, i)); this.#set(5, v.slice(i + 1)); } else this.#set(4, v); }
    get hostname() { return this.#p[4]; }
    set hostname(v) { this.#set(4, String(v)); }
    get port() { return this.#p[5]; }
    set port(v) { this.#set(5, String(v)); }
    get pathname() { return this.#p[6]; }
    set pathname(v) { v = String(v); this.#set(6, v.startsWith("/") ? v : "/" + v); }
    get search() { return this.#p[7].length > 1 ? this.#p[7] : ""; }
    set search(v) { v = String(v); this.#set(7, v === "" ? "" : v.startsWith("?") ? v : "?" + v); }
    get searchParams() { return this.#params; }
    get hash() { return this.#p[8].length > 1 ? this.#p[8] : ""; }
    set hash(v) { v = String(v); this.#set(8, v === "" ? "" : v.startsWith("#") ? v : "#" + v); }
    toString() { return this.#p[0]; }
    toJSON() { return this.#p[0]; }
    get [Symbol.toStringTag]() { return "URL"; }
  }
  N.setSearch = URL._setSearch;
  delete URL._setSearch;
  define("URL", URL);

  const tokenPattern = /^[!#$%&'*+\-.^_`|~0-9A-Za-z]+$/;
  const headerName = (n) => { n = String(n); if (!tokenPattern.test(n)) throw new TypeError(`Invalid header name: ${n}`); return n.toLowerCase(); };
  const headerValue = (v) => { v = String(v).replace(/^[\t\n\r ]+|[\t\n\r ]+$/g, ""); if (/[\0\r\n]/.test(v)) throw new TypeError("Invalid header value"); return v; };
  class Headers {
    #map = new Map(); #cookies = [];
    constructor(init) {
      if (init instanceof Headers) { for (const [k, v] of init) this.append(k, v); for (const c of init.getSetCookie()) this.#cookies.push(c); this.#map.delete("set-cookie"); }
      else if (Array.isArray(init) || (init && typeof init[Symbol.iterator] === "function")) { for (const pair of init) { const p = [...pair]; if (p.length !== 2) throw new TypeError("Each header pair must be a name and a value"); this.append(p[0], p[1]); } }
      else if (init && typeof init === "object") { for (const k of Object.keys(init)) this.append(k, init[k]); }
    }
    append(n, v) {
      n = headerName(n); v = headerValue(v);
      if (n === "set-cookie") { this.#cookies.push(v); return; }
      const cur = this.#map.get(n);
      this.#map.set(n, cur === undefined ? v : cur + ", " + v);
    }
    delete(n) { n = headerName(n); if (n === "set-cookie") this.#cookies = []; this.#map.delete(n); }
    get(n) { n = headerName(n); if (n === "set-cookie") return this.#cookies.length ? this.#cookies.join(", ") : null; const v = this.#map.get(n); return v === undefined ? null : v; }
    getSetCookie() { return this.#cookies.slice(); }
    has(n) { n = headerName(n); return n === "set-cookie" ? this.#cookies.length > 0 : this.#map.has(n); }
    set(n, v) { n = headerName(n); v = headerValue(v); if (n === "set-cookie") { this.#cookies = [v]; return; } this.#map.set(n, v); }
    forEach(fn, thisArg) { for (const [k, v] of this) fn.call(thisArg, v, k, this); }
    *entries() {
      const keys = [...this.#map.keys()];
      if (this.#cookies.length) keys.push("set-cookie");
      keys.sort();
      for (const k of keys) {
        if (k === "set-cookie") { for (const c of this.#cookies) yield [k, c]; }
        else yield [k, this.#map.get(k)];
      }
    }
    *keys() { for (const [k] of this.entries()) yield k; }
    *values() { for (const [, v] of this.entries()) yield v; }
    [Symbol.iterator]() { return this.entries(); }
    get [Symbol.toStringTag]() { return "Headers"; }
  }
  define("Headers", Headers);

  class EventTarget {
    #listeners = new Map();
    addEventListener(type, fn, options) {
      if (typeof fn !== "function" && !(fn && typeof fn.handleEvent === "function")) return;
      const list = this.#listeners.get(type) ?? [];
      list.push({ fn, once: !!(options && options.once) });
      this.#listeners.set(type, list);
    }
    removeEventListener(type, fn) { const list = this.#listeners.get(type); if (list) this.#listeners.set(type, list.filter((l) => l.fn !== fn)); }
    dispatchEvent(event) {
      const list = (this.#listeners.get(event.type) ?? []).slice();
      for (const l of list) {
        if (l.once) this.removeEventListener(event.type, l.fn);
        if (typeof l.fn === "function") l.fn.call(this, event); else l.fn.handleEvent(event);
      }
      return true;
    }
  }
  class Event {
    constructor(type, init = {}) { this.type = String(type); this.bubbles = !!init.bubbles; this.cancelable = !!init.cancelable; this.timeStamp = N.now(); }
  }
  class AbortSignal extends EventTarget {
    #aborted = false; #reason = undefined;
    get aborted() { return this.#aborted; }
    get reason() { return this.#reason; }
    throwIfAborted() { if (this.#aborted) throw this.#reason; }
    static _abort(signal, reason) {
      if (signal.#aborted) return;
      signal.#aborted = true;
      signal.#reason = reason === undefined ? new DOMException("This operation was aborted", "AbortError") : reason;
      const event = new Event("abort");
      if (typeof signal.onabort === "function") signal.onabort(event);
      signal.dispatchEvent(event);
    }
    static abort(reason) { const s = new AbortSignal(); AbortSignal._abort(s, reason); return s; }
    static timeout(ms) { const s = new AbortSignal(); setTimeout(() => AbortSignal._abort(s, new DOMException("The operation timed out", "TimeoutError")), ms); return s; }
    static any(signals) { const s = new AbortSignal(); for (const x of signals) { if (x.aborted) { AbortSignal._abort(s, x.reason); break; } x.addEventListener("abort", () => AbortSignal._abort(s, x.reason), { once: true }); } return s; }
  }
  const abortSignal = AbortSignal._abort;
  class AbortController {
    #signal = new AbortSignal();
    get signal() { return this.#signal; }
    abort(reason) { abortSignal(this.#signal, reason); }
  }
  class DOMException extends Error {
    constructor(message = "", name = "Error") { super(message); this.name = name; }
  }
  define("EventTarget", EventTarget);
  define("Event", Event);
  define("AbortSignal", AbortSignal);
  define("AbortController", AbortController);
  define("DOMException", DOMException);

  const bodyBytes = (body) => {
    if (body === undefined || body === null) return null;
    if (typeof body === "string") return N.utf8Encode(body);
    if (body instanceof URLSearchParams) return N.utf8Encode(body.toString());
    if (body instanceof ArrayBuffer || ArrayBuffer.isView(body)) return toBytes(body).slice();
    return N.utf8Encode(String(body));
  };
  const defaultType = (body) => typeof body === "string" ? "text/plain;charset=UTF-8" : body instanceof URLSearchParams ? "application/x-www-form-urlencoded;charset=UTF-8" : null;
  class Body {
    #bytes = null; #used = false;
    static _init(x, body, headers) {
      x.#bytes = bodyBytes(body);
      const type = defaultType(body);
      if (type && !headers.has("content-type")) headers.set("content-type", type);
    }
    static _bytes(x) { return x.#bytes; }
    get body() { return this.#bytes; }
    get bodyUsed() { return this.#used; }
    #consume() { if (this.#used) throw new TypeError("Body has already been used"); this.#used = true; return this.#bytes ?? new Uint8Array(0); }
    async arrayBuffer() { const b = this.#consume(); return b.buffer.slice(b.byteOffset, b.byteOffset + b.byteLength); }
    async bytes() { return this.#consume().slice(); }
    async text() { return N.utf8Decode(this.#consume(), false); }
    async json() { return JSON.parse(await this.text()); }
    async formData() { throw new TypeError("formData() is not supported; parse the body with URLSearchParams"); }
    async blob() { throw new TypeError("blob() is not supported; use arrayBuffer()"); }
  }
  const initBody = Body._init;
  const bodyOf = Body._bytes;
  delete Body._init;
  delete Body._bytes;

  class Request extends Body {
    #method; #url; #headers; #signal; #redirect;
    constructor(input, init = {}) {
      super();
      const from = input instanceof Request ? input : null;
      this.#url = new URL(from ? from.url : String(input)).href;
      this.#method = String(init.method ?? (from ? from.method : "GET")).toUpperCase();
      this.#headers = new Headers(init.headers ?? (from ? from.headers : undefined));
      this.#signal = init.signal ?? (from ? from.signal : new AbortSignal());
      this.#redirect = init.redirect ?? (from ? from.redirect : "follow");
      const body = init.body !== undefined ? init.body : from ? bodyOf(from) : undefined;
      if (body != null && (this.#method === "GET" || this.#method === "HEAD")) throw new TypeError("Request with GET/HEAD method cannot have body");
      initBody(this, body, this.#headers);
    }
    get method() { return this.#method; }
    get url() { return this.#url; }
    get headers() { return this.#headers; }
    get signal() { return this.#signal; }
    get redirect() { return this.#redirect; }
    clone() { return new Request(this); }
    get [Symbol.toStringTag]() { return "Request"; }
  }
  const nullBodyStatus = new Set([101, 103, 204, 205, 304]);
  class Response extends Body {
    #status; #statusText; #headers; #url = ""; #redirected = false; #type = "default";
    constructor(body = null, init = {}) {
      super();
      const status = init.status === undefined ? 200 : Number(init.status);
      if (!Number.isInteger(status) || status < 200 || status > 599) throw new RangeError(`Invalid response status ${init.status}`);
      if (body != null && nullBodyStatus.has(status)) throw new TypeError(`Response with status ${status} cannot have a body`);
      this.#status = status;
      this.#statusText = String(init.statusText ?? "");
      this.#headers = new Headers(init.headers);
      initBody(this, body, this.#headers);
    }
    static json(data, init = {}) {
      const headers = new Headers(init.headers);
      if (!headers.has("content-type")) headers.set("content-type", "application/json");
      return new Response(JSON.stringify(data), { ...init, headers });
    }
    static redirect(url, status = 302) {
      if (![301, 302, 303, 307, 308].includes(status)) throw new RangeError("Invalid redirect status");
      return new Response(null, { status, headers: { location: new URL(url).href } });
    }
    static error() { const r = new Response(null, { status: 200 }); r.#type = "error"; r.#status = 0; return r; }
    static _from(status, statusText, headers, bytes, url, redirected) {
      const r = new Response(null, { status: status < 200 ? 200 : status, statusText, headers });
      r.#status = status;
      initBody(r, bytes, r.#headers);
      r.#url = url; r.#redirected = redirected; r.#type = "basic";
      return r;
    }
    get status() { return this.#status; }
    get statusText() { return this.#statusText; }
    get ok() { return this.#status >= 200 && this.#status < 300; }
    get headers() { return this.#headers; }
    get url() { return this.#url; }
    get redirected() { return this.#redirected; }
    get type() { return this.#type; }
    clone() { return Response._from(this.#status, this.#statusText, this.#headers, bodyOf(this), this.#url, this.#redirected); }
    get [Symbol.toStringTag]() { return "Response"; }
  }
  const makeResponse = Response._from;
  delete Response._from;
  define("Request", Request);
  define("Response", Response);
  N.bodyOf = bodyOf;
  N.Request = Request;
  N.Response = Response;

  N.notAvailable = (name) => {
    const error = new Error(`${name} is not available yet in TerraScale functions`);
    error.name = "NotAvailableError";
    return error;
  };
  const fetch = async (input, init = {}) => {
    const request = input instanceof Request && init && Object.keys(init).length === 0 ? input : new Request(input, init);
    const signal = init && init.signal !== undefined ? init.signal : request.signal;
    if (signal && signal.aborted) throw signal.reason;
    const raw = bodyOf(request);
    if (raw !== null && raw.byteLength > 4 * 1024 * 1024) {
      const error = new TypeError("the request body is larger than 4194304 bytes");
      error.code = "request_too_large";
      throw error;
    }
    const headers = [];
    for (const [name, value] of request.headers) headers.push([name, value]);
    const payload = {
      url: request.url,
      method: request.method,
      headers,
      redirect: request.redirect,
    };
    if (raw !== null && raw.byteLength > 0) payload.body = N.base64Encode(raw);
    if (init && typeof init.timeoutMs === "number" && Number.isFinite(init.timeoutMs) && init.timeoutMs > 0) {
      payload.timeoutMs = Math.floor(init.timeoutMs);
    }
    const answer = await N.host("fetch", payload, signal);
    if (answer && answer.kind === "response") {
      const bodyBytes = answer.body ? N.base64Decode(answer.body) : new Uint8Array(0);
      return makeResponse(answer.status, answer.statusText || "", answer.headers || [], bodyBytes, answer.url || request.url, !!answer.redirected);
    }
    if (typeof N.makeFetchError === "function") throw N.makeFetchError(answer);
    const message = answer && typeof answer.message === "string" ? answer.message : "fetch failed";
    const error = new Error(message);
    error.code = answer && typeof answer.code === "string" ? answer.code : answer && typeof answer.kind === "string" ? answer.kind : "failed";
    throw error;
  };
  define("fetch", fetch);

  const subtle = Object.freeze({
    async digest(algorithm, data) {
      const name = typeof algorithm === "string" ? algorithm : algorithm.name;
      return N.digest(String(name).toUpperCase(), toBytes(data)).buffer;
    },
    async importKey(format, keyData, algorithm, extractable, usages) {
      if (format !== "raw") throw new DOMException("Only raw keys are supported", "NotSupportedError");
      const name = (typeof algorithm === "string" ? algorithm : algorithm.name).toUpperCase();
      if (name !== "HMAC") throw new DOMException(`${name} is not supported; HMAC is`, "NotSupportedError");
      const hash = String(typeof algorithm.hash === "string" ? algorithm.hash : algorithm.hash.name).toUpperCase();
      return Object.freeze({ type: "secret", extractable: !!extractable, usages: [...usages], algorithm: { name: "HMAC", hash: { name: hash } }, [N.keySlot]: toBytes(keyData).slice() });
    },
    async sign(algorithm, key, data) {
      return N.hmac(key.algorithm.hash.name, key[N.keySlot], toBytes(data)).buffer;
    },
    async verify(algorithm, key, signature, data) {
      return N.equalBytes(N.hmac(key.algorithm.hash.name, key[N.keySlot], toBytes(data)), toBytes(signature));
    },
  });
  N.keySlot = Symbol("key");
  const crypto = Object.freeze({
    getRandomValues(array) {
      if (!ArrayBuffer.isView(array) || array instanceof Float32Array || array instanceof Float64Array) throw new TypeError("getRandomValues needs an integer typed array");
      if (array.byteLength > 65536) throw new DOMException("getRandomValues is limited to 65536 bytes", "QuotaExceededError");
      N.random(new Uint8Array(array.buffer, array.byteOffset, array.byteLength));
      return array;
    },
    randomUUID() { return N.uuid(); },
    subtle,
  });
  define("crypto", crypto);

  define("setTimeout", (fn, ms = 0, ...args) => N.timer(fn, Number(ms) || 0, false, args));
  define("setInterval", (fn, ms = 0, ...args) => N.timer(fn, Number(ms) || 0, true, args));
  define("clearTimeout", (id) => N.clearTimer(Number(id) || 0));
  define("clearInterval", (id) => N.clearTimer(Number(id) || 0));
  define("queueMicrotask", (fn) => { Promise.resolve().then(() => fn()); });
  define("performance", Object.freeze({ now: () => N.now(), timeOrigin: N.timeOrigin }));

  const clone = (value, seen) => {
    if (value === null || typeof value !== "object") {
      if (typeof value === "function" || typeof value === "symbol") throw new DOMException("value could not be cloned", "DataCloneError");
      return value;
    }
    if (seen.has(value)) return seen.get(value);
    let out;
    if (value instanceof Date) out = new Date(value.getTime());
    else if (value instanceof RegExp) out = new RegExp(value.source, value.flags);
    else if (value instanceof ArrayBuffer) out = value.slice(0);
    else if (ArrayBuffer.isView(value)) out = new value.constructor(value);
    else if (value instanceof Map) { out = new Map(); seen.set(value, out); for (const [k, v] of value) out.set(clone(k, seen), clone(v, seen)); return out; }
    else if (value instanceof Set) { out = new Set(); seen.set(value, out); for (const v of value) out.add(clone(v, seen)); return out; }
    else if (value instanceof Error) { out = new Error(value.message); out.name = value.name; if (value.stack) out.stack = value.stack; }
    else if (Array.isArray(value)) { out = new Array(value.length); seen.set(value, out); for (let i = 0; i < value.length; i++) out[i] = clone(value[i], seen); return out; }
    else { out = {}; seen.set(value, out); for (const k of Object.keys(value)) out[k] = clone(value[k], seen); return out; }
    seen.set(value, out);
    return out;
  };
  define("structuredClone", (value) => clone(value, new Map()));
})(__native);
