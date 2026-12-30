use reqwest::Method;

use crate::error::SdkResult;
use crate::models_user_pools::{
    CreatePoolUser, PoolAccountExport, PoolClientInfo, PoolDeleted, PoolDeliveryResult,
    PoolEmailSignIn, PoolEmailSignInFinish, PoolEmailSignInStart, PoolEmailVerification,
    PoolEventPage, PoolExportPage, PoolImportRequest, PoolImportResult, PoolMfaSignIn, PoolPasskey,
    PoolPasskeyAssertion, PoolPasskeyCeremony, PoolPasskeyDomain, PoolPasskeyDomainPage,
    PoolPasskeyList, PoolPasskeyRegistration, PoolPasswordChange, PoolPasswordReset,
    PoolPublicKeys, PoolRecoveryCodes, PoolRevocationPage, PoolRevoked, PoolSessionList,
    PoolSessionTokens, PoolSignIn, PoolSignInResult, PoolSignUp, PoolSignUpResult,
    PoolSocialFinish, PoolSocialStart, PoolTenantLink, PoolTenantLinkList, PoolTotpSetup, PoolUser,
    PoolUserPage, PoolVerifiedSession, SaveUserPoolOptions, UpdatePoolUser, UserPoolInfo,
    UserPoolList, UserPoolPasskeySettings,
};
use crate::path::path_of;
use crate::transport::{Call, RequestOptions, Transport};

#[derive(Debug, Clone, Default)]
pub struct ListPasskeyDomainsQuery {
    pub limit: Option<i64>,
    pub cursor: Option<String>,
}

#[derive(Debug, Clone, Default)]
pub struct ListUsersQuery {
    pub limit: Option<i64>,
    pub cursor: Option<String>,
    pub email: Option<String>,
    pub username: Option<String>,
    pub tenant_id: Option<String>,
}

#[derive(Debug, Clone, Default)]
pub struct EventsQuery {
    pub user_id: Option<String>,
    pub limit: Option<i64>,
    pub cursor: Option<String>,
}

#[derive(Debug, Clone, Default)]
pub struct ExportUsersQuery {
    pub limit: Option<i64>,
    pub cursor: Option<String>,
}

#[derive(Debug, Clone, Default)]
pub struct ExportUsersWithSecretsQuery {
    pub limit: Option<i64>,
    pub cursor: Option<String>,
}

#[derive(Debug, Clone, Default)]
pub struct RevocationsQuery {
    pub after: Option<i64>,
    pub wait_seconds: Option<i64>,
}

#[derive(Debug, Clone)]
pub struct UserPools {
    transport: Transport,
    project_id: String,
}

impl UserPools {
    pub(crate) fn new(transport: Transport, project_id: String) -> Self {
        Self {
            transport,
            project_id,
        }
    }

    pub async fn list(&self, options: Option<&RequestOptions>) -> SdkResult<UserPoolList> {
        self.transport
            .json(Call::get(
                path_of(&["projects", self.project_id.as_str(), "user-pools"])?,
                options,
            ))
            .await
    }

    pub fn pool(&self, name: &str) -> UserPool {
        UserPool {
            transport: self.transport.clone(),
            project_id: self.project_id.clone(),
            name: name.to_owned(),
        }
    }
}

#[derive(Debug, Clone)]
pub struct UserPool {
    transport: Transport,
    project_id: String,
    name: String,
}

impl UserPool {
    pub fn name(&self) -> &str {
        &self.name
    }

    fn path(&self, rest: &[&str]) -> SdkResult<String> {
        let mut segments = vec![
            "projects",
            self.project_id.as_str(),
            "user-pools",
            self.name.as_str(),
        ];
        segments.extend_from_slice(rest);
        path_of(&segments)
    }

    pub async fn save(
        &self,
        input: &SaveUserPoolOptions,
        options: Option<&RequestOptions>,
    ) -> SdkResult<UserPoolInfo> {
        let call = Call::new(Method::PUT, self.path(&[])?, options)
            .idempotent(true)
            .queries(vec![(
                "regions",
                input.regions.as_ref().map(|r| r.join(",")),
            )])
            .json(input)?;
        self.transport.json(call).await
    }

    pub async fn get(&self, options: Option<&RequestOptions>) -> SdkResult<UserPoolInfo> {
        let call = Call::get(self.path(&[])?, options);
        self.transport.json(call).await
    }

