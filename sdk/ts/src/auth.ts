import { FeatureGatesClient } from './auth-features.js';
import {
  getAccountSummary,
  listSocialIdentities,
  unlinkSocialIdentity,
  type AccountStepUp,
  type AccountStepUpRequirements,
  type AccountSummary,
  type SocialIdentityList,
  type SocialIdentityUnlinked,
  completeMfaChallenge,
  confirmMfa,
  disableMfa,
  exportAccountData,
  getMfaStatus,
  isMfaChallenge,
  setupMfa,
  stepUpBody,
  type AccountExport,
  type LoginResponse,
  type MfaChallengeInput,
  type MfaConfirmation,
  type MfaDisabled,
  type MfaDisableInput,
  type MfaSetup,
  type MfaStatus,
} from './auth-mfa.js';
import { buildUrl, pathOf, unwrapItems, type RequestOptions, type Transport } from './http.js';
import { fail, ok, type SdkResult } from './result.js';
import type { AuthResponse, DeletedResponse, LoginRequest, LogoutResponse, RegisterRequest, UserInfo } from './types.js';
import type {
  AccountDeletedResponse,
  ChangePasswordRequest,
  EmailVerifiedResponse,
  ForgotPasswordRequest,
  ForgotPasswordResponse,
  PasswordChangedResponse,
  PasswordResetResponse,
  ResendVerificationResponse,
  ResetPasswordRequest,
  VerifyEmailRequest,
  SessionInfo,
  SessionsRevokedResponse,
  SocialProvider,
  UpdateProfileRequest,
} from './types-account.js';

export interface SessionOptions extends RequestOptions {
  readonly persistToken?: boolean;
}

export class AuthClient {
  readonly #transport: Transport;

  constructor(transport: Transport) {
    this.#transport = transport;
  }

