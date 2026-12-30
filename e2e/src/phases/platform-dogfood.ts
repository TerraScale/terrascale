import { randomUUID } from "node:crypto";
import { arr, equal, fail, isObject, obj, ok, str, type JsonObject } from "../assert.ts";
import type { Context } from "../context.ts";
import { expectJson, expectStatus } from "../http.ts";
import { linkToken, waitForMail } from "../mail.ts";
import type { Step } from "../runner.ts";
import { invoiceEvent, postStripe } from "./files-billing.ts";
import { projectPlanChoiceStep } from "./project-plan-choice.ts";
import { projectPlanProStep } from "./project-plan-pro.ts";
import { PLATFORM_OWNER_EMAIL } from "../server.ts";

const projectId = "00000000000000000000000001";
const databaseId = "00000000000000000000000002";
const project = `/projects/${projectId}`;
const system = `${project}/databases/system`;
const coreCollections = ["users", "sessions", "projects", "databases", "api_keys", "api_key_ledger", "mail_outbox", "audit_logs", "plans", "auth_features", "auth_pages", "project_plan_overrides"];

const delay = (ms: number): Promise<void> => new Promise((resolve) => setTimeout(resolve, ms));

const items = (body: JsonObject, label: string): JsonObject[] =>
  arr(body["items"], `${label}.items`).map((item, i) => obj(item, `${label}.items[${i}]`));

const eq = (field: string, value: string): JsonObject => ({ where: { op: "Eq", field, value } });

