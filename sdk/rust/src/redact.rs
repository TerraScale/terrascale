use reqwest::header::HeaderMap;
use std::fmt;

pub(crate) struct Redacted;

impl fmt::Debug for Redacted {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str("<redacted>")
    }
}

pub(crate) struct Headers<'a>(pub &'a HeaderMap);

impl fmt::Debug for Headers<'_> {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_map().entries(self.0.keys().map(|name| (name.as_str(), Redacted))).finish()
    }
}

macro_rules! redacted_debug {
    ($name:ident { $($field:ident),* } secret { $($secret:ident),* }) => {
        impl std::fmt::Debug for $name {
            fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
                f.debug_struct(stringify!($name))
                    $(.field(stringify!($field), &self.$field))*
                    $(.field(stringify!($secret), &crate::redact::Redacted))*
                    .finish()
            }
        }
    };
}

macro_rules! headers_debug {
    ($name:ident { $($field:ident),* } headers { $($headers:ident),* }) => {
        impl std::fmt::Debug for $name {
            fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
                f.debug_struct(stringify!($name))
                    $(.field(stringify!($field), &self.$field))*
                    $(.field(stringify!($headers), &crate::redact::Headers(&self.$headers)))*
                    .finish()
            }
        }
    };
}

pub(crate) use headers_debug;
pub(crate) use redacted_debug;
