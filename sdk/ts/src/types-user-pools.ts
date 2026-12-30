import type { JsonObject } from './types.js';

export interface UserPoolPasskeySettings {
  readonly rpId: string;
  readonly rpName: string;
  readonly origins: readonly string[];
}

export interface UserPoolSettings {
  readonly displayName?: string | undefined;
  readonly signUpEnabled: boolean;
  readonly requireVerifiedEmail: boolean;
  readonly emailSignInEnabled: boolean;
  readonly minPasswordLength: number;
  readonly accessTokenSeconds: number;
  readonly sessionIdleSeconds: number;
  readonly sessionMaxSeconds: number;
  readonly maxSessionsPerUser: number;
  readonly passkeys?: UserPoolPasskeySettings | undefined;
  readonly redirectUris: readonly string[];
}

export interface UserPoolProvider {
  readonly clientId: string;
  readonly clientSecret: string;
}

export interface SaveUserPoolOptions {
  readonly regions?: readonly string[] | undefined;
  readonly displayName?: string | undefined;
  readonly signUpEnabled?: boolean | undefined;
  readonly requireVerifiedEmail?: boolean | undefined;
  readonly emailSignInEnabled?: boolean | undefined;
  readonly minPasswordLength?: number | undefined;
  readonly accessTokenSeconds?: number | undefined;
  readonly sessionIdleSeconds?: number | undefined;
  readonly sessionMaxSeconds?: number | undefined;
  readonly maxSessionsPerUser?: number | undefined;
  readonly passkeys?: UserPoolPasskeySettings | undefined;
  readonly redirectUris?: readonly string[] | undefined;
  readonly providers?: Readonly<Record<string, UserPoolProvider | null>> | undefined;
}

export interface UserPoolInfo {
  readonly name: string;
  readonly projectId: string;
  readonly issuer: string;
  readonly regions: readonly string[];
  readonly createdAt: string;
  readonly settings?: UserPoolSettings | undefined;
  readonly providers?: Readonly<Record<string, string>> | undefined;
}

export interface PoolClientInfo {
  readonly ip?: string | undefined;
  readonly userAgent?: string | undefined;
}

export interface PoolUser {
  readonly id: string;
  readonly email?: string | undefined;
  readonly emailVerified: boolean;
  readonly username?: string | undefined;
  readonly name?: string | undefined;
  readonly metadata?: JsonObject | undefined;
  readonly disabled: boolean;
  readonly hasPassword: boolean;
  readonly mfaEnabled: boolean;
  readonly createdAt: string;
  readonly updatedAt: string;
  readonly disabledAt?: string | undefined;
  readonly lastSignInAt?: string | undefined;
  readonly pendingEmail?: string | undefined;
  readonly recoveryCodesLeft?: number | undefined;
}

export interface PoolUserPage {
  readonly items: readonly PoolUser[];
  readonly nextCursor?: string | undefined;
}

export interface CreatePoolUser {
  readonly id?: string | undefined;
  readonly email?: string | undefined;
  readonly emailVerified?: boolean | undefined;
  readonly username?: string | undefined;
  readonly name?: string | undefined;
  readonly password?: string | undefined;
  readonly metadata?: JsonObject | undefined;
}

export interface UpdatePoolUser {
  readonly email?: string | undefined;
  readonly emailVerified?: boolean | undefined;
  readonly username?: string | undefined;
  readonly name?: string | undefined;
  readonly password?: string | undefined;
  readonly metadata?: JsonObject | undefined;
}

export interface PoolSession {
  readonly id: string;
  readonly userId: string;
  readonly authenticatedAt: string;
  readonly lastUsedAt: string;
  readonly expiresAt: string;
  readonly methods: readonly string[];
  readonly client?: PoolClientInfo | undefined;
}

export interface PoolSessionTokens {
  readonly sessionId: string;
  readonly accessToken: string;
  readonly accessTokenExpiresAt: string;
  readonly refreshToken: string;
  readonly refreshTokenExpiresAt: string;
}