    pub async fn delete(
        &self,
        confirm: &str,
        options: Option<&RequestOptions>,
    ) -> SdkResult<PoolDeleted> {
        let call = Call::new(Method::DELETE, self.path(&[])?, options)
            .queries(vec![("confirm", Some(confirm.to_owned()))]);
        self.transport.json(call).await
    }

    pub async fn rotate_keys(&self, options: Option<&RequestOptions>) -> SdkResult<PoolPublicKeys> {
        let call = Call::new(Method::POST, self.path(&["keys", "rotate"])?, options)
            .json(&serde_json::json!({}))?;
        self.transport.json(call).await
    }

    pub async fn public_keys(&self, options: Option<&RequestOptions>) -> SdkResult<PoolPublicKeys> {
        let call = Call::get(self.path(&["jwks"])?, options);
        self.transport.json(call).await
    }

    pub async fn list_passkey_domains(
        &self,
        query: &ListPasskeyDomainsQuery,
        options: Option<&RequestOptions>,
    ) -> SdkResult<PoolPasskeyDomainPage> {
        let call = Call::get(self.path(&["passkey-domains"])?, options).queries(vec![
            ("limit", query.limit.map(|v| v.to_string())),
            ("cursor", query.cursor.clone()),
        ]);
        self.transport.json(call).await
    }

    pub async fn save_passkey_domain(
        &self,
        rp_id: &str,
        input: &PoolPasskeyDomain,
        options: Option<&RequestOptions>,
    ) -> SdkResult<UserPoolPasskeySettings> {
        let call = Call::new(
            Method::PUT,
            self.path(&["passkey-domains", rp_id])?,
            options,
        )
        .idempotent(true)
        .json(input)?;
        self.transport.json(call).await
    }

    pub async fn delete_passkey_domain(
        &self,
        rp_id: &str,
        options: Option<&RequestOptions>,
    ) -> SdkResult<PoolDeleted> {
        let call = Call::new(
            Method::DELETE,
            self.path(&["passkey-domains", rp_id])?,
            options,
        );
        self.transport.json(call).await
    }

    pub async fn list_users(
        &self,
        query: &ListUsersQuery,
        options: Option<&RequestOptions>,
    ) -> SdkResult<PoolUserPage> {
        let call = Call::get(self.path(&["users"])?, options).queries(vec![
            ("limit", query.limit.map(|v| v.to_string())),
            ("cursor", query.cursor.clone()),
            ("email", query.email.clone()),
            ("username", query.username.clone()),
            ("tenantId", query.tenant_id.clone()),
        ]);
        self.transport.json(call).await
    }

    pub async fn create_user(
        &self,
        input: &CreatePoolUser,
        options: Option<&RequestOptions>,
    ) -> SdkResult<PoolUser> {
        let call = Call::new(Method::POST, self.path(&["users"])?, options).json(input)?;
        self.transport.json(call).await
    }

    pub async fn get_user(
        &self,
        user_id: &str,
        options: Option<&RequestOptions>,
    ) -> SdkResult<PoolUser> {
        let call = Call::get(self.path(&["users", user_id])?, options);
        self.transport.json(call).await
    }

    pub async fn update_user(
        &self,
        user_id: &str,
        input: &UpdatePoolUser,
        options: Option<&RequestOptions>,
    ) -> SdkResult<PoolUser> {
        let call =
            Call::new(Method::PATCH, self.path(&["users", user_id])?, options).json(input)?;
        self.transport.json(call).await
    }

    pub async fn delete_user(
        &self,
        user_id: &str,
        options: Option<&RequestOptions>,
    ) -> SdkResult<PoolDeleted> {
        let call = Call::new(Method::DELETE, self.path(&["users", user_id])?, options);
        self.transport.json(call).await
    }

    pub async fn disable_user(
        &self,
        user_id: &str,
        options: Option<&RequestOptions>,
    ) -> SdkResult<PoolUser> {
        let call = Call::new(
            Method::POST,
            self.path(&["users", user_id, "disable"])?,
            options,
        )
        .idempotent(true)
        .json(&serde_json::json!({}))?;
        self.transport.json(call).await
    }

    pub async fn enable_user(
        &self,
        user_id: &str,
        options: Option<&RequestOptions>,
    ) -> SdkResult<PoolUser> {
        let call = Call::new(
            Method::POST,
            self.path(&["users", user_id, "enable"])?,
            options,
        )
        .idempotent(true)
        .json(&serde_json::json!({}))?;
        self.transport.json(call).await
    }

