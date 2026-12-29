export interface ServerSentEvent {
  readonly id: string | undefined;
  readonly event: string;
  readonly data: string;
  readonly retry: number | undefined;
}

export const MAX_SSE_LINE_LENGTH = 8 * 1024 * 1024;

export const DEFAULT_MAX_EVENT_BYTES = MAX_SSE_LINE_LENGTH;

export const MIN_EVENT_BYTES = 65_536;

const LF = 10;
const CR = 13;
const COLON = 58;
const SPACE = 32;
const MAX_EVENT_NAMES = 8;
const STREAM: TextDecodeOptions = { stream: true };

function digitsOnly(text: string, start: number, end: number): boolean {
  if (start >= end) {
    return false;
  }
  for (let index = start; index < end; index++) {
    const code = text.charCodeAt(index);
    if (code < 48 || code > 57) {
      return false;
    }
  }
  return true;
}

export class SseParser {
  readonly #decoder = new TextDecoder('utf-8', { ignoreBOM: true });
  readonly #maxLength: number;
  #pendingStr = '';
  #pendingParts: string[] | null = null;
  #pendingLength = 0;
  #started = false;
  #pendingCr = false;
  #overflowed = false;
  #id: string | undefined;
  #event: string | undefined;
  readonly #names: string[] = [];
  #hasData = false;
  #dataFirst = '';
  #dataLength = 0;
  #retry: number | undefined;

  constructor(maxLength: number = MAX_SSE_LINE_LENGTH) {
    this.#maxLength = Number.isFinite(maxLength) && maxLength > 0 ? maxLength : MAX_SSE_LINE_LENGTH;
  }

  get maxLength(): number {
    return this.#maxLength;
  }

  get overflowed(): boolean {
    return this.#overflowed;
  }

  push(chunk: Uint8Array | string): ServerSentEvent[] {
    const events: ServerSentEvent[] = [];
    if (!this.#overflowed) {
      this.#feed(typeof chunk === 'string' ? chunk : this.#decoder.decode(chunk, STREAM), events);
    }
    return events;
  }

  pushInto(chunk: Uint8Array | string, events: ServerSentEvent[]): void {
    if (!this.#overflowed) {
      this.#feed(typeof chunk === 'string' ? chunk : this.#decoder.decode(chunk, STREAM), events);
    }
  }

  flush(): ServerSentEvent[] {
    const events: ServerSentEvent[] = [];
    this.flushInto(events);
    return events;
  }

  flushInto(events: ServerSentEvent[]): void {
    if (this.#overflowed) {
      return;
    }
    this.#feed(this.#decoder.decode(), events);
    if (this.#pendingLength > 0) {
      const rest = this.#takePending('');
      this.#line(rest, 0, rest.length, events);
    }
    this.#pendingCr = false;
  }

