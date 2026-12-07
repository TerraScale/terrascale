export class Stall {
  readonly #ms: number;
  readonly #onStall: () => void;
  #timer: ReturnType<typeof setTimeout> | undefined;
  #stalled = false;

  constructor(ms: number, onStall: () => void) {
    this.#ms = ms;
    this.#onStall = onStall;
  }

  get stalled(): boolean {
    return this.#stalled;
  }

  arm(): void {
    this.disarm();
    if (this.#stalled) {
      return;
    }
    this.#timer = setTimeout(() => {
      this.#timer = undefined;
      this.#stalled = true;
      this.#onStall();
    }, this.#ms);
  }

  disarm(): void {
    if (this.#timer !== undefined) {
      clearTimeout(this.#timer);
      this.#timer = undefined;
    }
  }
}

export function watchUpload(body: ReadableStream<Uint8Array>, stall: Stall): ReadableStream<Uint8Array> {
  return body.pipeThrough(
    new TransformStream<Uint8Array, Uint8Array>({
      transform(chunk, controller) {
        stall.arm();
        controller.enqueue(chunk);
      },
    }),
  );
}

export function watchResponse(response: Response, stall: Stall): Response {
  const body = response.body;
  if (body === null) {
    stall.disarm();
    return response;
  }
  const reader = body.getReader();
  const watched = new ReadableStream<Uint8Array>(
    {
      async pull(controller) {
        stall.arm();
        try {
          const chunk = await reader.read();
          stall.disarm();
          if (chunk.done) {
            controller.close();
          } else {
            controller.enqueue(chunk.value);
          }
        } catch (cause) {
          stall.disarm();
          controller.error(cause);
        }
      },
      async cancel(reason) {
        stall.disarm();
        await reader.cancel(reason).catch(() => undefined);
      },
    },
    { highWaterMark: 0 },
  );
  stall.disarm();
  return new Response(watched, { status: response.status, statusText: response.statusText, headers: response.headers });
}
