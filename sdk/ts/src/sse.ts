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
  #pending: string[] = [];
  #pendingLength = 0;
  #started = false;
  #pendingCr = false;
  #overflowed = false;
  #id: string | undefined;
  #event: string | undefined;
  readonly #names: string[] = [];
  #hasData = false;
  #dataFirst = '';
  #dataLines: string[] | null = null;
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

  flush(): ServerSentEvent[] {
    const events: ServerSentEvent[] = [];
    if (this.#overflowed) {
      return events;
    }
    this.#feed(this.#decoder.decode(), events);
    if (this.#pendingLength > 0) {
      const rest = this.#takePending('');
      this.#line(rest, 0, rest.length, events);
    }
    this.#pendingCr = false;
    return events;
  }

  #takePending(tail: string): string {
    const pending = this.#pending;
    const line = pending.length === 1 ? pending[0] + tail : pending.join('') + tail;
    this.#pending = [];
    this.#pendingLength = 0;
    return line;
  }

  #overflow(): void {
    this.#overflowed = true;
    this.#pending = [];
    this.#pendingLength = 0;
    this.#hasData = false;
    this.#dataFirst = '';
    this.#dataLines = null;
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
      }
    }
    if (this.#pendingCr) {
      this.#pendingCr = false;
      if (input.charCodeAt(lineStart) === LF) {
        lineStart++;
      }
    }
    let lf = input.indexOf('\n', lineStart);
    let cr = input.indexOf('\r', lineStart);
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
        if (this.#pendingLength + (end - lineStart) > this.#maxLength) {
          this.#overflow();
          return;
        }
        const line = this.#takePending(input.slice(lineStart, end));
        this.#line(line, 0, line.length, events);
      } else if (end - lineStart > this.#maxLength) {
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
    if (lineStart < length) {
      const piece = lineStart === 0 ? input : input.slice(lineStart);
      this.#pendingLength += piece.length;
      if (this.#pendingLength > this.#maxLength) {
        this.#overflow();
        return;
      }
      this.#pending.push(piece);
    }
  }

  #line(buffer: string, start: number, end: number, events: ServerSentEvent[]): void {
    if (start === end) {
      this.#dispatch(events);
      return;
    }
    const first = buffer.charCodeAt(start);
    if (first === COLON) {
      return;
    }
    if (first === 100) {
      if (
        end - start >= 4 &&
        buffer.charCodeAt(start + 1) === 97 &&
        buffer.charCodeAt(start + 2) === 116 &&
        buffer.charCodeAt(start + 3) === 97 &&
        (end === start + 4 || buffer.charCodeAt(start + 4) === COLON)
      ) {
        this.#appendData(buffer.slice(valueStart(buffer, start + 4, end), end));
      }
      return;
    }
    if (first === 105) {
      if (end - start >= 2 && buffer.charCodeAt(start + 1) === 100 && (end === start + 2 || buffer.charCodeAt(start + 2) === COLON)) {
        const value = buffer.slice(valueStart(buffer, start + 2, end), end);
        if (value.indexOf('\0') === -1) {
          this.#id = value;
        }
      }
      return;
    }
    if (end - start < 5 || (end !== start + 5 && buffer.charCodeAt(start + 5) !== COLON)) {
      return;
    }
    if (first === 101) {
      if (buffer.startsWith('event', start)) {
        this.#event = this.#eventName(buffer, valueStart(buffer, start + 5, end), end);
      }
      return;
    }
    if (first === 114 && buffer.startsWith('retry', start)) {
      const from = valueStart(buffer, start + 5, end);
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
    this.#dataLength += value.length + 1;
    if (this.#dataLength > this.#maxLength) {
      this.#overflow();
      return;
    }
    if (!this.#hasData) {
      this.#hasData = true;
      this.#dataFirst = value;
    } else if (this.#dataLines === null) {
      this.#dataLines = [this.#dataFirst, value];
    } else {
      this.#dataLines.push(value);
    }
  }

  #dispatch(events: ServerSentEvent[]): void {
    if (this.#hasData) {
      const event = this.#event;
      events.push({
        id: this.#id,
        event: event === undefined || event === '' ? 'message' : event,
        data: this.#dataLines === null ? this.#dataFirst : this.#dataLines.join('\n'),
        retry: this.#retry,
      });
      this.#hasData = false;
      this.#dataFirst = '';
      this.#dataLines = null;
    }
    this.#dataLength = 0;
    this.#event = undefined;
  }
}

function valueStart(buffer: string, colon: number, end: number): number {
  if (colon >= end) {
    return end;
  }
  const from = colon + 1;
  return from < end && buffer.charCodeAt(from) === SPACE ? from + 1 : from;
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
  const text = trimmed(eventId);
  const last = text.lastIndexOf(':');
  if (last <= 0) {
    return undefined;
  }
  const middle = text.lastIndexOf(':', last - 1);
  if (middle === -1) {
    return digitsOnly(text, 0, last) && digitsOnly(text, last + 1, text.length) ? text.slice(last + 1) : undefined;
  }
  const first = middle > 0 ? text.lastIndexOf(':', middle - 1) : -1;
  if (first <= 0) {
    return undefined;
  }
  return digitsOnly(text, first + 1, middle) && digitsOnly(text, middle + 1, last) && digitsOnly(text, last + 1, text.length)
    ? text.slice(last + 1)
    : undefined;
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
