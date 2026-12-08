export const AFFINITY_HEADER = 'x-terrascale-affinity';

export const REGION_HEADER = 'x-terrascale-region';

export const FAILOVER_HEADER = 'x-terrascale-failover';

export const LIVE_STREAM_HEADER = 'x-terrascale-live-stream';

interface AffinityMark {
  readonly raw: string;
  readonly expiresAt: number;
}

const UNSAFE_METHODS: ReadonlySet<string> = new Set(['POST', 'PUT', 'PATCH', 'DELETE']);

function toAffinity(raw: string | null): AffinityMark | null {
  if (raw === null) {
    return null;
  }
  const dot = raw.lastIndexOf('.');
  if (dot <= 0 || dot === raw.length - 1) {
    return null;
  }
  for (let index = dot + 1; index < raw.length; index++) {
    const code = raw.charCodeAt(index);
    if (code < 48 || code > 57) {
      return null;
    }
  }
  const expiresAt = Number(raw.slice(dot + 1));
  return Number.isSafeInteger(expiresAt) ? { raw, expiresAt } : null;
}

export class AffinityState {
  #mark: AffinityMark | null;

  constructor(mark: AffinityMark | null = null) {
    this.#mark = mark;
  }

  get value(): string | null {
    const mark = this.#mark;
    if (mark === null) {
      return null;
    }
    if (mark.expiresAt * 1000 > Date.now()) {
      return mark.raw;
    }
    this.#mark = null;
    return null;
  }

  observe(method: string | undefined, headers: Headers): void {
    if (method === undefined || !UNSAFE_METHODS.has(method)) {
      return;
    }
    const mark = toAffinity(headers.get(AFFINITY_HEADER));
    if (mark !== null) {
      this.#mark = mark;
    }
  }

  fork(): AffinityState {
    return new AffinityState(this.#mark);
  }
}

export function failoverRegions(raw: string | null): readonly string[] | undefined {
  if (raw === null) {
    return undefined;
  }
  const regions: string[] = [];
  for (const part of raw.split(',')) {
    const region = part.trim();
    if (region !== '') {
      regions.push(region);
    }
  }
  return regions.length === 0 ? undefined : regions;
}
