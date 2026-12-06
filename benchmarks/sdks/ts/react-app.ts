import { StrictMode, createElement as h, type ReactElement } from "react";
import { defineCollection, field, type DatabaseClient, type ShapeOf, type StoredDocument, type TerraScaleClient } from "@terrascale/sdk";
import {
  TerraScaleProvider,
  useLiveAggregate,
  useLiveDoc,
  useLiveQuery,
  useLiveSearch,
  useMutation,
  useQuery,
  type UseMutationResult,
  type UseQueryResult,
} from "@terrascale/sdk/react";

export const posts = defineCollection({
  name: `posts_${(process.env["TS_BENCH_SDK"] ?? "ts").replace(/[^a-z0-9]/g, "_")}`,
  mode: "schema",
  fields: {
    title: field.text({ required: true, maxLength: 200, searchable: true }),
    category: field.text({ required: true }),
    published: field.bool(),
    views: field.whole({ min: 0 }),
    subtitle: field.text(),
  },
  indexes: [
    { name: "by_category", fields: ["category"] },
    { name: "by_views", fields: ["views"] },
  ],
});

export type PostData = {
  title: string;
  category: string;
  published?: boolean | null;
  views?: number | null;
  subtitle?: string | null;
};

export type Post = StoredDocument<PostData>;

export const topPostsQuery = { where: { published: true }, sort: ["-views"], limit: 20 } as const;

export const archiveQuery = { where: { category: "archive" }, sort: ["-createdAt"], limit: 5 } as const;

export type Controls = {
  mutation: UseMutationResult<ShapeOf<typeof posts>> | null;
  archive: UseQueryResult<PostData> | null;
  renders: number;
};

export const controls: Controls = { mutation: null, archive: null, renders: 0 };

export type AppProps = {
  readonly client: TerraScaleClient;
  readonly database: DatabaseClient;
  readonly initialPosts: readonly Post[];
  readonly focusId: string;
  readonly searchText: string;
};

const fmt = (row: { readonly data: PostData }): string => `${row.data.title}|${row.data.views ?? 0}|${row.data.subtitle ?? "-"}`;

function PostList(props: { readonly initialPosts: readonly Post[] }): ReactElement {
  const { items, error } = useLiveQuery(posts, topPostsQuery, { initialData: props.initialPosts, keepPreviousData: true });
  const mutation = useMutation(posts);
  controls.mutation = mutation;
  controls.renders++;
  return h(
    "section",
    { id: "feed" },
    h("p", { id: "mutation-state" }, `${mutation.isPending ? "pending" : "idle"}:${mutation.error?.code ?? "none"}`),
    error === null ? null : h("p", { id: "feed-error" }, error.message),
    h(
      "ul",
      { id: "posts" },
      items.map((row) => h("li", { key: row.id, "data-id": row.id, "data-pending": row.pending === true ? "true" : "false" }, fmt(row))),
    ),
  );
}

function LiveStatus(): ReactElement {
  const { isLive } = useLiveQuery(posts, topPostsQuery, { select: (snapshot) => snapshot.items.length });
  return h("p", { id: "live-status", suppressHydrationWarning: true }, isLive ? "live" : "connecting");
}

function FocusDoc(props: { readonly id: string }): ReactElement {
  const { data, isLoading } = useLiveDoc(posts, props.id);
  return h("article", { id: "doc" }, isLoading || data === null ? "loading" : fmt(data));
}

function Stats(): ReactElement {
  const { rows } = useLiveAggregate(posts, {
    where: { published: true },
    metrics: [
      { as: "n", function: "count" },
      { as: "total_views", function: "sum", field: "views" },
    ],
  });
  const row = rows[0];
  return h("p", { id: "agg" }, row === undefined ? "loading" : `${String(row["n"])}|${String(row["total_views"])}`);
}

function Search(props: { readonly text: string }): ReactElement {
  const { items, isLoading } = useLiveSearch(posts, props.text, { debounceMs: 0, limit: 10 });
  return h(
    "ul",
    { id: "search", "data-loading": isLoading ? "true" : "false" },
    items.map((row) => h("li", { key: row.id }, row.data.title)),
  );
}

function Archive(): ReactElement {
  const archive = useQuery(posts, archiveQuery);
  controls.archive = archive;
  return h(
    "ul",
    { id: "archive", "data-next": archive.hasNextPage ? "true" : "false", "data-fetching": archive.isFetching ? "true" : "false" },
    archive.items.map((row) => h("li", { key: row.id }, row.data.title)),
  );
}

function ClientWidgets(props: { readonly focusId: string; readonly searchText: string }): ReactElement {
  return h(
    "aside",
    { id: "widgets" },
    h(LiveStatus),
    h(FocusDoc, { id: props.focusId }),
    h(Stats),
    h(Search, { text: props.searchText }),
    h(Archive),
  );
}

export function App(props: AppProps & { readonly withWidgets: boolean }): ReactElement {
  return h(
    StrictMode,
    null,
    h(
      TerraScaleProvider,
      { client: props.client, database: props.database, liveOptions: { graceMs: 300 } },
      h(PostList, { initialPosts: props.initialPosts }),
      props.withWidgets ? h(ClientWidgets, { focusId: props.focusId, searchText: props.searchText }) : null,
    ),
  );
}
