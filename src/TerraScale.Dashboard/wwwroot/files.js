(function () {
  const utcFmt = new Intl.DateTimeFormat('en-US', {
    month: 'short',
    day: '2-digit',
    hour: '2-digit',
    minute: '2-digit',
    hourCycle: 'h23',
    timeZone: 'UTC',
  });

  const maxHashBytes = 128 * 1024 * 1024;
  const defaultShaText = 'Choose, drop, or paste a file to compute SHA-256 locally.';

  function bytes(value) {
    const units = ['B', 'KiB', 'MiB', 'GiB', 'TiB'];
    let index = 0;
    let amount = Number(value) || 0;
    while (amount >= 1024 && index < units.length - 1) {
      amount /= 1024;
      index++;
    }
    return Number(amount.toFixed(1)) + ' ' + units[index];
  }

  function utcStamp(value) {
    const parsed = new Date(value);
    if (Number.isNaN(parsed.getTime())) return '';
    return utcFmt.format(parsed) + ' UTC';
  }

  function formatPercent(ratio) {
    return Number(Math.max(0, ratio * 100).toFixed(1)) + '%';
  }

  function fileKind(contentType, name) {
    const lowerType = (contentType || '').toLowerCase();
    const lowerName = (name || '').toLowerCase();
    if (lowerType.includes('svg') || lowerName.endsWith('.svg')) return 'code';
    if (lowerType.startsWith('image/') || /\.(png|jpe?g|gif|webp|avif)$/.test(lowerName)) return 'image';
    if (lowerType.startsWith('video/') || lowerType.startsWith('audio/')) return 'media';
    if (/json|javascript|xml|yaml/.test(lowerType) || /\.(json|js|ts|cs|py|go|rs|xml|ya?ml|md|toml|html|css)$/.test(lowerName)) return 'code';
    if (/csv|tab-separated/.test(lowerType) || /\.(csv|tsv|parquet|ndjson|db)$/.test(lowerName)) return 'data';
    if (/zip|gzip|zstd/.test(lowerType) || /\.(zip|gz|tar|tgz|zst)$/.test(lowerName)) return 'archive';
    return 'doc';
  }

  function fileType(contentType, key) {
    const kind = fileKind(contentType, key);
    if (kind === 'image') return 'Images';
    if (kind === 'code') return 'Code';
    if (kind === 'data') return 'Data';
    return 'Other';
  }

  function setActions(container, file) {
    const values = {
      ...file.info,
      etag: '"' + file.info.sha256 + '"',
      url: new URL(file.row.dataset.url, location.origin).href,
    };
    for (const button of container.querySelectorAll('[data-field]')) {
      button.dataset.copyValue = values[button.dataset.field];
    }
    const download = container.querySelector('a[download]');
    if (download) download.href = file.row.dataset.download;
  }

  async function sha256Hex(file) {
    const buffer = await file.arrayBuffer();
    const digest = await crypto.subtle.digest('SHA-256', buffer);
    return Array.from(new Uint8Array(digest), byte => byte.toString(16).padStart(2, '0')).join('');
  }

  function fallbackExtension(mime) {
    const map = {
      'image/png': 'png',
      'image/jpeg': 'jpg',
      'image/webp': 'webp',
      'image/gif': 'gif',
      'image/svg+xml': 'svg',
      'application/json': 'json',
      'text/plain': 'txt',
      'text/csv': 'csv',
      'application/pdf': 'pdf',
    };
    return map[mime] || 'bin';
  }

  function updateUploadQuota(form, file) {
    const quota = form.querySelector('.files-ctx-quota');
    if (!quota) return;
    const used = Number(quota.dataset.quotaUsed || 0);
    const limit = Number(quota.dataset.quotaLimit || 0);
    const pctEl = quota.querySelector('[data-quota-pct]');
    const barEl = quota.querySelector('[data-quota-bar]');
    const deltaEl = quota.querySelector('[data-quota-delta]');
    const deltaLabel = quota.querySelector('[data-quota-delta-label]');

    if (!file) {
      if (deltaEl) {
        deltaEl.style.width = '0%';
        deltaEl.classList.remove('warn', 'danger');
      }
      if (deltaLabel) {
        deltaLabel.hidden = true;
        deltaLabel.textContent = '';
      }
      if (limit > 0) {
        const baseRatio = used / limit;
        if (pctEl) pctEl.textContent = formatPercent(baseRatio);
        if (barEl) barEl.setAttribute('aria-valuenow', Math.min(100, baseRatio * 100).toFixed(1));
      }
      return;
    }

    const projected = used + file.size;
    if (deltaLabel) {
      deltaLabel.textContent = '+' + bytes(file.size) + ' → ' + bytes(projected);
      deltaLabel.hidden = false;
    }
    if (limit > 0) {
      const basePct = Math.min(100, Math.max(0, (used / limit) * 100));
      const projectedRatio = projected / limit;
      const deltaPct = Math.min(Math.max(0, 100 - basePct), Math.max(0, (file.size / limit) * 100));
      if (deltaEl) {
        deltaEl.style.width = (deltaPct > 0 ? Math.max(deltaPct, 0.8) : 0).toFixed(2) + '%';
        deltaEl.classList.toggle('danger', projectedRatio >= 1);
        deltaEl.classList.toggle('warn', projectedRatio >= 0.8 && projectedRatio < 1);
      }
      if (pctEl) pctEl.textContent = formatPercent(projectedRatio);
      if (barEl) barEl.setAttribute('aria-valuenow', Math.min(100, projectedRatio * 100).toFixed(1));
    }
  }

  function updateUploadDialog(form, file) {
    if (!form) return;
    const zone = form.querySelector('.ts-files-dropzone');
    const selected = form.querySelector('[data-upload-selected]');
    const shaEl = form.querySelector('[data-upload-sha]');
    const shaState = form.querySelector('[data-upload-sha-state]');
    const token = (form._shaToken || 0) + 1;
    form._shaToken = token;

    updateUploadQuota(form, file);

    if (!file) {
      zone?.removeAttribute('data-has-file');
      if (selected) selected.hidden = true;
      if (shaState) {
        shaState.textContent = 'Idle';
        delete shaState.dataset.state;
      }
      if (shaEl) shaEl.textContent = defaultShaText;
      return;
    }

    const mime = file.type || 'application/octet-stream';
    const kind = fileKind(mime, file.name);
    zone?.setAttribute('data-has-file', 'true');
    if (selected) {
      selected.hidden = false;
      const icon = selected.querySelector('[data-selected-icon]');
      if (icon) icon.dataset.kind = kind;
      const nameEl = selected.querySelector('[data-selected-name]');
      if (nameEl) {
        nameEl.textContent = file.name;
        nameEl.title = file.name;
      }
      const typeEl = selected.querySelector('[data-selected-type]');
      if (typeEl) {
        typeEl.textContent = mime;
        typeEl.dataset.kind = kind;
      }
      const sizeEl = selected.querySelector('[data-selected-size]');
      if (sizeEl) sizeEl.textContent = bytes(file.size) + ' · ' + file.size.toLocaleString() + ' bytes';
    }

    if (!shaEl || !shaState) return;
    if (!globalThis.crypto?.subtle) {
      shaState.textContent = 'Unavailable';
      shaState.dataset.state = 'muted';
      shaEl.textContent = 'Requires HTTPS or localhost for client-side digest.';
      return;
    }
    if (file.size > maxHashBytes) {
      shaState.textContent = 'Large file';
      shaState.dataset.state = 'muted';
      shaEl.textContent = 'Skipped local preview above 128 MiB; verified on server.';
      return;
    }

    shaState.textContent = 'Hashing…';
    shaState.dataset.state = 'busy';
    shaEl.textContent = 'Computing SHA-256…';
    sha256Hex(file).then(
      hex => {
        if (form._shaToken !== token) return;
        shaState.textContent = 'Verified';
        shaState.dataset.state = 'ok';
        shaEl.textContent = hex;
      },
      () => {
        if (form._shaToken !== token) return;
        shaState.textContent = 'Unavailable';
        shaState.dataset.state = 'muted';
        shaEl.textContent = 'Unable to read file bytes locally.';
      }
    );
  }

  function clearReplaceSlot(form) {
    const slot = form?.querySelector('[data-replace-slot]');
    if (slot) {
      slot.hidden = true;
      slot.replaceChildren();
    }
  }

  class FileBrowser extends HTMLElement {
    static observedAttributes = ['data-revision'];
    mode = 'folders';
    sort = 'key';
    tab = 'details';
    expanded = new Set();
    selected = null;
    userClosed = false;
    query = '';
    type = '';

    constructor() {
      super();
      this.addEventListener('click', event => this.clickFile(event));
      this.addEventListener('input', event => {
        if (event.target.id === 'files-prefix-input' || event.target.id?.startsWith('files-key-input-')) {
          const limit = Number(event.target.getAttribute('maxlength') || 0);
          event.target.setCustomValidity(limit > 0 && new TextEncoder().encode(event.target.value).length > limit ? 'Use at most ' + limit + ' UTF-8 bytes.' : '');
        }
        if (event.target === this.search) {
          this.query = this.search.value;
          this.renderRows();
        }
      });
      this.addEventListener('change', event => {
        if (event.target.matches('[data-file-sort]')) this.sort = event.target.value;
        else if (event.target.matches('[data-file-type]')) this.type = event.target.value;
        else return;
        this.renderRows();
      });
    }

    connectedCallback() {
      this.schedule();
    }

    attributeChangedCallback() {
      this.schedule();
    }

    disconnectedCallback() {
      this.previewRequest?.abort();
    }

    schedule() {
      if (this.pending) return;
      this.pending = true;
      queueMicrotask(() => {
        this.pending = false;
        if (this.isConnected) this.load();
      });
    }

    load() {
      if (this.menu?.matches(':popover-open')) this.menu.hidePopover();
      this.search = this.querySelector('input[type=search]');
      this.body = this.querySelector('#objects-table tbody');
      this.inspector = this.querySelector('#file-inspector');
      this.menu = this.querySelector('#file-actions');
      const context = JSON.stringify([this.dataset.root, this.dataset.prefix, this.dataset.cursor]);
      if (this.context !== context || !this.body) {
        this.previewRequest?.abort();
        this.context = context;
        this.expanded.clear();
        this.selected = null;
        this.userClosed = false;
        this.query = '';
        this.type = '';
        this.tab = 'details';
        this.querySelector('.files-prefix-toggle')?.removeAttribute('open');
      }
      if (!this.body) return;
      if (this.search) this.search.value = this.query;
      const typeSelect = this.querySelector('[data-file-type]');
      if (typeSelect) typeSelect.value = this.type;
      this.files = Array.from(this.body.querySelectorAll('[data-object]'), row => {
        const info = JSON.parse(row.dataset.object);
        const mediaType = info.contentType.split(';', 1)[0].trim().toLowerCase();
        const urlButton = row.querySelector('[data-resolve-url]');
        if (urlButton && row.dataset.url) urlButton.dataset.copyValue = new URL(row.dataset.url, location.origin).href;
        return {
          row,
          info,
          mediaType,
          type: fileType(mediaType, info.key),
          text: [info.key, info.id, info.sha256, info.contentType].join(' ').toLowerCase(),
        };
      });
      if (!this.current()) {
        this.previewRequest?.abort();
        this.selected = null;
      }
      this.renderRows();
      const wide = (this.clientWidth || innerWidth) >= 866;
      if (!this.selected && !this.userClosed && wide && this.files.length > 0) {
        const first = this.files.find(file => !file.row.hidden);
        if (first) this.inspect(first, false);
      } else if (this.selected) {
        this.inspect(this.current(), false);
      }
    }

    current() {
      return this.files.find(file => file.info.id === this.selected);
    }

    folderRow(folder, depth) {
      const row = this.querySelector('[data-folder-template]').content.firstElementChild.cloneNode(true);
      const key = folder.info.key;
      const target = new URL(this.dataset.root, location.origin);
      target.searchParams.set('prefix', key);
      row.dataset.folder = key;
      row.style.setProperty('--depth', Math.min(depth, 4));
      row.querySelector('[data-name]').textContent = folder.name;
      const toggle = row.querySelector('[data-expand]');
      toggle.setAttribute('aria-expanded', this.expanded.has(key));
      toggle.setAttribute('aria-label', (this.expanded.has(key) ? 'Collapse ' : 'Expand ') + key);
      for (const link of row.querySelectorAll('a')) {
        link.href = target.pathname + target.search;
        link.setAttribute('aria-label', 'Open folder ' + key);
      }
      const copy = row.querySelector('[data-copy-value]');
      copy.dataset.copyValue = key;
      copy.setAttribute('aria-label', 'Copy prefix ' + key);
      const count = folder.children.length;
      for (const label of row.querySelectorAll('[data-count]')) {
        label.textContent = count + (count === 1 ? ' file' : ' files');
      }
      row.querySelector('.files-size').textContent = bytes(folder.info.sizeBytes);
      const dateCell = row.querySelector('.files-date');
      dateCell.textContent = utcStamp(folder.info.updatedAt);
      dateCell.title = new Date(folder.info.updatedAt).toISOString().slice(0, 19).replace('T', ' ') + ' UTC';
      if (this.dataset.partial) row.title = 'Totals on this page. Open the folder to browse its full prefix.';
      return row;
    }

    group(files, prefix, depth, compare) {
      const folders = new Map();
      const direct = [];
      for (const file of files) {
        const info = file.info;
        const end = info.key.indexOf('/', prefix.length);
        if (end === -1) {
          file.row.style.setProperty('--depth', Math.min(depth, 4));
          direct.push(file);
          continue;
        }
        const key = info.key.slice(0, end + 1);
        if (!folders.has(key)) {
          folders.set(key, { name: info.key.slice(prefix.length, end), children: [], info: { key, sizeBytes: 0, updatedAt: info.updatedAt } });
        }
        const folder = folders.get(key);
        folder.children.push(file);
        folder.info.sizeBytes += info.sizeBytes;
        if (info.updatedAt > folder.info.updatedAt) folder.info.updatedAt = info.updatedAt;
      }
      const rows = [];
      for (const folder of [...folders.values()].sort(compare)) {
        rows.push(this.folderRow(folder, depth));
        if (this.expanded.has(folder.info.key)) rows.push(...this.group(folder.children, folder.info.key, depth + 1, compare));
      }
      return rows.concat(direct.sort(compare).map(file => file.row));
    }

    renderRows() {
      const query = this.query.trim().toLowerCase();
      const matches = this.files.filter(file => (!this.type || file.type === this.type) && file.text.includes(query));
      const flat = this.mode === 'keys' || !!query;
      this.classList.toggle('files-flat', flat);
      const keyLabel = this.querySelector('[data-sort=key] span');
      if (keyLabel) keyLabel.textContent = flat ? 'Object key' : 'Name / Key';
      const sortSelect = this.querySelector('[data-file-sort]');
      if (sortSelect) sortSelect.value = this.sort;
      const field = this.sort.replace(/^-/, '');
      const descending = this.sort.startsWith('-');
      const compare = (a, b) => {
        const x = a.info[field], y = b.info[field];
        return (x === y ? 0 : x < y ? -1 : 1) * (descending ? -1 : 1);
      };
      for (const button of this.querySelectorAll('[data-mode]')) button.setAttribute('aria-pressed', button.dataset.mode === this.mode);
      for (const button of this.querySelectorAll('[data-sort]')) {
        button.parentElement.setAttribute('aria-sort', button.dataset.sort !== field ? 'none' : descending ? 'descending' : 'ascending');
      }
      const prefix = this.dataset.prefix || '';
      const root = prefix.slice(0, prefix.lastIndexOf('/') + 1);
      const rows = flat ? matches.sort(compare).map(file => file.row) : this.group(matches, root, 0, compare);
      const visible = new Set(rows);
      for (const row of this.body.querySelectorAll('[data-folder]')) row.remove();
      for (const file of this.files) {
        file.row.hidden = !visible.has(file.row);
        file.row.querySelector('[data-inspect]').setAttribute('aria-pressed', file.info.id === this.selected);
      }
      let next = this.body.firstElementChild;
      for (const row of rows) {
        if (row !== next) this.body.insertBefore(row, next);
        next = row.nextElementSibling;
      }
      if (this.inspector) this.inspector.hidden = !visible.has(this.current()?.row);
      const noResults = this.querySelector('.files-no-results');
      if (noResults) noResults.hidden = matches.length > 0;
      const status = this.querySelector('.files-summary [role=status]');
      if (status) {
        const count = matches.length;
        status.textContent =
          count + (count === 1 ? ' file' : ' files') + (this.dataset.partial ? ' on this page' : '') + ' · ' + bytes(matches.reduce((n, f) => n + f.info.sizeBytes, 0));
      }
    }

    openMenu(file, button) {
      this.menuFile = file;
      setActions(this.menu, file);
      this.menu.showPopover({ source: button });
      const rect = button.getBoundingClientRect();
      const height = this.menu.offsetHeight;
      this.menu.style.left = Math.max(8, rect.right - this.menu.offsetWidth) + 'px';
      this.menu.style.top = Math.max(8, rect.bottom + height < innerHeight ? rect.bottom : rect.top - height) + 'px';
      this.menu.querySelector('button').focus({ preventScroll: true });
    }

    clickFile(event) {
      if (!this.body) return;
      const button = event.target.closest('button, a');
      const row = event.target.closest('tr');
      const inMenu = this.menu?.contains(event.target);
      const file = inMenu ? this.menuFile : this.files.find(f => f.row === row);
      if (inMenu && button) this.menu.hidePopover();
      if (!button) {
        if (file) this.inspect(file);
        return;
      }
      const action = button.dataset;
      if (button.hasAttribute('data-file-menu')) return this.openMenu(file, button);
      if (button.hasAttribute('data-inspect')) return this.inspect(file);
      if (button.hasAttribute('data-file-delete')) return file.row.querySelector('form')?.requestSubmit();
      if (button.hasAttribute('data-file-replace')) {
        const input = document.getElementById(this.dataset.uploadDrawer)?.querySelector('[name=key]');
        if (input) {
          input.value = file.info.key;
          input.dispatchEvent(new Event('input', { bubbles: true }));
        }
        return;
      }
      if (button.hasAttribute('data-close-file')) return this.closeInspector();
      if (action.info) {
        this.tab = action.info;
        this.showTab(this.current());
        return;
      }
      if (action.mode) {
        this.mode = action.mode;
        const key = this.current()?.info.key;
        if (key) {
          for (let i = key.indexOf('/'); i >= 0; i = key.indexOf('/', i + 1)) this.expanded.add(key.slice(0, i + 1));
        }
      } else if (action.sort) {
        this.sort = this.sort === action.sort ? '-' + action.sort : action.sort;
      } else if (button.hasAttribute('data-expand')) {
        const key = row.dataset.folder;
        if (!this.expanded.delete(key)) this.expanded.add(key);
        this.renderRows();
        Array.from(this.body.querySelectorAll('[data-folder]')).find(r => r.dataset.folder === key)?.querySelector('button').focus({ preventScroll: true });
        return;
      } else if (button.hasAttribute('data-clear-files')) {
        this.search.value = this.query = '';
        this.querySelector('[data-file-type]').value = this.type = '';
        this.search.focus();
      } else return;
      this.renderRows();
    }

    closeInspector() {
      this.previewRequest?.abort();
      const button = this.current()?.row.querySelector('[data-inspect]');
      this.selected = null;
      this.userClosed = true;
      if (this.inspector) this.inspector.hidden = true;
      button?.setAttribute('aria-pressed', 'false');
      button?.focus();
    }

    inspect(file, focus = true) {
      if (!file || !this.inspector) return;
      if (focus) this.userClosed = false;
      const { info } = file;
      this.current()?.row.querySelector('[data-inspect]').setAttribute('aria-pressed', 'false');
      this.selected = info.id;
      file.row.querySelector('[data-inspect]').setAttribute('aria-pressed', 'true');
      const panel = this.inspector;
      panel.hidden = file.row.hidden;
      setActions(panel, file);
      const key = panel.querySelector('[data-key]');
      key.textContent = info.key;
      panel.querySelector('[data-id]').textContent = info.id;
      const sizeEl = panel.querySelector('[data-size]');
      if (sizeEl) sizeEl.textContent = bytes(info.sizeBytes);
      panel.querySelector('[data-bytes]').textContent = info.sizeBytes.toLocaleString() + ' bytes';
      panel.querySelector('[data-mime]').textContent = info.contentType;
      const etagEl = panel.querySelector('[data-etag]');
      if (etagEl) etagEl.textContent = '"' + info.sha256 + '"';
      panel.querySelector('[data-time]').textContent = new Date(info.updatedAt).toISOString().slice(0, 19).replace('T', ' ') + ' UTC';
      const sha = panel.querySelector('[data-sha]');
      sha.title = info.sha256;
      sha.textContent = info.sha256;
      this.showTab(file);
      const preview = panel.querySelector('.files-preview');
      const identity = info.id + ':' + info.sha256 + ':' + info.contentType;
      if (preview.dataset.identity !== identity || this.previewRequest?.signal.aborted) {
        this.previewRequest?.abort();
        this.previewRequest = new AbortController();
        preview.dataset.identity = identity;
        this.preview(file, this.previewRequest.signal);
      }
      if (focus) {
        key.focus({ preventScroll: true });
        file.row.scrollIntoView({ block: 'nearest' });
        panel.scrollIntoView({ block: 'nearest' });
      }
    }

    showTab(file) {
      if (!file || !this.inspector) return;
      const panel = this.inspector;
      for (const button of panel.querySelectorAll('[data-info]')) button.setAttribute('aria-pressed', button.dataset.info === this.tab);
      panel.querySelector('dl').hidden = this.tab !== 'details';
      panel.querySelector('.files-code').hidden = this.tab === 'details';
      panel.querySelector('.files-code .files-meta').hidden = this.tab !== 'curl';
      const snippet = panel.querySelector('pre#file-snippet');
      if (this.tab === 'json') snippet.textContent = JSON.stringify(file.info, null, 2);
      if (this.tab === 'curl') {
        const target = new URL(file.row.dataset.url, location.origin);
        target.pathname = target.pathname.replace(/^\/projects\/[^/]+\//, '/');
        const name = file.info.key.split('/').pop().replaceAll("'", "'\\''");
        snippet.textContent = [
          "curl --fail --silent --show-error '" + target.href.replaceAll("'", '%27') + "'",
          '  -H "Authorization: Bearer $TS_KEY"',
          "  --output '" + name + "'",
        ].join(' ' + String.fromCharCode(92) + '\n');
      }
    }

    async preview(file, signal) {
      const { info, row, mediaType } = file;
      const preview = this.inspector.querySelector('.files-preview');
      const img = preview.querySelector('img');
      const text = preview.querySelector('pre');
      const status = preview.querySelector('[role=status]');
      img.hidden = text.hidden = true;
      img.removeAttribute('src');
      status.textContent = 'Preview unavailable';
      if (!info.sizeBytes) {
        status.textContent = 'Empty file';
      } else if (/^image\/(png|jpeg|webp|gif|avif|svg\+xml)$/.test(mediaType) && info.sizeBytes <= 5 * 1024 * 1024) {
        status.textContent = 'Loading preview…';
        img.onload = () => {
          if (signal.aborted) return;
          status.textContent = '';
          img.hidden = false;
        };
        img.onerror = () => { if (!signal.aborted) status.textContent = 'Preview unavailable'; };
        img.alt = info.key;
        img.src = row.dataset.download + '?disposition=inline';
      } else if (/^(text\/|application\/(json|xml|javascript))/.test(mediaType)) {
        status.textContent = 'Loading preview…';
        try {
          const response = await fetch(row.dataset.download, { headers: { Range: 'bytes=0-4095' }, signal });
          if (response.status === 206 || (response.ok && info.sizeBytes <= 4096)) {
            const value = await response.text();
            if (signal.aborted) return;
            if (value.includes(String.fromCharCode(0))) {
              status.textContent = 'Preview unavailable';
              return;
            }
            status.textContent = '';
            text.textContent = value + (info.sizeBytes > 4096 ? '…' : '');
            text.hidden = false;
          } else status.textContent = 'Preview unavailable';
        } catch {
          if (!signal.aborted) status.textContent = 'Preview unavailable';
        }
      }
    }
  }

  customElements.define('ts-file-browser', FileBrowser);

  document.addEventListener('change', event => {
    const input = event.target;
    if (!input || input.type !== 'file') return;
    if (!input.closest('.ts-files-dropzone')) return;
    updateUploadDialog(input.form, input.files?.[0] || null);
  });

  document.addEventListener('click', event => {
    const clearButton = event.target.closest('[data-upload-clear]');
    if (!clearButton) return;
    const form = clearButton.closest('form');
    const input = form?.querySelector('.ts-files-dropzone input[type="file"]');
    if (!input) return;
    input.value = '';
    input.setCustomValidity('');
    clearReplaceSlot(form);
    input.dispatchEvent(new Event('change', { bubbles: true }));
    input.focus();
  });

  document.addEventListener('reset', event => {
    const form = event.target;
    if (!form?.matches?.('form') || !form.querySelector('.ts-files-dropzone')) return;
    clearReplaceSlot(form);
    updateUploadDialog(form, null);
  });

  document.addEventListener('dragover', event => {
    if (!event.dataTransfer?.types.includes('Files')) return;
    const zone = event.target.closest('.ts-files-dropzone, .files-empty-dropzone');
    if (zone) zone.setAttribute('data-drop-active', 'true');
  });

  document.addEventListener('dragleave', event => {
    const zone = event.target.closest('[data-drop-active]');
    if (zone && !zone.contains(event.relatedTarget)) zone.removeAttribute('data-drop-active');
  });

  function clearDropActive() {
    for (const zone of document.querySelectorAll('[data-drop-active]')) zone.removeAttribute('data-drop-active');
  }

  document.addEventListener('drop', clearDropActive);
  document.addEventListener('dragend', clearDropActive);

  document.addEventListener('paste', event => {
    const dialog = document.querySelector('dialog.ts-slideover[open]');
    const zone = dialog?.querySelector('.ts-files-dropzone');
    if (!zone) return;
    const data = event.clipboardData;
    if (!data) return;
    let file = data.files && data.files.length > 0 ? data.files[0] : null;
    if (!file && data.items) {
      for (const item of data.items) {
        if (item.kind === 'file') {
          file = item.getAsFile();
          if (file) break;
        }
      }
    }
    if (!file) return;
    const input = zone.querySelector('input[type="file"]');
    if (!input) return;
    event.preventDefault();
    const namedFile = file.name
      ? file
      : new File([file], 'pasted-' + Date.now() + '.' + fallbackExtension(file.type), { type: file.type || 'application/octet-stream' });
    try {
      const transfer = new DataTransfer();
      transfer.items.add(namedFile);
      input.files = transfer.files;
    } catch {
      return;
    }
    clearReplaceSlot(input.form);
    input.dispatchEvent(new Event('change', { bubbles: true }));
    zone.setAttribute('data-pasted', 'true');
    setTimeout(() => zone.removeAttribute('data-pasted'), 700);
  });

  document.addEventListener('keydown', event => {
    if (event.key !== '/' && event.key !== 'Escape') return;
    const browser = document.querySelector('ts-file-browser');
    if (!browser?.search || event.defaultPrevented || event.ctrlKey || event.metaKey || event.altKey ||
        event.target.closest('input, select, textarea, [contenteditable]') || document.querySelector('dialog[open], [popover]:popover-open') ||
        Array.from(document.querySelectorAll('[aria-modal=true]')).some(el => el.getClientRects().length)) return;
    if (event.key === '/') {
      event.preventDefault();
      browser.search.focus();
    } else if (event.key === 'Escape' && browser.inspector && !browser.inspector.hidden) browser.closeInspector();
  });
})();
