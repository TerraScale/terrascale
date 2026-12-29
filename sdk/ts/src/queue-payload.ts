import type { InvalidPath, RequestPath } from './http-path.js';
import { createSdkError, fail, ok, type SdkError, type SdkResult } from './result.js';
import type { QueueConfiguration, QueueSendOptions, QueueSendPayload } from './types-queues.js';

export const MAX_QUEUE_BODY_BYTES = 256 * 1024;

export const MAX_QUEUE_BATCH = 250;

export const MAX_QUEUE_RECEIVE = 100;

export const MAX_QUEUE_WAIT_MS = 30_000;

export const MAX_VISIBILITY_SECONDS = 3600;

export const MAX_QUEUE_ATTEMPTS = 100;

export const MAX_QUEUE_DELAY_MS = 7 * 86_400_000;

export const MAX_QUEUE_ERROR_LENGTH = 2000;

export const MAX_QUEUE_REPLAY_IDS = 100;

const RESOURCE_NAME = /^[A-Za-z0-9_:-]{1,96}$/;

export function invalid(message: string, code = 'validation_error'): SdkError {
  return createSdkError('invalid', code, message);
}

export function resourcePath(base: RequestPath, kind: 'queue' | 'channel', name: string): RequestPath {
  if (typeof base !== 'string') {
    return base;
  }
  if (!RESOURCE_NAME.test(name)) {
    const problem: InvalidPath = {
      invalid: invalid(`Invalid ${kind} name ${JSON.stringify(name)}: use 1 to 96 letters, digits, '_', ':' or '-'.`, 'invalid_name'),
    };
    return problem;
  }
  return `${base}/${name}`;
}

export function withSuffix(path: RequestPath, suffix: string): RequestPath {
  return typeof path === 'string' ? `${path}${suffix}` : path;
}

export function intInRange(name: string, value: number | undefined, min: number, max: number): SdkError | null {
  if (value === undefined) {
    return null;
  }
  return Number.isInteger(value) && value >= min && value <= max ? null : invalid(`${name} must be an integer from ${min} to ${max}.`);
}

export function utf8Length(text: string): number {
  let bytes = 0;
  const length = text.length;
  for (let index = 0; index < length; index++) {
    const code = text.charCodeAt(index);
    if (code < 0x80) {
      bytes += 1;
    } else if (code < 0x800) {
      bytes += 2;
    } else if (code >= 0xd800 && code <= 0xdbff && index + 1 < length) {
      const next = text.charCodeAt(index + 1);
      if (next >= 0xdc00 && next <= 0xdfff) {
        bytes += 4;
        index++;
      } else {
        bytes += 3;
      }
    } else {
      bytes += 3;
    }
  }
  return bytes;
}

export function jsonByteLength(value: unknown): number | null {
  let text: string | undefined;
  try {
    text = JSON.stringify(value);
  } catch {
    return null;
  }
  return text === undefined ? null : utf8Length(text);
}

const MAX_UTF8_FAST_CHARS = Math.floor(MAX_QUEUE_BODY_BYTES / 3);

export function jsonStringLiteral(value: string): string {
  for (let i = 0; i < value.length; i++) {
    const code = value.charCodeAt(i);
    if (code < 0x20 || code === 34 || code === 92 || (code >= 0xd800 && code <= 0xdfff)) {
      return JSON.stringify(value);
    }
  }
  return `"${value}"`;
}

export function serializeBodyJson(body: unknown): SdkResult<string> {
  let text: string | undefined;
  try {
    text = JSON.stringify(body);
  } catch {
    return fail(invalid('Queue message body must be JSON-serializable.', 'invalid_document'));
  }
  if (text === undefined) {
    return fail(invalid('Queue message body must be JSON-serializable.', 'invalid_document'));
  }
  const len = text.length;
  if (len > MAX_QUEUE_BODY_BYTES) {
    return fail(createSdkError('invalid', 'payload_too_large', `Queue message body is ${len} bytes; the limit is ${MAX_QUEUE_BODY_BYTES}.`));
  }
  if (len > MAX_UTF8_FAST_CHARS) {
    const size = utf8Length(text);
    if (size > MAX_QUEUE_BODY_BYTES) {
      return fail(createSdkError('invalid', 'payload_too_large', `Queue message body is ${size} bytes; the limit is ${MAX_QUEUE_BODY_BYTES}.`));
    }
  }
  return ok(text);
}

