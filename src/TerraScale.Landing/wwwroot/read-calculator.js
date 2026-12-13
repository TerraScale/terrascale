const root = document.getElementById('read-calculator');
if (root) {
  const fields = Array.from(root.querySelectorAll('input'));
  const select = root.querySelector('select');
  const plans = Array.from(select.options).filter(option => option.value);
  const dollars = new Intl.NumberFormat('en-US', { style: 'currency', currency: 'USD' });
  const money = cents => dollars.format(cents / 100);
  const display = (key, value) => {
    root.querySelector(`[data-result="${key}"]`).textContent = value.toLocaleString('en-US');
  };

  function quote(option, requests, storage) {
    const { base, bytes, included, rate, storage: storageRate } = option.dataset;
    const enterprise = option.value === 'enterprise';
    const extra = enterprise ? requests : Math.max(0, requests - Number(included));
    if (Number(bytes) >= 0 && storage * 1073741824 > Number(bytes)) {
      return { error: 'Storage exceeds this plan’s limit. Reduce storage or choose a larger plan.' };
    }
    if (extra && !enterprise && option.value !== 'pro') {
      return { error: 'This plan has a fixed request limit. Upgrade to Pro for extra requests.' };
    }
    if ((enterprise && !storageRate) || (extra && !rate)) {
      return { error: 'Usage rates unavailable. Check plan pricing before estimating.' };
    }
    const requestMicrocents = extra * Number(rate || 0);
    const storageMicrocents = Math.round(storage * 100) * Number(storageRate || 0) * 10000;
    if (!enterprise && requestMicrocents > 100000 * 1000000) {
      return { error: 'This exceeds the $1,000 monthly Pro spending cap. Contact sales about Enterprise.' };
    }
    const cents = Number(base) + Math.round((requestMicrocents + storageMicrocents) / 1000000);
    const lines = [`${money(base)} base`];
    if (enterprise || extra) lines.push(`${money(requestMicrocents / 1000000)} requests`);
    lines.push(enterprise ? `${money(storageMicrocents / 1000000)} storage` : 'storage included');
    const note = extra && !enterprise
      ? ` Requires an opt-in Pro cap of at least ${money(Math.ceil(requestMicrocents / 1000000))} this UTC month.`
      : '';
    return { cents, bill: `${option.text} · ${money(cents)}`, detail: lines.join(' + ') + '.' + note };
  }

  function update() {
    const invalid = fields.find(input => !input.validity.valid);
    if (invalid) {
      for (const key of ['misses', 'hits', 'total', 'bill']) display(key, '—');
      display('detail', invalid.labels[0].textContent.trim() + ' — ' + invalid.validationMessage);
      return;
    }
    const { reads, queries, locations, fills, other, storage } =
      Object.fromEntries(fields.map(input => [input.name, input.valueAsNumber]));
    const misses = Math.min(reads, queries * locations * fills);
    const total = misses + other;
    display('misses', misses);
    display('hits', reads - misses);
    display('total', total);
    const result = select.value
      ? quote(select.selectedOptions[0], total, storage)
      : plans.map(option => quote(option, total, storage))
          .filter(plan => !plan.error).sort((a, b) => a.cents - b.cents)[0];
    display('bill', result?.bill ?? '—');
    display('detail', !plans.length ? 'Plan pricing unavailable. Reload to try again.' : result?.detail ?? result?.error ?? 'No listed plan fits this usage. Contact sales for a quote.');
  }

  root.addEventListener('input', update);
  window.addEventListener('pageshow', update);
  update();
}
