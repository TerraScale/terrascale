import net from "node:net";

const highWater = 8 * 1024 * 1024;
const lowWater = 1024 * 1024;

export type RouteRelay = {
  readonly port: number;
  readonly upstreamPorts: ReadonlySet<number>;
  readonly links: () => number;
  readonly close: () => Promise<void>;
};

function forward(from: net.Socket, to: net.Socket, delayMs: number): void {
  const queue: { due: number; chunk: Buffer }[] = [];
  let queued = 0;
  let paused = false;
  let blocked = false;
  let ended = false;
  let timer: ReturnType<typeof setTimeout> | undefined;
  const flush = (): void => {
    timer = undefined;
    const now = performance.now();
    while (!blocked && queue.length > 0 && queue[0]!.due <= now) {
      const { chunk } = queue.shift()!;
      queued -= chunk.length;
      blocked = !to.write(chunk);
    }
    if (paused && queued < lowWater) {
      paused = false;
      from.resume();
    }
    if (ended && queue.length === 0 && !to.destroyed && !to.writableEnded) {
      to.end();
    }
    if (!blocked && queue.length > 0) {
      timer = setTimeout(flush, Math.max(0, queue[0]!.due - performance.now()));
    }
  };
  to.on("drain", () => {
    blocked = false;
    if (timer === undefined) {
      flush();
    }
  });
  from.on("data", (chunk: Buffer) => {
    queue.push({ due: performance.now() + delayMs, chunk });
    queued += chunk.length;
    if (!paused && queued > highWater) {
      paused = true;
      from.pause();
    }
    if (timer === undefined && !blocked) {
      if (delayMs === 0) {
        flush();
      } else {
        timer = setTimeout(flush, delayMs);
      }
    }
  });
  from.on("end", () => {
    ended = true;
    if (timer === undefined && !blocked) {
      flush();
    }
  });
  from.once("close", () => clearTimeout(timer));
  to.once("close", () => clearTimeout(timer));
}

export async function startRouteRelay(host: string, listenPort: number, targetPort: number, oneWayMs: number): Promise<RouteRelay> {
  const sockets = new Set<net.Socket>();
  const upstreamPorts = new Set<number>();
  let links = 0;
  const server = net.createServer({ allowHalfOpen: true, noDelay: true }, (client) => {
    const upstream = net.connect({ host, port: targetPort, allowHalfOpen: true, noDelay: true });
    const pair = [client, upstream];
    const shut = (): void => {
      for (const socket of pair) {
        socket.destroy();
        sockets.delete(socket);
      }
    };
    for (const socket of pair) {
      sockets.add(socket);
      socket.on("error", shut);
      socket.once("close", shut);
    }
    upstream.once("connect", () => {
      links++;
      if (upstream.localPort !== undefined) {
        upstreamPorts.add(upstream.localPort);
      }
    });
    forward(client, upstream, oneWayMs);
    forward(upstream, client, oneWayMs);
  });
  await new Promise<void>((resolve, reject) => {
    server.once("error", reject);
    server.listen({ port: listenPort, host }, () => {
      server.off("error", reject);
      resolve();
    });
  });
  return {
    port: listenPort,
    upstreamPorts,
    links: () => links,
    close: () => new Promise<void>((resolve) => {
      for (const socket of sockets) {
        socket.destroy();
      }
      sockets.clear();
      server.close(() => resolve());
    }),
  };
}

const units: Record<string, number> = { ns: 1e-6, us: 1e-3, "µs": 1e-3, "μs": 1e-3, ms: 1, s: 1000, m: 60_000, h: 3_600_000 };

export function parseDurationMs(text: string): number | undefined {
  let total = 0;
  let rest = text.trim();
  if (rest === "") {
    return undefined;
  }
  while (rest.length > 0) {
    const match = /^(\d+(?:\.\d+)?)(ns|us|µs|μs|ms|s|m|h)/.exec(rest);
    if (match === null) {
      return undefined;
    }
    total += Number(match[1]) * units[match[2]!]!;
    rest = rest.slice(match[0].length);
  }
  return total;
}
