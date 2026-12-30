import { pathOf, type RequestOptions, type RequestPath, type Transport } from './http.js';
import type { SdkResult } from './result.js';
import type {
  CreatePoolUser,
  PoolAccountExport,
  PoolClientInfo,
  PoolDeleted,
  PoolDeliveryResult,
  PoolEmailSignIn,
  PoolEmailSignInFinish,
  PoolEmailSignInStart,
  PoolEmailVerification,
  PoolEventPage,
  PoolExportPage,
  PoolImportRequest,
  PoolImportResult,
  PoolMfaSignIn,
  PoolPasskey,
  PoolPasskeyAssertion,
  PoolPasskeyCeremony,
  PoolPasskeyDomain,
  PoolPasskeyDomainPage,
  PoolPasskeyList,
  PoolPasskeyRegistration,
  PoolPasswordChange,
  PoolPasswordReset,
  PoolPublicKeys,
  PoolRecoveryCodes,
  PoolRevocationPage,
  PoolRevoked,
  PoolSessionList,
  PoolSessionTokens,
  PoolSignIn,
  PoolSignInResult,
  PoolSignUp,
  PoolSignUpResult,
  PoolSocialFinish,
  PoolSocialStart,
  PoolTenantLink,
  PoolTenantLinkList,
  PoolTotpSetup,
  PoolUser,
  PoolUserPage,
  PoolVerifiedSession,
  SaveUserPoolOptions,
  UpdatePoolUser,
  UserPoolInfo,
  UserPoolList,
  UserPoolPasskeySettings,
} from './types-user-pools.js';

export class UserPoolsClient {
  readonly #transport: Transport;
  readonly projectId: string;

  constructor(transport: Transport, projectId: string) {
    this.#transport = transport;
    this.projectId = projectId;
  }

  list(options?: RequestOptions): Promise<SdkResult<UserPoolList>> {
    return this.#transport.json<UserPoolList>({ method: 'GET', path: pathOf('projects', this.projectId, 'user-pools'), options });
  }

  pool(name: string): UserPoolClient {
    return new UserPoolClient(this.#transport, this.projectId, name);
  }
}

export class UserPoolClient {
  readonly #transport: Transport;
  readonly projectId: string;
  readonly name: string;

  constructor(transport: Transport, projectId: string, name: string) {
    this.#transport = transport;
    this.projectId = projectId;
    this.name = name;
  }

