import { expect } from "bun:test";
import { gen, property } from "@anomaly/tear/pbt";
import { propTest } from "@anomaly/tear/pbt/bun";
import {
  createFilterHelpers,
  isCanonicalFilter,
  isNewerBookmark,
  parseBookmark,
  parseWebhookSignature,
  resolveFilter,
  toFilterValue,
  verifyWebhookSignature,
  type QueryRequest,
} from "@terrascale/sdk";
import { bookmarkScope, newerMark, toMark } from "../../../sdk/ts/src/bookmark.ts";
import { canonicalJson, tryCountGetParams, tryQueryGetParams, trySearchGetParams } from "../../../sdk/ts/src/canonical-query.ts";

function textFrom(chars: string, minLength: number, maxLength: number) {
  return gen.stringOf(gen.constantFrom(...chars.split("")), { minLength, maxLength });
}

const smallText = textFrom("abcXYZ019", 0, 6);
const smallInt = gen.int({ min: -5, max: 20 });
const jsonValueGen = gen.record({
  b: gen.int({ min: 0, max: 9 }),
  a: textFrom("xy", 0, 4),
  nested: gen.record({
    z: gen.bool(),
    y: gen.int({ min: 0, max: 9 }),
  }),
});

propTest(
  "canonicalJson is key-order invariant and round-trips",
  property(jsonValueGen, (value) => {
    const shuffled = { nested: value.nested, a: value.a, b: value.b };
    const encoded = canonicalJson(value);
    expect(encoded).not.toBeNull();
    expect(canonicalJson(shuffled)).toBe(encoded);
    expect(canonicalJson(JSON.parse(encoded as string))).toBe(encoded);
    expect(JSON.parse(encoded as string)).toEqual(value);
  }),
);

propTest(
  "canonicalJson is deterministic",
  property(jsonValueGen, (value) => {
    expect(canonicalJson(value)).toBe(canonicalJson(value));
  }),
);

propTest(
  "tryQueryGetParams encodes where canonically and deterministically",
  property(smallInt, smallText, (limit, word) => {
    const request = { where: { op: "Eq", field: "name", value: word }, limit: Math.abs(limit) + 1 } satisfies QueryRequest;
    const where = canonicalJson(request.where);
    expect(where).not.toBeNull();
    if (where === null) {
      return;
    }
    const first = tryQueryGetParams(request);
    expect(first).not.toBeNull();
    expect(tryQueryGetParams(request)).toEqual(first);
    expect(first?.["where"]).toBe(where);
    expect(tryCountGetParams(request.where)?.["where"]).toBe(where);
    const search = trySearchGetParams({ query: word, where: request.where, limit: 3 });
    expect(search).not.toBeNull();
    expect(search?.["q"]).toBe(word);
    expect(search?.["where"]).toBe(where);
  }),
);

propTest(
  "parseBookmark round-trips origin seq and hlc",
  property(textFrom("abcXYZ019-_", 1, 8), gen.int({ min: 0, max: 100000 }), gen.int({ min: 0, max: 100000 }), (origin, seq, hlc) => {
    const raw = `${origin}:${seq}:${hlc}`;
    const parsed = parseBookmark(raw);
    expect(parsed?.originNode).toBe(origin);
    expect(parsed?.seq).toBe(BigInt(seq));
    expect(parsed?.hlc).toBe(BigInt(hlc));
    expect(parseBookmark(null)).toBeNull();
    expect(parseBookmark("")).toBeNull();
    expect(parseBookmark("nope")).toBeNull();
    expect(toMark(` ${raw} `)?.raw).toBe(raw);
  }),
);

propTest(
  "isNewerBookmark orders by hlc then seq",
  property(gen.int({ min: 0, max: 20 }), gen.int({ min: 0, max: 20 }), gen.int({ min: 0, max: 20 }), gen.int({ min: 0, max: 20 }), (hlcA, seqA, hlcB, seqB) => {
    const a = parseBookmark(`n1:${seqA}:${hlcA}`);
    const b = parseBookmark(`n1:${seqB}:${hlcB}`);
    expect(a).not.toBeNull();
    expect(b).not.toBeNull();
    if (a === null || b === null) {
      return;
    }
    if (hlcA !== hlcB) {
      expect(isNewerBookmark(a, b)).toBe(hlcA > hlcB);
      expect(isNewerBookmark(b, a)).toBe(hlcB > hlcA);
    } else if (seqA !== seqB) {
      expect(isNewerBookmark(a, b)).toBe(seqA > seqB);
    } else {
      expect(isNewerBookmark(a, b)).toBe(false);
      expect(isNewerBookmark(b, a)).toBe(false);
    }
    const newer = newerMark(toMark(`n1:${seqA}:${hlcA}`), toMark(`n1:${seqB}:${hlcB}`));
    expect(newer?.parsed.hlc).toBe(BigInt(Math.max(hlcA, hlcB)));
  }),
);

