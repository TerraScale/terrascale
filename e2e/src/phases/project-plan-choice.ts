import { randomUUID } from "node:crypto";
import { equal, obj, ok, str } from "../assert.ts";
import type { Context } from "../context.ts";
import { expectJson, expectStatus } from "../http.ts";
import type { Step } from "../runner.ts";

const choices = ["inherit", "free", "hobby", "pro", "enterprise", "platform"];

export async function projectPlanChoiceStep(ctx: Context, step: Step, token: string): Promise<void> {
  const { http } = ctx;
  await step("the platform owner chooses a project's plan from Admin and from the project's Billing page, and nobody else can", async () => {
    const project = str(expectJson(await http.post("/projects", { name: "plan_choice" }, { token }), 201, "owner creates a project")["id"], "plan_choice id");
    const owner = { cookie: `ts_session=${token}`, origin: http.baseUrl, "datastar-request": "true" };
    const tab = async (path: string, headers: Record<string, string>, label: string) => {
      const page = await http.get(path, { headers });
      expectStatus(page, 200, label);
      return page.text;
    };
    const effective = async () => expectJson(await http.get(`/projects/${project}/usage`, { token }), 200, "plan_choice usage")["effectivePlanSlug"];
    const billingPage = `/app/_/tabs/billing?projectId=${project}`;
    const billingAction = `/app/_/billing/project-plan?projectId=${project}`;
    const adminAction = "/app/_/admin/project-plans/change";

    const admin = await tab("/app/_/tabs/admin", owner, "owner Admin tab");
    ok(admin.includes(`data-project-plan="${project}"`) && admin.includes('id="admin-project-plan-list"') && admin.includes("Search projects by name"), "Admin lists the project with a name search");
    ok(!admin.includes('id="admin-project-plan-id"'), "Admin asks for no project ID");
    ok(choices.every((slug) => admin.includes(`value="${slug}"`)) && admin.includes(">Same as the account</option>"), "each row offers every plan and Same as the account");

    const before = await tab(billingPage, owner, "owner Billing tab");
    ok(before.includes('id="billing-change-plan"') && choices.every((slug) => before.includes(`value="${slug}"`)), "Billing offers Change plan with every choice");
    ok(before.includes("100M ops") && before.includes("Unlimited operations, storage, databases and regions"), "the choices show their limits before saving");

    expectStatus(await http.form(billingAction, { planSlug: "pro" }, { headers: owner }), 200, "owner picks Pro on Billing");
    equal(await effective(), "pro", "the project runs on Pro");
    const pro = await tab(billingPage, owner, "Billing tab on Pro");
    ok(pro.includes('id="billing-subscribed-plan">Pro</h2>') && pro.includes("$0") && pro.includes("billed") && /This project(&#x27;|')s plan/.test(pro), "Billing shows Pro, $0 billed, for this project");
    ok(pro.includes('value="pro" checked'), "Change plan marks Pro as the current choice");

    expectStatus(await http.form(adminAction, { projectId: project, projectName: "plan_choice", planSlug: "hobby" }, { headers: owner }), 200, "owner picks Hobby in Admin");
    equal(expectJson(await http.get(`/billing/project-plans/${project}`, { token }), 200, "override after Admin")["planSlug"], "hobby", "Admin saved Hobby");
    ok(new RegExp(`data-project-plan="${project}"\\s+data-plan-slug="hobby"`).test(await tab("/app/_/tabs/admin", owner, "Admin tab on Hobby")), "Admin shows Hobby on the row");

    const email = `planless-${randomUUID().slice(0, 8)}@example.com`;
    const customer = expectJson(await http.post("/auth/register", { email, password: "correct-horse-battery-staple", name: "planless" }), 201, "register a customer");
    const customerToken = str(customer["token"], "customer token");
    const own = str(expectJson(await http.post("/projects", { name: "customer_plan" }, { token: customerToken }), 201, "customer creates a project")["id"], "customer project id");
    const key = expectJson(await http.post(`/projects/${project}/keys`, { name: "plan-admin-key", scopes: ["admin"] }, { token }), 201, "owner creates an admin key");
    const keySecret = str(key["secret"], "admin key secret");
    for (const [who, bearer] of [["a customer", customerToken], ["an admin API key", keySecret]] as const) {
      for (const target of [project, own]) {
        ok([401, 403].includes((await http.get(`/billing/project-plans/${target}`, { token: bearer })).status), `${who} cannot read a project plan`);
        ok([401, 403].includes((await http.send("PUT", `/billing/project-plans/${target}`, { token: bearer, json: { planSlug: "enterprise" } })).status), `${who} cannot set a project plan`);
        ok([401, 403].includes((await http.delete(`/billing/project-plans/${target}`, { token: bearer })).status), `${who} cannot clear a project plan`);
      }
      ok([401, 403].includes((await http.get("/billing/project-plans", { token: bearer })).status), `${who} cannot list project plans`);
    }
    const outsider = { cookie: `ts_session=${customerToken}`, origin: http.baseUrl, "datastar-request": "true" };
    ok(!(await tab(`/app/_/tabs/billing?projectId=${own}`, outsider, "customer Billing tab")).includes('id="billing-change-plan"'), "a customer sees no Change plan");
    const customerAdmin = await http.get("/app/_/tabs/admin", { headers: outsider });
    ok(customerAdmin.status === 404 && !customerAdmin.text.includes('id="admin-project-plan-list"'), "a customer gets no Admin page");
    ok((await http.form(`/app/_/billing/project-plan?projectId=${own}`, { planSlug: "enterprise" }, { headers: outsider })).text.includes("Not allowed"), "a customer's Billing change is refused");
    expectStatus(await http.form(adminAction, { projectId: project, planSlug: "enterprise" }, { headers: outsider }), 404, "a customer's Admin change is refused");
    equal(expectJson(await http.get(`/billing/project-plans/${project}`, { token }), 200, "override after the customer's tries")["planSlug"], "hobby", "the customer changed nothing");
    expectStatus(await http.get(`/billing/project-plans/${own}`, { token }), 404, "the customer's own project has no plan of its own");

    expectStatus(await http.form(adminAction, { projectId: project, projectName: "plan_choice", planSlug: "inherit" }, { headers: owner }), 200, "owner picks Same as the account");
    expectStatus(await http.get(`/billing/project-plans/${project}`, { token }), 404, "Same as the account removes the choice");
    equal(await effective(), "platform", "the project follows the account again");
    ok((await tab(billingPage, owner, "Billing tab after reset")).includes('value="inherit" checked'), "Billing marks Same as the account");

    expectStatus(await http.delete(`/projects/${own}`, { token: customerToken }), 200, "delete the customer project");
    expectStatus(await http.delete(`/projects/${project}/keys/${str(obj(key["key"], "admin key")["id"], "admin key id")}`, { token }), 200, "delete the admin key");
    expectStatus(await http.delete(`/projects/${project}`, { token }), 200, "delete plan_choice");
  });
}
