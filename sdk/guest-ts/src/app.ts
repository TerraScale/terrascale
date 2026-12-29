import type { AppCallInput } from "./clients/apps.ts";
import { Context, createEnv, type ContextResponse, type GuestEnv } from "./context.ts";
import { validateManifestDescription, type ManifestDescription } from "./describe.ts";
import type { LiveOptions, ProxyOptions } from "./directives.ts";
import { readInputFrame, writeOutputFrame } from "./host.ts";
import { GuestRequest, GuestResponse, normalizeResponse } from "./http.ts";
import { installPolyfills } from "./polyfills.ts";
import { err, ok, type HostError, type Result } from "./result.ts";
import { captureUnhandledError, resetTelemetryScope } from "./telemetry.ts";
import {
  compileRoute,
  joinPaths,
  matchMiddlewarePrefix,
  matchRoute,
  type RoutePattern,
} from "./router.ts";
import type {
  CronInput,
  JobInput,
  JsonObject,
  LiveRenderInput,
  LiveRenderOutput,
  PaymentConfirmInput,
  PaymentConfirmOutcome,
  PaymentQuote,
  PaymentQuoteInput,
  ProxyTransformInput,
  ProxyTransformOutput,
  QueueMessageInput,
  RequestMeta,
  SocketCloseInput,
  SocketMessageInput,
  SocketOutput,
  WireFormat,
} from "./types.ts";

export { Context, createEnv, type ContextResponse, type GuestEnv };

export type Next = () => Promise<ContextResponse | void> | ContextResponse | void;
export type Handler<V extends JsonObject = JsonObject> = (
  c: Context<V>,
  next: Next,
) => Promise<ContextResponse> | ContextResponse;
export type Middleware<V extends JsonObject = JsonObject> = (
  c: Context<V>,
  next: Next,
) => Promise<ContextResponse | void> | ContextResponse | void;

export type CronHandler = (input: CronInput, env: GuestEnv) => Promise<Result<void, HostError>> | Result<void, HostError>;
export type QueueHandler<T = unknown> = (
  input: QueueMessageInput<T>,
  env: GuestEnv,
) => Promise<Result<void, HostError>> | Result<void, HostError>;
export type JobHandler<T = unknown> = (
  input: JobInput<T>,
  env: GuestEnv,
) => Promise<Result<void, HostError>> | Result<void, HostError>;
export interface ToolOutput {
  readonly result: unknown;
  readonly body?: Uint8Array;
}
export type ToolHandler = (
  input: AppCallInput,
  body: Uint8Array,
  env: GuestEnv,
) => Promise<Result<ToolOutput, HostError>> | Result<ToolOutput, HostError>;
export type PaymentQuoteHandler = (
  input: PaymentQuoteInput,
  env: GuestEnv,
) => Promise<Result<PaymentQuote, HostError>> | Result<PaymentQuote, HostError>;
export type PaymentConfirmHandler = (
  input: PaymentConfirmInput,
  env: GuestEnv,
) => Promise<Result<PaymentConfirmOutcome, HostError>> | Result<PaymentConfirmOutcome, HostError>;
export interface PaymentHandlers {
  readonly quote: PaymentQuoteHandler;
  readonly confirm: PaymentConfirmHandler;
}

const MAX_PAYMENT_AMOUNT = 99_999_999;
const CURRENCY_RE = /^[A-Za-z]{3}$/;