propTest(
  "bookmarkScope extracts project and database segments",
  property(smallText, smallText, (project, database) => {
    const safe = (value: string): string => (value.length > 0 ? value : "x");
    expect(bookmarkScope(`/projects/${safe(project)}/databases/${safe(database)}/collections`)).toBe(
      `${safe(project)}/${safe(database)}`,
    );
    expect(bookmarkScope(`/databases/${safe(database)}`)).toBe(`/${safe(database)}`);
    expect(bookmarkScope("/other/path")).toBe("");
  }),
);

propTest(
  "resolveFilter compiles shorthand to a canonical idempotent node",
  property(gen.record({ done: gen.bool(), n: smallInt, s: smallText }), (input) => {
    const shorthand = { done: input.done, n: input.n, s: input.s };
    const node = resolveFilter(shorthand);
    expect(isCanonicalFilter(node)).toBe(true);
    expect(resolveFilter(node)).toEqual(node);
    const encoded = canonicalJson(node);
    expect(encoded).not.toBeNull();
    expect(JSON.parse(encoded as string)).toEqual(JSON.parse(JSON.stringify(node)));
    expect(resolveFilter(shorthand)).toEqual(node);
  }),
);

propTest(
  "resolveFilter compiles logical groups idempotently",
  property(smallInt, smallInt, (a, b) => {
    const node = resolveFilter({ $or: [{ n: { gt: a } }, { n: { lt: b } }] });
    expect(isCanonicalFilter(node)).toBe(true);
    expect(node.op).toBe("Or");
    expect(resolveFilter(node)).toEqual(node);
  }),
);

propTest(
  "filter helpers build deterministic canonical nodes",
  property(smallText, smallInt, (field, value) => {
    const helpers = createFilterHelpers();
    const safeField = field.length > 0 ? field : "f";
    const node = helpers.eq(safeField, value);
    expect(node).toEqual({ op: "Eq", field: safeField, value });
    expect(helpers.eq(safeField, value)).toEqual(node);
    expect(resolveFilter(node)).toEqual(node);
    expect(helpers.and(node, node).children?.length).toBe(2);
    expect(toFilterValue(undefined)).toBeNull();
    expect(toFilterValue(new Date(0))).toBe("1970-01-01T00:00:00.000Z");
  }),
);

async function signHex(secret: string, timestamp: number, payload: string): Promise<string> {
  const encoder = new TextEncoder();
  const key = await crypto.subtle.importKey("raw", encoder.encode(secret), { name: "HMAC", hash: "SHA-256" }, false, ["sign"]);
  const message = encoder.encode(`${timestamp}.${payload}`);
  const signature = await crypto.subtle.sign("HMAC", key, message);
  return [...new Uint8Array(signature)].map((byte) => byte.toString(16).padStart(2, "0")).join("");
}

propTest(
  "webhook signature parses and verifies a signed payload",
  { maxRuns: 40 },
  property(textFrom("secretABC123", 1, 10), textFrom("payload-xyz 09", 0, 12), gen.int({ min: 0, max: 300 }), async (secret, payload, skew) => {
    const nowSeconds = 1700000000;
    const timestamp = nowSeconds - skew;
    const hex = await signHex(secret, timestamp, payload);
    const header = `t=${timestamp},v1=${hex}`;
    const parsed = parseWebhookSignature(` ${header} , other=ignored`);
    expect(parsed?.timestamp).toBe(timestamp);
    expect(parsed?.signatures).toEqual([hex]);
    const verified = await verifyWebhookSignature(secret, header, payload, { now: nowSeconds * 1000, toleranceSeconds: 300 });
    expect(verified.ok).toBe(true);
    if (verified.ok) {
      expect(verified.data).toEqual({ timestamp, signatureIndex: 0 });
    }
    const tampered = await verifyWebhookSignature(secret, header, `${payload}!`, {
      now: nowSeconds * 1000,
      toleranceSeconds: 300,
    });
    expect(tampered.ok).toBe(false);
    if (!tampered.ok) {
      expect(tampered.error.code).toBe("signature_mismatch");
    }
    expect(parseWebhookSignature("garbage")).toBeNull();
    expect(parseWebhookSignature(`t=${timestamp}`)).toBeNull();
  }),
);

propTest(
  "webhook signature rejects expired timestamps",
  { maxRuns: 20 },
  property(textFrom("secret", 1, 8), gen.int({ min: 301, max: 5000 }), async (secret, age) => {
    const nowSeconds = 1700000000;
    const timestamp = nowSeconds - age;
    const hex = await signHex(secret, timestamp, "payload");
    const verified = await verifyWebhookSignature(secret, `t=${timestamp},v1=${hex}`, "payload", {
      now: nowSeconds * 1000,
      toleranceSeconds: 300,
    });
    expect(verified.ok).toBe(false);
    if (!verified.ok) {
      expect(verified.error.code).toBe("signature_expired");
    }
  }),
);
