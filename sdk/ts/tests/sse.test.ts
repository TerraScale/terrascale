import { describe, expect, setSystemTime, test } from 'bun:test';
import type { OpenResponse } from '../src/http.js';
import { CollectionSubscription, toChangeEvent } from '../src/realtime.js';
import { createSdkError, fail, ok, type SdkResult } from '../src/result.js';
import { parseEventId, SseParser, topLevelHlc, type ServerSentEvent } from '../src/sse.js';
import { createClient } from '../src/client.js';

const encoder = new TextEncoder();

function feed(parser: SseParser, ...chunks: readonly (string | Uint8Array)[]): ServerSentEvent[] {
  const events: ServerSentEvent[] = [];
  for (const chunk of chunks) {
    events.push(...parser.push(chunk));
  }
  events.push(...parser.flush());
  return events;
}

function bytesOf(text: string): Uint8Array {
  return encoder.encode(text);
}

describe('SseParser', () => {
  test('parses id, event, data and retry fields', () => {
    const events = feed(new SseParser(), 'id: 7\nevent: insert\nretry: 2500\ndata: {"a":1}\n\n');
    expect(events).toEqual([{ id: '7', event: 'insert', data: '{"a":1}', retry: 2500 }]);
  });

  test('defaults the event name to message and keeps the last id across events', () => {
    const events = feed(new SseParser(), 'id: 1\ndata: a\n\ndata: b\n\nevent:\ndata: c\n\n');
    expect(events.map((event) => [event.id, event.event, event.data])).toEqual([
      ['1', 'message', 'a'],
      ['1', 'message', 'b'],
      ['1', 'message', 'c'],
    ]);
  });

  test('joins multi-line data with newlines and ignores comments and unknown fields', () => {
    const events = feed(new SseParser(), ': keepalive\ndata: one\nfoo: bar\ndatax: nope\ndata:two\ndata\n\n');
    expect(events).toHaveLength(1);
    expect(events[0]?.data).toBe('one\ntwo\n');
  });

  test('handles CRLF, lone CR and a CR split across chunks', () => {
    const events = feed(new SseParser(), 'data: a\r\n\r\ndata: b\r\rdata: c\r', '\n\r', '\ndata: d\n\n');
    expect(events.map((event) => event.data)).toEqual(['a', 'b', 'c', 'd']);
  });

  test('strips a leading BOM once and decodes UTF-8 split across chunks', () => {
    const bytes = bytesOf('﻿data: café \u{1F600}\n\n');
    const chunks: Uint8Array[] = [];
    for (let offset = 0; offset < bytes.length; offset += 3) {
      chunks.push(bytes.subarray(offset, offset + 3));
    }
    const events = feed(new SseParser(), ...chunks);
    expect(events).toEqual([{ id: undefined, event: 'message', data: 'café \u{1F600}', retry: undefined }]);
    expect(feed(new SseParser(), 'data: a\n\n﻿data: b\n\n').map((event) => event.data)).toEqual(['a']);
  });

  test('ignores ids containing NUL and non-numeric retry values', () => {
    const events = feed(new SseParser(), 'id: ok\ndata: 1\n\nid: bad\u0000id\nretry: 12x\ndata: 2\n\n');
    expect(events.map((event) => [event.id, event.retry])).toEqual([
      ['ok', undefined],
      ['ok', undefined],
    ]);
  });

  test('reassembles a line split across many chunks', () => {
    const payload = JSON.stringify({ text: 'x'.repeat(5000) });
    const text = `event: big\ndata: ${payload}\n\n`;
    const chunks: string[] = [];
    for (let offset = 0; offset < text.length; offset += 7) {
      chunks.push(text.slice(offset, offset + 7));
    }
    const events = feed(new SseParser(), ...chunks);
    expect(events).toHaveLength(1);
    expect(events[0]?.event).toBe('big');
    expect(events[0]?.data).toBe(payload);
  });

  test('does not dispatch an unterminated trailing event on flush', () => {
    expect(feed(new SseParser(), 'data: a\n\ndata: partial')).toHaveLength(1);
  });

  test('stops cleanly when an unterminated line exceeds the limit', () => {
    const parser = new SseParser(64);
    expect(parser.push('data: ok\n\n')).toHaveLength(1);
    expect(parser.push(`data: ${'y'.repeat(40)}`)).toHaveLength(0);
    expect(parser.overflowed).toBe(false);
    expect(parser.push('z'.repeat(40))).toHaveLength(0);
    expect(parser.overflowed).toBe(true);
    expect(parser.push('\n\ndata: later\n\n')).toHaveLength(0);
    expect(parser.flush()).toHaveLength(0);
  });

  test('stops when accumulated multi-line data exceeds the limit', () => {
    const parser = new SseParser(32);
    const events = parser.push(`data: ${'a'.repeat(20)}\ndata: ${'b'.repeat(20)}\n\n`);
    expect(events).toHaveLength(0);
    expect(parser.overflowed).toBe(true);
  });
});

