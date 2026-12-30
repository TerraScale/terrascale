export type BookmarkStatus = 'reached' | 'timeout' | 'throttled' | 'error';

export interface ParsedBookmark {
  readonly originNode: string;
  readonly seq: bigint;
  readonly hlc: bigint;
}

const TEN_POW_9 = 1_000_000_000n;
const TEN_POW_9_NUM = 1_000_000_000;

class Bookmark implements ParsedBookmark {
  readonly _r: string;
  readonly _e: number;
  readonly _s: number;
  readonly _hh: number;
  readonly _hl: number;

  constructor(raw: string, originEnd: number, seq: number, hlcHi: number, hlcLo: number) {
    this._r = raw;
    this._e = originEnd;
    this._s = seq;
    this._hh = hlcHi;
    this._hl = hlcLo;
  }

  get originNode(): string {
    return this._r.slice(0, this._e);
  }

  get seq(): bigint {
    return BigInt(this._s);
  }

  get hlc(): bigint {
    return this._hh === 0 ? BigInt(this._hl) : BigInt(this._hh) * TEN_POW_9 + BigInt(this._hl);
  }

  get [Symbol.toStringTag](): string {
    return 'ParsedBookmark';
  }

  toJSON(): { originNode: string; seq: string; hlc: string } {
    return { originNode: this.originNode, seq: String(this._s), hlc: this.hlc.toString() };
  }
}

class BigBookmark implements ParsedBookmark {
  readonly _r: string;
  readonly _e: number;
  readonly _sb: bigint;
  readonly _hb: bigint;

  constructor(raw: string, originEnd: number, seq: bigint, hlc: bigint) {
    this._r = raw;
    this._e = originEnd;
    this._sb = seq;
    this._hb = hlc;
  }

  get originNode(): string {
    return this._r.slice(0, this._e);
  }

  get seq(): bigint {
    return this._sb;
  }

  get hlc(): bigint {
    return this._hb;
  }

  get [Symbol.toStringTag](): string {
    return 'ParsedBookmark';
  }

  toJSON(): { originNode: string; seq: string; hlc: string } {
    return { originNode: this.originNode, seq: this._sb.toString(), hlc: this._hb.toString() };
  }
}

function parseBig(text: string, from: number, to: number): bigint | null {
  let nz = from;
  while (nz < to && text.charCodeAt(nz) === 48) {
    nz++;
  }
  for (let index = nz; index < to; index++) {
    const digit = (text.charCodeAt(index) - 48) | 0;
    if ((digit >>> 0) > 9) {
      return null;
    }
  }
  return nz === to ? 0n : BigInt(text.slice(nz, to));
}

function parseBookmarkSlow(text: string, seqColon: number, hlcColon: number): ParsedBookmark | null {
  const length = text.length;
  const hlcStart = hlcColon + 1;
  const hlcLen = length - hlcStart;
  let hlcHi = 0;
  let hlcLo = 0;
  let hlcBig: bigint | null = null;
  if (hlcLen <= 9) {
    for (let index = hlcStart; index < length; index++) {
      const digit = (text.charCodeAt(index) - 48) | 0;
      if ((digit >>> 0) > 9) {
        return null;
      }
      hlcLo = (Math.imul(hlcLo, 10) + digit) | 0;
    }
  } else if (hlcLen <= 24) {
    const split = length - 9;
    for (let index = hlcStart; index < split; index++) {
      const digit = (text.charCodeAt(index) - 48) | 0;
      if ((digit >>> 0) > 9) {
        return null;
      }
      hlcHi = hlcHi * 10 + digit;
    }
    for (let index = split; index < length; index++) {
      const digit = (text.charCodeAt(index) - 48) | 0;
      if ((digit >>> 0) > 9) {
        return null;
      }
      hlcLo = (Math.imul(hlcLo, 10) + digit) | 0;
    }
  } else {
    hlcBig = parseBig(text, hlcStart, length);
    if (hlcBig === null) {
      return null;
    }
  }
  const seqStart = seqColon + 1;
  const seqLen = hlcColon - seqStart;
  if (seqLen <= 9 && hlcBig === null) {
    let seq = 0;
    for (let index = seqStart; index < hlcColon; index++) {
      const digit = (text.charCodeAt(index) - 48) | 0;
      if ((digit >>> 0) > 9) {
        return null;
      }
      seq = (Math.imul(seq, 10) + digit) | 0;
    }
    return new Bookmark(text, seqColon, seq, hlcHi, hlcLo);
  }
  if (seqLen <= 15 && hlcBig === null) {
    let seq = 0;
    for (let index = seqStart; index < hlcColon; index++) {
      const digit = (text.charCodeAt(index) - 48) | 0;
      if ((digit >>> 0) > 9) {
        return null;
      }
      seq = seq * 10 + digit;
    }
    return new Bookmark(text, seqColon, seq, hlcHi, hlcLo);
  }
  const seqBig = parseBig(text, seqStart, hlcColon);
  if (seqBig === null) {
    return null;
  }
  const finalHlc = hlcBig !== null ? hlcBig : hlcHi === 0 ? BigInt(hlcLo) : BigInt(hlcHi) * TEN_POW_9 + BigInt(hlcLo);
  if (seqBig <= Number.MAX_SAFE_INTEGER && finalHlc <= BigInt(Number.MAX_SAFE_INTEGER) * TEN_POW_9) {
    const hi = Number(finalHlc / TEN_POW_9);
    const lo = Number(finalHlc % TEN_POW_9);
    if (hi * TEN_POW_9_NUM + lo === Number(finalHlc) || hi > 0) {
      return new Bookmark(text, seqColon, Number(seqBig), hi, lo);
    }
  }
  return new BigBookmark(text, seqColon, seqBig, finalHlc);
}

