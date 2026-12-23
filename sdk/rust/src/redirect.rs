use reqwest::header::LOCATION;
use reqwest::redirect::Policy;
use reqwest::{Method, Url};

use crate::error::{ErrorKind, SdkError, REDIRECTED};
use crate::handler::Reply;

const READ_POST_SUFFIXES: [&str; 7] =
    ["/query", "/search", "/vector-search", "/aggregate", "/live", "/database-directory/resolve", "/projects/invites/preview"];

tokio::task_local! {
    pub(crate) static KEEP_ADDRESS: bool;
}

fn route(path_with_query: &str) -> &str {
    path_with_query.split_once('?').map_or(path_with_query, |(path, _)| path)
}

pub(crate) fn is_write(method: &Method, path_with_query: &str) -> bool {
    match *method {
        Method::GET | Method::HEAD => false,
        Method::POST => !READ_POST_SUFFIXES.iter().any(|suffix| route(path_with_query).ends_with(suffix)),
        _ => true,
    }
}

pub(crate) fn policy() -> Policy {
    Policy::custom(|attempt| {
        if KEEP_ADDRESS.try_with(|keep| *keep).unwrap_or(false) {
            attempt.stop()
        } else {
            Policy::default().redirect(attempt)
        }
    })
}

pub(crate) fn redirect_error(reply: &Reply, sent_url: &str, path_with_query: &str) -> Option<SdkError> {
    let sent = Url::parse(sent_url).ok();
    let status = reply.status().as_u16();
    let followed = match (reply, &sent) {
        (Reply::Http(response), Some(sent)) if response.url() != sent => Some(response.url().clone()),
        _ => None,
    };
    if followed.is_none() && !matches!(status, 301 | 302 | 303 | 307 | 308) {
        return None;
    }
    let outcome_unknown = followed.is_some();
    let target = followed.or_else(|| {
        let location = reply.headers().get(LOCATION)?.to_str().ok()?;
        match &sent {
            Some(sent) => sent.join(location).ok(),
            None => Url::parse(location).ok(),
        }
    });
    let message = match target.filter(Url::has_host) {
        Some(target) => {
            let origin = target.origin().ascii_serialization();
            let prefix = target.path().strip_suffix(route(path_with_query)).unwrap_or_default();
            format!("This address redirects to {origin}{prefix}. Use that as the base URL.")
        }
        None => "This address redirects to another address. Use the final address as the base URL.".to_owned(),
    };
    Some(SdkError::new(ErrorKind::Http, REDIRECTED, message, Some(status)).with_outcome_unknown(outcome_unknown))
}