    pub async fn list_sessions(
        &self,
        user_id: &str,
        options: Option<&RequestOptions>,
    ) -> SdkResult<PoolSessionList> {
        let call = Call::get(self.path(&["users", user_id, "sessions"])?, options);
        self.transport.json(call).await
    }

    pub async fn revoke_user_sessions(
        &self,
        user_id: &str,
        options: Option<&RequestOptions>,
    ) -> SdkResult<PoolRevoked> {
        let call = Call::new(
            Method::DELETE,
            self.path(&["users", user_id, "sessions"])?,
            options,
        )
        .idempotent(true);
        self.transport.json(call).await
    }

    pub async fn revoke_session(
        &self,
        session_id: &str,
        options: Option<&RequestOptions>,
    ) -> SdkResult<PoolRevoked> {
        let call = Call::new(
            Method::DELETE,
            self.path(&["sessions", session_id])?,
            options,
        )
        .idempotent(true);
        self.transport.json(call).await
    }

    pub async fn remove_user_totp(
        &self,
        user_id: &str,
        options: Option<&RequestOptions>,
    ) -> SdkResult<PoolUser> {
        let call = Call::new(
            Method::DELETE,
            self.path(&["users", user_id, "totp"])?,
            options,
        )
        .idempotent(true);
        self.transport.json(call).await
    }

    pub async fn list_passkeys(
        &self,
        user_id: &str,
        options: Option<&RequestOptions>,
    ) -> SdkResult<PoolPasskeyList> {
        let call = Call::get(self.path(&["users", user_id, "passkeys"])?, options);
        self.transport.json(call).await
    }

    pub async fn delete_passkey(
        &self,
        user_id: &str,
        passkey_id: &str,
        options: Option<&RequestOptions>,
    ) -> SdkResult<PoolDeleted> {
        let call = Call::new(
            Method::DELETE,
            self.path(&["users", user_id, "passkeys", passkey_id])?,
            options,
        );
        self.transport.json(call).await
    }

    pub async fn list_tenant_links(
        &self,
        user_id: &str,
        options: Option<&RequestOptions>,
    ) -> SdkResult<PoolTenantLinkList> {
        let call = Call::get(self.path(&["users", user_id, "tenants"])?, options);
        self.transport.json(call).await
    }

    pub async fn link_tenant(
        &self,
        user_id: &str,
        tenant_id: &str,
        role: Option<&str>,
        options: Option<&RequestOptions>,
    ) -> SdkResult<PoolTenantLink> {
        let call = Call::new(
            Method::PUT,
            self.path(&["users", user_id, "tenants", tenant_id])?,
            options,
        )
        .idempotent(true)
        .json(&serde_json::json!({ "role": role }))?;
        self.transport.json(call).await
    }

    pub async fn unlink_tenant(
        &self,
        user_id: &str,
        tenant_id: &str,
        options: Option<&RequestOptions>,
    ) -> SdkResult<PoolDeleted> {
        let call = Call::new(
            Method::DELETE,
            self.path(&["users", user_id, "tenants", tenant_id])?,
            options,
        );
        self.transport.json(call).await
    }

    pub async fn events(
        &self,
        query: &EventsQuery,
        options: Option<&RequestOptions>,
    ) -> SdkResult<PoolEventPage> {
        let call = Call::get(self.path(&["events"])?, options).queries(vec![
            ("userId", query.user_id.clone()),
            ("limit", query.limit.map(|v| v.to_string())),
            ("cursor", query.cursor.clone()),
        ]);
        self.transport.json(call).await
    }

    pub async fn export_users(
        &self,
        query: &ExportUsersQuery,
        options: Option<&RequestOptions>,
    ) -> SdkResult<PoolExportPage> {
        let call = Call::get(self.path(&["export"])?, options).queries(vec![
            ("limit", query.limit.map(|v| v.to_string())),
            ("cursor", query.cursor.clone()),
        ]);
        self.transport.json(call).await
    }

    pub async fn export_users_with_secrets(
        &self,
        query: &ExportUsersWithSecretsQuery,
        options: Option<&RequestOptions>,
    ) -> SdkResult<PoolExportPage> {
        let call = Call::get(self.path(&["export", "secrets"])?, options).queries(vec![
            ("limit", query.limit.map(|v| v.to_string())),
            ("cursor", query.cursor.clone()),
        ]);
        self.transport.json(call).await
    }

