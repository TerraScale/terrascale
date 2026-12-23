use serde_json::{json, Value};

use crate::enums::{AggregateFunction, FilterOp, SortDirection};
use crate::expr::{Expr, ExprOp, ExprType, TimeUnit};
use crate::filter::{Filter, FilterNode};
use crate::models::{AggregateAnswer, AggregateBody, AggregateMetric, AggregateOptions, AggregateRequest};
use crate::query::QueryBuilder;

#[test]
fn expressions_serialize_wire_shape() {
    let revenue = Expr::mul([Expr::field("qty"), Expr::field("price")]);
    assert_eq!(serde_json::to_value(&revenue).unwrap(), json!({"op": "Mul", "args": [{"field": "qty"}, {"field": "price"}]}));
    assert_eq!(serde_json::to_value(Expr::value(5)).unwrap(), json!({"value": 5}));
    assert_eq!(serde_json::to_value(Expr::value(Value::Null)).unwrap(), json!({"value": null}));
    assert_eq!(
        serde_json::to_value(Expr::date_time("2026-01-01T00:00:00Z")).unwrap(),
        json!({"value": "2026-01-01T00:00:00Z", "type": "DateTime"})
    );
    assert_eq!(serde_json::to_value(Expr::typed("7", ExprType::Whole)).unwrap()["type"], "Whole");
    assert_eq!(serde_json::to_value(Expr::now()).unwrap(), json!({"op": "Now", "args": []}));
    assert_eq!(
        serde_json::to_value(Expr::month(Expr::field("sold_at"), Some("America/Sao_Paulo"))).unwrap(),
        json!({"op": "Month", "args": [{"field": "sold_at"}, {"value": "America/Sao_Paulo"}]})
    );
    assert_eq!(serde_json::to_value(Expr::year(Expr::field("d"), None)).unwrap()["args"].as_array().unwrap().len(), 1);
    assert_eq!(
        serde_json::to_value(Expr::date_trunc(Expr::field("d"), TimeUnit::Week, Some("UTC"))).unwrap(),
        json!({"op": "DateTrunc", "args": [{"field": "d"}, {"value": "week"}, {"value": "UTC"}]})
    );
    assert_eq!(serde_json::to_value(Expr::date_add(Expr::field("d"), Expr::value(2), TimeUnit::Month)).unwrap()["args"][2], json!({"value": "month"}));
    assert_eq!(serde_json::to_value(Expr::date_diff(Expr::field("a"), Expr::field("b"), TimeUnit::Day)).unwrap()["op"], "DateDiff");
    assert_eq!(serde_json::to_value(Expr::round(Expr::field("p"), Some(2))).unwrap()["args"][1], json!({"value": 2}));
    assert_eq!(serde_json::to_value(Expr::substring(Expr::field("s"), Expr::value(1), None)).unwrap()["args"].as_array().unwrap().len(), 2);
    let named = [
        (Expr::add([Expr::value(1), Expr::value(2)]), "Add"),
        (Expr::subtract(Expr::value(1), Expr::value(2)), "Sub"),
        (Expr::divide(Expr::value(1), Expr::value(2)), "Div"),
        (Expr::int_div(Expr::value(1), Expr::value(2)), "IntDiv"),
        (Expr::modulo(Expr::value(1), Expr::value(2)), "Mod"),
        (Expr::negative(Expr::value(1)), "Neg"),
        (Expr::abs(Expr::value(1)), "Abs"),
        (Expr::floor(Expr::value(1)), "Floor"),
        (Expr::ceil(Expr::value(1)), "Ceil"),
        (Expr::least([Expr::value(1), Expr::value(2)]), "Least"),
        (Expr::greatest([Expr::value(1), Expr::value(2)]), "Greatest"),
        (Expr::if_else(Expr::compare(FilterOp::Gt, Expr::field("a"), Expr::value(1)), Expr::value("x"), Expr::value("y")), "If"),
        (Expr::coalesce([Expr::field("a"), Expr::value(0)]), "Coalesce"),
        (Expr::concat([Expr::field("a"), Expr::value("-")]), "Concat"),
        (Expr::length(Expr::field("a")), "Length"),
        (Expr::trim(Expr::field("a")), "Trim"),
        (Expr::day(Expr::field("d"), None), "Day"),
        (Expr::hour(Expr::field("d"), None), "Hour"),
        (Expr::minute(Expr::field("d"), None), "Minute"),
        (Expr::weekday(Expr::field("d"), Some("+03:00")), "Weekday"),
        (Expr::size(Expr::field("tags")), "Size"),
        (Expr::type_of(Expr::field("f")), "TypeOf"),
        (Expr::is_empty(Expr::field("f")), "IsEmpty"),
        (Expr::between(Expr::field("f"), Expr::value(1), Expr::value(2)), "Between"),
        (Expr::all([Expr::field("a")]), "And"),
        (Expr::any([Expr::field("a")]), "Or"),
        (Expr::negate(Expr::field("a")), "Not"),
    ];
    for (expr, op) in named {
        assert_eq!(serde_json::to_value(&expr).unwrap()["op"], op);
    }
    let round_trip: Expr = serde_json::from_value(serde_json::to_value(&revenue).unwrap()).unwrap();
    assert_eq!(round_trip, revenue);
    let unknown: Expr = serde_json::from_value(json!({"op": "Later", "args": []})).unwrap();
    assert_eq!(unknown, Expr::call(ExprOp::Unknown, []));
}

