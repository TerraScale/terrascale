import type { JsonObject } from "./assert.ts";

const partName = (index: number): string => `part_${String(index).padStart(3, "0")}`;

const parentOf = (index: number): number | undefined => (index % 4 === 0 ? undefined : index - (index % 4));

export const linkedCollections = (count: number): JsonObject[] =>
  Array.from({ length: count }, (_, i) => {
    const parent = parentOf(i);
    const children = [i + 1, i + 2, i + 3].filter((child) => child < count && parentOf(child) === i);
    return {
      name: partName(i),
      mode: "Schema",
      fields: [
        { name: "title", type: "Text", required: true, searchable: i % 10 === 0 },
        { name: "amount", type: "Whole" },
        ...(parent === undefined ? [] : [{ name: "parent_id", type: "Ref", refCollection: partName(parent), onDelete: "Cascade" }]),
      ],
      indexes: [{ name: "by_amount", fields: ["amount"] }],
      relations: [
        ...children.map((child) => ({ name: `to_${partName(child)}`, targetCollection: partName(child), localField: "id", targetField: "parent_id", many: true })),
        ...(parent === undefined ? [] : [{ name: "parent", targetCollection: partName(parent), localField: "parent_id", targetField: "id" }]),
      ],
    };
  });

export const relationsIn = (collections: readonly unknown[]): number =>
  collections.reduce<number>((sum, item) => sum + ((item as { readonly relations?: readonly unknown[] }).relations?.length ?? 0), 0);
