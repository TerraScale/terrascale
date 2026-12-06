export interface ParsedBookmark {
  readonly originNode: string;
  readonly seq: bigint;
  readonly hlc: bigint;
}

function isTrimSpace(code: number): boolean {
  if (code <= 32) {
    return code === 32 || (code >= 9 && code <= 13);
  }
  if (code < 0xa0) {
    return false;
  }
  return (
    code === 0xa0 ||
    code === 0x1680 ||
    (code >= 0x2000 && code <= 0x200a) ||
    code === 0x2028 ||
    code === 0x2029 ||
    code === 0x202f ||
    code === 0x205f ||
    code === 0x3000 ||
    code === 0xfeff
  );
}

const POWERS = [1, 1e1, 1e2, 1e3, 1e4, 1e5, 1e6, 1e7, 1e8, 1e9, 1e10, 1e11, 1e12, 1e13, 1e14];

const WIDE = -1;

let scanHigh = 0;
let scanLow = 0;

function scanDigits(text: string, end: number): number {
  let high = 0;
  let low = 0;
  let count = 0;
  let index = end - 1;
  for (; index >= 0; index--) {
    const digit = text.charCodeAt(index) - 48;
    if (digit < 0 || digit > 9) {
      break;
    }
    if (count < 15) {
      low += digit * (POWERS[count] as number);
    } else if (count < 30) {
      high += digit * (POWERS[count - 15] as number);
    }
    count++;
  }
  scanHigh = count > 30 ? WIDE : high;
  scanLow = low;
  return count === 0 ? -1 : index;
}

function compareWide(left: string, leftStart: number, leftEnd: number, right: string, rightStart: number, rightEnd: number): number {
  while (leftStart < leftEnd && left.charCodeAt(leftStart) === 48) {
    leftStart++;
  }
  while (rightStart < rightEnd && right.charCodeAt(rightStart) === 48) {
    rightStart++;
  }
  const length = leftEnd - leftStart;
  if (length !== rightEnd - rightStart) {
    return length - (rightEnd - rightStart);
  }
  for (let offset = 0; offset < length; offset++) {
    const delta = left.charCodeAt(leftStart + offset) - right.charCodeAt(rightStart + offset);
    if (delta !== 0) {
      return delta;
    }
  }
  return 0;
}

class Bookmark implements ParsedBookmark {
  readonly #text: string;
  readonly #nodeEnd: number;
  readonly #seqEnd: number;
  readonly #seqHigh: number;
  readonly #seqLow: number;
  readonly #hlcHigh: number;
  readonly #hlcLow: number;

  constructor(text: string, nodeEnd: number, seqEnd: number, seqHigh: number, seqLow: number, hlcHigh: number, hlcLow: number) {
    this.#text = text;
    this.#nodeEnd = nodeEnd;
    this.#seqEnd = seqEnd;
    this.#seqHigh = seqHigh;
    this.#seqLow = seqLow;
    this.#hlcHigh = hlcHigh;
    this.#hlcLow = hlcLow;
  }

  get originNode(): string {
    return this.#text.slice(0, this.#nodeEnd);
  }

  get seq(): bigint {
    return BigInt(this.#text.slice(this.#nodeEnd + 1, this.#seqEnd));
  }

  get hlc(): bigint {
    return BigInt(this.#text.slice(this.#seqEnd + 1));
  }

  get [Symbol.toStringTag](): string {
    return 'ParsedBookmark';
  }

  toJSON(): { originNode: string; seq: string; hlc: string } {
    return { originNode: this.originNode, seq: this.seq.toString(), hlc: this.hlc.toString() };
  }

  static newer(candidate: Bookmark, current: Bookmark): boolean {
    const hlc =
      candidate.#hlcHigh === WIDE || current.#hlcHigh === WIDE
        ? compareWide(candidate.#text, candidate.#seqEnd + 1, candidate.#text.length, current.#text, current.#seqEnd + 1, current.#text.length)
        : candidate.#hlcHigh !== current.#hlcHigh
          ? candidate.#hlcHigh - current.#hlcHigh
          : candidate.#hlcLow - current.#hlcLow;
    if (hlc !== 0) {
      return hlc > 0;
    }
    if (candidate.#seqHigh === WIDE || current.#seqHigh === WIDE) {
      return compareWide(candidate.#text, candidate.#nodeEnd + 1, candidate.#seqEnd, current.#text, current.#nodeEnd + 1, current.#seqEnd) > 0;
    }
    return candidate.#seqHigh !== current.#seqHigh ? candidate.#seqHigh > current.#seqHigh : candidate.#seqLow > current.#seqLow;
  }
}

export function parseBookmark(raw: string | null | undefined): ParsedBookmark | null {
  if (raw === null || raw === undefined || raw === '') {
    return null;
  }
  const text = isTrimSpace(raw.charCodeAt(0)) || isTrimSpace(raw.charCodeAt(raw.length - 1)) ? raw.trim() : raw;
  const seqEnd = scanDigits(text, text.length);
  if (seqEnd <= 0 || text.charCodeAt(seqEnd) !== 58) {
    return null;
  }
  const hlcHigh = scanHigh;
  const hlcLow = scanLow;
  const nodeEnd = scanDigits(text, seqEnd);
  if (nodeEnd <= 0 || text.charCodeAt(nodeEnd) !== 58) {
    return null;
  }
  return new Bookmark(text, nodeEnd, seqEnd, scanHigh, scanLow, hlcHigh, hlcLow);
}

export function isNewerBookmark(candidate: ParsedBookmark, current: ParsedBookmark | null): boolean {
  if (current === null) {
    return true;
  }
  if (candidate instanceof Bookmark && current instanceof Bookmark) {
    return Bookmark.newer(candidate, current);
  }
  return candidate.hlc > current.hlc || (candidate.hlc === current.hlc && candidate.seq > current.seq);
}