  save(input: SaveUserPoolOptions = {}, options?: RequestOptions): Promise<SdkResult<UserPoolInfo>> {
    const { regions, ...settings } = input;
    return this.#transport.json<UserPoolInfo>({
      method: 'PUT',
      idempotent: true,
      path: this.#path(),
      query: { regions: regions?.join(',') },
      json: settings,
      options,
    });
  }

  get(options?: RequestOptions): Promise<SdkResult<UserPoolInfo>> {
    return this.#transport.json<UserPoolInfo>({
      method: 'GET',
      path: this.#path(),
      options,
    });
  }

  delete(confirm: string, options?: RequestOptions): Promise<SdkResult<PoolDeleted>> {
    return this.#transport.json<PoolDeleted>({
      method: 'DELETE',
      path: this.#path(),
      query: { confirm },
      options,
    });
  }

  rotateKeys(options?: RequestOptions): Promise<SdkResult<PoolPublicKeys>> {
    return this.#transport.json<PoolPublicKeys>({
      method: 'POST',
      path: this.#path('keys', 'rotate'),
      json: {},
      options,
    });
  }

  publicKeys(options?: RequestOptions): Promise<SdkResult<PoolPublicKeys>> {
    return this.#transport.json<PoolPublicKeys>({
      method: 'GET',
      path: this.#path('jwks'),
      options,
    });
  }

  listPasskeyDomains(query: { readonly limit?: number; readonly cursor?: string; } = {}, options?: RequestOptions): Promise<SdkResult<PoolPasskeyDomainPage>> {
    return this.#transport.json<PoolPasskeyDomainPage>({
      method: 'GET',
      path: this.#path('passkey-domains'),
      query: { limit: query.limit?.toString(), cursor: query.cursor },
      options,
    });
  }

  savePasskeyDomain(rpId: string, input: PoolPasskeyDomain, options?: RequestOptions): Promise<SdkResult<UserPoolPasskeySettings>> {
    return this.#transport.json<UserPoolPasskeySettings>({
      method: 'PUT',
      idempotent: true,
      path: this.#path('passkey-domains', rpId),
      json: input,
      options,
    });
  }

  deletePasskeyDomain(rpId: string, options?: RequestOptions): Promise<SdkResult<PoolDeleted>> {
    return this.#transport.json<PoolDeleted>({
      method: 'DELETE',
      path: this.#path('passkey-domains', rpId),
      options,
    });
  }

  listUsers(query: { readonly limit?: number; readonly cursor?: string; readonly email?: string; readonly username?: string; readonly tenantId?: string; } = {}, options?: RequestOptions): Promise<SdkResult<PoolUserPage>> {
    return this.#transport.json<PoolUserPage>({
      method: 'GET',
      path: this.#path('users'),
      query: { limit: query.limit?.toString(), cursor: query.cursor, email: query.email, username: query.username, tenantId: query.tenantId },
      options,
    });
  }

  createUser(input: CreatePoolUser, options?: RequestOptions): Promise<SdkResult<PoolUser>> {
    return this.#transport.json<PoolUser>({
      method: 'POST',
      path: this.#path('users'),
      json: input,
      options,
    });
  }

  getUser(userId: string, options?: RequestOptions): Promise<SdkResult<PoolUser>> {
    return this.#transport.json<PoolUser>({
      method: 'GET',
      path: this.#path('users', userId),
      options,
    });
  }

  updateUser(userId: string, input: UpdatePoolUser, options?: RequestOptions): Promise<SdkResult<PoolUser>> {
    return this.#transport.json<PoolUser>({
      method: 'PATCH',
      path: this.#path('users', userId),
      json: input,
      options,
    });
  }

  deleteUser(userId: string, options?: RequestOptions): Promise<SdkResult<PoolDeleted>> {
    return this.#transport.json<PoolDeleted>({
      method: 'DELETE',
      path: this.#path('users', userId),
      options,
    });
  }

  disableUser(userId: string, options?: RequestOptions): Promise<SdkResult<PoolUser>> {
    return this.#transport.json<PoolUser>({
      method: 'POST',
      idempotent: true,
      path: this.#path('users', userId, 'disable'),
      json: {},
      options,
    });
  }

  enableUser(userId: string, options?: RequestOptions): Promise<SdkResult<PoolUser>> {
    return this.#transport.json<PoolUser>({
      method: 'POST',
      idempotent: true,
      path: this.#path('users', userId, 'enable'),
      json: {},
      options,
    });
  }

  listSessions(userId: string, options?: RequestOptions): Promise<SdkResult<PoolSessionList>> {
    return this.#transport.json<PoolSessionList>({
      method: 'GET',
      path: this.#path('users', userId, 'sessions'),
      options,
    });
  }

  revokeUserSessions(userId: string, options?: RequestOptions): Promise<SdkResult<PoolRevoked>> {
    return this.#transport.json<PoolRevoked>({
      method: 'DELETE',
      idempotent: true,
      path: this.#path('users', userId, 'sessions'),
      options,
    });
  }

  revokeSession(sessionId: string, options?: RequestOptions): Promise<SdkResult<PoolRevoked>> {
    return this.#transport.json<PoolRevoked>({
      method: 'DELETE',
      idempotent: true,
      path: this.#path('sessions', sessionId),
      options,
    });
  }

  removeUserTotp(userId: string, options?: RequestOptions): Promise<SdkResult<PoolUser>> {
    return this.#transport.json<PoolUser>({
      method: 'DELETE',
      idempotent: true,
      path: this.#path('users', userId, 'totp'),
      options,
    });
  }

  listPasskeys(userId: string, options?: RequestOptions): Promise<SdkResult<PoolPasskeyList>> {
    return this.#transport.json<PoolPasskeyList>({
      method: 'GET',
      path: this.#path('users', userId, 'passkeys'),
      options,
    });
  }

  deletePasskey(userId: string, passkeyId: string, options?: RequestOptions): Promise<SdkResult<PoolDeleted>> {
    return this.#transport.json<PoolDeleted>({
      method: 'DELETE',
      path: this.#path('users', userId, 'passkeys', passkeyId),
      options,
    });
  }

  listTenantLinks(userId: string, options?: RequestOptions): Promise<SdkResult<PoolTenantLinkList>> {
    return this.#transport.json<PoolTenantLinkList>({
      method: 'GET',
      path: this.#path('users', userId, 'tenants'),
      options,
    });
  }

  linkTenant(userId: string, tenantId: string, role?: string, options?: RequestOptions): Promise<SdkResult<PoolTenantLink>> {
    return this.#transport.json<PoolTenantLink>({
      method: 'PUT',
      idempotent: true,
      path: this.#path('users', userId, 'tenants', tenantId),
      json: { ...(role === undefined ? {} : { role }) },
      options,
    });
  }

  unlinkTenant(userId: string, tenantId: string, options?: RequestOptions): Promise<SdkResult<PoolDeleted>> {
    return this.#transport.json<PoolDeleted>({
      method: 'DELETE',
      path: this.#path('users', userId, 'tenants', tenantId),
      options,
    });
  }

  events(query: { readonly userId?: string; readonly limit?: number; readonly cursor?: string; } = {}, options?: RequestOptions): Promise<SdkResult<PoolEventPage>> {
    return this.#transport.json<PoolEventPage>({
      method: 'GET',
      path: this.#path('events'),
      query: { userId: query.userId, limit: query.limit?.toString(), cursor: query.cursor },
      options,
    });
  }

  exportUsers(query: { readonly limit?: number; readonly cursor?: string; } = {}, options?: RequestOptions): Promise<SdkResult<PoolExportPage>> {
    return this.#transport.json<PoolExportPage>({
      method: 'GET',
      path: this.#path('export'),
      query: { limit: query.limit?.toString(), cursor: query.cursor },
      options,
    });
  }

  exportUsersWithSecrets(query: { readonly limit?: number; readonly cursor?: string; } = {}, options?: RequestOptions): Promise<SdkResult<PoolExportPage>> {
    return this.#transport.json<PoolExportPage>({
      method: 'GET',
      path: this.#path('export', 'secrets'),
      query: { limit: query.limit?.toString(), cursor: query.cursor },
      options,
    });
  }

  importUsers(input: PoolImportRequest, options?: RequestOptions): Promise<SdkResult<PoolImportResult>> {
    return this.#transport.json<PoolImportResult>({
      method: 'POST',
      idempotent: true,
      path: this.#path('import'),
      json: input,
      options,
    });
  }

  revocations(query: { readonly after?: number; readonly waitSeconds?: number; } = {}, options?: RequestOptions): Promise<SdkResult<PoolRevocationPage>> {
    return this.#transport.json<PoolRevocationPage>({
      method: 'GET',
      path: this.#path('revocations'),
      query: { after: query.after?.toString(), waitSeconds: query.waitSeconds?.toString() },
      options,
    });
  }

  signUp(input: PoolSignUp, options?: RequestOptions): Promise<SdkResult<PoolSignUpResult>> {
    return this.#transport.json<PoolSignUpResult>({
      method: 'POST',
      path: this.#path('sign-up'),
      json: input,
      options,
    });
  }

  signIn(input: PoolSignIn, options?: RequestOptions): Promise<SdkResult<PoolSignInResult>> {
    return this.#transport.json<PoolSignInResult>({
      method: 'POST',
      path: this.#path('sign-in'),
      json: input,
      options,
    });
  }

  signInWithMfa(input: PoolMfaSignIn, options?: RequestOptions): Promise<SdkResult<PoolSignInResult>> {
    return this.#transport.json<PoolSignInResult>({
      method: 'POST',
      path: this.#path('sign-in', 'mfa'),
      json: input,
      options,
    });
  }

  signOut(refreshToken: string, options?: RequestOptions): Promise<SdkResult<PoolRevoked>> {
    return this.#transport.json<PoolRevoked>({
      method: 'POST',
      idempotent: true,
      path: this.#path('sign-out'),
      json: { refreshToken },
      options,
    });
  }

  refreshSession(refreshToken: string, client?: PoolClientInfo, options?: RequestOptions): Promise<SdkResult<PoolSessionTokens>> {
    return this.#transport.json<PoolSessionTokens>({
      method: 'POST',
      idempotent: true,
      path: this.#path('sessions', 'refresh'),
      json: { refreshToken, ...(client === undefined ? {} : { client }) },
      options,
    });
  }

  verifySession(accessToken: string, options?: RequestOptions): Promise<SdkResult<PoolVerifiedSession>> {
    return this.#transport.json<PoolVerifiedSession>({
      method: 'POST',
      idempotent: true,
      path: this.#path('sessions', 'verify'),
      json: { accessToken },
      options,
    });
  }

  changePassword(input: PoolPasswordChange, options?: RequestOptions): Promise<SdkResult<PoolSignInResult>> {
    return this.#transport.json<PoolSignInResult>({
      method: 'POST',
      path: this.#path('password', 'change'),
      json: input,
      options,
    });
  }

  startPasswordReset(identifier: string, client?: PoolClientInfo, options?: RequestOptions): Promise<SdkResult<PoolDeliveryResult>> {
    return this.#transport.json<PoolDeliveryResult>({
      method: 'POST',
      path: this.#path('password', 'forgot'),
      json: { identifier, ...(client === undefined ? {} : { client }) },
      options,
    });
  }

  resetPassword(input: PoolPasswordReset, options?: RequestOptions): Promise<SdkResult<PoolUser>> {
    return this.#transport.json<PoolUser>({
      method: 'POST',
      path: this.#path('password', 'reset'),
      json: input,
      options,
    });
  }

  startEmailVerification(identifier: string, client?: PoolClientInfo, options?: RequestOptions): Promise<SdkResult<PoolDeliveryResult>> {
    return this.#transport.json<PoolDeliveryResult>({
      method: 'POST',
      path: this.#path('email', 'verification'),
      json: { identifier, ...(client === undefined ? {} : { client }) },
      options,
    });
  }

  verifyEmail(input: PoolEmailVerification, options?: RequestOptions): Promise<SdkResult<PoolUser>> {
    return this.#transport.json<PoolUser>({
      method: 'POST',
      path: this.#path('email', 'verify'),
      json: input,
      options,
    });
  }

  startTotp(accessToken: string, options?: RequestOptions): Promise<SdkResult<PoolTotpSetup>> {
    return this.#transport.json<PoolTotpSetup>({
      method: 'POST',
      path: this.#path('totp', 'start'),
      json: { accessToken },
      options,
    });
  }

  confirmTotp(accessToken: string, code: string, options?: RequestOptions): Promise<SdkResult<PoolRecoveryCodes>> {
    return this.#transport.json<PoolRecoveryCodes>({
      method: 'POST',
      path: this.#path('totp', 'confirm'),
      json: { accessToken, code },
      options,
    });
  }

  renewRecoveryCodes(accessToken: string, code: string, options?: RequestOptions): Promise<SdkResult<PoolRecoveryCodes>> {
    return this.#transport.json<PoolRecoveryCodes>({
      method: 'POST',
      path: this.#path('totp', 'recovery-codes'),
      json: { accessToken, code },
      options,
    });
  }

  disableTotp(accessToken: string, code: string, options?: RequestOptions): Promise<SdkResult<PoolUser>> {
    return this.#transport.json<PoolUser>({
      method: 'POST',
      path: this.#path('totp', 'disable'),
      json: { accessToken, code },
      options,
    });
  }

  startPasskey(accessToken: string, options?: RequestOptions): Promise<SdkResult<PoolPasskeyCeremony>> {
    return this.#transport.json<PoolPasskeyCeremony>({
      method: 'POST',
      path: this.#path('passkeys', 'start'),
      json: { accessToken },
      options,
    });
  }

  finishPasskey(input: PoolPasskeyRegistration, options?: RequestOptions): Promise<SdkResult<PoolPasskey>> {
    return this.#transport.json<PoolPasskey>({
      method: 'POST',
      path: this.#path('passkeys', 'finish'),
      json: input,
      options,
    });
  }

  startPasskeySignIn(client?: PoolClientInfo, options?: RequestOptions): Promise<SdkResult<PoolPasskeyCeremony>> {
    return this.#transport.json<PoolPasskeyCeremony>({
      method: 'POST',
      path: this.#path('passkeys', 'sign-in', 'start'),
      json: { ...(client === undefined ? {} : { client }) },
      options,
    });
  }

  finishPasskeySignIn(input: PoolPasskeyAssertion, options?: RequestOptions): Promise<SdkResult<PoolSignInResult>> {
    return this.#transport.json<PoolSignInResult>({
      method: 'POST',
      path: this.#path('passkeys', 'sign-in', 'finish'),
      json: input,
      options,
    });
  }

  startPasskeyOn(accessToken: string, rpId: string, options?: RequestOptions): Promise<SdkResult<PoolPasskeyCeremony>> {
    return this.#transport.json<PoolPasskeyCeremony>({
      method: 'POST',
      path: this.#path('passkeys', 'start'),
      json: { accessToken, rpId },
      options,
    });
  }

  startPasskeySignInOn(rpId: string, client?: PoolClientInfo, options?: RequestOptions): Promise<SdkResult<PoolPasskeyCeremony>> {
    return this.#transport.json<PoolPasskeyCeremony>({
      method: 'POST',
      path: this.#path('passkeys', 'sign-in', 'start'),
      json: { rpId, ...(client === undefined ? {} : { client }) },
      options,
    });
  }

  startEmailSignIn(input: PoolEmailSignIn, options?: RequestOptions): Promise<SdkResult<PoolEmailSignInStart>> {
    return this.#transport.json<PoolEmailSignInStart>({
      method: 'POST',
      path: this.#path('email', 'sign-in', 'start'),
      json: input,
      options,
    });
  }

  finishEmailSignIn(input: PoolEmailSignInFinish, options?: RequestOptions): Promise<SdkResult<PoolSignInResult>> {
    return this.#transport.json<PoolSignInResult>({
      method: 'POST',
      path: this.#path('email', 'sign-in', 'finish'),
      json: input,
      options,
    });
  }

  listOwnSessions(accessToken: string, options?: RequestOptions): Promise<SdkResult<PoolSessionList>> {
    return this.#transport.json<PoolSessionList>({
      method: 'POST',
      idempotent: true,
      path: this.#path('account', 'sessions'),
      json: { accessToken },
      options,
    });
  }

  endOwnSession(accessToken: string, sessionId: string, options?: RequestOptions): Promise<SdkResult<PoolRevoked>> {
    return this.#transport.json<PoolRevoked>({
      method: 'POST',
      idempotent: true,
      path: this.#path('account', 'sessions', 'end'),
      json: { accessToken, sessionId },
      options,
    });
  }

  signOutEverywhere(accessToken: string, keepCurrent: boolean, options?: RequestOptions): Promise<SdkResult<PoolRevoked>> {
    return this.#transport.json<PoolRevoked>({
      method: 'POST',
      path: this.#path('account', 'sign-out-everywhere'),
      json: { accessToken, keepCurrent },
      options,
    });
  }

  updateOwnName(accessToken: string, name: string, options?: RequestOptions): Promise<SdkResult<PoolUser>> {
    return this.#transport.json<PoolUser>({
      method: 'POST',
      idempotent: true,
      path: this.#path('account', 'update'),
      json: { accessToken, name },
      options,
    });
  }

  listOwnPasskeys(accessToken: string, options?: RequestOptions): Promise<SdkResult<PoolPasskeyList>> {
    return this.#transport.json<PoolPasskeyList>({
      method: 'POST',
      idempotent: true,
      path: this.#path('account', 'passkeys'),
      json: { accessToken },
      options,
    });
  }

  deleteOwnPasskey(accessToken: string, passkeyId: string, options?: RequestOptions): Promise<SdkResult<PoolDeleted>> {
    return this.#transport.json<PoolDeleted>({
      method: 'POST',
      path: this.#path('account', 'passkeys', 'delete'),
      json: { accessToken, passkeyId },
      options,
    });
  }

  exportOwnAccount(accessToken: string, eventsCursor?: string, options?: RequestOptions): Promise<SdkResult<PoolAccountExport>> {
    return this.#transport.json<PoolAccountExport>({
      method: 'POST',
      path: this.#path('account', 'export'),
      json: { accessToken, ...(eventsCursor === undefined ? {} : { eventsCursor }) },
      options,
    });
  }

  startSocialSignIn(provider: string, redirectUri: string, client?: PoolClientInfo, options?: RequestOptions): Promise<SdkResult<PoolSocialStart>> {
    return this.#transport.json<PoolSocialStart>({
      method: 'POST',
      path: this.#path('social', provider, 'start'),
      json: { redirectUri, ...(client === undefined ? {} : { client }) },
      options,
    });
  }

  finishSocialSignIn(provider: string, input: PoolSocialFinish, options?: RequestOptions): Promise<SdkResult<PoolSignInResult>> {
    return this.#transport.json<PoolSignInResult>({
      method: 'POST',
      path: this.#path('social', provider, 'finish'),
      json: input,
      options,
    });
  }

  #path(...rest: readonly string[]): RequestPath {
    return pathOf('projects', this.projectId, 'user-pools', this.name, ...rest);
  }
}
