import type { PlanLimits, ProjectUsage } from './types.js';

export interface Page<T> {
  readonly items: readonly T[];
  readonly nextCursor: string | null;
}

export interface ChangePasswordRequest {
  readonly currentPassword: string;
  readonly newPassword: string;
}

export interface PasswordChangedResponse {
  readonly changed: boolean;
  readonly revokedSessions: number;
}

export interface VerifyEmailRequest {
  readonly token: string;
}

export interface EmailVerifiedResponse {
  readonly verified: boolean;
}

export interface ResendVerificationResponse {
  readonly sent: boolean;
  readonly alreadyVerified: boolean;
}

export interface ForgotPasswordRequest {
  readonly email: string;
}

export interface ForgotPasswordResponse {
  readonly accepted: boolean;
  readonly message: string;
}

export interface ResetPasswordRequest {
  readonly token: string;
  readonly newPassword: string;
}

export interface PasswordResetResponse {
  readonly reset: boolean;
  readonly revokedSessions: number;
}

export interface UpdateProfileRequest {
  readonly name: string;
}

export interface SessionInfo {
  readonly id: string;
  readonly createdAt: string;
  readonly expiresAt: string;
  readonly current: boolean;
  readonly browser?: string | null;
  readonly system?: string | null;
  readonly country?: string | null;
}

export interface SessionsRevokedResponse {
  readonly revoked: number;
}

export interface AccountDeletedResponse {
  readonly id: string;
  readonly deletedProjects: number;
  readonly deleted: boolean;
}

export type SocialProvider = 'google' | 'github' | (string & {});

export interface UpdateProjectRequest {
  readonly name: string;
}

export type ApiKeyScope = 'read' | 'write' | 'admin';

export interface UpdateOAuthClientRequest {
  readonly name?: string;
  readonly redirectUris?: readonly string[];
}

export interface OAuthClientCredentials {
  readonly clientId: string;
  readonly clientSecret?: string;
}

export interface ExchangeCodeRequest extends OAuthClientCredentials {
  readonly code: string;
  readonly redirectUri: string;
  readonly codeVerifier: string;
}

export interface RefreshTokenRequest extends OAuthClientCredentials {
  readonly refreshToken: string;
  readonly scope?: string;
}

export type OAuthTokenTypeHint = 'access_token' | 'refresh_token';

export interface RevokeTokenRequest extends OAuthClientCredentials {
  readonly token: string;
  readonly tokenTypeHint?: OAuthTokenTypeHint;
}

export interface OAuthTokenResponse {
  readonly access_token: string;
  readonly token_type: string;
  readonly expires_in: number;
  readonly refresh_token?: string;
  readonly id_token?: string;
  readonly scope: string;
}

export interface OidcUserInfo {
  readonly sub: string;
  readonly email?: string;
  readonly email_verified?: boolean;
  readonly name?: string;
}

export interface OAuthRevokeResponse {
  readonly revoked: boolean;
}

export interface SetRequestBudget {
  readonly period: string;
  readonly planSlug: 'pro';
  readonly rateCentsPerMillion: number;
  readonly capCents: number;
}

export interface RequestBudget {
  readonly rateCentsPerMillion: number;
  readonly capCents: number;
  readonly requestLimit: number;
  readonly extraRequests: number;
  readonly estimatedExtraCents: number;
  readonly stopped: boolean;
}

export interface SetStorageBudget {
  readonly planSlug: 'pro';
  readonly rateCentsPerGiBMonth: number;
  readonly extraGiB: number;
}

export interface StorageBudget {
  readonly rateCentsPerGiBMonth: number;
  readonly extraGiB: number;
  readonly minExtraGiB: number;
  readonly maxExtraGiB: number;
  readonly includedBytes: number;
  readonly storageLimitBytes: number;
  readonly billableBytes: number;
  readonly billedByteHours: number;
  readonly estimatedExtraCents: number;
  readonly maxMonthlyCents: number;
}

export interface AccountUsage {
  readonly requestBudget?: RequestBudget | null;
  readonly storageBudget?: StorageBudget | null;
  readonly requestAlertPercent?: 80 | 90 | 100 | null;
  readonly storageAlertPercent?: 80 | 90 | 100 | null;
  readonly spendingCapsBlockedReason?: string | null;
  readonly estimatedMonthlyCostCents?: number | null;
  readonly userId: string;
  readonly period: string;
  readonly planSlug: string;
  readonly effectivePlanSlug: string;
  readonly subscriptionStatus: string;
  readonly projectsCount: number;
  readonly databasesCount: number;
  readonly bucketsCount: number;
  readonly objectsCount: number;
  readonly apiKeysCount: number;
  readonly objectBytes: number;
  readonly functionCodeBytes?: number;
  readonly databaseBytes: number;
  readonly backupBytes: number;
  readonly storageBytes: number;
  readonly monthlyRequests: number;
  readonly monthlyRowsRead?: number;
  readonly monthlyRowsWritten?: number;
  readonly monthlyFrames?: number;
  readonly monthlyBytesIn?: number;
  readonly monthlyBytesOut?: number;
  readonly limits: PlanLimits;
  readonly items: readonly ProjectUsage[];
}

export interface TieringCapability {
  readonly enabled: boolean;
  readonly coldStore: 'none' | 'local' | 's3' | (string & {});
}

export interface BackupsCapability {
  readonly enabled: boolean;
  readonly storage: string;
  readonly scheduled: boolean;
  readonly maxPerDatabase: number;
  readonly maxBytes: number;
}

export interface RealtimeCapability {
  readonly enabled: boolean;
  readonly transport: string;
  readonly eventIdFormat: 'v0' | (string & {});
  readonly maxPerProject: number;
  readonly maxPerCaller: number;
}

export interface WebhooksCapability {
  readonly enabled: boolean;
  readonly maxPerProject: number;
  readonly maxAttempts: number;
  readonly events: readonly string[];
}

export interface AnalyticsCapability {
  readonly enabled: boolean;
  readonly flushIntervalSeconds: number;
  readonly minuteRetentionHours: number;
  readonly hourRetentionDays: number;
}

export interface BillingCapability {
  readonly enabled: boolean;
  readonly provider: string;
}

export interface OAuthCapability {
  readonly enabled: boolean;
  readonly issuer: string;
  readonly socialProviders: readonly string[];
}

export interface DiscoveryLimits {
  readonly maxObjectBytes: number;
  readonly maxRequestBodyBytes: number;
  readonly authRateLimitPerMinute: number;
}

export interface LiveCapability {
  readonly enabled: boolean;
  readonly protocol: string;
  readonly maxQueriesPerStream: number;
  readonly maxRowsPerQuery: number;
  readonly formats: readonly string[];
  readonly consistency: string;
}

export interface DiscoveryCapabilities {
  readonly tiering: TieringCapability;
  readonly backups: BackupsCapability;
  readonly realtime: RealtimeCapability;
  readonly webhooks: WebhooksCapability;
  readonly analytics: AnalyticsCapability;
  readonly billing: BillingCapability;
  readonly oAuth: OAuthCapability;
  readonly limits: DiscoveryLimits;
  readonly live?: LiveCapability;
  readonly email?: boolean;
}
