use reqwest::Method;

use crate::error::SdkResult;
use crate::models_user_pools::{
    PoolAccountExport, PoolDeleted, PoolEmailSignIn, PoolEmailSignInFinish, PoolEmailSignInStart,
    PoolPasskeyList, PoolRevoked, PoolSessionList, PoolSignInResult, PoolUser,
};
use crate::transport::{Call, RequestOptions};
use crate::user_pools::UserPool;

impl UserPool {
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
}
