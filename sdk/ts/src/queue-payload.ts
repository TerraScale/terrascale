import type { InvalidPath, RequestPath } from './http-path.js';
import { createSdkError, fail, ok, type SdkError, type SdkResult } from './result.js';
import type { QueueConfiguration, QueueSendOptions, QueueSendPayload } from './types-queues.js';

export const MAX_QUEUE_BODY_BYTES = 256 * 1024;

export const MAX_QUEUE_BATCH = 250;

export const MAX_QUEUE_RECEIVE = 100;

export const MAX_QUEUE_WAIT_MS = 30_000;

export const MAX_VISIBILITY_SECONDS = 3600;

export const MAX_QUEUE_ATTEMPTS = 100;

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
      bytes += 4;
      index++;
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
  if (delayMs !== undefined && (!Number.isInteger(delayMs) || delayMs < 0)) {
    return fail(invalid('delayMs must be a non-negative integer.'));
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