    pub async fn import_users(
        &self,
        input: &PoolImportRequest,
        options: Option<&RequestOptions>,
    ) -> SdkResult<PoolImportResult> {
        let call = Call::new(Method::POST, self.path(&["import"])?, options)
            .idempotent(true)
            .json(input)?;
        self.transport.json(call).await
    }

    pub async fn revocations(
        &self,
        query: &RevocationsQuery,
        options: Option<&RequestOptions>,
    ) -> SdkResult<PoolRevocationPage> {
        let call = Call::get(self.path(&["revocations"])?, options).queries(vec![
            ("after", query.after.map(|v| v.to_string())),
            ("waitSeconds", query.wait_seconds.map(|v| v.to_string())),
        ]);
        self.transport.json(call).await
    }

    pub async fn sign_up(
        &self,
        input: &PoolSignUp,
        options: Option<&RequestOptions>,
    ) -> SdkResult<PoolSignUpResult> {
        let call = Call::new(Method::POST, self.path(&["sign-up"])?, options).json(input)?;
        self.transport.json(call).await
    }

    pub async fn sign_in(
        &self,
        input: &PoolSignIn,
        options: Option<&RequestOptions>,
    ) -> SdkResult<PoolSignInResult> {
        let call = Call::new(Method::POST, self.path(&["sign-in"])?, options).json(input)?;
        self.transport.json(call).await
    }

    pub async fn sign_in_with_mfa(
        &self,
        input: &PoolMfaSignIn,
        options: Option<&RequestOptions>,
    ) -> SdkResult<PoolSignInResult> {
        let call = Call::new(Method::POST, self.path(&["sign-in", "mfa"])?, options).json(input)?;
        self.transport.json(call).await
    }

    pub async fn sign_out(
        &self,
        refresh_token: &str,
        options: Option<&RequestOptions>,
    ) -> SdkResult<PoolRevoked> {
        let call = Call::new(Method::POST, self.path(&["sign-out"])?, options)
            .idempotent(true)
            .json(&serde_json::json!({ "refreshToken": refresh_token }))?;
        self.transport.json(call).await
    }

    pub async fn refresh_session(
        &self,
        refresh_token: &str,
        client: Option<&PoolClientInfo>,
        options: Option<&RequestOptions>,
    ) -> SdkResult<PoolSessionTokens> {
        let call = Call::new(Method::POST, self.path(&["sessions", "refresh"])?, options)
            .idempotent(true)
            .json(&serde_json::json!({ "refreshToken": refresh_token, "client": client }))?;
        self.transport.json(call).await
    }

    pub async fn verify_session(
        &self,
        access_token: &str,
        options: Option<&RequestOptions>,
    ) -> SdkResult<PoolVerifiedSession> {
        let call = Call::new(Method::POST, self.path(&["sessions", "verify"])?, options)
            .idempotent(true)
            .json(&serde_json::json!({ "accessToken": access_token }))?;
        self.transport.json(call).await
    }

    pub async fn change_password(
        &self,
        input: &PoolPasswordChange,
        options: Option<&RequestOptions>,
    ) -> SdkResult<PoolSignInResult> {
        let call =
            Call::new(Method::POST, self.path(&["password", "change"])?, options).json(input)?;
        self.transport.json(call).await
    }

    pub async fn start_password_reset(
        &self,
        identifier: &str,
        client: Option<&PoolClientInfo>,
        options: Option<&RequestOptions>,
    ) -> SdkResult<PoolDeliveryResult> {
        let call = Call::new(Method::POST, self.path(&["password", "forgot"])?, options)
            .json(&serde_json::json!({ "identifier": identifier, "client": client }))?;
        self.transport.json(call).await
    }

    pub async fn reset_password(
        &self,
        input: &PoolPasswordReset,
        options: Option<&RequestOptions>,
    ) -> SdkResult<PoolUser> {
        let call =
            Call::new(Method::POST, self.path(&["password", "reset"])?, options).json(input)?;
        self.transport.json(call).await
    }

    pub async fn start_email_verification(
        &self,
        identifier: &str,
        client: Option<&PoolClientInfo>,
        options: Option<&RequestOptions>,
    ) -> SdkResult<PoolDeliveryResult> {
        let call = Call::new(
            Method::POST,
            self.path(&["email", "verification"])?,
            options,
        )
        .json(&serde_json::json!({ "identifier": identifier, "client": client }))?;
        self.transport.json(call).await
    }

