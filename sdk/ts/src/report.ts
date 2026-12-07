export function reportCallbackError(cause: unknown): void {
  try {
    const report = typeof window === 'undefined' ? undefined : (globalThis as { reportError?: (error: unknown) => void }).reportError;
    if (typeof report === 'function') {
      report(cause);
      return;
    }
    if (typeof console !== 'undefined') {
      console.error('TerraScale SDK: a callback threw; the SDK kept running.', cause);
    }
  } catch {
    return;
  }
}
