use serde::Serialize;
use serde_json::Value;

use crate::error::Result;
use crate::types::Response;

#[derive(Debug, Clone, PartialEq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct LiveWatch {
    #[serde(skip_serializing_if = "Option::is_none")]
    pub database: Option<String>,
    pub collection: String,
    #[serde(rename = "where", skip_serializing_if = "Option::is_none")]
    pub where_filter: Option<Value>,
}

impl LiveWatch {
    pub fn new(collection: impl Into<String>) -> Self {
        Self {
            database: None,
            collection: collection.into(),
            where_filter: None,
        }
    }

    pub fn database(mut self, database: impl Into<String>) -> Self {
        self.database = Some(database.into());
        self
    }

    pub fn where_filter(mut self, filter: Value) -> Self {
        self.where_filter = Some(filter);
        self
    }
}

#[derive(Debug, Clone, PartialEq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Live {
    kind: &'static str,
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub watch: Vec<LiveWatch>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub room: Option<String>,
    pub render: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub state: Option<Value>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub share: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub signals: Option<Value>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub html: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub selector: Option<String>,
}

impl Live {
    pub fn new(render: impl Into<String>) -> Self {
        Self {
            kind: "live",
            watch: Vec::new(),
            room: None,
            render: render.into(),
            state: None,
            share: None,
            signals: None,
            html: None,
            selector: None,
        }
    }

    pub fn watch(mut self, watch: LiveWatch) -> Self {
        self.watch.push(watch);
        self
    }

    pub fn watch_collection(self, collection: impl Into<String>) -> Self {
        self.watch(LiveWatch::new(collection))
    }

    pub fn room(mut self, room: impl Into<String>) -> Self {
        self.room = Some(room.into());
        self
    }

    pub fn state<T: Serialize>(mut self, state: &T) -> Result<Self> {
        self.state = Some(serde_json::to_value(state)?);
        Ok(self)
    }

    pub fn share(mut self, key: impl Into<String>) -> Self {
        self.share = Some(key.into());
        self
    }

    pub fn signals<T: Serialize>(mut self, signals: &T) -> Result<Self> {
        self.signals = Some(serde_json::to_value(signals)?);
        Ok(self)
    }

    pub fn html(mut self, html: impl Into<String>) -> Self {
        self.html = Some(html.into());
        self
    }

    pub fn selector(mut self, selector: impl Into<String>) -> Self {
        self.selector = Some(selector.into());
        self
    }

    pub fn into_response(self) -> Result<Response> {
        let mut resp = Response::ok();
        resp.directive = Some(serde_json::to_value(self)?);
        Ok(resp)
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize)]
#[serde(rename_all = "lowercase")]
pub enum LiveMode {
    Outer,
    Inner,
    Replace,
    Prepend,
    Append,
    Before,
    After,
    Remove,
}

#[derive(Debug, Clone, PartialEq, Serialize)]
#[serde(tag = "type", rename_all = "lowercase")]
pub enum LiveEvent {
    Elements {
        html: String,
        #[serde(skip_serializing_if = "Option::is_none")]
        selector: Option<String>,
        #[serde(skip_serializing_if = "Option::is_none")]
        mode: Option<LiveMode>,
    },
    Signals {
        signals: Value,
    },
    Event {
        name: String,
        data: Value,
    },
    Redirect {
        url: String,
    },
    Close,
}

impl LiveEvent {
    pub fn elements(
        html: impl Into<String>,
        selector: Option<impl Into<String>>,
        mode: Option<LiveMode>,
    ) -> Self {
        Self::Elements {
            html: html.into(),
            selector: selector.map(Into::into),
            mode,
        }
    }

    pub fn signals<T: Serialize>(signals: &T) -> Result<Self> {
        Ok(Self::Signals {
            signals: serde_json::to_value(signals)?,
        })
    }

    pub fn event<T: Serialize>(name: impl Into<String>, data: &T) -> Result<Self> {
        Ok(Self::Event {
            name: name.into(),
            data: serde_json::to_value(data)?,
        })
    }

    pub fn redirect(url: impl Into<String>) -> Self {
        Self::Redirect { url: url.into() }
    }

    pub fn close() -> Self {
        Self::Close
    }
}

#[derive(Debug, Clone, Default, PartialEq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct RenderOutput {
    pub events: Vec<LiveEvent>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub state: Option<Value>,
}

impl RenderOutput {
    pub fn new() -> Self {
        Self::default()
    }