export function validatePaymentQuote(
  quote: PaymentQuote,
  expectedReference: string,
): Result<PaymentQuote, HostError> {
  if (quote.reference !== expectedReference) {
    return err({
      code: "invalid_request",
      message: "Payment quote reference must match the requested reference.",
      retryable: false,
    });
  }
  if (
    typeof quote.amount !== "number" ||
    !Number.isInteger(quote.amount) ||
    quote.amount < 1 ||
    quote.amount > MAX_PAYMENT_AMOUNT
  ) {
    return err({
      code: "invalid_request",
      message: `Payment amount must be an integer between 1 and ${MAX_PAYMENT_AMOUNT}.`,
      retryable: false,
    });
  }
  if (!CURRENCY_RE.test(quote.currency)) {
    return err({
      code: "invalid_request",
      message: "Payment currency must be 3 ASCII letters.",
      retryable: false,
    });
  }
  const title = quote.title.trim();
  if (title.length === 0 || quote.title.length > 256) {
    return err({
      code: "invalid_request",
      message: "Payment title must be 1 to 256 characters.",
      retryable: false,
    });
  }
  const out: {
    reference: string;
    amount: number;
    currency: string;
    title: string;
    language?: "pt-BR" | "en";
  } = {
    reference: quote.reference,
    amount: quote.amount,
    currency: quote.currency.toLowerCase(),
    title: quote.title,
  };
  if (quote.language !== undefined) {
    out.language = quote.language === "pt-BR" ? "pt-BR" : "en";
  }
  return ok(out);
}
export type LiveRenderHandler<S extends JsonObject = JsonObject> = (
  input: LiveRenderInput<S>,
  env: GuestEnv,
) => Promise<LiveRenderOutput<S>> | LiveRenderOutput<S>;
export type ProxyTransformHandler<S extends JsonObject = JsonObject> = (
  input: ProxyTransformInput<S>,
  env: GuestEnv,
) => Promise<ProxyTransformOutput<S>> | ProxyTransformOutput<S>;

export interface SocketHandlers<S extends JsonObject = JsonObject> {
  readonly connect: (c: Context) => Promise<GuestResponse> | GuestResponse;
  readonly message?: (
    input: SocketMessageInput<S>,
    body: Uint8Array,
    env: GuestEnv,
  ) => Promise<SocketOutput<S> & { readonly body?: Uint8Array }> | (SocketOutput<S> & { readonly body?: Uint8Array });
  readonly close?: (
    input: SocketCloseInput<S>,
    env: GuestEnv,
  ) => Promise<SocketOutput<S>> | SocketOutput<S>;
}

interface RouteEntry<V extends JsonObject> {
  readonly method: string;
  readonly pattern: RoutePattern;
  readonly handlers: readonly (Handler<V> | Middleware<V>)[];
}

interface MiddlewareEntry<V extends JsonObject> {
  readonly pattern: RoutePattern | null;
  readonly handlers: readonly Middleware<V>[];
}

export class App<V extends JsonObject = JsonObject> {
  private readonly routes: RouteEntry<V>[] = [];
  private readonly middlewares: MiddlewareEntry<V>[] = [];
  private readonly crons = new Map<string, CronHandler>();
  private defaultCron: CronHandler | undefined;
  private readonly queues = new Map<string, QueueHandler<unknown>>();
  private defaultQueue: QueueHandler<unknown> | undefined;
  private readonly jobs = new Map<string, JobHandler<unknown>>();
  private readonly tools = new Map<string, ToolHandler>();
  private manifestDescription: ManifestDescription | undefined;
  private paymentHandlers: PaymentHandlers | undefined;
  private readonly liveRenders = new Map<string, LiveRenderHandler<JsonObject>>();
  private readonly proxyTransforms = new Map<string, ProxyTransformHandler<JsonObject>>();
  private beforeUploadHandler: Handler<V> | undefined;
  private socketHandlers: SocketHandlers<JsonObject> | undefined;
  private notFoundHandler: (c: Context<V>) => Promise<ContextResponse> | ContextResponse = (c) =>
    c.text("Not Found", 404);
  private errorHandler: (error: unknown, c: Context<V>) => Promise<ContextResponse> | ContextResponse = (
    _error,
    c,
  ) => c.json({ error: "internal", message: "Internal error." }, 500);
  private readonly prefix: string;
  private readonly envFactory: () => GuestEnv;

  constructor(prefix = "", envFactory: () => GuestEnv = createEnv) {
    this.prefix = prefix;
    this.envFactory = envFactory;
  }

  basePath(prefix: string): App<V> {
    const combined = joinPaths(this.prefix, prefix);
    const child = new App<V>(combined, this.envFactory);
    const parent = this;
    child.addRoute = (method, path, handlers) => {
      parent.addRoute(method, joinPaths(prefix, path), handlers);
      return child;
    };
    return child;
  }