  #takePending(tail: string): string {
    const parts = this.#pendingParts;
    let line: string;
    if (parts === null) {
      line = tail.length === 0 ? this.#pendingStr : this.#pendingStr + tail;
    } else {
      if (tail.length > 0) {
        parts.push(tail);
      }
      line = parts.join('');
      this.#pendingParts = null;
    }
    this.#pendingStr = '';
    this.#pendingLength = 0;
    return line;
  }

  #overflow(): void {
    this.#overflowed = true;
    this.#pendingStr = '';
    this.#pendingParts = null;
    this.#pendingLength = 0;
    this.#hasData = false;
    this.#dataFirst = '';
    this.#dataLength = 0;
  }

  #feed(input: string, events: ServerSentEvent[]): void {
    const length = input.length;
    if (length === 0) {
      return;
    }
    let lineStart = 0;
    if (!this.#started) {
      this.#started = true;
      if (input.charCodeAt(0) === 0xfeff) {
        lineStart = 1;
        if (lineStart === length) {
          return;
        }
      }
    }
    if (this.#pendingCr) {
      this.#pendingCr = false;
      if (input.charCodeAt(lineStart) === LF) {
        lineStart++;
        if (lineStart === length) {
          return;
        }
      }
    }
    const maxLength = this.#maxLength;
    let cr = input.indexOf('\r', lineStart);
    if (cr === -1) {
      let lf = input.indexOf('\n', lineStart);
      while (lf !== -1) {
        if (this.#pendingLength > 0) {
          if (this.#pendingLength + (lf - lineStart) > maxLength) {
            this.#overflow();
            return;
          }
          const line = this.#takePending(input.slice(lineStart, lf));
          this.#line(line, 0, line.length, events);
        } else if (lf === lineStart) {
          if (this.#hasData) {
            this.#dispatch(events);
          } else {
            this.#dataLength = 0;
            this.#event = undefined;
          }
        } else if (lf - lineStart > maxLength) {
          this.#overflow();
          return;
        } else {
          this.#line(input, lineStart, lf, events);
        }
        if (this.#overflowed) {
          return;
        }
        lineStart = lf + 1;
        lf = input.indexOf('\n', lineStart);
      }
    } else {
      let lf = input.indexOf('\n', lineStart);
      while (lf !== -1 || cr !== -1) {
        let end: number;
        let next: number;
        if (cr === -1 || (lf !== -1 && lf < cr)) {
          end = lf;
          next = lf + 1;
        } else {
          end = cr;
          next = cr + 1;
          if (next === length) {
            this.#pendingCr = true;
          } else if (input.charCodeAt(next) === LF) {
            next++;
          }
        }
        if (this.#pendingLength > 0) {
          if (this.#pendingLength + (end - lineStart) > maxLength) {
            this.#overflow();
            return;
          }
          const line = this.#takePending(input.slice(lineStart, end));
          this.#line(line, 0, line.length, events);
        } else if (end === lineStart) {
          if (this.#hasData) {
            this.#dispatch(events);
          } else {
            this.#dataLength = 0;
            this.#event = undefined;
          }
        } else if (end - lineStart > maxLength) {
          this.#overflow();
          return;
        } else {
          this.#line(input, lineStart, end, events);
        }
        if (this.#overflowed) {
          return;
        }
        lineStart = next;
        if (lf !== -1 && lf < next) {
          lf = input.indexOf('\n', next);
        }
        if (cr !== -1 && cr < next) {
          cr = input.indexOf('\r', next);
        }
      }
    }
    if (lineStart < length) {
      const piece = lineStart === 0 ? input : input.slice(lineStart);
      const nextLength = this.#pendingLength + piece.length;
      if (nextLength > maxLength) {
        this.#overflow();
        return;
      }
      if (this.#pendingLength === 0) {
        this.#pendingStr = piece;
      } else if (this.#pendingParts === null) {
        this.#pendingParts = [this.#pendingStr, piece];
        this.#pendingStr = '';
      } else {
        this.#pendingParts.push(piece);
      }
      this.#pendingLength = nextLength;
    }
  }

  #line(buffer: string, start: number, end: number, events: ServerSentEvent[]): void {
    const len = end - start;
    if (len === 0) {
      if (this.#hasData) {
        this.#dispatch(events);
      } else {
        this.#dataLength = 0;
        this.#event = undefined;
      }
      return;
    }
    const first = buffer.charCodeAt(start);
    if (first === 100) {
      if (
        len >= 4 &&
        buffer.charCodeAt(start + 1) === 97 &&
        buffer.charCodeAt(start + 2) === 116 &&
        buffer.charCodeAt(start + 3) === 97
      ) {
        if (len === 4) {
          this.#appendData('');
        } else if (buffer.charCodeAt(start + 4) === COLON) {
          const after = start + 5;
          const from = after < end && buffer.charCodeAt(after) === SPACE ? after + 1 : after;
          this.#appendData(buffer.slice(from, end));
        }
      }
      return;
    }
    if (first === 105) {
      if (len >= 2 && buffer.charCodeAt(start + 1) === 100) {
        if (len === 2) {
          this.#id = '';
        } else if (buffer.charCodeAt(start + 2) === COLON) {
          const after = start + 3;
          const from = after < end && buffer.charCodeAt(after) === SPACE ? after + 1 : after;
          const value = buffer.slice(from, end);
          if (value.indexOf('\0') === -1) {
            this.#id = value;
          }
        }
      }
      return;
    }
    if (first === COLON) {
      return;
    }
    if (len < 5 || (len !== 5 && buffer.charCodeAt(start + 5) !== COLON)) {
      return;
    }
    if (first === 101) {
      if (
        buffer.charCodeAt(start + 1) === 118 &&
        buffer.charCodeAt(start + 2) === 101 &&
        buffer.charCodeAt(start + 3) === 110 &&
        buffer.charCodeAt(start + 4) === 116
      ) {
        const after = start + 6;
        const from = len === 5 ? end : after < end && buffer.charCodeAt(after) === SPACE ? after + 1 : after;
        this.#event = this.#eventName(buffer, from, end);
      }
      return;
    }
    if (
      first === 114 &&
      buffer.charCodeAt(start + 1) === 101 &&
      buffer.charCodeAt(start + 2) === 116 &&
      buffer.charCodeAt(start + 3) === 114 &&
      buffer.charCodeAt(start + 4) === 121
    ) {
      const after = start + 6;
      const from = len === 5 ? end : after < end && buffer.charCodeAt(after) === SPACE ? after + 1 : after;
      if (digitsOnly(buffer, from, end)) {
        this.#retry = Number(buffer.slice(from, end));
      }
    }
  }

  #eventName(buffer: string, from: number, end: number): string {
    const names = this.#names;
    const length = end - from;
    for (let index = 0; index < names.length; index++) {
      const name = names[index] as string;
      if (name.length === length && buffer.startsWith(name, from)) {
        return name;
      }
    }
    const name = buffer.slice(from, end);
    if (names.length < MAX_EVENT_NAMES) {
      names.push(name);
    }
    return name;
  }

  #appendData(value: string): void {
    const nextLength = this.#dataLength + value.length + 1;
    if (nextLength > this.#maxLength) {
      this.#overflow();
      return;
    }
    this.#dataLength = nextLength;
    if (!this.#hasData) {
      this.#hasData = true;
      this.#dataFirst = value;
    } else {
      this.#dataFirst += '\n' + value;
    }
  }

  #dispatch(events: ServerSentEvent[]): void {
    const event = this.#event;
    events.push({
      id: this.#id,
      event: event === undefined || event === '' ? 'message' : event,
      data: this.#dataFirst,
      retry: this.#retry,
    });
    this.#hasData = false;
    this.#dataFirst = '';
    this.#dataLength = 0;
    this.#event = undefined;
  }
}

