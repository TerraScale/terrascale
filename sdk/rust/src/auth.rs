use reqwest::Method;
use serde_json::{json, Value};

use crate::auth_features::FeatureGates;
use crate::error::{SdkError, SdkResult};
use crate::models::{DeletedResponse, ItemsEnvelope};
use crate::models_account::{
    AccountDeletedResponse, AccountStepUpRequirements, AccountSummary, AuthResponse, EmailVerifiedResponse, ForgotPasswordResponse, LoginResponse, LogoutResponse,
    MfaConfirmation, MfaDisabled, MfaSetup, MfaStatus, PasswordChangedResponse, PasswordResetResponse, RawLoginResponse,
    ResendVerificationResponse, SessionInfo, SessionsRevokedResponse, SocialIdentityList, SocialIdentityUnlinked, UserInfo,
};
use crate::path::{build_url, path_of};
use crate::transport::{Call, RequestOptions, Transport};

#[derive(Debug, Clone)]
pub struct Auth {
    transport: Transport,
}

impl Auth {
    pub(crate) fn new(transport: Transport) -> Self {
        Self { transport }
    }

    pub fn features(&self, project_id: &str) -> FeatureGates {
        FeatureGates::new(self.transport.clone(), project_id)
    }

    fn persist(&self, persist: bool, token: Option<&str>) -> SdkResult<()> {
        if persist {
            self.transport.set_token(token)?;
        }
        Ok(())
    }

    pub async fn register(&self, email: &str, password: &str, name: &str, persist_token: bool, options: Option<&RequestOptions>) -> SdkResult<AuthResponse> {
        let body = json!({ "email": email, "password": password, "name": name });
        let response: AuthResponse = self.transport.json(Call::post(String::from("/auth/register"), options).json(&body)?).await?;
        self.persist(persist_token, Some(&response.token))?;
        Ok(response)
    }

    pub async fn login(&self, email: &str, password: &str, persist_token: bool, options: Option<&RequestOptions>) -> SdkResult<LoginResponse> {
        let body = json!({ "email": email, "password": password });
        let raw: RawLoginResponse = self.transport.json(Call::post(String::from("/auth/login"), options).json(&body)?).await?;
        if raw.mfa_required == Some(true) {
            return Ok(LoginResponse::MfaRequired { challenge_token: raw.challenge_token.unwrap_or_default() });
        }
        let token = raw.token.ok_or_else(|| SdkError::parse_error("Expected a \"token\" in the login response."))?;
        self.persist(persist_token, Some(&token))?;
        Ok(LoginResponse::Authenticated(AuthResponse { token, user: raw.user.unwrap_or_default() }))
    }

    pub async fn complete_mfa_challenge(&self, challenge_token: &str, code: &str, persist_token: bool, options: Option<&RequestOptions>) -> SdkResult<AuthResponse> {
        let body = json!({ "challengeToken": challenge_token, "code": code });
        let response: AuthResponse = self.transport.json(Call::post(String::from("/auth/mfa/challenge"), options).json(&body)?).await?;
        self.persist(persist_token, Some(&response.token))?;
        Ok(response)
    }

    pub async fn mfa_status(&self, options: Option<&RequestOptions>) -> SdkResult<MfaStatus> {
        self.transport.json(Call::get(String::from("/auth/mfa"), options)).await
    }

    pub async fn setup_mfa(&self, options: Option<&RequestOptions>) -> SdkResult<MfaSetup> {
        self.transport.json(Call::post(String::from("/auth/mfa/setup"), options)).await
    }

    pub async fn confirm_mfa(&self, code: &str, options: Option<&RequestOptions>) -> SdkResult<MfaConfirmation> {
        self.transport.json(Call::post(String::from("/auth/mfa/confirm"), options).json(&json!({ "code": code }))?).await
    }

    pub async fn disable_mfa(&self, password: Option<&str>, code: &str, options: Option<&RequestOptions>) -> SdkResult<MfaDisabled> {
        let body = json!({ "password": password, "code": code });
        self.transport.json(Call::post(String::from("/auth/mfa/disable"), options).json(&body)?).await
    }

    pub async fn step_up_requirements(&self, options: Option<&RequestOptions>) -> SdkResult<AccountStepUpRequirements> {
        self.transport.json(Call::get(String::from("/auth/me/step-up"), options)).await
    }

    pub async fn export_account_data_with_step_up(&self, password: Option<&str>, code: Option<&str>, options: Option<&RequestOptions>) -> SdkResult<Value> {
        let body = json!({ "password": password, "code": code });
        self.transport.json(Call::post(String::from("/auth/me/export"), options).json(&body)?.long_running()).await
    }

    pub async fn export_account_data(&self, options: Option<&RequestOptions>) -> SdkResult<Value> {
        self.transport.json(Call::get(String::from("/auth/me/export"), options).long_running()).await
    }

