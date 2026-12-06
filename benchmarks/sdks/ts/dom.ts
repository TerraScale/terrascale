import { Window } from "happy-dom";

const DOM_GLOBALS = [
  "document",
  "Node",
  "Element",
  "HTMLElement",
  "HTMLIFrameElement",
  "HTMLInputElement",
  "HTMLTextAreaElement",
  "HTMLSelectElement",
  "HTMLOptionElement",
  "HTMLFormElement",
  "HTMLButtonElement",
  "SVGElement",
  "Text",
  "Comment",
  "DocumentFragment",
  "MutationObserver",
  "Event",
  "CustomEvent",
  "UIEvent",
  "MouseEvent",
  "KeyboardEvent",
  "FocusEvent",
  "InputEvent",
  "getComputedStyle",
  "requestAnimationFrame",
  "cancelAnimationFrame",
] as const;

export type BrowserDom = {
  readonly window: Window;
  readonly document: Document;
  close(): Promise<void>;
};

export function installDom(url: string): BrowserDom {
  const window = new Window({ url, width: 1280, height: 800 });
  const target = globalThis as Record<string, unknown>;
  const source = window as unknown as Record<string, unknown>;
  Object.defineProperty(target, "window", { value: window, configurable: true, writable: true });
  Object.defineProperty(target, "self", { value: window, configurable: true, writable: true });
  for (const key of DOM_GLOBALS) {
    const value = source[key];
    const bound = typeof value === "function" && /^[a-z]/.test(key) ? (value as (...args: unknown[]) => unknown).bind(window) : value;
    Object.defineProperty(target, key, { value: bound, configurable: true, writable: true });
  }
  Object.defineProperty(target, "IS_REACT_ACT_ENVIRONMENT", { value: false, configurable: true, writable: true });
  const document = window.document as unknown as Document;
  return {
    window,
    document,
    async close() {
      await window.happyDOM.abort();
      await window.happyDOM.close();
    },
  };
}
