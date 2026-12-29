import { stringifyJson } from "./numbers.ts";
import { escapeHtml, isSafeHtml, raw, type SafeHtml } from "./html.ts";
import type { JsonObject, LiveRenderEvent } from "./types.ts";

export interface DatastarActionOptions {
  readonly contentType?: "json" | "form";
  readonly headers?: Readonly<Record<string, string>>;
  readonly includeLocal?: boolean;
}

export function escapeJsonForAttr(value: unknown): string {
  return escapeHtml(stringifyJson(value));
}

export const ds = {
  signals(initial: JsonObject): SafeHtml {
    return raw(`data-signals='${escapeJsonForAttr(initial)}'`);
  },
  signal(name: string, value: unknown): SafeHtml {
    return raw(`data-signals:${escapeHtml(name)}='${escapeJsonForAttr(value)}'`);
  },
  bind(name: string): SafeHtml {
    return raw(`data-bind:${escapeHtml(name)}`);
  },
  text(expression: string): SafeHtml {
    return raw(`data-text="${escapeHtml(expression)}"`);
  },
  show(expression: string): SafeHtml {
    return raw(`data-show="${escapeHtml(expression)}"`);
  },
  class(classes: Readonly<Record<string, string>>): SafeHtml {
    return raw(`data-class='${escapeJsonForAttr(classes)}'`);
  },
  attr(attrs: Readonly<Record<string, string>>): SafeHtml {
    return raw(`data-attr='${escapeJsonForAttr(attrs)}'`);
  },
  on(event: string, expression: string, modifiers?: readonly string[]): SafeHtml {
    const suffix = modifiers && modifiers.length > 0 ? `__${modifiers.join("__")}` : "";
    return raw(`data-on:${escapeHtml(event + suffix)}="${escapeHtml(expression)}"`);
  },
  init(expression: string): SafeHtml {
    return raw(`data-init="${escapeHtml(expression)}"`);
  },
  indicator(name: string): SafeHtml {
    return raw(`data-indicator:${escapeHtml(name)}`);
  },
  ref(name: string): SafeHtml {
    return raw(`data-ref:${escapeHtml(name)}`);
  },
  ignore(): SafeHtml {
    return raw("data-ignore");
  },
  action(
    method: "get" | "post" | "put" | "patch" | "delete",
    url: string,
    opts?: DatastarActionOptions,
  ): string {
    const quoted = stringifyJson(url);
    if (!opts) {
      return `@${method}(${quoted})`;
    }
    const config: Record<string, unknown> = {};
    if (opts.contentType !== undefined) config.contentType = opts.contentType;
    if (opts.headers !== undefined) config.headers = opts.headers;
    if (opts.includeLocal !== undefined) config.includeLocal = opts.includeLocal;
    if (Object.keys(config).length === 0) {
      return `@${method}(${quoted})`;
    }
    return `@${method}(${quoted}, ${stringifyJson(config)})`;
  },
};

export interface ElementsEventOptions {
  readonly selector?: string;
  readonly mode?: "outer" | "inner" | "prepend" | "append" | "before" | "after" | "replace" | "remove";
}

export function elementsEvent(
  content: string | SafeHtml,
  opts?: ElementsEventOptions,
): LiveRenderEvent {
  const html = isSafeHtml(content) ? content.value : content;
  const ev: { type: "elements"; html: string; selector?: string; mode?: string } = {
    type: "elements",
    html,
  };
  if (opts?.selector !== undefined) ev.selector = opts.selector;
  if (opts?.mode !== undefined) ev.mode = opts.mode;
  return ev;
}

export function signalsEvent(signals: JsonObject): LiveRenderEvent {
  return { type: "signals", signals };
}

export function customEvent(name: string, data?: unknown): LiveRenderEvent {
  if (data === undefined) {
    return { type: "event", name };
  }
  return { type: "event", name, data };
}

export function redirectEvent(url: string): LiveRenderEvent {
  return { type: "redirect", url };
}

export function closeEvent(): LiveRenderEvent {
  return { type: "close" };
}
