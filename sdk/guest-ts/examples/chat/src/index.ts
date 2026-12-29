import {
  createApp,
  describeBuilder,
  ds,
  elementsEvent,
  html,
  joinHtml,
  ok,
  signalsEvent,
  socketActions,
  type Doc,
  type JsonObject,
} from "../../../src/index.ts";

interface ChatMessage extends JsonObject {
  readonly room: string;
  readonly author: string;
  readonly text: string;
  readonly createdAt: string;
}

interface RoomState extends JsonObject {
  readonly room: string;
}

interface AiState extends JsonObject {
  readonly chunks: number;
}

const DEFAULT_ROOM = "lobby";
const AI_MODEL_URL = "https://fake-ai.example.invalid/v1/chat/completions";

function renderMessageList(room: string, docs: readonly Doc<ChatMessage>[]) {
  const items = docs.map(
    (doc) => html`<li data-id="${doc.id}"><strong>${doc.data.author}:</strong> ${doc.data.text}</li>`,
  );
  return html`<ul id="messages" data-room="${room}">${items.length > 0 ? joinHtml(items) : html`<li>No messages yet.</li>`}</ul>`;
}

function loadMessages(
  env: Parameters<Parameters<typeof app.liveRender>[1]>[1],
  room: string,
): readonly Doc<ChatMessage>[] {
  const result = env.db.collection<ChatMessage>("messages").query({
    where: { room },
    sort: [{ field: "createdAt", direction: "asc" }],
    limit: 50,
  });
  if (!result.ok) {
    env.log.warn("messages_query_failed", { code: result.error.code, room });
    return [];
  }
  return result.data.items;
}

const app = createApp();

const manifestMeta = describeBuilder()
  .menu({
    id: "chat",
    path: "/",
    order: 10,
    label: { "pt-BR": "Conversas", en: "Chat" },
    permission: "chat.read",
  })
  .permission({
    id: "chat.read",
    label: { "pt-BR": "Ler mensagens", en: "Read messages" },
  })
  .tool({
    name: "list_messages",
    export: "list_messages",
    description: { "pt-BR": "Lista mensagens da sala", en: "List messages in a room" },
    input: {
      type: "object",
      properties: {
        room: { type: "string" },
      },
    },
    permission: "chat.read",
  })
  .build();

if (manifestMeta.ok) {
  app.describe(manifestMeta.data);
}

app.tool("list_messages", (input, _body, env) => {
  const payload = typeof input.payload === "object" && input.payload !== null
    ? (input.payload as { readonly room?: unknown })
    : {};
  const room = typeof payload.room === "string" && payload.room.trim().length > 0
    ? payload.room.trim()
    : DEFAULT_ROOM;
  return ok({ result: { room, items: loadMessages(env, room) } });
});

app.get("/health", (c) => c.json({ ok: true, app: c.req.app, version: c.req.version }));

app.get("/", (c) => {
  const room = c.req.queryParam("room") ?? DEFAULT_ROOM;
  const messages = loadMessages(c.env, room);
  const page = html`<!doctype html>
<html lang="en">
  <head>
    <meta charset="utf-8">
    <title>Chat - ${room}</title>
  </head>
  <body ${ds.signals({ room, author: c.req.user?.email ?? "guest", text: "" })}>
    <h1>Room: ${room}</h1>
    <div ${ds.init(ds.action("get", `/live?room=${encodeURIComponent(room)}`))}>
      ${renderMessageList(room, messages)}
    </div>
    <form ${ds.on("submit", ds.action("post", "/messages"), ["prevent"])}>
      <input type="text" placeholder="Name" ${ds.bind("author")}>
      <input type="text" placeholder="Message" ${ds.bind("text")}>
      <button type="submit">Send</button>
    </form>
  </body>
</html>`;
  return c.html(page);
});

app.get("/items/:id", (c) => {
  const id = c.req.param("id") ?? "";
  return c.html(html`<article data-id="${id}">Item ${id}</article>`);
});

