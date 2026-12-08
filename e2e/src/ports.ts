import { randomInt } from "node:crypto";
import fs from "node:fs";
import net from "node:net";

const procPortRange = "/proc/sys/net/ipv4/ip_local_port_range";
const fallbackEphemeralFloor = 49_152;
const rangeCeiling = 30_000;
const span = 5_000;
const busyCodes = new Set(["EADDRINUSE", "EACCES"]);
const held = new Set<net.Server>();

export type PortReservation = {
  readonly ports: readonly number[];
  readonly release: () => Promise<void>;
};

const ephemeralFloor = (): number => {
  if (!fs.existsSync(procPortRange)) {
    return fallbackEphemeralFloor;
  }
  const low = Number(fs.readFileSync(procPortRange, "utf8").trim().split(/\s+/)[0]);
  if (!Number.isInteger(low) || low < 1) {
    throw new Error(`cannot read the ephemeral port range from ${procPortRange}`);
  }
  return low;
};

const allocatorStart = (): number => {
  const floor = ephemeralFloor();
  const start = Math.min(rangeCeiling, floor) - 2 * span;
  if (start < 1_024) {
    throw new Error(`the ephemeral port range starts at ${floor}; e2e needs ${2 * span} ports between 1024 and it`);
  }
  return start;
};

const listen = (port: number): Promise<net.Server | undefined> =>
  new Promise((resolve, reject) => {
    const server = net.createServer((socket) => socket.destroy());
    server.once("error", (error: NodeJS.ErrnoException) => {
      if (error.code !== undefined && busyCodes.has(error.code)) {
        resolve(undefined);
        return;
      }
      reject(error);
    });
    server.listen({ port, host: "127.0.0.1", backlog: 1 }, () => {
      server.unref();
      resolve(server);
    });
  });

const close = (server: net.Server): Promise<void> =>
  new Promise((resolve) => {
    held.delete(server);
    server.close(() => resolve());
  });

export async function reservePorts(count: number): Promise<PortReservation> {
  const start = allocatorStart();
  const offset = randomInt(span);
  const guards: net.Server[] = [];
  const ports: number[] = [];
  const release = async (): Promise<void> => {
    await Promise.all(guards.splice(0).map(close));
  };
  try {
    for (let i = 0; i < span && ports.length < count; i++) {
      const port = start + ((offset + i) % span);
      const guard = await listen(port + span);
      if (guard === undefined) {
        continue;
      }
      held.add(guard);
      guards.push(guard);
      const probe = await listen(port);
      if (probe === undefined) {
        guards.pop();
        await close(guard);
        continue;
      }
      await close(probe);
      ports.push(port);
    }
  } catch (error) {
    await release();
    throw error;
  }
  if (ports.length < count) {
    await release();
    throw new Error(`only ${ports.length} of ${count} ports were free in ${start}-${start + span - 1}`);
  }
  return { ports, release };
}