    pub async fn verify_email(
        &self,
        input: &PoolEmailVerification,
        options: Option<&RequestOptions>,
    ) -> SdkResult<PoolUser> {
        let call =
            Call::new(Method::POST, self.path(&["email", "verify"])?, options).json(input)?;
        self.transport.json(call).await
    }

    pub async fn start_totp(
        &self,
        access_token: &str,
        options: Option<&RequestOptions>,
    ) -> SdkResult<PoolTotpSetup> {
        let call = Call::new(Method::POST, self.path(&["totp", "start"])?, options)
            .json(&serde_json::json!({ "accessToken": access_token }))?;
        self.transport.json(call).await
    }

    pub async fn confirm_totp(
        &self,
        access_token: &str,
        code: &str,
        options: Option<&RequestOptions>,
    ) -> SdkResult<PoolRecoveryCodes> {
        let call = Call::new(Method::POST, self.path(&["totp", "confirm"])?, options)
            .json(&serde_json::json!({ "accessToken": access_token, "code": code }))?;
        self.transport.json(call).await
    }

    pub async fn renew_recovery_codes(
        &self,
        access_token: &str,
        code: &str,
        options: Option<&RequestOptions>,
    ) -> SdkResult<PoolRecoveryCodes> {
        let call = Call::new(
            Method::POST,
            self.path(&["totp", "recovery-codes"])?,
            options,
        )
        .json(&serde_json::json!({ "accessToken": access_token, "code": code }))?;
        self.transport.json(call).await
    }

    pub async fn disable_totp(
        &self,
        access_token: &str,
        code: &str,
        options: Option<&RequestOptions>,
    ) -> SdkResult<PoolUser> {
        let call = Call::new(Method::POST, self.path(&["totp", "disable"])?, options)
            .json(&serde_json::json!({ "accessToken": access_token, "code": code }))?;
        self.transport.json(call).await
    }

    pub async fn start_passkey(
        &self,
        access_token: &str,
        options: Option<&RequestOptions>,
    ) -> SdkResult<PoolPasskeyCeremony> {
        let call = Call::new(Method::POST, self.path(&["passkeys", "start"])?, options)
            .json(&serde_json::json!({ "accessToken": access_token }))?;
        self.transport.json(call).await
    }

    pub async fn finish_passkey(
        &self,
        input: &PoolPasskeyRegistration,
        options: Option<&RequestOptions>,
    ) -> SdkResult<PoolPasskey> {
        let call =
            Call::new(Method::POST, self.path(&["passkeys", "finish"])?, options).json(input)?;
        self.transport.json(call).await
    }

    pub async fn start_passkey_sign_in(
        &self,
        client: Option<&PoolClientInfo>,
        options: Option<&RequestOptions>,
    ) -> SdkResult<PoolPasskeyCeremony> {
        let call = Call::new(
            Method::POST,
            self.path(&["passkeys", "sign-in", "start"])?,
            options,
        )
        .json(&serde_json::json!({ "client": client }))?;
        self.transport.json(call).await
    }

    pub async fn finish_passkey_sign_in(
        &self,
        input: &PoolPasskeyAssertion,
        options: Option<&RequestOptions>,
    ) -> SdkResult<PoolSignInResult> {
        let call = Call::new(
            Method::POST,
            self.path(&["passkeys", "sign-in", "finish"])?,
            options,
        )
        .json(input)?;
        self.transport.json(call).await
    }

    pub async fn start_passkey_on(
        &self,
        access_token: &str,
        rp_id: &str,
        options: Option<&RequestOptions>,
    ) -> SdkResult<PoolPasskeyCeremony> {
        let call = Call::new(Method::POST, self.path(&["passkeys", "start"])?, options)
            .json(&serde_json::json!({ "accessToken": access_token, "rpId": rp_id }))?;
        self.transport.json(call).await
    }

    pub async fn start_passkey_sign_in_on(
        &self,
        rp_id: &str,
        client: Option<&PoolClientInfo>,
        options: Option<&RequestOptions>,
    ) -> SdkResult<PoolPasskeyCeremony> {
        let call = Call::new(
            Method::POST,
            self.path(&["passkeys", "sign-in", "start"])?,
            options,
        )
        .json(&serde_json::json!({ "rpId": rp_id, "client": client }))?;
        self.transport.json(call).await
    }