export interface PoolMfaChallenge {
  readonly token: string;
  readonly expiresAt: string;
  readonly methods: readonly string[];
}

export interface PoolSignInResult {
  readonly status: 'signed_in' | 'mfa_required';
  readonly user?: PoolUser | undefined;
  readonly session?: PoolSessionTokens | undefined;
  readonly challenge?: PoolMfaChallenge | undefined;
  readonly created: boolean;
}

export interface PoolDelivery {
  readonly to: string;
  readonly userId: string;
  readonly token: string;
  readonly expiresAt: string;
}

export interface PoolSignUp {
  readonly email?: string | undefined;
  readonly username?: string | undefined;
  readonly password: string;
  readonly name?: string | undefined;
  readonly metadata?: JsonObject | undefined;
  readonly client?: PoolClientInfo | undefined;
}

export interface PoolSignUpResult {
  readonly user: PoolUser;
  readonly verification?: PoolDelivery | undefined;
  readonly session?: PoolSessionTokens | undefined;
}

export interface PoolSignIn {
  readonly identifier: string;
  readonly password: string;
  readonly client?: PoolClientInfo | undefined;
}

export interface PoolMfaSignIn {
  readonly challengeToken: string;
  readonly code: string;
  readonly client?: PoolClientInfo | undefined;
}

export interface PoolVerifiedSession {
  readonly user: PoolUser;
  readonly session: PoolSession;
}

export interface PoolPasswordChange {
  readonly accessToken: string;
  readonly currentPassword?: string | undefined;
  readonly newPassword: string;
}

export interface PoolPasswordReset {
  readonly token: string;
  readonly newPassword: string;
  readonly client?: PoolClientInfo | undefined;
}

export interface PoolEmailVerification {
  readonly token: string;
  readonly accessToken?: string | undefined;
  readonly password?: string | undefined;
}

export interface PoolTotpSetup {
  readonly secret: string;
  readonly uri: string;
}

export interface PoolPasskey {
  readonly id: string;
  readonly name: string;
  readonly createdAt: string;
  readonly lastUsedAt?: string | undefined;
  readonly rpId?: string | undefined;
}

export interface PoolPasskeyCeremony {
  readonly challengeToken: string;
  readonly publicKey: JsonObject;
  readonly expiresAt: string;
}

export interface PoolPasskeyRegistration {
  readonly accessToken: string;
  readonly challengeToken: string;
  readonly credentialId: string;
  readonly clientDataJson: string;
  readonly attestationObject: string;
  readonly name?: string | undefined;
}

export interface PoolPasskeyAssertion {
  readonly challengeToken: string;
  readonly credentialId: string;
  readonly clientDataJson: string;
  readonly authenticatorData: string;
  readonly signature: string;
  readonly client?: PoolClientInfo | undefined;
}

export interface PoolEmailSignIn {
  readonly identifier: string;
  readonly signUp?: boolean | undefined;
  readonly client?: PoolClientInfo | undefined;
}

export interface PoolEmailSignInDelivery {
  readonly to: string;
  readonly userId?: string | undefined;
  readonly token: string;
  readonly code: string;
  readonly expiresAt: string;
}

export interface PoolEmailSignInStart {
  readonly challengeToken: string;
  readonly expiresAt: string;
  readonly delivery?: PoolEmailSignInDelivery | undefined;
}

export interface PoolEmailSignInFinish {
  readonly token?: string | undefined;
  readonly challengeToken?: string | undefined;
  readonly code?: string | undefined;
  readonly client?: PoolClientInfo | undefined;
}

export interface PoolPasskeyDomainPage {
  readonly items: readonly UserPoolPasskeySettings[];
  readonly nextCursor?: string | undefined;
}

export interface PoolAccountExport {
  readonly user: PoolUser;
  readonly sessions: readonly PoolSession[];
  readonly passkeys: readonly PoolPasskey[];
  readonly identities: readonly PoolImportIdentity[];
  readonly tenants: readonly PoolTenantLink[];
  readonly events: readonly PoolEvent[];
  readonly nextEventsCursor?: string | undefined;
}