    pub fn elements(
        mut self,
        html: impl Into<String>,
        selector: Option<impl Into<String>>,
        mode: Option<LiveMode>,
    ) -> Self {
        self.events.push(LiveEvent::elements(html, selector, mode));
        self
    }

    pub fn signals<T: Serialize>(mut self, signals: &T) -> Result<Self> {
        self.events.push(LiveEvent::signals(signals)?);
        Ok(self)
    }

    pub fn event<T: Serialize>(mut self, name: impl Into<String>, data: &T) -> Result<Self> {
        self.events.push(LiveEvent::event(name, data)?);
        Ok(self)
    }

    pub fn redirect(mut self, url: impl Into<String>) -> Self {
        self.events.push(LiveEvent::redirect(url));
        self
    }

    pub fn close(mut self) -> Self {
        self.events.push(LiveEvent::close());
        self
    }

    pub fn state<T: Serialize>(mut self, state: &T) -> Result<Self> {
        self.state = Some(serde_json::to_value(state)?);
        Ok(self)
    }
}

#[derive(Debug, Clone, PartialEq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Proxy {
    kind: &'static str,
    pub url: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub method: Option<String>,
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub headers: Vec<(String, String)>,
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub secret_headers: Vec<(String, String)>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub transform: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub idle_timeout_ms: Option<u64>,
    #[serde(skip)]
    pub body: Vec<u8>,
}

impl Proxy {
    pub fn new(url: impl Into<String>) -> Self {
        Self {
            kind: "proxy",
            url: url.into(),
            method: None,
            headers: Vec::new(),
            secret_headers: Vec::new(),
            transform: None,
            idle_timeout_ms: None,
            body: Vec::new(),
        }
    }

    pub fn method(mut self, method: impl Into<String>) -> Self {
        self.method = Some(method.into());
        self
    }

    pub fn header(mut self, name: impl Into<String>, value: impl Into<String>) -> Self {
        self.headers.push((name.into(), value.into()));
        self
    }

    pub fn secret_header(mut self, name: impl Into<String>, template: impl Into<String>) -> Self {
        self.secret_headers.push((name.into(), template.into()));
        self
    }

    pub fn transform(mut self, export: impl Into<String>) -> Self {
        self.transform = Some(export.into());
        self
    }

    pub fn idle_timeout_ms(mut self, timeout_ms: u64) -> Self {
        self.idle_timeout_ms = Some(timeout_ms);
        self
    }

    pub fn body(mut self, body: impl Into<Vec<u8>>) -> Self {
        self.body = body.into();
        self
    }

    pub fn into_response(mut self) -> Result<Response> {
        let body = std::mem::take(&mut self.body);
        let mut resp = Response::ok().body(body);
        resp.directive = Some(serde_json::to_value(self)?);
        Ok(resp)
    }
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ProxyEvent {
    #[serde(skip_serializing_if = "Option::is_none")]
    pub event: Option<String>,
    pub data: String,
}

impl ProxyEvent {
    pub fn data(data: impl Into<String>) -> Self {
        Self {
            event: None,
            data: data.into(),
        }
    }

    pub fn named(event: impl Into<String>, data: impl Into<String>) -> Self {
        Self {
            event: Some(event.into()),
            data: data.into(),
        }
    }
}

#[derive(Debug, Clone, Default, PartialEq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ProxyOutput {
    pub events: Vec<ProxyEvent>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub state: Option<Value>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub done: Option<bool>,
}

impl ProxyOutput {
    pub fn new() -> Self {
        Self::default()
    }

    pub fn event(mut self, event: ProxyEvent) -> Self {
        self.events.push(event);
        self
    }

    pub fn state<T: Serialize>(mut self, state: &T) -> Result<Self> {
        self.state = Some(serde_json::to_value(state)?);
        Ok(self)
    }

    pub fn done(mut self, done: bool) -> Self {
        self.done = Some(done);
        self
    }
}

#[derive(Debug, Clone, PartialEq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Socket {
    kind: &'static str,
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub room: Vec<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub state: Option<Value>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub subprotocol: Option<String>,
}

impl Default for Socket {
    fn default() -> Self {
        Self::new()
    }
}

impl Socket {
    pub fn new() -> Self {
        Self {
            kind: "socket",
            room: Vec::new(),
            state: None,
            subprotocol: None,
        }
    }

    pub fn room(mut self, room: impl Into<String>) -> Self {
        self.room.push(room.into());
        self
    }

    pub fn rooms<I, S>(mut self, rooms: I) -> Self
    where
        I: IntoIterator<Item = S>,
        S: Into<String>,
    {
        for room in rooms {
            self.room.push(room.into());
        }
        self
    }