export async function platformDogfoodPhase(ctx: Context, step: Step): Promise<void> {
  const { http } = ctx;
  const password = "platform-owner-password-1234";
  let token = "";
  let ownerUserId = "";
  let initialSystemCollections: string[] = [];

  const projectIds = async (label: string): Promise<string[]> =>
    items(expectJson(await http.get("/projects", { token }), 200, label), label).map((p) => str(p["id"], `${label}.id`));

  await step("startup provisions a passwordless owner of terrascale/system and console auth", async () => {
    const email = PLATFORM_OWNER_EMAIL;
    expectStatus(await http.post("/auth/register", { email, password, name: "Platform Owner" }), 409, "owner already registered");
    expectStatus(await http.post("/auth/login", { email, password }), 401, "no bootstrap password");
    expectStatus(await http.post("/auth/login/magic", { email }), 202, "request owner magic link");
    const mail = await waitForMail(ctx.mailDir, email, "Sign in to TerraScale", new Set<string>());
    const signedIn = expectJson(await http.post("/auth/login/magic/verify", { token: linkToken(mail, "/login/magic") }), 200, "owner magic link");
    token = str(signedIn["token"], "platform owner token");
    const owner = obj(signedIn["user"], "platform owner user");
    ownerUserId = str(owner["id"], "platform owner id");
    ctx.platformOwner = { token, userId: ownerUserId };
    equal(owner["emailVerified"], true, "verified platform owner");
    const listed = items(expectJson(await http.get("/projects", { token }), 200, "GET /projects verified"), "projects");
    const platform = obj(listed.find((p) => p["id"] === projectId), "platform project entry");
    equal(platform["ownerId"], ownerUserId, "platform project owner");
    equal([platform["name"], platform["isPlatform"]], ["terrascale", true], "platform project name and flag");
    const dbs = items(expectJson(await http.get(`${project}/databases`, { token }), 200, "GET platform databases"), "databases");
    const db = obj(dbs.find((d) => d["id"] === databaseId), "system database entry");
    equal([db["name"], db["isPlatform"]], ["system", true], "system database name and flag");
    const names = items(expectJson(await http.get(`${system}/collections`, { token }), 200, "GET system collections"), "collections").map((c) => str(c["name"], "collection.name"));
    initialSystemCollections = names;
    for (const name of coreCollections) {
      ok(names.includes(name), `terrascale/system must expose ${name}`);
    }
  });

  await step("Auth gates enforce platform defaults, account overrides and customer project isolation", async () => {
    const gate = `${project}/auth/features/create-projects`;
    const session = await ctx.ensureSession();
    const { a } = await ctx.ensureProjects();
    const key = await ctx.ensureApiKey();
    const customerGate = `/projects/${a.id}/auth/features/create-projects`;
    const customer = { token: session.token };
    const read = { token: key.secret };
    const attempts = await Promise.all([true, true].map(enabled => http.send("PUT", customerGate, { ...customer, json: { enabled, createOnly: true } })));
    equal(attempts.map(response => response.status).sort(), [204, 409], "only one concurrent gate creation succeeds");
    expectStatus(await http.send("PUT", customerGate, { ...read, json: { enabled: false } }), 403, "keys cannot manage gates");
    expectStatus(await http.send("PUT", customerGate, { ...customer, json: { tenantId: "org:1", enabled: false } }), 204, "customer override");
    equal(expectJson(await http.get(`${customerGate}?tenantId=org%3A1`, read), 200, "customer evaluation")["enabled"], false, "disabled tenant");
    equal(expectJson(await http.get(`${customerGate}?tenantId=org2`, read), 200, "customer fallback")["enabled"], true, "other tenant");
    expectStatus(await http.delete(`${customerGate}?tenantId=`, customer), 400, "empty tenant cannot remove entire gate");
    expectStatus(await http.send("PUT", gate, { token, json: { enabled: false } }), 204, "platform default");
    const checkout = `${project}/auth/features/checkout`;
    expectStatus(await http.send("PUT", checkout, { token, json: { enabled: false } }), 204, "disable checkout");
    equal(expectJson(await http.post("/billing/checkout", { planSlug: "pro" }, customer), 403, "disabled checkout")["code"], "feature_disabled", "block before Stripe");
    expectStatus(await http.delete(checkout, { token }), 204, "restore checkout");
    const create = () => http.post("/projects", { name: "gatecheck" }, customer);
    equal(expectJson(await create(), 403, "gated project")["code"], "feature_disabled", "platform default wins over customer gate");
    expectStatus(await http.send("PUT", gate, { token, json: { tenantId: session.userId, enabled: true } }), 204, "allow one account");
    const created = expectJson(await create(), 201, "allowed project");
    expectStatus(await http.delete(`/projects/${str(created["id"], "allowed id")}`, customer), 200, "delete allowed project");
    expectStatus(await http.delete(`${gate}?tenantId=${session.userId}`, { token }), 204, "restore inheritance");
    expectStatus(await create(), 403, "account inherits disabled default");
    expectStatus(await http.delete(gate, { token }), 204, "restore normal provisioning");
    expectStatus(await http.delete(customerGate, customer), 204, "remove customer gate");
    equal(expectJson(await http.get(`${customerGate}?tenantId=org%3A1`, read), 200, "removed override")["source"], "missing", "no stale override");
  });

  await step("console create-project panel submits for the platform owner and ordinary owners and explains refusals", async () => {
    const session = await ctx.ensureSession();
    const { a } = await ctx.ensureProjects();
    const gate = `${project}/auth/features/create-projects`;
    const decode = (html: string): string => html.replaceAll("&quot;", '"').replaceAll("&#x27;", "'").replaceAll("&amp;", "&");
    const consoleFor = (sessionToken: string, activeProject: string) => {
      const headers = { cookie: `ts_session=${sessionToken}`, "datastar-request": "true", origin: http.baseUrl };
      return {
        tab: async () => {
          const response = await http.get(`/app/_/tabs/projects?projectId=${activeProject}`, { headers });
          expectStatus(response, 200, "projects tab");
          return decode(response.text);
        },
        create: (name: string) => http.form(`/app/_/projects/create?projectId=${activeProject}`, { name }, { headers }),
      };
    };
    const assertSubmittable = (html: string, label: string) => {
      const bound = [...html.matchAll(/data-attr:disabled="\$(_busy[0-9a-f]+)"/g)].map((match) => match[1] ?? "");
      ok(bound.length > 0 && html.includes('id="projects-create"'), `${label}: the Create project panel renders`);
      for (const signal of new Set(bound)) {
        ok(html.includes(`"${signal}":false`) || html.includes(`data-indicator="${signal}"`), `${label}: submit button signal ${signal} starts false so the button is enabled`);
      }
    };
    const owned = async (sessionToken: string) => items(expectJson(await http.get("/projects", { token: sessionToken }), 200, "GET /projects"), "projects");
    const owner = consoleFor(token, projectId);
    const customer = consoleFor(session.token, a.id);
    assertSubmittable(await owner.tab(), "platform owner");
    assertSubmittable(await customer.tab(), "ordinary owner");

    let ownerProject: JsonObject | undefined;
    expectStatus(await http.send("PUT", gate, { token, json: { enabled: false } }), 204, "turn create-projects off for everyone");
    try {
      const refused = await customer.create("console_refused");
      expectStatus(refused, 200, "console create refused");
      ok(refused.text.includes("Creating new projects is turned off for your account"), `ordinary owner is told why: ${refused.text.slice(0, 300)}`);
      ok(!(await owned(session.token)).some((p) => p["name"] === "console_refused"), "refused console create made no project");
      const ownerCreated = await owner.create("console_owner");
      expectStatus(ownerCreated, 200, "owner console create");
      ownerProject = (await owned(token)).find((p) => p["name"] === "console_owner");
      ok(ownerProject !== undefined && ownerCreated.text.includes(str(ownerProject["id"], "owner console project id")), `platform owner creates through the console despite the gate: ${ownerCreated.text.slice(0, 300)}`);
    } finally {
      expectStatus(await http.delete(gate, { token }), 204, "restore create-projects");
    }

    const customerCreated = await customer.create("console_customer");
    expectStatus(customerCreated, 200, "customer console create");
    const customerProject = (await owned(session.token)).find((p) => p["name"] === "console_customer");
    ok(customerProject !== undefined && customerCreated.text.includes(str(customerProject["id"], "customer console project id")), `ordinary owner still creates through the console: ${customerCreated.text.slice(0, 300)}`);
    ok(!(await owned(token)).some((p) => p["name"] === "console_customer"), "the owner does not see the customer's new project");
    ok(!(await owned(session.token)).some((p) => p["name"] === "console_owner"), "the customer does not see the owner's new project");
    expectStatus(await http.delete(`/projects/${str(customerProject?.["id"], "customer project id")}`, { token: session.token }), 200, "delete customer console project");
    expectStatus(await http.delete(`/projects/${str(ownerProject?.["id"], "owner project id")}`, { token }), 200, "delete owner console project");
  });

  await step("console login runs on the platform project's hosted sign-in settings", async () => {
    const page = `${project}/auth/page`;
    const heading = `Welcome back e2e ${randomUUID().slice(0, 8)}`;
    const cookie = `ts_session=${token}`;
    ok((await http.get("/app/billing", { headers: { cookie } })).text.includes("/app/signin"), "the platform owner can open Console sign-in");
    const tab = await http.get("/app/_/tabs/signin", { headers: { cookie, "datastar-request": "true" } });
    ok(tab.text.includes("Console sign-in") && tab.text.includes('name="heading"'), "Console sign-in renders the platform login page editor");
    const saved = await http.form("/app/_/signin/login-page/save?section=page", { heading, accent: "blue", theme: "dark", layout: "centered" }, { headers: { cookie, origin: http.baseUrl, "datastar-request": "true" } });
    ok(saved.text.includes("Login page saved"), `console save: ${saved.text.slice(0, 300)}`);
    const current = expectJson(await http.get(page), 200, "GET platform login page");
    equal(obj(current["branding"], "platform branding")["heading"], heading, "console saved the platform heading");
    const methods = { ...obj(current["methods"], "platform methods"), emailCode: false };
    equal(expectJson(await http.send("PUT", page, { token, json: { branding: current["branding"], methods } }), 200, "PUT platform login page")["customized"], true, "customized");
    const login = (await http.get("/login")).text;
    ok(login.includes(heading) && login.includes('id="auth-email"') && !login.includes('id="auth-with-code"'), "console /login is the hosted page with the saved heading and methods");
    equal(expectJson(await http.post("/auth/login/code", { email: PLATFORM_OWNER_EMAIL }), 403, "disabled email code")["code"], "sign_in_method_disabled", "email code blocked");
    const session = await ctx.ensureSession();
    const { a } = await ctx.ensureProjects();
    const customerPage = `/projects/${a.id}/auth/page`;
    const customer = expectJson(await http.get(customerPage), 200, "GET customer login page");
    const customerMethods = { ...obj(customer["methods"], "customer methods"), emailCode: true };
    equal(expectJson(await http.send("PUT", customerPage, { token: session.token, json: { branding: customer["branding"], methods: customerMethods } }), 400, "customer email code")["code"], "validation_error", "customer methods are password only");
    expectStatus(await http.delete(page, { token }), 200, "reset platform login page");
    ok(!(await http.get("/login")).text.includes(heading), "reset restores the default heading");
  });

  await step("a paid invoice queues one fiscal review and replay preserves its status", async () => {
    const payload = invoiceEvent("invoice.paid", ownerUserId, "cus_fiscal", "sub_fiscal");
    const event = JSON.parse(payload) as { data: { object: { id: string } } };
    const review = `${system}/collections/invoice_reviews/documents/${event.data.object.id}`;
    const readReview = async () => obj(expectJson(await http.get(review, { token }), 200, "read review")["data"], "review");
    await postStripe(http, payload, "paid invoice");
    const pending = await readReview();
    equal([pending["review_status"], pending["currency"], pending["paid_minor"], pending["live_mode"]], ["pending", "usd", 2900, false], "review details");
    expectStatus(await http.send("PATCH", review, { token, json: { review_status: "reviewed" } }), 200, "record review");
    await postStripe(http, payload, "invoice redelivery");
    equal((await readReview())["review_status"], "reviewed", "preserve review");
  });

  await step("mail_outbox records delivered mail in terrascale/system", async () => {
    const deadline = Date.now() + 3_000;
    let record: JsonObject | undefined;
    while (record === undefined) {
      const res = expectJson(await http.post(`${system}/collections/mail_outbox/query`, eq("recipient", PLATFORM_OWNER_EMAIL), { token }), 200, "query mail_outbox");
      const found = items(res, "mail_outbox").find((d) => isObject(d["data"]) && d["data"]["status"] === "sent");
      if (found !== undefined) {
        record = found;
      } else if (Date.now() > deadline) {
        fail(`no sent mail_outbox record for ${PLATFORM_OWNER_EMAIL}: ${JSON.stringify(res).slice(0, 400)}`);
      } else {
        await delay(50);
      }
    }
    const data = obj(record["data"], "mail_outbox record data");
    equal(data["recipient"], PLATFORM_OWNER_EMAIL, "mail_outbox recipient");
    equal(data["status"], "sent", "mail_outbox status");
  });

  await step("full read, write and schema lifecycle on terrascale/system", async () => {
    const sessions = await http.post(`${system}/collections/sessions/query`, { limit: 100 }, { token });
    expectStatus(sessions, 200, "query sessions");
    ok(sessions.text.includes('"sealed_client"') && !/"(browser|system|country)"|Firefox/.test(sessions.text), "the platform owner cannot read the browser, system or country of a sign-in");
    const users = items(expectJson(await http.post(`${system}/collections/users/query`, eq("email", PLATFORM_OWNER_EMAIL), { token }), 200, "query users"), "users");
    equal(users.length, 1, "platform owner present in users");
    const col = `${system}/collections/dogfood_notes`;
    expectJson(await http.post(`${system}/collections`, { name: "dogfood_notes", mode: "Schemaless" }, { token }), 201, "create dogfood_notes");
    expectJson(await http.post(`${col}/documents`, { id: "n1", title: "dogfood", rank: 1 }, { token }), 201, "insert n1");
    equal(obj(expectJson(await http.get(`${col}/documents/n1`, { token }), 200, "read n1")["data"], "n1.data")["title"], "dogfood", "n1.title");
    equal(obj(expectJson(await http.send("PATCH", `${col}/documents/n1`, { token, json: { rank: 2 } }), 200, "patch n1")["data"], "n1 patched")["rank"], 2, "n1.rank");
    expectJson(await http.delete(`${col}/documents/n1`, { token }), 200, "delete n1");
    expectStatus(await http.get(`${col}/documents/n1`, { token }), 404, "n1 deleted");
    expectStatus(await http.delete(col, { token }), 200, "drop dogfood_notes");
    expectStatus(await http.get(col, { token }), 404, "dogfood_notes dropped");
  });

  await step("owner lands in terrascale and can open system documents and console Auth", async () => {
    const headers = { cookie: `ts_session=${token}`, "datastar-request": "true" };
    const home = await http.get("/app", { headers });
    expectStatus(home, 200, "owner console");
    ok(home.text.includes(`data-project="${projectId}"`) && !home.text.includes('data-tab="setup"'), "select the internal project on first load");
    const navItem = (key: string) => new RegExp(`data-tab="${key}"[^]*?</a>`).exec(home.text)?.[0] ?? "";
    ok(navItem("containers").includes('class="ts-badge-new ts-badge-alpha"') && navItem("containers").includes(">Alpha<"), "mark Containers as Alpha in the console navigation");
    ok(navItem("apps").includes('class="ts-badge-new ts-badge-alpha"') && navItem("apps").includes(">Alpha<"), "mark Apps as Alpha in the console navigation");
    const tab = async (name: string, query = "") => {
      const response = await http.get(`/app/_/tabs/${name}?projectId=${projectId}${query}`, { headers });
      expectStatus(response, 200, name);
      return response.text;
    };
    const overview = await tab("overview");
    ok(overview.includes("Platform project") && !overview.includes("overview-setup") && /id="overview-databases"[^]*?class="stat-value ts-stat-value"[^>]*>1<\/strong>/.test(overview), "count the system database without onboarding");
    const projects = await tab("projects");
    ok(projects.includes(`project-card-${projectId}`) && !projects.includes(`project-delete-${projectId}`) && !projects.includes("projects-seed-heading"), "show the protected platform project");
    const remembered = await http.get("/app/_/tabs/databases", { headers: { ...headers, cookie: headers.cookie + "; ts_project=" + projectId } });
    expectStatus(remembered, 200, "remembered platform project");
    ok(remembered.text.includes("db=system"), "system is selectable");
    const database = await tab("databases", "&db=system&col=users");
    ok(database.includes("TerraScale manages the schema for <strong>users</strong>") && !database.includes("database-danger-delete") && !database.includes("collections/drop"), "open the protected system database");
    ok((await tab("keys")).includes("API keys are disabled") && !(await tab("team")).includes("Invite member"), "platform access cannot be delegated");
    ok((await tab("explorer", `&db=system&col=users&field=email&op=eq&value=${encodeURIComponent(PLATFORM_OWNER_EMAIL)}`)).includes(`>${PLATFORM_OWNER_EMAIL}</td>`), "owner can browse system users");
    ok((await tab("auth", "&section=login-page")).includes('name="console" value="1"'), "project Auth edits the console login page");
    const admin = await http.get("/app/admin", { headers: { cookie: headers.cookie } });
    expectStatus(admin, 200, "owner opens /app/admin");
    ok(admin.text.includes('data-tab="admin"') && admin.text.includes('id="admin-gate-list"'), "the platform owner sees the admin page");
    for (const key of ["apps", "containers", "registry", "signups", "checkout", "create-projects", "create-databases", "create-webhooks"]) {
      ok(admin.text.includes(`data-gate="${key}"`), `built-in gate ${key}`);
    }
    expectStatus(await http.get("/v2/", { token }), 200, "platform owner always has registry access");
    const customer = await ctx.ensureSession();
    const { a } = await ctx.ensureProjects();
    const action = "/app/_/admin/gates/change?gate=apps";
    const change = (operation: string, extra = {}) => http.form(action, { operation, key: "apps", ...extra }, { headers: { ...headers, origin: http.baseUrl } });
    const apps = () => http.get(`/projects/${a.id}/apps`, { token: customer.token });
    expectStatus(await apps(), 200, "every owner can use Apps");
    expectStatus(await change("override", { tenantId: customer.userId, enabled: "false" }), 200, "switch Apps off for one owner through Admin");
    expectStatus(await apps(), 403, "Admin takes Apps from this user");
    const lookup = await http.get(`/app/admin?gate=apps&owner=${customer.userId}`, { headers: { cookie: headers.cookie } });
    expectStatus(lookup, 200, "open Apps detail");
    ok(lookup.text.includes(customer.userId) && lookup.text.includes("admin-lookup-table"), "owner can inspect an override");
    expectStatus(await change("inherit", { tenantId: customer.userId }), 200, "remove one override");
    expectStatus(await apps(), 200, "customer inherits the enabled default again");
    expectStatus(await change("default", { enabled: "false" }), 200, "switch Apps off for everybody");
    expectStatus(await apps(), 403, "customer inherits the new default");
    expectStatus(await change("override", { tenantId: customer.userId, enabled: "true" }), 200, "override a disabled default");
    expectStatus(await apps(), 200, "the positive override wins");
    expectStatus(await change("reset"), 200, "reset Apps through Admin");
    expectStatus(await apps(), 200, "reset removes the override and restores the enabled default");
  });

  await step("platform owner has unrestricted access without billing and assigns per-project plan limits", async () => {
    const sub = expectJson(await http.get("/billing/subscription", { token }), 200, "platform owner subscription");
    equal([sub["planSlug"], sub["planName"], sub["status"], sub["provider"]], ["platform", "Platform", "active", "platform"], "platform owner subscription fields");
    equal([sub["supportsPortal"], sub["supportsMeteredUsage"], sub["checkoutBlocked"], sub["checkoutBlockedReason"]], [false, false, true, "platform_owner"], "platform owner billing disabled");
    const subLimits = obj(sub["limits"], "platform owner limits");
    equal([subLimits["maxProjects"], subLimits["maxDatabasesPerProject"], subLimits["maxBucketsPerProject"], subLimits["maxStorageBytes"], subLimits["maxMonthlyRequests"], subLimits["maxRegionsPerDatabase"] ?? null], [-1, -1, -1, -1, -1, null], "platform owner unlimited limits");

    const accountUsage = expectJson(await http.get("/billing/usage", { token }), 200, "platform owner billing usage");
    equal([accountUsage["planSlug"], accountUsage["effectivePlanSlug"], accountUsage["estimatedMonthlyCostCents"] ?? null], ["platform", "platform", null], "platform owner billing usage");
    equal(expectJson(await http.post("/billing/checkout", { planSlug: "hobby", successUrl: `${http.baseUrl}/app/billing`, cancelUrl: `${http.baseUrl}/app/billing` }, { token }), 409, "platform owner checkout blocked")["code"], "platform_owner", "checkout blocked for platform owner");
    equal(expectJson(await http.post("/billing/portal", { returnUrl: `${http.baseUrl}/app/billing` }, { token }), 409, "platform owner portal blocked")["code"], "portal_not_supported", "portal blocked for platform owner");

    const ownerCookie = `ts_session=${token}`;
    const ownerTabHeaders = { cookie: ownerCookie, "datastar-request": "true" };
    const billingPage = await http.get("/app/_/tabs/billing", { headers: ownerTabHeaders });
    expectStatus(billingPage, 200, "owner /app/_/tabs/billing");
    ok(billingPage.text.includes('data-plan="platform"') && billingPage.text.includes("No billing required") && billingPage.text.includes("Manage project plans"), "owner billing page shows unrestricted platform access");
    const usagePage = await http.get("/app/_/tabs/usage", { headers: ownerTabHeaders });
    expectStatus(usagePage, 200, "owner /app/_/tabs/usage");
    ok(usagePage.text.includes('data-plan="platform"') && usagePage.text.includes('id="usage-platform-owner"'), "owner usage page shows platform owner status");

    equal(expectJson(await http.send("PUT", `/billing/project-plans/${projectId}`, { token, json: { planSlug: "free" } }), 409, "platform project rejects override")["code"], "platform_project_unlimited", "platform project cannot be capped");
    const platformUsage = expectJson(await http.get(`${project}/usage`, { token }), 200, "platform project usage");
    equal([platformUsage["effectivePlanSlug"], platformUsage["planOverride"]], ["platform", false], "platform project stays unlimited");

    const createGate = `${project}/auth/features/create-projects`;
    expectStatus(await http.send("PUT", createGate, { token, json: { enabled: false } }), 204, "disable create-projects gate");
    const pCap = str(expectJson(await http.post("/projects", { name: "owner_capped" }, { token }), 201, "owner creates first project despite gate")["id"], "pCap id");
    const pFree = str(expectJson(await http.post("/projects", { name: "owner_unrestricted" }, { token }), 201, "owner creates second project with no cap")["id"], "pFree id");
    expectStatus(await http.delete(createGate, { token }), 204, "restore create-projects gate");

    const customer = await ctx.ensureSession();
    const { a } = await ctx.ensureProjects();
    expectStatus(await http.get("/billing/project-plans", { token: customer.token }), 403, "customer cannot list overrides");
    expectStatus(await http.send("PUT", `/billing/project-plans/${pCap}`, { token: customer.token, json: { planSlug: "free" } }), 403, "customer cannot set override");
    expectStatus(await http.delete(`/billing/project-plans/${pCap}`, { token: customer.token }), 403, "customer cannot delete override");
    expectStatus(await http.form("/app/_/admin/project-plans/change", { operation: "set", projectId: pCap, planSlug: "free" }, { headers: { cookie: `ts_session=${customer.token}`, origin: http.baseUrl, "datastar-request": "true" } }), 404, "customer cannot submit admin project plan form");

    const assignedFree = expectJson(await http.send("PUT", `/billing/project-plans/${pCap}`, { token, json: { planSlug: "free", note: "e2e cap" } }), 200, "assign free to pCap");
    equal([assignedFree["projectId"], assignedFree["planSlug"], assignedFree["planName"], assignedFree["note"]], [pCap, "free", "Free", "e2e cap"], "free override saved");
    const overrides = items(expectJson(await http.get("/billing/project-plans", { token }), 200, "list overrides"), "project-plans");
    ok(overrides.some((entry) => entry["projectId"] === pCap && entry["planSlug"] === "free"), "override listed");
    const capUsage = expectJson(await http.get(`/projects/${pCap}/usage`, { token }), 200, "pCap usage on free");
    equal([capUsage["effectivePlanSlug"], capUsage["planOverride"], obj(capUsage["limits"], "pCap limits")["maxBucketsPerProject"]], ["free", true, 5], "pCap enforces free limits");

    for (let i = 1; i <= 5; i += 1) {
      expectJson(await http.post(`/projects/${pCap}/buckets`, { name: `cap_b_${i}` }, { token }), 201, `pCap bucket ${i}`);
    }
    equal(expectJson(await http.post(`/projects/${pCap}/buckets`, { name: "cap_b_6" }, { token }), 402, "pCap 6th bucket blocked")["code"], "plan_limit_exceeded", "pCap enforces 5-bucket free cap");
    for (let i = 1; i <= 6; i += 1) {
      expectJson(await http.post(`/projects/${pFree}/buckets`, { name: `free_b_${i}` }, { token }), 201, `pFree bucket ${i}`);
    }

    const assignedHobby = expectJson(await http.send("PUT", `/billing/project-plans/${pCap}`, { token, json: { planSlug: "hobby", note: "e2e hobby" } }), 200, "assign hobby to pCap");
    equal([assignedHobby["planSlug"], assignedHobby["planName"]], ["hobby", "Hobby"], "hobby override saved");
    const hobbyUsage = expectJson(await http.get(`/projects/${pCap}/usage`, { token }), 200, "pCap usage on hobby");
    equal([hobbyUsage["effectivePlanSlug"], hobbyUsage["planOverride"], obj(hobbyUsage["limits"], "pCap hobby limits")["maxBucketsPerProject"]], ["hobby", true, 10], "pCap enforces hobby limits");
    expectJson(await http.post(`/projects/${pCap}/buckets`, { name: "cap_b_6" }, { token }), 201, "pCap 6th bucket allowed on hobby");

    const adminHeaders = { cookie: ownerCookie, origin: http.baseUrl, "datastar-request": "true" };
    const setViaAdmin = await http.form("/app/_/admin/project-plans/change", { projectId: a.id, planSlug: "free" }, { headers: adminHeaders });
    expectStatus(setViaAdmin, 200, "assign free to customer project via Admin");
    ok(setViaAdmin.text.includes("admin-project-plans") && setViaAdmin.text.includes(a.id), "Admin renders updated project plan overrides");
    const adminPage = await http.get("/app/admin", { headers: { cookie: ownerCookie } });
    expectStatus(adminPage, 200, "GET /app/admin with override");
    ok(adminPage.text.includes(`data-project-plan="${a.id}"`), "Admin lists customer project override");
    const customerUsage = expectJson(await http.get(`/projects/${a.id}/usage`, { token: customer.token }), 200, "customer project usage on free override");
    equal([customerUsage["effectivePlanSlug"], customerUsage["planOverride"]], ["free", true], "customer project enforces free override");
    for (let i = 1; i <= 5; i += 1) {
      expectJson(await http.post(`/projects/${a.id}/buckets`, { name: `pro_ov_${i}` }, { token: customer.token }), 201, `customer capped bucket ${i}`);
    }
    equal(expectJson(await http.post(`/projects/${a.id}/buckets`, { name: "pro_ov_6" }, { token: customer.token }), 402, "customer 6th bucket blocked by free override")["code"], "plan_limit_exceeded", "customer project enforces free override bucket cap");
    expectStatus(await http.form("/app/_/admin/project-plans/change", { projectId: a.id, planSlug: "inherit" }, { headers: adminHeaders }), 200, "clear customer override via Admin");
    const customerRestored = expectJson(await http.get(`/projects/${a.id}/usage`, { token: customer.token }), 200, "customer project restored");
    equal([customerRestored["effectivePlanSlug"], customerRestored["planOverride"]], ["pro", false], "customer project returns to account plan");
    expectJson(await http.post(`/projects/${a.id}/buckets`, { name: "pro_ov_6" }, { token: customer.token }), 201, "customer 6th bucket allowed after clearing override");
    for (let i = 1; i <= 6; i += 1) {
      expectStatus(await http.delete(`/projects/${a.id}/buckets/pro_ov_${i}`, { token: customer.token }), 200, `delete customer bucket ${i}`);
    }

    expectStatus(await http.delete(`/billing/project-plans/${pCap}`, { token }), 204, "clear pCap override");
    expectStatus(await http.get(`/billing/project-plans/${pCap}`, { token }), 404, "cleared pCap override returns 404");
    const pCapRestored = expectJson(await http.get(`/projects/${pCap}/usage`, { token }), 200, "pCap restored to platform");
    equal([pCapRestored["effectivePlanSlug"], pCapRestored["planOverride"]], ["platform", false], "pCap returns to unlimited platform plan");

    for (let i = 1; i <= 6; i += 1) {
      expectStatus(await http.delete(`/projects/${pCap}/buckets/cap_b_${i}`, { token }), 200, `delete pCap bucket ${i}`);
      expectStatus(await http.delete(`/projects/${pFree}/buckets/free_b_${i}`, { token }), 200, `delete pFree bucket ${i}`);
    }
    expectStatus(await http.delete(`/projects/${pCap}`, { token }), 200, "delete pCap");
    expectStatus(await http.delete(`/projects/${pFree}`, { token }), 200, "delete pFree");
  });

  await projectPlanProStep(ctx, step, token);
  await projectPlanChoiceStep(ctx, step, token);

  await step("outsiders and delegation are denied and platform resources are protected", async () => {
    const outsiderEmail = `outsider-${randomUUID().slice(0, 8)}@example.com`;
    const outsider = expectJson(await http.post("/auth/register", { email: outsiderEmail, password, name: "Outsider" }), 201, "register outsider");
    const outsiderToken = str(outsider["token"], "outsider token");
    const denied = await http.get(`${system}/collections`, { token: outsiderToken });
    ok(denied.status === 404 || denied.status === 403, `outsider system collections: expected 404 or 403 but got ${denied.status}`);
    const outsiderCookie = `ts_session=${outsiderToken}`;
    ok(!(await http.get("/app/billing", { headers: { cookie: outsiderCookie } })).text.includes("/app/signin"), "outsiders do not see Console sign-in");
    const headers = { cookie: outsiderCookie, "datastar-request": "true" };
    const home = await http.get("/app", { headers });
    ok(home.text.includes('data-tab="setup"') && home.text.includes("Choose a plan") && !home.text.includes(projectId), "a new customer still sees onboarding");
    expectStatus(await http.get(`/app/projects?projectId=${projectId}`, { headers }), 404, "outsider direct link");
    const admin = await http.get("/app/admin", { headers: { cookie: outsiderCookie }, redirect: "manual" });
    ok(admin.status !== 200 && !admin.text.includes('data-tab="admin"'), `outsiders cannot open /app/admin: got ${admin.status}`);
    ok(home.text.includes("/app/apps"), "outsider navigation offers Apps");
    for (const name of ["containers", "admin"]) {
      ok(!home.text.includes(`/app/${name}`), `outsider navigation hides ${name}`);
      expectStatus(await http.get(`/app/_/tabs/${name}`, { headers }), 404, `outsider cannot fetch the ${name} tab`);
    }
    expectStatus(await http.form("/app/_/admin/gates/change", { operation: "default", key: "apps", enabled: "true" }, { headers: { ...headers, origin: http.baseUrl } }), 404, "outsider cannot change platform gates");
    expectStatus(await http.get("/app/_/tabs/databases", { headers: { ...headers, cookie: outsiderCookie + "; ts_project=" + projectId } }), 404, "outsider remembered platform project");
    for (const path of ["tabs/auth", "tabs/databases", "tabs/explorer", "stream/databases", "explorer/export"]) {
      const response = await http.get(`/app/_/${path}?projectId=${projectId}&db=system&col=mail_outbox`, { headers });
      expectStatus(response, 404, path);
      ok(!response.text.includes(PLATFORM_OWNER_EMAIL), "outsiders cannot read platform data");
    }
    const hijack = await http.form("/app/_/signin/login-page/save?section=page", { heading: "Hijacked", accent: "blue", theme: "dark", layout: "centered" }, { headers: { cookie: outsiderCookie, origin: http.baseUrl, "datastar-request": "true" } });
    ok(!hijack.text.includes("Login page saved") && !(await http.get("/login")).text.includes("Hijacked"), "outsiders cannot change the console sign-in page");

    expectStatus(await http.post(`${project}/keys`, { name: "dogfood-admin-key", scopes: ["read", "write", "admin"] }, { token }), 403, "platform keys forbidden");
    expectStatus(await http.post(`${project}/members/invite`, { email: outsiderEmail, role: "admin" }, { token }), 403, "platform invites forbidden");
    expectStatus(await http.send("PUT", `${project}/auth/features/signups`, { token: outsiderToken, json: { enabled: false } }), 403, "platform gates require owner");
    expectStatus(await http.get(`${project}/databases`, { token: outsiderToken }), 403, "platform databases require owner");

    const backupList = expectJson(await http.get(`${system}/backups`, { token }), 200, "list system backups");
    equal(obj(backupList["schedule"], "system backup schedule")["enabled"], false, "system backup schedule disabled");

    for (const colName of initialSystemCollections) {
      expectStatus(await http.delete(`${system}/collections/${colName}`, { token }), 409, `drop core collection ${colName}`);
    }

    expectStatus(await http.delete(project, { token }), 409, "DELETE platform project");
    expectStatus(await http.send("PATCH", project, { token, json: { name: "renamed" } }), 409, "PATCH platform project");
    expectStatus(await http.delete(system, { token }), 409, "DELETE system database");
    expectStatus(await http.send("POST", `${system}/evict`, { token }), 409, "evict system database");
    expectStatus(await http.post(`${system}/backups`, { label: "blocked" }, { token }), 409, "backup system database");
    expectStatus(await http.post(`${system}/collections/users/fields`, { field: { name: "extra_col", type: "Text" } }, { token }), 409, "add field on core system collection");
    expectStatus(await http.delete(`${system}/collections/users/fields/email`, { token }), 409, "drop field on core system collection");
    expectStatus(await http.post(`${system}/collections/users/indexes`, { name: "bad_idx", fields: ["name"] }, { token }), 409, "create index on core system collection");
    expectStatus(await http.delete(`${system}/collections/users/indexes/users_email`, { token }), 409, "drop index on core system collection");
    expectStatus(await http.delete(`${system}/collections/projects/documents/${projectId}`, { token }), 409, "delete platform project document");
    expectStatus(await http.send("PATCH", `${system}/collections/projects/documents/${projectId}`, { token, json: { owner_id: "hijacked" } }), 409, "patch platform project owner_id");
    expectStatus(await http.send("PATCH", `${system}/collections/projects/documents/${projectId}`, { token, json: { name: "renamed" } }), 409, "patch platform project name");
    expectStatus(await http.send("PUT", `${system}/collections/projects/documents/${projectId}`, { token, json: { name: "terrascale" } }), 409, "upsert platform project missing owner_id");
    expectStatus(await http.delete(`${system}/collections/databases/documents/${databaseId}`, { token }), 409, "delete system database document");
    expectStatus(await http.delete(`${system}/collections/users/documents/${ownerUserId}`, { token }), 409, "delete platform owner user document");
    expectStatus(await http.send("PATCH", `${system}/collections/users/documents/${ownerUserId}`, { token, json: { email_verified: false } }), 409, "unverify platform owner");
    expectStatus(await http.post(`${system}/collections/users/bulk/update`, { ...eq("email", PLATFORM_OWNER_EMAIL), set: { email: "new@example.com" } }, { token }), 409, "bulk change platform owner email");
    expectStatus(await http.post("/auth/email-change", { newEmail: "new@example.com" }, { token }), 400, "change configured owner email");
    expectStatus(await http.send("DELETE", "/auth/me", { token, json: {} }), 409, "DELETE /auth/me for platform owner");
    expectStatus(await http.post(`${system}/collections/projects/bulk/delete`, eq("name", "terrascale"), { token }), 409, "bulk delete system projects");
    expectStatus(await http.post(`${system}/collections/projects/bulk/update`, { where: { op: "Eq", field: "name", value: "terrascale" }, set: { name: "renamed" } }, { token }), 409, "bulk update system projects");
    ok((await projectIds("GET /projects after guards")).includes(projectId), "platform project survives guarded mutations");
  });
}
