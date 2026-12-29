import { existsSync, readFileSync } from "node:fs";
import { dirname, resolve } from "node:path";

interface SourceMapV3 {
  readonly version: number;
  readonly sources: readonly string[];
  readonly sourcesContent?: readonly (string | null)[];
  readonly mappings: string;
}

interface Segment {
  readonly genCol: number;
  readonly srcIdx: number;
  readonly srcLine: number;
  readonly srcCol: number;
}

const VLQ_CHARS = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
const VLQ_MAP = new Map<string, number>();
for (let i = 0; i < VLQ_CHARS.length; i++) {
  VLQ_MAP.set(VLQ_CHARS[i]!, i);
}

function decodeVlq(segment: string): number[] {
  const values: number[] = [];
  let i = 0;
  while (i < segment.length) {
    let result = 0;
    let shift = 0;
    let cont = true;
    while (cont) {
      const ch = segment[i++];
      if (ch === undefined) break;
      const digit = VLQ_MAP.get(ch);
      if (digit === undefined) break;
      cont = (digit & 32) !== 0;
      result += (digit & 31) << shift;
      shift += 5;
    }
    const isNeg = (result & 1) === 1;
    const value = result >> 1;
    values.push(isNeg ? -value : value);
  }
  return values;
}

function parseMappings(mappings: string): Segment[][] {
  const lines = mappings.split(";");
  const out: Segment[][] = [];
  let srcIdx = 0;
  let srcLine = 0;
  let srcCol = 0;

  for (const line of lines) {
    const segs: Segment[] = [];
    let genCol = 0;
    if (line.length > 0) {
      for (const raw of line.split(",")) {
        if (!raw) continue;
        const fields = decodeVlq(raw);
        if (fields.length < 4) continue;
        genCol += fields[0]!;
        srcIdx += fields[1]!;
        srcLine += fields[2]!;
        srcCol += fields[3]!;
        segs.push({ genCol, srcIdx, srcLine, srcCol });
      }
    }
    out.push(segs);
  }
  return out;
}

export interface MappedPosition {
  readonly file: string;
  readonly line: number;
  readonly column: number;
  readonly lineText: string | null;
}

export function mapGeneratedPosition(
  mapPath: string,
  genLine: number,
  genCol: number,
): MappedPosition | null {
  if (!existsSync(mapPath)) {
    return null;
  }
  const map = JSON.parse(readFileSync(mapPath, "utf8")) as SourceMapV3;
  const parsed = parseMappings(map.mappings);
  const segs = parsed[genLine - 1];
  if (!segs || segs.length === 0) {
    return null;
  }
  const targetCol = Math.max(0, genCol - 1);
  let best = segs[0]!;
  for (const seg of segs) {
    if (seg.genCol <= targetCol) {
      best = seg;
    } else {
      break;
    }
  }
  const rawSource = map.sources[best.srcIdx];
  if (!rawSource) {
    return null;
  }
  const file = resolve(dirname(mapPath), rawSource);
  let lineText: string | null = null;
  const content = map.sourcesContent?.[best.srcIdx];
  if (typeof content === "string") {
    lineText = content.split(/\r?\n/)[best.srcLine] ?? null;
  } else if (existsSync(file)) {
    lineText = readFileSync(file, "utf8").split(/\r?\n/)[best.srcLine] ?? null;
  }
  return {
    file,
    line: best.srcLine + 1,
    column: best.srcCol + 1,
    lineText,
  };
}

export function rewriteStackWithSourceMap(text: string, mapPath: string): string {
  const frameRe = /(eval_script|[^\s()]+index\.js):(\d+):(\d+)(\)?)/g;
  return text.replace(frameRe, (full, file: string, lineStr: string, colStr: string, closeParen: string) => {
    const rawLine = Number.parseInt(lineStr, 10);
    const line = file === "eval_script" ? Math.max(1, rawLine - 1) : rawLine;
    const col = Number.parseInt(colStr, 10);
    const mapped = mapGeneratedPosition(mapPath, line, col);
    if (!mapped) {
      return full;
    }
    const snippet = mapped.lineText !== null ? `\n      > ${mapped.lineText}` : "";
    return `${mapped.file}:${mapped.line}:${mapped.column}${closeParen}${snippet}`;
  });
}

export function formatCodeFrame(file: string, line: number, column: number, message: string): string {
  const header = `${file}:${line}:${column}: error: ${message}`;
  if (!existsSync(file)) {
    return header;
  }
  const lines = readFileSync(file, "utf8").split(/\r?\n/);
  const text = lines[line - 1];
  if (text === undefined) {
    return header;
  }
  const gutter = String(line);
  const caretPad = " ".repeat(Math.max(0, column - 1));
  return `${header}\n  ${gutter} | ${text}\n  ${" ".repeat(gutter.length)} | ${caretPad}^`;
}