export interface PoolSocialStart {
  readonly authorizationUrl: string;
  readonly state: string;
  readonly expiresAt: string;
}

export interface PoolSocialFinish {
  readonly state: string;
  readonly code: string;
  readonly client?: PoolClientInfo | undefined;
}

export interface PoolTenantLink {
  readonly tenantId: string;
  readonly role?: string | undefined;
  readonly linkedAt: string;
}

export interface PoolEvent {
  readonly id: string;
  readonly type: string;
  readonly userId?: string | undefined;
  readonly sessionId?: string | undefined;
  readonly ip?: string | undefined;
  readonly detail?: string | undefined;
  readonly at: string;
}

export interface PoolEventPage {
  readonly items: readonly PoolEvent[];
  readonly nextCursor?: string | undefined;
}

export interface PoolRevocation {
  readonly sequence: number;
  readonly sessionId: string;
  readonly userId: string;
  readonly reason: string;
  readonly revokedAt: string;
}

export interface PoolRevocationPage {
  readonly items: readonly PoolRevocation[];
  readonly cursor: number;
  readonly reset: boolean;
}

export interface PoolPublicKey {
  readonly kid: string;
  readonly crv: string;
  readonly x: string;
  readonly y: string;
}

export interface PoolImportPasskey {
  readonly credentialId: string;
  readonly publicKeyCose: string;
  readonly signCount?: number | undefined;
  readonly name?: string | undefined;
  readonly createdAt?: string | undefined;
  readonly rpId?: string | undefined;
}

export interface PoolImportIdentity {
  readonly provider: string;
  readonly subject: string;
}

export interface PoolImportUser {
  readonly id?: string | undefined;
  readonly email?: string | undefined;
  readonly emailVerified?: boolean | undefined;
  readonly username?: string | undefined;
  readonly name?: string | undefined;
  readonly metadata?: JsonObject | undefined;
  readonly passwordHash?: string | undefined;
  readonly disabled?: boolean | undefined;
  readonly totpSecret?: string | undefined;
  readonly recoveryCodeHashes?: readonly string[] | undefined;
  readonly passkeys?: readonly PoolImportPasskey[] | undefined;
  readonly identities?: readonly PoolImportIdentity[] | undefined;
  readonly createdAt?: string | undefined;
}

export interface PoolImportRow {
  readonly index: number;
  readonly status: string;
  readonly id?: string | undefined;
  readonly code?: string | undefined;
  readonly message?: string | undefined;
}

export interface PoolImportResult {
  readonly created: number;
  readonly updated: number;
  readonly unchanged: number;
  readonly failed: number;
  readonly rows: readonly PoolImportRow[];
}

export interface PoolExportPage {
  readonly users: readonly PoolImportUser[];
  readonly nextCursor?: string | undefined;
}

export interface UserPoolList {
  readonly items: readonly UserPoolInfo[];
}

export interface PoolSessionList {
  readonly items: readonly PoolSession[];
}

export interface PoolPasskeyList {
  readonly items: readonly PoolPasskey[];
}

export interface PoolTenantLinkList {
  readonly items: readonly PoolTenantLink[];
}

export interface PoolPublicKeys {
  readonly keys: readonly PoolPublicKey[];
}

export interface PoolDeleted {
  readonly id: string;
  readonly deleted: boolean;
}

export interface PoolRevoked {
  readonly sessions: number;
}

export interface PoolDeliveryResult {
  readonly delivery?: PoolDelivery | undefined;
}

export interface PoolRecoveryCodes {
  readonly recoveryCodes: readonly string[];
}

export interface PoolPasskeyDomain {
  readonly rpName: string;
  readonly origins: readonly string[];
}

export interface PoolImportRequest {
  readonly users: readonly PoolImportUser[];
  readonly updateExisting?: boolean | undefined;
  readonly replaceUnverified?: boolean | undefined;
}