    pub fn state<T: Serialize>(mut self, state: &T) -> Result<Self> {
        self.state = Some(serde_json::to_value(state)?);
        Ok(self)
    }

    pub fn subprotocol(mut self, subprotocol: impl Into<String>) -> Self {
        self.subprotocol = Some(subprotocol.into());
        self
    }

    pub fn into_response(self) -> Result<Response> {
        let mut resp = Response::ok();
        resp.directive = Some(serde_json::to_value(self)?);
        Ok(resp)
    }
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
#[serde(tag = "type", rename_all = "lowercase")]
pub enum SocketAction {
    #[serde(rename_all = "camelCase")]
    Send {
        #[serde(skip_serializing_if = "Option::is_none")]
        connection: Option<String>,
        #[serde(skip_serializing_if = "Option::is_none")]
        data: Option<String>,
        #[serde(skip_serializing_if = "Option::is_none")]
        data_index: Option<usize>,
    },
    #[serde(rename_all = "camelCase")]
    Broadcast {
        room: String,
        #[serde(skip_serializing_if = "Option::is_none")]
        except_self: Option<bool>,
        #[serde(skip_serializing_if = "Option::is_none")]
        data: Option<String>,
        #[serde(skip_serializing_if = "Option::is_none")]
        data_index: Option<usize>,
    },
    Join {
        room: String,
    },
    Leave {
        room: String,
    },
    Close {
        #[serde(skip_serializing_if = "Option::is_none")]
        code: Option<u16>,
        #[serde(skip_serializing_if = "Option::is_none")]
        reason: Option<String>,
    },
}

#[derive(Debug, Clone, Default, PartialEq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct SocketOutputMeta {
    pub actions: Vec<SocketAction>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub state: Option<Value>,
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub parts: Vec<usize>,
}

#[derive(Debug, Clone, Default, PartialEq)]
pub struct SocketOutput {
    pub actions: Vec<SocketAction>,
    pub state: Option<Value>,
    pub parts: Vec<usize>,
    pub body: Vec<u8>,
}

impl SocketOutput {
    pub fn new() -> Self {
        Self::default()
    }

    pub fn send_text(
        mut self,
        connection: Option<impl Into<String>>,
        data: impl Into<String>,
    ) -> Self {
        self.actions.push(SocketAction::Send {
            connection: connection.map(Into::into),
            data: Some(data.into()),
            data_index: None,
        });
        self
    }

    pub fn send_binary(mut self, connection: Option<impl Into<String>>, data: &[u8]) -> Self {
        let index = self.parts.len();
        self.parts.push(data.len());
        self.body.extend_from_slice(data);
        self.actions.push(SocketAction::Send {
            connection: connection.map(Into::into),
            data: None,
            data_index: Some(index),
        });
        self
    }

    pub fn broadcast_text(
        mut self,
        room: impl Into<String>,
        data: impl Into<String>,
        except_self: bool,
    ) -> Self {
        self.actions.push(SocketAction::Broadcast {
            room: room.into(),
            except_self: if except_self { Some(true) } else { None },
            data: Some(data.into()),
            data_index: None,
        });
        self
    }

    pub fn broadcast_binary(
        mut self,
        room: impl Into<String>,
        data: &[u8],
        except_self: bool,
    ) -> Self {
        let index = self.parts.len();
        self.parts.push(data.len());
        self.body.extend_from_slice(data);
        self.actions.push(SocketAction::Broadcast {
            room: room.into(),
            except_self: if except_self { Some(true) } else { None },
            data: None,
            data_index: Some(index),
        });
        self
    }

    pub fn join(mut self, room: impl Into<String>) -> Self {
        self.actions.push(SocketAction::Join { room: room.into() });
        self
    }

    pub fn leave(mut self, room: impl Into<String>) -> Self {
        self.actions.push(SocketAction::Leave { room: room.into() });
        self
    }

    pub fn close(mut self, code: Option<u16>, reason: Option<impl Into<String>>) -> Self {
        self.actions.push(SocketAction::Close {
            code,
            reason: reason.map(Into::into),
        });
        self
    }

    pub fn state<T: Serialize>(mut self, state: &T) -> Result<Self> {
        self.state = Some(serde_json::to_value(state)?);
        Ok(self)
    }

    pub fn into_meta(self) -> (SocketOutputMeta, Vec<u8>) {
        (
            SocketOutputMeta {
                actions: self.actions,
                state: self.state,
                parts: self.parts,
            },
            self.body,
        )
    }
}
