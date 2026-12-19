const sdkNames = new Map([
  ['.NET', 'dotnet'],
  ['TypeScript', 'typescript'],
  ['Go', 'go'],
  ['Rust', 'rust']
]);
const key = 'ts_preferred_sdk';
let preferred;
try { preferred = localStorage.getItem(key); } catch {}

function language(tab) {
  return sdkNames.get(tab.textContent.split(' · ')[0].trim());
}

function selectSdk(sdk) {
  if (!sdk) return;
  if (preferred !== sdk) {
    preferred = sdk;
    try { localStorage.setItem(key, sdk); } catch {}
  }
  document.querySelectorAll('.ts-code-tabs').forEach(list => {
    const tab = Array.from(list.querySelectorAll('[role="tab"]')).find(item => language(item) === sdk);
    if (!tab) return;
    if (tab.getAttribute('aria-selected') !== 'true') tab.click();
    const bounds = tab.getBoundingClientRect();
    const frame = list.getBoundingClientRect();
    if (bounds.left < frame.left) list.scrollLeft += bounds.left - frame.left;
    else if (bounds.right > frame.right) list.scrollLeft += bounds.right - frame.right;
  });
  document.querySelectorAll('[data-sdk-reference]').forEach(link => {
    link.href = '/docs/sdk-' + sdk;
  });
}

function restoreSdk() {
  const page = location.pathname.match(/^\/docs\/sdk-(dotnet|typescript|go|rust)\/?$/);
  selectSdk(page?.[1] || (Array.from(sdkNames.values()).includes(preferred) ? preferred : null));
}

document.addEventListener('click', event => {
  const tab = event.target.closest('.ts-code-tabs [role="tab"]');
  if (event.isTrusted && tab) selectSdk(language(tab));
});
document.addEventListener('keydown', event => {
  if (!['ArrowLeft', 'ArrowRight', 'Home', 'End'].includes(event.key)) return;
  const list = event.target.closest('.ts-code-tabs');
  if (list && list.contains(document.activeElement)) selectSdk(language(document.activeElement));
});
if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', restoreSdk);
else restoreSdk();
document.addEventListener('ts-docs-navigated', restoreSdk);
