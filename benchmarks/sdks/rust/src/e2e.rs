use futures_util::StreamExt;
use serde_json::json;
use std::collections::HashSet;
use std::future::Future;
use std::time::Instant;
use terrascale_sdk::{
    AggregateFunction, AggregateMetric, AggregateRequest, Collection, Database, Filter,
    QueryBuilder, SdkResult, SearchOptions, SortDirection, UpdateOptions,
};

use crate::items::{describe, items_schema, Item, ItemSummary, Must};
use crate::report::{check, log, ms_since, BenchEnv, BenchResult, E2eStep};

pub const COLLECTION: &str = "rust_e2e_items";

pub struct Suite {
    pub env: BenchEnv,
    pub db: Database,
    pub steps: Vec<E2eStep>,
}

pub fn failure_code<T>(result: SdkResult<T>) -> Option<String> {
    result.err().map(|e| e.code)
}

type Case = (
    &'static str,
    fn(QueryBuilder<Item>) -> QueryBuilder<Item>,
    fn(&Item) -> bool,
);

const CASES: [Case; 13] = [
    ("where_eq", |q| q.where_eq("score", 7), |x| x.score == 7),
    ("where_neq", |q| q.where_neq("score", 7), |x| x.score != 7),
    ("where_gt", |q| q.where_gt("score", 30), |x| x.score > 30),
    ("where_gte", |q| q.where_gte("score", 30), |x| x.score >= 30),
    ("where_lt", |q| q.where_lt("score", 5), |x| x.score < 5),
    ("where_lte", |q| q.where_lte("score", 5), |x| x.score <= 5),
    (
        "where_in",
        |q| q.where_in("score", [1, 2, 3, 39]),
        |x| matches!(x.score, 1 | 2 | 3 | 39),
    ),
    (
        "where_not_in",
        |q| q.where_not_in("score", [1, 2, 3]),
        |x| !matches!(x.score, 1..=3),
    ),
    (
        "where_contains",
        |q| q.where_contains("title", "Even"),
        |x| x.title.contains("Even"),
    ),
    (
        "where_i_contains",
        |q| q.where_i_contains("title", "even"),
        |x| x.title.to_lowercase().contains("even"),
    ),
    (
        "where_starts_with",
        |q| q.where_starts_with("title", "filter 1"),
        |x| x.title.starts_with("filter 1"),
    ),
    (
        "where_is_null",
        |q| q.where_is_null("views"),
        |x| x.views.is_none(),
    ),
    (
        "where_is_not_null",
        |q| q.where_is_not_null("active"),
        |x| x.active.is_some(),
    ),
];

impl Suite {
    pub fn items(&self) -> Collection<Item> {
        self.db.collection::<Item>(COLLECTION)
    }

    pub async fn step<F, Fut>(&mut self, name: &str, body: F)
    where
        F: FnOnce(Collection<Item>, Database) -> Fut,
        Fut: Future<Output = BenchResult<String>>,
    {
        let started = Instant::now();
        let outcome = body(self.items(), self.db.clone()).await;
        let ms = crate::report::round(ms_since(started), 2);
        match outcome {
            Ok(detail) => {
                log(&format!("  ok   {name} ({detail})"));
                self.steps.push(E2eStep {
                    name: name.to_string(),
                    ok: true,
                    ms,
                    detail: Some(detail),
                });
            }
            Err(error) => {
                log(&format!("  FAIL {name}: {error}"));
                self.steps.push(E2eStep {
                    name: name.to_string(),
                    ok: false,
                    ms,
                    detail: Some(error),
                });
            }
        }
    }