#[test]
fn expression_filters_serialize_wire_shape() {
    assert_eq!(
        serde_json::to_value(Filter::compare_fields(FilterOp::Gt, "qty", "cap")).unwrap(),
        json!({"op": "Gt", "args": [{"field": "qty"}, {"field": "cap"}]})
    );
    assert_eq!(
        serde_json::to_value(Filter::between("qty", 3, 5)).unwrap(),
        json!({"op": "And", "args": [{"op": "Between", "args": [{"field": "qty"}, {"value": 3}, {"value": 5}]}]})
    );
    assert_eq!(
        serde_json::to_value(Filter::is_empty("tags")).unwrap(),
        json!({"op": "And", "args": [{"op": "IsEmpty", "args": [{"field": "tags"}]}]})
    );
    assert_eq!(
        serde_json::to_value(Filter::is_json_null("f")).unwrap(),
        json!({"op": "Eq", "args": [{"op": "TypeOf", "args": [{"field": "f"}]}, {"value": "null"}]})
    );
    assert_eq!(serde_json::to_value(Filter::is_missing("f")).unwrap()["args"][1], json!({"value": "missing"}));
    let listed = FilterNode::new(FilterOp::In).with_args([Expr::field("n"), Expr::value(json!([1, 2, 3]))]);
    assert_eq!(serde_json::to_value(&listed).unwrap(), json!({"op": "In", "args": [{"field": "n"}, {"value": [1, 2, 3]}]}));
    assert!(serde_json::to_value(Filter::eq("a", 1)).unwrap().get("args").is_none());
    let parsed: FilterNode = serde_json::from_value(serde_json::to_value(&listed).unwrap()).unwrap();
    assert_eq!(parsed, listed);
}

