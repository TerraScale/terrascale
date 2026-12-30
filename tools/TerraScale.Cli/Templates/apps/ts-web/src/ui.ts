import { autoUpdateScript, type GuestRequest, html, joinHtml, type JsonObject, type SafeHtml } from "@terrascale/guest";

export interface Bookmark extends JsonObject {
  readonly title: string;
  readonly url: string;
  readonly tag: string;
  readonly note: string;
}

export interface BookmarkView extends Bookmark {
  readonly id: string;
  readonly host: string;
}

export function layout(request: GuestRequest, appName: string, body: SafeHtml): SafeHtml {
  return html`<!doctype html><html lang="en"><head>${autoUpdateScript(request)}<meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><meta name="color-scheme" content="light dark"><title>${appName} · Shelf</title><link rel="stylesheet" href="/assets/styles.css"></head><body><header class="top"><div class="wrap nav"><a class="brand" href="/"><span class="mark" aria-hidden="true"></span><span>${appName}</span></a><a class="link" href="/api/bookmarks">JSON API</a></div></header><main class="wrap">${body}</main><footer class="wrap foot"><span>Built on TerraScale · TypeScript WebAssembly</span><a class="link" href="/health">Health</a></footer></body></html>`;
}

export function renderShelf(
  request: GuestRequest,
  appName: string,
  items: readonly BookmarkView[],
  query: string,
  tags: readonly string[],
  activeTag: string,
  notice: { readonly kind: "ok" | "err"; readonly text: string } | null,
): SafeHtml {
  const banner = notice
    ? html`<div class="notice ${notice.kind}" role="${notice.kind === "err" ? "alert" : "status"}">${notice.text}</div>`
    : html``;

  const tagChips = joinHtml([
    html`<a class="chip${activeTag ? "" : " active"}" href="/">All</a>`,
    ...tags.map(
      (tag) =>
        html`<a class="chip${activeTag === tag ? " active" : ""}" href="/?tag=${encodeURIComponent(tag)}">${tag}</a>`,
    ),
  ]);

  const cards = items.length === 0
    ? html`<div class="card empty"><h2>No links saved</h2><p class="muted">Add your first link or adjust your search filter.</p></div>`
    : html`<div class="cards">${joinHtml(
        items.map(
          (item) => html`<article class="card bm">
            <div class="bm-head">
              <span class="pill">${item.tag}</span>
              <form method="post" action="/bookmarks/delete">
                <input type="hidden" name="id" value="${item.id}">
                <button class="icon-btn" type="submit" aria-label="Delete ${item.title}">Remove</button>
              </form>
            </div>
            <h3><a href="${item.url}" target="_blank" rel="noopener noreferrer">${item.title}</a></h3>
            <p class="host">${item.host}</p>
            ${item.note ? html`<p class="muted">${item.note}</p>` : html``}
          </article>`,
        ),
      )}</div>`;

  return layout(
    request,
    appName,
    html`${banner}
    <section class="intro">
      <div>
        <h1>Team shelf</h1>
        <p class="lead">Save specs, references, and launch links in one fast searchable workspace.</p>
      </div>
      <form class="search" method="get" action="/">
        <input name="q" type="search" value="${query}" placeholder="Search links..." aria-label="Search links">
        <button class="btn" type="submit">Search</button>
      </form>
    </section>
    <div class="chips" aria-label="Filter by tag">${tagChips}</div>
    <section class="grid">
      <form class="card form" method="post" action="/bookmarks">
        <h2>Save a link</h2>
        <label>Title<input name="title" type="text" required minlength="2" maxlength="90" placeholder="ABI v2 Reference"></label>
        <label>URL<input name="url" type="url" required maxlength="500" placeholder="https://terrascale.tech/docs"></label>
        <label>Tag<input name="tag" type="text" maxlength="24" placeholder="docs"></label>
        <label><span>Note <span class="opt">Optional</span></span><textarea name="note" rows="3" maxlength="280" placeholder="Why this link matters"></textarea></label>
        <button class="btn primary" type="submit">Add to shelf</button>
      </form>
      <div class="shelf-col">${cards}</div>
    </section>`,
  );
}
