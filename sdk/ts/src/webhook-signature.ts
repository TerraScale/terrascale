import { createSdkError, fail, ok, type SdkResult } from './result.js';

export const WEBHOOK_SIGNATURE_HEADER = 'x-terrascale-signature';

export const WEBHOOK_EVENT_HEADER = 'x-terrascale-event';

export const WEBHOOK_DELIVERY_HEADER = 'x-terrascale-delivery';

export const DEFAULT_WEBHOOK_TOLERANCE_SECONDS = 300;

export type WebhookPayload = string | Uint8Array | ArrayBuffer;

export interface VerifyWebhookOptions {
  readonly toleranceSeconds?: number | null;
  readonly now?: Date | number;
}

export interface VerifiedWebhookSignature {
  readonly timestamp: number;
  readonly signatureIndex: number;
}

export interface ParsedWebhookSignature {
  readonly timestamp: number;
  readonly signatures: readonly string[];
}

const HEX_SIGNATURE = /^[0-9a-f]{64}$/i;

export function parseWebhookSignature(header: string | null | undefined): ParsedWebhookSignature | null {
  if (header === null || header === undefined || header.trim() === '') {
    return null;
  }
  let timestamp: number | null = null;
  const signatures: string[] = [];
  for (const part of header.split(',')) {
    const index = part.indexOf('=');
    if (index <= 0) {
      continue;
    }
    const name = part.slice(0, index).trim();
    const value = part.slice(index + 1).trim();
    if (name === 't' && timestamp === null && /^[0-9]{1,15}$/.test(value)) {
      timestamp = Number(value);
    } else if (name === 'v1' && HEX_SIGNATURE.test(value)) {
      signatures.push(value.toLowerCase());
    }
  }
  return timestamp === null || signatures.length === 0 ? null : { timestamp, signatures };
}

export async function verifyWebhookSignature(
  secret: string,
  signatureHeader: string | null | undefined,
  payload: WebhookPayload,
  options?: VerifyWebhookOptions,
): Promise<SdkResult<VerifiedWebhookSignature>> {
  if (typeof secret !== 'string' || secret.length === 0) {
    return fail(createSdkError('invalid', 'missing_secret', 'A non-empty webhook signing secret is required.'));
  }
  if (signatureHeader === null || signatureHeader === undefined || signatureHeader.trim() === '') {
    return fail(createSdkError('invalid', 'signature_missing', 'The X-TerraScale-Signature header is missing.'));
  }
  const parsed = parseWebhookSignature(signatureHeader);
  if (parsed === null) {
    return fail(createSdkError('invalid', 'signature_malformed', "The signature header must look like 't=<unix seconds>,v1=<hex sha256>'."));
  }
  const tolerance = options?.toleranceSeconds === undefined ? DEFAULT_WEBHOOK_TOLERANCE_SECONDS : options.toleranceSeconds;
  if (tolerance !== null && Number.isFinite(tolerance)) {
    const nowValue = options?.now ?? Date.now();
    const nowSeconds = Math.floor((nowValue instanceof Date ? nowValue.getTime() : nowValue) / 1000);
    if (Math.abs(nowSeconds - parsed.timestamp) > tolerance) {
      return fail(
        createSdkError('invalid', 'signature_expired', `The signature timestamp is outside the ${tolerance}s tolerance window.`),
      );
    }
  }
  const subtle = globalThis.crypto?.subtle;
  if (subtle === undefined) {
    return fail(createSdkError('invalid', 'crypto_unavailable', 'WebCrypto (globalThis.crypto.subtle) is not available.'));
  }
  let expected: Uint8Array;
  try {
    const encoder = new TextEncoder();
    const key = await subtle.importKey('raw', encoder.encode(secret), { name: 'HMAC', hash: 'SHA-256' }, false, ['sign']);
    const prefix = encoder.encode(`${parsed.timestamp}.`);
    const body = toBytes(payload);
    const message = new Uint8Array(prefix.length + body.length);
    message.set(prefix, 0);
    message.set(body, prefix.length);
    expected = new Uint8Array(await subtle.sign('HMAC', key, message));
  } catch (cause) {
    return fail(createSdkError('invalid', 'crypto_unavailable', 'Failed to compute the HMAC-SHA256 signature.', null, cause));
  }
  let matched = -1;
  parsed.signatures.forEach((signature, index) => {
    if (constantTimeEqual(expected, hexToBytes(signature)) && matched < 0) {
      matched = index;
    }
  });
  return matched < 0
    ? fail(createSdkError('invalid', 'signature_mismatch', 'No v1 signature matched the payload.'))
    : ok({ timestamp: parsed.timestamp, signatureIndex: matched });
}

function toBytes(payload: WebhookPayload): Uint8Array {
  if (typeof payload === 'string') {
    return new TextEncoder().encode(payload);
  }
  return payload instanceof Uint8Array ? payload : new Uint8Array(payload);
}

function hexToBytes(hex: string): Uint8Array {
  const bytes = new Uint8Array(hex.length / 2);
  for (let index = 0; index < bytes.length; index++) {
    bytes[index] = Number.parseInt(hex.slice(index * 2, index * 2 + 2), 16);
  }
  return bytes;
}

function constantTimeEqual(left: Uint8Array, right: Uint8Array): boolean {
  let difference = left.length ^ right.length;
  const length = Math.max(left.length, right.length);
  for (let index = 0; index < length; index++) {
    difference |= (left[index] ?? 0) ^ (right[index] ?? 0);
  }
  return difference === 0;
}
