import { randomUUID } from "node:crypto";
import { arr, equal, obj, ok, str, type JsonObject } from "../assert.ts";
import type { Context } from "../context.ts";
import { expectJson, expectStatus } from "../http.ts";
import type { Step } from "../runner.ts";

const proLimits = {
  maxProjects: 20,
  maxDatabasesPerProject: -1,
  maxBucketsPerProject: 20,
  maxStorageBytes: 53_687_091_200,
  maxMonthlyRequests: 100_000_000,
  maxRegionsPerDatabase: 3,
};

const limitsOf = (body: JsonObject, label: string): number[] => {
  const limits = obj(body["limits"], label);
  return Object.keys(proLimits).map((key) => Number(limits[key] ?? 0));
};

export async function projectPlanProStep(ctx: Context, step: Step, token: string): Promise<void> {
  const { http } = ctx;
  await step("the platform owner finds an account by email or ID, and an unknown email never looks like an answer", async () => {
    const email = `lookup-${randomUUID().slice(0, 8)}@example.com`;
    const joined = expectJson(await http.post("/auth/register", { email, password: "correct-horse-battery-staple", name: "lookup" }), 201, "register the account to find");
    const member = { email, id: str(obj(joined["user"], "found user")["id"], "found user id"), token: str(joined["token"], "found user token") };
    expectStatus(await http.post("/auth/accounts/find", { accounts: [member.email] }, { token: member.token }), 403, "only the platform owner searches accounts");
    const found = arr(expectJson(await http.post("/auth/accounts/find", { accounts: [member.email.toUpperCase(), member.id, "nobody@example.com"] }, { token }), 200, "find accounts")["items"], "found accounts");
    equal(found.map((item) => str(obj(item, "found account")["id"], "found id")), [member.id], "an email and an ID name the same account once");

    const cookie = `ts_session=${token}`;
    const lookup = (owner: string) => http.form("/app/_/admin/owners/find", { owner }, { headers: { cookie, origin: http.baseUrl, "datastar-request": "true" } });
    const shown = await lookup(member.email);
    expectStatus(shown, 200, "look up an email in Admin");
    ok(shown.text.includes('id="admin-lookup-account"') && shown.text.includes(member.email) && shown.text.includes(member.id) && shown.text.includes('id="admin-lookup-table"'), "Admin shows who was found and what they can use");
    const missing = await lookup("nobody@example.com");
    expectStatus(missing, 200, "look up an unknown email in Admin");
    ok(missing.text.includes('id="admin-lookup-problem"') && !missing.text.includes('id="admin-lookup-table"'), "Admin says that nobody was found and shows no gate results");
  });

  await step("a Pro override holds one platform owner project to exactly the Pro limits without billing", async () => {
    const pOpen = str(expectJson(await http.post("/projects", { name: "owner_open" }, { token }), 201, "owner creates an open project")["id"], "pOpen id");
    const pPro = str(expectJson(await http.post("/projects", { name: "owner_pro" }, { token }), 201, "owner creates the Pro team project")["id"], "pPro id");
    const saved = expectJson(await http.send("PUT", `/billing/project-plans/${pPro}`, { token, json: { planSlug: "pro", note: "e2e pro" } }), 200, "assign pro to pPro");
    equal([saved["planSlug"], saved["planName"]], ["pro", "Pro"], "pro override saved");
    equal(limitsOf(saved, "saved pro limits"), Object.values(proLimits), "override reports the Pro limits");

    const usage = expectJson(await http.get(`/projects/${pPro}/usage`, { token }), 200, "pPro usage");
    equal([usage["effectivePlanSlug"], usage["planOverride"], usage["subscriptionStatus"]], ["pro", true, "active"], "pPro runs on Pro");
    equal(limitsOf(usage, "pPro limits"), Object.values(proLimits), "pPro usage shows the Pro limits");
    const open = expectJson(await http.get(`/projects/${pOpen}/usage`, { token }), 200, "pOpen usage");
    equal([open["effectivePlanSlug"], open["planOverride"]], ["platform", false], "other owner projects stay unrestricted");

    for (let i = 1; i <= 20; i += 1) {
      expectJson(await http.post(`/projects/${pPro}/buckets`, { name: `pro_b_${i}` }, { token }), 201, `pPro bucket ${i}`);
    }
    const bucketRefused = expectJson(await http.post(`/projects/${pPro}/buckets`, { name: "pro_b_21" }, { token }), 402, "pPro 21st bucket refused");
    equal(bucketRefused["code"], "plan_limit_exceeded", "Pro bucket cap is 20");
    const bucketText = str(bucketRefused["message"], "bucket refusal");
    ok(bucketText.includes("20 buckets its assigned Pro plan allows") && bucketText.includes("Existing buckets and files still work"), "bucket refusal names the assigned Pro cap and what still works");
    ok(!/upgrade/i.test(bucketText), "bucket refusal offers no upgrade to an assigned plan");
    expectJson(await http.post(`/projects/${pOpen}/buckets`, { name: "open_b_21" }, { token }), 201, "pOpen keeps unrestricted buckets");

    for (let i = 1; i <= 11; i += 1) {
      expectJson(await http.post(`/projects/${pPro}/databases`, { name: `pro_db_${i}` }, { token }), 201, `pPro database ${i} beyond the Hobby cap`);
    }

    const invite = expectJson(await http.post(`/projects/${pPro}/members/invite`, { email: "pro-member@example.com", role: "member" }, { token }), 201, "pPro invites a collaborator");
    ok(typeof invite["token"] === "string", "Pro allows team invites");
    const personal = expectJson(await http.post(`/projects/${pOpen}/members/invite`, { email: "pro-member@example.com", role: "member" }, { token }), 402, "Personal Project invite refused");
    ok(str(personal["message"], "personal invite refusal").includes("create a team project and invite them there"), "personal invite refusal points to a team project");

    const sub = expectJson(await http.get("/billing/subscription", { token }), 200, "owner subscription with a Pro override");
    equal([sub["planSlug"], sub["checkoutBlocked"], sub["supportsMeteredUsage"]], ["platform", true, false], "the override creates no subscription");
    const account = expectJson(await http.get("/billing/usage", { token }), 200, "owner billing usage with a Pro override");
    equal([account["effectivePlanSlug"], account["estimatedMonthlyCostCents"] ?? null], ["platform", null], "the override creates no charge");
    equal(expectJson(await http.post("/billing/checkout", { planSlug: "pro", successUrl: `${http.baseUrl}/app/billing`, cancelUrl: `${http.baseUrl}/app/billing` }, { token }), 409, "owner checkout stays blocked")["code"], "platform_owner", "no checkout for the owner");
    const pMore = str(expectJson(await http.post("/projects", { name: "owner_more" }, { token }), 201, "owner keeps unrestricted project creation")["id"], "pMore id");

    const tabHeaders = { cookie: `ts_session=${token}`, "datastar-request": "true" };
    const usagePage = await http.get(`/app/_/tabs/usage?projectId=${pPro}`, { headers: tabHeaders });
    expectStatus(usagePage, 200, "usage tab for pPro");
    ok(usagePage.text.includes('id="usage-project-override"') && usagePage.text.includes("assigned Pro plan override without billing"), "console explains the Pro override");
    ok(usagePage.text.includes(">owner_pro</a>") && usagePage.text.includes(">owner_pro</button>") && usagePage.text.includes("%22owner_pro%22"), "Usage names projects in the filter, the table and the export");
    ok(usagePage.text.includes("/ 100M"), "console shows the Pro operation cap");
    expectStatus(await http.get("/app/admin", { headers: { cookie: `ts_session=${token}` } }), 200, "owner keeps Admin");

    expectStatus(await http.delete(`/billing/project-plans/${pPro}`, { token }), 204, "clear pPro override");
    equal(expectJson(await http.get(`/projects/${pPro}/usage`, { token }), 200, "pPro restored")["effectivePlanSlug"], "platform", "clearing restores unrestricted access");
    for (const id of [pPro, pOpen, pMore]) {
      expectStatus(await http.delete(`/projects/${id}`, { token }), 200, `delete ${id}`);
    }
  });
}