    pub async fn run(mut self) -> Vec<E2eStep> {
        self.step("schema: CollectionSchema builder (6 fields, by_category/by_score indexes) via Collection::create", |items, _| schema(items)).await;
        self.step(
            "crud: typed insert/get/update+$unset/upsert/delete + document_not_found",
            |items, _| crud(items),
        )
        .await;
        self.step(
            "crud: expected_updated_at precondition rejects stale write",
            |items, _| precondition(items),
        )
        .await;
        self.step(
            "transaction: TransactionBuilder create/create/update/delete commits atomically",
            transaction,
        )
        .await;
        self.step(
            "transaction: failing op rolls back the whole batch",
            rollback,
        )
        .await;
        self.step(
            "query: fluent where_eq..where_is_not_null match local expectation",
            |items, _| filters(items),
        )
        .await;
        self.step(
            "query: first() (limit 1, includeTotal false) + None on empty",
            |items, _| first(items),
        )
        .await;
        self.step(
            "query: stream_pages cursor streaming over 120 docs (limit 25)",
            stream_pages,
        )
        .await;
        self.step("query: stream_items over the same 120 docs", |items, _| {
            stream_items(items)
        })
        .await;
        self.step("query: count, aggregate and BM25 search", |items, _| {
            count_aggregate_search(items)
        })
        .await;
        self.step(
            "query: select projection into a typed summary",
            |items, _| projection(items),
        )
        .await;
        let env = self.env.clone();
        self.step(
            "live: LiveSession receives put/chg/rm from a second client",
            |_, db| crate::e2e_live::live_frames(env, db),
        )
        .await;
        self.step(
            "live: insert appears only once the server confirms it, exactly once",
            crate::e2e_live::confirmed_insert,
        )
        .await;
        self.step(
            "live: update rejected by server constraint never becomes visible",
            crate::e2e_live::rejected_update,
        )
        .await;
        self.steps
    }
}

async fn schema(items: Collection<Item>) -> BenchResult<String> {
    let definition = items
        .create(Some(&items_schema(COLLECTION)), None)
        .await
        .must("create collection")?;
    check(definition.name == COLLECTION, || {
        format!("collection name {}", definition.name)
    })?;
    check(definition.fields.len() >= 6, || {
        format!("expected 6 fields, got {}", definition.fields.len())
    })?;
    let indexes: Vec<&str> = definition.indexes.iter().map(|i| i.name.as_str()).collect();
    check(
        indexes.contains(&"by_category") && indexes.contains(&"by_score"),
        || format!("indexes {indexes:?}"),
    )?;
    Ok(format!(
        "{} fields, {} indexes, mode {:?}",
        definition.fields.len(),
        definition.indexes.len(),
        definition.mode
    ))
}

async fn crud(items: Collection<Item>) -> BenchResult<String> {
    let mut source = Item::new("crud doc", "crud", 10);
    source.active = Some(true);
    source.views = Some(1);
    source.tags = Some(vec!["a".to_string(), "b".to_string()]);
    let created = items.insert(&source, None).await.must("insert")?;
    let fetched = items.get(&created.id, None).await.must("get")?;
    check(fetched.data == source, || {
        format!("fetched data differs from inserted: {:?}", fetched.data)
    })?;
    let options = UpdateOptions {
        unset: vec!["tags".to_string()],
        ..UpdateOptions::default()
    };
    let updated = items
        .update(
            &created.id,
            &json!({ "views": 42, "score": 11 }),
            Some(&options),
        )
        .await
        .must("update")?;
    check(
        updated.data.views == Some(42) && updated.data.score == 11,
        || "partial update not applied".to_string(),
    )?;
    check(updated.data.tags.is_none(), || {
        "$unset tags not applied".to_string()
    })?;
    check(updated.data.title == "crud doc", || {
        "partial update clobbered title".to_string()
    })?;
    let upserted = items
        .upsert("crud-upsert", &Item::new("upserted", "crud", 5), None)
        .await
        .must("upsert")?;
    check(upserted.id == "crud-upsert", || {
        format!("upsert id {}", upserted.id)
    })?;
    let deleted = items.delete(&created.id, None).await.must("delete")?;
    check(deleted.id == created.id, || {
        "delete id mismatch".to_string()
    })?;
    let gone = failure_code(items.get(&created.id, None).await);
    check(gone.as_deref() == Some("document_not_found"), || {
        format!("deleted doc still readable ({gone:?})")
    })?;
    Ok(format!("id {}", created.id))
}

async fn precondition(items: Collection<Item>) -> BenchResult<String> {
    let doc = items
        .insert(&Item::new("precondition", "crud", 1), None)
        .await
        .must("insert")?;
    items
        .update(&doc.id, &json!({ "views": 1 }), None)
        .await
        .must("first update")?;
    let options = UpdateOptions {
        expected_updated_at: Some(doc.updated_at.clone()),
        ..UpdateOptions::default()
    };
    let stale = items
        .update(&doc.id, &json!({ "views": 2 }), Some(&options))
        .await;
    let code = failure_code(stale);
    check(code.as_deref() == Some("precondition_failed"), || {
        format!("stale update returned {code:?}")
    })?;
    Ok(code.unwrap_or_default())
}

