export interface ParsedBookmark {
  readonly originNode: string;
  readonly seq: bigint;
  readonly hlc: bigint;
}

const TEN_POW_15 = 1_000_000_000_000_000n;

function parsePart(text: string, from: number, to: number): { readonly hi: number; readonly lo: number; readonly big: bigint | undefined } | null {
  let nz = from;
  while (nz < to && text.charCodeAt(nz) === 48) {
    nz++;
  }
  const len = to - nz;
  if (len === 0) {
    return { hi: 0, lo: 0, big: undefined };
  }
  if (len <= 15) {
    let lo = 0;
    for (let index = nz; index < to; index++) {
      const digit = text.charCodeAt(index) - 48;
      if (digit < 0 || digit > 9) {
        return null;
      }
      lo = lo * 10 + digit;
    }
    return { hi: 0, lo, big: undefined };
  }
  if (len <= 30) {
    const split = to - 15;
    let hi = 0;
    for (let index = nz; index < split; index++) {
      const digit = text.charCodeAt(index) - 48;
      if (digit < 0 || digit > 9) {
        return null;
      }
      hi = hi * 10 + digit;
    }
    let lo = 0;
    for (let index = split; index < to; index++) {
      const digit = text.charCodeAt(index) - 48;
      if (digit < 0 || digit > 9) {
        return null;
      }
      lo = lo * 10 + digit;
    }
    return { hi, lo, big: undefined };
  }
  for (let index = nz; index < to; index++) {
    const digit = text.charCodeAt(index) - 48;
    if (digit < 0 || digit > 9) {
      return null;
    }
  }
  return { hi: -1, lo: 0, big: BigInt(text.slice(nz, to)) };
}

class Bookmark implements ParsedBookmark {
  readonly #raw: string;
  readonly #originEnd: number;
  readonly #seqHi: number;
  readonly #seqLo: number;
  readonly #hlcHi: number;
  readonly #hlcLo: number;
  #origin: string | undefined;
  #seqBig: bigint | undefined;
  #hlcBig: bigint | undefined;

  constructor(
    raw: string,
    originEnd: number,
    seqHi: number,
    seqLo: number,
    seqBig: bigint | undefined,
    hlcHi: number,
    hlcLo: number,
    hlcBig: bigint | undefined,
  ) {
    this.#raw = raw;
    this.#originEnd = originEnd;
    this.#seqHi = seqHi;
    this.#seqLo = seqLo;
    this.#seqBig = seqBig;
    this.#hlcHi = hlcHi;
    this.#hlcLo = hlcLo;
    this.#hlcBig = hlcBig;
  }

  get originNode(): string {
    return (this.#origin ??= this.#raw.slice(0, this.#originEnd));
  }

  get seq(): bigint {
    let value = this.#seqBig;
    if (value === undefined) {
      value = this.#seqHi === 0 ? BigInt(this.#seqLo) : BigInt(this.#seqHi) * TEN_POW_15 + BigInt(this.#seqLo);
      this.#seqBig = value;
    }
    return value;
  }

  get hlc(): bigint {
    let value = this.#hlcBig;
    if (value === undefined) {
      value = this.#hlcHi === 0 ? BigInt(this.#hlcLo) : BigInt(this.#hlcHi) * TEN_POW_15 + BigInt(this.#hlcLo);
      this.#hlcBig = value;
    }
    return value;
  }

  get [Symbol.toStringTag](): string {
    return 'ParsedBookmark';
  }

  toJSON(): { originNode: string; seq: string; hlc: string } {
    return { originNode: this.originNode, seq: this.seq.toString(), hlc: this.hlc.toString() };
  }

  isNewerThan(other: Bookmark): boolean {
    if (this.#hlcHi >= 0 && other.#hlcHi >= 0) {
      if (this.#hlcHi !== other.#hlcHi) {
        return this.#hlcHi > other.#hlcHi;
      }
      if (this.#hlcLo !== other.#hlcLo) {
        return this.#hlcLo > other.#hlcLo;
      }
      if (this.#seqHi >= 0 && other.#seqHi >= 0) {
        if (this.#seqHi !== other.#seqHi) {
          return this.#seqHi > other.#seqHi;
        }
        return this.#seqLo > other.#seqLo;
      }
      return this.seq > other.seq;
    }
    const leftHlc = this.hlc;
    const rightHlc = other.hlc;
    return leftHlc > rightHlc || (leftHlc === rightHlc && this.seq > other.seq);
  }
}

function trimFast(raw: string): string {
  const length = raw.length;
  const first = raw.charCodeAt(0);
  const last = raw.charCodeAt(length - 1);
  return first <= 32 || last <= 32 || first >= 0xa0 || last >= 0xa0 ? raw.trim() : raw;
}

function parseBookmarkText(text: string): Bookmark | null {
  const length = text.length;
  if (length < 5) {
    return null;
  }
  const hlcColon = text.lastIndexOf(':');
  if (hlcColon <= 0 || hlcColon === length - 1) {
    return null;
  }
  const seqColon = text.lastIndexOf(':', hlcColon - 1);
  if (seqColon <= 0 || seqColon === hlcColon - 1) {
    return null;
  }
  let hlcHi = 0;
  let hlcLo = 0;
  let hlcBig: bigint | undefined;
  const hlcStart = hlcColon + 1;
  const hlcLen = length - hlcStart;
  if (hlcLen <= 15) {
    for (let index = hlcStart; index < length; index++) {
      const digit = text.charCodeAt(index) - 48;
      if (digit < 0 || digit > 9) {
        return null;
      }
      hlcLo = hlcLo * 10 + digit;
    }
  } else {
    const parsedHlc = parsePart(text, hlcStart, length);
    if (parsedHlc === null) {
      return null;
    }
    hlcHi = parsedHlc.hi;
    hlcLo = parsedHlc.lo;
    hlcBig = parsedHlc.big;
  }
  let seqHi = 0;
  let seqLo = 0;
  let seqBig: bigint | undefined;
  const seqStart = seqColon + 1;
  const seqLen = hlcColon - seqStart;
  if (seqLen <= 15) {
    for (let index = seqStart; index < hlcColon; index++) {
      const digit = text.charCodeAt(index) - 48;
      if (digit < 0 || digit > 9) {
        return null;
      }
      seqLo = seqLo * 10 + digit;
    }
  } else {
    const parsedSeq = parsePart(text, seqStart, hlcColon);
    if (parsedSeq === null) {
      return null;
    }
    seqHi = parsedSeq.hi;
    seqLo = parsedSeq.lo;
    seqBig = parsedSeq.big;
  }
  return new Bookmark(text, seqColon, seqHi, seqLo, seqBig, hlcHi, hlcLo, hlcBig);
}

export function parseBookmark(raw: string | null | undefined): ParsedBookmark | null {
  if (raw === null || raw === undefined || raw === '') {
    return null;
  }
  return parseBookmarkText(trimFast(raw));
}

export function isNewerBookmark(candidate: ParsedBookmark, current: ParsedBookmark | null): boolean {
  if (current === null) {
    return true;
  }
  if (candidate instanceof Bookmark && current instanceof Bookmark) {
    return candidate.isNewerThan(current);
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
  if (raw === null || raw === undefined || raw === '') {
    return null;
  }
  const text = trimFast(raw);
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
