use std::collections::BTreeMap;

use crate::error::Result;
use crate::types::{Request, Response};

pub trait Handler: 'static {
    fn call(&self, req: Request) -> Result<Response>;
}

impl<F> Handler for F
where
    F: Fn(Request) -> Result<Response> + 'static,
{
    fn call(&self, req: Request) -> Result<Response> {
        self(req)
    }
}

pub trait Middleware: 'static {
    fn call(&self, req: Request, next: Next<'_>) -> Result<Response>;
}

impl<F> Middleware for F
where
    F: Fn(Request, Next<'_>) -> Result<Response> + 'static,
{
    fn call(&self, req: Request, next: Next<'_>) -> Result<Response> {
        self(req, next)
    }
}

pub struct Next<'a> {
    middlewares: &'a [Box<dyn Middleware>],
    endpoint: &'a dyn Fn(Request) -> Result<Response>,
}

impl<'a> Next<'a> {
    pub fn run(self, req: Request) -> Result<Response> {
        match self.middlewares.split_first() {
            Some((first, rest)) => {
                let next = Next {
                    middlewares: rest,
                    endpoint: self.endpoint,
                };
                first.call(req, next)
            }
            None => (self.endpoint)(req),
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
enum Method {
    Any,
    Exact(String),
}

#[derive(Debug, Clone, PartialEq, Eq)]
enum Segment {
    Literal(String),
    Param(String),
    Wildcard(String),
}

struct Route {
    method: Method,
    segments: Vec<Segment>,
    handler: Box<dyn Handler>,
}

#[derive(Default)]
pub struct Router {
    routes: Vec<Route>,
    middlewares: Vec<Box<dyn Middleware>>,
}

impl Router {
    pub fn new() -> Self {
        Self::default()
    }

    pub fn layer<M>(mut self, middleware: M) -> Self
    where
        M: Fn(Request, Next<'_>) -> Result<Response> + 'static,
    {
        self.middlewares.push(Box::new(middleware));
        self
    }

    pub fn route<H>(mut self, method: &str, pattern: &str, handler: H) -> Self
    where
        H: Fn(Request) -> Result<Response> + 'static,
    {
        let method = if method == "*" || method.is_empty() {
            Method::Any
        } else {
            Method::Exact(method.to_ascii_uppercase())
        };
        self.routes.push(Route {
            method,
            segments: parse_pattern(pattern),
            handler: Box::new(handler),
        });
        self
    }

    pub fn any<H>(self, pattern: &str, handler: H) -> Self
    where
        H: Fn(Request) -> Result<Response> + 'static,
    {
        self.route("*", pattern, handler)
    }

    pub fn get<H>(self, pattern: &str, handler: H) -> Self
    where
        H: Fn(Request) -> Result<Response> + 'static,
    {
        self.route("GET", pattern, handler)
    }

    pub fn post<H>(self, pattern: &str, handler: H) -> Self
    where
        H: Fn(Request) -> Result<Response> + 'static,
    {
        self.route("POST", pattern, handler)
    }

    pub fn put<H>(self, pattern: &str, handler: H) -> Self
    where
        H: Fn(Request) -> Result<Response> + 'static,
    {
        self.route("PUT", pattern, handler)
    }

    pub fn patch<H>(self, pattern: &str, handler: H) -> Self
    where
        H: Fn(Request) -> Result<Response> + 'static,
    {
        self.route("PATCH", pattern, handler)
    }

    pub fn delete<H>(self, pattern: &str, handler: H) -> Self
    where
        H: Fn(Request) -> Result<Response> + 'static,
    {
        self.route("DELETE", pattern, handler)
    }

    pub fn head<H>(self, pattern: &str, handler: H) -> Self
    where
        H: Fn(Request) -> Result<Response> + 'static,
    {
        self.route("HEAD", pattern, handler)
    }

    pub fn options<H>(self, pattern: &str, handler: H) -> Self
    where
        H: Fn(Request) -> Result<Response> + 'static,
    {
        self.route("OPTIONS", pattern, handler)
    }

    pub fn dispatch(&self, req: Request) -> Result<Response> {
        let endpoint = |mut request: Request| -> Result<Response> {
            let method = request.method.to_ascii_uppercase();
            let path = normalize_path(&request.path);
            let mut allowed: Vec<&str> = Vec::new();
            let mut head_fallback: Option<(&Route, BTreeMap<String, String>)> = None;

            for route in &self.routes {
                if let Some(params) = match_segments(&route.segments, path) {
                    let matched = match &route.method {
                        Method::Any => true,
                        Method::Exact(m) => m == &method,
                    };
                    if matched {
                        request.params = params;
                        return route.handler.call(request);
                    }
                    if method == "HEAD" {
                        if let Method::Exact(m) = &route.method {
                            if m == "GET" && head_fallback.is_none() {
                                head_fallback = Some((route, params));
                            }
                        }
                    }
                    if let Method::Exact(m) = &route.method {
                        if !allowed.contains(&m.as_str()) {
                            allowed.push(m.as_str());
                        }
                    }
                }
            }

            if let Some((route, params)) = head_fallback {
                request.params = params;
                let mut resp = route.handler.call(request)?;
                resp.body.clear();
                return Ok(resp);
            }

            if !allowed.is_empty() {
                if allowed.contains(&"GET") && !allowed.contains(&"HEAD") {
                    allowed.push("HEAD");
                }
                return Ok(Response::text(405, "method not allowed")
                    .header("allow", allowed.join(", ")));
            }

            Ok(Response::text(404, "not found"))
        };

        let next = Next {
            middlewares: &self.middlewares,
            endpoint: &endpoint,
        };
        next.run(req)
    }

    pub fn serve(&self, req: Request) -> Response {
        match self.dispatch(req) {
            Ok(resp) => resp,
            Err(err) => Response::from_error(&err),
        }
    }
}

fn normalize_path(path: &str) -> &str {
    let trimmed = path.trim();
    if trimmed.is_empty() {
        "/"
    } else {
        trimmed
    }
}

fn split_segments(path: &str) -> Vec<&str> {
    path.trim_matches('/')
        .split('/')
        .filter(|s| !s.is_empty())
        .collect()
}

fn parse_pattern(pattern: &str) -> Vec<Segment> {
    split_segments(pattern)
        .into_iter()
        .enumerate()
        .fold(Vec::new(), |mut acc, (_, part)| {
            if let Some(name) = part.strip_prefix(':') {
                acc.push(Segment::Param(name.to_owned()));
            } else if let Some(name) = part.strip_prefix('*') {
                acc.push(Segment::Wildcard(name.to_owned()));
            } else {
                acc.push(Segment::Literal(part.to_owned()));
            }
            acc
        })
}

fn match_segments(pattern: &[Segment], path: &str) -> Option<BTreeMap<String, String>> {
    let parts = split_segments(path);
    let mut params = BTreeMap::new();
    let mut i = 0;

    for (idx, seg) in pattern.iter().enumerate() {
        match seg {
            Segment::Literal(expected) => {
                let actual = parts.get(i)?;
                if actual != expected {
                    return None;
                }
                i += 1;
            }
            Segment::Param(name) => {
                let actual = parts.get(i)?;
                params.insert(name.clone(), (*actual).to_owned());
                i += 1;
            }
            Segment::Wildcard(name) => {
                if idx + 1 != pattern.len() {
                    return None;
                }
                let rest = if i < parts.len() {
                    parts[i..].join("/")
                } else {
                    String::new()
                };
                if !name.is_empty() {
                    params.insert(name.clone(), rest);
                }
                return Some(params);
            }
        }
    }

    if i == parts.len() {
        Some(params)
    } else {
        None
    }
}

pub fn require_user<H: Handler>(next: H) -> impl Fn(Request) -> Result<Response> {
    move |req: Request| {
        if req.user.as_ref().is_none_or(|user| user.id.is_empty()) {
            return Ok(Response::text(401, "unauthorized"));
        }
        next.call(req)
    }
}