#[test]
fn query_builder_posts_computed_select_and_expression_sort() {
    let plain = QueryBuilder::<Value>::detached().select(["sku"]).sort("id", SortDirection::Asc);
    assert!(!plain.has_expressions());
    assert_eq!(plain.encode_body().unwrap(), plain.request().encode().unwrap());
    let revenue = Expr::mul([Expr::field("qty"), Expr::field("price")]);
    let builder = QueryBuilder::<Value>::detached()
        .where_gt("qty", 0)
        .select(["sku"])
        .select_expr("revenue", revenue.clone())
        .sort("region", SortDirection::Asc)
        .sort_expr(revenue.clone(), SortDirection::Desc)
        .sort("id", SortDirection::Asc)
        .limit(10);
    assert!(builder.has_expressions());
    let body: Value = serde_json::from_slice(&builder.encode_body().unwrap()).unwrap();
    assert_eq!(body["select"], json!(["sku", {"as": "revenue", "expr": serde_json::to_value(&revenue).unwrap()}]));
    assert_eq!(body["sort"][0], json!({"field": "region", "direction": "Asc"}));
    assert_eq!(body["sort"][1]["expr"]["op"], "Mul");
    assert_eq!(body["sort"][1]["direction"], "Desc");
    assert_eq!(body["sort"][2], json!({"field": "id", "direction": "Asc"}));
    assert_eq!(body["limit"], 10);
    assert_eq!(body["where"]["op"], "Gt");
    assert_eq!(builder.request().sort.len(), 2);
    let next = builder.page_builder(false, Some("c".into()));
    let next: Value = serde_json::from_slice(&next.encode_body().unwrap()).unwrap();
    assert_eq!(next["cursor"], "c");
    assert_eq!(next["sort"].as_array().unwrap().len(), 3);
    assert_eq!(builder.clone().try_into_request().unwrap_err().code, "validation_error");
    assert_eq!(plain.clone().try_into_request().unwrap(), plain.into_request());
    let reset = builder.select(["name", "*"]);
    let reset: Value = serde_json::from_slice(&reset.encode_body().unwrap()).unwrap();
    assert_eq!(reset["select"], json!(["name", "*", {"as": "revenue", "expr": serde_json::to_value(&revenue).unwrap()}]));
}

#[test]
fn aggregate_expression_options_merge_into_the_request_body() {
    let request = AggregateRequest {
        filter: None,
        group_by: Some(vec!["sku".into()]),
        metrics: Some(vec![AggregateMetric::new("n", AggregateFunction::Count, None)]),
    };
    let month = Expr::month(Expr::field("sold_at"), Some("America/Sao_Paulo"));
    let options = AggregateOptions::new()
        .group_expr("month", month.clone())
        .metric_expr("revenue", AggregateFunction::Sum, Expr::mul([Expr::field("qty"), Expr::field("price")]))
        .having(Filter::gt("n", 1))
        .sort("revenue", SortDirection::Desc)
        .limit(50)
        .cursor(Some("next"));
    let body = serde_json::to_value(AggregateBody { request: &request, options: &options }).unwrap();
    assert_eq!(body["groupBy"], json!(["sku", {"as": "month", "expr": serde_json::to_value(&month).unwrap()}]));
    assert_eq!(body["metrics"][0], json!({"as": "n", "function": "Count"}));
    assert_eq!(body["metrics"][1]["as"], "revenue");
    assert_eq!(body["metrics"][1]["expr"]["op"], "Mul");
    assert_eq!(body["having"], json!({"op": "Gt", "field": "n", "value": 1}));
    assert_eq!(body["sort"], json!([{"field": "revenue", "direction": "Desc"}]));
    assert_eq!(body["limit"], 50);
    assert_eq!(body["cursor"], "next");
    assert!(body.get("explain").is_none());
    let bare = AggregateRequest { filter: None, group_by: None, metrics: None };
    let grouped = serde_json::to_value(AggregateBody { request: &bare, options: &options }).unwrap();
    assert_eq!(grouped["groupBy"].as_array().unwrap().len(), 1);
    let plain = serde_json::to_value(AggregateBody { request: &request, options: &AggregateOptions::new() }).unwrap();
    assert_eq!(plain, serde_json::to_value(&request).unwrap());
    assert_eq!(AggregateOptions::new().cursor(Some("")).cursor, None);
}

#[test]
fn aggregate_answer_reads_next_cursor_and_refuses_an_ignored_limit() {
    let answer: AggregateAnswer = serde_json::from_value(json!({"rows": [{"n": 2}], "nextCursor": "c2"})).unwrap();
    assert_eq!(answer.next_cursor.as_deref(), Some("c2"));
    let limited = AggregateOptions::new().limit(1);
    assert!(limited.check(answer).is_ok());
    let ignored: AggregateAnswer = serde_json::from_value(json!({"rows": [{"n": 2}, {"n": 3}]})).unwrap();
    assert_eq!(limited.check(ignored).unwrap_err().code, "aggregate_option_ignored");
    let last: AggregateAnswer = serde_json::from_value(json!({"rows": []})).unwrap();
    assert!(last.next_cursor.is_none());
}
