import { createClient } from "../../../sdk/ts/dist/index.js";
import { arr, equal, obj, ok } from "../assert.ts";
import { expectJson, expectStatus, type HttpClient } from "../http.ts";

const items = (body: Record<string, unknown>): Record<string, unknown>[] => arr(body["items"], "items").map((item) => obj(item, "item"));

export async function checkSearchOptions(http: HttpClient, token: string, databases: string): Promise<void> {
  expectStatus(await http.post(databases, { name: "searchdb" }, { token }), 201, "create the search database");
  const base = `${databases}/searchdb`;
  const fields = [{ name: "text", type: "Text", searchable: true }, { name: "kind", type: "Text" }, { name: "emb", type: "Json" }];
  expectStatus(await http.post(`${base}/collections`, { name: "notes", mode: "Hybrid", fields }, { token }), 201, "create the search collection");
  const documents: Record<string, object> = {
    a: { text: "alfa", kind: "x", emb: [1, 0] },
    b: { text: "delta", kind: "y", emb: [0, 1] },
    both: { text: "alfa and delta inside a much longer sentence about other things", kind: "x", emb: [0.7, 0.7] },
    one: { text: "Avaliação final", kind: "x" },
    many: { text: "Avaliações jurídicas dos animais", kind: "y" },
    en: { text: "the category was running", kind: "y" },
  };
  expectStatus(await http.post(`${base}/transactions`, { returnDocuments: false, operations: Object.entries(documents).map(([id, data]) => ({ op: "Create", collection: "notes", id, data })) }, { token }), 200, "write the search documents");
  const path = `${base}/collections/notes/search`;
  const find = async (body: object): Promise<Record<string, unknown>> => expectJson(await http.post(path, body, { token }), 200, `search ${JSON.stringify(body)}`);
  const ids = async (body: object): Promise<unknown[]> => items(await find({ idsOnly: true, ...body })).map((item) => item["id"]);

  const plain = items(await find({ query: "alfa delta", select: ["kind"] }));
  equal(plain.map((item) => [item["id"], item["data"], "score" in item]), [["both", { kind: "x" }, false]], "every word by default, selected fields, no score");
  const any = items(await find({ query: "alfa delta", match: "any", select: ["kind"] }));
  equal(any.map((item) => item["id"]), ["both", "a", "b"], "documents with more of the words come first");
  equal(any.map((item) => Math.floor(Number(item["score"]))), [2, 1, 1], "the whole part of a score counts the matched words");
  const hits = await find({ query: "alfa delta", match: "any", idsOnly: true, where: { kind: "x" }, limit: 1000 });
  equal(items(hits).map((item) => Object.keys(item)), [["id", "score"], ["id", "score"]], "ids only answers hold nothing else");
  equal([hits["total"], hits["limit"]], [2, 1000], "ids only pages may hold 1000 hits");
  equal(await ids({ query: "alfa delta", match: "any", limit: 1, offset: 1 }), ["a"], "offset pages ranked hits");
  equal((await find({ query: "alfa delta", match: "any", idsOnly: true, limit: 1, offset: 9 }))["total"], 3, "total after the last page");
  equal(await ids({ query: "avaliacoes" }), ["many"], "without a language only prefixes match");
  for (const query of ["avaliacoes", "avaliação"]) {
    equal((await ids({ query, languages: ["pt"] })).sort(), ["many", "one"], `${query} finds singular and plural`);
  }
  equal(await ids({ query: "jurídico animal", languages: ["pt", "en"] }), ["many"], "gender and plural of every word");
  equal(await ids({ query: "categories runs", languages: ["en"] }), ["en"], "english forms");
  equal(await ids({ query: "sentence", vector: { field: "emb", vector: [0, 1] }, where: { kind: "x" } }), ["both", "a"], "one ranking from text and vector with one filter");
  const viaGet = expectJson(await http.get(`${path}?q=alfa%20delta&match=any&idsOnly=true&languages=pt,en`, { token }), 200, "search with a query string");
  equal(items(viaGet).map((item) => item["id"]), ["both", "a", "b"], "the query string takes the same options");
  for (const [body, label] of [
    [{ query: "a", limit: 201 }, "documents above 200"],
    [{ query: "a", idsOnly: true, limit: 1001 }, "ids above 1000"],
    [{ query: "a", idsOnly: true, select: ["kind"] }, "ids with select"],
    [{ query: "a", match: "some" }, "unknown match"],
    [{ query: "a", vector: { field: "text", vector: [1] } }, "vector on a text field"],
  ] as const) {
    equal(expectJson(await http.post(path, body, { token }), 400, label)["code"], "validation_error", label);
  }
  expectStatus(await http.post(`${base}/collections/notes/vector-search`, { field: "emb", vector: [1, 0], limit: 1000 }, { token }), 200, "vector search accepts 1000");

  const notes = createClient({ url: http.baseUrl, apiKey: token }).db("searchdb").collection("notes");
  const typed = await notes.searchIds("alfa delta", { match: "any", languages: ["pt"], where: { kind: "x" } });
  ok(typed.ok && typed.data.items.map((item) => item.id).join() === "both,a", "searchIds in the SDK");
  const joined = await notes.search("alfa", { vector: { field: "emb", vector: [0, 1] }, limit: 2 });
  ok(joined.ok && joined.data.items.every((item) => (item.score ?? 0) > 0), "search with a vector in the SDK");
}
