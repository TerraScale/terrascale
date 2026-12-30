import { autoUpdateScript, type GuestRequest, html, joinHtml, raw, type JsonObject, type SafeHtml } from "@terrascale/guest";

export interface ChatMessage extends JsonObject {
  readonly role: "user" | "assistant";
  readonly content: string;
  readonly createdAt: string;
}

export function layout(request: GuestRequest, appName: string, body: SafeHtml): SafeHtml {
  return html`<!doctype html><html lang="en"><head>${autoUpdateScript(request)}<meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><meta name="color-scheme" content="light dark"><title>${appName} · AI Workspace</title><link rel="stylesheet" href="/assets/styles.css"></head><body><header class="top"><div class="wrap nav"><a class="brand" href="/"><span class="mark" aria-hidden="true"></span><span>${appName}</span></a><form method="post" action="/clear"><button class="link-btn" type="submit">Clear chat</button></form></div></header><main class="wrap shell">${body}</main><footer class="wrap foot"><span>Private workspace</span><a class="link" href="/health">Health</a></footer><script src="/assets/app.js" defer></script></body></html>`;
}

export function renderWorkspace(
  request: GuestRequest,
  appName: string,
  messages: readonly ChatMessage[],
  notice: string | null,
): SafeHtml {
  const banner = notice
    ? html`<div class="notice err" role="alert">${notice}</div>`
    : html``;

  const thread = messages.length === 0
    ? html`<section class="welcome">
        <span class="eyebrow">AI workspace</span>
        <h1>Ask ${appName} anything</h1>
        <p class="lead">Draft updates, summarize notes, and keep your team's conversation history in one place.</p>
        <div class="starters">
          <button type="button" class="starter" data-prompt="Draft a three-bullet launch announcement for our beta users.">Draft launch announcement</button>
          <button type="button" class="starter" data-prompt="List five onboarding questions we should ask new founders.">Onboarding questions</button>
          <button type="button" class="starter" data-prompt="Summarize our privacy posture in plain language.">Privacy summary</button>
        </div>
      </section>`
    : html`<section class="thread" aria-label="Conversation">
        ${joinHtml(
          messages.map(
            (m) => html`<article class="msg ${m.role === "user" ? "user" : "assistant"}">
              <div class="role">${m.role === "user" ? "You" : "Assistant"}</div>
              <div class="bubble">${m.content.includes("\n") ? joinHtml(m.content.split("\n").map((line, i) => (i === 0 ? html`${line}` : html`${raw("<br>")}${line}`))) : m.content}</div>
            </article>`,
          ),
        )}
      </section>`;

  return layout(
    request,
    appName,
    html`${banner}${thread}
    <form class="composer card" id="ask-form" method="post" action="/ask">
      <label class="sr-only" for="prompt">Message</label>
      <textarea id="prompt" name="prompt" rows="2" required maxlength="2000" placeholder="Ask a question or paste notes to summarize..."></textarea>
      <div class="composer-bar">
        <span class="hint">Shift+Enter for new line</span>
        <button class="btn primary" type="submit">Send</button>
      </div>
    </form>`,
  );
}