  private addRoute(method: string, path: string, handlers: readonly (Handler<V> | Middleware<V>)[]): this {
    this.routes.push({
      method: method.toUpperCase(),
      pattern: compileRoute(joinPaths(this.prefix, path)),
      handlers,
    });
    return this;
  }

  on(method: string, path: string, ...handlers: (Handler<V> | Middleware<V>)[]): this {
    return this.addRoute(method, path, handlers);
  }

  get(path: string, ...handlers: (Handler<V> | Middleware<V>)[]): this {
    return this.addRoute("GET", path, handlers);
  }

  post(path: string, ...handlers: (Handler<V> | Middleware<V>)[]): this {
    return this.addRoute("POST", path, handlers);
  }

  put(path: string, ...handlers: (Handler<V> | Middleware<V>)[]): this {
    return this.addRoute("PUT", path, handlers);
  }

  patch(path: string, ...handlers: (Handler<V> | Middleware<V>)[]): this {
    return this.addRoute("PATCH", path, handlers);
  }

  delete(path: string, ...handlers: (Handler<V> | Middleware<V>)[]): this {
    return this.addRoute("DELETE", path, handlers);
  }

  options(path: string, ...handlers: (Handler<V> | Middleware<V>)[]): this {
    return this.addRoute("OPTIONS", path, handlers);
  }

  head(path: string, ...handlers: (Handler<V> | Middleware<V>)[]): this {
    return this.addRoute("HEAD", path, handlers);
  }

  all(path: string, ...handlers: (Handler<V> | Middleware<V>)[]): this {
    return this.addRoute("*", path, handlers);
  }

  upload(path: string, ...handlers: (Handler<V> | Middleware<V>)[]): this {
    return this.addRoute("POST", path, handlers);
  }

  live(path: string, options: LiveOptions | ((c: Context<V>) => LiveOptions | Promise<LiveOptions>)): this {
    return this.get(path, async (c) => {
      const resolved = typeof options === "function" ? await options(c) : options;
      return c.live(resolved);
    });
  }

  proxy(
    path: string,
    method: string,
    options: ProxyOptions | ((c: Context<V>) => ProxyOptions | Promise<ProxyOptions>),
  ): this {
    return this.on(method, path, async (c) => {
      const resolved = typeof options === "function" ? await options(c) : options;
      return c.proxy(resolved, c.req.bytes());
    });
  }

  use(pathOrMiddleware: string | Middleware<V>, ...rest: Middleware<V>[]): this {
    if (typeof pathOrMiddleware === "string") {
      this.middlewares.push({
        pattern: compileRoute(joinPaths(this.prefix, pathOrMiddleware)),
        handlers: rest,
      });
    } else {
      this.middlewares.push({
        pattern: this.prefix ? compileRoute(joinPaths(this.prefix, "*")) : null,
        handlers: [pathOrMiddleware, ...rest],
      });
    }
    return this;
  }

  notFound(handler: (c: Context<V>) => Promise<ContextResponse> | ContextResponse): this {
    this.notFoundHandler = handler;
    return this;
  }

  onError(handler: (error: unknown, c: Context<V>) => Promise<ContextResponse> | ContextResponse): this {
    this.errorHandler = handler;
    return this;
  }

  cron(nameOrHandler: string | CronHandler, handler?: CronHandler): this {
    if (typeof nameOrHandler === "function") {
      this.defaultCron = nameOrHandler;
    } else if (handler) {
      this.crons.set(nameOrHandler, handler);
    }
    return this;
  }

  queue<T = unknown>(nameOrHandler: string | QueueHandler<T>, handler?: QueueHandler<T>): this {
    if (typeof nameOrHandler === "function") {
      this.defaultQueue = nameOrHandler as QueueHandler<unknown>;
    } else if (handler) {
      this.queues.set(nameOrHandler, handler as QueueHandler<unknown>);
    }
    return this;
  }

