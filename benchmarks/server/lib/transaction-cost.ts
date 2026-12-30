import { decoded, encodeRequest, header } from "./client.ts";
import type { Load } from "./measure.ts";
import { Random, words } from "./random.ts";
import type { Seed } from "./seed.ts";

export function transactionCosts(seed: Seed, scale: number): Load[] {
  if (!Number.isFinite(scale) || scale <= 0) throw new Error("Use a positive --scale");
  const random = new Random(141);
  const count = 50;
  const operations = Array.from({ length: count }, (_, i) => ({
    op: "Upsert", collection: "scratch", id: `wire_${i}`, data: { title: `Article ${i}`, text: words(random, 140).slice(0, 900) },
  }));
  return ["identity", "gzip", "br"].flatMap(encoding => [true, false].map((returnDocuments): Load => {
    const name = `transaction_cost_${encoding}_${returnDocuments ? "full" : "compact"}`;
    const payload = encodeRequest({
      method: "POST", path: `/projects/${seed.projectId}/databases/shop/transactions`, token: seed.token,
      headers: { "cf-ray": "8f00000000000000-GRU", "accept-encoding": encoding },
      json: { operations, returnDocuments },
    });
    return {
      name, status: 200, concurrency: 1, warmup: Math.ceil(10 * Math.min(1, scale)),
      operations: 5 * Math.ceil(10 * scale), request: () => payload, deferDigest: true,
      digest: reply => {
        const { results } = JSON.parse(decoded(reply).toString("utf8"));
        const actual = header(reply, "content-encoding") ?? "identity";
        if (actual !== encoding || !Array.isArray(results) || results.length !== count) throw new Error(`${name}: unexpected encoding ${actual} or result count`);
        for (const [index, op] of operations.entries()) {
          const row = results[index];
          if (row.id !== op.id || (returnDocuments ? row.document?.data?.text !== op.data.text : row.document != null || !row.updatedAt)) {
            throw new Error(`${name}: unexpected transaction result at ${index}`);
          }
        }
        return Buffer.from(results.map(row => row.id).join(","));
      },
    };
  }));
}
