using System.Text;

namespace TerraScale.Dashboard.Runtime;

public static class DatastarLiveListScript
{
    private const string Helper = """
        window.tsLiveList = {
          fields: '[data-live-hold] textarea, [data-live-hold] input:not([type=hidden]):not([type=radio]):not([type=checkbox])',
          unsaved(row) {
            if (row.querySelector('[data-live-hold] [data-live-unsaved]')) { return true; }
            for (const field of row.querySelectorAll(this.fields)) { if (field.value !== field.defaultValue) { return true; } }
            return false;
          },
          hold(list, row) {
            if (row.hasAttribute('data-live-gone')) { return; }
            row.setAttribute('data-live-gone', '');
            const note = document.createElement('div');
            note.className = 'alert alert-warn';
            note.setAttribute('role', 'status');
            note.setAttribute('data-live-gone-note', '');
            note.textContent = list.getAttribute('data-live-gone-note') || '';
            row.prepend(note);
          },
          release(row) {
            row.removeAttribute('data-live-gone');
            const note = row.querySelector(':scope > [data-live-gone-note]');
            if (note) { note.remove(); }
          },
          settle(rowId) {
            const row = document.getElementById(rowId);
            if (row && row.hasAttribute('data-live-gone') && !this.unsaved(row)) { row.remove(); }
          },
          kept(pos, pin) {
            const p = pos.map((v, i) => pin >= 0 && i !== pin && (i < pin ? v > pos[pin] : v < pos[pin]) ? -1 : v);
            const tails = [];
            const prev = [];
            for (let i = 0; i < p.length; i++) {
              if (p[i] < 0) { continue; }
              let lo = 0;
              let hi = tails.length;
              while (lo < hi) { const mid = (lo + hi) >> 1; if (p[tails[mid]] < p[i]) { lo = mid + 1; } else { hi = mid; } }
              prev[i] = lo > 0 ? tails[lo - 1] : -1;
              tails[lo] = i;
            }
            const keep = new Set();
            for (let k = tails.length ? tails[tails.length - 1] : -1; k >= 0; k = prev[k]) { keep.add(k); }
            return keep;
          },
          sync(listId, ids) {
            const list = document.getElementById(listId);
            if (!list) { return; }
            const rows = new Map();
            for (const row of list.querySelectorAll(':scope > [data-live-row]')) { rows.set(row.id, row); }
            const incoming = document.getElementById(listId + '-incoming');
            for (const staged of incoming ? [...incoming.children] : []) {
              const current = rows.get(staged.id);
              if (!current) { rows.set(staged.id, staged); continue; }
              const view = current.querySelector(':scope > [data-live-view]');
              const next = staged.querySelector(':scope > [data-live-view]');
              if (view && next) { view.replaceWith(next); }
              this.release(current);
              staged.remove();
            }
            const wanted = new Set(ids);
            for (const [id, row] of rows) {
              if (wanted.has(id)) { continue; }
              rows.delete(id);
              if (row.parentElement === list && this.unsaved(row)) { this.hold(list, row); } else { row.remove(); }
            }
            const seq = ids.filter(id => rows.has(id)).map(id => rows.get(id));
            const index = new Map([...list.children].map((child, i) => [child, i]));
            const pos = seq.map(row => index.has(row) ? index.get(row) : -1);
            const active = document.activeElement;
            const keep = this.kept(pos, active ? seq.findIndex(row => row.contains(active)) : -1);
            for (let i = seq.length - 1; i >= 0; i--) {
              if (keep.has(i)) { continue; }
              const before = i + 1 < seq.length ? seq[i + 1] : null;
              if (list.moveBefore) { list.moveBefore(seq[i], before); } else { list.insertBefore(seq[i], before); }
            }
            const empty = list.querySelector(':scope > [data-live-empty]');
            if (empty) { empty.hidden = seq.length > 0 || list.querySelector(':scope > [data-live-gone]') !== null; }
          }
        };
        """;

    private static readonly string Definition = string.Join(' ', Helper.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));

    public static string IncomingId(string listId) => $"{listId}-incoming";

    public static string Sync(string listId, IEnumerable<string> rowIds, bool define)
    {
        ArgumentNullException.ThrowIfNull(rowIds);
        var script = new StringBuilder();
        if (define)
        {
            script.Append(Definition).Append(' ');
        }

        script.Append("window.tsLiveList.sync(").Append(DashboardJson.JsString(listId)).Append(", [");
        var first = true;
        foreach (var id in rowIds)
        {
            script.Append(first ? string.Empty : ",").Append(DashboardJson.JsString(id));
            first = false;
        }

        return script.Append("]);").ToString();
    }

    public static string Settle(string rowId) =>
        $"window.tsLiveList && window.tsLiveList.settle({DashboardJson.JsString(rowId)});";
}
