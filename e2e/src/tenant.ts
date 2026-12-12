import { upgradeToPro } from "./phases/files-billing.ts";
import { randomUUID } from "node:crypto";
import { equal, field, str } from "./assert.ts";
import { expectJson, type HttpClient } from "./http.ts";

export type Tenant = {
  readonly email: string;
  readonly password: string;
  readonly userToken: string;
  readonly projectId: string;
  readonly key: string;
};

export type ScopedKey = {
  readonly id: string;
  readonly secret: string;
};

export async function createKey(http: HttpClient, tenant: Pick<Tenant, "userToken" | "projectId">, name: string, scopes?: readonly string[]): Promise<ScopedKey> {
  const body = expectJson(
    await http.post(`/projects/${tenant.projectId}/keys`, scopes === undefined ? { name } : { name, scopes }, { token: tenant.userToken }),
    201,
    `POST key ${name}`,
  );
  equal(field(body, "key.projectId", name), tenant.projectId, `${name}.projectId`);
  if (scopes !== undefined) {
    equal(field(body, "key.scopes", name), scopes, `${name}.scopes`);
  }
  return { id: str(field(body, "key.id", name), `${name}.id`), secret: str(body["secret"], `${name}.secret`) };
}

export async function createTenant(http: HttpClient, prefix: string, database: string, team = false): Promise<Tenant> {
  const email = `${prefix}-${randomUUID().slice(0, 8)}@example.com`;
  const password = "correct-horse-battery-staple";
  const registered = expectJson(await http.post("/auth/register", { email, password, name: prefix }), 201, `register ${prefix}`);
  const userToken = str(registered["token"], `${prefix}.token`);
  if (team) {
    expectJson(await http.post("/projects", { name: "personal" }, { token: userToken }), 201, "personal project");
    await upgradeToPro(http, str(field(registered, "user.id", prefix), "owner"));
  }
  const project = expectJson(await http.post("/projects", { name: prefix }, { token: userToken }), 201, `POST /projects ${prefix}`);
  const projectId = str(project["id"], `${prefix}.project.id`);
  const key = await createKey(http, { userToken, projectId }, `${prefix}-key`);
  const db = expectJson(await http.post("/databases", { name: database }, { token: key.secret }), 201, `POST /databases ${database}`);
  equal(db["projectId"], projectId, `${database}.projectId inferred from API key`);
  return { email, password, userToken, projectId, key: key.secret };
}