  features(projectId: string): FeatureGatesClient {
    return new FeatureGatesClient(this.#transport, projectId);
  }

  async register(input: RegisterRequest, options?: SessionOptions): Promise<SdkResult<AuthResponse>> {
    const result = await this.#transport.json<AuthResponse>({
      method: 'POST',
      path: '/auth/register',
      json: { email: input.email, password: input.password, name: input.name },
      options,
    });
    if (result.ok && options?.persistToken === true) {
      this.#transport.setToken(result.data.token);
    }
    return result;
  }

  async login(input: LoginRequest, options?: SessionOptions): Promise<SdkResult<LoginResponse>> {
    const result = await this.#transport.json<LoginResponse>({
      method: 'POST',
      path: '/auth/login',
      json: { email: input.email, password: input.password },
      options,
    });
    if (result.ok && !isMfaChallenge(result.data) && options?.persistToken === true) {
      this.#transport.setToken(result.data.token);
    }
    return result;
  }

  async completeMfaChallenge(input: MfaChallengeInput, options?: SessionOptions): Promise<SdkResult<AuthResponse>> {
    const result = await completeMfaChallenge(this.#transport, input, options);
    if (result.ok && options?.persistToken === true) {
      this.#transport.setToken(result.data.token);
    }
    return result;
  }

  getMfaStatus(options?: RequestOptions): Promise<SdkResult<MfaStatus>> {
    return getMfaStatus(this.#transport, options);
  }

  setupMfa(options?: RequestOptions): Promise<SdkResult<MfaSetup>> {
    return setupMfa(this.#transport, options);
  }

  confirmMfa(code: string, options?: RequestOptions): Promise<SdkResult<MfaConfirmation>> {
    return confirmMfa(this.#transport, code, options);
  }

  disableMfa(input: MfaDisableInput, options?: RequestOptions): Promise<SdkResult<MfaDisabled>> {
    return disableMfa(this.#transport, input, options);
  }

  getSummary(options?: RequestOptions): Promise<SdkResult<AccountSummary>> {
    return getAccountSummary(this.#transport, options);
  }

  listSocialIdentities(options?: RequestOptions): Promise<SdkResult<SocialIdentityList>> {
    return listSocialIdentities(this.#transport, options);
  }

  unlinkSocialIdentity(provider: string, options?: RequestOptions): Promise<SdkResult<SocialIdentityUnlinked>> {
    return unlinkSocialIdentity(this.#transport, provider, options);
  }

  getStepUpRequirements(options?: RequestOptions): Promise<SdkResult<AccountStepUpRequirements>> {
    return this.#transport.json<AccountStepUpRequirements>({ method: 'GET', path: '/auth/me/step-up', options });
  }

  exportAccountData(options?: RequestOptions & { readonly stepUp?: AccountStepUp }): Promise<SdkResult<AccountExport>> {
    return exportAccountData(this.#transport, options);
  }

  async logout(options?: SessionOptions): Promise<SdkResult<LogoutResponse>> {
    const result = await this.#transport.json<LogoutResponse>({ method: 'POST', path: '/auth/logout', options });
    if (result.ok && options?.persistToken !== false) {
      this.#transport.setToken(null);
    }
    return result;
  }

  async logoutAll(options?: SessionOptions): Promise<SdkResult<SessionsRevokedResponse>> {
    const result = await this.#transport.json<SessionsRevokedResponse>({ method: 'POST', path: '/auth/logout-all', options });
    if (result.ok && options?.persistToken !== false) {
      this.#transport.setToken(null);
    }
    return result;
  }

  me(options?: RequestOptions): Promise<SdkResult<UserInfo>> {
    return this.#transport.json<UserInfo>({ method: 'GET', path: '/auth/me', options });
  }

  updateMe(input: UpdateProfileRequest, options?: RequestOptions): Promise<SdkResult<UserInfo>> {
    return this.#transport.json<UserInfo>({ method: 'PATCH', path: '/auth/me', json: { name: input.name }, options });
  }

  async deleteMe(options?: SessionOptions & { readonly stepUp?: AccountStepUp }): Promise<SdkResult<AccountDeletedResponse>> {
    const result = await this.#transport.json<AccountDeletedResponse>({
      method: 'DELETE',
      path: '/auth/me',
      ...(options?.stepUp === undefined ? {} : { json: stepUpBody(options.stepUp) }),
      options,
    });
    if (result.ok && options?.persistToken !== false) {
      this.#transport.setToken(null);
    }
    return result;
  }

  changePassword(input: ChangePasswordRequest, options?: RequestOptions): Promise<SdkResult<PasswordChangedResponse>> {
    return this.#transport.json<PasswordChangedResponse>({
      method: 'POST',
      path: '/auth/password',
      json: { currentPassword: input.currentPassword, newPassword: input.newPassword },
      options,
    });
  }

  verifyEmail(input: VerifyEmailRequest, options?: RequestOptions): Promise<SdkResult<EmailVerifiedResponse>> {
    return this.#transport.json<EmailVerifiedResponse>({
      method: 'POST',
      path: '/auth/verify-email',
      json: { token: input.token },
      options,
    });
  }

  resendVerification(options?: RequestOptions): Promise<SdkResult<ResendVerificationResponse>> {
    return this.#transport.json<ResendVerificationResponse>({ method: 'POST', path: '/auth/resend-verification', options });
  }

  forgotPassword(input: ForgotPasswordRequest, options?: RequestOptions): Promise<SdkResult<ForgotPasswordResponse>> {
    return this.#transport.json<ForgotPasswordResponse>({
      method: 'POST',
      path: '/auth/forgot-password',
      json: { email: input.email },
      options,
    });
  }

  resetPassword(input: ResetPasswordRequest, options?: RequestOptions): Promise<SdkResult<PasswordResetResponse>> {
    return this.#transport.json<PasswordResetResponse>({
      method: 'POST',
      path: '/auth/reset-password',
      json: { token: input.token, newPassword: input.newPassword },
      options,
    });
  }

  listSessions(options?: RequestOptions): Promise<SdkResult<SessionInfo[]>> {
    return this.#transport
      .json<unknown>({ method: 'GET', path: '/auth/sessions', options })
      .then((result) => unwrapItems<SessionInfo>(result));
  }

  revokeSession(sessionId: string, options?: RequestOptions): Promise<SdkResult<DeletedResponse>> {
    return this.#transport.json<DeletedResponse>({ method: 'DELETE', idempotent: true, path: pathOf('auth', 'sessions', sessionId), options });
  }

  socialStartUrl(provider: SocialProvider, next?: string): SdkResult<string> {
    const path = pathOf('auth', 'social', provider, 'start');
    if (typeof path !== 'string') {
      return fail(path.invalid);
    }
    return ok(buildUrl(this.#transport.baseUrl, path, { next: next === undefined || next === '' ? undefined : next }));
  }
}