  job<T = unknown>(exportName: string, handler: JobHandler<T>): this {
    this.jobs.set(exportName, handler as JobHandler<unknown>);
    return this;
  }

  tool(exportName: string, handler: ToolHandler): this {
    this.tools.set(exportName, handler);
    return this;
  }

  describe(description: ManifestDescription): this {
    this.manifestDescription = description;
    return this;
  }

  payment(handlers: PaymentHandlers): this {
    this.paymentHandlers = handlers;
    activePaymentApp = this as App<JsonObject>;
    return this;
  }

  beforeUpload(handler: Handler<V>): this {
    this.beforeUploadHandler = handler;
    return this;
  }

  liveRender<S extends JsonObject = JsonObject>(exportName: string, handler: LiveRenderHandler<S>): this {
    this.liveRenders.set(exportName, handler as LiveRenderHandler<JsonObject>);
    return this;
  }

  proxyTransform<S extends JsonObject = JsonObject>(
    exportName: string,
    handler: ProxyTransformHandler<S>,
  ): this {
    this.proxyTransforms.set(exportName, handler as ProxyTransformHandler<JsonObject>);
    return this;
  }

  socket<S extends JsonObject = JsonObject>(handlers: SocketHandlers<S>): this {
    this.socketHandlers = handlers as SocketHandlers<JsonObject>;
    return this;
  }

  async dispatch(meta: RequestMeta, body: Uint8Array): Promise<GuestResponse> {
    resetTelemetryScope();
    const req = new GuestRequest(meta, body);
    const env = this.envFactory();
    const ctx = new Context<V>(req, env);

    const chain: (Handler<V> | Middleware<V>)[] = [];
    for (const mw of this.middlewares) {
      if (mw.pattern === null || matchMiddlewarePrefix(mw.pattern, req.path)) {
        for (const h of mw.handlers) {
          chain.push(h);
        }
      }
    }

    let matchedRoute: RouteEntry<V> | undefined;
    let matchedParams: Record<string, string> | null = null;
    for (const route of this.routes) {
      if (route.method !== "*" && route.method !== req.method) {
        continue;
      }
      const params = matchRoute(route.pattern, req.path);
      if (params !== null) {
        matchedRoute = route;
        matchedParams = params;
        break;
      }
    }

    if (matchedRoute && matchedParams) {
      req.setParams(matchedParams);
      for (const h of matchedRoute.handlers) {
        chain.push(h);
      }
    }

    let index = 0;
    let finalResponse: GuestResponse | undefined;

    const next: Next = async () => {
      const current = chain[index++];
      if (!current) {
        if (!matchedRoute) {
          finalResponse = normalizeResponse(await this.notFoundHandler(ctx));
        }
        return finalResponse;
      }
      const result = await current(ctx, next);
      if (result) {
        finalResponse = normalizeResponse(result);
      }
      return finalResponse;
    };

    try {
      await next();
      if (!finalResponse) {
        finalResponse = normalizeResponse(await this.notFoundHandler(ctx));
      }
      return finalResponse;
    } catch (error) {
      captureUnhandledError(error, {
        trigger: "http",
        method: req.method,
        path: req.path,
      });
      return normalizeResponse(await this.errorHandler(error, ctx));
    }
  }

  private emitResponse(res: GuestResponse, format?: WireFormat): number {
    const written = writeOutputFrame(res.toMeta() as unknown as JsonObject, res.body, format);
    if (!written.ok) {
      throw new Error(written.error.message);
    }
    return 0;
  }

  async handle(): Promise<number> {
    installPolyfills();
    const frame = readInputFrame<RequestMeta & JsonObject>();
    if (!frame.ok) {
      throw new Error(frame.error.message);
    }
    const response = await this.dispatch(frame.data.meta, frame.data.body);
    return this.emitResponse(response, frame.data.format);
  }

