use serde::{Deserialize, Serialize};
use serde_json::Value;

use crate::enums::FilterOp;
use crate::filter::FieldName;

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Serialize, Deserialize)]
#[non_exhaustive]
pub enum ExprType {
    Text,
    Whole,
    Real,
    Bool,
    DateTime,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
#[non_exhaustive]
pub enum TimeUnit {
    Second,
    Minute,
    Hour,
    Day,
    Week,
    Month,
    Year,
}

impl TimeUnit {
    pub const fn as_str(self) -> &'static str {
        match self {
            Self::Second => "second",
            Self::Minute => "minute",
            Self::Hour => "hour",
            Self::Day => "day",
            Self::Week => "week",
            Self::Month => "month",
            Self::Year => "year",
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Serialize, Deserialize)]
#[non_exhaustive]
pub enum ExprOp {
    Add,
    Sub,
    Mul,
    Div,
    IntDiv,
    Mod,
    Neg,
    Abs,
    Round,
    Floor,
    Ceil,
    Least,
    Greatest,
    If,
    Coalesce,
    Concat,
    Length,
    Substring,
    Trim,
    Year,
    Month,
    Day,
    Hour,
    Minute,
    Weekday,
    DateTrunc,
    DateAdd,
    DateDiff,
    Now,
    Size,
    TypeOf,
    Eq,
    Neq,
    Gt,
    Gte,
    Lt,
    Lte,
    In,
    NotIn,
    Contains,
    IContains,
    StartsWith,
    EndsWith,
    ArrayContains,
    Exists,
    IsNull,
    IsEmpty,
    Between,
    And,
    Or,
    Not,
    #[serde(other)]
    Unknown,
}

impl From<FilterOp> for ExprOp {
    fn from(op: FilterOp) -> Self {
        match op {
            FilterOp::Eq => Self::Eq,
            FilterOp::Neq => Self::Neq,
            FilterOp::Gt => Self::Gt,
            FilterOp::Gte => Self::Gte,
            FilterOp::Lt => Self::Lt,
            FilterOp::Lte => Self::Lte,
            FilterOp::In => Self::In,
            FilterOp::NotIn => Self::NotIn,
            FilterOp::Contains => Self::Contains,
            FilterOp::IContains => Self::IContains,
            FilterOp::StartsWith => Self::StartsWith,
            FilterOp::EndsWith => Self::EndsWith,
            FilterOp::ArrayContains => Self::ArrayContains,
            FilterOp::Exists => Self::Exists,
            FilterOp::IsNull => Self::IsNull,
            FilterOp::And => Self::And,
            FilterOp::Or => Self::Or,
            FilterOp::Not => Self::Not,
            FilterOp::Relation => Self::Unknown,
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(untagged)]
#[non_exhaustive]
pub enum Expr {
    #[non_exhaustive]
    Field { field: FieldName },
    #[non_exhaustive]
    Value {
        value: Value,
        #[serde(default, rename = "type", skip_serializing_if = "Option::is_none")]
        value_type: Option<ExprType>,
    },
    #[non_exhaustive]
    Call {
        op: ExprOp,
        #[serde(default)]
        args: Vec<Expr>,
    },
}

fn zoned(op: ExprOp, dt: Expr, zone: Option<&str>) -> Expr {
    let mut args = Vec::with_capacity(2);
    args.push(dt);
    if let Some(zone) = zone {
        args.push(Expr::value(zone));
    }
    Expr::call(op, args)
}

impl Expr {
    pub fn field(name: impl Into<FieldName>) -> Self {
        Self::Field { field: name.into() }
    }

    pub fn value(value: impl Into<Value>) -> Self {
        Self::Value { value: value.into(), value_type: None }
    }

    pub fn typed(value: impl Into<Value>, value_type: ExprType) -> Self {
        Self::Value { value: value.into(), value_type: Some(value_type) }
    }

    pub fn date_time(value: impl Into<String>) -> Self {
        Self::typed(Value::String(value.into()), ExprType::DateTime)
    }

    pub fn call(op: ExprOp, args: impl IntoIterator<Item = Expr>) -> Self {
        Self::Call { op, args: args.into_iter().collect() }
    }

    pub fn add(args: impl IntoIterator<Item = Expr>) -> Self {
        Self::call(ExprOp::Add, args)
    }

    pub fn subtract(left: Expr, right: Expr) -> Self {
        Self::call(ExprOp::Sub, [left, right])
    }

    pub fn mul(args: impl IntoIterator<Item = Expr>) -> Self {
        Self::call(ExprOp::Mul, args)
    }

    pub fn divide(left: Expr, right: Expr) -> Self {
        Self::call(ExprOp::Div, [left, right])
    }

    pub fn int_div(left: Expr, right: Expr) -> Self {
        Self::call(ExprOp::IntDiv, [left, right])
    }

    pub fn modulo(left: Expr, right: Expr) -> Self {
        Self::call(ExprOp::Mod, [left, right])
    }

    pub fn negative(value: Expr) -> Self {
        Self::call(ExprOp::Neg, [value])
    }

    pub fn abs(value: Expr) -> Self {
        Self::call(ExprOp::Abs, [value])
    }

    pub fn round(value: Expr, digits: Option<u8>) -> Self {
        let mut args = vec![value];
        if let Some(digits) = digits {
            args.push(Self::value(digits));
        }
        Self::call(ExprOp::Round, args)
    }

    pub fn floor(value: Expr) -> Self {
        Self::call(ExprOp::Floor, [value])
    }

    pub fn ceil(value: Expr) -> Self {
        Self::call(ExprOp::Ceil, [value])
    }

    pub fn least(args: impl IntoIterator<Item = Expr>) -> Self {
        Self::call(ExprOp::Least, args)
    }

    pub fn greatest(args: impl IntoIterator<Item = Expr>) -> Self {
        Self::call(ExprOp::Greatest, args)
    }

    pub fn if_else(condition: Expr, then: Expr, otherwise: Expr) -> Self {
        Self::call(ExprOp::If, [condition, then, otherwise])
    }

    pub fn coalesce(args: impl IntoIterator<Item = Expr>) -> Self {
        Self::call(ExprOp::Coalesce, args)
    }

    pub fn concat(args: impl IntoIterator<Item = Expr>) -> Self {
        Self::call(ExprOp::Concat, args)
    }

    pub fn length(text: Expr) -> Self {
        Self::call(ExprOp::Length, [text])
    }

    pub fn substring(text: Expr, start: Expr, length: Option<Expr>) -> Self {
        let mut args = vec![text, start];
        args.extend(length);
        Self::call(ExprOp::Substring, args)
    }

    pub fn trim(text: Expr) -> Self {
        Self::call(ExprOp::Trim, [text])
    }

    pub fn year(dt: Expr, zone: Option<&str>) -> Self {
        zoned(ExprOp::Year, dt, zone)
    }

    pub fn month(dt: Expr, zone: Option<&str>) -> Self {
        zoned(ExprOp::Month, dt, zone)
    }

    pub fn day(dt: Expr, zone: Option<&str>) -> Self {
        zoned(ExprOp::Day, dt, zone)
    }

    pub fn hour(dt: Expr, zone: Option<&str>) -> Self {
        zoned(ExprOp::Hour, dt, zone)
    }

    pub fn minute(dt: Expr, zone: Option<&str>) -> Self {
        zoned(ExprOp::Minute, dt, zone)
    }

    pub fn weekday(dt: Expr, zone: Option<&str>) -> Self {
        zoned(ExprOp::Weekday, dt, zone)
    }

    pub fn date_trunc(dt: Expr, unit: TimeUnit, zone: Option<&str>) -> Self {
        let mut args = vec![dt, Self::value(unit.as_str())];
        if let Some(zone) = zone {
            args.push(Self::value(zone));
        }
        Self::call(ExprOp::DateTrunc, args)
    }

    pub fn date_add(dt: Expr, amount: Expr, unit: TimeUnit) -> Self {
        Self::call(ExprOp::DateAdd, [dt, amount, Self::value(unit.as_str())])
    }

    pub fn date_diff(from: Expr, to: Expr, unit: TimeUnit) -> Self {
        Self::call(ExprOp::DateDiff, [from, to, Self::value(unit.as_str())])
    }

    pub fn now() -> Self {
        Self::call(ExprOp::Now, [])
    }

    pub fn size(value: Expr) -> Self {
        Self::call(ExprOp::Size, [value])
    }

    pub fn type_of(value: Expr) -> Self {
        Self::call(ExprOp::TypeOf, [value])
    }

    pub fn compare(op: impl Into<ExprOp>, left: Expr, right: Expr) -> Self {
        Self::call(op.into(), [left, right])
    }

    pub fn between(value: Expr, low: Expr, high: Expr) -> Self {
        Self::call(ExprOp::Between, [value, low, high])
    }

    pub fn is_empty(value: Expr) -> Self {
        Self::call(ExprOp::IsEmpty, [value])
    }

    pub fn all(conditions: impl IntoIterator<Item = Expr>) -> Self {
        Self::call(ExprOp::And, conditions)
    }

    pub fn any(conditions: impl IntoIterator<Item = Expr>) -> Self {
        Self::call(ExprOp::Or, conditions)
    }

    pub fn negate(condition: Expr) -> Self {
        Self::call(ExprOp::Not, [condition])
    }
}
