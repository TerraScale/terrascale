use serde_json::json;
use std::sync::{Arc, Mutex};

use crate::client::{ClientOptions, TerraScaleClient};
use crate::handler::{HandlerFuture, HeaderMap, HttpRequest, HttpResponse, StatusCode};
use crate::models_account::{MemberCreatedCredentials, MemberCredentialEntry, MemberRevokedCredentials, RemovedProjectMemberResponse};
use crate::projects::RemoveMemberOptions;

fn members_handler(seen: &Arc<Mutex<Vec<String>>>) -> impl Fn(HttpRequest) -> HandlerFuture + Send + Sync + 'static {
    let seen = Arc::clone(seen);
    move |request: HttpRequest| -> HandlerFuture {
        let url = request.url.clone();
        let seen = Arc::clone(&seen);
        Box::pin(async move {
            seen.lock().unwrap().push(url.clone());
            let revoke = url.ends_with("?revokeCreated=true");
            let user_id = url.rsplit('/').next().unwrap_or("").split('?').next().unwrap_or("").to_owned();
            let body = json!({
                "removed": true,
                "userId": user_id,
                "createdCredentials": { "apiKeys": 1, "webhooks": 0, "oauthClients": 2 },
                "revokedCredentials": { "apiKeys": if revoke { 1 } else { 0 }, "webhooks": 0, "oauthClients": if revoke { 2 } else { 0 } },
            });
            Ok(HttpResponse::from_bytes(StatusCode::OK, HeaderMap::new(), body.to_string()))
        })
    }
}

#[tokio::test]
async fn remove_member_sends_revoke_created_and_decodes_credential_counts() {
    let seen = Arc::new(Mutex::new(Vec::new()));
    let client = TerraScaleClient::new(ClientOptions::new("http://fixture.invalid").token("t").handler(members_handler(&seen))).unwrap();
    let projects = client.projects();

    let options = RemoveMemberOptions { revoke_created: true, ..Default::default() };
    let removed = projects.remove_member("p", "u1", Some(&options)).await.unwrap();
    assert!(removed.removed);
    assert_eq!(removed.user_id, "u1");
    assert_eq!(removed.created_credentials, MemberCreatedCredentials { api_keys: 1, webhooks: 0, oauth_clients: 2 });
    assert_eq!(removed.revoked_credentials, MemberRevokedCredentials { api_keys: 1, webhooks: 0, oauth_clients: 2 });

    let plain = projects.remove_member("p", "u2", None).await.unwrap();
    assert_eq!(plain.user_id, "u2");
    assert_eq!(plain.created_credentials.oauth_clients, 2);
    assert_eq!(plain.revoked_credentials, MemberRevokedCredentials::default());

    let urls = seen.lock().unwrap();
    assert_eq!(urls.first().map(String::as_str), Some("http://fixture.invalid/projects/p/members/u1?revokeCreated=true"));
    assert_eq!(urls.get(1).map(String::as_str), Some("http://fixture.invalid/projects/p/members/u2"));
}

#[test]
fn removed_member_response_round_trips_wire_shape() {
    let raw = r#"{"removed":true,"userId":"u1","createdCredentials":{"apiKeys":1,"webhooks":2,"oauthClients":3},"revokedCredentials":{"apiKeys":4,"webhooks":5,"oauthClients":6},"revoked":[{"kind":"api_key","id":"k1","name":"ci"}],"kept":[]}"#;
    let decoded: RemovedProjectMemberResponse = serde_json::from_str(raw).unwrap();
    let expected = RemovedProjectMemberResponse {
        removed: true,
        user_id: String::from("u1"),
        created_credentials: MemberCreatedCredentials { api_keys: 1, webhooks: 2, oauth_clients: 3 },
        revoked_credentials: MemberRevokedCredentials { api_keys: 4, webhooks: 5, oauth_clients: 6 },
        revoked: vec![MemberCredentialEntry { kind: String::from("api_key"), id: String::from("k1"), name: String::from("ci") }],
        kept: Vec::new(),
    };
    assert_eq!(decoded, expected);
    assert_eq!(serde_json::to_value(&decoded).unwrap(), serde_json::from_str::<serde_json::Value>(raw).unwrap());
    let sparse: RemovedProjectMemberResponse = serde_json::from_str(r#"{"removed":true,"userId":"u1"}"#).unwrap();
    assert_eq!(sparse.created_credentials, MemberCreatedCredentials::default());
    assert_eq!(sparse.revoked_credentials, MemberRevokedCredentials::default());
    assert!(sparse.revoked.is_empty() && sparse.kept.is_empty());
}