async fn transaction(items: Collection<Item>, db: Database) -> BenchResult<String> {
    let committed = db
        .begin_transaction()
        .create(COLLECTION, &Item::new("tx one", "tx", 1), Some("tx-1"))
        .create(COLLECTION, &Item::new("tx two", "tx", 2), Some("tx-2"))
        .update(COLLECTION, "tx-1", &json!({ "views": 77 }), &[])
        .delete(COLLECTION, "tx-2")
        .commit(None)
        .await
        .must("commit")?;
    check(committed.results.len() == 4, || {
        format!("expected 4 results, got {}", committed.results.len())
    })?;
    let one = items.get("tx-1", None).await.must("get tx-1")?;
    check(one.data.views == Some(77), || {
        "transaction update not applied".to_string()
    })?;
    let two = failure_code(items.get("tx-2", None).await);
    check(two.as_deref() == Some("document_not_found"), || {
        format!("transaction delete not applied ({two:?})")
    })?;
    Ok(format!("{} ops", committed.results.len()))
}

async fn rollback(items: Collection<Item>, db: Database) -> BenchResult<String> {
    let outcome = db
        .begin_transaction()
        .create(
            COLLECTION,
            &Item::new("tx rollback", "tx", 3),
            Some("tx-rollback"),
        )
        .update(
            COLLECTION,
            "tx-missing-document",
            &json!({ "views": 1 }),
            &[],
        )
        .commit(None)
        .await;
    let error = match outcome {
        Ok(_) => return Err("transaction with a missing target unexpectedly committed".to_string()),
        Err(error) => error,
    };
    let visible = failure_code(items.get("tx-rollback", None).await);
    check(visible.as_deref() == Some("document_not_found"), || {
        format!("rolled back create is visible ({visible:?})")
    })?;
    Ok(describe(&error))
}

async fn filters(items: Collection<Item>) -> BenchResult<String> {
    let mut seeded = Vec::with_capacity(40);
    for i in 0..40i64 {
        let parity = if i % 2 == 0 { "Even" } else { "odd" };
        let mut item = Item::new(format!("filter {i} {parity}"), "filters", i);
        item.active = if i % 3 == 0 { None } else { Some(i % 2 == 0) };
        item.views = if i % 4 == 0 { None } else { Some(i * 10) };
        items.insert(&item, None).await.must(&format!("seed {i}"))?;
        seeded.push(item);
    }
    for (name, build, expect) in CASES {
        let mut expected: Vec<&str> = seeded
            .iter()
            .filter(|x| expect(x))
            .map(|x| x.title.as_str())
            .collect();
        expected.sort_unstable();
        let page = build(items.query().where_eq("category", "filters"))
            .limit(100)
            .run(None)
            .await
            .must(name)?;
        let mut actual: Vec<&str> = page.items.iter().map(|d| d.data.title.as_str()).collect();
        actual.sort_unstable();
        check(expected == actual, || {
            format!(
                "{name}: expected {} rows, got {}",
                expected.len(),
                actual.len()
            )
        })?;
    }
    Ok(format!("{} operators verified", CASES.len()))
}

async fn first(items: Collection<Item>) -> BenchResult<String> {
    let found = items
        .query()
        .where_eq("category", "filters")
        .sort("score", SortDirection::Desc)
        .first(None)
        .await
        .must("first")?;
    let title = found
        .map(|d| d.data.title)
        .ok_or_else(|| "first() found nothing".to_string())?;
    check(title.starts_with("filter 39"), || {
        format!("first() returned {title}")
    })?;
    let none = items
        .query()
        .where_eq("category", "no-such-category")
        .first(None)
        .await
        .must("first none")?;
    check(none.is_none(), || {
        "first() on empty filter did not yield None".to_string()
    })?;
    Ok(title)
}