app.post("/messages", (c) => {
  const body = c.req.json<{ room?: string; author?: string; text?: string }>();
  if (!body.ok) {
    return c.json({ error: body.error.code, message: body.error.message }, 400);
  }
  const room = (body.data.room ?? DEFAULT_ROOM).trim() || DEFAULT_ROOM;
  const author = (body.data.author ?? c.req.user?.email ?? "guest").trim() || "guest";
  const text = (body.data.text ?? "").trim();
  if (text.length === 0) {
    return c.json({ error: "invalid_request", message: "Message text is required." }, 400);
  }

  const message: ChatMessage = {
    room,
    author,
    text,
    createdAt: new Date(Date.now()).toISOString(),
  };

  const saved = c.env.db.collection<ChatMessage>("messages").insert(message);
  if (!saved.ok) {
    c.env.log.error("message_insert_failed", { code: saved.error.code, room });
    return c.json({ error: saved.error.code, message: saved.error.message }, 502);
  }

  const published = c.env.realtime.publish(room, "chat.message", {
    id: saved.data.id,
    room,
    author,
    text,
  });
  if (!published.ok) {
    c.env.log.warn("message_publish_failed", { code: published.error.code, room });
  }

  return c.json(saved.data, 201);
});

app.live("/live", (c) => {
  const room = c.req.queryParam("room") ?? DEFAULT_ROOM;
  const messages = loadMessages(c.env, room);
  return {
    watch: [{ database: "main", collection: "messages", where: { room } }],
    room,
    render: "render_messages",
    state: { room },
    signals: { room, count: messages.length },
    html: renderMessageList(room, messages),
    selector: "#messages",
  };
});

app.liveRender<RoomState>("render_messages", (input, env) => {
  const room = input.state?.room ?? DEFAULT_ROOM;
  const messages = loadMessages(env, room);
  return {
    events: [
      elementsEvent(renderMessageList(room, messages), { selector: "#messages", mode: "outer" }),
      signalsEvent({ room, count: messages.length }),
    ],
    state: { room },
  };
});

app.proxy("/ai/chat", "POST", (c) => ({
  url: AI_MODEL_URL,
  method: "POST",
  headers: [
    ["content-type", "application/json"],
    ["accept", "text/event-stream"],
  ],
  secretHeaders: [["authorization", "Bearer {{FAKE_AI_API_KEY}}"]],
  transform: "ai_transform",
  idleTimeoutMs: 15000,
}));

app.proxyTransform<AiState>("ai_transform", (input) => {
  if (input.data === "[DONE]") {
    return {
      events: [{ event: "done", data: "complete" }],
      state: { chunks: input.state?.chunks ?? 0 },
      done: true,
    };
  }
  const chunks = (input.state?.chunks ?? 0) + 1;
  return {
    events: [{ event: "token", data: input.data }],
    state: { chunks },
  };
});

app.socket<RoomState>({
  connect: (c) => {
    const room = c.req.queryParam("room") ?? DEFAULT_ROOM;
    return c.socket({ room: [room], state: { room } });
  },
  message: (input, body) => {
    const room = input.state?.room ?? input.rooms[0] ?? DEFAULT_ROOM;
    const text = new TextDecoder().decode(body);
    return {
      actions: [socketActions.broadcast(room, text, true)],
      state: { room },
    };
  },
  close: (input) => ({
    actions: [socketActions.leave(input.state?.room ?? DEFAULT_ROOM)],
  }),
});

export function handle(): Promise<number> {
  return app.handle();
}

export function render_messages(): Promise<number> {
  return app.runLiveRender("render_messages");
}

export function ai_transform(): Promise<number> {
  return app.runProxyTransform("ai_transform");
}

export function on_ws_connect(): Promise<number> {
  return app.onWsConnect();
}

export function on_ws_message(): Promise<number> {
  return app.onWsMessage();
}

export function on_ws_close(): Promise<number> {
  return app.onWsClose();
}

export function describe_manifest(): number {
  return app.describeManifest();
}

export function list_messages(): Promise<number> {
  return app.runTool("list_messages");
}
