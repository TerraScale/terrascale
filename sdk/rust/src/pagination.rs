use futures_core::Stream;
use futures_util::stream;
use std::collections::HashSet;
use std::future::Future;

use crate::error::SdkResult;
use crate::models::{Page, QueryResponse};

pub trait CursorPage {
    fn next_cursor(&self) -> Option<&str>;

    fn has_more(&self) -> Option<bool> {
        None
    }
}

impl<T> CursorPage for QueryResponse<T> {
    fn next_cursor(&self) -> Option<&str> {
        self.next_cursor.as_deref()
    }
}

impl<T> CursorPage for Page<T> {
    fn next_cursor(&self) -> Option<&str> {
        self.next_cursor.as_deref()
    }
}

pub(crate) fn page_query(limit: Option<u32>, cursor: Option<&str>) -> [(&'static str, Option<String>); 2] {
    [
        ("limit", limit.map(|l| l.to_string())),
        ("cursor", cursor.filter(|c| !c.is_empty()).map(str::to_owned)),
    ]
}

#[derive(Debug, Clone, Default)]
pub struct PageOptions {
    pub limit: Option<u32>,
    pub cursor: Option<String>,
}

impl PageOptions {
    pub(crate) fn query(&self) -> [(&'static str, Option<String>); 2] {
        page_query(self.limit, self.cursor.as_deref())
    }
}

struct CursorState<F> {
    fetch: F,
    cursor: Option<String>,
    seen: HashSet<String>,
    done: bool,
}

pub(crate) fn next_cursor_step<P: CursorPage>(page: &SdkResult<P>, seen: &mut HashSet<String>) -> Option<String> {
    let page = page.as_ref().ok()?;
    if page.has_more() == Some(false) {
        return None;
    }
    let next = page.next_cursor().filter(|c| !c.is_empty())?;
    if !seen.insert(next.to_owned()) {
        return None;
    }
    Some(next.to_owned())
}

pub fn stream_cursor_pages<P, F, Fut>(fetch: F, initial_cursor: Option<String>) -> impl Stream<Item = SdkResult<P>>
where
    P: CursorPage,
    F: FnMut(Option<String>) -> Fut,
    Fut: Future<Output = SdkResult<P>>,
{
    let cursor = initial_cursor.filter(|c| !c.is_empty());
    let mut seen = HashSet::new();
    if let Some(start) = &cursor {
        seen.insert(start.clone());
    }
    let state = CursorState { fetch, cursor, seen, done: false };
    stream::unfold(state, |mut state| async move {
        if state.done {
            return None;
        }
        let page = (state.fetch)(state.cursor.take()).await;
        match next_cursor_step(&page, &mut state.seen) {
            Some(next) => state.cursor = Some(next),
            None => state.done = true,
        }
        Some((page, state))
    })
}