describe('event ids and change events', () => {
  test('parseEventId accepts the documented shapes', () => {
    expect(parseEventId('node-a:2:15:900')).toEqual({ nodeId: 'node-a', restoreEpoch: 2, seq: '15', hlc: '900' });
    expect(parseEventId('a:b:1:2:3')).toEqual({ nodeId: 'a:b', restoreEpoch: 1, seq: '2', hlc: '3' });
    expect(parseEventId(' 15:900 ')).toEqual({ nodeId: undefined, restoreEpoch: undefined, seq: '15', hlc: '900' });
    expect(parseEventId('15')).toEqual({ nodeId: undefined, restoreEpoch: undefined, seq: '15', hlc: undefined });
  });

  test('parseEventId rejects malformed ids', () => {
    for (const id of ['', ':', '1:2:3', ':1:2:3', 'n:1:x:3', 'n:1:2:', '1:', ':1', 'abc', 'n::1:2']) {
      expect(parseEventId(id)).toBeNull();
    }
  });

  test('topLevelHlc ignores nested hlc keys and string values', () => {
    expect(topLevelHlc('{"document":{"hlc":5},"hlc":"18446744073709551615"}')).toBe('18446744073709551615');
    expect(topLevelHlc('{"document":{"hlc":5},"note":"\\"hlc\\":7"}')).toBeUndefined();
    expect(topLevelHlc('{ "hlc" : 1765000000000000123 }')).toBe('1765000000000000123');
  });

  test('toChangeEvent keeps exact HLC digits beyond Number precision', () => {
    const sse: ServerSentEvent = {
      id: '42',
      event: 'insert',
      data: '{"seq":42,"document":{"hlc":1},"hlc":1765000000000000123,"documentId":"d1","collection":"posts"}',
      retry: undefined,
    };
    const change = toChangeEvent<{ hlc: number }>(sse, undefined);
    expect(change?.hlc).toBe('1765000000000000123');
    expect(change?.seq).toBe(42);
    expect(change?.document).toEqual({ hlc: 1 });
    expect(change?.eventType).toBe('insert');
  });

  test('toChangeEvent prefers the event id HLC and handles overflow and blank data', () => {
    const change = toChangeEvent({ id: 'n:0:9:77', event: 'message', data: '{"eventType":"update","seq":"x"}', retry: undefined }, undefined);
    expect(change).toMatchObject({ eventId: 'n:0:9:77', seq: 9, hlc: '77', eventType: 'update' });
    expect(change !== null && 'document' in change).toBe(false);
    const overflow = toChangeEvent({ id: 'n:0:1:1', event: 'overflow', data: '{"lastEventId":"n:0:5:9","reason":"lag"}', retry: undefined }, undefined);
    expect(overflow).toMatchObject({ eventId: 'n:0:5:9', overflowReason: 'lag', eventType: 'overflow' });
    expect(toChangeEvent({ id: undefined, event: 'message', data: '  ', retry: undefined }, undefined)).toBeNull();
    expect(toChangeEvent({ id: undefined, event: 'message', data: '[1]', retry: undefined }, undefined)).toBeNull();
  });
});

function streamResponse(chunks: readonly string[], onEnd?: () => void): Response {
  let index = 0;
  const body = new ReadableStream<Uint8Array>({
    pull(controller) {
      const chunk = chunks[index++];
      if (chunk === undefined) {
        onEnd?.();
        controller.close();
        return;
      }
      controller.enqueue(encoder.encode(chunk));
    },
  });
  return new Response(body, { status: 200, headers: { 'content-type': 'text/event-stream' } });
}