  async paymentQuote(): Promise<number> {
    installPolyfills();
    resetTelemetryScope();
    const frame = readInputFrame<PaymentQuoteInput & JsonObject>();
    if (!frame.ok) {
      throw new Error(frame.error.message);
    }
    if (!this.paymentHandlers) {
      throw new Error("No payment_quote handler registered.");
    }
    try {
      const result = await this.paymentHandlers.quote(frame.data.meta, this.envFactory());
      if (!result.ok) {
        throw new Error(`${result.error.code}: ${result.error.message}`);
      }
      const validated = validatePaymentQuote(result.data, frame.data.meta.reference);
      if (!validated.ok) {
        throw new Error(`${validated.error.code}: ${validated.error.message}`);
      }
      const written = writeOutputFrame(
        validated.data as unknown as JsonObject,
        undefined,
        frame.data.format,
      );
      if (!written.ok) {
        throw new Error(written.error.message);
      }
      return 0;
    } catch (error) {
      captureUnhandledError(error, { trigger: "payment_quote" });
      throw error;
    }
  }

  async paymentConfirm(): Promise<number> {
    installPolyfills();
    resetTelemetryScope();
    const frame = readInputFrame<PaymentConfirmInput & JsonObject>();
    if (!frame.ok) {
      throw new Error(frame.error.message);
    }
    if (!this.paymentHandlers) {
      throw new Error("No payment_confirm handler registered.");
    }
    const input = frame.data.meta;
    if (!Number.isInteger(input.amount) || input.amount < 1 || input.amount > MAX_PAYMENT_AMOUNT) {
      const written = writeOutputFrame({ status: 409 }, undefined, frame.data.format);
      if (!written.ok) throw new Error(written.error.message);
      return 0;
    }
    try {
      const result = await this.paymentHandlers.confirm(input, this.envFactory());
      if (!result.ok) {
        throw new Error(`${result.error.code}: ${result.error.message}`);
      }
      const meta: JsonObject = result.data.accepted
        ? {
            status: 200,
            reference: input.reference,
            receipt: input.receipt,
            amount: input.amount,
            currency: input.currency,
          }
        : { status: result.data.status ?? 409 };
      const written = writeOutputFrame(meta, undefined, frame.data.format);
      if (!written.ok) {
        throw new Error(written.error.message);
      }
      return 0;
    } catch (error) {
      captureUnhandledError(error, { trigger: "payment_confirm" });
      throw error;
    }
  }

  async onBeforeUpload(): Promise<number> {
    installPolyfills();
    resetTelemetryScope();
    const frame = readInputFrame<RequestMeta & JsonObject>();
    if (!frame.ok) {
      throw new Error(frame.error.message);
    }
    const env = this.envFactory();
    const ctx = new Context<V>(new GuestRequest(frame.data.meta, frame.data.body), env);
    if (!this.beforeUploadHandler) {
      return this.emitResponse(ctx.text("Forbidden", 403), frame.data.format);
    }
    try {
      const response = normalizeResponse(await this.beforeUploadHandler(ctx, () => undefined));
      return this.emitResponse(response, frame.data.format);
    } catch (error) {
      captureUnhandledError(error, { trigger: "before_upload" });
      throw error;
    }
  }

  async onCron(): Promise<number> {
    installPolyfills();
    resetTelemetryScope();
    const frame = readInputFrame<CronInput & JsonObject>();
    if (!frame.ok) {
      throw new Error(frame.error.message);
    }
    const handler = this.crons.get(frame.data.meta.name) ?? this.defaultCron;
    if (!handler) {
      throw new Error(`No cron handler registered for '${frame.data.meta.name}'.`);
    }
    try {
      const result = await handler(frame.data.meta, this.envFactory());
      if (!result.ok) {
        throw new Error(`${result.error.code}: ${result.error.message}`);
      }
      const written = writeOutputFrame({ ok: true }, undefined, frame.data.format);
      if (!written.ok) {
        throw new Error(written.error.message);
      }
      return 0;
    } catch (error) {
      captureUnhandledError(error, { trigger: "cron", name: frame.data.meta.name });
      throw error;
    }
  }

