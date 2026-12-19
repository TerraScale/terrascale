export async function connect(port: number, secret: string, database: string) {
  const headers = [
    "POST /mcp HTTP/1.1",
    `Host: 127.0.0.1:${port}`,
    "Connection: keep-alive",
    "Content-Type: application/json",
    `Authorization: Bearer ${secret}`,
    `X-TerraScale-Database: ${database}`,
    "Content-Length: ",
  ].join("\r\n");
  let pending: { resolve: (text: string) => void; reject: (error: Error) => void } | undefined;
  let partial: Buffer | undefined;
  function fail(error: Error) {
    pending?.reject(error);
    pending = undefined;
  }
  const socket = await Bun.connect({
    hostname: "127.0.0.1",
    port,
    socket: {
      open(socket) {
        socket.setNoDelay(true);
      },
      data(socket, chunk) {
        const bytes = partial ? Buffer.concat([partial, chunk]) : chunk;
        const offset = bytes.indexOf("\r\n\r\n");
        if (offset < 0) {
          partial = bytes;
          return;
        }
        const head = bytes.toString("ascii", 0, offset);
        const length = Number(/\r\ncontent-length: (\d+)\b/i.exec(head)?.[1]);
        if (!head.startsWith("HTTP/1.1 200 ") || !Number.isSafeInteger(length) || length <= 0) {
          fail(new Error(`Expected HTTP 200 with Content-Length from /mcp, received ${head.split("\r\n")[0]}`));
          return;
        }
        const end = offset + 4 + length;
        if (bytes.length < end) {
          partial = bytes;
          return;
        }
        if (bytes.length !== end || !pending) {
          fail(new Error("Unexpected bytes in sequential HTTP response"));
          return;
        }
        partial = undefined;
        pending.resolve(bytes.toString("utf8", offset + 4, end));
        pending = undefined;
      },
      timeout(socket) {
        fail(new Error("HTTP request timed out"));
        socket.terminate();
      },
      close() {
        fail(new Error("HTTP connection closed"));
      },
      error(_, error) {
        fail(error);
      },
    },
  });
  return {
    send: (body: string) => new Promise<string>((resolve, reject) => {
      if (pending) throw new Error("Only one request may be in flight");
      pending = { resolve, reject };
      socket.timeout(15);
      const request = headers + Buffer.byteLength(body) + "\r\n\r\n" + body;
      if (socket.write(request) !== Buffer.byteLength(request)) fail(new Error("Incomplete HTTP POST"));
    }),
    close: () => socket.end(),
  };
}
