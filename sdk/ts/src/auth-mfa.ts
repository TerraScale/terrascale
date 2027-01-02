import { pathOf, type RequestOptions, type Transport } from './http.js';
import type { SdkResult } from './result.js';
import type { AuthResponse, UserInfo } from './types.js';
import type { AccountUsage } from './types-account.js';

export interface MfaStatus {
  readonly enabled: boolean;
  readonly recoveryCodesRemaining: number;
  readonly enabledAt?: string | null;
}

export interface MfaSetup {
  readonly secret: string;
  readonly otpauthUri: string;
  readonly recoveryCodes: readonly string[];
}

export interface MfaConfirmation {
  readonly enabled: boolean;
  readonly recoveryCodesRemaining: number;
}

export interface MfaDisabled {
  readonly enabled: boolean;
}

export interface MfaDisableInput {
  readonly password?: string;
  readonly code: string;
}

export interface MfaChallengeInput {
  readonly challengeToken: string;
  readonly code: string;
}

export interface MfaChallengeResponse {
  readonly mfaRequired: true;
  readonly challengeToken: string;
}

export type LoginResponse = AuthResponse | MfaChallengeResponse;

export function isMfaChallenge(response: LoginResponse): response is MfaChallengeResponse {
  return response.mfaRequired === true;
}

export interface AccountStepUp {
  readonly password?: string;
  readonly code?: string;
}

export interface AccountStepUpRequirements {
  readonly passwordRequired: boolean;
  readonly codeRequired: boolean;
  readonly signInRequired: boolean;
  readonly recentSignInUntil?: string | null;
}

export function stepUpBody(input: AccountStepUp): AccountStepUp {
  return {
    ...(input.password === undefined ? {} : { password: input.password }),
    ...(input.code === undefined ? {} : { code: input.code }),
  };
}

export interface AccountExportProfile {
  readonly id: string;
  readonly email: string;
  readonly name: string;
  readonly createdAt: string;
  readonly emailVerified: boolean;
  readonly mfaEnabled: boolean;
}

export interface AccountExportSession {
  readonly id: string;
  readonly createdAt: string;
  readonly expiresAt: string;
  readonly browser?: string | null;
  readonly system?: string | null;
  readonly country?: string | null;
}

export interface AccountExportOAuthClient {
  readonly id: string;
  readonly projectId: string;
  readonly clientId: string;
  readonly name: string;
  readonly redirectUris: readonly string[];
  readonly scopes: string;
  readonly isPublic: boolean;
  readonly createdAt: string;
}

export interface AccountExportApiKey {
  readonly id: string;
  readonly name: string;
  readonly prefix: string;
  readonly scopes?: readonly string[] | null;
  readonly createdAt: string;
  readonly expiresAt?: string | null;
  readonly lastUsedAt?: string | null;
}

export interface AccountExportNamedResource {
  readonly tenantId?: string | null;
  readonly id: string;
  readonly name: string;
  readonly createdAt: string;
}

export interface AccountExportWebhook {
  readonly id: string;
  readonly url: string;
  readonly events: readonly string[];
  readonly enabled: boolean;
  readonly description?: string | null;
  readonly createdAt: string;
  readonly updatedAt: string;
}

export interface AccountExportProject {
  readonly id: string;
  readonly name: string;
  readonly createdAt: string;
  readonly apiKeys: readonly AccountExportApiKey[];
  readonly databases: readonly AccountExportNamedResource[];
  readonly buckets: readonly AccountExportNamedResource[];
  readonly webhooks: readonly AccountExportWebhook[];
}

export interface AccountExportSubscription {
  readonly planSlug: string;
  readonly planName: string;
  readonly status: string;
  readonly currentPeriodEnd?: string | null;
  readonly cancelAtPeriodEnd: boolean;
}

export interface AccountExport {
  readonly exportedAt: string;
  readonly account: AccountExportProfile;
  readonly sessions: readonly AccountExportSession[];
  readonly oauthClients: readonly AccountExportOAuthClient[];
  readonly projects: readonly AccountExportProject[];
  readonly subscription?: AccountExportSubscription | null;
  readonly usage?: AccountUsage | null;
  readonly memberships?: readonly AccountExportMembership[];
}

export interface AccountExportMembership {
  readonly projectId: string;
  readonly projectName: string;
  readonly role: string;
  readonly joinedAt: string;
}

export interface AccountSummary {
  readonly user: UserInfo;
  readonly mfaEnabled: boolean;
  readonly linkedProviders: readonly string[];
  readonly planSlug: string;
  readonly planName: string;
  readonly subscriptionStatus: string;
  readonly cancelAtPeriodEnd: boolean;
  readonly currentPeriodEnd?: string | null;
  readonly ownedProjects: number;
  readonly sharedProjects: number;
}

export interface SocialIdentity {
  readonly provider: string;
  readonly email: string;
  readonly createdAt: string;
}

export interface SocialIdentityList {
  readonly items: readonly SocialIdentity[];
  readonly availableProviders: readonly string[];
}

export interface SocialIdentityUnlinked {
  readonly provider: string;
  readonly unlinked: boolean;
}

export function getAccountSummary(transport: Transport, options?: RequestOptions): Promise<SdkResult<AccountSummary>> {
  return transport.json<AccountSummary>({ method: 'GET', path: '/auth/me/summary', options });
}

export function listSocialIdentities(transport: Transport, options?: RequestOptions): Promise<SdkResult<SocialIdentityList>> {
  return transport.json<SocialIdentityList>({ method: 'GET', path: '/auth/social', options });
}

export function unlinkSocialIdentity(transport: Transport, provider: string, options?: RequestOptions): Promise<SdkResult<SocialIdentityUnlinked>> {
  return transport.json<SocialIdentityUnlinked>({ method: 'DELETE', idempotent: true, path: pathOf('auth', 'social', provider), options });
}

export function getMfaStatus(transport: Transport, options?: RequestOptions): Promise<SdkResult<MfaStatus>> {
  return transport.json<MfaStatus>({ method: 'GET', path: '/auth/mfa', options });
}

export function setupMfa(transport: Transport, options?: RequestOptions): Promise<SdkResult<MfaSetup>> {
  return transport.json<MfaSetup>({ method: 'POST', path: '/auth/mfa/setup', options });
}

export function confirmMfa(transport: Transport, code: string, options?: RequestOptions): Promise<SdkResult<MfaConfirmation>> {
  return transport.json<MfaConfirmation>({ method: 'POST', path: '/auth/mfa/confirm', json: { code }, options });
}

export function disableMfa(transport: Transport, input: MfaDisableInput, options?: RequestOptions): Promise<SdkResult<MfaDisabled>> {
  return transport.json<MfaDisabled>({
    method: 'POST',
    path: '/auth/mfa/disable',
    json: { password: input.password ?? null, code: input.code },
    options,
  });
}

export function completeMfaChallenge(
  transport: Transport,
  input: MfaChallengeInput,
  options?: RequestOptions,
): Promise<SdkResult<AuthResponse>> {
  return transport.json<AuthResponse>({
    method: 'POST',
    path: '/auth/mfa/challenge',
    json: { challengeToken: input.challengeToken, code: input.code },
    options,
  });
}

export function exportAccountData(transport: Transport, options?: RequestOptions & { readonly stepUp?: AccountStepUp }): Promise<SdkResult<AccountExport>> {
  if (options?.stepUp !== undefined) {
    return transport.json<AccountExport>({ method: 'POST', path: '/auth/me/export', json: stepUpBody(options.stepUp), options });
  }
  return transport.json<AccountExport>({ method: 'GET', path: '/auth/me/export', options });
}