export interface ParsedEventId {
  readonly nodeId: string | undefined;
  readonly restoreEpoch: number | undefined;
  readonly seq: string;
  readonly hlc: string | undefined;
}

function trimmed(text: string): string {
  const length = text.length;
  if (length === 0) {
    return text;
  }
  const first = text.charCodeAt(0);
  const last = text.charCodeAt(length - 1);
  return first <= SPACE || last <= SPACE || first >= 0xa0 || last >= 0xa0 ? text.trim() : text;
}

export function parseEventId(eventId: string): ParsedEventId | null {
  const text = trimmed(eventId);
  const last = text.lastIndexOf(':');
  if (last === -1) {
    return digitsOnly(text, 0, text.length) ? { nodeId: undefined, restoreEpoch: undefined, seq: text, hlc: undefined } : null;
  }
  const middle = last > 0 ? text.lastIndexOf(':', last - 1) : -1;
  if (middle === -1) {
    if (!digitsOnly(text, 0, last) || !digitsOnly(text, last + 1, text.length)) {
      return null;
    }
    return { nodeId: undefined, restoreEpoch: undefined, seq: text.slice(0, last), hlc: text.slice(last + 1) };
  }
  const first = middle > 0 ? text.lastIndexOf(':', middle - 1) : -1;
  if (first <= 0) {
    return null;
  }
  if (!digitsOnly(text, first + 1, middle) || !digitsOnly(text, middle + 1, last) || !digitsOnly(text, last + 1, text.length)) {
    return null;
  }
  return {
    nodeId: text.slice(0, first),
    restoreEpoch: Number(text.slice(first + 1, middle)),
    seq: text.slice(middle + 1, last),
    hlc: text.slice(last + 1),
  };
}