  async onQueueMessage(): Promise<number> {
    installPolyfills();
    resetTelemetryScope();
    const frame = readInputFrame<QueueMessageInput<unknown> & JsonObject>();
    if (!frame.ok) {
      throw new Error(frame.error.message);
    }
    const handler = this.queues.get(frame.data.meta.queue) ?? this.defaultQueue;
    if (!handler) {
      throw new Error(`No queue handler registered for '${frame.data.meta.queue}'.`);
    }
    try {
      const result = await handler(frame.data.meta, this.envFactory());
      if (!result.ok) {
        throw new Error(`${result.error.code}: ${result.error.message}`);
      }
      const written = writeOutputFrame({ ok: true }, undefined, frame.data.format);
      if (!written.ok) {
        throw new Error(written.error.message);
      }
      return 0;
    } catch (error) {
      captureUnhandledError(error, { trigger: "queue", queue: frame.data.meta.queue });
      throw error;
    }
  }

  async runJob(exportName: string): Promise<number> {
    installPolyfills();
    resetTelemetryScope();
    const frame = readInputFrame<JobInput<unknown> & JsonObject>();
    if (!frame.ok) {
      throw new Error(frame.error.message);
    }
    const handler = this.jobs.get(exportName);
    if (!handler) {
      throw new Error(`No job handler registered for '${exportName}'.`);
    }
    try {
      const result = await handler(frame.data.meta, this.envFactory());
      if (!result.ok) {
        throw new Error(`${result.error.code}: ${result.error.message}`);
      }
      const written = writeOutputFrame({ ok: true }, undefined, frame.data.format);
      if (!written.ok) {
        throw new Error(written.error.message);
      }
      return 0;
    } catch (error) {
      captureUnhandledError(error, { trigger: "job", export: exportName });
      throw error;
    }
  }

  async runTool(exportName: string): Promise<number> {
    installPolyfills();
    resetTelemetryScope();
    const frame = readInputFrame<AppCallInput & JsonObject>();
    if (!frame.ok) {
      throw new Error(frame.error.message);
    }
    const handler = this.tools.get(exportName);
    if (!handler) {
      throw new Error(`No tool handler registered for '${exportName}'.`);
    }
    try {
      const result = await handler(frame.data.meta, frame.data.body, this.envFactory());
      if (!result.ok) {
        throw new Error(`${result.error.code}: ${result.error.message}`);
      }
      const written = writeOutputFrame(
        { result: result.data.result },
        result.data.body,
        frame.data.format,
      );
      if (!written.ok) {
        throw new Error(written.error.message);
      }
      return 0;
    } catch (error) {
      captureUnhandledError(error, { trigger: "tool", export: exportName });
      throw error;
    }
  }

  describeManifest(): number {
    installPolyfills();
    const frame = readInputFrame<JsonObject>();
    if (!frame.ok) {
      throw new Error(frame.error.message);
    }
    if (!this.manifestDescription) {
      throw new Error("No manifest description registered.");
    }
    const validated = validateManifestDescription(this.manifestDescription);
    if (!validated.ok) {
      throw new Error(`${validated.error.code}: ${validated.error.message}`);
    }
    const written = writeOutputFrame(
      validated.data as unknown as JsonObject,
      undefined,
      frame.data.format,
    );
    if (!written.ok) {
      throw new Error(written.error.message);
    }
    return 0;
  }

  async runLiveRender(exportName: string): Promise<number> {
    installPolyfills();
    resetTelemetryScope();
    const frame = readInputFrame<LiveRenderInput<JsonObject> & JsonObject>();
    if (!frame.ok) {
      throw new Error(frame.error.message);
    }
    const handler = this.liveRenders.get(exportName);
    if (!handler) {
      throw new Error(`No live render handler registered for '${exportName}'.`);
    }
    try {
      const output = await handler(frame.data.meta, this.envFactory());
      const written = writeOutputFrame(output as unknown as JsonObject, undefined, frame.data.format);
      if (!written.ok) {
        throw new Error(written.error.message);
      }
      return 0;
    } catch (error) {
      captureUnhandledError(error, { trigger: "live_render", export: exportName });
      throw error;
    }
  }

