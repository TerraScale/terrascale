function needsPrecision(value: unknown, depth = 0): boolean {
  if (typeof value === "number") return Math.abs(value) > Number.MAX_SAFE_INTEGER;
  if (typeof value !== "object" || value === null) return false;
  if (depth > 128) return true;
  for (const key in value) {
    const item = (value as Record<string, unknown>)[key];
    if (typeof item === "number") {
      if (item > Number.MAX_SAFE_INTEGER || item < Number.MIN_SAFE_INTEGER) return true;
    } else if (item !== null && typeof item === "object" && needsPrecision(item, depth + 1)) {
      return true;
    }
  }
  return false;
}

const tokens = /"[^"\\]*(?:\\.[^"\\]*)*"|-?(?:0|[1-9]\d*)(?:\.\d+)?(?:[eE][+-]?\d+)?/g;
const integer = /^-?\d{16,}$/;
let sequence = 0;

function marker(): string {
  return "@ts-int:" + Math.random().toString(36).slice(2) + ":" + sequence++ + ":";
}

export function parseJson(text: string): unknown {
  const parsed: unknown = JSON.parse(text);
  if (!needsPrecision(parsed)) return parsed;
  for (;;) {
    const prefix = marker();
    if (text.includes(prefix)) continue;
    let inserted = false;
    let collision = false;
    const marked = text.replace(tokens, (token) => {
      if (token.startsWith('"') && token.includes("\\u") && JSON.parse(token).startsWith(prefix)) collision = true;
      if (!integer.test(token) || Number.isSafeInteger(Number(token))) return token;
      inserted = true;
      return '"' + prefix + token + '"';
    });
    if (collision) continue;
    if (!inserted) return parsed;
    return JSON.parse(marked, (_, item: unknown) => {
      if (typeof item !== "string" || !item.startsWith(prefix)) return item;
      const digits = item.slice(prefix.length);
      if (!integer.test(digits)) return item;
      return BigInt(digits);
    });
  }
}

export function stringifyJson(value: unknown): string {
  try {
    return JSON.stringify(value);
  } catch (error) {
    if (!(error instanceof TypeError)) throw error;
    for (;;) {
      const prefix = marker();
      let count = 0;
      const marked = JSON.stringify(value, (_, item: unknown) => {
        if (typeof item !== "bigint") return item;
        count++;
        return prefix + item.toString();
      });
      if (!count) throw error;
      const result = marked.replace(tokens, (token) => {
        if (!token.startsWith('"' + prefix)) return token;
        count--;
        return token.slice(prefix.length + 1, -1);
      });
      if (!count) return result;
    }
  }
}
