export interface ParsedBookmark {
  readonly originNode: string;
  readonly seq: bigint;
  readonly hlc: bigint;
}

const BOOKMARK_PATTERN = /^([\s\S]+):([0-9]+):([0-9]+)$/;

class Bookmark implements ParsedBookmark {
  readonly originNode: string;
  readonly seq: bigint;
  readonly hlc: bigint;

  constructor(originNode: string, seq: bigint, hlc: bigint) {
    this.originNode = originNode;
    this.seq = seq;
    this.hlc = hlc;
  }

  get [Symbol.toStringTag](): string {
    return 'ParsedBookmark';
  }

  toJSON(): { originNode: string; seq: string; hlc: string } {
    return { originNode: this.originNode, seq: this.seq.toString(), hlc: this.hlc.toString() };
  }
}

export function parseBookmark(raw: string | null | undefined): ParsedBookmark | null {
  if (raw === null || raw === undefined || raw === '') {
    return null;
  }
  const match = BOOKMARK_PATTERN.exec(raw.trim());
  if (match === null) {
    return null;
  }
  return new Bookmark(match[1] as string, BigInt(match[2] as string), BigInt(match[3] as string));
}

export function isNewerBookmark(candidate: ParsedBookmark, current: ParsedBookmark | null): boolean {
  if (current === null) {
    return true;
  }
  return candidate.hlc > current.hlc || (candidate.hlc === current.hlc && candidate.seq > current.seq);
}

export interface BookmarkMark {
  readonly raw: string;
  readonly parsed: ParsedBookmark;
}

export function toMark(raw: string | null | undefined): BookmarkMark | null {
  const parsed = parseBookmark(raw);
  return parsed === null || raw === null || raw === undefined ? null : { raw: raw.trim(), parsed };
}

export function newerMark(left: BookmarkMark | null | undefined, right: BookmarkMark | null | undefined): BookmarkMark | null {
  if (left === null || left === undefined) {
    return right ?? null;
  }
  return right === null || right === undefined || !isNewerBookmark(right.parsed, left.parsed) ? left : right;
}

const DATABASE_SCOPE = /^(?:\/projects\/([^/?]+))?\/databases\/([^/?]+)/;

export function bookmarkScope(path: string): string {
  const match = DATABASE_SCOPE.exec(path);
  return match === null ? '' : `${match[1] ?? ''}/${match[2] ?? ''}`;
}
