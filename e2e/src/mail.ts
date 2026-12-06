import fs from "node:fs";
import path from "node:path";
import { fail, obj, str } from "./assert.ts";

export type CapturedMail = {
  readonly file: string;
  readonly to: string;
  readonly subject: string;
  readonly text: string;
  readonly html: string;
};

const delay = (ms: number): Promise<void> => new Promise((resolve) => setTimeout(resolve, ms));

const read = (dir: string, file: string): CapturedMail => {
  const body = obj(JSON.parse(fs.readFileSync(path.join(dir, file), "utf8")), `captured mail ${file}`);
  str(body["sentAt"], `${file}.sentAt`);
  return {
    file,
    to: str(body["to"], `${file}.to`),
    subject: str(body["subject"], `${file}.subject`),
    text: str(body["text"], `${file}.text`),
    html: str(body["html"], `${file}.html`),
  };
};

export async function waitForMail(dir: string, to: string, subject: string, seen: Set<string>, timeoutMs = 5_000): Promise<CapturedMail> {
  const deadline = Date.now() + timeoutMs;
  while (Date.now() < deadline) {
    const files = fs.readdirSync(dir).filter((file) => file.endsWith(".json") && !seen.has(file)).sort();
    for (const file of files) {
      const mail = read(dir, file);
      if (mail.to === to && mail.subject.includes(subject)) {
        seen.add(file);
        return mail;
      }
    }
    await delay(25);
  }
  fail(`no captured email to ${to} with subject containing "${subject}" within ${timeoutMs}ms`);
}

export function linkToken(mail: CapturedMail, route: string): string {
  const match = new RegExp(`${route}\\?token=([A-Za-z0-9_-]{43})`).exec(mail.text);
  if (match?.[1] === undefined) {
    fail(`${mail.subject}: text body has no ${route}?token= link`);
  }
  if (!mail.html.includes(`${route}?token=${match[1]}`)) {
    fail(`${mail.subject}: html body is missing the ${route} link`);
  }
  return match[1];
}