  async runProxyTransform(exportName: string): Promise<number> {
    installPolyfills();
    resetTelemetryScope();
    const frame = readInputFrame<ProxyTransformInput<JsonObject> & JsonObject>();
    if (!frame.ok) {
      throw new Error(frame.error.message);
    }
    const handler = this.proxyTransforms.get(exportName);
    if (!handler) {
      throw new Error(`No proxy transform handler registered for '${exportName}'.`);
    }
    try {
      const output = await handler(frame.data.meta, this.envFactory());
      const written = writeOutputFrame(output as unknown as JsonObject, undefined, frame.data.format);
      if (!written.ok) {
        throw new Error(written.error.message);
      }
      return 0;
    } catch (error) {
      captureUnhandledError(error, { trigger: "proxy_transform", export: exportName });
      throw error;
    }
  }

  async onWsConnect(): Promise<number> {
    installPolyfills();
    resetTelemetryScope();
    const frame = readInputFrame<RequestMeta & JsonObject>();
    if (!frame.ok) {
      throw new Error(frame.error.message);
    }
    const ctx = new Context(new GuestRequest(frame.data.meta, frame.data.body), this.envFactory());
    if (!this.socketHandlers) {
      return this.emitResponse(ctx.text("WebSockets disabled", 404), frame.data.format);
    }
    try {
      const response = await this.socketHandlers.connect(ctx);
      return this.emitResponse(response, frame.data.format);
    } catch (error) {
      captureUnhandledError(error, { trigger: "ws_connect" });
      throw error;
    }
  }

  async onWsMessage(): Promise<number> {
    installPolyfills();
    resetTelemetryScope();
    const frame = readInputFrame<SocketMessageInput<JsonObject> & JsonObject>();
    if (!frame.ok) {
      throw new Error(frame.error.message);
    }
    if (!this.socketHandlers?.message) {
      const written = writeOutputFrame({ actions: [] }, undefined, frame.data.format);
      if (!written.ok) throw new Error(written.error.message);
      return 0;
    }
    try {
      const out = await this.socketHandlers.message(frame.data.meta, frame.data.body, this.envFactory());
      const meta: JsonObject = { actions: out.actions };
      if (out.state !== undefined) meta.state = out.state;
      if (out.parts !== undefined) meta.parts = out.parts;
      const written = writeOutputFrame(meta, out.body, frame.data.format);
      if (!written.ok) throw new Error(written.error.message);
      return 0;
    } catch (error) {
      captureUnhandledError(error, { trigger: "ws_message" });
      throw error;
    }
  }

  async onWsClose(): Promise<number> {
    installPolyfills();
    resetTelemetryScope();
    const frame = readInputFrame<SocketCloseInput<JsonObject> & JsonObject>();
    if (!frame.ok) {
      throw new Error(frame.error.message);
    }
    if (!this.socketHandlers?.close) {
      const written = writeOutputFrame({ actions: [] }, undefined, frame.data.format);
      if (!written.ok) throw new Error(written.error.message);
      return 0;
    }
    try {
      const out = await this.socketHandlers.close(frame.data.meta, this.envFactory());
      const meta: JsonObject = { actions: out.actions };
      if (out.state !== undefined) meta.state = out.state;
      const written = writeOutputFrame(meta, undefined, frame.data.format);
      if (!written.ok) throw new Error(written.error.message);
      return 0;
    } catch (error) {
      captureUnhandledError(error, { trigger: "ws_close" });
      throw error;
    }
  }
}

let activePaymentApp: App<JsonObject> | undefined;

export function payment_quote(): Promise<number> {
  if (!activePaymentApp) {
    throw new Error("No payment_quote handler registered.");
  }
  return activePaymentApp.paymentQuote();
}

export function payment_confirm(): Promise<number> {
  if (!activePaymentApp) {
    throw new Error("No payment_confirm handler registered.");
  }
  return activePaymentApp.paymentConfirm();
}

export function createApp<V extends JsonObject = JsonObject>(): App<V> {
  return new App<V>();
}

export function runResult<T>(value: Result<T, HostError>): T {
  if (!value.ok) {
    throw new Error(`${value.error.code}: ${value.error.message}`);
  }
  return value.data;
}

export { err, ok };
