use reqwest::header::HeaderMap;
use std::collections::HashMap;
use std::sync::Arc;
use std::time::Duration;

use crate::auth::Auth;
use crate::database::Database;
use crate::error::SdkResult;
use crate::files::Files;
use crate::functions::Functions;
use crate::handler::HttpHandler;
use crate::models::DatabaseInfo;
use crate::platform::{Analytics, Billing, Databases, Discovery, OAuthClients};
use crate::projects::Projects;
use crate::user_pools::UserPools;
use crate::tenancy::Tenancy;
use crate::token::TokenProvider;
use crate::transport::{header_pair, Transport, TransportConfig, DEFAULT_MAX_ATTEMPTS, DEFAULT_TIMEOUT};
use crate::webhooks::Webhooks;

#[derive(Clone)]
pub struct ClientOptions {
    pub url: String,
    pub files_url: Option<String>,
    pub region_urls: HashMap<String, String>,
    pub token: Option<String>,
    pub api_key: Option<String>,
    pub token_provider: Option<Arc<dyn TokenProvider>>,
    pub headers: HeaderMap,
    pub timeout: Option<Duration>,
    pub max_attempts: u32,
    pub bookmark: Option<String>,
    pub forward_bookmarks: bool,
    pub http_client: Option<reqwest::Client>,
    pub handler: Option<Arc<dyn HttpHandler>>,
}

impl std::fmt::Debug for ClientOptions {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("ClientOptions")
            .field("url", &self.url)
            .field("files_url", &self.files_url)
            .field("region_urls", &self.region_urls)
            .field("token", &self.token.as_ref().map(|_| "<redacted>"))
            .field("api_key", &self.api_key.as_ref().map(|_| "<redacted>"))
            .field("token_provider", &self.token_provider.as_ref().map(|_| "TokenProvider"))
            .field("headers", &crate::redact::Headers(&self.headers))
            .field("timeout", &self.timeout)
            .field("max_attempts", &self.max_attempts)
            .field("bookmark", &self.bookmark)
            .field("forward_bookmarks", &self.forward_bookmarks)
            .field("http_client", &self.http_client)
            .field("handler", &self.handler.as_ref().map(|_| "HttpHandler"))
            .finish()
    }
}

impl ClientOptions {
    pub fn new(url: impl Into<String>) -> Self {
        Self {
            url: url.into(),
            files_url: None,
            region_urls: HashMap::new(),
            token: None,
            api_key: None,
            token_provider: None,
            headers: HeaderMap::new(),
            timeout: Some(DEFAULT_TIMEOUT),
            max_attempts: DEFAULT_MAX_ATTEMPTS,
            bookmark: None,
            forward_bookmarks: true,
            http_client: None,
            handler: None,
        }
    }

    pub fn files_url(mut self, url: impl Into<String>) -> Self {
        let url = url.into();
        self.files_url = if url.trim().is_empty() { None } else { Some(url) };
        self
    }

    pub fn region_url(mut self, region: impl Into<String>, url: impl Into<String>) -> Self {
        self.region_urls.insert(region.into(), url.into());
        self
    }

    pub fn region_urls<I, K, V>(mut self, urls: I) -> Self
    where
        I: IntoIterator<Item = (K, V)>,
        K: Into<String>,
        V: Into<String>,
    {
        for (region, url) in urls {
            self.region_urls.insert(region.into(), url.into());
        }
        self
    }

    pub fn token(mut self, token: impl Into<String>) -> Self {
        self.token = Some(token.into());
        self
    }

    pub fn api_key(mut self, api_key: impl Into<String>) -> Self {
        self.api_key = Some(api_key.into());
        self
    }

    pub fn token_provider(mut self, provider: impl TokenProvider) -> Self {
        self.token_provider = Some(Arc::new(provider));
        self
    }

    pub fn timeout(mut self, timeout: Option<Duration>) -> Self {
        self.timeout = timeout.filter(|t| !t.is_zero());
        self
    }

    pub fn max_attempts(mut self, attempts: u32) -> Self {
        self.max_attempts = attempts.max(1);
        self
    }

    pub fn bookmark(mut self, bookmark: impl Into<String>) -> Self {
        self.bookmark = Some(bookmark.into());
        self
    }

