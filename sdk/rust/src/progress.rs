use bytes::{Bytes, BytesMut};
use futures_util::StreamExt;
use http_body::{Body as HttpBody, Frame, SizeHint};
use std::pin::Pin;
use std::sync::{Arc, Mutex, PoisonError};
use std::task::{Context, Poll};
use std::time::Duration;
use tokio::time::Instant;

use crate::error::{SdkError, SdkResult};
use crate::handler::{Reply, ResponseBody};

const UPLOAD_CHUNK: usize = 64 * 1024;
const WHAT: &str = "request";

pub(crate) fn millis(duration: Duration) -> u64 {
    u64::try_from(duration.as_millis()).unwrap_or(u64::MAX)
}

#[derive(Debug)]
pub(crate) struct Progress {
    last: Mutex<Instant>,
}

impl Progress {
    pub fn new() -> Arc<Self> {
        Arc::new(Self { last: Mutex::new(Instant::now()) })
    }

    pub fn touch(&self) {
        *self.last.lock().unwrap_or_else(PoisonError::into_inner) = Instant::now();
    }

    fn last(&self) -> Instant {
        *self.last.lock().unwrap_or_else(PoisonError::into_inner)
    }
}

pub(crate) async fn stalled(progress: &Progress, idle: Duration) -> SdkError {
    loop {
        let Some(due) = progress.last().checked_add(idle) else {
            return std::future::pending().await;
        };
        if Instant::now() >= due {
            return SdkError::idle_timeout(millis(idle), WHAT);
        }
        tokio::time::sleep_until(due).await;
    }
}

enum Source {
    Buffered { data: Bytes, offset: usize },
    Streaming(reqwest::Body),
}

struct Tracked {
    source: Source,
    progress: Arc<Progress>,
}

impl HttpBody for Tracked {
    type Data = Bytes;
    type Error = Box<dyn std::error::Error + Send + Sync>;

    fn poll_frame(self: Pin<&mut Self>, cx: &mut Context<'_>) -> Poll<Option<Result<Frame<Bytes>, Self::Error>>> {
        let this = self.get_mut();
        match &mut this.source {
            Source::Buffered { data, offset } => {
                let start = *offset;
                let end = start.saturating_add(UPLOAD_CHUNK).min(data.len());
                if start >= end {
                    return Poll::Ready(None);
                }
                *offset = end;
                this.progress.touch();
                Poll::Ready(Some(Ok(Frame::data(data.slice(start..end)))))
            }
            Source::Streaming(inner) => match Pin::new(inner).poll_frame(cx) {
                Poll::Ready(Some(Ok(frame))) => {
                    this.progress.touch();
                    Poll::Ready(Some(Ok(frame)))
                }
                Poll::Ready(Some(Err(error))) => Poll::Ready(Some(Err(Box::new(error)))),
                Poll::Ready(None) => Poll::Ready(None),
                Poll::Pending => Poll::Pending,
            },
        }
    }

    fn is_end_stream(&self) -> bool {
        match &self.source {
            Source::Buffered { data, offset } => *offset >= data.len(),
            Source::Streaming(inner) => inner.is_end_stream(),
        }
    }

    fn size_hint(&self) -> SizeHint {
        match &self.source {
            Source::Buffered { data, offset } => SizeHint::with_exact(u64::try_from(data.len().saturating_sub(*offset)).unwrap_or(u64::MAX)),
            Source::Streaming(inner) => inner.size_hint(),
        }
    }
}

pub(crate) fn tracked_bytes(data: Bytes, progress: Arc<Progress>) -> reqwest::Body {
    reqwest::Body::wrap(Tracked { source: Source::Buffered { data, offset: 0 }, progress })
}

pub(crate) fn tracked_stream(inner: reqwest::Body, progress: Arc<Progress>) -> reqwest::Body {
    reqwest::Body::wrap(Tracked { source: Source::Streaming(inner), progress })
}

pub(crate) async fn read_tracked(reply: Reply, progress: &Progress) -> SdkResult<Bytes> {
    let mut body = reply.into_body();
    let mut buffer = BytesMut::new();
    while let Some(chunk) = body.next().await.transpose()? {
        progress.touch();
        buffer.extend_from_slice(&chunk);
    }
    Ok(buffer.freeze())
}

pub(crate) struct Guard {
    pub idle: Duration,
    pub deadline: Option<Instant>,
    pub limit: Option<Duration>,
    pub idempotent: bool,
}

pub(crate) fn guarded(body: ResponseBody, guard: Guard) -> ResponseBody {
    Box::pin(futures_util::stream::unfold(Some(body), move |state| {
        let idle = guard.idle;
        let deadline = guard.deadline;
        let limit = guard.limit;
        let idempotent = guard.idempotent;
        async move {
            let mut body = state?;
            let idle_due = Instant::now().checked_add(idle);
            let due = match (idle_due, deadline) {
                (Some(a), Some(b)) => Some(a.min(b)),
                (a, b) => a.or(b),
            };
            let next = match due {
                None => Ok(body.next().await),
                Some(due) => tokio::time::timeout_at(due, body.next()).await,
            };
            match next {
                Ok(Some(Ok(chunk))) => Some((Ok(chunk), Some(body))),
                Ok(Some(Err(error))) => Some((Err(error.classify(idempotent)), None)),
                Ok(None) => None,
                Err(_) => {
                    let total = deadline.is_some_and(|d| Instant::now() >= d);
                    let error = match (total, limit) {
                        (true, Some(limit)) => SdkError::timeout(millis(limit)),
                        _ => SdkError::idle_timeout(millis(idle), "response body"),
                    };
                    Some((Err(error.classify(idempotent)), None))
                }
            }
        }
    }))
}
