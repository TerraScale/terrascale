import { upgradeToPro } from "./phases/files-billing.ts";
import { randomUUID } from "node:crypto";
import fs from "node:fs";
import { equal, field, obj, str } from "./assert.ts";
import type { CloudflarePurgeCapture } from "./cf-purge.ts";
import type { PaymentProvidersMock } from "./payment-providers.ts";
import { expectJson, expectStatus, type HttpClient } from "./http.ts";
import { linkToken, waitForMail } from "./mail.ts";
import { PLATFORM_OWNER_EMAIL } from "./server.ts";

export type Session = {
  readonly token: string;
  readonly userId: string;
};

export type Project = {
  readonly id: string;
  readonly name: string;
};

export type ApiKey = {
  readonly id: string;
  readonly secret: string;
};

export type Account = {
  readonly email: string;
  readonly password: string;
  readonly name: string;
};

export class Context {
  readonly http: HttpClient;
  readonly dataDir: string;
  readonly s3Dir: string;
  readonly mailDir: string;
  readonly purgeCapture: CloudflarePurgeCapture;
  readonly paymentProviders: PaymentProvidersMock;
  readonly account: Account;
  readonly databaseName = "appdb";
  session: Session | undefined;
  platformOwner: Session | undefined;
  projectA: Project | undefined;
  projectB: Project | undefined;
  apiKey: ApiKey | undefined;
  databaseReady = false;

  constructor(
    http: HttpClient,
    dataDir: string,
    mailDir: string,
    purgeCapture: CloudflarePurgeCapture,
    s3Dir: string,
    paymentProviders: PaymentProvidersMock,
  ) {
    this.http = http;
    this.dataDir = dataDir;
    this.s3Dir = s3Dir;
    this.mailDir = mailDir;
    this.purgeCapture = purgeCapture;
    this.paymentProviders = paymentProviders;
    const suffix = randomUUID().slice(0, 8);
    this.account = {
      email: `journey-${suffix}@example.com`,
      password: "correct-horse-battery-staple",
      name: "Journey Runner",
    };
  }

  readSession(body: unknown, label: string): Session {
    const auth = obj(body, label);
    const user = obj(auth["user"], `${label}.user`);
    equal(user["email"], this.account.email, `${label}.user.email`);
    equal(user["name"], this.account.name, `${label}.user.name`);
    return { token: str(auth["token"], `${label}.token`), userId: str(user["id"], `${label}.user.id`) };
  }

  async ensureSession(): Promise<Session> {
    if (this.session !== undefined) {
      return this.session;
    }
    const res = await this.http.post("/auth/register", this.account);
    expectJson(res, 201, "bootstrap POST /auth/register");
    this.session = this.readSession(res.body, "bootstrap register");
    return this.session;
  }

  async ensurePlatformOwner(): Promise<Session> {
    if (this.platformOwner !== undefined) {
      return this.platformOwner;
    }
    const email = PLATFORM_OWNER_EMAIL;
    const seen = new Set(fs.readdirSync(this.mailDir));
    expectStatus(await this.http.post("/auth/login/magic", { email }), 202, "request platform owner magic link");
    const mail = await waitForMail(this.mailDir, email, "Sign in to TerraScale", seen);
    const signedIn = expectJson(await this.http.post("/auth/login/magic/verify", { token: linkToken(mail, "/login/magic") }), 200, "platform owner magic link");
    this.platformOwner = { token: str(signedIn["token"], "platform owner token"), userId: str(field(signedIn, "user.id", "platform owner"), "platform owner id") };
    return this.platformOwner;
  }

  async createProject(name: string): Promise<Project> {
    const session = await this.ensureSession();
    const res = await this.http.post("/projects", { name }, { token: session.token });
    const body = expectJson(res, 201, `POST /projects ${name}`);
    equal(body["name"], name, `project ${name}.name`);
    equal(body["ownerId"], session.userId, `project ${name}.ownerId`);
    return { id: str(body["id"], `project ${name}.id`), name };
  }

  async ensureProjects(): Promise<{ a: Project; b: Project }> {
    this.projectA ??= await this.createProject("project_a");
    if (this.projectB === undefined) {
      await upgradeToPro(this.http, (await this.ensureSession()).userId);
      this.projectB = await this.createProject("project_b");
    }
    return { a: this.projectA, b: this.projectB };
  }

  async createApiKey(projectId: string): Promise<ApiKey> {
    const session = await this.ensureSession();
    const res = await this.http.post(`/projects/${projectId}/keys`, { name: "journey-key" }, { token: session.token });
    const body = expectJson(res, 201, "POST /projects/{projectA}/keys");
    equal(field(body, "key.projectId", "api key"), projectId, "key.projectId");
    equal(field(body, "key.name", "api key"), "journey-key", "key.name");
    return { id: str(field(body, "key.id", "api key"), "key.id"), secret: str(body["secret"], "secret") };
  }

  async ensureApiKey(): Promise<ApiKey> {
    const { a } = await this.ensureProjects();
    this.apiKey ??= await this.createApiKey(a.id);
    return this.apiKey;
  }

  async ensureDatabase(): Promise<{ project: Project; key: ApiKey; base: string }> {
    const key = await this.ensureApiKey();
    const { a } = await this.ensureProjects();
    if (!this.databaseReady) {
      const res = await this.http.post(`/projects/${a.id}/databases`, { name: this.databaseName }, { token: key.secret });
      const body = expectJson(res, 201, `POST /projects/{projectA}/databases ${this.databaseName}`);
      equal(body["name"], this.databaseName, "database.name");
      equal(body["projectId"], a.id, "database.projectId");
      this.databaseReady = true;
    }
    return { project: a, key, base: `/projects/${a.id}/databases/${this.databaseName}` };
  }
}