    pub async fn logout(&self, persist_token: bool, options: Option<&RequestOptions>) -> SdkResult<LogoutResponse> {
        let response = self.transport.json(Call::post(String::from("/auth/logout"), options)).await?;
        self.persist(persist_token, None)?;
        Ok(response)
    }

    pub async fn logout_all(&self, persist_token: bool, options: Option<&RequestOptions>) -> SdkResult<SessionsRevokedResponse> {
        let response = self.transport.json(Call::post(String::from("/auth/logout-all"), options)).await?;
        self.persist(persist_token, None)?;
        Ok(response)
    }

    pub async fn me(&self, options: Option<&RequestOptions>) -> SdkResult<UserInfo> {
        self.transport.json(Call::get(String::from("/auth/me"), options)).await
    }

    pub async fn summary(&self, options: Option<&RequestOptions>) -> SdkResult<AccountSummary> {
        self.transport.json(Call::get(String::from("/auth/me/summary"), options)).await
    }

    pub async fn list_social_identities(&self, options: Option<&RequestOptions>) -> SdkResult<SocialIdentityList> {
        self.transport.json(Call::get(String::from("/auth/social"), options)).await
    }

    pub async fn unlink_social_identity(&self, provider: &str, options: Option<&RequestOptions>) -> SdkResult<SocialIdentityUnlinked> {
        let path = path_of(&["auth", "social", provider])?;
        self.transport.json(Call::new(Method::DELETE, path, options)).await
    }

    pub async fn update_me(&self, name: &str, options: Option<&RequestOptions>) -> SdkResult<UserInfo> {
        self.transport.json(Call::new(Method::PATCH, String::from("/auth/me"), options).json(&json!({ "name": name }))?).await
    }

    pub async fn delete_me(&self, persist_token: bool, options: Option<&RequestOptions>) -> SdkResult<AccountDeletedResponse> {
        self.send_delete_me(Call::new(Method::DELETE, String::from("/auth/me"), options), persist_token).await
    }

    pub async fn delete_me_with_step_up(&self, password: Option<&str>, code: Option<&str>, persist_token: bool, options: Option<&RequestOptions>) -> SdkResult<AccountDeletedResponse> {
        let body = json!({ "password": password, "code": code });
        self.send_delete_me(Call::new(Method::DELETE, String::from("/auth/me"), options).json(&body)?, persist_token).await
    }

    async fn send_delete_me(&self, call: Call<'_>, persist_token: bool) -> SdkResult<AccountDeletedResponse> {
        let response = self.transport.json(call).await?;
        self.persist(persist_token, None)?;
        Ok(response)
    }

    pub async fn change_password(&self, current_password: &str, new_password: &str, options: Option<&RequestOptions>) -> SdkResult<PasswordChangedResponse> {
        let body = json!({ "currentPassword": current_password, "newPassword": new_password });
        self.transport.json(Call::post(String::from("/auth/password"), options).json(&body)?).await
    }

    pub async fn verify_email(&self, token: &str, options: Option<&RequestOptions>) -> SdkResult<EmailVerifiedResponse> {
        self.transport.json(Call::post(String::from("/auth/verify-email"), options).json(&json!({ "token": token }))?).await
    }

    pub async fn resend_verification(&self, options: Option<&RequestOptions>) -> SdkResult<ResendVerificationResponse> {
        self.transport.json(Call::post(String::from("/auth/resend-verification"), options)).await
    }

    pub async fn forgot_password(&self, email: &str, options: Option<&RequestOptions>) -> SdkResult<ForgotPasswordResponse> {
        self.transport.json(Call::post(String::from("/auth/forgot-password"), options).json(&json!({ "email": email }))?).await
    }

    pub async fn reset_password(&self, token: &str, new_password: &str, options: Option<&RequestOptions>) -> SdkResult<PasswordResetResponse> {
        let body = json!({ "token": token, "newPassword": new_password });
        self.transport.json(Call::post(String::from("/auth/reset-password"), options).json(&body)?).await
    }

    pub async fn list_sessions(&self, options: Option<&RequestOptions>) -> SdkResult<Vec<SessionInfo>> {
        let envelope: ItemsEnvelope<SessionInfo> = self.transport.json(Call::get(String::from("/auth/sessions"), options)).await?;
        Ok(envelope.items)
    }

    pub async fn revoke_session(&self, session_id: &str, options: Option<&RequestOptions>) -> SdkResult<DeletedResponse> {
        self.transport.json(Call::new(Method::DELETE, path_of(&["auth", "sessions", session_id])?, options)).await
    }

    pub fn social_start_url(&self, provider: &str, next: Option<&str>) -> SdkResult<String> {
        let path = path_of(&["auth", "social", provider, "start"])?;
        let next = next.filter(|n| !n.is_empty()).map(str::to_owned);
        Ok(build_url(self.transport.base_url(), &path, &[("next", next)]))
    }
}