function parseBookmarkText(text: string): ParsedBookmark | null {
  const length = text.length;
  if (length < 5) {
    return null;
  }
  const hint = length - 20;
  if (hint > 0 && text.charCodeAt(hint) === 58) {
    let seqColon = hint - 1;
    while (seqColon > 0 && text.charCodeAt(seqColon) !== 58) {
      seqColon--;
    }
    if (seqColon > 0 && seqColon < hint - 1) {
      const p = hint + 1;
      const c0 = text.charCodeAt(p) - 48;
      const c1 = text.charCodeAt(p + 1) - 48;
      const c2 = text.charCodeAt(p + 2) - 48;
      const c3 = text.charCodeAt(p + 3) - 48;
      const c4 = text.charCodeAt(p + 4) - 48;
      const c5 = text.charCodeAt(p + 5) - 48;
      const c6 = text.charCodeAt(p + 6) - 48;
      const c7 = text.charCodeAt(p + 7) - 48;
      const c8 = text.charCodeAt(p + 8) - 48;
      const c9 = text.charCodeAt(p + 9) - 48;
      const c10 = text.charCodeAt(p + 10) - 48;
      const c11 = text.charCodeAt(p + 11) - 48;
      const c12 = text.charCodeAt(p + 12) - 48;
      const c13 = text.charCodeAt(p + 13) - 48;
      const c14 = text.charCodeAt(p + 14) - 48;
      const c15 = text.charCodeAt(p + 15) - 48;
      const c16 = text.charCodeAt(p + 16) - 48;
      const c17 = text.charCodeAt(p + 17) - 48;
      const c18 = text.charCodeAt(p + 18) - 48;
      if (
        (c0 | (9 - c0) | c1 | (9 - c1) | c2 | (9 - c2) | c3 | (9 - c3) | c4 | (9 - c4) |
          c5 | (9 - c5) | c6 | (9 - c6) | c7 | (9 - c7) | c8 | (9 - c8) | c9 | (9 - c9) |
          c10 | (9 - c10) | c11 | (9 - c11) | c12 | (9 - c12) | c13 | (9 - c13) | c14 | (9 - c14) |
          c15 | (9 - c15) | c16 | (9 - c16) | c17 | (9 - c17) | c18 | (9 - c18)) < 0
      ) {
        return null;
      }
      if (hint - seqColon <= 10) {
        let seq = 0;
        for (let i = seqColon + 1; i < hint; i++) {
          const d = (text.charCodeAt(i) - 48) | 0;
          if ((d >>> 0) > 9) {
            return null;
          }
          seq = (Math.imul(seq, 10) + d) | 0;
        }
        const hh =
          c0 * 1_000_000_000 + c1 * 100_000_000 + c2 * 10_000_000 + c3 * 1_000_000 + c4 * 100_000 +
          c5 * 10_000 + c6 * 1_000 + c7 * 100 + c8 * 10 + c9;
        const hl =
          c10 * 100_000_000 + c11 * 10_000_000 + c12 * 1_000_000 + c13 * 100_000 + c14 * 10_000 +
          c15 * 1_000 + c16 * 100 + c17 * 10 + c18;
        return new Bookmark(text, seqColon, seq, hh, hl);
      }
    }
  }
  let hlcColon = length - 1;
  while (hlcColon > 0 && text.charCodeAt(hlcColon) !== 58) {
    hlcColon--;
  }
  if (hlcColon <= 0 || hlcColon === length - 1) {
    return null;
  }
  let seqColon = hlcColon - 1;
  while (seqColon > 0 && text.charCodeAt(seqColon) !== 58) {
    seqColon--;
  }
  if (seqColon <= 0 || seqColon === hlcColon - 1) {
    return null;
  }
  return parseBookmarkSlow(text, seqColon, hlcColon);
}

