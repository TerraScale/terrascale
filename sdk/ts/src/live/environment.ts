export function watchEnvironment(onOnline: () => void, onVisible: () => void): (() => void) | undefined {
  const win = typeof window === 'undefined' ? undefined : window;
  const doc = typeof document === 'undefined' ? undefined : document;
  const onWindow = win !== undefined && typeof win.addEventListener === 'function';
  const onDocument = doc !== undefined && typeof doc.addEventListener === 'function';
  if (!onWindow && !onDocument) {
    return undefined;
  }
  const visible = (): void => {
    if (doc?.visibilityState === 'visible') {
      onVisible();
    }
  };
  if (onWindow) {
    win.addEventListener('online', onOnline);
  }
  if (onDocument) {
    doc.addEventListener('visibilitychange', visible);
  }
  return () => {
    if (onWindow) {
      win.removeEventListener('online', onOnline);
    }
    if (onDocument) {
      doc.removeEventListener('visibilitychange', visible);
    }
  };
}