    pub fn forward_bookmarks(mut self, forward: bool) -> Self {
        self.forward_bookmarks = forward;
        self
    }

    pub fn http_client(mut self, client: reqwest::Client) -> Self {
        self.http_client = Some(client);
        self
    }

    pub fn handler(mut self, handler: impl HttpHandler) -> Self {
        self.handler = Some(Arc::new(handler));
        self
    }

    pub fn header(mut self, name: &str, value: &str) -> SdkResult<Self> {
        let (name, value) = header_pair(name, value)?;
        self.headers.insert(name, value);
        Ok(self)
    }
}

#[derive(Debug, Clone)]
pub struct TerraScaleClient {
    transport: Transport,
}

impl TerraScaleClient {
    pub fn new(options: ClientOptions) -> SdkResult<Self> {
        let transport = Transport::new(TransportConfig {
            client: options.http_client,
            handler: options.handler,
            base_url: options.url,
            files_url: options.files_url,
            region_urls: options.region_urls,
            headers: options.headers,
            timeout: options.timeout,
            max_attempts: options.max_attempts,
            forward_bookmarks: options.forward_bookmarks,
            token: options.token,
            api_key: options.api_key,
            token_provider: options.token_provider,
            bookmark: options.bookmark,
        })?;
        Ok(Self { transport })
    }

    pub fn url(&self) -> &str {
        self.transport.base_url()
    }

    pub fn files_url(&self) -> &str {
        self.transport.files_url()
    }

    pub fn token(&self) -> Option<Arc<str>> {
        self.transport.token()
    }

    pub fn set_token(&self, token: Option<&str>) -> SdkResult<()> {
        self.transport.set_token(token)
    }

    pub fn with_token(&self, token: Option<&str>) -> SdkResult<Self> {
        Ok(Self { transport: self.transport.with_token(token)? })
    }

    pub fn bookmark(&self) -> Option<Arc<str>> {
        self.transport.bookmark()
    }

    pub fn last_bookmark_status(&self) -> Option<Arc<str>> {
        self.transport.last_bookmark_status()
    }

    pub fn set_bookmark(&self, bookmark: Option<&str>) {
        self.transport.set_bookmark(bookmark);
    }

    pub fn close(&self) {
        self.transport.close();
    }

    pub fn affinity(&self) -> Option<Arc<str>> {
        self.transport.affinity()
    }

    pub fn db(&self, name: &str) -> Database {
        Database::new(self.transport.clone(), None, name.to_owned())
    }

    pub fn db_for_project(&self, project_id: &str, name: &str) -> Database {
        Database::new(self.transport.clone(), Some(project_id.to_owned()), name.to_owned())
    }

    pub fn db_for(&self, info: &DatabaseInfo) -> Database {
        self.db_for_project(&info.project_id, &info.name)
    }

    pub fn user_pools(&self, project_id: &str) -> UserPools {
        UserPools::new(self.transport.clone(), project_id.to_owned())
    }

    pub fn tenancy(&self, project_id: &str) -> Tenancy {
        Tenancy::new(self.transport.clone(), project_id.to_owned())
    }

    pub fn files(&self, project_id: Option<&str>) -> Files {
        Files::new(self.transport.clone(), project_id.map(str::to_owned))
    }

    pub fn functions(&self, project_id: Option<&str>) -> Functions {
        Functions::new(self.transport.clone(), project_id.map(str::to_owned))
    }

    pub fn webhooks(&self, project_id: Option<&str>) -> Webhooks {
        Webhooks::new(self.transport.clone(), project_id.map(str::to_owned))
    }

    pub fn auth(&self) -> Auth {
        Auth::new(self.transport.clone())
    }

    pub fn projects(&self) -> Projects {
        Projects::new(self.transport.clone())
    }

    pub fn billing(&self) -> Billing {
        Billing::new(self.transport.clone())
    }

    pub fn analytics(&self) -> Analytics {
        Analytics::new(self.transport.clone())
    }

    pub fn discovery(&self) -> Discovery {
        Discovery::new(self.transport.clone())
    }

    pub fn databases(&self) -> Databases {
        Databases::new(self.transport.clone())
    }

    pub fn oauth_clients(&self) -> OAuthClients {
        OAuthClients::new(self.transport.clone())
    }
}
