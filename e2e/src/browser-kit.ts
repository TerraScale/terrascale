import { fail } from "./assert.ts";
import type { Browser } from "./cdp.ts";

export type Journey = {
  readonly browser: Browser;
  readonly base: string;
  readonly email: string;
  readonly name: string;
  password: string;
  projectId: string;
};

export const js = (value: string): string => JSON.stringify(value);

export const textOf = (selector: string): string => `(document.querySelector(${js(selector)})?.textContent ?? "").replace(/\\s+/g, " ").trim()`;

export const exists = (selector: string): string => `document.querySelector(${js(selector)}) !== null`;

export const livePill = textOf(".workspace-header .live-pill > span:last-child");

export async function until(j: Journey, condition: string, label: string, timeoutMs = 15_000): Promise<void> {
  const probe = `(() => { const alert = document.querySelector("#ts-toast [role=alert]"); if (alert !== null) { return "alert: " + alert.textContent.replace(/\\s+/g, " ").trim(); } return (${condition}) ? "ok" : false; })()`;
  const outcome = await j.browser.waitFor<string>(probe, timeoutMs, label);
  if (outcome !== "ok") {
    fail(`${label}: console showed an error toast (${outcome})`);
  }
}

export async function navigate(j: Journey, path: string, ready: string): Promise<void> {
  await j.browser.goto(`${j.base}${path}`);
  await until(j, ready, `GET ${path} renders`);
}

export async function openTab(j: Journey, key: string, ready: string): Promise<void> {
  await j.browser.click(`#ts-sidebar a.nav-item[data-tab=${js(key)}]`);
  await j.browser.waitFor(`location.pathname === ${js(`/app/${key}`)} && document.readyState === "complete"`, 15_000, `navigate to /app/${key}`);
  await until(j, ready, `tab ${key} renders`);
  await until(j, `${livePill} === "Live"`, `tab ${key} live pill reaches Live`);
}

export async function submitIn(j: Journey, formSelector: string, fields: Readonly<Record<string, string>>): Promise<void> {
  for (const [name, value] of Object.entries(fields)) {
    await j.browser.fill(`${formSelector} [name=${js(name)}]`, value);
  }
  await j.browser.click(`${formSelector} [type=submit]`);
}

export async function dismissReveal(j: Journey): Promise<string> {
  await until(j, exists("#ts-secret-reveal [data-secret-value]"), "secret reveal banner appears");
  const secret = await j.browser.evalJs<string>(`${textOf("#ts-secret-reveal [data-secret-value]")}`);
  await j.browser.click("#ts-secret-reveal .modal-footer .btn-primary");
  await until(j, `!(${exists("#ts-secret-reveal")})`, "secret reveal banner closes");
  return secret;
}

export function lastDialog(j: Journey, label: string): string {
  const dialog = j.browser.dialogs.at(-1);
  if (dialog === undefined) {
    fail(`${label}: expected a confirm() dialog but none opened`);
  }
  return dialog.message;
}