export function serializeSendPayload(
  body: unknown,
  options: QueueSendOptions | undefined,
): SdkResult<{ readonly json: string; readonly idempotent: boolean }> {
  const bodyJson = serializeBodyJson(body);
  if (!bodyJson.ok) {
    return bodyJson;
  }
  if (options === undefined) {
    return ok({ json: `{"body":${bodyJson.data}}`, idempotent: false });
  }
  const delayMs = options.delayMs;
  const at = options.deliverAt;
  const dedup = options.deduplicationId;
  const group = options.group;
  if (delayMs === undefined && at === undefined && dedup === undefined && group === undefined) {
    return ok({ json: `{"body":${bodyJson.data}}`, idempotent: false });
  }
  if (delayMs !== undefined && (!Number.isInteger(delayMs) || delayMs < 0 || delayMs > MAX_QUEUE_DELAY_MS)) {
    return fail(invalid(`delayMs must be an integer from 0 to ${MAX_QUEUE_DELAY_MS}.`));
  }
  if (delayMs !== undefined && at !== undefined) {
    return fail(invalid('Pass delayMs or deliverAt, not both.'));
  }
  let deliverAt: string | undefined;
  if (at !== undefined) {
    const time = at instanceof Date ? at.getTime() : Date.parse(at);
    if (!Number.isFinite(time)) {
      return fail(invalid('deliverAt must be a valid timestamp.'));
    }
    deliverAt = new Date(time).toISOString();
  }
  if (dedup !== undefined && dedup === '') {
    return fail(invalid('deduplicationId must not be empty.'));
  }
  if (group !== undefined && group === '') {
    return fail(invalid('group must not be empty.'));
  }
  let json = `{"body":${bodyJson.data}`;
  if (delayMs !== undefined) {
    json += `,"delayMs":${delayMs}`;
  }
  if (deliverAt !== undefined) {
    json += `,"deliverAt":${jsonStringLiteral(deliverAt)}`;
  }
  if (dedup !== undefined) {
    json += `,"deduplicationId":${jsonStringLiteral(dedup)}`;
  }
  if (group !== undefined) {
    json += `,"group":${jsonStringLiteral(group)}`;
  }
  return ok({ json: `${json}}`, idempotent: dedup !== undefined });
}

export function toSendPayload(body: unknown, options: QueueSendOptions | undefined): SdkResult<QueueSendPayload> {
  const size = jsonByteLength(body);
  if (size === null) {
    return fail(invalid('Queue message body must be JSON-serializable.', 'invalid_document'));
  }
  if (size > MAX_QUEUE_BODY_BYTES) {
    return fail(createSdkError('invalid', 'payload_too_large', `Queue message body is ${size} bytes; the limit is ${MAX_QUEUE_BODY_BYTES}.`));
  }
  if (options === undefined) {
    return ok({ body });
  }
  const delayMs = options.delayMs;
  if (delayMs !== undefined && (!Number.isInteger(delayMs) || delayMs < 0 || delayMs > MAX_QUEUE_DELAY_MS)) {
    return fail(invalid(`delayMs must be an integer from 0 to ${MAX_QUEUE_DELAY_MS}.`));
  }
  const at = options.deliverAt;
  if (delayMs !== undefined && at !== undefined) {
    return fail(invalid('Pass delayMs or deliverAt, not both.'));
  }
  let deliverAt: string | undefined;
  if (at !== undefined) {
    const time = at instanceof Date ? at.getTime() : Date.parse(at);
    if (!Number.isFinite(time)) {
      return fail(invalid('deliverAt must be a valid timestamp.'));
    }
    deliverAt = new Date(time).toISOString();
  }
  const dedup = options.deduplicationId;
  if (dedup !== undefined && dedup === '') {
    return fail(invalid('deduplicationId must not be empty.'));
  }
  const group = options.group;
  if (group !== undefined && group === '') {
    return fail(invalid('group must not be empty.'));
  }
  return ok({
    body,
    ...(delayMs === undefined ? {} : { delayMs }),
    ...(deliverAt === undefined ? {} : { deliverAt }),
    ...(dedup === undefined ? {} : { deduplicationId: dedup }),
    ...(group === undefined ? {} : { group }),
  });
}

export function configurationError(config: QueueConfiguration): SdkError | null {
  return (
    intInRange('maxAttempts', config.maxAttempts, 1, MAX_QUEUE_ATTEMPTS) ??
    intInRange('visibilitySeconds', config.visibilitySeconds, 1, MAX_VISIBILITY_SECONDS)
  );
}
