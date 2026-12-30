use std::cell::RefCell;
use std::collections::BTreeMap;

use serde::de::DeserializeOwned;
use serde::{Deserialize, Serialize};
use serde_json::Value;

use crate::error::Result;
use crate::host::{call_required, HostFn};
use crate::types::{TenantInfo, UserInfo};

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct LocalizedLabel {
    #[serde(rename = "pt-BR")]
    pub pt_br: String,
    pub en: String,
}

impl LocalizedLabel {
    pub fn new(pt_br: impl Into<String>, en: impl Into<String>) -> Self {
        Self {
            pt_br: pt_br.into(),
            en: en.into(),
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(untagged)]
pub enum PermissionLabel {
    Text(String),
    Localized(LocalizedLabel),
}

impl From<&str> for PermissionLabel {
    fn from(value: &str) -> Self {
        Self::Text(value.to_owned())
    }
}

impl From<String> for PermissionLabel {
    fn from(value: String) -> Self {
        Self::Text(value)
    }
}

impl From<LocalizedLabel> for PermissionLabel {
    fn from(value: LocalizedLabel) -> Self {
        Self::Localized(value)
    }
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct MenuEntry {
    pub id: String,
    pub path: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub icon: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub order: Option<i32>,
    pub label: LocalizedLabel,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub permission: Option<String>,
}

impl MenuEntry {
    pub fn new(id: impl Into<String>, path: impl Into<String>, label: LocalizedLabel) -> Self {
        Self {
            id: id.into(),
            path: path.into(),
            icon: None,
            order: None,
            label,
            permission: None,
        }
    }

    pub fn icon(mut self, icon: impl Into<String>) -> Self {
        self.icon = Some(icon.into());
        self
    }

    pub fn order(mut self, order: i32) -> Self {
        self.order = Some(order);
        self
    }

    pub fn permission(mut self, permission: impl Into<String>) -> Self {
        self.permission = Some(permission.into());
        self
    }
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PermissionEntry {
    pub id: String,
    pub label: PermissionLabel,
}

impl PermissionEntry {
    pub fn new(id: impl Into<String>, label: impl Into<PermissionLabel>) -> Self {
        Self {
            id: id.into(),
            label: label.into(),
        }
    }
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ToolEntry {
    pub name: String,
    pub export: String,
    pub description: LocalizedLabel,
    pub input: Value,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub permission: Option<String>,
}

impl ToolEntry {
    pub fn no_args(name: impl Into<String>, export: impl Into<String>, description: LocalizedLabel) -> Self {
        Self::new(name, export, description, serde_json::json!({"type":"object","properties":{},"additionalProperties":false}))
    }

    pub fn new(
        name: impl Into<String>,
        export: impl Into<String>,
        description: LocalizedLabel,
        input: Value,
    ) -> Self {
        Self {
            name: name.into(),
            export: export.into(),
            description,
            input,
            permission: None,
        }
    }

    pub fn permission(mut self, permission: impl Into<String>) -> Self {
        self.permission = Some(permission.into());
        self
    }
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AppDescription {
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub menu: Vec<MenuEntry>,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub permissions: Vec<PermissionEntry>,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub tools: Vec<ToolEntry>,
}

#[derive(Debug, Clone, Default)]
pub struct DescribeBuilder {
    inner: AppDescription,
}

impl DescribeBuilder {
    pub fn new() -> Self {
        Self::default()
    }

    pub fn menu(mut self, entry: MenuEntry) -> Self {
        self.inner.menu.push(entry);
        self
    }

    pub fn permission(mut self, id: impl Into<String>, label: impl Into<PermissionLabel>) -> Self {
        self.inner.permissions.push(PermissionEntry::new(id, label));
        self
    }

    pub fn tool(mut self, entry: ToolEntry) -> Self {
        self.inner.tools.push(entry);
        self
    }

    pub fn build(self) -> AppDescription {
        self.inner
    }
}

pub fn describe() -> DescribeBuilder {
    DescribeBuilder::new()
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CallerInfo {
    pub app: String,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ToolInput<T = Value> {
    pub payload: T,
    pub caller: CallerInfo,
    #[serde(default)]
    pub user: Option<UserInfo>,
    #[serde(default)]
    pub tenant: Option<TenantInfo>,
    #[serde(skip)]
    pub body: Vec<u8>,
}

#[derive(Debug, Clone, PartialEq)]
pub struct ToolOutput<T = Value> {
    pub result: T,
    pub body: Vec<u8>,
}

impl<T> ToolOutput<T> {
    pub fn new(result: T) -> Self {
        Self {
            result,
            body: Vec::new(),
        }
    }

    pub fn with_body(result: T, body: Vec<u8>) -> Self {
        Self { result, body }
    }
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct RegistryApp {
    pub app: String,
    #[serde(default)]
    pub mount: String,
    #[serde(default)]
    pub version: String,
    #[serde(default)]
    pub menu: Vec<MenuEntry>,
    #[serde(default)]
    pub permissions: Vec<PermissionEntry>,
    #[serde(default)]
    pub tools: Vec<ToolEntry>,
}

#[derive(Debug, Deserialize)]
struct CallEnvelope<T> {
    result: T,
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct RegistryEnvelope {
    #[serde(default)]
    pub apps: Vec<RegistryApp>,
    #[serde(default)]
    pub untrusted: bool,
    #[serde(default)]
    pub permissions_note: String,
    #[serde(default)]
    pub trust_note: String,
}

pub fn call<T: DeserializeOwned>(
    app: &str,
    export: &str,
    payload: Option<&Value>,
) -> Result<T> {
    let (result, _) = call_raw_payload::<T, Value>(app, export, payload, &[])?;
    Ok(result)
}

pub fn call_with_payload<T: DeserializeOwned, P: Serialize>(
    app: &str,
    export: &str,
    payload: &P,
) -> Result<T> {
    let (result, _) = call_raw_payload::<T, P>(app, export, Some(payload), &[])?;
    Ok(result)
}

pub fn call_with_body<T: DeserializeOwned, P: Serialize>(
    app: &str,
    export: &str,
    payload: Option<&P>,
    body: &[u8],
) -> Result<(T, Vec<u8>)> {
    call_raw_payload::<T, P>(app, export, payload, body)
}

fn call_raw_payload<T: DeserializeOwned, P: Serialize>(
    app: &str,
    export: &str,
    payload: Option<&P>,
    body: &[u8],
) -> Result<(T, Vec<u8>)> {
    #[derive(Serialize)]
    struct Req<'a, Pl> {
        op: &'static str,
        app: &'a str,
        export: &'a str,
        #[serde(skip_serializing_if = "Option::is_none")]
        payload: Option<&'a Pl>,
    }
    let req = Req {
        op: "call",
        app,
        export,
        payload,
    };
    let (env, out_body): (CallEnvelope<T>, Vec<u8>) = call_required(HostFn::AppCall, &req, body)?;
    Ok((env.result, out_body))
}

pub fn registry() -> Result<Vec<RegistryApp>> {
    Ok(registry_details()?.apps)
}

pub fn registry_details() -> Result<RegistryEnvelope> {
    #[derive(Serialize)]
    struct Req {
        op: &'static str,
    }
    let (env, _): (RegistryEnvelope, _) = call_required(HostFn::AppCall, &Req { op: "registry" }, &[])?;
    Ok(env)
}

pub fn format_shared_asset_url(
    shared_assets: &BTreeMap<String, String>,
    bundle: &str,
    file: &str,
) -> Option<String> {
    let base = shared_assets.get(bundle)?.trim_end_matches('/');
    let rel = file.trim_start_matches('/');
    if base.is_empty() || rel.is_empty() {
        return None;
    }
    Some(format!("{}/{}", base, rel))
}

thread_local! {
    static CURRENT_SHARED_ASSETS: RefCell<BTreeMap<String, String>> = const { RefCell::new(BTreeMap::new()) };
}

pub fn set_current_shared_assets(assets: &BTreeMap<String, String>) {
    CURRENT_SHARED_ASSETS.with(|cell| {
        let mut map = cell.borrow_mut();
        map.clear();
        if !assets.is_empty() {
            map.clone_from(assets);
        }
    });
}

pub fn clear_current_shared_assets() {
    CURRENT_SHARED_ASSETS.with(|cell| {
        let mut map = cell.borrow_mut();
        if !map.is_empty() {
            map.clear();
        }
    });
}

pub fn shared_asset(bundle: &str, file: &str) -> Option<String> {
    CURRENT_SHARED_ASSETS.with(|cell| format_shared_asset_url(&cell.borrow(), bundle, file))
}
