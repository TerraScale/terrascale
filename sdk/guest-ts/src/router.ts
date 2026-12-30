export interface RoutePattern {
  readonly raw: string;
  readonly segments: readonly Segment[];
}

type Segment =
  | { readonly kind: "static"; readonly value: string }
  | { readonly kind: "param"; readonly name: string }
  | { readonly kind: "wildcard" };

function splitPath(path: string): string[] {
  const normalized = path.startsWith("/") ? path : `/${path}`;
  if (normalized === "/") {
    return [];
  }
  const trimmed = normalized.length > 1 && normalized.endsWith("/")
    ? normalized.slice(0, -1)
    : normalized;
  return trimmed.slice(1).split("/");
}

export function compileRoute(pattern: string): RoutePattern {
  const parts = splitPath(pattern);
  const segments: Segment[] = [];
  for (const part of parts) {
    if (part === "*") {
      segments.push({ kind: "wildcard" });
      break;
    }
    if (part.startsWith(":") && part.length > 1) {
      segments.push({ kind: "param", name: part.slice(1) });
    } else {
      segments.push({ kind: "static", value: part });
    }
  }
  return { raw: pattern, segments };
}

export function matchRoute(pattern: RoutePattern, path: string): Record<string, string> | null {
  const parts = splitPath(path);
  const params: Record<string, string> = {};
  const segs = pattern.segments;

  for (let i = 0; i < segs.length; i++) {
    const seg = segs[i]!;
    if (seg.kind === "wildcard") {
      params["*"] = parts.slice(i).join("/");
      return params;
    }
    const part = parts[i];
    if (part === undefined) {
      return null;
    }
    if (seg.kind === "static") {
      if (part !== seg.value) {
        return null;
      }
    } else {
      try {
        params[seg.name] = decodeURIComponent(part);
      } catch {
        params[seg.name] = part;
      }
    }
  }

  return parts.length === segs.length ? params : null;
}

export function matchMiddlewarePrefix(pattern: RoutePattern, path: string): boolean {
  const parts = splitPath(path);
  const segs = pattern.segments;
  for (let i = 0; i < segs.length; i++) {
    const seg = segs[i]!;
    if (seg.kind === "wildcard") {
      return true;
    }
    const part = parts[i];
    if (part === undefined) {
      return false;
    }
    if (seg.kind === "static" && part !== seg.value) {
      return false;
    }
  }
  return true;
}

export function joinPaths(prefix: string, path: string): string {
  const a = prefix === "/" ? "" : prefix.endsWith("/") ? prefix.slice(0, -1) : prefix;
  const b = path.startsWith("/") ? path : `/${path}`;
  if (a === "") {
    return b;
  }
  if (b === "/") {
    return a.startsWith("/") ? a : `/${a}`;
  }
  return `${a.startsWith("/") ? a : `/${a}`}${b}`;
}
