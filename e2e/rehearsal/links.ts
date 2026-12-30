import net from "node:net";
import { createInterface } from "node:readline";

for await (const line of createInterface({ input: process.stdin })) {
  const { key, target, ms } = JSON.parse(line) as { key: string; target: number; ms: number };
  const relay = (from: net.Socket, to: net.Socket): void => {
    from.on("data", (chunk) => setTimeout(() => { if (to.writable) to.write(chunk); }, ms));
    from.on("close", () => setTimeout(() => to.destroy(), ms));
    from.on("error", () => to.destroy());
  };
  const server = net.createServer({ noDelay: true }, (client) => {
    const upstream = net.connect({ port: target, host: "127.0.0.1", noDelay: true });
    relay(client, upstream);
    relay(upstream, client);
  });
  server.listen(0, "127.0.0.1", () => console.log(JSON.stringify({ key, port: (server.address() as net.AddressInfo).port })));
}
process.exit(0);
