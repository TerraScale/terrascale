import { ok } from "../assert.ts";
import type { Context } from "../context.ts";
import { expectStatus } from "../http.ts";
import type { Step } from "../runner.ts";

const htmlRoutes = ["/", "/login", "/register", "/app"] as const;

export async function webuiPhase(ctx: Context, step: Step): Promise<void> {
  const { http } = ctx;

  for (const route of htmlRoutes) {
    await step(`GET ${route} serves HTML`, async () => {
      const res = await http.get(route);
      expectStatus(res, 200, `GET ${route}`);
      const contentType = res.headers.get("content-type") ?? "";
      ok(contentType.includes("text/html"), `GET ${route} content-type must be text/html but was ${contentType}`);
      ok(/<html[\s>]/i.test(res.text), `GET ${route} body must contain an <html> document`);
    });
  }

  await step("GET /assets/logo.svg serves the SVG logo", async () => {
    const res = await http.get("/assets/logo.svg");
    expectStatus(res, 200, "GET /assets/logo.svg");
    const contentType = res.headers.get("content-type") ?? "";
    ok(contentType.startsWith("image/svg+xml"), `logo content-type must be image/svg+xml but was ${contentType}`);
    ok(res.text.includes("<svg"), "logo body must contain <svg");
  });
}
