const SAFE_HTML_BRAND = Symbol("SafeHtml");

export interface SafeHtml {
  readonly [SAFE_HTML_BRAND]: true;
  readonly value: string;
  toString(): string;
}

export type HtmlValue =
  | SafeHtml
  | string
  | number
  | boolean
  | null
  | undefined
  | readonly HtmlValue[];

export function escapeHtml(value: string): string {
  let out = "";
  let last = 0;
  for (let i = 0; i < value.length; i++) {
    let replacement: string;
    switch (value.charCodeAt(i)) {
      case 38:
        replacement = "&amp;";
        break;
      case 60:
        replacement = "&lt;";
        break;
      case 62:
        replacement = "&gt;";
        break;
      case 34:
        replacement = "&quot;";
        break;
      case 39:
        replacement = "&#39;";
        break;
      default:
        continue;
    }
    if (i > last) {
      out += value.slice(last, i);
    }
    out += replacement;
    last = i + 1;
  }
  if (last === 0) {
    return value;
  }
  if (last < value.length) {
    out += value.slice(last);
  }
  return out;
}

export function isSafeHtml(value: unknown): value is SafeHtml {
  return typeof value === "object" && value !== null && SAFE_HTML_BRAND in value;
}

export function raw(value: string): SafeHtml {
  return {
    [SAFE_HTML_BRAND]: true,
    value,
    toString(): string {
      return value;
    },
  };
}

function renderHtmlValue(value: HtmlValue): string {
  if (value === null || value === undefined || value === false) {
    return "";
  }
  if (value === true) {
    return "true";
  }
  if (typeof value === "string") {
    return escapeHtml(value);
  }
  if (typeof value === "number") {
    return String(value);
  }
  if (Array.isArray(value)) {
    let acc = "";
    for (let i = 0; i < value.length; i++) {
      acc += renderHtmlValue(value[i]);
    }
    return acc;
  }
  if (isSafeHtml(value)) {
    return value.value;
  }
  return escapeHtml(String(value));
}

export function html(strings: TemplateStringsArray, ...values: readonly HtmlValue[]): SafeHtml {
  let out = strings[0] ?? "";
  for (let i = 0; i < values.length; i++) {
    out += renderHtmlValue(values[i]);
    out += strings[i + 1] ?? "";
  }
  return raw(out);
}

export function joinHtml(items: readonly HtmlValue[], separator = ""): SafeHtml {
  if (items.length === 0) {
    return raw("");
  }
  let out = renderHtmlValue(items[0]);
  for (let i = 1; i < items.length; i++) {
    out += separator;
    out += renderHtmlValue(items[i]);
  }
  return raw(out);
}