    pub async fn start_email_sign_in(
        &self,
        input: &PoolEmailSignIn,
        options: Option<&RequestOptions>,
    ) -> SdkResult<PoolEmailSignInStart> {
        let call = Call::new(
            Method::POST,
            self.path(&["email", "sign-in", "start"])?,
            options,
        )
        .json(input)?;
        self.transport.json(call).await
    }

    pub async fn finish_email_sign_in(
        &self,
        input: &PoolEmailSignInFinish,
        options: Option<&RequestOptions>,
    ) -> SdkResult<PoolSignInResult> {
        let call = Call::new(
            Method::POST,
            self.path(&["email", "sign-in", "finish"])?,
            options,
        )
        .json(input)?;
        self.transport.json(call).await
    }

    pub async fn list_own_sessions(
        &self,
        access_token: &str,
        options: Option<&RequestOptions>,
    ) -> SdkResult<PoolSessionList> {
        let call = Call::new(Method::POST, self.path(&["account", "sessions"])?, options)
            .idempotent(true)
            .json(&serde_json::json!({ "accessToken": access_token }))?;
        self.transport.json(call).await
    }

    pub async fn end_own_session(
        &self,
        access_token: &str,
        session_id: &str,
        options: Option<&RequestOptions>,
    ) -> SdkResult<PoolRevoked> {
        let call = Call::new(
            Method::POST,
            self.path(&["account", "sessions", "end"])?,
            options,
        )
        .idempotent(true)
        .json(&serde_json::json!({ "accessToken": access_token, "sessionId": session_id }))?;
        self.transport.json(call).await
    }

    pub async fn sign_out_everywhere(
        &self,
        access_token: &str,
        keep_current: bool,
        options: Option<&RequestOptions>,
    ) -> SdkResult<PoolRevoked> {
        let call = Call::new(
            Method::POST,
            self.path(&["account", "sign-out-everywhere"])?,
            options,
        )
        .json(&serde_json::json!({ "accessToken": access_token, "keepCurrent": keep_current }))?;
        self.transport.json(call).await
    }

    pub async fn update_own_name(
        &self,
        access_token: &str,
        name: &str,
        options: Option<&RequestOptions>,
    ) -> SdkResult<PoolUser> {
        let call = Call::new(Method::POST, self.path(&["account", "update"])?, options)
            .idempotent(true)
            .json(&serde_json::json!({ "accessToken": access_token, "name": name }))?;
        self.transport.json(call).await
    }

    pub async fn list_own_passkeys(
        &self,
        access_token: &str,
        options: Option<&RequestOptions>,
    ) -> SdkResult<PoolPasskeyList> {
        let call = Call::new(Method::POST, self.path(&["account", "passkeys"])?, options)
            .idempotent(true)
            .json(&serde_json::json!({ "accessToken": access_token }))?;
        self.transport.json(call).await
    }

    pub async fn delete_own_passkey(
        &self,
        access_token: &str,
        passkey_id: &str,
        options: Option<&RequestOptions>,
    ) -> SdkResult<PoolDeleted> {
        let call = Call::new(
            Method::POST,
            self.path(&["account", "passkeys", "delete"])?,
            options,
        )
        .json(&serde_json::json!({ "accessToken": access_token, "passkeyId": passkey_id }))?;
        self.transport.json(call).await
    }

    pub async fn export_own_account(
        &self,
        access_token: &str,
        events_cursor: Option<&str>,
        options: Option<&RequestOptions>,
    ) -> SdkResult<PoolAccountExport> {
        let call = Call::new(Method::POST, self.path(&["account", "export"])?, options).json(
            &serde_json::json!({ "accessToken": access_token, "eventsCursor": events_cursor }),
        )?;
        self.transport.json(call).await
    }

    pub async fn start_social_sign_in(
        &self,
        provider: &str,
        redirect_uri: &str,
        client: Option<&PoolClientInfo>,
        options: Option<&RequestOptions>,
    ) -> SdkResult<PoolSocialStart> {
        let call = Call::new(
            Method::POST,
            self.path(&["social", provider, "start"])?,
            options,
        )
        .json(&serde_json::json!({ "redirectUri": redirect_uri, "client": client }))?;
        self.transport.json(call).await
    }

    pub async fn finish_social_sign_in(
        &self,
        provider: &str,
        input: &PoolSocialFinish,
        options: Option<&RequestOptions>,
    ) -> SdkResult<PoolSignInResult> {
        let call = Call::new(
            Method::POST,
            self.path(&["social", provider, "finish"])?,
            options,
        )
        .json(input)?;
        self.transport.json(call).await
    }
}
