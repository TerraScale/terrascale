use futures_util::future::{BoxFuture, FutureExt, Shared};
use std::fmt;
use std::future::Future;
use std::panic::AssertUnwindSafe;
use std::pin::Pin;
use std::sync::{Arc, Mutex, PoisonError};

use crate::error::{SdkError, SdkResult};

#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub struct TokenRequest {
    pub refresh: bool,
}

pub type TokenFuture = Pin<Box<dyn Future<Output = SdkResult<Option<String>>> + Send>>;

pub trait TokenProvider: Send + Sync + 'static {
    fn token(&self, request: TokenRequest) -> TokenFuture;
}

impl<F> TokenProvider for F
where
    F: Fn(TokenRequest) -> TokenFuture + Send + Sync + 'static,
{
    fn token(&self, request: TokenRequest) -> TokenFuture {
        self(request)
    }
}

type Pending = Shared<BoxFuture<'static, SdkResult<Option<Arc<str>>>>>;

#[derive(Default)]
struct SourceState {
    current: Option<Pending>,
    refreshing: Option<Pending>,
    last: Option<Arc<str>>,
}

pub(crate) struct TokenSource {
    provider: Arc<dyn TokenProvider>,
    state: Arc<Mutex<SourceState>>,
}

impl fmt::Debug for TokenSource {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str("TokenSource")
    }
}

fn running(slot: Option<&Pending>) -> Option<Pending> {
    slot.filter(|pending| pending.peek().is_none()).cloned()
}

impl TokenSource {
    pub fn new(provider: Arc<dyn TokenProvider>) -> Self {
        Self { provider, state: Arc::new(Mutex::new(SourceState::default())) }
    }

    fn lock(&self) -> std::sync::MutexGuard<'_, SourceState> {
        self.state.lock().unwrap_or_else(PoisonError::into_inner)
    }

    pub fn last(&self) -> Option<Arc<str>> {
        self.lock().last.clone()
    }

    pub async fn get(&self) -> SdkResult<Option<Arc<str>>> {
        let pending = {
            let mut state = self.lock();
            match running(state.refreshing.as_ref()).or_else(|| running(state.current.as_ref())) {
                Some(pending) => pending,
                None => {
                    let pending = self.call(false);
                    state.current = Some(pending.clone());
                    pending
                }
            }
        };
        pending.await
    }

    pub async fn refresh(&self) -> SdkResult<Option<Arc<str>>> {
        let pending = {
            let mut state = self.lock();
            match running(state.refreshing.as_ref()) {
                Some(pending) => pending,
                None => {
                    let pending = self.call(true);
                    state.refreshing = Some(pending.clone());
                    pending
                }
            }
        };
        pending.await
    }

    pub async fn renewal(&self, rejected: Option<&str>) -> Option<Arc<str>> {
        if let Some(latest) = self.last().filter(|latest| Some(&**latest) != rejected) {
            return Some(latest);
        }
        match self.refresh().await {
            Ok(Some(next)) if Some(&*next) != rejected => Some(next),
            _ => None,
        }
    }

    fn call(&self, refresh: bool) -> Pending {
        let provider = self.provider.clone();
        let state = self.state.clone();
        async move {
            let outcome = AssertUnwindSafe(async { provider.token(TokenRequest { refresh }).await }).catch_unwind().await;
            let token = match outcome {
                Ok(Ok(token)) => token.filter(|t| !t.is_empty()).map(Arc::<str>::from),
                Ok(Err(error)) => return Err(SdkError::token_unavailable(&error)),
                Err(_) => return Err(SdkError::token_unavailable(&SdkError::callback_panicked("token provider"))),
            };
            state.lock().unwrap_or_else(PoisonError::into_inner).last.clone_from(&token);
            Ok(token)
        }
        .boxed()
        .shared()
    }
}