function opened(response: Response): SdkResult<OpenResponse> {
  return ok({ response, classify: () => ({ kind: 'network', code: 'network_error', message: 'x', status: null }) as never, release: () => undefined });
}

describe('CollectionSubscription', () => {
  test('quiet healthy connections reset the reconnect budget', async () => {
    const start = Date.now();
    let now = start;
    setSystemTime(new Date(now));
    let opens = 0;
    const subscription = new CollectionSubscription<unknown>(
      async () => {
        opens++;
        if (opens > 4) {
          subscription.close();
          return ok({ response: streamResponse([]), classify: () => ({}) as never, release: () => undefined });
        }
        return opened(
          streamResponse([': heartbeat\n\n'], () => {
            now += 31_000;
            setSystemTime(new Date(now));
          }),
        );
      },
      { reconnectDelayMs: 0, maxReconnectAttempts: 1, idleTimeoutMs: null },
    );
    try {
      for await (const change of subscription) {
        expect(change).toBeNull();
      }
    } finally {
      setSystemTime();
    }
    expect(opens).toBeGreaterThanOrEqual(4);
  });

  test('consecutive failed opens exhaust the reconnect budget', async () => {
    let opens = 0;
    const subscription = new CollectionSubscription<unknown>(
      async () => {
        opens++;
        return fail(createSdkError('http', 'server_error', 'Internal Server Error', 500));
      },
      { reconnectDelayMs: 0, maxReconnectAttempts: 2, idleTimeoutMs: null },
    );
    for await (const change of subscription) {
      expect(change).toBeNull();
    }
    expect(opens).toBe(3);
    expect(subscription.error?.status).toBe(500);
  });

  test('invalid reconnect delays never hot-loop', async () => {
    const random = Math.random;
    Math.random = () => 0.5;
    try {
      await invalidDelaysNeverHotLoop();
    } finally {
      Math.random = random;
    }
  });

  async function invalidDelaysNeverHotLoop(): Promise<void> {
    for (const reconnectDelayMs of [Number.NaN, -5, Number.NEGATIVE_INFINITY]) {
      let opens = 0;
      const subscription = new CollectionSubscription<unknown>(
        async () => {
          opens++;
          return opened(streamResponse([': x\n\n']));
        },
        { reconnectDelayMs, maxReconnectAttempts: 5, idleTimeoutMs: null },
      );
      const drained = (async () => {
        for await (const change of subscription) {
          expect(change).toBeNull();
        }
      })();
      await new Promise((resolve) => setTimeout(resolve, 30));
      expect(opens).toBe(1);
      subscription.close();
      await drained;
    }
  }

  test('oversized events end the stream with event_too_large', async () => {
    const huge = `data: ${'q'.repeat(9 * 1024 * 1024)}\n\n`;
    const subscription = new CollectionSubscription<unknown>(async () => opened(streamResponse([huge])), {
      reconnectDelayMs: 0,
      maxReconnectAttempts: 3,
      idleTimeoutMs: null,
    });
    for await (const change of subscription) {
      expect(change).toBeNull();
    }
    expect(subscription.error?.code).toBe('event_too_large');
  });

  test('invalid subscribe headers resolve to an invalid_request result instead of throwing', async () => {
    const db = createClient({ url: 'http://sdk.invalid', apiKey: 'k', fetch: () => Promise.reject(new Error('unreachable')) }).db('p', 'd');
    const subscription = db.collection('posts').subscribe({ headers: [['bad header', 'v']], reconnect: false });
    for await (const change of subscription) {
      expect(change).toBeNull();
    }
    expect(subscription.error?.kind).toBe('invalid');
    expect(subscription.error?.code).toBe('invalid_request');
  });

  test('pre-aborted signal marks subscription closed immediately', async () => {
    const controller = new AbortController();
    controller.abort();
    const subscription = new CollectionSubscription<unknown>(
      () => Promise.reject(new Error('unreachable')),
      { signal: controller.signal },
    );
    expect(subscription.closed).toBe(true);
    expect(await subscription.ready).toBe(false);
  });
});