export function parseBookmark(raw: string | null | undefined): ParsedBookmark | null {
  if (raw === null || raw === undefined) {
    return null;
  }
  const length = raw.length;
  if (length < 5) {
    return null;
  }
  const first = raw.charCodeAt(0);
  const last = raw.charCodeAt(length - 1);
  if (first <= 32 || last <= 32 || first >= 160 || last >= 160) {
    return parseBookmarkText(raw.trim());
  }
  return parseBookmarkText(raw);
}

export function isNewerBookmark(candidate: ParsedBookmark, current: ParsedBookmark | null): boolean {
  if (current === null) {
    return true;
  }
  if (candidate.constructor === Bookmark && current.constructor === Bookmark) {
    const left = candidate as Bookmark;
    const right = current as Bookmark;
    if (left._hh !== right._hh) {
      return left._hh > right._hh;
    }
    if (left._hl !== right._hl) {
      return left._hl > right._hl;
    }
    return left._s > right._s;
  }
  return candidate.hlc > current.hlc || (candidate.hlc === current.hlc && candidate.seq > current.seq);
}

export const DEFAULT_BOOKMARK_TTL_MS = 10_000;

export interface BookmarkMark {
  readonly raw: string;
  readonly parsed: ParsedBookmark;
  readonly expiresAt?: number;
}

export function activeMark(mark: BookmarkMark | null | undefined, now: number): BookmarkMark | null {
  if (mark === null || mark === undefined) {
    return null;
  }
  return mark.expiresAt !== undefined && now >= mark.expiresAt ? null : mark;
}

export function resolveBookmarkTtlMs(ttlMs: number | undefined): number {
  if (ttlMs === undefined) {
    return DEFAULT_BOOKMARK_TTL_MS;
  }
  return Number.isFinite(ttlMs) && ttlMs >= 0 ? ttlMs : DEFAULT_BOOKMARK_TTL_MS;
}

export function toMark(raw: string | null | undefined, expiresAt?: number): BookmarkMark | null {
  if (raw === null || raw === undefined) {
    return null;
  }
  const length = raw.length;
  if (length < 5) {
    return null;
  }
  const first = raw.charCodeAt(0);
  const last = raw.charCodeAt(length - 1);
  const text = first <= 32 || last <= 32 || first >= 160 || last >= 160 ? raw.trim() : raw;
  const parsed = parseBookmarkText(text);
  if (parsed === null) {
    return null;
  }
  return expiresAt === undefined ? { raw: text, parsed } : { raw: text, parsed, expiresAt };
}

export function newerMark(left: BookmarkMark | null | undefined, right: BookmarkMark | null | undefined): BookmarkMark | null {
  if (left === null || left === undefined) {
    return right ?? null;
  }
  return right === null || right === undefined || !isNewerBookmark(right.parsed, left.parsed) ? left : right;
}

function segmentEnd(path: string, start: number): number {
  const length = path.length;
  for (let index = start; index < length; index++) {
    const code = path.charCodeAt(index);
    if (code === 47 || code === 63) {
      return index;
    }
  }
  return length;
}

export function bookmarkScope(path: string): string {
  if (path.startsWith('/databases/')) {
    const dbEnd = segmentEnd(path, 11);
    return dbEnd > 11 ? `/${path.slice(11, dbEnd)}` : '';
  }
  if (path.startsWith('/projects/')) {
    const projectEnd = segmentEnd(path, 10);
    if (projectEnd <= 10 || path.charCodeAt(projectEnd) !== 47 || !path.startsWith('/databases/', projectEnd)) {
      return '';
    }
    const dbStart = projectEnd + 11;
    const dbEnd = segmentEnd(path, dbStart);
    return dbEnd > dbStart ? `${path.slice(10, projectEnd)}/${path.slice(dbStart, dbEnd)}` : '';
  }
  return '';
}
