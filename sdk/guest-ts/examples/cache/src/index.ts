import { createApp, onStart, onStop } from "../../../src/index.ts";

const app = createApp();
let visits = 0;
let id = "";

export function on_start() {
  return onStart(({ instance }) => {
    id = instance.id;
  });
}

app.get("/", (c) => c.json({ instance: id, visits: ++visits }));

export function handle() {
  return app.handle();
}

export function on_stop() {
  return onStop(({ reason }) => {
    console.info("Instance stopped", reason, visits);
  });
}
