globalThis.module = { exports: {} };
globalThis.exports = module.exports;
globalThis.TextEncoder = class {
  encode(input = "") { return __encode(String(input).toWellFormed()); }
};
globalThis.TextDecoder = class {
  constructor(label = "utf-8", options = {}) {
    if (!/^utf-?8$/i.test(label)) throw new RangeError("Only UTF-8 is supported");
    this.fatal = !!options.fatal;
    this.ignoreBOM = !!options.ignoreBOM;
  }
  decode(input = new Uint8Array()) {
    const text = __decode(input instanceof Uint8Array ? input : new Uint8Array(input), this.fatal);
    return !this.ignoreBOM && text.charCodeAt(0) === 65279 ? text.slice(1) : text;
  }
};
globalThis.crypto = {
  getRandomValues(array) {
    if (!(array instanceof Uint8Array)) throw new TypeError("Expected Uint8Array");
    array.set(__random(array.length));
    return array;
  },
  randomUUID() {
    const data = __random(16);
    data[6] = data[6] & 15 | 64;
    data[8] = data[8] & 63 | 128;
    return Array.from(data, (v,i) => ([4,6,8,10].includes(i) ? "-" : "") + v.toString(16).padStart(2,"0")).join("");
  },
  subtle: {
    async digest(algorithm, input) {
      const data = typeof input === "string" ? __encode(input) : new Uint8Array(input);
      return __digest(algorithm.toUpperCase(), data).buffer;
    }
  }
};
globalThis.atob = data => __binary(String(data).replace(/\s/g, "").replace(/=+$/, "").replace(/.+/, s => s.padEnd(Math.ceil(s.length/4)*4,"=")), false);
globalThis.btoa = data => __binary(String(data), true);
globalThis.queueMicrotask = fn => { Promise.resolve().then(fn); };
globalThis.console = {};
for (const level of ["debug","log","info","warn","error"]) {
  console[level] = (...args) => __log(level === "error", args.map(value => {
    if (value instanceof Error) return value.message + "\n" + value.stack;
    try { return typeof value === "object" ? JSON.stringify(value) : String(value); }
    catch { return String(value); }
  }).join(" "));
}
globalThis.URLSearchParams = class {
  constructor(init = "") {
    this.pairs = typeof init === "string"
      ? __query(init.replace(/^\?/, ""))
      : Array.from(init[Symbol.iterator] ? init : Object.entries(init), ([k,v]) => [String(k), String(v)]);
  }
  get(k) { return this.pairs.find(p => p[0] === k)?.[1] ?? null; }
  getAll(k) { return this.pairs.filter(p => p[0] === k).map(p => p[1]); }
  has(k) { return this.get(k) !== null; }
  append(k,v) { this.pairs.push([String(k),String(v)]); this.changed?.(); }
  delete(k) { this.pairs = this.pairs.filter(p => p[0] !== k); this.changed?.(); }
  set(k,v) {
    const i = this.pairs.findIndex(p => p[0] === k);
    this.pairs = this.pairs.filter(p => p[0] !== k);
    this.pairs.splice(i < 0 ? this.pairs.length : i, 0, [String(k),String(v)]);
    this.changed?.();
  }
  *entries() { for (const p of this.pairs) yield p.slice(); }
  [Symbol.iterator]() { return this.entries(); }
  toString() {
    const encode = s => encodeURIComponent(s).replace(/%20/g,"+").replace(/[!'()~]/g,c => "%" + c.charCodeAt(0).toString(16).toUpperCase());
    return this.pairs.map(p => p.map(encode).join("=")).join("&");
  }
};
globalThis.URL = class {
  constructor(url, base) {
    this.parts = __url(String(url), base === undefined ? "" : String(base), "", "");
    this.searchParams = new URLSearchParams(this.search);
    this.searchParams.changed = () => {
      this.parts = __url(this.href, "", "search", this.searchParams.toString());
    };
  }
  get origin() { return this.parts[7]; }
  get href() { return this.parts[0]; }
  set href(value) {
    this.parts = __url(String(value), "", "", "");
    this.searchParams.pairs = new URLSearchParams(this.search).pairs;
  }
  toString() { return this.href; }
  toJSON() { return this.href; }
};
for (const [key,index] of Object.entries({protocol:1,hostname:2,port:3,pathname:4,search:5,hash:6,host:8})) {
  Object.defineProperty(URL.prototype,key,{
    get() { return this.parts[index]; },
    set(value) {
      this.parts = __url(this.href, "", key, String(value));
      if (key === "search") this.searchParams.pairs = new URLSearchParams(this.search).pairs;
    }
  });
}
globalThis.structuredClone = value => {
  const seen = new Map();
  function clone(v) {
    if (typeof v === "symbol" || typeof v === "function") throw new TypeError("Cannot clone value");
    if (!v || typeof v !== "object") return v;
    if (seen.has(v)) return seen.get(v);
    if (v instanceof Date) return new Date(v);
    if (v instanceof RegExp) return new RegExp(v);
    if (v instanceof ArrayBuffer) return v.slice(0);
    if (ArrayBuffer.isView(v)) return new v.constructor(clone(v.buffer), v.byteOffset, v.length ?? v.byteLength);
    const out = v instanceof Map ? new Map() : v instanceof Set ? new Set() : Array.isArray(v) ? [] : {};
    seen.set(v, out);
    if (v instanceof Map) for (const [key,item] of v) out.set(clone(key),clone(item));
    else if (v instanceof Set) for (const item of v) out.add(clone(item));
    else for (const key of Object.keys(v)) Object.defineProperty(out,key,{value:clone(v[key]),enumerable:true,writable:true,configurable:true});
    return out;
  }
  return clone(value);
};