export function eventIdHlc(eventId: string): string | undefined {
  const length = eventId.length;
  if (length === 0) {
    return undefined;
  }
  const firstCode = eventId.charCodeAt(0);
  const lastCode = eventId.charCodeAt(length - 1);
  const text = firstCode <= SPACE || lastCode <= SPACE || firstCode >= 0xa0 || lastCode >= 0xa0 ? eventId.trim() : eventId;
  const end = text.length;
  let index = end - 1;
  while (index >= 0) {
    const code = text.charCodeAt(index);
    if (code < 48 || code > 57) {
      break;
    }
    index--;
  }
  const last = index;
  if (last <= 0 || last === end - 1 || text.charCodeAt(last) !== COLON) {
    return undefined;
  }
  index = last - 1;
  while (index >= 0) {
    const code = text.charCodeAt(index);
    if (code < 48 || code > 57) {
      break;
    }
    index--;
  }
  if (index === -1) {
    return text.slice(last + 1, end);
  }
  const middle = index;
  if (middle <= 0 || middle === last - 1 || text.charCodeAt(middle) !== COLON) {
    return undefined;
  }
  index = middle - 1;
  while (index >= 0) {
    const code = text.charCodeAt(index);
    if (code < 48 || code > 57) {
      break;
    }
    index--;
  }
  if (index <= 0 || index === middle - 1 || text.charCodeAt(index) !== COLON) {
    return undefined;
  }
  return text.slice(last + 1, end);
}

function skipString(text: string, from: number): number {
  const length = text.length;
  for (let index = from + 1; index < length; index++) {
    const code = text.charCodeAt(index);
    if (code === 92) {
      index++;
    } else if (code === 34) {
      return index + 1;
    }
  }
  return -1;
}

function skipSpace(text: string, from: number): number {
  let index = from;
  for (;;) {
    const code = text.charCodeAt(index);
    if (code !== SPACE && code !== 9 && code !== LF && code !== CR) {
      return index;
    }
    index++;
  }
}

export function topLevelHlc(data: string): string | undefined {
  const length = data.length;
  let depth = 0;
  let index = 0;
  while (index < length) {
    const code = data.charCodeAt(index);
    if (code === 34) {
      const close = skipString(data, index);
      if (close === -1) {
        return undefined;
      }
      if (depth === 1 && close - index === 5 && data.startsWith('hlc', index + 1)) {
        const colon = skipSpace(data, close);
        if (data.charCodeAt(colon) === COLON) {
          return hlcValue(data, skipSpace(data, colon + 1));
        }
      }
      index = close;
      continue;
    }
    if (code === 123 || code === 91) {
      depth++;
    } else if (code === 125 || code === 93) {
      depth--;
    }
    index++;
  }
  return undefined;
}

function hlcValue(data: string, at: number): string | undefined {
  const quoted = data.charCodeAt(at) === 34;
  const start = quoted ? at + 1 : at;
  let end = start;
  while (end < data.length) {
    const code = data.charCodeAt(end);
    if (code < 48 || code > 57) {
      break;
    }
    end++;
  }
  if (end === start || (quoted && data.charCodeAt(end) !== 34)) {
    return undefined;
  }
  return data.slice(start, end);
}