async fn stream_pages(items: Collection<Item>, db: Database) -> BenchResult<String> {
    let mut tx = db.begin_transaction();
    for i in 0..120i64 {
        tx = tx.create(
            COLLECTION,
            &Item::new(format!("stream {i:03}"), "stream", i),
            None,
        );
    }
    tx.commit(None).await.must("seed stream")?;
    let mut ids = HashSet::new();
    let mut pages = 0usize;
    let mut last = -1i64;
    let query = items
        .query()
        .where_eq("category", "stream")
        .sort("score", SortDirection::Asc)
        .limit(25)
        .include_total(false);
    let mut stream = std::pin::pin!(query.stream_pages(None));
    while let Some(page) = stream.next().await {
        let page = page.must(&format!("page {pages}"))?;
        pages += 1;
        for doc in page.items {
            check(ids.insert(doc.id.clone()), || {
                format!("duplicate {} across pages", doc.id)
            })?;
            check(doc.data.score > last, || {
                "cursor pages out of order".to_string()
            })?;
            last = doc.data.score;
        }
    }
    check(ids.len() == 120, || {
        format!("streamed {} docs, expected 120", ids.len())
    })?;
    check(pages == 5, || format!("expected 5 pages, got {pages}"))?;
    Ok(format!("{} docs in {pages} pages", ids.len()))
}

async fn stream_items(items: Collection<Item>) -> BenchResult<String> {
    let query = items
        .query()
        .where_eq("category", "stream")
        .sort("score", SortDirection::Asc)
        .limit(25)
        .include_total(false);
    let mut stream = std::pin::pin!(query.stream_items(None));
    let mut ids = HashSet::new();
    let mut last = -1i64;
    while let Some(doc) = stream.next().await {
        let doc = doc.must("stream item")?;
        check(ids.insert(doc.id.clone()), || {
            format!("duplicate {}", doc.id)
        })?;
        check(doc.data.score == last + 1, || {
            format!("item order broke at score {}", doc.data.score)
        })?;
        last = doc.data.score;
    }
    check(ids.len() == 120, || {
        format!("streamed {} items, expected 120", ids.len())
    })?;
    Ok(format!("{} items, scores 0..={last}", ids.len()))
}

async fn count_aggregate_search(items: Collection<Item>) -> BenchResult<String> {
    let count = items
        .count(Some(&Filter::eq("category", "stream")), None)
        .await
        .must("count")?;
    check(count == 120, || format!("count {count}"))?;
    let request = AggregateRequest {
        filter: Some(Filter::eq("category", "stream")),
        group_by: None,
        metrics: Some(vec![
            AggregateMetric::new("n", AggregateFunction::Count, None),
            AggregateMetric::new("total", AggregateFunction::Sum, Some("score")),
        ]),
        ..Default::default()
    };
    let agg = items.aggregate(&request, None).await.must("aggregate")?;
    check(agg.rows.len() == 1, || {
        format!("aggregate returned {} rows", agg.rows.len())
    })?;
    let row = agg.rows.first().cloned().unwrap_or_default();
    let n = row.get("n").and_then(|v| v.as_f64());
    let total = row.get("total").and_then(|v| v.as_f64());
    check(n == Some(120.0) && total == Some(7140.0), || {
        format!("aggregate n={n:?} total={total:?}")
    })?;
    let options = SearchOptions {
        limit: Some(10),
        ..SearchOptions::default()
    };
    let hits = items
        .search("stream", Some(&options))
        .await
        .must("search")?;
    let all_stream = hits
        .items
        .iter()
        .all(|h| h.data.title.starts_with("stream"));
    check(hits.items.len() == 10 && all_stream, || {
        format!("search returned {} unexpected rows", hits.items.len())
    })?;
    Ok(format!(
        "count {count}, sum 7140, {} search hits",
        hits.items.len()
    ))
}

async fn projection(items: Collection<Item>) -> BenchResult<String> {
    let summaries = items.typed::<ItemSummary>();
    let page = summaries
        .query()
        .where_eq("category", "stream")
        .select(["title", "score"])
        .sort("score", SortDirection::Desc)
        .limit(3)
        .run(None)
        .await
        .must("projection")?;
    let top = page.items.first().map(|d| d.data.clone());
    let expected = ItemSummary {
        title: "stream 119".to_string(),
        score: 119,
    };
    check(
        page.items.len() == 3 && top.as_ref() == Some(&expected),
        || format!("projection mismatch {top:?}"),
    )?;
    Ok(format!("{expected:?}"))
}
